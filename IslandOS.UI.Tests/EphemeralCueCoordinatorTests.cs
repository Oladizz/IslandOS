using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using IslandOS.UI;
using Xunit;

namespace IslandOS.UI.Tests
{
    public class EphemeralCueCoordinatorTests
    {
        private sealed class FakeCueTimer : IEphemeralCueTimer
        {
            public event EventHandler Tick;
            public bool IsRunning { get; private set; }
            public TimeSpan LastInterval { get; private set; }
            public int StartCount { get; private set; }
            public int StopCount { get; private set; }

            public void Start(TimeSpan interval)
            {
                IsRunning = true;
                LastInterval = interval;
                StartCount++;
            }

            public void Stop()
            {
                IsRunning = false;
                StopCount++;
            }

            public void FireTick()
            {
                IsRunning = false;
                Tick?.Invoke(this, EventArgs.Empty);
            }
        }

        private static string FindRepoFile(params string[] relativeSegments)
        {
            string dir = AppContext.BaseDirectory;
            while (!string.IsNullOrEmpty(dir))
            {
                string candidate = Path.Combine(new[] { dir }.Concat(relativeSegments).ToArray());
                if (File.Exists(candidate))
                {
                    return candidate;
                }

                dir = Path.GetDirectoryName(dir);
            }

            throw new FileNotFoundException("Could not locate " + Path.Combine(relativeSegments));
        }

        private static string ExtractMethodBody(string source, string methodSignature)
        {
            int start = source.IndexOf(methodSignature, StringComparison.Ordinal);
            Assert.True(start >= 0, $"Could not find method signature: {methodSignature}");

            int braceStart = source.IndexOf('{', start);
            Assert.True(braceStart >= 0, $"Could not find opening brace for: {methodSignature}");

            int depth = 0;
            for (int i = braceStart; i < source.Length; i++)
            {
                if (source[i] == '{') depth++;
                else if (source[i] == '}')
                {
                    depth--;
                    if (depth == 0)
                    {
                        return source.Substring(braceStart, i - braceStart + 1);
                    }
                }
            }

            throw new InvalidOperationException($"Unclosed method body for: {methodSignature}");
        }

        // =====================================================================
        // Priority ordering & queuing (zero dropped alerts)
        // =====================================================================

        [Fact]
        public void Submit_BackToBackAlerts_ShowsHigherPriorityFirstAndQueuesLowerPriority()
        {
            long nowMs = 1000;
            var timer = new FakeCueTimer();
            var coordinator = new EphemeralCueCoordinator(
                timer,
                clockMs: () => nowMs,
                notificationStateProvider: () => UserNotificationState.AcceptsNotifications);

            var shownSequence = new List<EphemeralCueKind?>();
            coordinator.ActiveCueChanged += (_, e) => shownSequence.Add(e.CurrentCue?.Kind);

            // Notification (priority 40) arrives first
            var notifResult = coordinator.Submit(new EphemeralCueRequest(
                EphemeralCueKind.NotificationBanner,
                EphemeralCuePriority.NotificationBanner,
                "notif:mail:1",
                4200,
                Payload: "Mail"));
            Assert.Equal(EphemeralCueSubmissionResult.Presented, notifResult);
            Assert.Equal(EphemeralCueKind.NotificationBanner, coordinator.ActiveCueKind);

            // Battery status (priority 20) arrives while notification is active -> queued
            var battResult = coordinator.Submit(new EphemeralCueRequest(
                EphemeralCueKind.BatteryAlert,
                EphemeralCuePriority.BatteryAlert,
                "battery",
                4000,
                Payload: "Charging 80%"));
            Assert.Equal(EphemeralCueSubmissionResult.Queued, battResult);
            Assert.Equal(1, coordinator.PendingCount);
            Assert.Equal(EphemeralCueKind.NotificationBanner, coordinator.ActiveCueKind);

            // Device alert (priority 30) arrives -> queued ahead of battery (priority 20)
            var devResult = coordinator.Submit(new EphemeralCueRequest(
                EphemeralCueKind.DeviceAlert,
                EphemeralCuePriority.DeviceAlert,
                "device:BT",
                3600,
                Payload: "AirPods"));
            Assert.Equal(EphemeralCueSubmissionResult.Queued, devResult);
            Assert.Equal(2, coordinator.PendingCount);

            // Notification finishes -> DeviceAlert plays next
            nowMs += 4200;
            timer.FireTick();
            Assert.Equal(EphemeralCueKind.DeviceAlert, coordinator.ActiveCueKind);
            Assert.Equal(1, coordinator.PendingCount);

            // DeviceAlert finishes -> BatteryAlert plays next
            nowMs += 3600;
            timer.FireTick();
            Assert.Equal(EphemeralCueKind.BatteryAlert, coordinator.ActiveCueKind);
            Assert.Equal(0, coordinator.PendingCount);

            // BatteryAlert finishes -> returns to idle (null)
            nowMs += 4000;
            timer.FireTick();
            Assert.Null(coordinator.ActiveCueKind);

            Assert.Equal(
                new EphemeralCueKind?[]
                {
                    EphemeralCueKind.NotificationBanner,
                    EphemeralCueKind.DeviceAlert,
                    EphemeralCueKind.BatteryAlert,
                    null
                },
                shownSequence);
        }

