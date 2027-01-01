using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace IslandOS.UI
{
    public enum ScreenshotCueSource
    {
        FolderWatcher = 0,
        ClipboardSnip = 1,
        VoiceCapture = 2
    }

    public enum ScreenshotCueDeduplicationOutcome
    {
        Present = 0,
        UpgradeExistingFile = 1,
        Suppress = 2
    }

    /// <summary>
    /// Pure helper methods for screenshot process attribution, image extension filtering,
    /// and downscaled thumbnail dimensions.
    /// </summary>
    public static class ScreenshotCueAttribution
    {
        public const uint DefaultMaxThumbnailWidth = 96;
        public const uint DefaultMaxThumbnailHeight = 68;

        private static readonly string[] SupportedExtensions = { ".png", ".jpg", ".jpeg" };

        /// <summary>
        /// Returns true if the resolved source process (or WinRT DataPackage app/package identifier)
        /// belongs to Windows Snipping Tool or ScreenClippingHost (Win+Shift+S).
        /// </summary>
        public static bool IsSnippingToolProcess(string processName, string packageOrAppName = null)
        {
            if (MatchesSnippingProcessName(processName))
            {
                return true;
            }

            if (!string.IsNullOrWhiteSpace(packageOrAppName))
            {
                string trimmed = packageOrAppName.Trim();
                if (MatchesSnippingProcessName(trimmed) ||
                    trimmed.Contains("ScreenClippingHost", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.Contains("SnippingTool", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.Contains("Microsoft.ScreenSketch", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool MatchesSnippingProcessName(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return false;
            }

            string normalized = value.Trim();
            if (normalized.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                normalized = normalized.Substring(0, normalized.Length - 4);
            }

            return normalized.Equals("ScreenClippingHost", StringComparison.OrdinalIgnoreCase) ||
                   normalized.Equals("SnippingTool", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Returns true for screenshot image extensions watched by <see cref="ScreenshotCueMonitor"/>.
        /// </summary>
        public static bool IsSupportedScreenshotExtension(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return false;
            }

            string ext = Path.GetExtension(path);
            if (string.IsNullOrWhiteSpace(ext))
            {
                return false;
            }

            for (int i = 0; i < SupportedExtensions.Length; i++)
            {
                if (ext.Equals(SupportedExtensions[i], StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Computes aspect-preserving downscaled pixel dimensions bounded by <paramref name="maxWidth"/>
        /// and <paramref name="maxHeight"/> so thumbnail decoding never allocates full 1080p/4K buffers.
        /// </summary>
        public static (uint Width, uint Height) ComputeThumbnailDimensions(
            uint sourceWidth,
            uint sourceHeight,
            uint maxWidth = DefaultMaxThumbnailWidth,
            uint maxHeight = DefaultMaxThumbnailHeight)
        {
            if (sourceWidth == 0 || sourceHeight == 0)
            {
                return (Math.Max(1u, maxWidth), Math.Max(1u, maxHeight));
            }

            uint boundedMaxW = Math.Max(1u, maxWidth);
            uint boundedMaxH = Math.Max(1u, maxHeight);

            if (sourceWidth <= boundedMaxW && sourceHeight <= boundedMaxH)
            {
                return (sourceWidth, sourceHeight);
            }

            double scaleX = (double)boundedMaxW / sourceWidth;
            double scaleY = (double)boundedMaxH / sourceHeight;
            double scale = Math.Min(scaleX, scaleY);

            uint scaledW = Math.Max(1u, (uint)Math.Round(sourceWidth * scale));
            uint scaledH = Math.Max(1u, (uint)Math.Round(sourceHeight * scale));
            return (Math.Min(scaledW, boundedMaxW), Math.Min(scaledH, boundedMaxH));
        }
    }

    /// <summary>
    /// Deduplicates overlapping screenshot cue triggers within a short time window,
    /// such as Win+Shift+S copying to the clipboard and Windows auto-saving a file into
    /// FOLDERID_Screenshots a moment later.
    /// </summary>
    public sealed class ScreenshotCueDeduplicator
    {
        public static readonly TimeSpan DefaultWindow = TimeSpan.FromMilliseconds(3000);

        private readonly object _sync = new object();
        private readonly TimeSpan _window;
        private readonly Func<DateTime> _utcNowProvider;

        private DateTime _lastClipboardSnipUtc = DateTime.MinValue;
        private DateTime _lastFolderWatcherUtc = DateTime.MinValue;
        private DateTime _lastVoiceCaptureUtc = DateTime.MinValue;
        private string _lastFolderFilePath;
        private string _lastVoiceFilePath;

        public ScreenshotCueDeduplicator(TimeSpan? window = null, Func<DateTime> utcNowProvider = null)
        {
            _window = window ?? DefaultWindow;
            if (_window < TimeSpan.FromMilliseconds(100))
            {
                _window = TimeSpan.FromMilliseconds(100);
            }
            _utcNowProvider = utcNowProvider ?? (() => DateTime.UtcNow);
        }

        public ScreenshotCueDeduplicationOutcome Evaluate(ScreenshotCueSource source, string filePath = null)
        {
            lock (_sync)
            {
                DateTime now = _utcNowProvider();
                string normalizedPath = string.IsNullOrWhiteSpace(filePath) ? null : filePath.Trim();

                switch (source)
                {
                    case ScreenshotCueSource.VoiceCapture:
                        _lastVoiceCaptureUtc = now;
                        _lastVoiceFilePath = normalizedPath;
                        return ScreenshotCueDeduplicationOutcome.Present;

                    case ScreenshotCueSource.ClipboardSnip:
                        // If the screenshots folder watcher already emitted a cue moments ago for this snip, suppress duplicate.
                        if (IsWithinWindow(now, _lastFolderWatcherUtc))
                        {
                            return ScreenshotCueDeduplicationOutcome.Suppress;
                        }

                        // If a voice capture just ran, suppress any overlapping clipboard snip cue.
                        if (IsWithinWindow(now, _lastVoiceCaptureUtc))
                        {
                            return ScreenshotCueDeduplicationOutcome.Suppress;
                        }

                        _lastClipboardSnipUtc = now;
                        return ScreenshotCueDeduplicationOutcome.Present;

                    case ScreenshotCueSource.FolderWatcher:
                        // Suppress duplicate watcher notifications for the exact same file path within the window.
                        if (!string.IsNullOrEmpty(normalizedPath) &&
                            !string.IsNullOrEmpty(_lastFolderFilePath) &&
                            string.Equals(normalizedPath, _lastFolderFilePath, StringComparison.OrdinalIgnoreCase) &&
                            IsWithinWindow(now, _lastFolderWatcherUtc))
                        {
                            return ScreenshotCueDeduplicationOutcome.Suppress;
                        }

                        // Suppress if the exact same file was just saved by VoiceCapture.
                        if (!string.IsNullOrEmpty(normalizedPath) &&
                            !string.IsNullOrEmpty(_lastVoiceFilePath) &&
                            string.Equals(normalizedPath, _lastVoiceFilePath, StringComparison.OrdinalIgnoreCase) &&
                            IsWithinWindow(now, _lastVoiceCaptureUtc))
                        {
                            return ScreenshotCueDeduplicationOutcome.Suppress;
                        }

                        // If Win+Shift+S / SnippingTool already presented a clipboard snip cue moments ago,
                        // upgrade that active cue's file path to the auto-saved file instead of showing a duplicate cue.
                        if (IsWithinWindow(now, _lastClipboardSnipUtc))
                        {
                            _lastFolderWatcherUtc = now;
                            _lastFolderFilePath = normalizedPath;
                            _lastClipboardSnipUtc = DateTime.MinValue;
                            return ScreenshotCueDeduplicationOutcome.UpgradeExistingFile;
                        }

                        _lastFolderWatcherUtc = now;
                        _lastFolderFilePath = normalizedPath;
                        return ScreenshotCueDeduplicationOutcome.Present;

                    default:
                        return ScreenshotCueDeduplicationOutcome.Present;
                }
            }
        }

        private bool IsWithinWindow(DateTime now, DateTime previous)
        {
            if (previous == DateTime.MinValue)
            {
                return false;
            }

            TimeSpan delta = now - previous;
            return delta >= TimeSpan.Zero && delta <= _window;
        }
    }

    public sealed class ScreenshotDetectedEventArgs : EventArgs
    {
        public ScreenshotDetectedEventArgs(string filePath, ScreenshotCueSource source, DateTime detectedUtc)
        {
            FilePath = filePath;
            Source = source;
            DetectedUtc = detectedUtc;
        }

        public string FilePath { get; }
        public ScreenshotCueSource Source { get; }
        public DateTime DetectedUtc { get; }
    }

    /// <summary>
    /// Event-driven watcher for the Windows Known Folder FOLDERID_Screenshots.
    /// Uses <see cref="FileSystemWatcher"/> with zero polling loops, debounces and retries
    /// file reads until Windows releases the write handle, and gracefully disables watching
    /// when the screenshots folder is unavailable or inaccessible.
    /// </summary>
    public sealed partial class ScreenshotCueMonitor : IDisposable
    {
        public static readonly TimeSpan DefaultDebounceDelay = TimeSpan.FromMilliseconds(150);
        public static readonly TimeSpan DefaultRetryInterval = TimeSpan.FromMilliseconds(150);
        public const int DefaultMaxReadAttempts = 12;

        private readonly object _sync = new object();
        private readonly Func<string> _screenshotsFolderProvider;
        private readonly Func<DateTime> _utcNowProvider;
        private readonly TimeSpan _debounceDelay;
        private readonly TimeSpan _retryInterval;
        private readonly int _maxReadAttempts;
        private readonly Dictionary<string, CancellationTokenSource> _pendingFiles =
            new Dictionary<string, CancellationTokenSource>(StringComparer.OrdinalIgnoreCase);

        private FileSystemWatcher _watcher;
        private string _watchedDirectory;
        private bool _disposed;

        public ScreenshotCueMonitor(
            Func<string> screenshotsFolderProvider = null,
            TimeSpan? debounceDelay = null,
            TimeSpan? retryInterval = null,
            int maxReadAttempts = DefaultMaxReadAttempts,
            Func<DateTime> utcNowProvider = null)
        {
            _screenshotsFolderProvider = screenshotsFolderProvider ?? KnownFolderResolver.TryGetScreenshotsFolderPath;
            _utcNowProvider = utcNowProvider ?? (() => DateTime.UtcNow);
            _debounceDelay = debounceDelay ?? DefaultDebounceDelay;
            if (_debounceDelay < TimeSpan.Zero)
            {
                _debounceDelay = TimeSpan.Zero;
            }

            _retryInterval = retryInterval ?? DefaultRetryInterval;
            if (_retryInterval < TimeSpan.FromMilliseconds(10))
            {
                _retryInterval = TimeSpan.FromMilliseconds(10);
            }

            _maxReadAttempts = Math.Max(1, maxReadAttempts);
        }

        public event EventHandler<ScreenshotDetectedEventArgs> ScreenshotDetected;

        public bool IsWatching
        {
            get
            {
                lock (_sync)
                {
                    return !_disposed && _watcher != null && _watcher.EnableRaisingEvents;
                }
            }
        }

        public string WatchedDirectory
        {
            get
            {
                lock (_sync)
                {
                    return _watchedDirectory;
                }
            }
        }

        /// <summary>
        /// Starts event-driven watching of FOLDERID_Screenshots.
        /// Returns false and disables watching cleanly if the folder cannot be resolved or accessed.
        /// </summary>
        public bool Start()
        {
            lock (_sync)
            {
                if (_disposed)
                {
                    return false;
                }

                if (_watcher != null && _watcher.EnableRaisingEvents)
                {
                    return true;
                }

                string folder = null;
                try
                {
                    folder = _screenshotsFolderProvider?.Invoke();
                }
                catch
                {
                    folder = null;
                }

                if (string.IsNullOrWhiteSpace(folder))
                {
                    DisposeWatcherLocked();
                    return false;
                }

                try
                {
                    if (!Directory.Exists(folder))
                    {
                        DisposeWatcherLocked();
                        return false;
                    }

                    var watcher = new FileSystemWatcher(folder)
                    {
                        IncludeSubdirectories = false,
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.CreationTime | NotifyFilters.LastWrite | NotifyFilters.Size,
                        InternalBufferSize = 32768
                    };

                    watcher.Created += OnFileCreated;
                    watcher.Renamed += OnFileRenamed;
                    watcher.Error += OnWatcherError;
                    watcher.EnableRaisingEvents = true;

                    _watcher = watcher;
                    _watchedDirectory = folder;
                    return true;
                }
                catch
                {
                    DisposeWatcherLocked();
                    return false;
                }
            }
        }

        public void Stop()
        {
            lock (_sync)
            {
                DisposeWatcherLocked();
                CancelPendingFilesLocked();
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                DisposeWatcherLocked();
                CancelPendingFilesLocked();
            }
        }

        private void OnFileCreated(object sender, FileSystemEventArgs e)
        {
            if (e != null)
            {
                EnqueueCandidateFile(e.FullPath);
            }
        }

        private void OnFileRenamed(object sender, RenamedEventArgs e)
        {
            if (e != null)
            {
                EnqueueCandidateFile(e.FullPath);
            }
        }

        private void OnWatcherError(object sender, ErrorEventArgs e)
        {
            // If the watched directory becomes unavailable (e.g. disconnected drive), disable cleanly without polling.
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }

                bool dirAccessible = false;
                try
                {
                    dirAccessible = !string.IsNullOrWhiteSpace(_watchedDirectory) && Directory.Exists(_watchedDirectory);
                }
                catch
                {
                    dirAccessible = false;
                }

                if (!dirAccessible)
                {
                    DisposeWatcherLocked();
                    CancelPendingFilesLocked();
                }
            }
        }

        private void EnqueueCandidateFile(string fullPath)
        {
            if (!ScreenshotCueAttribution.IsSupportedScreenshotExtension(fullPath))
            {
                return;
            }

            CancellationTokenSource cts;
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }

                if (_pendingFiles.TryGetValue(fullPath, out var existing))
                {
                    try { existing.Cancel(); } catch { }
                    try { existing.Dispose(); } catch { }
                }

                cts = new CancellationTokenSource();
                _pendingFiles[fullPath] = cts;
            }

            _ = WaitForFileReadableAndEmitAsync(fullPath, cts);
        }

        private async Task WaitForFileReadableAndEmitAsync(string fullPath, CancellationTokenSource cts)
        {
            CancellationToken token = cts.Token;
            try
            {
                if (_debounceDelay > TimeSpan.Zero)
                {
                    await Task.Delay(_debounceDelay, token).ConfigureAwait(false);
                }

                for (int attempt = 0; attempt < _maxReadAttempts; attempt++)
                {
                    token.ThrowIfCancellationRequested();

                    if (TryProbeFileReady(fullPath))
                    {
                        bool shouldEmit;
                        lock (_sync)
                        {
                            shouldEmit = !_disposed && !token.IsCancellationRequested;
                        }

                        if (shouldEmit)
                        {
                            try
                            {
                                ScreenshotDetected?.Invoke(
                                    this,
                                    new ScreenshotDetectedEventArgs(fullPath, ScreenshotCueSource.FolderWatcher, _utcNowProvider()));
                            }
                            catch
                            {
                                // Never crash background task from subscriber exceptions.
                            }
                        }
                        return;
                    }

                    if (attempt + 1 < _maxReadAttempts)
                    {
                        await Task.Delay(_retryInterval, token).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Superseded by newer event for the same file or monitor stopped/disposed.
            }
            catch
            {
                // Ignore transient I/O errors safely.
            }
            finally
            {
                lock (_sync)
                {
                    if (_pendingFiles.TryGetValue(fullPath, out var current) && ReferenceEquals(current, cts))
                    {
                        _pendingFiles.Remove(fullPath);
                    }
                }

                try { cts.Dispose(); } catch { }
            }
        }

        /// <summary>
        /// Probes whether the screenshot file exists, has non-zero bytes, and can be opened
        /// with <see cref="FileShare.Read"/> (verifying Windows has released its write handle).
        /// </summary>
        internal static bool TryProbeFileReady(string fullPath)
        {
            try
            {
                if (!File.Exists(fullPath))
                {
                    return false;
                }

                using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                return stream.Length > 0;
            }
            catch (IOException)
            {
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }

        private void DisposeWatcherLocked()
        {
            if (_watcher != null)
            {
                try
                {
                    _watcher.EnableRaisingEvents = false;
                    _watcher.Created -= OnFileCreated;
                    _watcher.Renamed -= OnFileRenamed;
                    _watcher.Error -= OnWatcherError;
                    _watcher.Dispose();
                }
                catch { }
                _watcher = null;
            }

            _watchedDirectory = null;
        }

        private void CancelPendingFilesLocked()
        {
            foreach (var kvp in _pendingFiles)
            {
                try { kvp.Value.Cancel(); } catch { }
                try { kvp.Value.Dispose(); } catch { }
            }
            _pendingFiles.Clear();
        }
    }
}
