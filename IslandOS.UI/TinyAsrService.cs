using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace IslandOS.UI
{
    public sealed class TinyAsrStatusSnapshot
    {
        public bool ModelsDownloaded { get; init; }
        public bool ModelsLoaded { get; init; }
        public bool IsDownloading { get; init; }
        public int DownloadPercent { get; init; }
        public bool IsListening { get; init; }
        public bool IsAssistantMode { get; init; }
        public string LivePartialText { get; init; } = "";
        public string StatusMessage { get; init; } = "TinyASR ready to download (~34 MB)";
    }

    internal interface ITinyAsrNativeBridge
    {
        int LoadModels(string asrPath, string vadPath, uint threads);
        int UnloadModels();
        int SetNoiseCancellation(int enabled);
        int DictationStart(string lang, int autoStopOnSilence);
        int DictationPoll(byte[] committedBuf, UIntPtr committedMax, byte[] partialBuf, UIntPtr partialMax, out int isActive, out int eouTriggered);
        int DictationStop(byte[] finalBuf, UIntPtr finalMax);
        int TranscribeRecordingToSrt(string srtPath, string lang);
        string GetLastError();
    }

    internal sealed class DefaultTinyAsrNativeBridge : ITinyAsrNativeBridge
    {
        public static readonly DefaultTinyAsrNativeBridge Instance = new DefaultTinyAsrNativeBridge();

        public int LoadModels(string asrPath, string vadPath, uint threads) =>
            NativeInterop.islandos_asr_load_models(asrPath, vadPath, threads);

        public int UnloadModels() => NativeInterop.islandos_asr_unload_models();

        public int SetNoiseCancellation(int enabled) =>
            NativeInterop.islandos_asr_set_noise_cancellation(enabled);

        public int DictationStart(string lang, int autoStopOnSilence) =>
            NativeInterop.islandos_asr_dictation_start(lang, autoStopOnSilence);

        public int DictationPoll(byte[] committedBuf, UIntPtr committedMax, byte[] partialBuf, UIntPtr partialMax, out int isActive, out int eouTriggered) =>
            NativeInterop.islandos_asr_dictation_poll(committedBuf, committedMax, partialBuf, partialMax, out isActive, out eouTriggered);

        public int DictationStop(byte[] finalBuf, UIntPtr finalMax) =>
            NativeInterop.islandos_asr_dictation_stop(finalBuf, finalMax);

        public int TranscribeRecordingToSrt(string srtPath, string lang) =>
            NativeInterop.islandos_asr_transcribe_recording_to_srt(srtPath, lang);

        public string GetLastError() => NativeInterop.GetAsrLastError();
    }

    /// <summary>
    /// Manages Telegram TinyASR offline speech-to-text models (~34 MB total),
    /// live dictation with Unicode SendInput typing, video .srt caption generation,
    /// text-field focus detection for Smart Pill / Auto-Listen modes, and safe app launching.
    /// </summary>
    public sealed class TinyAsrService : IDisposable
    {
        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO lpgui);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int GetClassName(IntPtr hWnd, ref char lpClassName, int nMaxCount);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool LockWorkStation();

        [StructLayout(LayoutKind.Sequential)]
        private struct GUITHREADINFO
        {
            public int cbSize;
            public uint flags;
            public IntPtr hwndActive;
            public IntPtr hwndFocus;
            public IntPtr hwndCapture;
            public IntPtr hwndMenuOwner;
            public IntPtr hwndMoveSize;
            public IntPtr hwndCaret;
            public RECT rcCaret;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left, Top, Right, Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT
        {
            public uint type;
            public InputUnion U;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct InputUnion
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT
        {
            public int dx, dy;
            public uint mouseData, dwFlags, time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KEYBDINPUT
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        private const uint INPUT_KEYBOARD = 1;
        private const uint KEYEVENTF_KEYUP = 0x0002;
        private const uint KEYEVENTF_UNICODE = 0x0004;
        private const int GWL_STYLE = -16;
        private const int ES_PASSWORD = 0x0020;

        private static readonly Lazy<HttpClient> SharedHttp = new Lazy<HttpClient>(() => CreateHttpClient(useProxy: true));
        private static readonly Lazy<HttpClient> DirectHttp = new Lazy<HttpClient>(() => CreateHttpClient(useProxy: false));

        public const long DefaultIdleUnloadMs = 180_000;

        private readonly ITinyAsrNativeBridge _native;
        private readonly Func<long> _tickProvider;
        private readonly Func<bool> _areModelsDownloaded;
        private readonly Func<string> _modelsDirProvider;
        private readonly Func<string, string, string, int, int, CancellationToken, Task> _downloadFileAsync;
        private readonly SemaphoreSlim _downloadGate = new SemaphoreSlim(1, 1);
        private readonly byte[] _committedBuf = new byte[8192];
        private readonly byte[] _partialBuf = new byte[4096];
        private volatile bool _modelsLoaded;
        private volatile bool _noiseCancellationEnabled = true;
        private volatile bool _isDownloading;
        private int _downloadPct;
        private volatile bool _isListening;
        private bool _isAssistantMode;
        private int _activeCaptionJobs;
        private long _lastActivityTick;
        private string _livePartial = "";
        private string _statusMessage = "";
        private bool _disposed;

        public event Action<TinyAsrStatusSnapshot> StatusChanged;

        public TinyAsrService()
            : this(DefaultTinyAsrNativeBridge.Instance, null, null, null, null)
        {
        }

        internal TinyAsrService(
            ITinyAsrNativeBridge nativeBridge,
            Func<long> tickProvider = null,
            Func<bool> areModelsDownloaded = null,
            Func<string> modelsDirProvider = null,
            Func<string, string, string, int, int, CancellationToken, Task> downloadFileAsync = null)
        {
            _native = nativeBridge ?? DefaultTinyAsrNativeBridge.Instance;
            _tickProvider = tickProvider ?? (() => Environment.TickCount64);
            _areModelsDownloaded = areModelsDownloaded ?? AreModelsDownloaded;
            _modelsDirProvider = modelsDirProvider ?? GetModelsDirectory;
            _downloadFileAsync = downloadFileAsync ?? DownloadVerifyAndGunzipAsync;

            bool downloaded = _areModelsDownloaded();
            _statusMessage = downloaded
                ? "Offline · Ready"
                : "34 MB offline voice model";
        }

        private static HttpClient CreateHttpClient(bool useProxy)
        {
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = true,
                MaxAutomaticRedirections = 10,
                UseProxy = useProxy,
                ConnectTimeout = TimeSpan.FromSeconds(15)
            };
            var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(5) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("IslandOS/TinyASR");
            return client;
        }

        public static string GetModelsDirectory()
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(localAppData, "IslandOS", "Models", "TinyASR");
        }

        public static string GetAsrModelPath() => Path.Combine(GetModelsDirectory(), TinyAsrModelCatalog.EnglishPackFileName);
        public static string GetVadModelPath() => Path.Combine(GetModelsDirectory(), TinyAsrModelCatalog.VadFileName);

        public static bool AreModelsDownloaded()
        {
            try
            {
                string asr = GetAsrModelPath();
                string vad = GetVadModelPath();
                return File.Exists(asr) && new FileInfo(asr).Length > 10_000_000 &&
                       File.Exists(vad) && new FileInfo(vad).Length > 500_000;
            }
            catch
            {
                return false;
            }
        }

        public bool IsLoaded => _modelsLoaded;
        public bool IsListening => _isListening;
        public bool IsAssistantMode => _isAssistantMode;
        public bool IsGeneratingCaptions => Volatile.Read(ref _activeCaptionJobs) > 0;
        public long LastActivityTick => Interlocked.Read(ref _lastActivityTick);

        public void TouchActivity()
        {
            Interlocked.Exchange(ref _lastActivityTick, _tickProvider());
        }

        public bool IsIdlePastThreshold(long nowTick, long idleThresholdMs = DefaultIdleUnloadMs, long externalLastActivityTick = 0)
        {
            if (!_modelsLoaded || _isListening || _isDownloading || Volatile.Read(ref _activeCaptionJobs) > 0)
            {
                return false;
            }

            long lastActiveTick = Math.Max(externalLastActivityTick, LastActivityTick);
            return lastActiveTick > 0 && (nowTick - lastActiveTick) >= idleThresholdMs;
        }

        public bool NoiseCancellationEnabled
        {
            get => _noiseCancellationEnabled;
            set
            {
                _noiseCancellationEnabled = value;
                if (_modelsLoaded)
                {
                    try { _native.SetNoiseCancellation(value ? 1 : 0); } catch { }
                }
            }
        }

        public bool TryUnloadModelsIfIdle()
        {
            if (_isListening || _isDownloading || Volatile.Read(ref _activeCaptionJobs) > 0 || !_modelsLoaded)
            {
                return false;
            }

            try
            {
                if (_native.UnloadModels() != 0)
                {
                    _modelsLoaded = false;
                    Interlocked.Exchange(ref _lastActivityTick, 0);
                    _statusMessage = _areModelsDownloaded()
                        ? "Offline · Ready"
                        : "34 MB offline voice model";
                    Publish();
                    return true;
                }
            }
            catch { }

            return false;
        }

        public TinyAsrStatusSnapshot GetSnapshot() => new TinyAsrStatusSnapshot
        {
            ModelsDownloaded = _areModelsDownloaded(),
            ModelsLoaded = _modelsLoaded,
            IsDownloading = _isDownloading,
            DownloadPercent = _downloadPct,
            IsListening = _isListening,
            IsAssistantMode = _isAssistantMode,
            LivePartialText = _livePartial,
            StatusMessage = _statusMessage
        };

        public async Task<(bool Ok, string Message)> EnsureModelsReadyAsync(CancellationToken ct = default)
        {
            if (_modelsLoaded)
            {
                TouchActivity();
                return (true, "Offline · Ready");
            }

            if (!_areModelsDownloaded())
            {
                var dl = await DownloadModelsAsync(ct).ConfigureAwait(false);
                if (!dl.Ok) return dl;
                if (_modelsLoaded)
                {
                    TouchActivity();
                    return dl;
                }
            }

            return await Task.Run(() =>
            {
                UpdateStatus("Loading voice model...");
                string dir = _modelsDirProvider();
                int rc = _native.LoadModels(
                    Path.Combine(dir, TinyAsrModelCatalog.EnglishPackFileName),
                    Path.Combine(dir, TinyAsrModelCatalog.VadFileName),
                    2);
                if (rc != 0)
                {
                    string err = _native.GetLastError();
                    if (string.IsNullOrWhiteSpace(err)) err = $"Failed to load voice model (code {rc}).";
                    UpdateStatus(err);
                    return (false, err);
                }

                _modelsLoaded = true;
                TouchActivity();
                UpdateStatus("Offline · Ready");
                return (true, "Offline · Ready");
            }, ct).ConfigureAwait(false);
        }

        public async Task<(bool Ok, string Message)> DownloadModelsAsync(CancellationToken ct = default)
        {
            if (!await _downloadGate.WaitAsync(0, ct).ConfigureAwait(false))
            {
                return (false, "Download already in progress...");
            }

            _isDownloading = true;
            _downloadPct = 0;
            try
            {
                string dir = _modelsDirProvider();
                Directory.CreateDirectory(dir);
                string vadPath = Path.Combine(dir, TinyAsrModelCatalog.VadFileName);
                string asrPath = Path.Combine(dir, TinyAsrModelCatalog.EnglishPackFileName);

                UpdateStatus("Downloading Silero VAD (1.9 MB)...");
                await _downloadFileAsync(
                    TinyAsrModelCatalog.VadGzipUrl,
                    TinyAsrModelCatalog.VadGzipSha256,
                    vadPath,
                    0,
                    10,
                    ct).ConfigureAwait(false);

                UpdateStatus("Downloading Telegram TinyASR English pack (32 MB)...");
                await _downloadFileAsync(
                    TinyAsrModelCatalog.EnglishPackGzipUrl,
                    TinyAsrModelCatalog.EnglishPackGzipSha256,
                    asrPath,
                    10,
                    85,
                    ct).ConfigureAwait(false);

                _downloadPct = 98;
                UpdateStatus("Loading TinyASR model...");
                int rc = _native.LoadModels(asrPath, vadPath, 2);
                if (rc != 0)
                {
                    string err = _native.GetLastError();
                    if (string.IsNullOrWhiteSpace(err)) err = $"TinyASR load error ({rc}).";
                    UpdateStatus(err);
                    return (false, err);
                }

                _modelsLoaded = true;
                TouchActivity();
                _downloadPct = 100;
                UpdateStatus("Offline · Ready");
                return (true, "Offline · Ready");
            }
            catch (Exception ex)
            {
                string msg = $"TinyASR download failed: {ex.Message}";
                UpdateStatus(msg);
                return (false, msg);
            }
            finally
            {
                _isDownloading = false;
                Publish();
                _downloadGate.Release();
            }
        }

        private async Task DownloadVerifyAndGunzipAsync(
            string url,
            string expectedSha256,
            string finalPath,
            int pctBase,
            int pctSpan,
            CancellationToken ct)
        {
            string gzTemp = finalPath + ".gz.tmp";
            string rawTemp = finalPath + ".tmp";

            try
            {
                using var resp = await SendWithFallbackAsync(url, ct).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();

                long? totalBytes = resp.Content.Headers.ContentLength;
                if (totalBytes.HasValue && totalBytes.Value > TinyAsrModelCatalog.MaxModelGzipBytes)
                {
                    throw new InvalidOperationException("Model download exceeds size limit.");
                }

                await using (var input = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                await using (var output = new FileStream(gzTemp, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true))
                using (var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                {
                    byte[] buf = new byte[65536];
                    long received = 0;
                    int lastPct = -1;
                    int read;
                    while ((read = await input.ReadAsync(buf, 0, buf.Length, ct).ConfigureAwait(false)) > 0)
                    {
                        received += read;
                        if (received > TinyAsrModelCatalog.MaxModelGzipBytes)
                        {
                            throw new InvalidOperationException("Model download exceeds size limit.");
                        }
                        await output.WriteAsync(buf, 0, read, ct).ConfigureAwait(false);
                        sha.AppendData(buf, 0, read);

                        if (totalBytes.HasValue && totalBytes.Value > 0)
                        {
                            int pct = pctBase + (int)Math.Clamp((received * pctSpan) / totalBytes.Value, 0, pctSpan);
                            if (pct >= lastPct + 3)
                            {
                                lastPct = pct;
                                _downloadPct = pct;
                                UpdateStatus($"Downloading TinyASR... {pct}%");
                            }
                        }
                    }

                    string actualSha = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
                    if (!string.Equals(actualSha, expectedSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException("TinyASR SHA-256 checksum mismatch.");
                    }
                }

                // Decompress gzip into rawTemp and atomically move into place
                await using (var gzIn = new FileStream(gzTemp, FileMode.Open, FileAccess.Read, FileShare.Read))
                await using (var gzip = new GZipStream(gzIn, CompressionMode.Decompress))
                await using (var rawOut = new FileStream(rawTemp, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true))
                {
                    await gzip.CopyToAsync(rawOut, ct).ConfigureAwait(false);
                }

                File.Move(rawTemp, finalPath, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(gzTemp)) File.Delete(gzTemp); } catch { }
                try { if (File.Exists(rawTemp)) File.Delete(rawTemp); } catch { }
            }
        }

        private static async Task<HttpResponseMessage> SendWithFallbackAsync(string url, CancellationToken ct)
        {
            try
            {
                return await SharedHttp.Value.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException)
            {
                return await DirectHttp.Value.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            }
        }

        public async Task<(bool Ok, string Message)> StartListeningAsync(bool assistantMode, bool autoStopOnSilence)
        {
            if (_isListening) return (true, "Already listening.");

            var ready = await EnsureModelsReadyAsync().ConfigureAwait(false);
            if (!ready.Ok) return ready;

            try { _native.SetNoiseCancellation(_noiseCancellationEnabled ? 1 : 0); } catch { }

            int rc = _native.DictationStart(
                TinyAsrModelCatalog.DefaultLanguageCode,
                autoStopOnSilence ? 1 : 0);

            if (rc != 0)
            {
                TouchActivity();
                string err = _native.GetLastError();
                if (string.IsNullOrWhiteSpace(err)) err = $"Could not start mic listening ({rc}).";
                UpdateStatus(err);
                return (false, err);
            }

            _isListening = true;
            _isAssistantMode = assistantMode;
            _livePartial = "";
            TouchActivity();
            UpdateStatus(assistantMode ? "Listening for command..." : "Listening...");
            return (true, _statusMessage);
        }

        public (string Committed, string Partial, bool IsActive, bool EouTriggered) PollListening()
        {
            if (!_isListening) return ("", "", false, false);

            Array.Clear(_committedBuf, 0, _committedBuf.Length);
            Array.Clear(_partialBuf, 0, _partialBuf.Length);

            int rc = _native.DictationPoll(
                _committedBuf, (UIntPtr)_committedBuf.Length,
                _partialBuf, (UIntPtr)_partialBuf.Length,
                out int isActive,
                out int eouTriggered);

            if (rc != 0) return ("", "", false, false);

            string committed = ReadNullTerminatedUtf8(_committedBuf);
            string partial = ReadNullTerminatedUtf8(_partialBuf);
            _livePartial = partial;
            return (committed, partial, isActive != 0, eouTriggered != 0);
        }

        public string StopListening()
        {
            if (!_isListening) return "";
            _isListening = false;
            _livePartial = "";

            Array.Clear(_committedBuf, 0, _committedBuf.Length);
            _native.DictationStop(_committedBuf, (UIntPtr)_committedBuf.Length);
            string finalText = ReadNullTerminatedUtf8(_committedBuf);
            TouchActivity();
            UpdateStatus("Offline · Ready");
            return finalText;
        }

        public async Task<(bool Ok, string SrtPath, string Message)> GenerateRecordingCaptionsAsync(string mp4Path)
        {
            if (string.IsNullOrWhiteSpace(mp4Path))
            {
                return (false, "", "No recording file path.");
            }

            Interlocked.Increment(ref _activeCaptionJobs);
            try
            {
                var ready = await EnsureModelsReadyAsync().ConfigureAwait(false);
                if (!ready.Ok) return (false, "", ready.Message);

                string srtPath = Path.ChangeExtension(mp4Path, ".srt");
                return await Task.Run(() =>
                {
                    int rc = _native.TranscribeRecordingToSrt(
                        srtPath,
                        TinyAsrModelCatalog.DefaultLanguageCode);

                    if (rc != 0)
                    {
                        string err = _native.GetLastError();
                        if (string.IsNullOrWhiteSpace(err)) err = $"Caption generation skipped ({rc}).";
                        return (false, "", err);
                    }

                    return (true, srtPath, $"Saved captions: {Path.GetFileName(srtPath)}");
                }).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref _activeCaptionJobs);
                if (_modelsLoaded)
                {
                    TouchActivity();
                }
            }
        }

        /// <summary>
        /// Injects dictated Unicode text directly into the currently focused window via SendInput.
        /// Never touches or overwrites the user's clipboard.
        /// </summary>
        public static void TypeTextIntoFocusedWindow(string text)
        {
            if (string.IsNullOrEmpty(text)) return;

            var inputs = new List<INPUT>(text.Length * 2);
            foreach (char ch in text)
            {
                if (ch == '\r') continue;
                inputs.Add(new INPUT
                {
                    type = INPUT_KEYBOARD,
                    U = new InputUnion
                    {
                        ki = new KEYBDINPUT { wVk = 0, wScan = ch, dwFlags = KEYEVENTF_UNICODE }
                    }
                });
                inputs.Add(new INPUT
                {
                    type = INPUT_KEYBOARD,
                    U = new InputUnion
                    {
                        ki = new KEYBDINPUT { wVk = 0, wScan = ch, dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP }
                    }
                });
            }

            if (inputs.Count > 0)
            {
                SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<INPUT>());
            }
        }

        /// <summary>
        /// Lightweight check whether an external window currently has a non-password editable text caret focused.
        /// Used for Smart Pill Mic Prompt and Auto-Listen on Text Focus modes.
        /// </summary>
        public static (bool IsTextFieldFocused, IntPtr FocusedWindow) DetectExternalTextInputFocus(IntPtr islandHwnd)
        {
            try
            {
                IntPtr fg = GetForegroundWindow();
                if (fg == IntPtr.Zero || fg == islandHwnd) return (false, IntPtr.Zero);

                uint tid = GetWindowThreadProcessId(fg, out _);
                if (tid == 0) return (false, IntPtr.Zero);

                var info = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
                if (!GetGUIThreadInfo(tid, ref info)) return (false, IntPtr.Zero);

                IntPtr focusHwnd = info.hwndFocus != IntPtr.Zero ? info.hwndFocus : fg;
                bool hasCaret = info.hwndCaret != IntPtr.Zero ||
                                (info.rcCaret.Right > info.rcCaret.Left || info.rcCaret.Bottom > info.rcCaret.Top);

                Span<char> classNameBuffer = stackalloc char[128];
                int len = GetClassName(focusHwnd, ref MemoryMarshal.GetReference(classNameBuffer), classNameBuffer.Length);
                ReadOnlySpan<char> cls = len > 0
                    ? classNameBuffer.Slice(0, Math.Min(len, classNameBuffer.Length))
                    : ReadOnlySpan<char>.Empty;

                // Skip password fields on classic Win32 Edit controls
                if (cls.Equals("Edit".AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    int style = GetWindowLong(focusHwnd, GWL_STYLE);
                    if ((style & ES_PASSWORD) != 0) return (false, IntPtr.Zero);
                    return (true, focusHwnd);
                }

                if (cls.Contains("RichEdit".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                    cls.Contains("TextBox".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                    cls.Contains("Scintilla".AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    return (true, focusHwnd);
                }

                // Modern apps (Chrome, Edge, VS Code, Telegram, WhatsApp, WinUI) expose an active caret
                if (hasCaret)
                {
                    return (true, focusHwnd);
                }

                return (false, IntPtr.Zero);
            }
            catch
            {
                return (false, IntPtr.Zero);
            }
        }

        public static void TriggerLockWorkstation()
        {
            try { LockWorkStation(); } catch { }
        }

        /// <summary>
        /// Resolves the active external application (falling back to the previous foreground HWND
        /// captured before the island took focus) for context commands like "record this" / "allow this".
        /// </summary>
        public static (IntPtr Hwnd, uint Pid, string ExePath, string WindowTitle) GetActiveExternalAppInfo(
            IntPtr islandHwnd,
            IntPtr fallbackHwnd)
        {
            try
            {
                IntPtr target = GetForegroundWindow();
                if (target == IntPtr.Zero || target == islandHwnd)
                {
                    target = fallbackHwnd;
                }
                if (target == IntPtr.Zero || target == islandHwnd)
                {
                    return (IntPtr.Zero, 0, "", "");
                }

                GetWindowThreadProcessId(target, out uint pid);
                string exePath = "";
                string title = "";
                if (pid > 0)
                {
                    try
                    {
                        using var proc = Process.GetProcessById((int)pid);
                        title = proc.MainWindowTitle ?? "";
                        try { exePath = proc.MainModule?.FileName ?? ""; } catch { }
                    }
                    catch { }
                }

                return (target, pid, exePath, title);
            }
            catch
            {
                return (IntPtr.Zero, 0, "", "");
            }
        }

        /// <summary>
        /// Safely resolves and opens a Windows application by friendly name (built-in aliases + Start Menu shortcuts).
        /// </summary>
        public static (bool Ok, string Message) TryLaunchAppByName(string query)
        {
            string q = (query ?? "").Trim();
            if (q.Length == 0) return (false, "Say an app name (e.g. 'open chrome').");

            string lower = q.ToLowerInvariant();
            var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["chrome"] = "chrome.exe",
                ["google chrome"] = "chrome.exe",
                ["edge"] = "msedge.exe",
                ["microsoft edge"] = "msedge.exe",
                ["firefox"] = "firefox.exe",
                ["notepad"] = "notepad.exe",
                ["calculator"] = "calc.exe",
                ["calc"] = "calc.exe",
                ["explorer"] = "explorer.exe",
                ["file explorer"] = "explorer.exe",
                ["files"] = "explorer.exe",
                ["task manager"] = "taskmgr.exe",
                ["terminal"] = "wt.exe",
                ["windows terminal"] = "wt.exe",
                ["cmd"] = "cmd.exe",
                ["command prompt"] = "cmd.exe",
                ["powershell"] = "powershell.exe",
                ["paint"] = "mspaint.exe",
                ["snipping tool"] = "snippingtool.exe",
                ["vscode"] = "code",
                ["vs code"] = "code",
                ["visual studio code"] = "code",
                ["spotify"] = "spotify:",
                ["store"] = "ms-windows-store:",
                ["microsoft store"] = "ms-windows-store:",
                ["camera"] = "microsoft.windows.camera:",
                ["clock"] = "ms-clock:",
                ["mail"] = "mailto:",
                ["telegram"] = "tg:"
            };

            if (aliases.TryGetValue(lower, out string target) && ProcessLauncher.TryStartShell(target))
            {
                return (true, $"Opened {q}.");
            }

            // Search Start Menu shortcuts (.lnk) safely
            try
            {
                string[] roots =
                {
                    Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu)
                };

                string bestMatch = null;
                foreach (string root in roots)
                {
                    if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
                    foreach (string lnk in Directory.EnumerateFiles(root, "*.lnk", SearchOption.AllDirectories))
                    {
                        string name = Path.GetFileNameWithoutExtension(lnk);
                        if (string.Equals(name, q, StringComparison.OrdinalIgnoreCase))
                        {
                            bestMatch = lnk;
                            break;
                        }
                        if (bestMatch == null && name.Contains(q, StringComparison.OrdinalIgnoreCase))
                        {
                            bestMatch = lnk;
                        }
                    }
                    if (bestMatch != null &&
                        string.Equals(Path.GetFileNameWithoutExtension(bestMatch), q, StringComparison.OrdinalIgnoreCase))
                    {
                        break;
                    }
                }

                if (bestMatch != null && ProcessLauncher.TryStartShell(bestMatch))
                {
                    return (true, $"Opened {Path.GetFileNameWithoutExtension(bestMatch)}.");
                }
            }
            catch { }

            return (false, $"Couldn't find app '{q}'.");
        }

        private static string ReadNullTerminatedUtf8(byte[] buf)
        {
            int len = Array.IndexOf(buf, (byte)0);
            if (len < 0) len = buf.Length;
            if (len == 0) return "";
            return Encoding.UTF8.GetString(buf, 0, len);
        }

        private void UpdateStatus(string message)
        {
            _statusMessage = message;
            Publish();
        }

        private void Publish()
        {
            try { StatusChanged?.Invoke(GetSnapshot()); } catch { }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { StopListening(); } catch { }
            if (_modelsLoaded)
            {
                try { _native.UnloadModels(); } catch { }
                _modelsLoaded = false;
                Interlocked.Exchange(ref _lastActivityTick, 0);
            }
            try { _downloadGate.Dispose(); } catch { }
        }
    }
}