        [Fact]
        public void Submit_HigherPriorityAlertPreemptsAndRequeuesActiveAlertWithRemainingDuration()
        {
            long nowMs = 5000;
            var timer = new FakeCueTimer();
            var coordinator = new EphemeralCueCoordinator(
                timer,
                clockMs: () => nowMs,
                notificationStateProvider: () => UserNotificationState.AcceptsNotifications);

            // BatteryAlert (priority 20, 4000ms) starts at t=5000
            coordinator.Submit(new EphemeralCueRequest(
                EphemeralCueKind.BatteryAlert,
                EphemeralCuePriority.BatteryAlert,
                "battery",
                4000,
                Payload: "Charging"));
            Assert.Equal(EphemeralCueKind.BatteryAlert, coordinator.ActiveCueKind);

            // 1000ms later, NotificationBanner (priority 40) preempts BatteryAlert
            nowMs += 1000;
            var notifRes = coordinator.Submit(new EphemeralCueRequest(
                EphemeralCueKind.NotificationBanner,
                EphemeralCuePriority.NotificationBanner,
                "notif:slack:msg",
                4200,
                Payload: "Slack"));

            Assert.Equal(EphemeralCueSubmissionResult.Presented, notifRes);
            Assert.Equal(EphemeralCueKind.NotificationBanner, coordinator.ActiveCueKind);
            Assert.Equal(1, coordinator.PendingCount);

            // After NotificationBanner finishes, BatteryAlert resumes for its remaining 3000ms
            nowMs += 4200;
            timer.FireTick();
            Assert.Equal(EphemeralCueKind.BatteryAlert, coordinator.ActiveCueKind);
            Assert.Equal(TimeSpan.FromMilliseconds(3000), timer.LastInterval);
        }

        // =====================================================================
        // Same-key coalescing
        // =====================================================================

        [Fact]
        public void Submit_RepeatedOsdVolumeUpdates_CoalesceInPlaceAndResetSingleTimer()
        {
            long nowMs = 1000;
            var timer = new FakeCueTimer();
            var coordinator = new EphemeralCueCoordinator(
                timer,
                clockMs: () => nowMs,
                notificationStateProvider: () => UserNotificationState.AcceptsNotifications);

            int coalescedEvents = 0;
            coordinator.ActiveCueChanged += (_, e) =>
            {
                if (e.WasCoalescedInPlace) coalescedEvents++;
            };

            var r1 = coordinator.Submit(new EphemeralCueRequest(
                EphemeralCueKind.OsdHud, EphemeralCuePriority.OsdHud, "osd:Volume", 2100, Payload: 40, IsPassive: false, RequeueOnPreempt: false));
            nowMs += 200;
            var r2 = coordinator.Submit(new EphemeralCueRequest(
                EphemeralCueKind.OsdHud, EphemeralCuePriority.OsdHud, "osd:Volume", 2100, Payload: 45, IsPassive: false, RequeueOnPreempt: false));
            nowMs += 200;
            var r3 = coordinator.Submit(new EphemeralCueRequest(
                EphemeralCueKind.OsdHud, EphemeralCuePriority.OsdHud, "osd:Volume", 2100, Payload: 50, IsPassive: false, RequeueOnPreempt: false));

            Assert.Equal(EphemeralCueSubmissionResult.Presented, r1);
            Assert.Equal(EphemeralCueSubmissionResult.CoalescedActive, r2);
            Assert.Equal(EphemeralCueSubmissionResult.CoalescedActive, r3);
            Assert.Equal(0, coordinator.PendingCount);
            Assert.Equal(50, coordinator.ActiveCue.Payload);
            Assert.Equal(2, coalescedEvents);
            Assert.Equal(3, timer.StartCount);
            Assert.Equal(TimeSpan.FromMilliseconds(2100), timer.LastInterval);
        }

        [Fact]
        public void Submit_RepeatedQueuedCue_CoalescesInQueueWithoutDuplication()
        {
            long nowMs = 1000;
            var timer = new FakeCueTimer();
            var coordinator = new EphemeralCueCoordinator(
                timer,
                clockMs: () => nowMs,
                notificationStateProvider: () => UserNotificationState.AcceptsNotifications);

            coordinator.Submit(new EphemeralCueRequest(
                EphemeralCueKind.NotificationBanner, EphemeralCuePriority.NotificationBanner, "notif:1", 4200, Payload: "First"));

            var q1 = coordinator.Submit(new EphemeralCueRequest(
                EphemeralCueKind.ClipboardChip, EphemeralCuePriority.ClipboardChip, "clipboard", 1500, Payload: "Text", MaxQueueAgeMs: 10000));
            nowMs += 500;
            var q2 = coordinator.Submit(new EphemeralCueRequest(
                EphemeralCueKind.ClipboardChip, EphemeralCuePriority.ClipboardChip, "clipboard", 1500, Payload: "Image", MaxQueueAgeMs: 10000));

            Assert.Equal(EphemeralCueSubmissionResult.Queued, q1);
            Assert.Equal(EphemeralCueSubmissionResult.CoalescedQueued, q2);
            Assert.Equal(1, coordinator.PendingCount);

            nowMs += 4200;
            timer.FireTick();
            Assert.Equal(EphemeralCueKind.ClipboardChip, coordinator.ActiveCueKind);
            Assert.Equal("Image", coordinator.ActiveCue.Payload);
        }

        // =====================================================================
        // Bounded queue & stale expiration
        // =====================================================================

