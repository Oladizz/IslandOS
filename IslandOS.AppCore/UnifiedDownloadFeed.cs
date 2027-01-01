using System;
using System.Collections.Generic;
using System.Threading;

namespace IslandOS.UI
{
    /// <summary>
    /// Unifies browser downloads (DownloadsWatcherService), app installer updates (AppUpdateService),
    /// and offline voice model downloads (TinyAsrService) into a single collapsed pill download state feed.
    /// Emits screen-reader announcements strictly on completion or failure transitions.
    /// </summary>
    public sealed class UnifiedDownloadFeed : IDisposable
    {
        public static readonly TimeSpan DefaultCompletionDisplayDuration = TimeSpan.FromSeconds(12);
        public const string DownloadAnnouncementActivityId = "islandos-download-status";

        private readonly object _sync = new object();
        private readonly TimeSpan _completionDisplayDuration;
        private readonly Func<DateTime> _utcNowProvider;

        private Timer _completionExpiryTimer;
        private bool _disposed;

        // Browser source state
        private IReadOnlyList<BrowserDownloadEntry> _browserActive = Array.Empty<BrowserDownloadEntry>();
        private long _lastProcessedBrowserCompletionSeq;

        // AppUpdateService source state
        private bool _updateDownloading;
        private int _updatePercent;
        private string _updateVersion;

        // TinyAsrService source state
        private bool _tinyAsrDownloading;
        private int _tinyAsrPercent;

        // Temporary completion / failure cue state
        private DownloadVisualState _transientCueState = DownloadVisualState.Idle;
        private UnifiedDownloadItem _transientCueItem;
        private DateTime _transientCueExpiresUtc = DateTime.MinValue;
        private bool _completionExpiryPaused;
        private TimeSpan _remainingCompletionDuration = TimeSpan.Zero;

        private UnifiedDownloadSnapshot _currentSnapshot = UnifiedDownloadSnapshot.Idle;

        public UnifiedDownloadFeed(
            TimeSpan? completionDisplayDuration = null,
            Func<DateTime> utcNowProvider = null)
        {
            _completionDisplayDuration = completionDisplayDuration ?? DefaultCompletionDisplayDuration;
            if (_completionDisplayDuration < TimeSpan.FromMilliseconds(50))
            {
                _completionDisplayDuration = TimeSpan.FromMilliseconds(50);
            }
            _utcNowProvider = utcNowProvider ?? (() => DateTime.UtcNow);
        }

        public event Action<UnifiedDownloadSnapshot> StateChanged;

        public UnifiedDownloadSnapshot CurrentSnapshot
        {
            get
            {
                lock (_sync)
                {
                    return _currentSnapshot;
                }
            }
        }

        public bool IsCompletionExpiryPaused
        {
            get
            {
                lock (_sync)
                {
                    return _completionExpiryPaused;
                }
            }
        }

        public void ReportBrowserSnapshot(DownloadsWatcherSnapshot watcherSnapshot)
        {
            UnifiedDownloadSnapshot next = null;
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }

                DownloadsWatcherSnapshot snap = watcherSnapshot ?? DownloadsWatcherSnapshot.Empty;
                _browserActive = snap.ActiveDownloads ?? Array.Empty<BrowserDownloadEntry>();

                DownloadAnnouncement announcement = null;
                if (snap.LatestCompletion != null && snap.CompletionSequence > _lastProcessedBrowserCompletionSeq)
                {
                    _lastProcessedBrowserCompletionSeq = snap.CompletionSequence;
                    var done = snap.LatestCompletion;
                    string title = string.IsNullOrWhiteSpace(done.DisplayName) ? "File" : done.DisplayName;
                    string sizeSuffix = done.BytesTransferred > 0
                        ? $" ({DownloadFormattingHelper.FormatBytes(done.BytesTransferred)})"
                        : string.Empty;

                    SetTransientCueLocked(
                        DownloadVisualState.Completed,
                        new UnifiedDownloadItem(
                            Source: DownloadSource.Browser,
                            Title: title,
                            IsIndeterminate: false,
                            Percent: 100,
                            BytesTransferred: done.BytesTransferred,
                            BytesPerSecond: 0,
                            FinalFilePath: done.FinalPath,
                            TargetTab: "Shelf",
                            CompactLabel: "Done",
                            TooltipText: $"Downloaded {title}{sizeSuffix} — click for Open or Add to Shelf",
                            AccessibleName: $"Download complete: {title}. Click for Open or Add to Shelf actions"));

                    announcement = new DownloadAnnouncement(
                        $"Download complete: {title}",
                        IsAlert: false,
                        ActivityId: DownloadAnnouncementActivityId);
                }

