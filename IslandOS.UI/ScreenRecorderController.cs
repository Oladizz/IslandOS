using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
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
    public sealed class ScreenRecorderController : IDisposable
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

        private readonly object _lock = new object();
        private CancellationTokenSource _pipeCts;
        private bool _disposed;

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
            lock (_lock)
            {
                if (!State.IsRecording)
                {
                    return (true, State.LastOutputPath, "");
                }

                try
                {
                    NativeInterop.islandos_recorder_stop();
                    string err = NativeInterop.GetRecorderLastError();
                    State.IsRecording = false;
                    State.IsPaused = false;
                    State.StatusMessage = string.IsNullOrWhiteSpace(err)
                        ? $"Saved: {Path.GetFileName(State.LastOutputPath)}"
                        : err;
                    return (string.IsNullOrWhiteSpace(err), State.LastOutputPath, err);
                }
                catch (Exception ex)
                {
                    State.IsRecording = false;
                    State.IsPaused = false;
                    State.StatusMessage = $"Stop error: {ex.Message}";
                    return (false, State.LastOutputPath, ex.Message);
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
            string sid = WindowsIdentity.GetCurrent()?.User?.Value ?? Environment.UserName;
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sid));
            return "IslandOS.RecorderCmd." + Convert.ToHexString(hash.AsSpan(0, 8));
        }

        public void StartCommandPipeServer(Func<string, Task<string>> onCommandReceived)
        {
            if (_pipeCts != null || onCommandReceived == null) return;
            _pipeCts = new CancellationTokenSource();
            var ct = _pipeCts.Token;
            string pipeName = GetUserCommandPipeName();

            _ = Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested)
                {
                    NamedPipeServerStream server = null;
                    try
                    {
                        var pipeSecurity = BuildCurrentUserPipeSecurity();
                        server = NamedPipeServerStreamAcl.Create(
                            pipeName,
                            PipeDirection.InOut,
                            maxNumberOfServerInstances: 1,
                            PipeTransmissionMode.Byte,
                            PipeOptions.Asynchronous,
                            inBufferSize: 4096,
                            outBufferSize: 4096,
                            pipeSecurity);

                        await server.WaitForConnectionAsync(ct).ConfigureAwait(false);

                        using var reader = new StreamReader(server, Encoding.UTF8, false, 1024, leaveOpen: true);
                        using var writer = new StreamWriter(server, Encoding.UTF8, 1024, leaveOpen: true) { AutoFlush = true };

                        string line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                        if (!string.IsNullOrWhiteSpace(line) && line.Length <= 512)
                        {
                            string reply = await onCommandReceived(line.Trim()).ConfigureAwait(false);
                            await writer.WriteLineAsync(reply ?? "OK").ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch
                    {
                        try { await Task.Delay(250, ct).ConfigureAwait(false); } catch { break; }
                    }
                    finally
                    {
                        try { server?.Dispose(); } catch { }
                    }
                }
            }, ct);
        }

        public static async Task<(bool Ok, string Response)> SendCliCommandAsync(string commandText, int timeoutMs = 2500)
        {
            if (string.IsNullOrWhiteSpace(commandText))
            {
                return (false, "Command is empty.");
            }

            try
            {
                string pipeName = GetUserCommandPipeName();
                using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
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

        private static PipeSecurity BuildCurrentUserPipeSecurity()
        {
            var security = new PipeSecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

            var currentUser = WindowsIdentity.GetCurrent()?.User;
            if (currentUser != null)
            {
                security.AddAccessRule(new PipeAccessRule(currentUser, PipeAccessRights.FullControl, AccessControlType.Allow));
            }
            security.AddAccessRule(new PipeAccessRule(
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                PipeAccessRights.FullControl,
                AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(
                new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
                PipeAccessRights.FullControl,
                AccessControlType.Deny));

            return security;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            try { _pipeCts?.Cancel(); } catch { }
            try { _pipeCts?.Dispose(); } catch { }
            _pipeCts = null;

            if (State.IsRecording)
            {
                StopRecording();
            }
        }
    }
}