        [Fact]
        public void Submit_StaleQueuedEntries_ExpireAndAreNeverReplayed()
        {
            long nowMs = 1000;
            var timer = new FakeCueTimer();
            var coordinator = new EphemeralCueCoordinator(
                timer,
                clockMs: () => nowMs,
                notificationStateProvider: () => UserNotificationState.AcceptsNotifications);

            coordinator.Submit(new EphemeralCueRequest(
                EphemeralCueKind.NotificationBanner, EphemeralCuePriority.NotificationBanner, "notif:active", 4200, Payload: "Active"));

            coordinator.Submit(new EphemeralCueRequest(
                EphemeralCueKind.ClipboardChip, EphemeralCuePriority.ClipboardChip, "clipboard", 1500, Payload: "StaleCopy", MaxQueueAgeMs: 3000));
            Assert.Equal(1, coordinator.PendingCount);

            // Advance 10 seconds (well past 3000ms MaxQueueAgeMs)
            nowMs += 10_000;
            timer.FireTick();

            Assert.Null(coordinator.ActiveCueKind);
            Assert.Equal(0, coordinator.PendingCount);
        }

        [Fact]
        public void Submit_BoundedQueueCapacity_RetainsHighestPriorityEntries()
        {
            long nowMs = 1000;
            var timer = new FakeCueTimer();
            var coordinator = new EphemeralCueCoordinator(
                timer,
                clockMs: () => nowMs,
                notificationStateProvider: () => UserNotificationState.AcceptsNotifications,
                maxQueueSize: 2);

            coordinator.Submit(new EphemeralCueRequest(
                EphemeralCueKind.OsdHud, EphemeralCuePriority.OsdHud, "osd:Volume", 2100, IsPassive: false, RequeueOnPreempt: false));

            Assert.Equal(EphemeralCueSubmissionResult.Queued, coordinator.Submit(new EphemeralCueRequest(
                EphemeralCueKind.ClipboardChip, EphemeralCuePriority.ClipboardChip, "clip:1", 1500)));
            Assert.Equal(EphemeralCueSubmissionResult.Queued, coordinator.Submit(new EphemeralCueRequest(
                EphemeralCueKind.BatteryAlert, EphemeralCuePriority.BatteryAlert, "batt:1", 4000)));
            Assert.Equal(2, coordinator.PendingCount);

            // Higher-priority DeviceAlert evicts lowest-priority ClipboardChip
            Assert.Equal(EphemeralCueSubmissionResult.Queued, coordinator.Submit(new EphemeralCueRequest(
                EphemeralCueKind.DeviceAlert, EphemeralCuePriority.DeviceAlert, "dev:1", 3600)));
            Assert.Equal(2, coordinator.PendingCount);

            // Another low-priority ClipboardChip is dropped when queue is full of higher-priority entries
            Assert.Equal(EphemeralCueSubmissionResult.DroppedQueueFull, coordinator.Submit(new EphemeralCueRequest(
                EphemeralCueKind.ClipboardChip, EphemeralCuePriority.ClipboardChip, "clip:2", 1500)));

            // Drain queue: should be DeviceAlert then BatteryAlert
            nowMs += 2100;
            timer.FireTick();
            Assert.Equal(EphemeralCueKind.DeviceAlert, coordinator.ActiveCueKind);

            nowMs += 3600;
            timer.FireTick();
            Assert.Equal(EphemeralCueKind.BatteryAlert, coordinator.ActiveCueKind);
        }

        // =====================================================================
        // Interactivity classification & hover-pause / focus-pause timing
        // =====================================================================

        [Theory]
        [InlineData(EphemeralCueKind.NotificationBanner, EphemeralCuePriority.NotificationBanner, true)]
        [InlineData(EphemeralCueKind.OsdHud, EphemeralCuePriority.OsdHud, true)]
        [InlineData(EphemeralCueKind.DeviceAlert, EphemeralCuePriority.DeviceAlert, false)]
        [InlineData(EphemeralCueKind.BatteryAlert, EphemeralCuePriority.BatteryAlert, false)]
        [InlineData(EphemeralCueKind.ClipboardChip, EphemeralCuePriority.ClipboardChip, false)]
        public void IsInteractiveCueKind_AndHasActiveInteractiveCue_ClassifyInteractiveVsPassiveCues(
            EphemeralCueKind kind,
            EphemeralCuePriority priority,
            bool expectedInteractive)
        {
            Assert.Equal(expectedInteractive, EphemeralCueCoordinator.IsInteractiveCueKind(kind));

            var timer = new FakeCueTimer();
            var coordinator = new EphemeralCueCoordinator(
                timer,
                clockMs: () => 1000,
                notificationStateProvider: () => UserNotificationState.AcceptsNotifications);

            Assert.False(coordinator.HasActiveInteractiveCue);

            coordinator.Submit(new EphemeralCueRequest(
                kind, priority, $"cue:{kind}", 3000, IsPassive: false));

            Assert.True(coordinator.HasActiveCue);
            Assert.Equal(expectedInteractive, coordinator.HasActiveInteractiveCue);

            coordinator.DismissActive(promoteNext: false);
            Assert.False(coordinator.HasActiveInteractiveCue);
        }

