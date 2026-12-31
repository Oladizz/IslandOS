using System;
using System.Collections.Generic;
using System.Diagnostics;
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

        internal static readonly TimeSpan DefaultStopTimeout = TimeSpan.FromSeconds(6);

        private readonly object _lock = new object();
        private readonly Func<int> _nativeStop;
        private readonly Func<string> _nativeGetLastError;
        private readonly TimeSpan _stopTimeout;
        private CancellationTokenSource _pipeCts;
        private NamedPipeServerStream _pipeServer;
        private Task<(bool Ok, string OutputPath, string Error)> _inFlightStopTask;
        private int _disposed;

        public ScreenRecorderController()
            : this(
                NativeInterop.islandos_recorder_stop,
                NativeInterop.GetRecorderLastError,
                DefaultStopTimeout)
        {
        }

        internal ScreenRecorderController(
            Func<int> nativeStop,
            Func<string> nativeGetLastError,
            TimeSpan? stopTimeout = null)
        {
            _nativeStop = nativeStop ?? NativeInterop.islandos_recorder_stop;
            _nativeGetLastError = nativeGetLastError ?? NativeInterop.GetRecorderLastError;
            _stopTimeout = stopTimeout ?? DefaultStopTimeout;
        }

        public RecorderStateSnapshot State { get; } = new RecorderStateSnapshot();

        public static void SetExcludeFromCapture(IntPtr hwnd, bool exclude)
        {
            if (hwnd == IntPtr.Zero) return;
            try
            {
                SetWindowDisplayAffinity(hwnd, exclude ? WDA_EXCLUDEFROMCAPTURE : WDA_NONE);
            }
            catch { }
        }

        public List<CapturableWindowInfo> EnumerateCapturableWindows(IntPtr ownHwnd)
        {
            var results = new List<CapturableWindowInfo>();
            int currentPid = Environment.ProcessId;

            try
            {
                EnumWindows((hWnd, _) =>
                {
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

                    string procName = "";
                    try
                    {
                        using var p = Process.GetProcessById((int)pid);
                        procName = p.ProcessName;
                    }
                    catch { }

                    results.Add(new CapturableWindowInfo
                    {
                        Hwnd = hWnd,
                        Title = title,
                        ProcessName = procName
                    });
                    return true;
                }, IntPtr.Zero);
            }
            catch { }

            results.Sort((a, b) => string.Compare(a.Title, b.Title, StringComparison.OrdinalIgnoreCase));
            return results;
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
                ulong ms = NativeInterop.islandos_recorder_get_elapsed_ms();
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
                isRecording = NativeInterop.islandos_recorder_is_recording() != 0;
                lastError = NativeInterop.GetRecorderLastError();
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
            StartCommandPipeServer(onCommandReceived, GetUserCommandPipeName());
        }

        internal void StartCommandPipeServer(Func<string, Task<string>> onCommandReceived, string pipeName)
        {
            if (onCommandReceived == null || string.IsNullOrWhiteSpace(pipeName)) return;

            CancellationTokenSource cts;
            NamedPipeServerStream server;
            lock (_lock)
            {
                if (Volatile.Read(ref _disposed) != 0 || _pipeCts != null) return;

                try
                {
                    // Enforce single first-instance ownership restricted to the current user.
                    server = new NamedPipeServerStream(
                        pipeName,
                        PipeDirection.InOut,
                        maxNumberOfServerInstances: 1,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance | PipeOptions.CurrentUserOnly,
                        inBufferSize: 4096,
                        outBufferSize: 4096);
                }
                catch (UnauthorizedAccessException)
                {
                    // Pipe is already owned by another instance or user; do not spin in a retry loop.
                    return;
                }
                catch (IOException)
                {
                    // Pipe already exists or cannot be created; fail cleanly without retrying indefinitely.
                    return;
                }

                cts = new CancellationTokenSource();
                _pipeCts = cts;
                _pipeServer = server;
            }

            var ct = cts.Token;
            _ = Task.Run(async () =>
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
                            try { server.Disconnect(); } catch (InvalidOperationException) { } catch (IOException) { }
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
                    }
                    try { server.Dispose(); } catch { }
                }
            }, ct);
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
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly,
                    TokenImpersonationLevel.Identification);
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

        private bool ReleasePipeResourcesAndCheckRecording()
        {
            CancellationTokenSource pipeCts;
            NamedPipeServerStream pipeServer;
            bool shouldStopRecording;

            lock (_lock)
            {
                pipeCts = _pipeCts;
                _pipeCts = null;
                pipeServer = _pipeServer;
                _pipeServer = null;
                shouldStopRecording = State.IsRecording || _inFlightStopTask != null;
            }

            try { pipeCts?.Cancel(); } catch { }
            try { pipeServer?.Dispose(); } catch { }
            try { pipeCts?.Dispose(); } catch { }

            return shouldStopRecording;
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            bool shouldStopRecording = ReleasePipeResourcesAndCheckRecording();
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

            bool shouldStopRecording = ReleasePipeResourcesAndCheckRecording();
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