                next = RecomputeLocked(announcement);
            }

            if (next != null)
            {
                RaiseStateChanged(next);
            }
        }

        public void ClearBrowserDownloads()
        {
            UnifiedDownloadSnapshot next = null;
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }

                _browserActive = Array.Empty<BrowserDownloadEntry>();
                if (_transientCueItem != null && _transientCueItem.Source == DownloadSource.Browser)
                {
                    ClearTransientCueLocked();
                }

                next = RecomputeLocked(announcement: null);
            }

            if (next != null)
            {
                RaiseStateChanged(next);
            }
        }

        public void ReportAppUpdateStatus(UpdateStatusSnapshot snapshot)
        {
            if (snapshot == null)
            {
                return;
            }

            UnifiedDownloadSnapshot next = null;
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }

                bool wasDownloading = _updateDownloading;
                DownloadAnnouncement announcement = null;

                if (snapshot.Stage == UpdateStage.Downloading)
                {
                    _updateDownloading = true;
                    _updatePercent = Math.Clamp(snapshot.DownloadPercent, 0, 100);
                    _updateVersion = string.IsNullOrWhiteSpace(snapshot.AvailableVersion)
                        ? _updateVersion
                        : snapshot.AvailableVersion;
                }
                else
                {
                    _updateDownloading = false;

                    if (wasDownloading && snapshot.Stage == UpdateStage.ReadyToInstall)
                    {
                        string ver = !string.IsNullOrWhiteSpace(snapshot.AvailableVersion)
                            ? snapshot.AvailableVersion
                            : _updateVersion;
                        string title = string.IsNullOrWhiteSpace(ver) ? "IslandOS update" : $"IslandOS v{ver}";

                        SetTransientCueLocked(
                            DownloadVisualState.Completed,
                            new UnifiedDownloadItem(
                                Source: DownloadSource.AppUpdate,
                                Title: title,
                                IsIndeterminate: false,
                                Percent: 100,
                                BytesTransferred: 0,
                                BytesPerSecond: 0,
                                FinalFilePath: null,
                                TargetTab: "Settings",
                                CompactLabel: "Done",
                                TooltipText: $"{title} downloaded — click to open Settings",
                                AccessibleName: $"{title} downloaded. Click to open Settings"));

                        announcement = new DownloadAnnouncement(
                            $"{title} download complete. Open Settings to install.",
                            IsAlert: false,
                            ActivityId: DownloadAnnouncementActivityId);
                    }
                    else if (wasDownloading && snapshot.Stage == UpdateStage.Failed)
                    {
                        string reason = string.IsNullOrWhiteSpace(snapshot.Message)
                            ? "Update download failed."
                            : snapshot.Message;

                        SetTransientCueLocked(
                            DownloadVisualState.Failed,
                            new UnifiedDownloadItem(
                                Source: DownloadSource.AppUpdate,
                                Title: "IslandOS update",
                                IsIndeterminate: false,
                                Percent: 0,
                                BytesTransferred: 0,
                                BytesPerSecond: 0,
                                FinalFilePath: null,
                                TargetTab: "Settings",
                                CompactLabel: "Failed",
                                TooltipText: $"{reason} — click to open Settings",
                                AccessibleName: $"Update download failed: {reason}",
                                ErrorMessage: reason));

                        announcement = new DownloadAnnouncement(
                            reason,
                            IsAlert: true,
                            ActivityId: DownloadAnnouncementActivityId);
                    }
                }

                next = RecomputeLocked(announcement);
            }

            if (next != null)
            {
                RaiseStateChanged(next);
            }
        }

        public void ReportTinyAsrStatus(TinyAsrStatusSnapshot snapshot)
        {
            if (snapshot == null)
            {
                return;
            }

            UnifiedDownloadSnapshot next = null;
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }

                bool wasDownloading = _tinyAsrDownloading;
                DownloadAnnouncement announcement = null;

                if (snapshot.IsDownloading)
                {
                    _tinyAsrDownloading = true;
                    _tinyAsrPercent = Math.Clamp(snapshot.DownloadPercent, 0, 100);
                }
                else
                {
                    _tinyAsrDownloading = false;

                    if (wasDownloading)
                    {
                        bool succeeded = snapshot.ModelsLoaded || snapshot.ModelsDownloaded || snapshot.DownloadPercent >= 100;
                        if (succeeded)
                        {
                            SetTransientCueLocked(
                                DownloadVisualState.Completed,
                                new UnifiedDownloadItem(
                                    Source: DownloadSource.TinyAsr,
                                    Title: "Voice model",
                                    IsIndeterminate: false,
                                    Percent: 100,
                                    BytesTransferred: 0,
                                    BytesPerSecond: 0,
                                    FinalFilePath: null,
                                    TargetTab: "Voice",
                                    CompactLabel: "Done",
                                    TooltipText: "TinyASR voice model downloaded — click to open Voice",
                                    AccessibleName: "TinyASR voice model downloaded. Click to open Voice"));

                            announcement = new DownloadAnnouncement(
                                "TinyASR voice model download complete.",
                                IsAlert: false,
                                ActivityId: DownloadAnnouncementActivityId);
                        }
                        else
                        {
                            string reason = string.IsNullOrWhiteSpace(snapshot.StatusMessage)
                                ? "Voice model download failed."
                                : snapshot.StatusMessage;

                            SetTransientCueLocked(
                                DownloadVisualState.Failed,
                                new UnifiedDownloadItem(
                                    Source: DownloadSource.TinyAsr,
                                    Title: "Voice model",
                                    IsIndeterminate: false,
                                    Percent: 0,
                                    BytesTransferred: 0,
                                    BytesPerSecond: 0,
                                    FinalFilePath: null,
                                    TargetTab: "Voice",
                                    CompactLabel: "Failed",
                                    TooltipText: $"{reason} — click to open Voice",
                                    AccessibleName: $"Voice model download failed: {reason}",
                                    ErrorMessage: reason));

                            announcement = new DownloadAnnouncement(
                                reason,
                                IsAlert: true,
                                ActivityId: DownloadAnnouncementActivityId);
                        }
                    }
                }

                next = RecomputeLocked(announcement);
            }

            if (next != null)
            {
                RaiseStateChanged(next);
            }
        }

        public void DismissCompletionCue()
        {
            UnifiedDownloadSnapshot next = null;
            lock (_sync)
            {
                if (_disposed || _transientCueState == DownloadVisualState.Idle)
                {
                    return;
                }

                ClearTransientCueLocked();
                next = RecomputeLocked(announcement: null);
            }

            if (next != null)
            {
                RaiseStateChanged(next);
            }
        }

        public void PauseCompletionExpiry()
        {
            lock (_sync)
            {
                if (_disposed || _completionExpiryPaused)
                {
                    return;
                }

                _completionExpiryPaused = true;
                if (_transientCueState != DownloadVisualState.Idle)
                {
                    TimeSpan remaining = _transientCueExpiresUtc - _utcNowProvider();
                    _remainingCompletionDuration = remaining > TimeSpan.FromMilliseconds(50)
                        ? remaining
                        : TimeSpan.FromMilliseconds(50);
                }
                else
                {
                    _remainingCompletionDuration = TimeSpan.Zero;
                }

                _completionExpiryTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            }
        }

        public void ResumeCompletionExpiry()
        {
            lock (_sync)
            {
                if (_disposed || !_completionExpiryPaused)
                {
                    return;
                }

                _completionExpiryPaused = false;
                if (_transientCueState != DownloadVisualState.Idle)
                {
                    TimeSpan resumeDuration = _remainingCompletionDuration > TimeSpan.FromMilliseconds(50)
                        ? _remainingCompletionDuration
                        : TimeSpan.FromMilliseconds(50);
                    _transientCueExpiresUtc = _utcNowProvider() + resumeDuration;
                    ScheduleCompletionExpiryTimerLocked(resumeDuration);
                }
                else
                {
                    _remainingCompletionDuration = TimeSpan.Zero;
                }
            }
        }

        internal void ExpireTransientCueNow()
        {
            UnifiedDownloadSnapshot next = null;
            lock (_sync)
            {
                if (_disposed || _transientCueState == DownloadVisualState.Idle || _completionExpiryPaused)
                {
                    return;
                }

                if (_utcNowProvider() >= _transientCueExpiresUtc)
                {
                    ClearTransientCueLocked();
                    next = RecomputeLocked(announcement: null);
                }
            }

            if (next != null)
            {
                RaiseStateChanged(next);
            }
        }

        private void SetTransientCueLocked(DownloadVisualState state, UnifiedDownloadItem item)
        {
            _transientCueState = state;
            _transientCueItem = item;
            _remainingCompletionDuration = _completionDisplayDuration;

            if (_completionExpiryPaused)
            {
                _transientCueExpiresUtc = DateTime.MaxValue;
                _completionExpiryTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                return;
            }

            _transientCueExpiresUtc = _utcNowProvider() + _completionDisplayDuration;
            ScheduleCompletionExpiryTimerLocked(_completionDisplayDuration);
        }

        private void ScheduleCompletionExpiryTimerLocked(TimeSpan duration)
        {
            int dueMs = Math.Max(50, (int)Math.Ceiling(duration.TotalMilliseconds));
            if (_completionExpiryTimer == null)
            {
                _completionExpiryTimer = new Timer(OnCompletionExpiryTimerElapsed, null, dueMs, Timeout.Infinite);
            }
            else
            {
                _completionExpiryTimer.Change(dueMs, Timeout.Infinite);
            }
        }

        private void ClearTransientCueLocked()
        {
            _transientCueState = DownloadVisualState.Idle;
            _transientCueItem = null;
            _transientCueExpiresUtc = DateTime.MinValue;
            _remainingCompletionDuration = TimeSpan.Zero;
            _completionExpiryTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        }

        private void OnCompletionExpiryTimerElapsed(object state)
        {
            UnifiedDownloadSnapshot next = null;
            lock (_sync)
            {
                if (_disposed || _transientCueState == DownloadVisualState.Idle || _completionExpiryPaused)
                {
                    return;
                }

                TimeSpan remaining = _transientCueExpiresUtc - _utcNowProvider();
                if (remaining > TimeSpan.Zero)
                {
                    int retryMs = Math.Max(15, (int)Math.Ceiling(remaining.TotalMilliseconds));
                    _completionExpiryTimer?.Change(retryMs, Timeout.Infinite);
                    return;
                }

                ClearTransientCueLocked();
                next = RecomputeLocked(announcement: null);
            }

            if (next != null)
            {
                RaiseStateChanged(next);
            }
        }

        private UnifiedDownloadSnapshot RecomputeLocked(DownloadAnnouncement announcement)
        {
            int activeCount = (_updateDownloading ? 1 : 0)
                + (_tinyAsrDownloading ? 1 : 0)
                + _browserActive.Count;

            UnifiedDownloadSnapshot next;
            if (activeCount > 0)
            {
                UnifiedDownloadItem primary = ResolvePrimaryActiveItemLocked(activeCount);
                next = new UnifiedDownloadSnapshot(
                    DownloadVisualState.Active,
                    primary,
                    activeCount,
                    announcement);
            }
            else if (_transientCueState != DownloadVisualState.Idle && _transientCueItem != null)
            {
                next = new UnifiedDownloadSnapshot(
                    _transientCueState,
                    _transientCueItem,
                    0,
                    announcement);
            }
            else
            {
                next = announcement != null
                    ? new UnifiedDownloadSnapshot(DownloadVisualState.Idle, null, 0, announcement)
                    : UnifiedDownloadSnapshot.Idle;
            }

            bool changed = announcement != null || !SnapshotsEquivalent(_currentSnapshot, next);
            _currentSnapshot = next;
            return changed ? next : null;
        }

        private UnifiedDownloadItem ResolvePrimaryActiveItemLocked(int activeCount)
        {
            string multiSuffix = activeCount > 1 ? $" (+{activeCount - 1} more)" : string.Empty;

            if (_updateDownloading)
            {
                string title = string.IsNullOrWhiteSpace(_updateVersion)
                    ? "IslandOS update"
                    : $"IslandOS v{_updateVersion}";
                string pctLabel = $"{_updatePercent}%";
                return new UnifiedDownloadItem(
                    Source: DownloadSource.AppUpdate,
                    Title: title,
                    IsIndeterminate: false,
                    Percent: _updatePercent,
                    BytesTransferred: 0,
                    BytesPerSecond: 0,
                    FinalFilePath: null,
                    TargetTab: "Settings",
                    CompactLabel: pctLabel,
                    TooltipText: $"Downloading {title}: {pctLabel}{multiSuffix} — click to open Settings",
                    AccessibleName: $"Downloading {title}, {pctLabel}");
            }

            if (_tinyAsrDownloading)
            {
                string pctLabel = $"{_tinyAsrPercent}%";
                return new UnifiedDownloadItem(
                    Source: DownloadSource.TinyAsr,
                    Title: "Voice model",
                    IsIndeterminate: false,
                    Percent: _tinyAsrPercent,
                    BytesTransferred: 0,
                    BytesPerSecond: 0,
                    FinalFilePath: null,
                    TargetTab: "Voice",
                    CompactLabel: pctLabel,
                    TooltipText: $"Downloading TinyASR voice model: {pctLabel}{multiSuffix} — click to open Voice",
                    AccessibleName: $"Downloading TinyASR voice model, {pctLabel}");
            }

            var browser = _browserActive[0];
            string compact = DownloadFormattingHelper.FormatCompactBrowserProgress(
                browser.BytesTransferred,
                browser.BytesPerSecond);
            string bytesText = DownloadFormattingHelper.FormatBytes(browser.BytesTransferred);
            string speedText = DownloadFormattingHelper.FormatSpeed(browser.BytesPerSecond);
            string metrics = string.IsNullOrEmpty(speedText)
                ? bytesText
                : $"{bytesText} · {speedText}";

            return new UnifiedDownloadItem(
                Source: DownloadSource.Browser,
                Title: browser.DisplayName,
                IsIndeterminate: true,
                Percent: 0,
                BytesTransferred: browser.BytesTransferred,
                BytesPerSecond: browser.BytesPerSecond,
                FinalFilePath: null,
                TargetTab: null,
                CompactLabel: compact,
                TooltipText: $"Downloading {browser.DisplayName} ({metrics}){multiSuffix}",
                AccessibleName: $"Downloading {browser.DisplayName}, {metrics}");
        }

        private static bool SnapshotsEquivalent(UnifiedDownloadSnapshot a, UnifiedDownloadSnapshot b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null) return false;
            return a.State == b.State
                && a.ActiveCount == b.ActiveCount
                && Equals(a.PrimaryDownload, b.PrimaryDownload);
        }

        private void RaiseStateChanged(UnifiedDownloadSnapshot snapshot)
        {
            try
            {
                StateChanged?.Invoke(snapshot);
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
                try { _completionExpiryTimer?.Dispose(); } catch { }
                _completionExpiryTimer = null;
            }
        }
    }
}