        [Theory]
        [InlineData(EphemeralCueKind.NotificationBanner, EphemeralCuePriority.NotificationBanner)]
        [InlineData(EphemeralCueKind.OsdHud, EphemeralCuePriority.OsdHud)]
        public void SetPointerHovered_PausesInteractiveCueAndResumesRemainingDurationOnExit(
            EphemeralCueKind kind,
            EphemeralCuePriority priority)
        {
            long nowMs = 10_000;
            var timer = new FakeCueTimer();
            var coordinator = new EphemeralCueCoordinator(
                timer,
                clockMs: () => nowMs,
                notificationStateProvider: () => UserNotificationState.AcceptsNotifications);

            coordinator.Submit(new EphemeralCueRequest(
                kind, priority, $"interactive:{kind}", 3600, Payload: "Active", IsPassive: false));
            Assert.True(timer.IsRunning);
            Assert.True(coordinator.HasActiveInteractiveCue);
            Assert.Equal(TimeSpan.FromMilliseconds(3600), timer.LastInterval);

            // User hovers after 1200ms -> 2400ms remaining, timer stops, hover-to-expand blocked
            nowMs += 1200;
            coordinator.SetPointerHovered(true);
            Assert.True(coordinator.IsTimerPaused);
            Assert.False(timer.IsRunning);
            Assert.Equal(2400, coordinator.RemainingDurationMs);
            Assert.False(RecordingInteractionPolicy.CanExpandOnHover(
                expandOnClick: false,
                isExpanded: false,
                isDraggingWindow: false,
                isOsdHudActive: kind == EphemeralCueKind.OsdHud,
                isRecordingActive: false,
                isNotificationShowing: kind == EphemeralCueKind.NotificationBanner,
                isInteractiveCueActive: coordinator.HasActiveInteractiveCue));

            // Stale tick while hovered must NOT dismiss interactive cue
            nowMs += 5000;
            timer.FireTick();
            Assert.Equal(kind, coordinator.ActiveCueKind);

            // User exits hover -> timer resumes for remaining 2400ms
            coordinator.SetPointerHovered(false);
            Assert.False(coordinator.IsTimerPaused);
            Assert.True(timer.IsRunning);
            Assert.Equal(TimeSpan.FromMilliseconds(2400), timer.LastInterval);

            nowMs += 2400;
            timer.FireTick();
            Assert.Null(coordinator.ActiveCueKind);
        }

        [Theory]
        [InlineData(EphemeralCueKind.DeviceAlert, EphemeralCuePriority.DeviceAlert)]
        [InlineData(EphemeralCueKind.BatteryAlert, EphemeralCuePriority.BatteryAlert)]
        [InlineData(EphemeralCueKind.ClipboardChip, EphemeralCuePriority.ClipboardChip)]
        public void SetPointerHovered_DoesNotPausePassiveCuesAndAllowsHoverToExpand(
            EphemeralCueKind kind,
            EphemeralCuePriority priority)
        {
            long nowMs = 10_000;
            var timer = new FakeCueTimer();
            var coordinator = new EphemeralCueCoordinator(
                timer,
                clockMs: () => nowMs,
                notificationStateProvider: () => UserNotificationState.AcceptsNotifications);

            coordinator.Submit(new EphemeralCueRequest(
                kind, priority, $"passive:{kind}", 3600, Payload: "Passive"));
            Assert.True(timer.IsRunning);
            Assert.False(coordinator.HasActiveInteractiveCue);

            // Hovering over a passive cue does NOT pause auto-dismiss and allows hover-to-expand
            nowMs += 1200;
            coordinator.SetPointerHovered(true);
            Assert.True(coordinator.IsPointerHovered);
            Assert.False(coordinator.IsTimerPaused);
            Assert.True(timer.IsRunning);
            Assert.True(RecordingInteractionPolicy.CanExpandOnHover(
                expandOnClick: false,
                isExpanded: false,
                isDraggingWindow: false,
                isOsdHudActive: false,
                isRecordingActive: false,
                isNotificationShowing: false,
                isInteractiveCueActive: coordinator.HasActiveInteractiveCue));

            // Timer tick while hovered still dismisses passive cue cleanly
            nowMs += 2400;
            timer.FireTick();
            Assert.Null(coordinator.ActiveCueKind);
        }

