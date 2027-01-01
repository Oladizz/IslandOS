using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace IslandOS.UI
{
    /// <summary>
    /// Coordinates Data Guard state from the non-elevated UI process: enumerates
    /// running apps, launches the elevated helper via UAC on demand, and syncs
    /// allowlist updates over the private named pipe.
    /// </summary>
    public sealed class DataGuardController : IDisposable, IAsyncDisposable
    {
        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000u;
        private const uint PIPE_CLIENT_READ_WRITE_SYNC_ACCESS = 0x0012019Bu; // PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize (no CreateNewInstance 0x4)
        private const uint OPEN_EXISTING = 3u;
        private const uint FILE_FLAG_OVERLAPPED = 0x40000000u;
        private const uint SECURITY_SQOS_PRESENT = 0x00100000u;
        private const uint SECURITY_IDENTIFICATION = 0x00010000u;
        private const int ERROR_FILE_NOT_FOUND = 2;
        private const int ERROR_PIPE_BUSY = 231;
        private const int ERROR_CANCELLED = 1223;
        private const int ERROR_INSUFFICIENT_BUFFER = 122;
        private const int InitialPathBufferChars = 1024;
        private const int MaxPathBufferChars = 32768;

        private static readonly TimeSpan PipeConnectTimeout = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(2);
        private const int MaxFileDescriptionCacheEntries = 512;
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _fileDescriptionCache =
            new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);
        private readonly object _gateLifecycleLock = new object();
        private readonly object _stateLock = new object();
        private readonly CancellationTokenSource _disposeCts = new CancellationTokenSource();
        private readonly DataGuardSyncCoalescer<DataGuardSyncSnapshot> _syncCoalescer;
        private readonly TimeSpan _stopTimeout;
        private readonly DataGuardBlockedEventBuffer _blockedEventCooldown = new DataGuardBlockedEventBuffer();

        private DataGuardStatus _status = new DataGuardStatus();
        private Process _helperProcess;
        private EventHandler _helperExitedHandler;
        private NamedPipeClientStream _pipeClient;
        private NamedPipeClientStream _eventPipeClient;
        private CancellationTokenSource _eventPushCts;
        private int _activeGateOps;
        private bool _gateDisposeRequested;
        private bool _gateResourcesDisposed;
        private int _disposed;

        public DataGuardController()
            : this(StopTimeout)
        {
        }

        internal DataGuardController(TimeSpan stopTimeout)
        {
            _stopTimeout = stopTimeout > TimeSpan.Zero ? stopTimeout : StopTimeout;
            _syncCoalescer = new DataGuardSyncCoalescer<DataGuardSyncSnapshot>(_stateLock);
        }

        public event Action<DataGuardStatus> StatusChanged;
        public event Action<DataGuardBlockedEvent> BlockedAppDetected;
        public event Action<DataGuardBlockedEvent> BlockedEventReceived;

        internal Action<string> WarningLogger { get; set; }

        public DataGuardStatus CurrentStatus
        {
            get
            {
                lock (_stateLock)
                {
                    return CloneStatus(_status);
                }
            }
        }

        private static string GetCachedFileDescription(string exePath)
        {
            if (string.IsNullOrWhiteSpace(exePath)) return "";
            if (_fileDescriptionCache.TryGetValue(exePath, out string cached))
            {
                return cached;
            }

            string description = "";
            try
            {
                FileVersionInfo versionInfo = FileVersionInfo.GetVersionInfo(exePath);
                description = versionInfo.FileDescription ?? "";
            }
            catch
            {
            }

            if (_fileDescriptionCache.Count >= MaxFileDescriptionCacheEntries)
            {
                _fileDescriptionCache.Clear();
            }
            _fileDescriptionCache[exePath] = description;
            return description;
        }

        private static List<DataGuardSavedApp> SnapshotSavedApps(IEnumerable<DataGuardSavedApp> savedApps)
        {
            if (savedApps == null)
            {
                return null;
            }

            List<DataGuardSavedApp> snapshot = new List<DataGuardSavedApp>();
            foreach (DataGuardSavedApp saved in savedApps)
            {
                if (saved == null)
                {
                    continue;
                }

                snapshot.Add(new DataGuardSavedApp
                {
                    DisplayName = saved.DisplayName,
                    ExecutablePath = saved.ExecutablePath,
                    IsAllowed = saved.IsAllowed,
                    IsUserAdded = saved.IsUserAdded
                });
            }

            return snapshot;
        }

        public List<DataGuardAppEntry> RefreshApps(IEnumerable<DataGuardSavedApp> savedApps)
        {
            return RefreshAppsCore(savedApps, CancellationToken.None);
        }

        public Task<List<DataGuardAppEntry>> RefreshAppsAsync(
            IEnumerable<DataGuardSavedApp> savedApps,
            CancellationToken cancellationToken = default)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromCanceled<List<DataGuardAppEntry>>(cancellationToken);
            }

            if (!TryBeginGateOp())
            {
                return Task.FromResult(new List<DataGuardAppEntry>());
            }

            List<DataGuardSavedApp> savedSnapshot = SnapshotSavedApps(savedApps);
            return Task.Run(() =>
            {
                try
                {
                    using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token, cancellationToken);
                    return RefreshAppsCore(savedSnapshot, linkedCts.Token);
                }
                catch (OperationCanceledException) when (Volatile.Read(ref _disposed) != 0 && !cancellationToken.IsCancellationRequested)
                {
                    return new List<DataGuardAppEntry>();
                }
                finally
                {
                    EndGateOp();
                }
            });
        }

        private static List<DataGuardAppEntry> RefreshAppsCore(
            IEnumerable<DataGuardSavedApp> savedApps,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            List<RunningAppProcessInfo> runningProcesses = new List<RunningAppProcessInfo>();

            if (OperatingSystem.IsWindows())
            {
                Process[] processes;
                try
                {
                    processes = Process.GetProcesses();
                }
                catch
                {
                    processes = Array.Empty<Process>();
                }

                char[] pathBuffer = new char[InitialPathBufferChars];
                HashSet<string> seenExecutableKeys = new HashSet<string>(StringComparer.Ordinal);

                try
                {
                    for (int i = 0; i < processes.Length; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        Process proc = processes[i];
                        if (proc == null)
                        {
                            continue;
                        }

                        try
                        {
                            int pid = proc.Id;
                            if (pid <= 4)
                            {
                                continue;
                            }

                            string exePath = TryGetProcessImagePath(pid, pathBuffer);
                            if (string.IsNullOrWhiteSpace(exePath))
                            {
                                continue;
                            }

                            string procName = "";
                            try
                            {
                                procName = proc.ProcessName ?? "";
                            }
                            catch
                            {
                            }

                            if (DataGuardAppResolver.IsSystemNoiseProcess(procName, exePath))
                            {
                                continue;
                            }

                            string pathKey = DataGuardAppResolver.NormalizePathKey(exePath);
                            if (string.IsNullOrEmpty(pathKey) || !seenExecutableKeys.Add(pathKey))
                            {
                                continue;
                            }

                            string description = GetCachedFileDescription(exePath);

                            runningProcesses.Add(new RunningAppProcessInfo
                            {
                                ProcessId = pid,
                                ProcessName = procName,
                                ExecutablePath = exePath,
                                FileDescription = description
                            });
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch
                        {
                            // Skip exited or protected processes cleanly.
                        }
                        finally
                        {
                            proc.Dispose();
                            processes[i] = null;
                        }
                    }
                }
                finally
                {
                    for (int i = 0; i < processes.Length; i++)
                    {
                        processes[i]?.Dispose();
                    }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            return DataGuardAppResolver.BuildAppList(savedApps, runningProcesses);
        }

        public static List<DataGuardAppEntry> SnapshotAppEntries(IEnumerable<DataGuardAppEntry> apps)
        {
            List<DataGuardAppEntry> snapshot = new List<DataGuardAppEntry>();
            if (apps == null)
            {
                return snapshot;
            }

            foreach (DataGuardAppEntry entry in apps)
            {
                if (entry == null)
                {
                    continue;
                }

                snapshot.Add(new DataGuardAppEntry
                {
                    Id = entry.Id,
                    DisplayName = entry.DisplayName,
                    ExecutablePath = entry.ExecutablePath,
                    ProcessName = entry.ProcessName,
                    IsAllowed = entry.IsAllowed,
                    IsRunning = entry.IsRunning,
                    IsUserAdded = entry.IsUserAdded,
                    HelperCount = entry.HelperCount,
                    ResolvedExecutablePaths = entry.ResolvedExecutablePaths != null
                        ? new List<string>(entry.ResolvedExecutablePaths)
                        : new List<string>()
                });
            }

            return snapshot;
        }

        public async Task<bool> EnableAsync(IEnumerable<DataGuardAppEntry> apps, bool allowEssentials = true)
        {
            if (!TryBeginGateOp())
            {
                return false;
            }

            bool gateAcquired = false;
            try
            {
                if (!OperatingSystem.IsWindows())
                {
                    SetStatus(false, false, false, 0, 0, "Data Guard is only supported on Windows.", "Unsupported platform.");
                    return false;
                }

                DataGuardSyncSnapshot snapshot = CreateSyncSnapshot(apps, allowEssentials);

                try
                {
                    await _gate.WaitAsync(_disposeCts.Token).ConfigureAwait(false);
                    gateAcquired = true;
                }
                catch (Exception ex) when ((ex is OperationCanceledException || ex is ObjectDisposedException) && Volatile.Read(ref _disposed) != 0)
                {
                    return false;
                }

                if (Volatile.Read(ref _disposed) != 0)
                {
                    return false;
                }

                if (IsHelperConnectedLocked())
                {
                    return await SendSyncLockedAsync(snapshot).ConfigureAwait(false);
                }

                CleanupConnectionLocked(waitForExit: true);

                string exePath = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exePath))
                {
                    SetStatus(false, false, false, 0, 0, "Off \u2014 could not locate IslandOS.exe.", "Environment.ProcessPath was empty.");
                    return false;
                }

                string userSid = GetCurrentUserSid();
                if (!IsSafeSidArgument(userSid))
                {
                    SetStatus(false, false, false, 0, 0, "Off \u2014 could not determine current user identity.", "Invalid Windows user SID.");
                    return false;
                }

                string pipeName = DataGuardPipeProtocol.GeneratePipeName();
                string arguments = string.Concat(
                    DataGuardPipeProtocol.HelperFlag,
                    " --pipe ", pipeName,
                    " --parent-pid ", Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    " --user-sid ", userSid);

                SetStatus(false, false, true, 0, 0, "Waiting for administrator approval...", "");

                Process helperProcess;
                try
                {
                    ProcessStartInfo startInfo = new ProcessStartInfo
                    {
                        FileName = exePath,
                        Arguments = arguments,
                        UseShellExecute = true,
                        Verb = "runas",
                        WindowStyle = ProcessWindowStyle.Hidden
                    };

                    helperProcess = await Task.Run(() => Process.Start(startInfo)).ConfigureAwait(false);
                }
                catch (Win32Exception ex) when (ex.NativeErrorCode == ERROR_CANCELLED)
                {
                    SetStatus(false, false, false, 0, 0, "Off \u2014 administrator approval was canceled.", "");
                    return false;
                }
                catch (Exception ex)
                {
                    SetStatus(false, false, false, 0, 0, "Off \u2014 could not start Data Guard helper.", ex.Message);
                    return false;
                }

                if (helperProcess == null)
                {
                    SetStatus(false, false, false, 0, 0, "Off \u2014 could not start Data Guard helper.", "Process.Start returned null.");
                    return false;
                }

                bool disposedDuringStart = false;
                lock (_stateLock)
                {
                    if (Volatile.Read(ref _disposed) != 0)
                    {
                        disposedDuringStart = true;
                    }
                    else
                    {
                        _helperProcess = helperProcess;
                        _pipeClient = null;
                    }
                }

                if (disposedDuringStart)
                {
                    WaitForHelperExitInBackground(helperProcess);
                    return false;
                }

                EventHandler exitHandler = null;
                NamedPipeClientStream pipeClient = null;
                NamedPipeClientStream eventPipeClient = null;
                try
                {
                    using CancellationTokenSource connectCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
                    connectCts.CancelAfter(PipeConnectTimeout);
                    exitHandler = (_, _) =>
                    {
                        try
                        {
                            connectCts.Cancel();
                        }
                        catch (ObjectDisposedException)
                        {
                        }
                    };
                    try
                    {
                        helperProcess.EnableRaisingEvents = true;
                        helperProcess.Exited += exitHandler;
                    }
                    catch
                    {
                    }

                    if (helperProcess.HasExited)
                    {
                        CleanupConnectionLocked(waitForExit: false);
                        SetStatus(false, false, false, 0, 0, "Off \u2014 Data Guard helper exited before connecting.", "Helper exited early.");
                        return false;
                    }

                    pipeClient = await OpenPipeClientAsync(pipeName, connectCts.Token).ConfigureAwait(false);
                    try
                    {
                        eventPipeClient = await OpenPipeClientAsync(
                            DataGuardPipeProtocol.GetEventPipeName(pipeName),
                            connectCts.Token).ConfigureAwait(false);
                    }
                    catch
                    {
                        eventPipeClient?.Dispose();
                        eventPipeClient = null;
                    }
                }
                catch (Exception ex)
                {
                    eventPipeClient?.Dispose();
                    pipeClient?.Dispose();
                    if (Volatile.Read(ref _disposed) != 0)
                    {
                        CleanupConnectionNonBlocking();
                        return false;
                    }

                    CleanupConnectionLocked(waitForExit: true);
                    string error = ex is OperationCanceledException
                        ? "Timed out waiting for Data Guard helper to connect."
                        : ex.Message;
                    SetStatus(false, false, false, 0, 0, "Off \u2014 could not connect to Data Guard helper.", error);
                    return false;
                }
                finally
                {
                    if (exitHandler != null)
                    {
                        try
                        {
                            helperProcess.Exited -= exitHandler;
                        }
                        catch
                        {
                        }
                    }
                }

                bool disposedDuringConnect = false;
                lock (_stateLock)
                {
                    if (Volatile.Read(ref _disposed) != 0)
                    {
                        disposedDuringConnect = true;
                    }
                    else
                    {
                        _pipeClient = pipeClient;
                        _eventPipeClient = eventPipeClient;
                        AttachPersistentHelperExitMonitorLocked(helperProcess);
                    }
                }

                if (disposedDuringConnect)
                {
                    eventPipeClient?.Dispose();
                    pipeClient?.Dispose();
                    CleanupConnectionNonBlocking();
                    return false;
                }

                bool exitedAfterConnect = false;
                try
                {
                    exitedAfterConnect = helperProcess.HasExited;
                }
                catch
                {
                    exitedAfterConnect = true;
                }

                if (exitedAfterConnect)
                {
                    CleanupConnectionLocked(waitForExit: false);
                    SetStatus(
                        false,
                        false,
                        false,
                        0,
                        0,
                        "Off \u2014 Data Guard helper exited before applying rules.",
                        "Helper process exited unexpectedly.");
                    return false;
                }

                SetStatus(false, true, true, 0, 0, "Applying Data Guard rules...", "");
                bool synced = await SendSyncLockedAsync(snapshot).ConfigureAwait(false);
                if (!synced)
                {
                    if (Volatile.Read(ref _disposed) != 0)
                    {
                        CleanupConnectionNonBlocking();
                        return false;
                    }

                    CleanupConnectionLocked(waitForExit: true);
                    DataGuardStatus failedStatus = CurrentStatus;
                    if (failedStatus.IsEnabled || failedStatus.IsHelperRunning || failedStatus.IsBusy)
                    {
                        string lastError = failedStatus.LastError;
                        string message = !string.IsNullOrWhiteSpace(failedStatus.Message) && failedStatus.Message.StartsWith("Off ", StringComparison.Ordinal)
                            ? failedStatus.Message
                            : (string.IsNullOrWhiteSpace(lastError)
                                ? "Off \u2014 failed to apply Data Guard rules."
                                : $"Off \u2014 {lastError}");
                        SetStatus(false, false, false, 0, 0, message, lastError);
                    }
                }

                return synced;
            }
            finally
            {
                if (gateAcquired)
                {
                    _gate.Release();
                }

                EndGateOp();
            }
        }

        public async Task<bool> SyncAllowedAppsAsync(IEnumerable<DataGuardAppEntry> apps, bool allowEssentials = true)
        {
            if (!TryBeginGateOp())
            {
                return false;
            }

            try
            {
                DataGuardSyncSnapshot snapshot = CreateSyncSnapshot(apps, allowEssentials);

                return await _syncCoalescer
                    .EnqueueAndDrainAsync(snapshot, ExecuteCoalescedSyncLockedAsync, _gate, _disposeCts.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when ((ex is OperationCanceledException || ex is ObjectDisposedException) && Volatile.Read(ref _disposed) != 0)
            {
                // Ignore race with Dispose() canceling or closing _gate during shutdown.
                return false;
            }
            finally
            {
                EndGateOp();
            }
        }

        public async Task<List<DataGuardBlockedEvent>> GetBlockedEventsAsync()
        {
            if (!TryBeginGateOp())
            {
                return new List<DataGuardBlockedEvent>();
            }

            bool gateAcquired = false;
            try
            {
                try
                {
                    await _gate.WaitAsync(_disposeCts.Token).ConfigureAwait(false);
                    gateAcquired = true;
                }
                catch (Exception ex) when ((ex is OperationCanceledException || ex is ObjectDisposedException) && Volatile.Read(ref _disposed) != 0)
                {
                    return new List<DataGuardBlockedEvent>();
                }

                if (Volatile.Read(ref _disposed) != 0 || !IsHelperConnectedLocked())
                {
                    return new List<DataGuardBlockedEvent>();
                }

                NamedPipeClientStream pipe;
                lock (_stateLock)
                {
                    pipe = _pipeClient;
                }

                if (pipe == null || !pipe.IsConnected)
                {
                    return new List<DataGuardBlockedEvent>();
                }

                using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
                cts.CancelAfter(CommandTimeout);
                await DataGuardPipeProtocol
                    .WriteMessageAsync(pipe, new DataGuardCommand { Command = "blocked" }, cts.Token)
                    .ConfigureAwait(false);
                DataGuardResponse response = await DataGuardPipeProtocol
                    .ReadMessageAsync<DataGuardResponse>(pipe, cts.Token)
                    .ConfigureAwait(false);

                return response?.BlockedEvents ?? new List<DataGuardBlockedEvent>();
            }
            catch (Exception ex) when (
                ex is IOException ||
                ex is EndOfStreamException ||
                ex is OperationCanceledException ||
                ex is ObjectDisposedException ||
                ex is InvalidDataException ||
                ex is JsonException)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    CleanupConnectionNonBlocking();
                    return new List<DataGuardBlockedEvent>();
                }

                bool wasEnabled;
                lock (_stateLock)
                {
                    wasEnabled = _status.IsEnabled || _status.IsHelperRunning;
                }

                CleanupConnectionLocked(waitForExit: true);
                if (wasEnabled)
                {
                    SetStatus(
                        false,
                        false,
                        false,
                        0,
                        0,
                        "Off \u2014 Data Guard helper stopped unexpectedly. Traffic is no longer blocked.",
                        ex.Message);
                }

                return new List<DataGuardBlockedEvent>();
            }
            finally
            {
                if (gateAcquired)
                {
                    _gate.Release();
                }

                EndGateOp();
            }
        }

        private async Task<bool> ExecuteCoalescedSyncLockedAsync(DataGuardSyncSnapshot snapshot)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return false;
            }

            if (!IsHelperConnectedLocked())
            {
                bool wasEnabled;
                lock (_stateLock)
                {
                    wasEnabled = _status.IsEnabled || _status.IsHelperRunning;
                }

                CleanupConnectionLocked(waitForExit: true);
                if (wasEnabled)
                {
                    SetStatus(
                        false,
                        false,
                        false,
                        0,
                        0,
                        "Off \u2014 Data Guard helper stopped. All apps can use data.",
                        "Helper connection closed.");
                }

                return false;
            }

            bool synced = await SendSyncLockedAsync(snapshot).ConfigureAwait(false);
            return synced && Volatile.Read(ref _disposed) == 0 && IsHelperConnectedLocked();
        }

        public async Task DisableAsync()
        {
            _syncCoalescer.ClearPending();

            if (!TryBeginGateOp())
            {
                return;
            }

            bool gateAcquired = false;
            try
            {
                try
                {
                    await _gate.WaitAsync(_disposeCts.Token).ConfigureAwait(false);
                    gateAcquired = true;
                }
                catch (Exception ex) when ((ex is OperationCanceledException || ex is ObjectDisposedException) && Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }

                if (Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }

                _syncCoalescer.ClearPending();
                await StopLockedAsync().ConfigureAwait(false);
            }
            finally
            {
                if (gateAcquired)
                {
                    _gate.Release();
                }

                EndGateOp();
            }
        }

        private bool TryBeginGateOp()
        {
            lock (_gateLifecycleLock)
            {
                if (_gateDisposeRequested || Volatile.Read(ref _disposed) != 0)
                {
                    return false;
                }

                _activeGateOps++;
                return true;
            }
        }

        private void EndGateOp()
        {
            bool shouldAttemptDispose = false;
            lock (_gateLifecycleLock)
            {
                _activeGateOps--;
                if (_gateDisposeRequested && _activeGateOps == 0 && !_gateResourcesDisposed)
                {
                    shouldAttemptDispose = true;
                }
            }

            if (shouldAttemptDispose)
            {
                TryDisposeGateResources();
            }
        }

        private void RequestGateDispose()
        {
            bool shouldAttemptDispose = false;
            lock (_gateLifecycleLock)
            {
                _gateDisposeRequested = true;
                if (_activeGateOps == 0 && !_gateResourcesDisposed)
                {
                    shouldAttemptDispose = true;
                }
            }

            if (shouldAttemptDispose)
            {
                TryDisposeGateResources();
            }
        }

        private void TryDisposeGateResources()
        {
            bool gateAcquired = false;
            try
            {
                gateAcquired = _gate.Wait(0);
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            if (!gateAcquired)
            {
                return;
            }

            bool shouldDispose = false;
            lock (_gateLifecycleLock)
            {
                if (_gateDisposeRequested && _activeGateOps == 0 && !_gateResourcesDisposed)
                {
                    _gateResourcesDisposed = true;
                    shouldDispose = true;
                }
            }

            try
            {
                _gate.Release();
            }
            catch (ObjectDisposedException)
            {
            }

            if (shouldDispose)
            {
                try { _gate.Dispose(); } catch { }
                try { _disposeCts.Dispose(); } catch { }
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _syncCoalescer.ClearPending();

            bool gateAcquired = false;
            try
            {
                gateAcquired = await _gate.WaitAsync(_stopTimeout).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
            }

            if (gateAcquired)
            {
                try
                {
                    _syncCoalescer.ClearPending();
                    await StopLockedAsync().ConfigureAwait(false);
                }
                catch
                {
                    CleanupConnectionNonBlocking();
                }
                finally
                {
                    try
                    {
                        _disposeCts.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                    }

                    try
                    {
                        _gate.Release();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }
            }
            else
            {
                try
                {
                    _disposeCts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }

                CleanupConnectionNonBlocking();
            }

            RequestGateDispose();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _syncCoalescer.ClearPending();
            StopBlockedEventPushReader();

            try
            {
                _disposeCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            CleanupConnectionNonBlocking();
            RequestGateDispose();
        }

        internal static DataGuardSyncSnapshot CreateSyncSnapshot(IEnumerable<DataGuardAppEntry> apps, bool allowEssentials)
        {
            List<DataGuardAppEntry> entryList = apps != null
                ? new List<DataGuardAppEntry>(apps)
                : new List<DataGuardAppEntry>();

            int allowedAppCount = CountAllowedApps(entryList);
            List<string> allowedPaths = DataGuardAppResolver.CollectAllowedExecutablePaths(entryList);
            return new DataGuardSyncSnapshot(allowedAppCount, allowedPaths, allowEssentials);
        }

        private Task<bool> SendSyncLockedAsync(IEnumerable<DataGuardAppEntry> apps, bool allowEssentials)
        {
            return SendSyncLockedAsync(CreateSyncSnapshot(apps, allowEssentials));
        }

        private async Task<bool> SendSyncLockedAsync(DataGuardSyncSnapshot snapshot)
        {
            NamedPipeClientStream pipe;
            lock (_stateLock)
            {
                pipe = _pipeClient;
            }

            if (pipe == null || !pipe.IsConnected)
            {
                CleanupConnectionLocked(waitForExit: true);
                SetStatus(
                    false,
                    false,
                    false,
                    0,
                    0,
                    "Off \u2014 Data Guard helper disconnected. All apps can use data.",
                    "Pipe disconnected.");
                return false;
            }

            return await SendSyncOverStreamLockedAsync(pipe, snapshot).ConfigureAwait(false);
        }

        internal async Task<bool> SendSyncOverStreamLockedAsync(Stream pipe, DataGuardSyncSnapshot snapshot)
        {
            if (pipe == null)
            {
                CleanupConnectionLocked(waitForExit: true);
                SetStatus(
                    false,
                    false,
                    false,
                    0,
                    0,
                    "Off \u2014 Data Guard helper disconnected. All apps can use data.",
                    "Pipe disconnected.");
                return false;
            }

            int allowedAppCount = snapshot.AllowedAppCount;

            DataGuardCommand command = new DataGuardCommand
            {
                Command = "sync",
                AllowedExecutablePaths = snapshot.AllowedExecutablePaths,
                AllowEssentials = snapshot.AllowEssentials
            };

            try
            {
                using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
                cts.CancelAfter(CommandTimeout);
                await DataGuardPipeProtocol.WriteMessageAsync(pipe, command, cts.Token).ConfigureAwait(false);
                DataGuardResponse response = await DataGuardPipeProtocol
                    .ReadMessageAsync<DataGuardResponse>(pipe, cts.Token)
                    .ConfigureAwait(false);

                if (!response.Ok)
                {
                    string error = string.IsNullOrWhiteSpace(response.Error)
                        ? "Helper rejected sync request."
                        : response.Error;
                    SetStatus(
                        response.IsActive,
                        true,
                        false,
                        response.IsActive ? allowedAppCount : 0,
                        response.AllowedExecutableCount,
                        response.IsActive
                            ? $"On \u2014 update failed: {error}"
                            : $"Off \u2014 {error}",
                        error);
                    return false;
                }

                string message = BuildActiveMessage(allowedAppCount, response.AllowedExecutableCount, response.SkippedPaths);
                SetStatus(
                    response.IsActive,
                    true,
                    false,
                    allowedAppCount,
                    response.AllowedExecutableCount,
                    message,
                    "");
                if (response.IsActive)
                {
                    StartBlockedEventPushReader();
                }
                else
                {
                    StopBlockedEventPushReader();
                }
                return true;
            }
            catch (Exception ex) when (
                ex is IOException ||
                ex is EndOfStreamException ||
                ex is OperationCanceledException ||
                ex is ObjectDisposedException ||
                ex is InvalidDataException ||
                ex is JsonException)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    CleanupConnectionNonBlocking();
                    return false;
                }

                CleanupConnectionLocked(waitForExit: true);
                SetStatus(
                    false,
                    false,
                    false,
                    0,
                    0,
                    "Off \u2014 Data Guard helper disconnected. All apps can use data.",
                    ex.Message);
                return false;
            }
        }

        private async Task StopLockedAsync()
        {
            StopBlockedEventPushReader();
            _blockedEventCooldown.Clear();

            NamedPipeClientStream pipe;
            lock (_stateLock)
            {
                // Detach unexpected-exit monitor before requesting intentional shutdown.
                DetachPersistentHelperExitMonitorLocked(_helperProcess);
                pipe = _pipeClient;
            }

            if (pipe != null && pipe.IsConnected)
            {
                try
                {
                    using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
                    cts.CancelAfter(_stopTimeout);
                    await DataGuardPipeProtocol
                        .WriteMessageAsync(pipe, new DataGuardCommand { Command = "stop" }, cts.Token)
                        .ConfigureAwait(false);
                    _ = await DataGuardPipeProtocol
                        .ReadMessageAsync<DataGuardResponse>(pipe, cts.Token)
                        .ConfigureAwait(false);
                }
                catch
                {
                    // Closing pipe / stopping helper still triggers dynamic WFP cleanup.
                }
            }

            DisposePipeOnly();

            Process helper;
            lock (_stateLock)
            {
                helper = _helperProcess;
                _helperProcess = null;
            }

            if (helper != null)
            {
                try
                {
                    if (!helper.HasExited)
                    {
                        using CancellationTokenSource waitCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
                        waitCts.CancelAfter(_stopTimeout);
                        try
                        {
                            await helper.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            if (Volatile.Read(ref _disposed) != 0)
                            {
                                Process backgroundHelper = helper;
                                helper = null;
                                WaitForHelperExitInBackground(backgroundHelper);
                            }
                            else
                            {
                                LogHelperExitTimeoutWarning(helper, "StopLockedAsync", _stopTimeout);
                            }
                        }
                    }
                }
                catch
                {
                }
                finally
                {
                    helper?.Dispose();
                }
            }

            SetStatus(false, false, false, 0, 0, "Off \u2014 all apps can use data.", "");
        }

        private void AttachPersistentHelperExitMonitorLocked(Process helperProcess)
        {
            if (helperProcess == null)
            {
                return;
            }

            DetachPersistentHelperExitMonitorLocked(helperProcess);
            EventHandler handler = (_, _) => HandleUnexpectedHelperExit(helperProcess);
            _helperExitedHandler = handler;
            try
            {
                helperProcess.EnableRaisingEvents = true;
                helperProcess.Exited += handler;
            }
            catch
            {
            }
        }

        private void DetachPersistentHelperExitMonitorLocked(Process helperProcess)
        {
            EventHandler handler = _helperExitedHandler;
            _helperExitedHandler = null;
            if (helperProcess != null && handler != null)
            {
                try
                {
                    helperProcess.Exited -= handler;
                }
                catch
                {
                }
            }
        }

        private void HandleUnexpectedHelperExit(Process exitedProcess)
        {
            if (exitedProcess == null || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            NamedPipeClientStream pipe = null;
            bool wasActive = false;
            lock (_stateLock)
            {
                if (!ReferenceEquals(_helperProcess, exitedProcess))
                {
                    return;
                }

                DetachPersistentHelperExitMonitorLocked(exitedProcess);
                _helperProcess = null;
                pipe = _pipeClient;
                _pipeClient = null;
                wasActive = _status.IsEnabled || _status.IsHelperRunning;
            }

            _syncCoalescer.ClearPending();
            StopBlockedEventPushReader();

            try
            {
                pipe?.Dispose();
            }
            catch
            {
            }

            try
            {
                exitedProcess.Dispose();
            }
            catch
            {
            }

            if (Volatile.Read(ref _disposed) == 0 && wasActive)
            {
                SetStatus(
                    false,
                    false,
                    false,
                    0,
                    0,
                    "Off \u2014 Data Guard helper stopped unexpectedly. Traffic is no longer blocked.",
                    "Helper process exited unexpectedly.");
            }
        }

        internal void AttachHelperProcessMonitorForTest(Process helperProcess, bool markEnabled = true)
        {
            ArgumentNullException.ThrowIfNull(helperProcess);

            lock (_stateLock)
            {
                DetachPersistentHelperExitMonitorLocked(_helperProcess);
                _helperProcess = helperProcess;
                AttachPersistentHelperExitMonitorLocked(helperProcess);
            }

            if (markEnabled)
            {
                SetStatus(true, true, false, 1, 1, "Protecting \u2014 1 app allowed (1 executable).", "");
            }

            try
            {
                if (helperProcess.HasExited)
                {
                    HandleUnexpectedHelperExit(helperProcess);
                }
            }
            catch
            {
                HandleUnexpectedHelperExit(helperProcess);
            }
        }

        private void CleanupConnectionNonBlocking()
        {
            Process helper;
            lock (_stateLock)
            {
                DetachPersistentHelperExitMonitorLocked(_helperProcess);
                helper = _helperProcess;
                _helperProcess = null;
            }

            DisposePipeOnly();

            if (helper != null)
            {
                WaitForHelperExitInBackground(helper);
            }
        }

        private void WaitForHelperExitInBackground(Process helper)
        {
            if (helper == null)
            {
                return;
            }

            TimeSpan waitTimeout = _stopTimeout;
            _ = Task.Run(async () =>
            {
                try
                {
                    if (!helper.HasExited)
                    {
                        using CancellationTokenSource waitCts = new CancellationTokenSource(waitTimeout);
                        try
                        {
                            await helper.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            LogHelperExitTimeoutWarning(helper, "WaitForHelperExitInBackground", waitTimeout);
                        }
                    }
                }
                catch (Exception ex)
                {
                    LogWarning($"Data Guard helper background exit wait failed: {ex.Message}");
                }
                finally
                {
                    try
                    {
                        helper.Dispose();
                    }
                    catch
                    {
                    }
                }
            });
        }

        private void LogHelperExitTimeoutWarning(Process helper, string context, TimeSpan timeout)
        {
            int? pid = null;
            try
            {
                pid = helper?.Id;
            }
            catch
            {
            }

            string pidSuffix = pid.HasValue ? $" (PID {pid.Value})" : "";
            LogWarning($"Data Guard helper{pidSuffix} did not exit within {timeout.TotalMilliseconds:F0}ms during {context}; dynamic WFP session will clean up when the helper exits.");
        }

        private void LogWarning(string message)
        {
            if (string.IsNullOrWhiteSpace(message))
            {
                return;
            }

            try
            {
                Action<string> logger = WarningLogger;
                if (logger != null)
                {
                    logger(message);
                }
                else
                {
                    Trace.TraceWarning(message);
                }
            }
            catch
            {
            }
        }

        private bool IsHelperConnectedLocked()
        {
            lock (_stateLock)
            {
                if (_pipeClient == null || !_pipeClient.IsConnected || _helperProcess == null)
                {
                    return false;
                }

                try
                {
                    return !_helperProcess.HasExited;
                }
                catch
                {
                    return false;
                }
            }
        }

        private void DisposePipeOnly()
        {
            NamedPipeClientStream pipe;
            NamedPipeClientStream eventPipe;
            lock (_stateLock)
            {
                pipe = _pipeClient;
                _pipeClient = null;
                eventPipe = _eventPipeClient;
                _eventPipeClient = null;
            }

            eventPipe?.Dispose();
            pipe?.Dispose();
        }

        private void CleanupConnectionLocked(bool waitForExit)
        {
            StopBlockedEventPushReader();
            DisposePipeOnly();

            Process helper;
            lock (_stateLock)
            {
                DetachPersistentHelperExitMonitorLocked(_helperProcess);
                helper = _helperProcess;
                _helperProcess = null;
            }

            if (helper == null)
            {
                return;
            }

            try
            {
                if (waitForExit && !helper.HasExited)
                {
                    int boundedWaitMs = (int)Math.Clamp(_stopTimeout.TotalMilliseconds, 50, 1000);
                    if (!helper.WaitForExit(boundedWaitMs))
                    {
                        LogHelperExitTimeoutWarning(helper, "CleanupConnectionLocked", TimeSpan.FromMilliseconds(boundedWaitMs));
                    }
                }
            }
            catch (Exception ex)
            {
                LogWarning($"Data Guard helper cleanup wait failed: {ex.Message}");
            }
            finally
            {
                helper.Dispose();
            }
        }

        private void StartBlockedEventPushReader()
        {
            CancellationTokenSource pushCts;
            NamedPipeClientStream eventPipe;
            lock (_stateLock)
            {
                if (Volatile.Read(ref _disposed) != 0 || _eventPushCts != null)
                {
                    return;
                }

                eventPipe = _eventPipeClient;
                if (eventPipe == null || !eventPipe.IsConnected)
                {
                    return;
                }

                pushCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
                _eventPushCts = pushCts;
            }

            _ = Task.Run(() => RunBlockedEventPushLoopAsync(eventPipe, pushCts), CancellationToken.None);
        }

        private void StopBlockedEventPushReader()
        {
            CancellationTokenSource pushCts;
            NamedPipeClientStream eventPipe;
            lock (_stateLock)
            {
                pushCts = _eventPushCts;
                _eventPushCts = null;
                eventPipe = _eventPipeClient;
                _eventPipeClient = null;
            }

            if (pushCts != null)
            {
                try
                {
                    pushCts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
                pushCts.Dispose();
            }

            if (eventPipe != null)
            {
                try
                {
                    eventPipe.Dispose();
                }
                catch
                {
                }
            }
        }

        private async Task RunBlockedEventPushLoopAsync(NamedPipeClientStream eventPipe, CancellationTokenSource pushCts)
        {
            try
            {
                await RunBlockedEventPushReaderAsync(eventPipe, pushCts.Token).ConfigureAwait(false);
            }
            finally
            {
                lock (_stateLock)
                {
                    if (ReferenceEquals(_eventPushCts, pushCts))
                    {
                        _eventPushCts = null;
                    }
                }
            }
        }

        /// <summary>
        /// Reads length-prefixed blocked-event push frames from the helper event channel
        /// until EOF or cancellation without any periodic polling or timers.
        /// </summary>
        internal async Task RunBlockedEventPushReaderAsync(Stream eventStream, CancellationToken ct)
        {
            if (eventStream == null)
            {
                return;
            }

            try
            {
                while (!ct.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
                {
                    DataGuardResponse pushFrame = await DataGuardPipeProtocol
                        .ReadMessageAsync<DataGuardResponse>(eventStream, ct)
                        .ConfigureAwait(false);

                    if (pushFrame.Ok && pushFrame.BlockedEvents != null && pushFrame.BlockedEvents.Count > 0)
                    {
                        DispatchPushedBlockedEvents(pushFrame.BlockedEvents);
                    }
                }
            }
            catch (Exception ex) when (
                ex is IOException ||
                ex is EndOfStreamException ||
                ex is OperationCanceledException ||
                ex is ObjectDisposedException ||
                ex is InvalidDataException ||
                ex is JsonException)
            {
                // Normal on disconnect, helper stop, or disposal.
            }
        }

        private void DispatchPushedBlockedEvents(IReadOnlyList<DataGuardBlockedEvent> blockedEvents)
        {
            if (blockedEvents == null || blockedEvents.Count == 0)
            {
                return;
            }

            DateTime nowUtc = DateTime.UtcNow;
            for (int i = 0; i < blockedEvents.Count; i++)
            {
                DataGuardBlockedEvent evt = blockedEvents[i];
                if (evt == null || string.IsNullOrWhiteSpace(evt.ExecutablePath))
                {
                    continue;
                }

                try
                {
                    BlockedEventReceived?.Invoke(evt);
                }
                catch
                {
                }

                if (_blockedEventCooldown.TryRecord(evt.ExecutablePath, nowUtc, out DataGuardBlockedEvent coalesced))
                {
                    if (!string.IsNullOrWhiteSpace(evt.DisplayName))
                    {
                        coalesced.DisplayName = evt.DisplayName;
                    }
                    if (evt.BlockedAtUtc != default)
                    {
                        coalesced.BlockedAtUtc = evt.BlockedAtUtc;
                    }

                    try
                    {
                        BlockedAppDetected?.Invoke(coalesced);
                    }
                    catch
                    {
                    }
                }
            }
        }

        internal void SetStatusForTest(
            bool isEnabled,
            bool isHelperRunning,
            bool isBusy,
            string message = "",
            string lastError = "")
        {
            SetStatus(isEnabled, isHelperRunning, isBusy, 0, 0, message, lastError);
        }

        private void SetStatus(
            bool isEnabled,
            bool isHelperRunning,
            bool isBusy,
            int allowedAppCount,
            int allowedExecutableCount,
            string message,
            string lastError)
        {
            DataGuardStatus snapshot;
            lock (_stateLock)
            {
                _status = new DataGuardStatus
                {
                    IsEnabled = isEnabled,
                    IsHelperRunning = isHelperRunning,
                    IsBusy = isBusy,
                    AllowedAppCount = allowedAppCount,
                    AllowedExecutableCount = allowedExecutableCount,
                    Message = message ?? "",
                    LastError = lastError ?? ""
                };
                snapshot = CloneStatus(_status);
            }

            StatusChanged?.Invoke(snapshot);
        }

        private static DataGuardStatus CloneStatus(DataGuardStatus source)
        {
            return new DataGuardStatus
            {
                IsEnabled = source.IsEnabled,
                IsHelperRunning = source.IsHelperRunning,
                IsBusy = source.IsBusy,
                AllowedAppCount = source.AllowedAppCount,
                AllowedExecutableCount = source.AllowedExecutableCount,
                Message = source.Message,
                LastError = source.LastError
            };
        }

        private static int CountAllowedApps(List<DataGuardAppEntry> entries)
        {
            HashSet<string> keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < entries.Count; i++)
            {
                DataGuardAppEntry entry = entries[i];
                if (entry == null || !entry.IsAllowed)
                {
                    continue;
                }

                string key = !string.IsNullOrWhiteSpace(entry.ExecutablePath)
                    ? DataGuardAppResolver.NormalizePathKey(entry.ExecutablePath)
                    : (entry.Id ?? "");
                if (!string.IsNullOrEmpty(key))
                {
                    keys.Add(key);
                }
            }

            return keys.Count;
        }

        private static string BuildActiveMessage(int allowedAppCount, int allowedExecutableCount, List<string> skippedPaths)
        {
            if (allowedAppCount == 0)
            {
                return "Protecting \u2014 all non-essential apps are blocked.";
            }

            string appWord = allowedAppCount == 1 ? "app" : "apps";
            string exeWord = allowedExecutableCount == 1 ? "executable" : "executables";
            string skippedSuffix = (skippedPaths != null && skippedPaths.Count > 0)
                ? $" ({skippedPaths.Count} missing skipped)"
                : "";
            return $"Protecting \u2014 {allowedAppCount} {appWord} allowed ({allowedExecutableCount} {exeWord}){skippedSuffix}.";
        }

        private static string GetCurrentUserSid()
        {
            if (!OperatingSystem.IsWindows())
            {
                return "";
            }

            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            return identity.User?.Value ?? "";
        }

        private static bool IsSafeSidArgument(string sid)
        {
            if (string.IsNullOrEmpty(sid) || !sid.StartsWith("S-1-", StringComparison.Ordinal))
            {
                return false;
            }

            for (int i = 0; i < sid.Length; i++)
            {
                char c = sid[i];
                if (!(c == 'S' || c == '-' || (c >= '0' && c <= '9')))
                {
                    return false;
                }
            }

            return true;
        }

        private static string TryGetProcessImagePath(int processId, char[] reusableBuffer = null)
        {
            IntPtr hProcess = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, unchecked((uint)processId));
            if (hProcess == IntPtr.Zero)
            {
                return "";
            }

            try
            {
                char[] buffer = (reusableBuffer != null && reusableBuffer.Length >= InitialPathBufferChars)
                    ? reusableBuffer
                    : new char[InitialPathBufferChars];
                uint size = (uint)buffer.Length;
                if (QueryFullProcessImageNameW(hProcess, 0, buffer, ref size) && size > 0)
                {
                    return new string(buffer, 0, (int)size);
                }

                if (Marshal.GetLastWin32Error() == ERROR_INSUFFICIENT_BUFFER)
                {
                    buffer = new char[MaxPathBufferChars];
                    size = (uint)buffer.Length;
                    if (QueryFullProcessImageNameW(hProcess, 0, buffer, ref size) && size > 0)
                    {
                        return new string(buffer, 0, (int)size);
                    }
                }

                return "";
            }
            finally
            {
                _ = CloseHandle(hProcess);
            }
        }

        private static async Task<NamedPipeClientStream> OpenPipeClientAsync(string pipeName, CancellationToken ct)
        {
            string pipePath = @"\\.\pipe\" + pipeName;
            uint flags = FILE_FLAG_OVERLAPPED | SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION;
            Stopwatch elapsed = Stopwatch.StartNew();

            while (true)
            {
                ct.ThrowIfCancellationRequested();

                // .NET 8 NamedPipeClientStream(PipeDirection.InOut) always requests GENERIC_WRITE,
                // which implies FILE_CREATE_PIPE_INSTANCE (0x4) and fails against the strict
                // non-elevated userSid ACL. Open with explicit ReadWrite | Synchronize instead.
                SafePipeHandle handle = CreateFileW(
                    pipePath,
                    PIPE_CLIENT_READ_WRITE_SYNC_ACCESS,
                    dwShareMode: 0,
                    IntPtr.Zero,
                    OPEN_EXISTING,
                    flags,
                    IntPtr.Zero);

                if (!handle.IsInvalid)
                {
                    try
                    {
                        return new NamedPipeClientStream(
                            PipeDirection.InOut,
                            isAsync: true,
                            isConnected: true,
                            handle);
                    }
                    catch
                    {
                        handle.Dispose();
                        throw;
                    }
                }

                int error = Marshal.GetLastWin32Error();
                handle.Dispose();

                if (error == ERROR_FILE_NOT_FOUND)
                {
                    await Task.Delay(50, ct).ConfigureAwait(false);
                    continue;
                }

                if (error == ERROR_PIPE_BUSY)
                {
                    long remainingMs = (long)PipeConnectTimeout.TotalMilliseconds - elapsed.ElapsedMilliseconds;
                    if (remainingMs <= 0)
                    {
                        throw new OperationCanceledException(ct);
                    }

                    uint waitMs = (uint)Math.Min(remainingMs, 100L);
                    _ = WaitNamedPipeW(pipePath, waitMs);
                    await Task.Delay(15, ct).ConfigureAwait(false);
                    continue;
                }

                throw new Win32Exception(error);
            }
        }

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern SafePipeHandle CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool WaitNamedPipeW(string lpNamedPipeName, uint nTimeOut);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr OpenProcess(
            uint dwDesiredAccess,
            [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
            uint dwProcessId);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryFullProcessImageNameW(
            IntPtr hProcess,
            uint dwFlags,
            [Out] char[] lpExeName,
            ref uint lpdwSize);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr hObject);
    }

    internal sealed class DataGuardSyncSnapshot
    {
        public DataGuardSyncSnapshot(int allowedAppCount, List<string> allowedExecutablePaths, bool allowEssentials)
        {
            AllowedAppCount = allowedAppCount;
            AllowedExecutablePaths = allowedExecutablePaths ?? new List<string>();
            AllowEssentials = allowEssentials;
        }

        public int AllowedAppCount { get; }
        public List<string> AllowedExecutablePaths { get; }
        public bool AllowEssentials { get; }
    }

    internal sealed class DataGuardSyncCoalescer<TSnapshot>
    {
        private readonly object _lock;
        private bool _isRunning;
        private bool _hasPending;
        private TSnapshot _pending;
        private TaskCompletionSource<bool> _activeCompletion;

        public DataGuardSyncCoalescer(object syncLock = null)
        {
            _lock = syncLock ?? new object();
        }

        public bool HasPending
        {
            get
            {
                lock (_lock)
                {
                    return _hasPending;
                }
            }
        }

        public void ClearPending()
        {
            lock (_lock)
            {
                _hasPending = false;
                _pending = default;
            }
        }

        public Task<bool> EnqueueAndDrainAsync(
            TSnapshot snapshot,
            Func<TSnapshot, Task<bool>> executeSnapshotAsync,
            SemaphoreSlim gate = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(executeSnapshotAsync);

            TaskCompletionSource<bool> ownedCompletion = null;
            Task<bool> existingTask = null;

            lock (_lock)
            {
                _pending = snapshot;
                _hasPending = true;

                if (_isRunning)
                {
                    existingTask = _activeCompletion.Task;
                }
                else
                {
                    _isRunning = true;
                    _activeCompletion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    ownedCompletion = _activeCompletion;
                }
            }

            if (existingTask != null)
            {
                return existingTask;
            }

            return DrainOwnedAsync(ownedCompletion, executeSnapshotAsync, gate, cancellationToken);
        }

        private async Task<bool> DrainOwnedAsync(
            TaskCompletionSource<bool> completion,
            Func<TSnapshot, Task<bool>> executeSnapshotAsync,
            SemaphoreSlim gate,
            CancellationToken cancellationToken)
        {
            Exception failure = null;
            bool gateAcquired = false;
            bool lastResult = false;

            try
            {
                if (gate != null)
                {
                    await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                    gateAcquired = true;
                }

                while (true)
                {
                    TSnapshot next;
                    lock (_lock)
                    {
                        if (!_hasPending)
                        {
                            _isRunning = false;
                            if (ReferenceEquals(_activeCompletion, completion))
                            {
                                _activeCompletion = null;
                            }

                            return lastResult;
                        }

                        next = _pending;
                        _hasPending = false;
                        _pending = default;
                    }

                    bool shouldContinue = await executeSnapshotAsync(next).ConfigureAwait(false);
                    lastResult = shouldContinue;
                    if (!shouldContinue)
                    {
                        lock (_lock)
                        {
                            _hasPending = false;
                            _pending = default;
                            _isRunning = false;
                            if (ReferenceEquals(_activeCompletion, completion))
                            {
                                _activeCompletion = null;
                            }
                        }

                        return false;
                    }
                }
            }
            catch (Exception ex)
            {
                failure = ex;
                lock (_lock)
                {
                    _hasPending = false;
                    _pending = default;
                    _isRunning = false;
                    if (ReferenceEquals(_activeCompletion, completion))
                    {
                        _activeCompletion = null;
                    }
                }

                throw;
            }
            finally
            {
                if (gateAcquired)
                {
                    gate.Release();
                }

                if (failure is OperationCanceledException oce)
                {
                    completion.TrySetCanceled(oce.CancellationToken);
                }
                else if (failure != null)
                {
                    completion.TrySetException(failure);
                }
                else
                {
                    completion.TrySetResult(lastResult);
                }
            }
        }
    }
}
