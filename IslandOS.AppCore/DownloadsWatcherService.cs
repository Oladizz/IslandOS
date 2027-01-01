using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace IslandOS.UI
{
    /// <summary>
    /// Event-driven top-level Downloads folder watcher that tracks browser staging files
    /// (.crdownload, .part, .tmp) without subdirectory recursion, idle polling, or opening file contents.
    /// Throttles progress updates and recovers from FileSystemWatcher buffer overflows via a bounded top-level rescan.
    /// </summary>
    public sealed class DownloadsWatcherService : IDisposable
    {
        public static readonly TimeSpan DefaultThrottleInterval = TimeSpan.FromMilliseconds(500);
        public static readonly TimeSpan DefaultStaleEntryTimeout = TimeSpan.FromSeconds(30);
        public const int DefaultWatcherBufferBytes = 32768;

        private static readonly string[] StagingExtensions = { ".crdownload", ".part", ".tmp" };

        private sealed class TrackedStagingFile
        {
            public string StagingPath;
            public string DisplayName;
            public long BytesTransferred;
            public double BytesPerSecond;
            public DateTime StartedUtc;
            public DateTime LastUpdatedUtc;
            public long LastSampleBytes;
            public DateTime LastSampleUtc;
        }

        private readonly object _sync = new object();
        private readonly Func<string> _downloadsFolderProvider;
        private readonly Func<DateTime> _utcNowProvider;
        private readonly TimeSpan _throttleInterval;
        private readonly TimeSpan _staleEntryTimeout;
        private readonly Dictionary<string, TrackedStagingFile> _tracked = new Dictionary<string, TrackedStagingFile>(StringComparer.OrdinalIgnoreCase);

        private FileSystemWatcher _watcher;
        private Timer _throttleTimer;
        private Timer _staleCleanupTimer;
        private string _watchedDirectory;
        private bool _isEnabled;
        private bool _disposed;
        private bool _hasPendingProgressEmit;
        private DateTime _lastEmitUtc = DateTime.MinValue;
        private BrowserDownloadCompletion _latestCompletion;
        private long _completionSequence;
        private int _overflowRecoveryCount;

        public DownloadsWatcherService(
            Func<string> downloadsFolderProvider = null,
            TimeSpan? throttleInterval = null,
            TimeSpan? staleEntryTimeout = null,
            Func<DateTime> utcNowProvider = null)
        {
            _downloadsFolderProvider = downloadsFolderProvider ?? KnownFolderResolver.TryGetDownloadsFolderPath;
            _utcNowProvider = utcNowProvider ?? (() => DateTime.UtcNow);
            _throttleInterval = throttleInterval ?? DefaultThrottleInterval;
            if (_throttleInterval < TimeSpan.FromMilliseconds(50))
            {
                _throttleInterval = TimeSpan.FromMilliseconds(50);
            }

            _staleEntryTimeout = staleEntryTimeout ?? DefaultStaleEntryTimeout;
            if (_staleEntryTimeout < TimeSpan.FromMilliseconds(100))
            {
                _staleEntryTimeout = TimeSpan.FromMilliseconds(100);
            }
        }

        public event Action<DownloadsWatcherSnapshot> SnapshotChanged;

        public bool IsWatching
        {
            get
            {
                lock (_sync)
                {
                    return _isEnabled && _watcher != null && _watcher.EnableRaisingEvents && !_disposed;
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

        public int OverflowRecoveryCount
        {
            get
            {
                lock (_sync)
                {
                    return _overflowRecoveryCount;
                }
            }
        }

        public static bool IsBrowserStagingFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return false;
            }

            string fileName = Path.GetFileName(path);
            if (string.IsNullOrWhiteSpace(fileName))
            {
                return false;
            }

            for (int i = 0; i < StagingExtensions.Length; i++)
            {
                if (fileName.EndsWith(StagingExtensions[i], StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        public static string DeriveDisplayName(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return "Download";
            }

            string fileName = Path.GetFileName(path);
            if (string.IsNullOrWhiteSpace(fileName))
            {
                return "Download";
            }

            for (int i = 0; i < StagingExtensions.Length; i++)
            {
                string ext = StagingExtensions[i];
                if (fileName.EndsWith(ext, StringComparison.OrdinalIgnoreCase) && fileName.Length > ext.Length)
                {
                    return fileName.Substring(0, fileName.Length - ext.Length);
                }
            }

            return fileName;
        }

        public bool Start()
        {
            DownloadsWatcherSnapshot initialSnapshot = null;
            lock (_sync)
            {
                if (_disposed)
                {
                    return false;
                }

                _isEnabled = true;
                if (_watcher != null)
                {
                    return true;
                }

                string folder = _downloadsFolderProvider?.Invoke();
                if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
                {
                    return false;
                }

                if (!StartWatcherLocked(folder))
                {
                    return false;
                }

                // One-shot bounded top-level scan to pick up any staging files already in progress at startup.
                if (RescanTopLevelLocked(folder))
                {
                    initialSnapshot = BuildSnapshotLocked();
                    _lastEmitUtc = _utcNowProvider();
                }

                UpdateStaleCleanupTimerLocked();
            }

            if (initialSnapshot != null)
            {
                RaiseSnapshot(initialSnapshot);
            }

            return true;
        }

        public void Stop()
        {
            DownloadsWatcherSnapshot clearedSnapshot = null;
            lock (_sync)
            {
                _isEnabled = false;
                DisposeWatcherLocked();
                StopTimersLocked();

                if (_tracked.Count > 0 || _latestCompletion != null)
                {
                    _tracked.Clear();
                    _latestCompletion = null;
                    clearedSnapshot = BuildSnapshotLocked();
                }
            }

            if (clearedSnapshot != null)
            {
                RaiseSnapshot(clearedSnapshot);
            }
        }

        public void SetEnabled(bool enabled)
        {
            if (enabled)
            {
                Start();
            }
            else
            {
                Stop();
            }
        }

        public DownloadsWatcherSnapshot GetSnapshot()
        {
            lock (_sync)
            {
                return BuildSnapshotLocked();
            }
        }

        /// <summary>
        /// Handles FileSystemWatcher Error events (including InternalBufferOverflowException)
        /// by performing a bounded top-level rescan and pruning stale entries.
        /// </summary>
        public void HandleWatcherError(Exception exception)
        {
            DownloadsWatcherSnapshot snapshotToEmit = null;

            lock (_sync)
            {
                if (_disposed || !_isEnabled)
                {
                    return;
                }

                _overflowRecoveryCount++;
                string folder = _watchedDirectory;
                if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
                {
                    folder = _downloadsFolderProvider?.Invoke();
                }

                if (!string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder))
                {
                    RescanTopLevelLocked(folder);
                    EnsureWatcherHealthyLocked(folder);
                    UpdateStaleCleanupTimerLocked();
                    snapshotToEmit = BuildSnapshotLocked();
                    _lastEmitUtc = _utcNowProvider();
                    _hasPendingProgressEmit = false;
                }
                else if (_tracked.Count > 0)
                {
                    _tracked.Clear();
                    StopTimersLocked();
                    snapshotToEmit = BuildSnapshotLocked();
                }
            }

            if (snapshotToEmit != null)
            {
                RaiseSnapshot(snapshotToEmit);
            }
        }

        /// <summary>
        /// Evaluates stale tracked staging files against the stale timeout and removes deleted or abandoned entries.
        /// Exposed internally so tests can trigger deterministic stale cleanup without waiting real wall-clock time.
        /// </summary>
        internal void PruneStaleEntriesNow()
        {
            DownloadsWatcherSnapshot snapshotToEmit = null;
            lock (_sync)
            {
                if (_disposed || !_isEnabled || _tracked.Count == 0)
                {
                    return;
                }

                if (PruneStaleEntriesLocked(_utcNowProvider()))
                {
                    snapshotToEmit = BuildSnapshotLocked();
                    _lastEmitUtc = _utcNowProvider();
                    _hasPendingProgressEmit = false;
                }

                UpdateStaleCleanupTimerLocked();
            }

            if (snapshotToEmit != null)
            {
                RaiseSnapshot(snapshotToEmit);
            }
        }

        /// <summary>
        /// Processes a staging file creation or write event (internal entry point for both FileSystemWatcher and tests).
        /// </summary>
        internal void ProcessFileActivity(string fullPath, long? knownSizeOverride = null)
        {
            if (string.IsNullOrWhiteSpace(fullPath) || !IsBrowserStagingFile(fullPath))
            {
                return;
            }

            DownloadsWatcherSnapshot immediateSnapshot = null;
            lock (_sync)
            {
                if (_disposed || !_isEnabled)
                {
                    return;
                }

                if (!IsDirectChildOfWatchedDirectoryLocked(fullPath))
                {
                    return;
                }

                DateTime now = _utcNowProvider();
                long size = knownSizeOverride ?? TryGetFileLength(fullPath);
                if (size < 0)
                {
                    // File vanished before we could inspect metadata.
                    if (_tracked.Remove(fullPath))
                    {
                        UpdateStaleCleanupTimerLocked();
                        immediateSnapshot = BuildSnapshotLocked();
                        _lastEmitUtc = now;
                        _hasPendingProgressEmit = false;
                    }
                }
                else
                {
                    bool isNew = !_tracked.TryGetValue(fullPath, out var entry);
                    if (isNew)
                    {
                        entry = new TrackedStagingFile
                        {
                            StagingPath = fullPath,
                            DisplayName = DeriveDisplayName(fullPath),
                            BytesTransferred = size,
                            BytesPerSecond = 0,
                            StartedUtc = now,
                            LastUpdatedUtc = now,
                            LastSampleBytes = size,
                            LastSampleUtc = now
                        };
                        _tracked[fullPath] = entry;
                    }
                    else
                    {
                        UpdateTrackedEntryMetrics(entry, size, now);
                    }

                    UpdateStaleCleanupTimerLocked();

                    // Emit immediately if throttle window has elapsed (or first active download), otherwise coalesce.
                    TimeSpan elapsedSinceEmit = now - _lastEmitUtc;
                    if (_lastEmitUtc == DateTime.MinValue || elapsedSinceEmit >= _throttleInterval)
                    {
                        _lastEmitUtc = now;
                        _hasPendingProgressEmit = false;
                        StopThrottleTimerLocked();
                        immediateSnapshot = BuildSnapshotLocked();
                    }
                    else
                    {
                        _hasPendingProgressEmit = true;
                        ScheduleThrottleTimerLocked(_throttleInterval - elapsedSinceEmit);
                    }
                }
            }

            if (immediateSnapshot != null)
            {
                RaiseSnapshot(immediateSnapshot);
            }
        }

        /// <summary>
        /// Processes a staging file deletion event (canceled/aborted download).
        /// </summary>
        internal void ProcessFileDeleted(string fullPath)
        {
            if (string.IsNullOrWhiteSpace(fullPath))
            {
                return;
            }

            DownloadsWatcherSnapshot immediateSnapshot = null;
            lock (_sync)
            {
                if (_disposed || !_isEnabled)
                {
                    return;
                }

                if (_tracked.Remove(fullPath))
                {
                    DateTime now = _utcNowProvider();
                    _lastEmitUtc = now;
                    _hasPendingProgressEmit = false;
                    StopThrottleTimerLocked();
                    UpdateStaleCleanupTimerLocked();
                    immediateSnapshot = BuildSnapshotLocked();
                }
            }

            if (immediateSnapshot != null)
            {
                RaiseSnapshot(immediateSnapshot);
            }
        }

        /// <summary>
        /// Processes a rename event:
        /// - Staging -> Final file: completes the download and emits completion cue.
        /// - Staging -> Staging file: transfers tracked entry to new staging path.
        /// </summary>
        internal void ProcessFileRenamed(string oldFullPath, string newFullPath, long? knownFinalSizeOverride = null)
        {
            if (string.IsNullOrWhiteSpace(oldFullPath) || string.IsNullOrWhiteSpace(newFullPath))
            {
                return;
            }

            bool oldIsStaging = IsBrowserStagingFile(oldFullPath);
            bool newIsStaging = IsBrowserStagingFile(newFullPath);

            DownloadsWatcherSnapshot immediateSnapshot = null;
            lock (_sync)
            {
                if (_disposed || !_isEnabled)
                {
                    return;
                }

                DateTime now = _utcNowProvider();

                if (oldIsStaging && !newIsStaging)
                {
                    long lastKnownBytes = 0;
                    if (_tracked.TryGetValue(oldFullPath, out var existing))
                    {
                        lastKnownBytes = existing.BytesTransferred;
                        _tracked.Remove(oldFullPath);
                    }

                    long finalSize = knownFinalSizeOverride ?? TryGetFileLength(newFullPath);
                    if (finalSize < 0)
                    {
                        finalSize = lastKnownBytes;
                    }

                    _completionSequence++;
                    _latestCompletion = new BrowserDownloadCompletion(
                        newFullPath,
                        Path.GetFileName(newFullPath),
                        finalSize,
                        now);

                    _lastEmitUtc = now;
                    _hasPendingProgressEmit = false;
                    StopThrottleTimerLocked();
                    UpdateStaleCleanupTimerLocked();
                    immediateSnapshot = BuildSnapshotLocked();
                }
                else if (oldIsStaging && newIsStaging)
                {
                    if (_tracked.TryGetValue(oldFullPath, out var existing))
                    {
                        _tracked.Remove(oldFullPath);
                        existing.StagingPath = newFullPath;
                        existing.DisplayName = DeriveDisplayName(newFullPath);
                        existing.LastUpdatedUtc = now;
                        _tracked[newFullPath] = existing;
                    }
                    else if (IsDirectChildOfWatchedDirectoryLocked(newFullPath))
                    {
                        long size = knownFinalSizeOverride ?? TryGetFileLength(newFullPath);
                        if (size >= 0)
                        {
                            _tracked[newFullPath] = new TrackedStagingFile
                            {
                                StagingPath = newFullPath,
                                DisplayName = DeriveDisplayName(newFullPath),
                                BytesTransferred = size,
                                BytesPerSecond = 0,
                                StartedUtc = now,
                                LastUpdatedUtc = now,
                                LastSampleBytes = size,
                                LastSampleUtc = now
                            };
                        }
                    }

                    UpdateStaleCleanupTimerLocked();
                    TimeSpan elapsedSinceEmit = now - _lastEmitUtc;
                    if (_lastEmitUtc == DateTime.MinValue || elapsedSinceEmit >= _throttleInterval)
                    {
                        _lastEmitUtc = now;
                        _hasPendingProgressEmit = false;
                        StopThrottleTimerLocked();
                        immediateSnapshot = BuildSnapshotLocked();
                    }
                    else
                    {
                        _hasPendingProgressEmit = true;
                        ScheduleThrottleTimerLocked(_throttleInterval - elapsedSinceEmit);
                    }
                }
                else if (!oldIsStaging && newIsStaging)
                {
                    // Rare case where a file is renamed into a staging extension.
                    long size = knownFinalSizeOverride ?? TryGetFileLength(newFullPath);
                    if (size >= 0 && IsDirectChildOfWatchedDirectoryLocked(newFullPath))
                    {
                        _tracked[newFullPath] = new TrackedStagingFile
                        {
                            StagingPath = newFullPath,
                            DisplayName = DeriveDisplayName(newFullPath),
                            BytesTransferred = size,
                            BytesPerSecond = 0,
                            StartedUtc = now,
                            LastUpdatedUtc = now,
                            LastSampleBytes = size,
                            LastSampleUtc = now
                        };
                        UpdateStaleCleanupTimerLocked();
                        _lastEmitUtc = now;
                        _hasPendingProgressEmit = false;
                        immediateSnapshot = BuildSnapshotLocked();
                    }
                }
            }

            if (immediateSnapshot != null)
            {
                RaiseSnapshot(immediateSnapshot);
            }
        }

        private bool StartWatcherLocked(string folder)
        {
            try
            {
                var watcher = new FileSystemWatcher(folder)
                {
                    IncludeSubdirectories = false,
                    InternalBufferSize = DefaultWatcherBufferBytes,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.LastWrite
                };

                watcher.Created += OnWatcherCreatedOrChanged;
                watcher.Changed += OnWatcherCreatedOrChanged;
                watcher.Deleted += OnWatcherDeleted;
                watcher.Renamed += OnWatcherRenamed;
                watcher.Error += OnWatcherError;
                watcher.EnableRaisingEvents = true;

                _watcher = watcher;
                _watchedDirectory = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                return true;
            }
            catch
            {
                DisposeWatcherLocked();
                return false;
            }
        }

        private void EnsureWatcherHealthyLocked(string folder)
        {
            if (_watcher == null)
            {
                StartWatcherLocked(folder);
                return;
            }

            try
            {
                if (!_watcher.EnableRaisingEvents)
                {
                    _watcher.EnableRaisingEvents = true;
                }
            }
            catch
            {
                DisposeWatcherLocked();
                StartWatcherLocked(folder);
            }
        }

        private void DisposeWatcherLocked()
        {
            if (_watcher != null)
            {
                try
                {
                    _watcher.EnableRaisingEvents = false;
                    _watcher.Created -= OnWatcherCreatedOrChanged;
                    _watcher.Changed -= OnWatcherCreatedOrChanged;
                    _watcher.Deleted -= OnWatcherDeleted;
                    _watcher.Renamed -= OnWatcherRenamed;
                    _watcher.Error -= OnWatcherError;
                    _watcher.Dispose();
                }
                catch { }
                _watcher = null;
            }
            _watchedDirectory = null;
        }

        private bool RescanTopLevelLocked(string folder)
        {
            bool changed = false;
            DateTime now = _utcNowProvider();
            var discovered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                foreach (string filePath in Directory.EnumerateFiles(folder, "*", SearchOption.TopDirectoryOnly))
                {
                    if (!IsBrowserStagingFile(filePath))
                    {
                        continue;
                    }

                    long size = TryGetFileLength(filePath);
                    if (size < 0)
                    {
                        continue;
                    }

                    discovered.Add(filePath);
                    if (_tracked.TryGetValue(filePath, out var existing))
                    {
                        if (existing.BytesTransferred != size)
                        {
                            UpdateTrackedEntryMetrics(existing, size, now);
                            changed = true;
                        }
                        else
                        {
                            existing.LastUpdatedUtc = now;
                        }
                    }
                    else
                    {
                        _tracked[filePath] = new TrackedStagingFile
                        {
                            StagingPath = filePath,
                            DisplayName = DeriveDisplayName(filePath),
                            BytesTransferred = size,
                            BytesPerSecond = 0,
                            StartedUtc = now,
                            LastUpdatedUtc = now,
                            LastSampleBytes = size,
                            LastSampleUtc = now
                        };
                        changed = true;
                    }
                }
            }
            catch
            {
                // Best-effort bounded top-level scan.
            }

            if (_tracked.Count > 0)
            {
                List<string> staleKeys = null;
                foreach (string key in _tracked.Keys)
                {
                    if (!discovered.Contains(key))
                    {
                        staleKeys ??= new List<string>();
                        staleKeys.Add(key);
                    }
                }

                if (staleKeys != null)
                {
                    foreach (string key in staleKeys)
                    {
                        _tracked.Remove(key);
                        changed = true;
                    }
                }
            }

            return changed;
        }

        private bool PruneStaleEntriesLocked(DateTime now)
        {
            List<string> toRemove = null;
            foreach (var kvp in _tracked)
            {
                var entry = kvp.Value;
                long currentLength = TryGetFileLength(entry.StagingPath);
                if (currentLength < 0)
                {
                    toRemove ??= new List<string>();
                    toRemove.Add(kvp.Key);
                    continue;
                }

                if (currentLength != entry.BytesTransferred)
                {
                    UpdateTrackedEntryMetrics(entry, currentLength, now);
                    continue;
                }

                if (now - entry.LastUpdatedUtc >= _staleEntryTimeout)
                {
                    toRemove ??= new List<string>();
                    toRemove.Add(kvp.Key);
                }
            }

            if (toRemove == null)
            {
                return false;
            }

            foreach (string key in toRemove)
            {
                _tracked.Remove(key);
            }

            return true;
        }

        private bool IsDirectChildOfWatchedDirectoryLocked(string fullPath)
        {
            if (string.IsNullOrWhiteSpace(_watchedDirectory))
            {
                return true;
            }

            try
            {
                string parent = Path.GetDirectoryName(Path.GetFullPath(fullPath));
                if (string.IsNullOrWhiteSpace(parent))
                {
                    return false;
                }

                string normalizedParent = parent.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                return string.Equals(normalizedParent, _watchedDirectory, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static void UpdateTrackedEntryMetrics(TrackedStagingFile entry, long newSize, DateTime now)
        {
            double elapsedSec = (now - entry.LastSampleUtc).TotalSeconds;
            if (elapsedSec >= 0.25)
            {
                long delta = newSize - entry.LastSampleBytes;
                if (delta > 0)
                {
                    double instantBps = delta / elapsedSec;
                    entry.BytesPerSecond = entry.BytesPerSecond > 0
                        ? (entry.BytesPerSecond * 0.6) + (instantBps * 0.4)
                        : instantBps;
                }
                else
                {
                    entry.BytesPerSecond = 0;
                }

                entry.LastSampleBytes = newSize;
                entry.LastSampleUtc = now;
            }

            entry.BytesTransferred = newSize;
            entry.LastUpdatedUtc = now;
        }

        private static long TryGetFileLength(string path)
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists)
                {
                    return -1;
                }

                // Reads directory entry metadata only; never opens or reads file contents.
                return info.Length;
            }
            catch
            {
                return -1;
            }
        }

        private void ScheduleThrottleTimerLocked(TimeSpan delay)
        {
            int dueMs = Math.Max(15, (int)Math.Ceiling(delay.TotalMilliseconds));
            if (_throttleTimer == null)
            {
                _throttleTimer = new Timer(OnThrottleTimerElapsed, null, dueMs, Timeout.Infinite);
            }
            else
            {
                _throttleTimer.Change(dueMs, Timeout.Infinite);
            }
        }

        private void StopThrottleTimerLocked()
        {
            _throttleTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        }

        private void UpdateStaleCleanupTimerLocked()
        {
            if (_tracked.Count == 0)
            {
                _staleCleanupTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                return;
            }

            int checkMs = Math.Max(200, (int)Math.Ceiling(_staleEntryTimeout.TotalMilliseconds));
            if (_staleCleanupTimer == null)
            {
                _staleCleanupTimer = new Timer(OnStaleCleanupTimerElapsed, null, checkMs, Timeout.Infinite);
            }
            else
            {
                _staleCleanupTimer.Change(checkMs, Timeout.Infinite);
            }
        }

        private void StopTimersLocked()
        {
            _throttleTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            _staleCleanupTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            _hasPendingProgressEmit = false;
        }

        private void OnThrottleTimerElapsed(object state)
        {
            DownloadsWatcherSnapshot snapshot = null;
            lock (_sync)
            {
                if (_disposed || !_isEnabled || !_hasPendingProgressEmit)
                {
                    return;
                }

                _hasPendingProgressEmit = false;
                _lastEmitUtc = _utcNowProvider();
                snapshot = BuildSnapshotLocked();
            }

            if (snapshot != null)
            {
                RaiseSnapshot(snapshot);
            }
        }

        private void OnStaleCleanupTimerElapsed(object state)
        {
            PruneStaleEntriesNow();
        }

        private void OnWatcherCreatedOrChanged(object sender, FileSystemEventArgs e)
        {
            ProcessFileActivity(e.FullPath);
        }

        private void OnWatcherDeleted(object sender, FileSystemEventArgs e)
        {
            ProcessFileDeleted(e.FullPath);
        }

        private void OnWatcherRenamed(object sender, RenamedEventArgs e)
        {
            ProcessFileRenamed(e.OldFullPath, e.FullPath);
        }

        private void OnWatcherError(object sender, ErrorEventArgs e)
        {
            HandleWatcherError(e?.GetException());
        }

        private DownloadsWatcherSnapshot BuildSnapshotLocked()
        {
            if (_tracked.Count == 0)
            {
                return new DownloadsWatcherSnapshot(
                    Array.Empty<BrowserDownloadEntry>(),
                    _latestCompletion,
                    _completionSequence);
            }

            var list = _tracked.Values
                .OrderByDescending(v => v.LastUpdatedUtc)
                .Select(v => new BrowserDownloadEntry(
                    v.StagingPath,
                    v.DisplayName,
                    v.BytesTransferred,
                    v.BytesPerSecond,
                    v.StartedUtc,
                    v.LastUpdatedUtc))
                .ToArray();

            return new DownloadsWatcherSnapshot(list, _latestCompletion, _completionSequence);
        }

        private void RaiseSnapshot(DownloadsWatcherSnapshot snapshot)
        {
            try
            {
                SnapshotChanged?.Invoke(snapshot);
            }
            catch { }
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
                _isEnabled = false;
                DisposeWatcherLocked();

                try { _throttleTimer?.Dispose(); } catch { }
                _throttleTimer = null;

                try { _staleCleanupTimer?.Dispose(); } catch { }
                _staleCleanupTimer = null;

                _tracked.Clear();
            }
        }
    }
}