        [Fact]
        public void SetPointerHovered_TransitionsWhileHovered_KeepPassiveRunningAndPauseInteractiveImmediately()
        {
            long nowMs = 15_000;
            var timer = new FakeCueTimer();
            var coordinator = new EphemeralCueCoordinator(
                timer,
                clockMs: () => nowMs,
                notificationStateProvider: () => UserNotificationState.AcceptsNotifications);

            // Pointer hovers while idle, then a passive cue becomes active -> timer runs immediately
            coordinator.SetPointerHovered(true);
            coordinator.Submit(new EphemeralCueRequest(
                EphemeralCueKind.ClipboardChip, EphemeralCuePriority.ClipboardChip, "clipboard", 2000, Payload: "Copied"));
            Assert.Equal(EphemeralCueKind.ClipboardChip, coordinator.ActiveCueKind);
            Assert.False(coordinator.IsTimerPaused);
            Assert.True(timer.IsRunning);

            // Interactive NotificationBanner preempts passive cue while hovered -> pauses immediately
            nowMs += 500;
            coordinator.Submit(new EphemeralCueRequest(
                EphemeralCueKind.NotificationBanner, EphemeralCuePriority.NotificationBanner, "notif:1", 4200, Payload: "Alert"));
            Assert.Equal(EphemeralCueKind.NotificationBanner, coordinator.ActiveCueKind);
            Assert.True(coordinator.HasActiveInteractiveCue);
            Assert.True(coordinator.IsTimerPaused);
            Assert.False(timer.IsRunning);
            Assert.Equal(1, coordinator.PendingCount);

            // Dismissing interactive cue promotes queued passive ClipboardChip -> timer resumes immediately even while hovered
            coordinator.DismissActive(promoteNext: true);
            Assert.Equal(EphemeralCueKind.ClipboardChip, coordinator.ActiveCueKind);
            Assert.False(coordinator.HasActiveInteractiveCue);
            Assert.False(coordinator.IsTimerPaused);
            Assert.True(timer.IsRunning);
            Assert.Equal(TimeSpan.FromMilliseconds(1500), timer.LastInterval);

            // Queue a lower-priority/equal scenario by dismissing and testing passive -> queued interactive promotion
            coordinator.ClearAll();
            coordinator.SetPointerHovered(true);
            coordinator.Submit(new EphemeralCueRequest(
                EphemeralCueKind.BatteryAlert, EphemeralCuePriority.CriticalBattery, "battery:crit", 2000, IsCritical: true));
            coordinator.Submit(new EphemeralCueRequest(
                EphemeralCueKind.OsdHud, EphemeralCuePriority.OsdHud, "osd:Volume", 2100, IsPassive: false));
            Assert.Equal(EphemeralCueKind.BatteryAlert, coordinator.ActiveCueKind);
            Assert.False(coordinator.IsTimerPaused);
            Assert.True(timer.IsRunning);

            // Passive CriticalBattery finishes while hovered -> queued interactive OsdHud pauses immediately
            nowMs += 2000;
            timer.FireTick();
            Assert.Equal(EphemeralCueKind.OsdHud, coordinator.ActiveCueKind);
            Assert.True(coordinator.HasActiveInteractiveCue);
            Assert.True(coordinator.IsTimerPaused);
            Assert.False(timer.IsRunning);
        }

        [Fact]
        public void SetFocusPaused_KeepsNotificationPausedUntilBothHoverAndFocusClear()
        {
            long nowMs = 20_000;
            var timer = new FakeCueTimer();
            var coordinator = new EphemeralCueCoordinator(
                timer,
                clockMs: () => nowMs,
                notificationStateProvider: () => UserNotificationState.AcceptsNotifications);

            coordinator.Submit(new EphemeralCueRequest(
                EphemeralCueKind.NotificationBanner, EphemeralCuePriority.NotificationBanner, "notif:1", 4200));

            nowMs += 4000; // only 200ms left -> clamped to MinResumeDurationMs (500ms)
            coordinator.SetPointerHovered(true);
            coordinator.SetFocusPaused(true);
            Assert.Equal(EphemeralCueCoordinator.MinResumeDurationMs, coordinator.RemainingDurationMs);

            // Exiting hover while still focused keeps timer paused
            coordinator.SetPointerHovered(false);
            Assert.True(coordinator.IsTimerPaused);
            Assert.False(timer.IsRunning);

            // Clearing focus resumes timer with clamped 500ms floor
            coordinator.SetFocusPaused(false);
            Assert.False(coordinator.IsTimerPaused);
            Assert.True(timer.IsRunning);
            Assert.Equal(TimeSpan.FromMilliseconds(EphemeralCueCoordinator.MinResumeDurationMs), timer.LastInterval);
        }

        // =====================================================================
        // SHQueryUserNotificationState suppression rules
        // =====================================================================

        [Theory]
        [InlineData(UserNotificationState.Busy, true)]
        [InlineData(UserNotificationState.RunningD3DFullScreen, true)]
        [InlineData(UserNotificationState.PresentationMode, true)]
        [InlineData(UserNotificationState.QuietTime, true)]
        [InlineData(UserNotificationState.NotPresent, true)]
        [InlineData(UserNotificationState.AcceptsNotifications, false)]
        [InlineData(UserNotificationState.App, false)]
        public void SuppressionRules_SuppressesPassiveNonCriticalCuesDuringFullscreenOrQuietTime(
            UserNotificationState state,
            bool expectedSuppressed)
        {
            Assert.Equal(expectedSuppressed, EphemeralCueCoordinator.IsPassiveCueSuppressed(state));

            var timer = new FakeCueTimer();
            var coordinator = new EphemeralCueCoordinator(
                timer,
                clockMs: () => 1000,
                notificationStateProvider: () => state);

            var passiveResult = coordinator.Submit(new EphemeralCueRequest(
                EphemeralCueKind.NotificationBanner,
                EphemeralCuePriority.NotificationBanner,
                "notif:passive",
                4200,
                IsPassive: true,
                IsCritical: false));

            if (expectedSuppressed)
            {
                Assert.Equal(EphemeralCueSubmissionResult.SuppressedByUserState, passiveResult);
                Assert.Null(coordinator.ActiveCueKind);
            }
            else
            {
                Assert.Equal(EphemeralCueSubmissionResult.Presented, passiveResult);
                Assert.Equal(EphemeralCueKind.NotificationBanner, coordinator.ActiveCueKind);
            }
        }

