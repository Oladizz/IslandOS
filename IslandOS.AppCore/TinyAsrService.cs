using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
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
        int ClearRecordingCaptionAudio();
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

        public int ClearRecordingCaptionAudio() =>
            NativeInterop.islandos_asr_clear_recording_caption_audio();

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
        internal const int DefaultDisposeStopTimeoutMs = 2000;

        private readonly ITinyAsrNativeBridge _native;
        private readonly Func<long> _tickProvider;
        private readonly Func<bool> _areModelsDownloaded;
        private readonly Func<string> _modelsDirProvider;
        private readonly Func<string, string, string, int, int, CancellationToken, Task> _downloadFileAsync;
        private readonly int _disposeStopTimeoutMs;
        private readonly SemaphoreSlim _downloadGate = new SemaphoreSlim(1, 1);
        private readonly object _gateLifecycleLock = new object();
        private readonly CancellationTokenSource _disposeCts = new CancellationTokenSource();
        private readonly object _stopSync = new object();
        private readonly object _dictationLock = new object();
        private readonly byte[] _committedBuf = new byte[8192];
        private readonly byte[] _partialBuf = new byte[4096];
        private volatile bool _modelsDownloaded;
        private volatile bool _modelsLoaded;
        private volatile bool _noiseCancellationEnabled = true;
        private volatile bool _isDownloading;
        private int _downloadPct;
        private volatile bool _isListening;
        private volatile bool _isStopping;
        private Task<string> _inFlightStopTask;
        private volatile bool _isAssistantMode;
        private int _activeCaptionJobs;
        private long _lastActivityTick;
        private volatile string _livePartial = "";
        private volatile string _statusMessage = "";
        private int _activeGateOps;
        private bool _gateDisposeRequested;
        private bool _gateResourcesDisposed;
        private int _disposed;

        private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public event Action<TinyAsrStatusSnapshot> StatusChanged;

        public TinyAsrService()
            : this(DefaultTinyAsrNativeBridge.Instance, null, null, null, null, DefaultDisposeStopTimeoutMs, deferModelCheck: false)
        {
        }

        /// <summary>
        /// Creates a <see cref="TinyAsrService"/> without running synchronous <c>File.Exists</c> /
        /// <c>FileInfo</c> disk checks on the calling (UI) thread. Call <see cref="RefreshModelsDownloadedAsync"/>
        /// to probe model files asynchronously in the background.
        /// </summary>
        public static TinyAsrService CreateDeferred()
        {
            return new TinyAsrService(
                DefaultTinyAsrNativeBridge.Instance,
                tickProvider: null,
                areModelsDownloaded: null,
                modelsDirProvider: null,
                downloadFileAsync: null,
                disposeStopTimeoutMs: DefaultDisposeStopTimeoutMs,
                deferModelCheck: true);
        }

        internal TinyAsrService(
            ITinyAsrNativeBridge nativeBridge,
            Func<long> tickProvider = null,
            Func<bool> areModelsDownloaded = null,
            Func<string> modelsDirProvider = null,
            Func<string, string, string, int, int, CancellationToken, Task> downloadFileAsync = null,
            int disposeStopTimeoutMs = DefaultDisposeStopTimeoutMs,
            bool deferModelCheck = false)
        {
            _native = nativeBridge ?? DefaultTinyAsrNativeBridge.Instance;
            _tickProvider = tickProvider ?? (() => Environment.TickCount64);
            _areModelsDownloaded = areModelsDownloaded ?? AreModelsDownloaded;
            _modelsDirProvider = modelsDirProvider ?? GetModelsDirectory;
            _downloadFileAsync = downloadFileAsync ?? DownloadVerifyAndGunzipAsync;
            _disposeStopTimeoutMs = Math.Max(1, disposeStopTimeoutMs);

            if (deferModelCheck)
            {
                _modelsDownloaded = false;
                _statusMessage = "34 MB offline voice model";
            }
            else
            {
                bool downloaded = _areModelsDownloaded();
                _modelsDownloaded = downloaded;
                _statusMessage = downloaded
                    ? "Offline · Ready"
                    : "34 MB offline voice model";
            }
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

        public bool ModelsDownloadedCached => _modelsDownloaded;
        public bool IsLoaded => _modelsLoaded;
        public bool IsListening => _isListening;
        public bool IsStopping => _isStopping;
        public bool IsAssistantMode => _isAssistantMode;
        public bool IsGeneratingCaptions => Volatile.Read(ref _activeCaptionJobs) > 0;
        public long LastActivityTick => Interlocked.Read(ref _lastActivityTick);

        public void TouchActivity()
        {
            Interlocked.Exchange(ref _lastActivityTick, _tickProvider());
        }

        public bool IsIdlePastThreshold(long nowTick, long idleThresholdMs = DefaultIdleUnloadMs, long externalLastActivityTick = 0)
        {
            if (!_modelsLoaded || _isListening || _isStopping || _isDownloading || Volatile.Read(ref _activeCaptionJobs) > 0)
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
            if (IsDisposed || _isListening || _isStopping || _isDownloading || Volatile.Read(ref _activeCaptionJobs) > 0 || !_modelsLoaded)
            {
                return false;
            }

            bool unloaded = false;
            lock (_dictationLock)
            {
                if (IsDisposed || _isListening || _isStopping || _isDownloading || Volatile.Read(ref _activeCaptionJobs) > 0 || !_modelsLoaded)
                {
                    return false;
                }

                try
                {
                    if (_native.UnloadModels() != 0)
                    {
                        _modelsLoaded = false;
                        Interlocked.Exchange(ref _lastActivityTick, 0);
                        _statusMessage = _modelsDownloaded
                            ? "Offline · Ready"
                            : "34 MB offline voice model";
                        unloaded = true;
                    }
                }
                catch { }
            }

            if (unloaded)
            {
                Publish();
                return true;
            }

            return false;
        }

        /// <summary>
        /// Checks whether the TinyASR model files exist on disk on a background thread,
        /// updates the cached status, and publishes a snapshot if the status changed.
        /// </summary>
        public Task<bool> RefreshModelsDownloadedAsync(CancellationToken ct = default)
        {
            return Task.Run(() =>
            {
                if (IsDisposed || ct.IsCancellationRequested)
                {
                    return _modelsDownloaded;
                }

                bool downloaded = false;
                try
                {
                    downloaded = _areModelsDownloaded();
                }
                catch
                {
                    downloaded = false;
                }

                bool previous = _modelsDownloaded;
                _modelsDownloaded = downloaded;

                if (!_isDownloading && !_isListening && !_modelsLoaded)
                {
                    _statusMessage = downloaded
                        ? "Offline · Ready"
                        : "34 MB offline voice model";
                }

                if (previous != downloaded)
                {
                    Publish();
                }

                return downloaded;
            }, ct);
        }

        public TinyAsrStatusSnapshot GetSnapshot() => new TinyAsrStatusSnapshot
        {
            ModelsDownloaded = _modelsDownloaded,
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
            if (!TryBeginGateOp())
            {
                return (false, "Voice service is disposed.");
            }

            try
            {
                if (_modelsLoaded)
                {
                    TouchActivity();
                    return (true, "Offline · Ready");
                }

                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token, ct);
                CancellationToken effectiveToken = linkedCts.Token;

                bool downloaded = _modelsDownloaded;
                if (!downloaded)
                {
                    downloaded = await RefreshModelsDownloadedAsync(effectiveToken).ConfigureAwait(false);
                }

                if (!downloaded)
                {
                    var dl = await DownloadModelsAsync(effectiveToken).ConfigureAwait(false);
                    if (!dl.Ok) return dl;
                    if (_modelsLoaded)
                    {
                        TouchActivity();
                        return dl;
                    }
                }

                if (IsDisposed)
                {
                    return (false, "Voice service is disposed.");
                }

                return await Task.Run(() =>
                {
                    if (IsDisposed || effectiveToken.IsCancellationRequested)
                    {
                        return (false, IsDisposed ? "Voice service is disposed." : "Model load canceled.");
                    }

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
                        if (!IsDisposed) UpdateStatus(err);
                        return (false, err);
                    }

                    if (IsDisposed)
                    {
                        try { _native.UnloadModels(); } catch { }
                        return (false, "Voice service is disposed.");
                    }

                    _modelsLoaded = true;
                    TouchActivity();
                    UpdateStatus("Offline · Ready");
                    return (true, "Offline · Ready");
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (IsDisposed)
            {
                return (false, "Voice service is disposed.");
            }
            finally
            {
                EndGateOp();
            }
        }

        public async Task<(bool Ok, string Message)> DownloadModelsAsync(CancellationToken ct = default)
        {
            if (!TryBeginGateOp())
            {
                return (false, "Voice service is disposed.");
            }

            bool gateAcquired = false;
            try
            {
                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token, ct);
                CancellationToken effectiveToken = linkedCts.Token;

                if (!await _downloadGate.WaitAsync(0, effectiveToken).ConfigureAwait(false))
                {
                    return (false, "Download already in progress...");
                }
                gateAcquired = true;

                if (IsDisposed)
                {
                    return (false, "Voice service is disposed.");
                }

                _isDownloading = true;
                _downloadPct = 0;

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
                    effectiveToken).ConfigureAwait(false);

                UpdateStatus("Downloading Telegram TinyASR English pack (32 MB)...");
                await _downloadFileAsync(
                    TinyAsrModelCatalog.EnglishPackGzipUrl,
                    TinyAsrModelCatalog.EnglishPackGzipSha256,
                    asrPath,
                    10,
                    85,
                    effectiveToken).ConfigureAwait(false);

                if (IsDisposed)
                {
                    return (false, "Voice service is disposed.");
                }

                _downloadPct = 98;
                UpdateStatus("Loading TinyASR model...");
                int rc = _native.LoadModels(asrPath, vadPath, 2);
                if (rc != 0)
                {
                    string err = _native.GetLastError();
                    if (string.IsNullOrWhiteSpace(err)) err = $"TinyASR load error ({rc}).";
                    if (!IsDisposed) UpdateStatus(err);
                    return (false, err);
                }

                if (IsDisposed)
                {
                    try { _native.UnloadModels(); } catch { }
                    return (false, "Voice service is disposed.");
                }

                _modelsDownloaded = true;
                _modelsLoaded = true;
                TouchActivity();
                _downloadPct = 100;
                UpdateStatus("Offline · Ready");
                return (true, "Offline · Ready");
            }
            catch (OperationCanceledException) when (IsDisposed)
            {
                return (false, "Voice service is disposed.");
            }
            catch (Exception ex)
            {
                if (IsDisposed)
                {
                    return (false, "Voice service is disposed.");
                }

                string msg = $"TinyASR download failed: {ex.Message}";
                UpdateStatus(msg);
                return (false, msg);
            }
            finally
            {
                if (gateAcquired)
                {
                    _isDownloading = false;
                    if (!IsDisposed)
                    {
                        Publish();
                    }
                    _downloadGate.Release();
                }
                EndGateOp();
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
            if (IsDisposed) return (false, "Voice service is disposed.");

            Task<string> pendingStop;
            lock (_stopSync)
            {
                pendingStop = _inFlightStopTask;
            }

            if (pendingStop != null)
            {
                try { await pendingStop.ConfigureAwait(false); } catch { }
            }

            if (IsDisposed) return (false, "Voice service is disposed.");
            if (_isListening) return (true, "Already listening.");

            var ready = await EnsureModelsReadyAsync().ConfigureAwait(false);
            if (!ready.Ok) return ready;

            string statusToPublish = null;
            bool started = false;
            string errorMessage = null;
            bool alreadyListening = false;
            bool disposedUnderLock = false;

            lock (_dictationLock)
            {
                if (IsDisposed)
                {
                    disposedUnderLock = true;
                }
                else if (_isListening)
                {
                    alreadyListening = true;
                }
                else
                {
                    try { _native.SetNoiseCancellation(_noiseCancellationEnabled ? 1 : 0); } catch { }

                    Array.Clear(_committedBuf, 0, _committedBuf.Length);
                    Array.Clear(_partialBuf, 0, _partialBuf.Length);

                    int rc = _native.DictationStart(
                        TinyAsrModelCatalog.DefaultLanguageCode,
                        autoStopOnSilence ? 1 : 0);

                    if (rc != 0)
                    {
                        errorMessage = _native.GetLastError();
                        if (string.IsNullOrWhiteSpace(errorMessage))
                        {
                            errorMessage = $"Could not start mic listening ({rc}).";
                        }
                    }
                    else
                    {
                        _isListening = true;
                        _isAssistantMode = assistantMode;
                        _livePartial = "";
                        started = true;
                        statusToPublish = assistantMode ? "Listening for command..." : "Listening...";
                    }
                }
            }

            if (disposedUnderLock) return (false, "Voice service is disposed.");
            if (alreadyListening) return (true, "Already listening.");

            if (!started)
            {
                TouchActivity();
                UpdateStatus(errorMessage);
                return (false, errorMessage);
            }

            TouchActivity();
            UpdateStatus(statusToPublish);
            return (true, _statusMessage);
        }

        public (string Committed, string Partial, bool IsActive, bool EouTriggered) PollListening()
        {
            if (IsDisposed || !_isListening) return ("", "", false, false);

            lock (_dictationLock)
            {
                if (IsDisposed || !_isListening) return ("", "", false, false);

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
        }

        public string StopListening()
        {
            Task<string> inFlight;
            lock (_stopSync)
            {
                inFlight = _inFlightStopTask;
                if (inFlight == null)
                {
                    if (!_isListening) return "";
                    _isStopping = true;
                    _isListening = false;
                    _livePartial = "";
                }
            }

            if (inFlight != null)
            {
                return inFlight.GetAwaiter().GetResult();
            }

            try
            {
                string finalText;
                lock (_dictationLock)
                {
                    _isListening = false;
                    _livePartial = "";
                    Array.Clear(_committedBuf, 0, _committedBuf.Length);
                    Array.Clear(_partialBuf, 0, _partialBuf.Length);

                    _native.DictationStop(_committedBuf, (UIntPtr)_committedBuf.Length);
                    finalText = ReadNullTerminatedUtf8(_committedBuf);
                }

                if (!IsDisposed)
                {
                    TouchActivity();
                    UpdateStatus("Offline · Ready");
                }
                return finalText;
            }
            finally
            {
                lock (_stopSync)
                {
                    _isStopping = false;
                }
            }
        }

        public Task<string> StopListeningAsync(string completionStatusOverride = null)
        {
            lock (_stopSync)
            {
                if (_inFlightStopTask != null)
                {
                    return _inFlightStopTask;
                }

                if (!_isListening)
                {
                    if (!string.IsNullOrWhiteSpace(completionStatusOverride) && !IsDisposed)
                    {
                        UpdateStatus(completionStatusOverride);
                    }
                    return Task.FromResult("");
                }

                _isStopping = true;
                _isListening = false;
                _livePartial = "";

                Task<string> stopTask = StopListeningCoreAsync(completionStatusOverride);
                _inFlightStopTask = stopTask;
                return stopTask;
            }
        }

        private async Task<string> StopListeningCoreAsync(string completionStatusOverride)
        {
            try
            {
                string finalText = await Task.Run(() =>
                {
                    lock (_dictationLock)
                    {
                        _isListening = false;
                        _livePartial = "";
                        Array.Clear(_committedBuf, 0, _committedBuf.Length);
                        Array.Clear(_partialBuf, 0, _partialBuf.Length);

                        _native.DictationStop(_committedBuf, (UIntPtr)_committedBuf.Length);
                        return ReadNullTerminatedUtf8(_committedBuf);
                    }
                }).ConfigureAwait(false);

                if (!IsDisposed)
                {
                    TouchActivity();
                    UpdateStatus(string.IsNullOrWhiteSpace(completionStatusOverride)
                        ? "Offline · Ready"
                        : completionStatusOverride);
                }
                return finalText;
            }
            finally
            {
                lock (_stopSync)
                {
                    _isStopping = false;
                    _inFlightStopTask = null;
                }
            }
        }

        private void TryClearRecordingCaptionAudio()
        {
            try
            {
                _native.ClearRecordingCaptionAudio();
            }
            catch
            {
                // Best-effort native buffer cleanup; never mask caller status or exceptions.
            }
        }

        public async Task<(bool Ok, string SrtPath, string Message)> GenerateRecordingCaptionsAsync(string mp4Path)
        {
            if (IsDisposed)
            {
                TryClearRecordingCaptionAudio();
                return (false, "", "Voice service is disposed.");
            }

            if (string.IsNullOrWhiteSpace(mp4Path))
            {
                TryClearRecordingCaptionAudio();
                return (false, "", "No recording file path.");
            }

            bool nativeTranscribeInvoked = false;
            Interlocked.Increment(ref _activeCaptionJobs);
            try
            {
                var ready = await EnsureModelsReadyAsync().ConfigureAwait(false);
                if (!ready.Ok) return (false, "", ready.Message);

                string srtPath = Path.ChangeExtension(mp4Path, ".srt");
                return await Task.Run(() =>
                {
                    nativeTranscribeInvoked = true;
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
                if (!nativeTranscribeInvoked)
                {
                    TryClearRecordingCaptionAudio();
                }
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
        /// Inspects whether an external window currently has a non-password editable text input focused.
        /// Prefers UI Automation (ControlType.Edit, ControlType.Document, TextPattern, ValuePattern with IsReadOnly == false)
        /// for Chromium, Electron, and WinUI 3 apps, falling back to Win32 GetGUIThreadInfo/GetClassName.
        /// </summary>
        public static (bool IsTextFieldFocused, IntPtr FocusedWindow) DetectExternalTextInputFocus(IntPtr islandHwnd)
        {
            try
            {
                IntPtr fg = GetForegroundWindow();
                if (fg == IntPtr.Zero || fg == islandHwnd) return (false, IntPtr.Zero);

                if (OperatingSystem.IsWindows() &&
                    ExternalTextFocusMonitor.TryInspectCurrentFocusViaUia(islandHwnd, fg, out bool uiaEditable, out IntPtr uiaHwnd))
                {
                    if (uiaEditable)
                    {
                        return (true, uiaHwnd != IntPtr.Zero ? uiaHwnd : fg);
                    }

                    // Fall through to Win32 fallback only if UIA could not resolve a valid element;
                    // if UIA affirmatively classified a non-editable control (e.g. password/read-only/button), trust it.
                    return (false, IntPtr.Zero);
                }

                return DetectExternalTextInputWin32Fallback(islandHwnd, fg);
            }
            catch
            {
                return (false, IntPtr.Zero);
            }
        }

        internal static (bool IsTextFieldFocused, IntPtr FocusedWindow) DetectExternalTextInputWin32Fallback(
            IntPtr islandHwnd,
            IntPtr foregroundHwnd)
        {
            try
            {
                IntPtr fg = foregroundHwnd != IntPtr.Zero ? foregroundHwnd : GetForegroundWindow();
                if (fg == IntPtr.Zero || fg == islandHwnd) return (false, IntPtr.Zero);

                uint tid = GetWindowThreadProcessId(fg, out _);
                if (tid == 0) return (false, IntPtr.Zero);

                var info = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
                if (!GetGUIThreadInfo(tid, ref info)) return (false, IntPtr.Zero);

                IntPtr focusHwnd = info.hwndFocus != IntPtr.Zero ? info.hwndFocus : fg;
                bool hasCaret = info.hwndCaret != IntPtr.Zero ||
                                (info.rcCaret.Right > info.rcCaret.Left || info.rcCaret.Bottom > info.rcCaret.Top);

                Span<char> classNameBuffer = stackalloc char[TinyAsrPolicy.ClassNameStackBufferLength];
                int len = GetClassName(focusHwnd, ref MemoryMarshal.GetReference(classNameBuffer), classNameBuffer.Length);
                ReadOnlySpan<char> cls = len > 0
                    ? classNameBuffer.Slice(0, Math.Min(len, classNameBuffer.Length))
                    : ReadOnlySpan<char>.Empty;

                int style = cls.Equals("Edit".AsSpan(), StringComparison.OrdinalIgnoreCase)
                    ? GetWindowLong(focusHwnd, GWL_STYLE)
                    : 0;

                if (TinyAsrPolicy.IsEditableTextInputClass(cls, style, hasCaret))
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

        private bool TryBeginGateOp()
        {
            lock (_gateLifecycleLock)
            {
                if (_gateDisposeRequested || IsDisposed)
                {
                    return false;
                }

                _activeGateOps++;
                return true;
            }
        }

        private void EndGateOp()
        {
            bool shouldDispose = false;
            lock (_gateLifecycleLock)
            {
                _activeGateOps--;
                if (_gateDisposeRequested && _activeGateOps == 0 && !_gateResourcesDisposed)
                {
                    _gateResourcesDisposed = true;
                    shouldDispose = true;
                }
            }

            if (shouldDispose)
            {
                DisposeGateManagedResources();
            }
        }

        private void RequestGateDispose()
        {
            bool shouldDispose = false;
            lock (_gateLifecycleLock)
            {
                _gateDisposeRequested = true;
                if (_activeGateOps == 0 && !_gateResourcesDisposed)
                {
                    _gateResourcesDisposed = true;
                    shouldDispose = true;
                }
            }

            if (shouldDispose)
            {
                DisposeGateManagedResources();
            }
        }

        private void DisposeGateManagedResources()
        {
            try { _disposeCts.Dispose(); } catch { }
            try { _downloadGate.Dispose(); } catch { }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { _disposeCts.Cancel(); } catch { }

            Stopwatch disposeSw = Stopwatch.StartNew();
            try
            {
                Task<string> pendingStop;
                lock (_stopSync)
                {
                    pendingStop = _inFlightStopTask;
                }

                if (pendingStop != null)
                {
                    pendingStop.Wait(_disposeStopTimeoutMs);
                }
                else if (_isListening)
                {
                    StopListeningAsync().Wait(_disposeStopTimeoutMs);
                }
            }
            catch { }

            if (_modelsLoaded)
            {
                bool dictationLocked = false;
                try
                {
                    int remainingMs = Math.Max(0, _disposeStopTimeoutMs - (int)disposeSw.ElapsedMilliseconds);
                    dictationLocked = Monitor.TryEnter(_dictationLock, remainingMs);
                    if (_modelsLoaded)
                    {
                        try { _native.UnloadModels(); } catch { }
                        _modelsLoaded = false;
                        Interlocked.Exchange(ref _lastActivityTick, 0);
                    }
                }
                finally
                {
                    if (dictationLocked)
                    {
                        Monitor.Exit(_dictationLock);
                    }
                }
            }

            RequestGateDispose();
        }
    }

    /// <summary>
    /// Event-driven external text-input focus monitor backed by Windows UI Automation
    /// (<c>IUIAutomation.AddFocusChangedEventHandler</c>) running on a dedicated MTA background thread
    /// with strict timeouts so hung third-party applications never block the WinUI UI thread.
    /// </summary>
    public sealed class ExternalTextFocusMonitor : IDisposable
    {
        private static readonly Guid CLSID_CUIAutomation = new Guid("ff48dba4-60ef-4201-aa87-54103eef594e");

        private const int UIA_ProcessIdPropertyId = 30002;
        private const int UIA_ControlTypePropertyId = 30003;
        private const int UIA_IsEnabledPropertyId = 30010;
        private const int UIA_IsPasswordPropertyId = 30019;
        private const int UIA_NativeWindowHandlePropertyId = 30020;
        private const int UIA_IsTextPatternAvailablePropertyId = 30040;
        private const int UIA_IsValuePatternAvailablePropertyId = 30043;
        private const int UIA_ValueIsReadOnlyPropertyId = 30046;
        private const int InspectionTimeoutMs = 250;

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr GetForegroundWindow();

        [StructLayout(LayoutKind.Sequential)]
        private struct UiaPoint
        {
            public int X;
            public int Y;
        }

        [ComImport]
        [Guid("c270f6b5-5c69-4290-9745-7a7c97169468")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationFocusChangedEventHandler
        {
            [PreserveSig]
            int HandleFocusChangedEvent(IUIAutomationElement sender);
        }

        [ComImport]
        [Guid("b32a92b5-bc25-4078-9c08-d7ee95c48e03")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationCacheRequest
        {
            [PreserveSig] int AddProperty(int propertyId);
            [PreserveSig] int AddPattern(int patternId);
            [PreserveSig] int Clone(out IUIAutomationCacheRequest clonedRequest);
            [PreserveSig] int get_TreeScope(out int scope);
            [PreserveSig] int put_TreeScope(int scope);
            [PreserveSig] int get_TreeFilter(out IntPtr filter);
            [PreserveSig] int put_TreeFilter(IntPtr filter);
            [PreserveSig] int get_AutomationElementMode(out int mode);
            [PreserveSig] int put_AutomationElementMode(int mode);
        }

        [ComImport]
        [Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationElement
        {
            [PreserveSig] int SetFocus();
            [PreserveSig] int GetRuntimeId(out IntPtr runtimeId);
            [PreserveSig] int FindFirst(int scope, IntPtr condition, out IUIAutomationElement found);
            [PreserveSig] int FindAll(int scope, IntPtr condition, out IntPtr found);
            [PreserveSig] int FindFirstBuildCache(int scope, IntPtr condition, IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement found);
            [PreserveSig] int FindAllBuildCache(int scope, IntPtr condition, IUIAutomationCacheRequest cacheRequest, out IntPtr found);
            [PreserveSig] int BuildUpdatedCache(IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement updatedElement);
            [PreserveSig] int GetCurrentPropertyValue(int propertyId, [MarshalAs(UnmanagedType.Struct)] out object retVal);
            [PreserveSig] int GetCurrentPropertyValueEx(int propertyId, int ignoreDefaultValue, [MarshalAs(UnmanagedType.Struct)] out object retVal);
            [PreserveSig] int GetCachedPropertyValue(int propertyId, [MarshalAs(UnmanagedType.Struct)] out object retVal);
            [PreserveSig] int GetCachedPropertyValueEx(int propertyId, int ignoreDefaultValue, [MarshalAs(UnmanagedType.Struct)] out object retVal);
        }

        [ComImport]
        [Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomation
        {
            [PreserveSig] int CompareElements(IUIAutomationElement el1, IUIAutomationElement el2, out int areSame);
            [PreserveSig] int CompareRuntimeIds(IntPtr runtimeId1, IntPtr runtimeId2, out int areSame);
            [PreserveSig] int GetRootElement(out IUIAutomationElement root);
            [PreserveSig] int ElementFromHandle(IntPtr hwnd, out IUIAutomationElement element);
            [PreserveSig] int ElementFromPoint(UiaPoint pt, out IUIAutomationElement element);
            [PreserveSig] int GetFocusedElement(out IUIAutomationElement element);
            [PreserveSig] int GetRootElementBuildCache(IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement root);
            [PreserveSig] int ElementFromHandleBuildCache(IntPtr hwnd, IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement element);
            [PreserveSig] int ElementFromPointBuildCache(UiaPoint pt, IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement element);
            [PreserveSig] int GetFocusedElementBuildCache(IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement element);
            [PreserveSig] int CreateTreeWalker(IntPtr pCondition, out IntPtr walker);
            [PreserveSig] int get_ControlViewWalker(out IntPtr walker);
            [PreserveSig] int get_ContentViewWalker(out IntPtr walker);
            [PreserveSig] int get_RawViewWalker(out IntPtr walker);
            [PreserveSig] int get_RawViewCondition(out IntPtr condition);
            [PreserveSig] int get_ControlViewCondition(out IntPtr condition);
            [PreserveSig] int get_ContentViewCondition(out IntPtr condition);
            [PreserveSig] int CreateCacheRequest(out IUIAutomationCacheRequest cacheRequest);
            [PreserveSig] int CreateTrueCondition(out IntPtr newCondition);
            [PreserveSig] int CreateFalseCondition(out IntPtr newCondition);
            [PreserveSig] int CreatePropertyCondition(int propertyId, [MarshalAs(UnmanagedType.Struct)] object value, out IntPtr newCondition);
            [PreserveSig] int CreatePropertyConditionEx(int propertyId, [MarshalAs(UnmanagedType.Struct)] object value, int flags, out IntPtr newCondition);
            [PreserveSig] int CreateAndCondition(IntPtr condition1, IntPtr condition2, out IntPtr newCondition);
            [PreserveSig] int CreateAndConditionFromArray(IntPtr conditions, out IntPtr newCondition);
            [PreserveSig] int CreateAndConditionFromNativeArray(IntPtr conditions, int conditionCount, out IntPtr newCondition);
            [PreserveSig] int CreateOrCondition(IntPtr condition1, IntPtr condition2, out IntPtr newCondition);
            [PreserveSig] int CreateOrConditionFromArray(IntPtr conditions, out IntPtr newCondition);
            [PreserveSig] int CreateOrConditionFromNativeArray(IntPtr conditions, int conditionCount, out IntPtr newCondition);
            [PreserveSig] int CreateNotCondition(IntPtr condition, out IntPtr newCondition);
            [PreserveSig] int AddAutomationEventHandler(int eventId, IUIAutomationElement element, int scope, IUIAutomationCacheRequest cacheRequest, IntPtr handler);
            [PreserveSig] int RemoveAutomationEventHandler(int eventId, IUIAutomationElement element, IntPtr handler);
            [PreserveSig] int AddPropertyChangedEventHandlerNativeArray(IUIAutomationElement element, int scope, IUIAutomationCacheRequest cacheRequest, IntPtr handler, IntPtr propertyArray, int propertyCount);
            [PreserveSig] int AddPropertyChangedEventHandler(IUIAutomationElement element, int scope, IUIAutomationCacheRequest cacheRequest, IntPtr handler, IntPtr propertyArray);
            [PreserveSig] int RemovePropertyChangedEventHandler(IUIAutomationElement element, IntPtr handler);
            [PreserveSig] int AddStructureChangedEventHandler(IUIAutomationElement element, int scope, IUIAutomationCacheRequest cacheRequest, IntPtr handler);
            [PreserveSig] int RemoveStructureChangedEventHandler(IUIAutomationElement element, IntPtr handler);
            [PreserveSig] int AddFocusChangedEventHandler(IUIAutomationCacheRequest cacheRequest, IUIAutomationFocusChangedEventHandler handler);
            [PreserveSig] int RemoveFocusChangedEventHandler(IUIAutomationFocusChangedEventHandler handler);
            [PreserveSig] int RemoveAllEventHandlers();
        }

        [ComVisible(true)]
        private sealed class FocusChangedHandlerSink : IUIAutomationFocusChangedEventHandler
        {
            private readonly ExternalTextFocusMonitor _owner;

            public FocusChangedHandlerSink(ExternalTextFocusMonitor owner)
            {
                _owner = owner;
            }

            public int HandleFocusChangedEvent(IUIAutomationElement sender)
            {
                try
                {
                    _owner.HandleFocusEventOffThread(sender);
                }
                catch
                {
                    // Never allow managed exceptions to escape back into native UIA COM callbacks.
                }
                return 0;
            }
        }

        private readonly object _sync = new object();
        private readonly MonitorLifecycleState _lifecycle = new MonitorLifecycleState();
        private readonly int _ownProcessId = Environment.ProcessId;

        private BlockingCollection<Action> _queue;
        private Thread _workerThread;
        private IUIAutomation _automation;
        private IUIAutomationCacheRequest _cacheRequest;
        private FocusChangedHandlerSink _handlerSink;
        private IntPtr _islandHwnd;
        private bool _lastFocused;
        private IntPtr _lastFocusedHwnd;
        private int _disposed;

        /// <summary>
        /// Raised on a background thread whenever external editable text-input focus changes.
        /// </summary>
        public event Action<bool, IntPtr> FocusChanged;

        public bool IsRunning => _lifecycle.IsRunning;

        public void Start(IntPtr islandHwnd)
        {
            if (Volatile.Read(ref _disposed) != 0) return;

            lock (_sync)
            {
                _islandHwnd = islandHwnd;
                if (!_lifecycle.TryStart())
                {
                    return;
                }

                if (!OperatingSystem.IsWindows())
                {
                    return;
                }

                EnsureWorkerStartedLocked();
                TryEnqueueLocked(StartOnMtaWorker);
            }
        }

        public void Stop()
        {
            lock (_sync)
            {
                if (!_lifecycle.TryStop())
                {
                    return;
                }

                _lastFocused = false;
                _lastFocusedHwnd = IntPtr.Zero;

                if (OperatingSystem.IsWindows() && _queue != null)
                {
                    TryEnqueueLocked(StopOnMtaWorker);
                }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            BlockingCollection<Action> queueToComplete;
            Thread threadToJoin;

            lock (_sync)
            {
                _lifecycle.TryStop();
                _lastFocused = false;
                _lastFocusedHwnd = IntPtr.Zero;

                if (OperatingSystem.IsWindows() && _queue != null)
                {
                    TryEnqueueLocked(StopOnMtaWorker);
                }

                queueToComplete = _queue;
                _queue = null;
                threadToJoin = _workerThread;
                _workerThread = null;
            }

            try { queueToComplete?.CompleteAdding(); } catch { }
            try { threadToJoin?.Join(500); } catch { }
            try { queueToComplete?.Dispose(); } catch { }
        }

        private void EnsureWorkerStartedLocked()
        {
            if (_workerThread != null && _workerThread.IsAlive && _queue != null)
            {
                return;
            }

            var queue = new BlockingCollection<Action>(boundedCapacity: 64);
            _queue = queue;
            _workerThread = new Thread(() => RunMtaWorkerLoop(queue))
            {
                IsBackground = true,
                Name = "IslandOS.UiaTextFocusMtaWorker"
            };
            if (OperatingSystem.IsWindows())
            {
                _workerThread.SetApartmentState(ApartmentState.MTA);
            }
            _workerThread.Start();
        }

        private void TryEnqueueLocked(Action work)
        {
            try
            {
                _queue?.TryAdd(work);
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }

        private void RunMtaWorkerLoop(BlockingCollection<Action> queue)
        {
            try
            {
                foreach (Action work in queue.GetConsumingEnumerable())
                {
                    try
                    {
                        work();
                    }
                    catch
                    {
                        // Keep MTA worker alive across transient COM failures.
                    }
                }
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
            finally
            {
                StopOnMtaWorker();
            }
        }

        [UnconditionalSuppressMessage(
            "Trimming",
            "IL2072",
            Justification = "UI Automation CUIAutomation is activated from its Windows COM CLSID with BuiltInComInteropSupport=true; all managed COM interfaces and callback sinks are preserved via DynamicDependency.")]
        [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(IUIAutomation))]
        [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(IUIAutomationElement))]
        [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(IUIAutomationCacheRequest))]
        [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(IUIAutomationFocusChangedEventHandler))]
        [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(FocusChangedHandlerSink))]
        private static IUIAutomation CreateAutomationInstance()
        {
            if (!OperatingSystem.IsWindows())
            {
                return null;
            }

            try
            {
                Type uiaType = Type.GetTypeFromCLSID(CLSID_CUIAutomation);
                if (uiaType == null) return null;
                return Activator.CreateInstance(uiaType) as IUIAutomation;
            }
            catch
            {
                return null;
            }
        }

        private static IUIAutomationCacheRequest CreateFocusCacheRequest(IUIAutomation automation)
        {
            if (automation == null) return null;
            if (automation.CreateCacheRequest(out IUIAutomationCacheRequest req) != 0 || req == null)
            {
                return null;
            }

            req.AddProperty(UIA_ProcessIdPropertyId);
            req.AddProperty(UIA_ControlTypePropertyId);
            req.AddProperty(UIA_IsEnabledPropertyId);
            req.AddProperty(UIA_IsPasswordPropertyId);
            req.AddProperty(UIA_NativeWindowHandlePropertyId);
            req.AddProperty(UIA_IsTextPatternAvailablePropertyId);
            req.AddProperty(UIA_IsValuePatternAvailablePropertyId);
            req.AddProperty(UIA_ValueIsReadOnlyPropertyId);
            return req;
        }

        private void StartOnMtaWorker()
        {
            if (!OperatingSystem.IsWindows() || !_lifecycle.IsRunning || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            try
            {
                if (_automation == null)
                {
                    _automation = CreateAutomationInstance();
                    if (_automation == null)
                    {
                        return;
                    }
                }

                _cacheRequest ??= CreateFocusCacheRequest(_automation);
                if (_handlerSink == null)
                {
                    _handlerSink = new FocusChangedHandlerSink(this);
                    int hr = _automation.AddFocusChangedEventHandler(_cacheRequest, _handlerSink);
                    if (hr != 0)
                    {
                        _handlerSink = null;
                        return;
                    }
                }

                // Perform one initial bounded snapshot of the currently focused element on startup.
                InspectCurrentFocusWithTimeout();
            }
            catch
            {
                StopOnMtaWorker();
            }
        }

        private void StopOnMtaWorker()
        {
            if (!OperatingSystem.IsWindows())
            {
                return;
            }

            if (_automation != null && _handlerSink != null)
            {
                try { _automation.RemoveFocusChangedEventHandler(_handlerSink); } catch { }
            }
            _handlerSink = null;

            SafeReleaseCom(_cacheRequest);
            _cacheRequest = null;

            SafeReleaseCom(_automation);
            _automation = null;
        }

        private void HandleFocusEventOffThread(IUIAutomationElement sender)
        {
            if (!_lifecycle.IsRunning || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            IntPtr islandHwnd;
            lock (_sync)
            {
                islandHwnd = _islandHwnd;
            }

            // Evaluate with a strict timeout so a hung third-party provider cannot stall the monitor.
            var inspectTask = Task.Run(() => EvaluateElementFocus(sender, islandHwnd, _ownProcessId));
            if (!inspectTask.Wait(InspectionTimeoutMs))
            {
                return;
            }

            var (isFocused, focusHwnd) = inspectTask.Result;
            PublishFocusStateIfChanged(isFocused, focusHwnd);
        }

        private void InspectCurrentFocusWithTimeout()
        {
            if (_automation == null || !_lifecycle.IsRunning) return;

            IntPtr islandHwnd;
            lock (_sync)
            {
                islandHwnd = _islandHwnd;
            }

            var inspectTask = Task.Run(() =>
            {
                IntPtr fg = GetForegroundWindow();
                if (fg == IntPtr.Zero || fg == islandHwnd)
                {
                    return (false, IntPtr.Zero);
                }

                if (_automation != null &&
                    _cacheRequest != null &&
                    _automation.GetFocusedElementBuildCache(_cacheRequest, out IUIAutomationElement focused) == 0 &&
                    focused != null)
                {
                    try
                    {
                        return EvaluateElementFocus(focused, islandHwnd, _ownProcessId);
                    }
                    finally
                    {
                        SafeReleaseCom(focused);
                    }
                }

                return TinyAsrService.DetectExternalTextInputWin32Fallback(islandHwnd, fg);
            });

            if (inspectTask.Wait(InspectionTimeoutMs))
            {
                var (isFocused, focusHwnd) = inspectTask.Result;
                PublishFocusStateIfChanged(isFocused, focusHwnd);
            }
        }

        private void PublishFocusStateIfChanged(bool isFocused, IntPtr focusHwnd)
        {
            bool changed;
            lock (_sync)
            {
                if (!_lifecycle.IsRunning || Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }

                changed = isFocused != _lastFocused || (isFocused && focusHwnd != _lastFocusedHwnd);
                _lastFocused = isFocused;
                _lastFocusedHwnd = isFocused ? focusHwnd : IntPtr.Zero;
            }

            if (changed)
            {
                UiExceptionGuard.RaiseSafely("ExternalTextFocusMonitor.FocusChanged", FocusChanged, isFocused, focusHwnd);
            }
        }

        internal static bool TryInspectCurrentFocusViaUia(
            IntPtr islandHwnd,
            IntPtr foregroundHwnd,
            out bool isEditable,
            out IntPtr focusedHwnd)
        {
            isEditable = false;
            focusedHwnd = IntPtr.Zero;

            if (!OperatingSystem.IsWindows())
            {
                return false;
            }

            int ownPid = Environment.ProcessId;
            var task = Task.Run(() =>
            {
                IUIAutomation automation = null;
                IUIAutomationCacheRequest cacheReq = null;
                IUIAutomationElement focused = null;
                try
                {
                    automation = CreateAutomationInstance();
                    if (automation == null) return (Resolved: false, Editable: false, Hwnd: IntPtr.Zero);

                    cacheReq = CreateFocusCacheRequest(automation);
                    int hr = cacheReq != null
                        ? automation.GetFocusedElementBuildCache(cacheReq, out focused)
                        : automation.GetFocusedElement(out focused);

                    if (hr != 0 || focused == null)
                    {
                        return (Resolved: false, Editable: false, Hwnd: IntPtr.Zero);
                    }

                    var result = EvaluateElementFocus(focused, islandHwnd, ownPid, foregroundHwnd);
                    return (Resolved: true, Editable: result.IsFocused, Hwnd: result.FocusedHwnd);
                }
                catch
                {
                    return (Resolved: false, Editable: false, Hwnd: IntPtr.Zero);
                }
                finally
                {
                    SafeReleaseCom(focused);
                    SafeReleaseCom(cacheReq);
                    SafeReleaseCom(automation);
                }
            });

            if (!task.Wait(InspectionTimeoutMs))
            {
                return false;
            }

            var res = task.Result;
            if (!res.Resolved)
            {
                return false;
            }

            isEditable = res.Editable;
            focusedHwnd = res.Hwnd;
            return true;
        }

        private static (bool IsFocused, IntPtr FocusedHwnd) EvaluateElementFocus(
            IUIAutomationElement element,
            IntPtr islandHwnd,
            int ownProcessId,
            IntPtr knownForegroundHwnd = default)
        {
            if (element == null)
            {
                return (false, IntPtr.Zero);
            }

            try
            {
                int pid = ReadIntProperty(element, UIA_ProcessIdPropertyId, defaultValue: 0);
                if (pid == ownProcessId)
                {
                    return (false, IntPtr.Zero);
                }

                IntPtr nativeHwnd = ReadHwndProperty(element, UIA_NativeWindowHandlePropertyId);
                IntPtr fg = knownForegroundHwnd != IntPtr.Zero ? knownForegroundHwnd : GetForegroundWindow();
                if (nativeHwnd == islandHwnd || (nativeHwnd == IntPtr.Zero && (fg == IntPtr.Zero || fg == islandHwnd)))
                {
                    return (false, IntPtr.Zero);
                }

                int controlTypeId = ReadIntProperty(element, UIA_ControlTypePropertyId, defaultValue: 0);
                bool isEnabled = ReadBoolProperty(element, UIA_IsEnabledPropertyId, defaultValue: true);
                bool isPassword = ReadBoolProperty(element, UIA_IsPasswordPropertyId, defaultValue: false);
                bool hasTextPattern = ReadBoolProperty(element, UIA_IsTextPatternAvailablePropertyId, defaultValue: false);
                bool hasValuePattern = ReadBoolProperty(element, UIA_IsValuePatternAvailablePropertyId, defaultValue: false);
                bool isValueReadOnly = hasValuePattern && ReadBoolProperty(element, UIA_ValueIsReadOnlyPropertyId, defaultValue: false);

                if (TinyAsrPolicy.IsEditableUiaControl(
                        controlTypeId,
                        isPassword,
                        isEnabled,
                        hasTextPattern,
                        hasValuePattern,
                        isValueReadOnly))
                {
                    IntPtr targetHwnd = nativeHwnd != IntPtr.Zero ? nativeHwnd : fg;
                    return (true, targetHwnd);
                }

                return (false, IntPtr.Zero);
            }
            catch
            {
                return (false, IntPtr.Zero);
            }
        }

        private static object ReadPropertyCore(IUIAutomationElement element, int propertyId)
        {
            if (element.GetCachedPropertyValue(propertyId, out object cached) == 0 && cached != null)
            {
                return cached;
            }

            if (element.GetCurrentPropertyValue(propertyId, out object current) == 0)
            {
                return current;
            }

            return null;
        }

        private static int ReadIntProperty(IUIAutomationElement element, int propertyId, int defaultValue)
        {
            object val = ReadPropertyCore(element, propertyId);
            return val is int i ? i : defaultValue;
        }

        private static bool ReadBoolProperty(IUIAutomationElement element, int propertyId, bool defaultValue)
        {
            object val = ReadPropertyCore(element, propertyId);
            return val is bool b ? b : defaultValue;
        }

        private static IntPtr ReadHwndProperty(IUIAutomationElement element, int propertyId)
        {
            object val = ReadPropertyCore(element, propertyId);
            if (val is IntPtr ptr) return ptr;
            if (val is int i) return new IntPtr(i);
            if (val is long l) return new IntPtr(l);
            return IntPtr.Zero;
        }

        private static void SafeReleaseCom(object comObj)
        {
            if (comObj == null || !OperatingSystem.IsWindows()) return;
            try
            {
                if (Marshal.IsComObject(comObj))
                {
                    Marshal.ReleaseComObject(comObj);
                }
            }
            catch { }
        }
    }
}
