using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace IslandOS.UI
{
    public interface IRecorderCameraOverlay : IDisposable
    {
        bool IsOpen { get; }
        Task<(bool Ok, string Error)> StartAsync();
    }

    /// <summary>
    /// Serializes camera overlay lifecycle transitions with a generation token so
    /// concurrent toggles or a recording stop during async startup never leak an overlay.
    /// </summary>
    public sealed class RecorderCameraCoordinator
    {
        private int _generation;
        private IRecorderCameraOverlay _activeOverlay;
        private IRecorderCameraOverlay _pendingOverlay;

        public bool IsOpen => _activeOverlay != null && _activeOverlay.IsOpen;
        public IRecorderCameraOverlay ActiveOverlay => _activeOverlay;

        public void InvalidateAndDispose()
        {
            _generation++;
            DisposeOverlay(ref _pendingOverlay);
            DisposeOverlay(ref _activeOverlay);
        }

        public async Task<(bool Ok, bool Enabled, string Message, bool WasSuperseded)> SetEnabledAsync(
            bool enable,
            Func<IRecorderCameraOverlay> factory)
        {
            int myGeneration = ++_generation;

            if (!enable)
            {
                DisposeOverlay(ref _pendingOverlay);
                DisposeOverlay(ref _activeOverlay);
                return (true, false, "Camera OFF", false);
            }

            if (_activeOverlay != null && _activeOverlay.IsOpen)
            {
                DisposeOverlay(ref _pendingOverlay);
                return (true, true, "Camera ON", false);
            }

            DisposeOverlay(ref _pendingOverlay);

            if (factory == null)
            {
                return (false, false, "Camera overlay unavailable.", false);
            }

            IRecorderCameraOverlay overlay = null;
            try
            {
                overlay = factory();
                _pendingOverlay = overlay;
                var (ok, err) = await overlay.StartAsync();

                if (ReferenceEquals(_pendingOverlay, overlay))
                {
                    _pendingOverlay = null;
                }

                if (myGeneration != _generation)
                {
                    try { overlay.Dispose(); } catch { }
                    return (false, IsOpen, "", true);
                }

                if (!ok)
                {
                    try { overlay.Dispose(); } catch { }
                    return (false, false, string.IsNullOrWhiteSpace(err) ? "Camera failed to start." : err, false);
                }

                DisposeOverlay(ref _activeOverlay);
                _activeOverlay = overlay;
                return (true, true, "Camera ON", false);
            }
            catch (Exception ex)
            {
                if (overlay != null && ReferenceEquals(_pendingOverlay, overlay))
                {
                    _pendingOverlay = null;
                }
                try { overlay?.Dispose(); } catch { }
                if (myGeneration != _generation)
                {
                    return (false, IsOpen, "", true);
                }
                return (false, false, $"Camera error: {ex.Message}", false);
            }
        }

        private static void DisposeOverlay(ref IRecorderCameraOverlay overlay)
        {
            var current = overlay;
            overlay = null;
            try { current?.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// Coordinates the native Rust MP4/WASAPI/RNNoise screen recorder, window enumeration,
    /// and local user-scoped CLI command pipe (`IslandOS.exe --cmd "<command>"`).
    /// </summary>
    public sealed class ScreenRecorderController : IDisposable, IAsyncDisposable
    {
        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int GetWindowTextLengthW(IntPtr hWnd);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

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

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        private const uint WDA_NONE = 0x00000000;
        private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;
        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000u;
        private const int ERROR_INSUFFICIENT_BUFFER = 122;
        private const int InitialPathBufferChars = 1024;
        private const int MaxPathBufferChars = 32768;

        internal static readonly TimeSpan DefaultStopTimeout = TimeSpan.FromSeconds(6);
        private static readonly TimeSpan PipeShutdownSyncTimeout = TimeSpan.FromMilliseconds(500);
        private static readonly TimeSpan PipeShutdownAsyncTimeout = TimeSpan.FromSeconds(2);

        internal const PipeOptions CommandPipeServerOptions =
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance | PipeOptions.CurrentUserOnly;
        internal const PipeOptions CommandPipeClientOptions =
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
        internal const TokenImpersonationLevel CommandPipeClientImpersonationLevel =
            TokenImpersonationLevel.Identification;

        private readonly object _lock = new object();
        private readonly Func<int> _isNativeRecording;
        private readonly Func<string> _getNativeLastError;
        private readonly Func<ulong> _getNativeElapsedMs;
        private readonly Func<int> _nativeStop;
        private readonly Func<string> _nativeGetLastError;
        private readonly TimeSpan _stopTimeout;
        private readonly object _shutdownStopLock = new object();
        private Task _shutdownStopTask;
        private CancellationTokenSource _pipeCts;
        private NamedPipeServerStream _pipeServer;
        private Task _pipeServerTask;
        private Task<(bool Ok, string OutputPath, string Error)> _inFlightStopTask;
        private int _disposed;

        public ScreenRecorderController()
            : this(
                () => NativeInterop.islandos_recorder_is_recording(),
                () => NativeInterop.GetRecorderLastError(),
                () => NativeInterop.islandos_recorder_get_elapsed_ms(),
                NativeInterop.islandos_recorder_stop,
                DefaultStopTimeout)
        {
        }

        internal ScreenRecorderController(
            Func<int> nativeStop,
            Func<string> nativeGetLastError,
            TimeSpan? stopTimeout = null)
            : this(
                () => NativeInterop.islandos_recorder_is_recording(),
                nativeGetLastError,
                () => NativeInterop.islandos_recorder_get_elapsed_ms(),
                nativeStop,
                stopTimeout)
        {
        }

        internal ScreenRecorderController(
            Func<int> isNativeRecording,
            Func<string> getNativeLastError,
            Func<ulong> getNativeElapsedMs,
            Func<int> nativeStop = null,
            TimeSpan? stopTimeout = null)
        {
            _isNativeRecording = isNativeRecording ?? (() => NativeInterop.islandos_recorder_is_recording());
            _getNativeLastError = getNativeLastError ?? (() => NativeInterop.GetRecorderLastError());
            _getNativeElapsedMs = getNativeElapsedMs ?? (() => NativeInterop.islandos_recorder_get_elapsed_ms());
            _nativeStop = nativeStop ?? NativeInterop.islandos_recorder_stop;
            _nativeGetLastError = _getNativeLastError;
            _stopTimeout = stopTimeout ?? DefaultStopTimeout;
        }

        public RecorderStateSnapshot State { get; } = new RecorderStateSnapshot();

        public static bool TryValidateStartPreconditions(
            bool isRecordingActive,
            bool isMicTestRunning,
            out string errorMessage)
        {
            if (isRecordingActive)
            {
                errorMessage = "A recording is already in progress.";
                return false;
            }

            if (isMicTestRunning)
            {
                errorMessage = "Wait for the mic test to finish before starting a recording.";
                return false;
            }

            errorMessage = "";
            return true;
        }

        public static Task<string> DispatchPipeCommandAsync(
            Func<Action, bool> tryEnqueue,
            Func<Task<string>> executeCommandAsync)
        {
            var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (tryEnqueue == null || executeCommandAsync == null)
            {
                tcs.TrySetResult("Error: UI dispatcher unavailable.");
                return tcs.Task;
            }

            bool enqueued;
            try
            {
                enqueued = tryEnqueue(async () =>
                {
                    try
                    {
                        string reply = await executeCommandAsync();
                        tcs.TrySetResult(reply ?? "OK");
                    }
                    catch (Exception ex)
                    {
                        tcs.TrySetResult($"Error: {ex.Message}");
                    }
                });
            }
            catch (Exception ex)
            {
                tcs.TrySetResult($"Error: {ex.Message}");
                return tcs.Task;
            }

            if (!enqueued)
            {
                tcs.TrySetResult("Error: UI dispatcher unavailable.");
            }

            return tcs.Task;
        }

        public static void SetExcludeFromCapture(IntPtr hwnd, bool exclude)
        {
            if (hwnd == IntPtr.Zero) return;
            try
            {
                SetWindowDisplayAffinity(hwnd, exclude ? WDA_EXCLUDEFROMCAPTURE : WDA_NONE);
            }
            catch { }
        }

        public Task<List<CapturableWindowInfo>> EnumerateCapturableWindowsAsync(
            IntPtr ownHwnd,
            CancellationToken cancellationToken = default)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromCanceled<List<CapturableWindowInfo>>(cancellationToken);
            }

            return Task.Run(() => EnumerateCapturableWindows(ownHwnd, cancellationToken), cancellationToken);
        }

        public List<CapturableWindowInfo> EnumerateCapturableWindows(
            IntPtr ownHwnd,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var results = new List<CapturableWindowInfo>();
            var processNameCache = new Dictionary<uint, string>();
            char[] pathBuffer = new char[InitialPathBufferChars];
            int currentPid = Environment.ProcessId;

            try
            {
                EnumWindows((hWnd, _) =>
                {
                    if (cancellationToken.IsCancellationRequested)
                        return false;

                    if (hWnd == IntPtr.Zero || hWnd == ownHwnd || !IsWindowVisible(hWnd))
                        return true;

                    int len = GetWindowTextLengthW(hWnd);
                    if (len <= 0) return true;

                    var sb = new StringBuilder(len + 1);
                    GetWindowTextW(hWnd, sb, sb.Capacity);
                    string title = sb.ToString().Trim();
                    if (string.IsNullOrEmpty(title) ||
                        string.Equals(title, "Program Manager", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }

                    if (!GetWindowRect(hWnd, out RECT rc) || (rc.Right - rc.Left) < 100 || (rc.Bottom - rc.Top) < 80)
                        return true;

                    GetWindowThreadProcessId(hWnd, out uint pid);
                    if (pid == (uint)currentPid) return true;

                    string procName = ResolveProcessNameCached(
                        pid,
                        processNameCache,
                        p => TryGetProcessName(p, pathBuffer));

                    results.Add(new CapturableWindowInfo
                    {
                        Hwnd = hWnd,
                        Title = title,
                        ProcessName = procName
                    });
                    return true;
                }, IntPtr.Zero);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch { }

            cancellationToken.ThrowIfCancellationRequested();

            results.Sort((a, b) => string.Compare(a.Title, b.Title, StringComparison.OrdinalIgnoreCase));
            return results;
        }

        internal static string ResolveProcessNameCached(
            uint pid,
            Dictionary<uint, string> cache,
            Func<uint, string> lookupProcessName)
        {
            if (pid == 0 || lookupProcessName == null)
            {
                return "";
            }

            if (cache != null && cache.TryGetValue(pid, out string cached))
            {
                return cached;
            }

            string resolved = "";
            try
            {
                resolved = lookupProcessName(pid) ?? "";
            }
            catch
            {
                resolved = "";
            }

            if (cache != null)
            {
                cache[pid] = resolved;
            }

            return resolved;
        }

        private static string TryGetProcessName(uint processId, char[] reusableBuffer)
        {
            if (processId == 0)
            {
                return "";
            }

            IntPtr hProcess = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, processId);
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
                    return Path.GetFileNameWithoutExtension(new string(buffer, 0, (int)size)) ?? "";
                }

                if (Marshal.GetLastWin32Error() == ERROR_INSUFFICIENT_BUFFER)
                {
                    buffer = new char[MaxPathBufferChars];
                    size = (uint)buffer.Length;
                    if (QueryFullProcessImageNameW(hProcess, 0, buffer, ref size) && size > 0)
                    {
                        return Path.GetFileNameWithoutExtension(new string(buffer, 0, (int)size)) ?? "";
                    }
                }

                return "";
            }
            catch
            {
                return "";
            }
            finally
            {
                _ = CloseHandle(hProcess);
            }
        }

        public (bool Ok, string OutputPath, string Error) StartRecording(IntPtr targetHwnd, uint fps = 30)
        {
            lock (_lock)
            {
                if (_inFlightStopTask != null)
                {
                    return (false, "", "Stopping previous recording...");
                }

                if (State.IsRecording)
                {
                    return (false, "", "A recording is already in progress.");
                }

                try
                {
                    string videosDir = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
                    string outputPath = ScreenRecorderPathHelper.BuildOutputFilePath(videosDir, DateTime.Now);
                    string dir = Path.GetDirectoryName(outputPath);
                    if (!string.IsNullOrEmpty(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }

                    int rc = NativeInterop.islandos_recorder_start(
                        outputPath,
                        State.CaptureMode == RecorderCaptureMode.Window ? targetHwnd : IntPtr.Zero,
                        fps,
                        State.MicEnabled ? 1 : 0,
                        State.SystemAudioEnabled ? 1 : 0,
                        State.NoiseCancellationEnabled ? 1 : 0);

                    if (rc != 0)
                    {
                        string err = NativeInterop.GetRecorderLastError();
                        if (string.IsNullOrWhiteSpace(err)) err = $"Recorder failed to start (code {rc}).";
                        State.StatusMessage = err;
                        return (false, "", err);
                    }

                    State.IsRecording = true;
                    State.IsPaused = false;
                    State.Elapsed = TimeSpan.Zero;
                    State.LastOutputPath = outputPath;
                    State.StatusMessage = "Recording...";
                    State.ResetSessionCaptionAudio();
                    try { NativeInterop.islandos_recorder_set_captions(State.CaptionsEnabled ? 1 : 0); } catch { }
                    return (true, outputPath, "");
                }
                catch (Exception ex)
                {
                    State.StatusMessage = $"Recorder error: {ex.Message}";
                    return (false, "", ex.Message);
                }
            }
        }

        public (bool Ok, string OutputPath, string Error) StopRecording()
        {
            return StopRecordingAsync().GetAwaiter().GetResult();
        }

        public Task<(bool Ok, string OutputPath, string Error)> StopRecordingAsync(CancellationToken cancellationToken = default)
        {
            Task<(bool Ok, string OutputPath, string Error)> stopTask;

            lock (_lock)
            {
                if (_inFlightStopTask != null)
                {
                    stopTask = _inFlightStopTask;
                }
                else if (!State.IsRecording)
                {
                    return Task.FromResult((true, State.LastOutputPath, ""));
                }
                else
                {
                    string outputPath = State.LastOutputPath;
                    stopTask = StopRecordingCoreAsync(outputPath);
                    if (!stopTask.IsCompleted)
                    {
                        _inFlightStopTask = stopTask;
                    }
                }
            }

            if (cancellationToken.CanBeCanceled)
            {
                return stopTask.WaitAsync(cancellationToken);
            }

            return stopTask;
        }

        private async Task<(bool Ok, string OutputPath, string Error)> StopRecordingCoreAsync(string outputPath)
        {
            try
            {
                Task<(int Rc, string Err)> nativeStopTask = Task.Run(() =>
                {
                    int rc = _nativeStop();
                    string err = _nativeGetLastError();
                    return (rc, err);
                });

                using var timeoutCts = new CancellationTokenSource(_stopTimeout);
                Task delayTask = Task.Delay(_stopTimeout, timeoutCts.Token);
                Task completed = await Task.WhenAny(nativeStopTask, delayTask).ConfigureAwait(false);

                if (completed != nativeStopTask)
                {
                    _ = nativeStopTask.ContinueWith(
                        static t => _ = t.Exception,
                        TaskContinuationOptions.OnlyOnFaulted);

                    const string timeoutError = "Timed out waiting for screen recorder to stop.";
                    lock (_lock)
                    {
                        State.IsRecording = false;
                        State.IsPaused = false;
                        State.StatusMessage = timeoutError;
                    }

                    return (false, outputPath, timeoutError);
                }

                timeoutCts.Cancel();
                var (rc, err) = await nativeStopTask.ConfigureAwait(false);
                if (rc != 0 && string.IsNullOrWhiteSpace(err))
                {
                    err = $"Recorder failed to stop cleanly (code {rc}).";
                }

                bool ok = rc == 0 && string.IsNullOrWhiteSpace(err);
                lock (_lock)
                {
                    State.IsRecording = false;
                    State.IsPaused = false;
                    State.StatusMessage = ok
                        ? $"Saved: {Path.GetFileName(outputPath)}"
                        : err;
                }

                return (ok, outputPath, err ?? "");
            }
            catch (Exception ex)
            {
                lock (_lock)
                {
                    State.IsRecording = false;
                    State.IsPaused = false;
                    State.StatusMessage = $"Stop error: {ex.Message}";
                }

                return (false, outputPath, ex.Message);
            }
            finally
            {
                lock (_lock)
                {
                    _inFlightStopTask = null;
                }
            }
        }

        /// <summary>
        /// Requests a best-effort stop and MP4 finalization bounded by <paramref name="timeout"/>,
        /// safe to invoke from Windows shutdown (<c>WM_QUERYENDSESSION</c>), <c>ProcessExit</c>,
        /// and unhandled-exception handlers without hanging indefinitely or deadlocking on re-entry.
        /// </summary>
        public bool TryStopRecordingWithTimeout(TimeSpan timeout)
        {
            if (!State.IsRecording)
            {
                return true;
            }

            Task stopTask;
            lock (_shutdownStopLock)
            {
                if (!State.IsRecording)
                {
                    return true;
                }

                if (_shutdownStopTask == null || _shutdownStopTask.IsCompleted)
                {
                    _shutdownStopTask = Task.Run(() =>
                    {
                        try
                        {
                            StopRecording();
                        }
                        catch
                        {
                            // Best-effort shutdown stop must never throw.
                        }
                    });
                }

                stopTask = _shutdownStopTask;
            }

            try
            {
                return stopTask.Wait(timeout);
            }
            catch
            {
                return false;
            }
        }

        public void SetPaused(bool paused)
        {
            lock (_lock)
            {
                if (!State.IsRecording) return;
                State.IsPaused = paused;
                try { NativeInterop.islandos_recorder_set_paused(paused ? 1 : 0); } catch { }
                State.StatusMessage = paused ? "Paused" : "Recording...";
            }
        }

        public void SetMicEnabled(bool enabled)
        {
            lock (_lock)
            {
                State.MicEnabled = enabled;
                State.UpdateSessionCaptionAudioFlag();
                if (State.IsRecording)
                {
                    try { NativeInterop.islandos_recorder_set_mic(enabled ? 1 : 0); } catch { }
                }
            }
        }

        public void SetSystemAudioEnabled(bool enabled)
        {
            lock (_lock)
            {
                State.SystemAudioEnabled = enabled;
                if (State.IsRecording)
                {
                    try { NativeInterop.islandos_recorder_set_system_audio(enabled ? 1 : 0); } catch { }
                }
            }
        }

        public void SetNoiseCancellationEnabled(bool enabled)
        {
            lock (_lock)
            {
                State.NoiseCancellationEnabled = enabled;
                if (State.IsRecording)
                {
                    try { NativeInterop.islandos_recorder_set_noise_cancellation(enabled ? 1 : 0); } catch { }
                }
            }
        }

        public void SetCaptionsEnabled(bool enabled)
        {
            lock (_lock)
            {
                State.CaptionsEnabled = enabled;
                State.UpdateSessionCaptionAudioFlag();
                if (State.IsRecording)
                {
                    try { NativeInterop.islandos_recorder_set_captions(enabled ? 1 : 0); } catch { }
                }
            }
        }

        public void SetAudioMode(RecorderAudioMode mode)
        {
            switch (mode)
            {
                case RecorderAudioMode.Both:
                    SetSystemAudioEnabled(true);
                    SetMicEnabled(true);
                    break;
                case RecorderAudioMode.SystemOnly:
                    SetSystemAudioEnabled(true);
                    SetMicEnabled(false);
                    break;
                case RecorderAudioMode.MicOnly:
                    SetSystemAudioEnabled(false);
                    SetMicEnabled(true);
                    break;
                case RecorderAudioMode.Silent:
                    SetSystemAudioEnabled(false);
                    SetMicEnabled(false);
                    break;
            }
        }

        public RecorderAudioMode GetCurrentAudioMode()
        {
            lock (_lock)
            {
                if (State.SystemAudioEnabled && State.MicEnabled) return RecorderAudioMode.Both;
                if (State.SystemAudioEnabled && !State.MicEnabled) return RecorderAudioMode.SystemOnly;
                if (!State.SystemAudioEnabled && State.MicEnabled) return RecorderAudioMode.MicOnly;
                return RecorderAudioMode.Silent;
            }
        }

        public Task<(bool Ok, string WavPath, string Error)> RunMicNoiseTestAsync(int durationMs = 4000)
        {
            bool ncEnabled = State.NoiseCancellationEnabled;
            string tempDir = Path.GetTempPath();
            string wavPath = Path.Combine(tempDir, $"IslandOS-MicTest-{(ncEnabled ? "NC" : "RAW")}-{DateTime.UtcNow.Ticks}.wav");
            return Task.Run(() =>
            {
                try
                {
                    foreach (string old in Directory.GetFiles(tempDir, "IslandOS-MicTest-*.wav"))
                    {
                        try { File.Delete(old); } catch { }
                    }
                }
                catch { }

                try
                {
                    int rc = NativeInterop.islandos_recorder_test_mic(wavPath, (uint)Math.Clamp(durationMs, 1000, 8000), ncEnabled ? 1 : 0);
                    if (rc != 0)
                    {
                        string err = NativeInterop.GetRecorderLastError();
                        if (string.IsNullOrWhiteSpace(err)) err = $"Mic test failed (code {rc}).";
                        return (false, "", err);
                    }
                    return (true, wavPath, "");
                }
                catch (Exception ex)
                {
                    return (false, "", ex.Message);
                }
            });
        }

        public TimeSpan RefreshElapsed()
        {
            if (!State.IsRecording) return State.Elapsed;
            try
            {
                if (_isNativeRecording() == 0)
                {
                    string err = _getNativeLastError();
                    if (!string.IsNullOrWhiteSpace(err))
                    {
                        State.StatusMessage = err;
                    }
                    return State.Elapsed;
                }

                ulong ms = _getNativeElapsedMs();
                State.Elapsed = TimeSpan.FromMilliseconds(ms);
            }
            catch { }
            return State.Elapsed;
        }

        public (bool IsRecording, string LastError) PollNativeStatus()
        {
            bool isRecording = false;
            string lastError = "";
            try
            {
                isRecording = _isNativeRecording() != 0;
                lastError = _getNativeLastError();
            }
            catch (Exception ex)
            {
                lastError = ex.Message;
            }
            return (isRecording, lastError);
        }

        // ====================================================================
        // USER-SCOPED NAMED PIPE FOR CLI COMMANDS (`IslandOS.exe --cmd "..."`)
        // ====================================================================
        public static string GetUserCommandPipeName()
        {
            string sid = Environment.UserName;
            if (OperatingSystem.IsWindows())
            {
                using WindowsIdentity identity = WindowsIdentity.GetCurrent();
                sid = identity?.User?.Value ?? Environment.UserName;
            }
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sid));
            return "IslandOS.RecorderCmd." + Convert.ToHexString(hash.AsSpan(0, 8));
        }

        public void StartCommandPipeServer(Func<string, Task<string>> onCommandReceived)
        {
            _ = StartCommandPipeServer(onCommandReceived, GetUserCommandPipeName());
        }

        internal bool StartCommandPipeServer(Func<string, Task<string>> onCommandReceived, string pipeName)
        {
            if (onCommandReceived == null || string.IsNullOrWhiteSpace(pipeName)) return false;

            CancellationTokenSource cts;
            NamedPipeServerStream server;
            lock (_lock)
            {
                if (Volatile.Read(ref _disposed) != 0 || _pipeCts != null) return false;

                try
                {
                    // Enforce single first-instance ownership restricted to the current user.
                    server = new NamedPipeServerStream(
                        pipeName,
                        PipeDirection.InOut,
                        maxNumberOfServerInstances: 1,
                        PipeTransmissionMode.Byte,
                        CommandPipeServerOptions,
                        inBufferSize: 4096,
                        outBufferSize: 4096);
                }
                catch (UnauthorizedAccessException)
                {
                    // Pipe is already owned by another instance or user; do not spin in a retry loop.
                    return false;
                }
                catch (IOException)
                {
                    // Pipe already exists or cannot be created; fail cleanly without retrying indefinitely.
                    return false;
                }

                cts = new CancellationTokenSource();
                _pipeCts = cts;
                _pipeServer = server;

                var ct = cts.Token;
                _pipeServerTask = Task.Run(async () =>
                {
                    try
                    {
                        while (!ct.IsCancellationRequested)
                        {
                            try
                            {
                                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);

                                using var reader = new StreamReader(server, Encoding.UTF8, false, 1024, leaveOpen: true);
                                using var writer = new StreamWriter(server, Encoding.UTF8, 1024, leaveOpen: true) { AutoFlush = true };

                                string line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                                if (!string.IsNullOrWhiteSpace(line) && line.Length <= 512)
                                {
                                    string reply = await onCommandReceived(line.Trim()).ConfigureAwait(false);
                                    await writer.WriteLineAsync(reply ?? "OK").ConfigureAwait(false);
                                    await writer.FlushAsync(ct).ConfigureAwait(false);

                                    // Wait briefly for the client to finish reading the reply and close its end
                                    // before calling Disconnect() (which discards unread pipe buffer bytes on Windows).
                                    using var drainCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                                    drainCts.CancelAfter(500);
                                    try
                                    {
                                        byte[] drainBuf = new byte[1];
                                        _ = await server.ReadAsync(drainBuf, drainCts.Token).ConfigureAwait(false);
                                    }
                                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                                    {
                                    }
                                    catch (IOException)
                                    {
                                    }
                                }
                            }
                            catch (OperationCanceledException)
                            {
                                break;
                            }
                            catch (ObjectDisposedException)
                            {
                                break;
                            }
                            catch (UnauthorizedAccessException)
                            {
                                break;
                            }
                            catch (IOException)
                            {
                                if (ct.IsCancellationRequested) break;
                            }
                            catch
                            {
                                if (ct.IsCancellationRequested) break;
                                try { await Task.Delay(250, ct).ConfigureAwait(false); } catch { break; }
                            }
                            finally
                            {
                                // Call Disconnect() unconditionally: on Windows, once a client closes its handle
                                // IsConnected can become false (PipeState.Broken) even though DisconnectNamedPipe()
                                // is still required before WaitForConnectionAsync() can accept the next client.
                                try { server.Disconnect(); }
                                catch (InvalidOperationException) { }
                                catch (IOException) { }
                            }
                        }
                    }
                    finally
                    {
                        lock (_lock)
                        {
                            if (ReferenceEquals(_pipeServer, server))
                            {
                                _pipeServer = null;
                            }
                            if (ReferenceEquals(_pipeCts, cts))
                            {
                                _pipeCts = null;
                                _pipeServerTask = null;
                            }
                        }
                        try { server.Dispose(); } catch { }
                        try { cts.Dispose(); } catch { }
                    }
                });
            }

            return true;
        }

        public static Task<(bool Ok, string Response)> SendCliCommandAsync(string commandText, int timeoutMs = 2500)
        {
            return SendCliCommandAsync(commandText, GetUserCommandPipeName(), timeoutMs);
        }

        internal static async Task<(bool Ok, string Response)> SendCliCommandAsync(string commandText, string pipeName, int timeoutMs = 2500)
        {
            if (string.IsNullOrWhiteSpace(commandText))
            {
                return (false, "Command is empty.");
            }

            try
            {
                using var client = new NamedPipeClientStream(
                    ".",
                    pipeName,
                    PipeDirection.InOut,
                    CommandPipeClientOptions,
                    CommandPipeClientImpersonationLevel);
                await client.ConnectAsync(timeoutMs).ConfigureAwait(false);

                using var writer = new StreamWriter(client, Encoding.UTF8, 1024, leaveOpen: true) { AutoFlush = true };
                using var reader = new StreamReader(client, Encoding.UTF8, false, 1024, leaveOpen: true);

                await writer.WriteLineAsync(commandText.Trim()).ConfigureAwait(false);
                string reply = await reader.ReadLineAsync().ConfigureAwait(false);
                return (true, reply ?? "OK");
            }
            catch (TimeoutException)
            {
                return (false, "IslandOS is not running.");
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
        }

        private (bool ShouldStopRecording, Task PipeServerTask) ReleasePipeResourcesAndCheckRecording()
        {
            CancellationTokenSource pipeCts;
            NamedPipeServerStream pipeServer;
            Task pipeServerTask;
            bool shouldStopRecording;

            lock (_lock)
            {
                pipeCts = _pipeCts;
                _pipeCts = null;
                pipeServer = _pipeServer;
                _pipeServer = null;
                pipeServerTask = _pipeServerTask;
                _pipeServerTask = null;
                shouldStopRecording = State.IsRecording || _inFlightStopTask != null;
            }

            try { pipeCts?.Cancel(); } catch { }
            try { pipeServer?.Dispose(); } catch { }

            return (shouldStopRecording, pipeServerTask);
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            var (shouldStopRecording, pipeServerTask) = ReleasePipeResourcesAndCheckRecording();
            if (pipeServerTask != null)
            {
                try
                {
                    await pipeServerTask.WaitAsync(PipeShutdownAsyncTimeout).ConfigureAwait(false);
                }
                catch
                {
                }
            }

            if (shouldStopRecording)
            {
                await StopRecordingAsync().ConfigureAwait(false);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            var (shouldStopRecording, pipeServerTask) = ReleasePipeResourcesAndCheckRecording();
            if (pipeServerTask != null)
            {
                try
                {
                    pipeServerTask.Wait(PipeShutdownSyncTimeout);
                }
                catch
                {
                }
            }

            if (shouldStopRecording)
            {
                Task stopTask = StopRecordingAsync();
                _ = stopTask.ContinueWith(
                    static t => _ = t.Exception,
                    TaskContinuationOptions.OnlyOnFaulted);
            }
        }
    }
}