        [Fact]
        public void SuppressionRules_AllowsCriticalAndUserInitiatedCuesAndFailsOpenOnProviderError()
        {
            var timer = new FakeCueTimer();
            var fullscreenCoordinator = new EphemeralCueCoordinator(
                timer,
                clockMs: () => 1000,
                notificationStateProvider: () => UserNotificationState.RunningD3DFullScreen);

            // Critical low battery bypasses fullscreen suppression
            var criticalResult = fullscreenCoordinator.Submit(new EphemeralCueRequest(
                EphemeralCueKind.BatteryAlert,
                EphemeralCuePriority.CriticalBattery,
                "battery",
                4000,
                IsPassive: true,
                IsCritical: true));
            Assert.Equal(EphemeralCueSubmissionResult.Presented, criticalResult);

            // User-initiated OSD HUD (IsPassive = false) bypasses fullscreen suppression
            fullscreenCoordinator.ClearAll();
            var osdResult = fullscreenCoordinator.Submit(new EphemeralCueRequest(
                EphemeralCueKind.OsdHud,
                EphemeralCuePriority.OsdHud,
                "osd:Volume",
                2100,
                IsPassive: false,
                IsCritical: false));
            Assert.Equal(EphemeralCueSubmissionResult.Presented, osdResult);

            // Failing Win32 provider defaults safely to allow presentation
            var failingProviderCoordinator = new EphemeralCueCoordinator(
                new FakeCueTimer(),
                clockMs: () => 1000,
                notificationStateProvider: () => throw new InvalidOperationException("Simulated Shell failure"));
            var failOpenResult = failingProviderCoordinator.Submit(new EphemeralCueRequest(
                EphemeralCueKind.DeviceAlert,
                EphemeralCuePriority.DeviceAlert,
                "device:WiFi",
                3600,
                IsPassive: true,
                IsCritical: false));
            Assert.Equal(EphemeralCueSubmissionResult.Presented, failOpenResult);
        }

        // =====================================================================
        // Shared CollapsedLayerResolver & Hover-to-Expand guards
        // =====================================================================

        [Fact]
        public void CollapsedLayerResolver_PreservesHardModalPrecedenceAndBadgeRailCoherence()
        {
            // Recording beats everything (including NotificationBanner and VoiceListening)
            var recording = CollapsedLayerResolver.Resolve(
                isRecordingActive: true,
                isVoiceListeningActive: true,
                activeCueKind: EphemeralCueKind.NotificationBanner,
                isCollapsedTopLineActive: true,
                isMediaActive: true,
                hasAnyVisibleStatusBadges: true);
            Assert.Equal(CollapsedLayerKind.Recording, recording.Layer);
            Assert.False(recording.ShowStatusBadgeRail);

            // VoiceListening beats all transient cues
            var voice = CollapsedLayerResolver.Resolve(
                isRecordingActive: false,
                isVoiceListeningActive: true,
                activeCueKind: EphemeralCueKind.OsdHud,
                isCollapsedTopLineActive: false,
                isMediaActive: true,
                hasAnyVisibleStatusBadges: true);
            Assert.Equal(CollapsedLayerKind.VoiceListening, voice.Layer);
            Assert.False(voice.ShowStatusBadgeRail);

            // Transient cue hides CollapsedStatusBadgeRail cleanly
            var transient = CollapsedLayerResolver.Resolve(
                isRecordingActive: false,
                isVoiceListeningActive: false,
                activeCueKind: EphemeralCueKind.DeviceAlert,
                isCollapsedTopLineActive: false,
                isMediaActive: true,
                hasAnyVisibleStatusBadges: true);
            Assert.Equal(CollapsedLayerKind.DeviceAlert, transient.Layer);
            Assert.True(transient.IsTransientCue);
            Assert.False(transient.ShowStatusBadgeRail);

            // Returning to Media or Default restores CollapsedStatusBadgeRail cleanly
            var media = CollapsedLayerResolver.Resolve(
                isRecordingActive: false,
                isVoiceListeningActive: false,
                activeCueKind: null,
                isCollapsedTopLineActive: false,
                isMediaActive: true,
                hasAnyVisibleStatusBadges: true);
            Assert.Equal(CollapsedLayerKind.Media, media.Layer);
            Assert.True(media.ShowStatusBadgeRail);

            // AutocorrectBar beats TopLine/Media/Default while yielding to transient cues & modals
            var autocorrect = CollapsedLayerResolver.Resolve(
                isRecordingActive: false,
                isVoiceListeningActive: false,
                activeCueKind: null,
                isCollapsedTopLineActive: true,
                isMediaActive: true,
                hasAnyVisibleStatusBadges: true,
                isAutocorrectBarActive: true);
            Assert.Equal(CollapsedLayerKind.AutocorrectBar, autocorrect.Layer);
            Assert.False(autocorrect.ShowStatusBadgeRail);

            var osdOverAutocorrect = CollapsedLayerResolver.Resolve(
                isRecordingActive: false,
                isVoiceListeningActive: false,
                activeCueKind: EphemeralCueKind.OsdHud,
                isCollapsedTopLineActive: false,
                isMediaActive: false,
                hasAnyVisibleStatusBadges: false,
                isAutocorrectBarActive: true);
            Assert.Equal(CollapsedLayerKind.OsdHud, osdOverAutocorrect.Layer);

            var idle = CollapsedLayerResolver.Resolve(
                isRecordingActive: false,
                isVoiceListeningActive: false,
                activeCueKind: null,
                isCollapsedTopLineActive: false,
                isMediaActive: false,
                hasAnyVisibleStatusBadges: true);
            Assert.Equal(CollapsedLayerKind.Default, idle.Layer);
            Assert.True(idle.ShowStatusBadgeRail);
        }

