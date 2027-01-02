using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace IslandOS.UI
{
    public enum EphemeralCueKind
    {
        NotificationBanner = 1,
        OsdHud = 2,
        DeviceAlert = 3,
        BatteryAlert = 4,
        ClipboardChip = 5,
        ScreenshotCue = 6
    }

    public enum EphemeralCuePriority
    {
        ClipboardChip = 10,
        BackgroundTrayCue = 14,
        ScreenshotCue = 15,
        BatteryAlert = 20,
        DeviceAlert = 30,
        NotificationBanner = 40,
        OsdHud = 50,
        CriticalBattery = 55
    }

    /// <summary>
    /// Mirrors Win32 QUERY_USER_NOTIFICATION_STATE values returned by SHQueryUserNotificationState.
    /// </summary>
    public enum UserNotificationState
    {
        NotPresent = 1,
        Busy = 2,
        RunningD3DFullScreen = 3,
        PresentationMode = 4,
        AcceptsNotifications = 5,
        QuietTime = 6,
        App = 7
    }

    public enum CollapsedLayerKind
    {
        Default = 0,
        Media = 1,
        TopLine = 2,
        ClipboardChip = 3,
        BatteryAlert = 4,
        DeviceAlert = 5,
        OsdHud = 6,
        NotificationBanner = 7,
        VoiceListening = 8,
        Recording = 9,
        ScreenshotCue = 10,
        AutocorrectBar = 11
    }

    public readonly record struct CollapsedLayerDescriptor(
        CollapsedLayerKind Layer,
        bool ShowStatusBadgeRail)
    {
        public bool IsNotificationBanner => Layer == CollapsedLayerKind.NotificationBanner;
        public bool IsCollapsedTopLine => Layer == CollapsedLayerKind.TopLine;
        public bool IsTransientCue =>
            Layer == CollapsedLayerKind.NotificationBanner ||
            Layer == CollapsedLayerKind.OsdHud ||
            Layer == CollapsedLayerKind.DeviceAlert ||
            Layer == CollapsedLayerKind.BatteryAlert ||
            Layer == CollapsedLayerKind.ClipboardChip ||
            Layer == CollapsedLayerKind.ScreenshotCue;
    }

    /// <summary>
    /// Single source of truth for collapsed pill layer precedence and status badge rail coherence.
    /// Preserves hard modal precedence for active recording and voice listening above all transient cues.
    /// </summary>
    public static class CollapsedLayerResolver
    {
        public static CollapsedLayerDescriptor Resolve(
            bool isRecordingActive,
            bool isVoiceListeningActive,
            EphemeralCueKind? activeCueKind,
            bool isCollapsedTopLineActive,
            bool isMediaActive,
            bool hasAnyVisibleStatusBadges,
            bool isAutocorrectBarActive = false)
        {
            CollapsedLayerKind layer;
            if (isRecordingActive)
            {
                layer = CollapsedLayerKind.Recording;
            }
            else if (isVoiceListeningActive)
            {
                layer = CollapsedLayerKind.VoiceListening;
            }
            else if (activeCueKind.HasValue)
            {
                layer = activeCueKind.Value switch
                {
                    EphemeralCueKind.NotificationBanner => CollapsedLayerKind.NotificationBanner,
                    EphemeralCueKind.OsdHud => CollapsedLayerKind.OsdHud,
                    EphemeralCueKind.DeviceAlert => CollapsedLayerKind.DeviceAlert,
                    EphemeralCueKind.BatteryAlert => CollapsedLayerKind.BatteryAlert,
                    EphemeralCueKind.ClipboardChip => CollapsedLayerKind.ClipboardChip,
                    EphemeralCueKind.ScreenshotCue => CollapsedLayerKind.ScreenshotCue,
                    _ => CollapsedLayerKind.Default
                };
            }
            else if (isAutocorrectBarActive)
            {
                layer = CollapsedLayerKind.AutocorrectBar;
            }
            else if (isCollapsedTopLineActive)
            {
                layer = CollapsedLayerKind.TopLine;
            }
            else if (isMediaActive)
            {
                layer = CollapsedLayerKind.Media;
            }
            else
            {
                layer = CollapsedLayerKind.Default;
            }

            bool showStatusBadgeRail =
                (layer == CollapsedLayerKind.Default || layer == CollapsedLayerKind.Media) &&
                hasAnyVisibleStatusBadges;

            return new CollapsedLayerDescriptor(layer, showStatusBadgeRail);
        }
    }

    /// <summary>
    /// Abstraction over a single reusable UI-thread timer (DispatcherTimer in WinUI 3, fake timer in tests).
    /// </summary>
    public interface IEphemeralCueTimer
    {
        event EventHandler Tick;
        void Start(TimeSpan interval);
        void Stop();
    }

    public static class Win32UserNotificationStateProvider
    {
        [DllImport("shell32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int SHQueryUserNotificationState(out int pquns);

        /// <summary>
        /// Queries SHQueryUserNotificationState safely. Defaults to AcceptsNotifications
        /// on non-Windows platforms or if the Win32 call fails.
        /// </summary>
        public static UserNotificationState Query()
        {
            if (!OperatingSystem.IsWindows())
            {
                return UserNotificationState.AcceptsNotifications;
            }

            try
            {
                int hr = SHQueryUserNotificationState(out int rawState);
                if (hr == 0 && Enum.IsDefined(typeof(UserNotificationState), rawState))
                {
                    return (UserNotificationState)rawState;
                }
            }
            catch
            {
                // Fail open: allow presentation if Shell query is unavailable.
            }

            return UserNotificationState.AcceptsNotifications;
        }
    }

    public enum EphemeralCueSubmissionResult
    {
        Presented = 0,
        CoalescedActive = 1,
        Queued = 2,
        CoalescedQueued = 3,
        SuppressedByUserState = 4,
        DroppedQueueFull = 5
    }

    public sealed record EphemeralCueRequest(
        EphemeralCueKind Kind,
        EphemeralCuePriority Priority,
        string CoalesceKey,
        int DurationMs,
        object Payload = null,
        bool IsPassive = true,
        bool IsCritical = false,
        bool RequeueOnPreempt = true,
        int MaxQueueAgeMs = EphemeralCueCoordinator.DefaultMaxQueueAgeMs);

    public sealed class EphemeralCueEntry
    {
        public EphemeralCueEntry(
            EphemeralCueKind kind,
            EphemeralCuePriority priority,
            string coalesceKey,
            int durationMs,
            object payload,
            bool isPassive,
            bool isCritical,
            bool requeueOnPreempt,
            int maxQueueAgeMs,
            long enqueuedAtMs,
            long sequence)
        {
            Kind = kind;
            Priority = priority;
            CoalesceKey = coalesceKey ?? string.Empty;
            DurationMs = durationMs;
            Payload = payload;
            IsPassive = isPassive;
            IsCritical = isCritical;
            RequeueOnPreempt = requeueOnPreempt;
            MaxQueueAgeMs = maxQueueAgeMs;
            EnqueuedAtMs = enqueuedAtMs;
            Sequence = sequence;
        }

        public EphemeralCueKind Kind { get; }
        public EphemeralCuePriority Priority { get; set; }
        public string CoalesceKey { get; }
        public int DurationMs { get; set; }
        public object Payload { get; set; }
        public bool IsPassive { get; set; }
        public bool IsCritical { get; set; }
        public bool RequeueOnPreempt { get; set; }
        public int MaxQueueAgeMs { get; set; }
        public long EnqueuedAtMs { get; set; }
        public long Sequence { get; }
    }

    public sealed class ActiveCueChangedEventArgs : EventArgs
    {
        public ActiveCueChangedEventArgs(
            EphemeralCueEntry previousCue,
            EphemeralCueEntry currentCue,
            bool wasCoalescedInPlace)
        {
            PreviousCue = previousCue;
            CurrentCue = currentCue;
            WasCoalescedInPlace = wasCoalescedInPlace;
        }

        public EphemeralCueEntry PreviousCue { get; }
        public EphemeralCueEntry CurrentCue { get; }
        public bool WasCoalescedInPlace { get; }
    }

    /// <summary>
    /// Single state machine coordinating all five collapsed transient cues:
    /// NotificationBanner, OsdHud, DeviceAlert, BatteryAlert, and ClipboardChip.
    /// Provides priority ordering, bounded queue with stale expiration, same-key coalescing,
    /// single-timer lifecycle, hover/focus pause-resume, and SHQueryUserNotificationState suppression.
    /// </summary>
    public sealed class EphemeralCueCoordinator
    {
        public const int DefaultMaxQueueSize = 8;
        public const int DefaultMaxQueueAgeMs = 15_000;
        public const int MinCueDurationMs = 500;
        public const int MinResumeDurationMs = 500;

        private readonly IEphemeralCueTimer _timer;
        private readonly Func<long> _clockMs;
        private readonly Func<UserNotificationState> _notificationStateProvider;
        private readonly int _maxQueueSize;
        private readonly List<EphemeralCueEntry> _queue = new List<EphemeralCueEntry>();

        private EphemeralCueEntry _activeCue;
        private long _sequenceCounter;
        private long _remainingDurationMs;
        private long _timerStartedAtMs;
        private bool _isTimerRunning;
        private bool _isPointerHovered;
        private bool _isFocusPaused;

        public EphemeralCueCoordinator(
            IEphemeralCueTimer timer = null,
            Func<long> clockMs = null,
            Func<UserNotificationState> notificationStateProvider = null,
            int maxQueueSize = DefaultMaxQueueSize)
        {
            _timer = timer;
            _clockMs = clockMs ?? (() => Environment.TickCount64);
            _notificationStateProvider = notificationStateProvider ?? Win32UserNotificationStateProvider.Query;
            _maxQueueSize = Math.Max(1, maxQueueSize);

            if (_timer != null)
            {
                _timer.Tick += HandleTimerTick;
            }
        }

        public event EventHandler<ActiveCueChangedEventArgs> ActiveCueChanged;

        public EphemeralCueEntry ActiveCue => _activeCue;
        public EphemeralCueKind? ActiveCueKind => _activeCue?.Kind;
        public bool HasActiveCue => _activeCue != null;
        public bool HasActiveInteractiveCue => _activeCue != null && IsInteractiveCueKind(_activeCue.Kind);
        public int PendingCount => _queue.Count;
        public bool IsPointerHovered => _isPointerHovered;
        public bool IsFocusPaused => _isFocusPaused;
        public bool IsTimerPaused => (_isPointerHovered && HasActiveInteractiveCue) || _isFocusPaused;
        public long RemainingDurationMs => _remainingDurationMs;

        public static bool IsInteractiveCueKind(EphemeralCueKind kind)
        {
            return kind == EphemeralCueKind.NotificationBanner ||
                   kind == EphemeralCueKind.OsdHud ||
                   kind == EphemeralCueKind.ScreenshotCue;
        }

        public static bool IsPassiveCueSuppressed(UserNotificationState state)
        {
            return state == UserNotificationState.Busy ||
                   state == UserNotificationState.RunningD3DFullScreen ||
                   state == UserNotificationState.PresentationMode ||
                   state == UserNotificationState.QuietTime ||
                   state == UserNotificationState.NotPresent;
        }

        private bool ShouldSuppress(bool isPassive, bool isCritical)
        {
            if (!isPassive || isCritical)
            {
                return false;
            }

            UserNotificationState state;
            try
            {
                state = _notificationStateProvider();
            }
            catch
            {
                return false;
            }

            return IsPassiveCueSuppressed(state);
        }

        public EphemeralCueSubmissionResult Submit(EphemeralCueRequest request)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            long nowMs = _clockMs();
            PruneExpiredQueueEntries(nowMs);

            if (ShouldSuppress(request.IsPassive, request.IsCritical))
            {
                return EphemeralCueSubmissionResult.SuppressedByUserState;
            }

            int durationMs = Math.Max(MinCueDurationMs, request.DurationMs);
            int maxQueueAgeMs = Math.Max(MinCueDurationMs, request.MaxQueueAgeMs);
            string coalesceKey = request.CoalesceKey ?? string.Empty;

            // 1. Coalesce in place if the active cue shares the same non-empty key and kind.
            if (_activeCue != null &&
                !string.IsNullOrEmpty(coalesceKey) &&
                _activeCue.Kind == request.Kind &&
                string.Equals(_activeCue.CoalesceKey, coalesceKey, StringComparison.Ordinal))
            {
                _activeCue.Payload = request.Payload;
                _activeCue.DurationMs = durationMs;
                if (request.Priority > _activeCue.Priority)
                {
                    _activeCue.Priority = request.Priority;
                }
                _activeCue.IsPassive = request.IsPassive;
                _activeCue.IsCritical = _activeCue.IsCritical || request.IsCritical;
                _activeCue.RequeueOnPreempt = request.RequeueOnPreempt;
                _activeCue.MaxQueueAgeMs = maxQueueAgeMs;

                _remainingDurationMs = durationMs;
                if (!IsTimerPaused)
                {
                    StartTimer(durationMs, nowMs);
                }

                ActiveCueChanged?.Invoke(this, new ActiveCueChangedEventArgs(_activeCue, _activeCue, wasCoalescedInPlace: true));
                return EphemeralCueSubmissionResult.CoalescedActive;
            }

            // 2. If no cue is active, present immediately.
            if (_activeCue == null)
            {
                var entry = CreateEntry(request, coalesceKey, durationMs, maxQueueAgeMs, nowMs);
                ActivateEntry(entry, nowMs);
                return EphemeralCueSubmissionResult.Presented;
            }

            // 3. If incoming cue has strictly higher priority than active cue, preempt active.
            if (request.Priority > _activeCue.Priority)
            {
                EphemeralCueEntry preempted = _activeCue;
                long remainingOfPreempted = ComputeCurrentRemainingMs(nowMs);
                StopTimer();

                // Re-queue preempted alert with its remaining duration so no alert is dropped.
                if (preempted.RequeueOnPreempt && remainingOfPreempted >= MinCueDurationMs)
                {
                    preempted.DurationMs = (int)Math.Min(int.MaxValue, remainingOfPreempted);
                    preempted.EnqueuedAtMs = nowMs;
                    InsertIntoBoundedQueue(preempted);
                }

                var entry = CreateEntry(request, coalesceKey, durationMs, maxQueueAgeMs, nowMs);
                ActivateEntry(entry, nowMs, previousCueOverride: preempted);
                return EphemeralCueSubmissionResult.Presented;
            }

            // 4. Coalesce with an existing queued entry sharing the same key & kind.
            if (!string.IsNullOrEmpty(coalesceKey))
            {
                for (int i = 0; i < _queue.Count; i++)
                {
                    var queued = _queue[i];
                    if (queued.Kind == request.Kind &&
                        string.Equals(queued.CoalesceKey, coalesceKey, StringComparison.Ordinal))
                    {
                        queued.Payload = request.Payload;
                        queued.DurationMs = durationMs;
                        if (request.Priority > queued.Priority)
                        {
                            queued.Priority = request.Priority;
                        }
                        queued.IsPassive = request.IsPassive;
                        queued.IsCritical = queued.IsCritical || request.IsCritical;
                        queued.RequeueOnPreempt = request.RequeueOnPreempt;
                        queued.MaxQueueAgeMs = maxQueueAgeMs;
                        queued.EnqueuedAtMs = nowMs;
                        SortQueue();
                        return EphemeralCueSubmissionResult.CoalescedQueued;
                    }
                }
            }

            // 5. Enqueue into bounded priority queue.
            var queuedEntry = CreateEntry(request, coalesceKey, durationMs, maxQueueAgeMs, nowMs);
            return InsertIntoBoundedQueue(queuedEntry)
                ? EphemeralCueSubmissionResult.Queued
                : EphemeralCueSubmissionResult.DroppedQueueFull;
        }

        public void SetPointerHovered(bool hovered)
        {
            if (_isPointerHovered == hovered)
            {
                return;
            }

            long nowMs = _clockMs();
            bool wasPaused = IsTimerPaused;
            _isPointerHovered = hovered;
            bool nowPaused = IsTimerPaused;

            UpdatePauseState(wasPaused, nowPaused, nowMs);
        }

        public void SetFocusPaused(bool focused)
        {
            if (_isFocusPaused == focused)
            {
                return;
            }

            long nowMs = _clockMs();
            bool wasPaused = IsTimerPaused;
            _isFocusPaused = focused;
            bool nowPaused = IsTimerPaused;

            UpdatePauseState(wasPaused, nowPaused, nowMs);
        }

        public void DismissActive(bool promoteNext = true)
        {
            if (_activeCue == null)
            {
                return;
            }

            long nowMs = _clockMs();
            EphemeralCueEntry previous = _activeCue;
            _activeCue = null;
            _remainingDurationMs = 0;
            StopTimer();

            if (promoteNext && TryPromoteNextQueued(nowMs, previous))
            {
                return;
            }

            ActiveCueChanged?.Invoke(this, new ActiveCueChangedEventArgs(previous, null, wasCoalescedInPlace: false));
        }

        /// <summary>
        /// Dismisses the active cue if its coalesce key matches, and removes any queued entries with the same key.
        /// Returns true if an active or queued cue was removed.
        /// </summary>
        public bool DismissByCoalesceKey(string coalesceKey, bool promoteNext = true)
        {
            if (string.IsNullOrEmpty(coalesceKey))
            {
                return false;
            }

            bool removedAny = false;
            for (int i = _queue.Count - 1; i >= 0; i--)
            {
                if (string.Equals(_queue[i].CoalesceKey, coalesceKey, StringComparison.Ordinal))
                {
                    _queue.RemoveAt(i);
                    removedAny = true;
                }
            }

            if (_activeCue != null && string.Equals(_activeCue.CoalesceKey, coalesceKey, StringComparison.Ordinal))
            {
                DismissActive(promoteNext);
                removedAny = true;
            }

            return removedAny;
        }

        public void ClearAll()
        {
            StopTimer();
            _queue.Clear();
            _isPointerHovered = false;
            _isFocusPaused = false;
            _remainingDurationMs = 0;

            if (_activeCue != null)
            {
                EphemeralCueEntry previous = _activeCue;
                _activeCue = null;
                ActiveCueChanged?.Invoke(this, new ActiveCueChangedEventArgs(previous, null, wasCoalescedInPlace: false));
            }
        }

        public void OnTimerTick()
        {
            StopTimer();
            if (_activeCue == null || IsTimerPaused)
            {
                return;
            }

            DismissActive(promoteNext: true);
        }

        private void HandleTimerTick(object sender, EventArgs e)
        {
            OnTimerTick();
        }

        private void UpdatePauseState(bool wasPaused, bool nowPaused, long nowMs)
        {
            if (_activeCue == null)
            {
                return;
            }

            if (!wasPaused && nowPaused)
            {
                _remainingDurationMs = Math.Max(MinResumeDurationMs, ComputeCurrentRemainingMs(nowMs));
                StopTimer();
            }
            else if (wasPaused && !nowPaused)
            {
                long resumeMs = Math.Max(MinResumeDurationMs, _remainingDurationMs);
                _remainingDurationMs = resumeMs;
                StartTimer(resumeMs, nowMs);
            }
        }

        private long ComputeCurrentRemainingMs(long nowMs)
        {
            if (!_isTimerRunning)
            {
                return _remainingDurationMs;
            }

            long elapsed = Math.Max(0, nowMs - _timerStartedAtMs);
            return Math.Max(0, _remainingDurationMs - elapsed);
        }

        private bool TryPromoteNextQueued(long nowMs, EphemeralCueEntry previousCue)
        {
            PruneExpiredQueueEntries(nowMs);

            while (_queue.Count > 0)
            {
                EphemeralCueEntry next = _queue[0];
                _queue.RemoveAt(0);

                if (ShouldSuppress(next.IsPassive, next.IsCritical))
                {
                    continue;
                }

                ActivateEntry(next, nowMs, previousCueOverride: previousCue);
                return true;
            }

            return false;
        }

        private void ActivateEntry(EphemeralCueEntry entry, long nowMs, EphemeralCueEntry previousCueOverride = null)
        {
            EphemeralCueEntry previous = previousCueOverride ?? _activeCue;
            _activeCue = entry;
            _remainingDurationMs = Math.Max(MinCueDurationMs, entry.DurationMs);

            // Reset focus pause when switching to a different cue; preserve pointer hover if pointer is still over pill.
            _isFocusPaused = false;

            if (!IsTimerPaused)
            {
                StartTimer(_remainingDurationMs, nowMs);
            }
            else
            {
                StopTimer();
            }

            ActiveCueChanged?.Invoke(this, new ActiveCueChangedEventArgs(previous, _activeCue, wasCoalescedInPlace: false));
        }

        private void StartTimer(long durationMs, long nowMs)
        {
            long effectiveMs = Math.Max(MinCueDurationMs, durationMs);
            _remainingDurationMs = effectiveMs;
            _timerStartedAtMs = nowMs;
            _isTimerRunning = true;
            _timer?.Stop();
            _timer?.Start(TimeSpan.FromMilliseconds(effectiveMs));
        }

        private void StopTimer()
        {
            _isTimerRunning = false;
            _timer?.Stop();
        }

        private EphemeralCueEntry CreateEntry(
            EphemeralCueRequest request,
            string coalesceKey,
            int durationMs,
            int maxQueueAgeMs,
            long nowMs)
        {
            return new EphemeralCueEntry(
                kind: request.Kind,
                priority: request.Priority,
                coalesceKey: coalesceKey,
                durationMs: durationMs,
                payload: request.Payload,
                isPassive: request.IsPassive,
                isCritical: request.IsCritical,
                requeueOnPreempt: request.RequeueOnPreempt,
                maxQueueAgeMs: maxQueueAgeMs,
                enqueuedAtMs: nowMs,
                sequence: ++_sequenceCounter);
        }

        private bool InsertIntoBoundedQueue(EphemeralCueEntry entry)
        {
            if (_queue.Count < _maxQueueSize)
            {
                _queue.Add(entry);
                SortQueue();
                return true;
            }

            // Queue is full: evict the lowest-priority (and oldest within that priority) entry
            // only if the incoming entry has higher or equal priority than the tail.
            SortQueue();
            int tailIdx = _queue.Count - 1;
            if (entry.Priority >= _queue[tailIdx].Priority)
            {
                _queue[tailIdx] = entry;
                SortQueue();
                return true;
            }

            return false;
        }

        private void PruneExpiredQueueEntries(long nowMs)
        {
            for (int i = _queue.Count - 1; i >= 0; i--)
            {
                var entry = _queue[i];
                if (nowMs - entry.EnqueuedAtMs > entry.MaxQueueAgeMs)
                {
                    _queue.RemoveAt(i);
                }
            }
        }

        private void SortQueue()
        {
            _queue.Sort(static (a, b) =>
            {
                int prioCmp = b.Priority.CompareTo(a.Priority);
                return prioCmp != 0 ? prioCmp : a.Sequence.CompareTo(b.Sequence);
            });
        }
    }
}