        [Fact]
        public void RecordingInteractionPolicy_CanExpandOnHover_BlocksNotificationBannerAndInteractiveCues()
        {
            Assert.True(RecordingInteractionPolicy.CanExpandOnHover(
                expandOnClick: false,
                isExpanded: false,
                isDraggingWindow: false,
                isOsdHudActive: false,
                isRecordingActive: false,
                isNotificationShowing: false,
                isInteractiveCueActive: false));

            Assert.False(RecordingInteractionPolicy.CanExpandOnHover(
                expandOnClick: false,
                isExpanded: false,
                isDraggingWindow: false,
                isOsdHudActive: false,
                isRecordingActive: false,
                isNotificationShowing: true,
                isInteractiveCueActive: false));

            Assert.False(RecordingInteractionPolicy.CanExpandOnHover(
                expandOnClick: false,
                isExpanded: false,
                isDraggingWindow: false,
                isOsdHudActive: false,
                isRecordingActive: false,
                isNotificationShowing: false,
                isInteractiveCueActive: true));

            Assert.False(RecordingInteractionPolicy.CanExpandOnHover(
                expandOnClick: false,
                isExpanded: false,
                isDraggingWindow: false,
                isOsdHudActive: false,
                isRecordingActive: false,
                isNotificationShowing: false,
                isInteractiveCueActive: false,
                hasOpenPopups: true));
        }

        [Fact]
        public void MainWindow_CollapsedPopups_GuardHitTestingHoverExpiryTargetCaptureAndShelfFeedback()
        {
            string xamlPath = FindRepoFile("IslandOS.UI", "MainWindow.xaml");
            string xaml = File.ReadAllText(xamlPath);
            string csPath = FindRepoFile("IslandOS.UI", "MainWindow.xaml.cs");
            string source = File.ReadAllText(csPath);

            // Collapsed RAM context flyout and CollapsedDownloadActionFlyout wire Opening and Closed
            Assert.Contains("<MenuFlyout Opening=\"WindowPopup_Opened\" Closed=\"WindowPopup_Closed\">", xaml);
            Assert.Contains("x:Name=\"CollapsedDownloadActionFlyout\"", xaml);
            Assert.Contains("Opening=\"CollapsedDownloadActionFlyout_Opening\"", xaml);
            Assert.Contains("Closed=\"CollapsedDownloadActionFlyout_Closed\"", xaml);

            // IsPointInInteractiveRegion does not gate HasOpenPopups() on _isExpanded
            string hitRegion = ExtractMethodBody(source, "private bool IsPointInInteractiveRegion(");
            Assert.Contains("return _isPopupInputOverrideActive || HasOpenPopups();", hitRegion);
            Assert.DoesNotContain("_isExpanded && HasOpenPopups()", hitRegion);

            // WindowPopup_Opened cancels pending hover expand
            string popupOpened = ExtractMethodBody(source, "private void WindowPopup_Opened(");
            Assert.Contains("CancelPendingHoverExpand(", popupOpened);

            // Both hover entry points pass popup state to CanExpandOnHover
            string pointerEntered = ExtractMethodBody(source, "private void Island_PointerEntered(");
            string dwellTick = ExtractMethodBody(source, "private void HoverExpandDwellTimer_Tick(");
            Assert.Contains("hasOpenPopups: _isPopupInputOverrideActive || HasOpenPopups()", pointerEntered);
            Assert.Contains("hasOpenPopups: _isPopupInputOverrideActive || HasOpenPopups()", dwellTick);

            // Download flyout Opening/Closed pause/resume expiry and capture frozen target
            string downloadOpening = ExtractMethodBody(source, "private void CollapsedDownloadActionFlyout_Opening(");
            string downloadClosed = ExtractMethodBody(source, "private void CollapsedDownloadActionFlyout_Closed(");
            Assert.Contains("_unifiedDownloadFeed?.PauseCompletionExpiry()", downloadOpening);
            Assert.Contains("WindowPopup_Opened(sender, e)", downloadOpening);
            Assert.Contains("_capturedDownloadFlyoutItem =", downloadOpening);
            Assert.Contains("_unifiedDownloadFeed?.ResumeCompletionExpiry()", downloadClosed);
            Assert.Contains("WindowPopup_Closed(sender, e)", downloadClosed);

            // Action handlers resolve against frozen target and Add to Shelf confirms both new and already-staged files
            string openClick = ExtractMethodBody(source, "private void CollapsedDownloadOpenFile_Click(");
            string shelfClick = ExtractMethodBody(source, "private void CollapsedDownloadAddToShelf_Click(");
            string revealClick = ExtractMethodBody(source, "private void CollapsedDownloadReveal_Click(");
            Assert.Contains("ConsumeCapturedDownloadFlyoutItem()", openClick);
            Assert.Contains("ConsumeCapturedDownloadFlyoutItem()", shelfClick);
            Assert.Contains("ConsumeCapturedDownloadFlyoutItem()", revealClick);
            Assert.Contains("\"Added to Shelf\"", shelfClick);
            Assert.Contains("\"Already on Shelf\"", shelfClick);
            Assert.Contains("targetTab: \"Shelf\"", shelfClick);
        }

        // =====================================================================
        // MainWindow.xaml.cs integration & hot-path allocation guardrails
        // =====================================================================

        [Fact]
        public void MainWindowCodeBehind_RoutesAllFiveCuesThroughCoordinatorAndEliminatesHotPathAllocations()
        {
            string csPath = FindRepoFile("IslandOS.UI", "MainWindow.xaml.cs");
            string source = File.ReadAllText(csPath);

            // All five entry points submit to _cueCoordinator
            string showNotif = ExtractMethodBody(source, "public void ShowNotificationBanner(");
            string showOsd = ExtractMethodBody(source, "private void ShowOsdHud(");
            string showDevice = ExtractMethodBody(source, "private void ShowDeviceAlert(");
            string showBattery = ExtractMethodBody(source, "private void TriggerBatteryPillAlert()");
            string showClipboard = ExtractMethodBody(source, "private void TryShowClipboardConfirmationChip(");

            Assert.Contains("_cueCoordinator.Submit(", showNotif);
            Assert.Contains("_cueCoordinator.Submit(", showOsd);
            Assert.Contains("_cueCoordinator.Submit(", showDevice);
            Assert.Contains("_cueCoordinator.Submit(", showBattery);
            Assert.Contains("_cueCoordinator.Submit(", showClipboard);

            // Zero Task.Delay(...).ContinueWith calls in OSD, DeviceAlert, and BatteryAlert
            Assert.DoesNotContain("Task.Delay", showOsd);
            Assert.DoesNotContain("ContinueWith", showOsd);
            Assert.DoesNotContain("Task.Delay", showDevice);
            Assert.DoesNotContain("ContinueWith", showDevice);
            Assert.DoesNotContain("Task.Delay", showBattery);
            Assert.DoesNotContain("ContinueWith", showBattery);

            // UpdateCollapsedState & RecalculateTargetSize share ResolveCollapsedLayerDescriptor
            string updateCollapsed = ExtractMethodBody(source, "private void UpdateCollapsedState(");
            string recalcSize = ExtractMethodBody(source, "private void RecalculateTargetSize(");

            Assert.Contains("ResolveCollapsedLayerDescriptor(", updateCollapsed);
            Assert.Contains("ResolveCollapsedLayerDescriptor(", recalcSize);
            Assert.DoesNotContain("new FrameworkElement[]", updateCollapsed);

            // AnimateLayer reuses cached Storyboard / DoubleAnimation instances
            string animateLayer = ExtractMethodBody(source, "private void AnimateLayer(");
            Assert.Contains("_layerAnimations", animateLayer);
            Assert.DoesNotContain("new Storyboard()", animateLayer);
            Assert.DoesNotContain("new DoubleAnimation", animateLayer);

            // Island_PointerEntered guards against _isNotificationShowing and pauses active cue timer
            string pointerEntered = ExtractMethodBody(source, "private void Island_PointerEntered(");
            Assert.Contains("_cueCoordinator.SetPointerHovered(true)", pointerEntered);
            Assert.Contains("isNotificationShowing: _isNotificationShowing", pointerEntered);
            Assert.Contains("isInteractiveCueActive:", pointerEntered);
        }

        [Fact]
        public void MainWindowCodeBehind_UnifiesCollapsedEntryRoutingForClipboardRecordErrorTrayAndVoice()
        {
            string csPath = FindRepoFile("IslandOS.UI", "MainWindow.xaml.cs");
            string source = File.ReadAllText(csPath);

            // ResolveCollapsedTargetTab passes _isClipboardChipActive
            string resolveTargetTab = ExtractMethodBody(source, "private string ResolveCollapsedTargetTab()");
            Assert.Contains("isClipboardChipActive: _isClipboardChipActive", resolveTargetTab);

            // Island_PointerEntered notifies coordinator hover when collapsed and both hover paths gate on HasActiveInteractiveCue
            string pointerEntered = ExtractMethodBody(source, "private void Island_PointerEntered(");
            string dwellTick = ExtractMethodBody(source, "private void HoverExpandDwellTimer_Tick(");
            Assert.Contains("if (!_isExpanded && _cueCoordinator != null)", pointerEntered);
            Assert.Contains("_cueCoordinator.SetPointerHovered(true)", pointerEntered);
            Assert.Contains("isInteractiveCueActive: _cueCoordinator?.HasActiveInteractiveCue == true", pointerEntered);
            Assert.Contains("isInteractiveCueActive: _cueCoordinator?.HasActiveInteractiveCue == true", dwellTick);

            // RECORDING ERROR banner routes to Record tab
            Assert.Contains(
                "ShowNotificationBanner(\"RECORDING ERROR\", \"Recording stopped unexpectedly\", errText, \"\\uE783\", \"Record\");",
                source);

            // Tray Show / Toggle Island delegates to ToggleIslandVisibility
            string showIslandClick = ExtractMethodBody(source, "private void ShowIsland_Click(");
            Assert.Contains("ToggleIslandVisibility(IslandActivationSource.PointerClick);", showIslandClick);
            Assert.DoesNotContain("ExpandIsland(", showIslandClick);

            // Voice expand command routes through ResolveCollapsedTargetTab()
            int voiceControlIdx = source.IndexOf("case VoiceIntentKind.IslandWindowControl:", StringComparison.Ordinal);
            Assert.True(voiceControlIdx >= 0, "Could not locate VoiceIntentKind.IslandWindowControl");
            string voiceControlSnippet = source.Substring(voiceControlIdx, Math.Min(600, source.Length - voiceControlIdx));
            Assert.Contains("ExpandIsland(ResolveCollapsedTargetTab(), IslandActivationSource.KeyboardHotkey);", voiceControlSnippet);
        }
    }
}
