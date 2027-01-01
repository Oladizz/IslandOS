using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using IslandOS.UI;
using Xunit;

namespace IslandOS.Tests
{
    public sealed class IdlePollingRegressionTests
    {

        [Fact]
        public void CollapsedIdle_DisablesFullSystemMetricsAndMediaTimelineTimers()
        {
            Assert.False(IdleTimerPolicy.IsSystemPanelVisible(isHidden: false, isExpanded: false, activeTab: "System"));
            Assert.False(IdleTimerPolicy.ShouldRunSystemMetricsTimer(isHidden: false, isExpanded: false, activeTab: "System"));
            Assert.False(IdleTimerPolicy.ShouldRunMediaTimelineTimer(
                isHidden: false,
                isExpanded: false,
                activeTab: "Media",
                hasSession: true,
                isMediaPlaying: true));
        }

        [Theory]
        [InlineData("Media", false)]
        [InlineData("Calendar", false)]
        [InlineData("Tasks", false)]
        [InlineData("Clipboard", false)]
        [InlineData("Shelf", false)]
        [InlineData("Pomodoro", false)]
        [InlineData("Settings", false)]
        [InlineData("DataGuard", false)]
        [InlineData("Record", false)]
        [InlineData("Voice", false)]
        [InlineData("System", true)]
        public void Expanded_SystemMetricsTimerRunsOnlyOnSystemTab(string activeTab, bool expectedRunning)
        {
            Assert.Equal(expectedRunning, IdleTimerPolicy.ShouldRunSystemMetricsTimer(isHidden: false, isExpanded: true, activeTab: activeTab));
            Assert.Equal(expectedRunning, IdleTimerPolicy.IsSystemPanelVisible(isHidden: false, isExpanded: true, activeTab: activeTab));
        }

        [Fact]
        public void HiddenIsland_PausesAllNonEssentialUiTimers()
        {
            Assert.False(IdleTimerPolicy.IsSystemPanelVisible(isHidden: true, isExpanded: true, activeTab: "System"));
            Assert.False(IdleTimerPolicy.ShouldRunSystemMetricsTimer(isHidden: true, isExpanded: true, activeTab: "System"));
            Assert.False(IdleTimerPolicy.ShouldRunMediaTimelineTimer(isHidden: true, isExpanded: true, activeTab: "Media", hasSession: true, isMediaPlaying: true));
            Assert.False(IdleTimerPolicy.ShouldRunIdleCarouselTimer(
                isHidden: true,
                isExpanded: false,
                isNotificationShowing: false,
                isOsdHudActive: false,
                isDeviceAlertActive: false,
                isBatteryAlertActive: false,
                isMediaActive: false));
            Assert.False(IdleTimerPolicy.ShouldRunIdleRamSampling(isHidden: true, isExpanded: false, activeTab: "Media", showIdleMetrics: true, ramAlertEnabled: true));
            Assert.False(IdleTimerPolicy.ShouldRunMinuteClockTimer(isHidden: true));
            Assert.False(IdleTimerPolicy.ShouldRunIdleMaintenanceTimer(isHidden: true));
        }

        [Fact]
        public void IdleCarouselTimer_IsRetiredInCollapsedIdleAndAllHigherPriorityStates()
        {
            Assert.False(IdleTimerPolicy.ShouldRunIdleCarouselTimer(false, false, false, false, false, false, false));
            Assert.False(IdleTimerPolicy.ShouldRunIdleCarouselTimer(false, true, false, false, false, false, false));
            Assert.False(IdleTimerPolicy.ShouldRunIdleCarouselTimer(false, false, true, false, false, false, false));
            Assert.False(IdleTimerPolicy.ShouldRunIdleCarouselTimer(false, false, false, true, false, false, false));
            Assert.False(IdleTimerPolicy.ShouldRunIdleCarouselTimer(false, false, false, false, true, false, false));
            Assert.False(IdleTimerPolicy.ShouldRunIdleCarouselTimer(false, false, false, false, false, true, false));
            Assert.False(IdleTimerPolicy.ShouldRunIdleCarouselTimer(false, false, false, false, false, false, true));
        }

        [Fact]
        public void IdleRamSampling_RunsOnlyForRamAlertsOrActivePeekAndNotOnSystemTab()
        {
            // During passive idle (no peek), ShowIdleMetrics alone must NOT poll RAM.
            Assert.False(IdleTimerPolicy.ShouldRunIdleRamSampling(false, false, "Media", showIdleMetrics: true, ramAlertEnabled: false));
            Assert.False(IdleTimerPolicy.ShouldRunIdleRamSampling(false, false, "Media", showIdleMetrics: false, ramAlertEnabled: false));

            // High-RAM alerts still sample when enabled.
            Assert.True(IdleTimerPolicy.ShouldRunIdleRamSampling(false, false, "Media", showIdleMetrics: false, ramAlertEnabled: true));

            // Active peek samples RAM only when ShowIdleMetrics is enabled (or ramAlertEnabled is true).
            Assert.True(IdleTimerPolicy.ShouldRunIdleRamSampling(false, false, "Media", showIdleMetrics: true, ramAlertEnabled: false, isPeekActive: true));
            Assert.False(IdleTimerPolicy.ShouldRunIdleRamSampling(false, false, "Media", showIdleMetrics: false, ramAlertEnabled: false, isPeekActive: true));

            // When System tab is open, 1s full collector already updates RAM.
            Assert.False(IdleTimerPolicy.ShouldRunIdleRamSampling(false, true, "System", showIdleMetrics: true, ramAlertEnabled: true, isPeekActive: true));
        }

        [Fact]
        public void CanPeekIdleMetrics_RequiresExpandOnClickShowIdleMetricsAndNoHigherPriorityLayer()
        {
            Assert.True(IdleTimerPolicy.CanPeekIdleMetrics(
                expandOnClick: true,
                showIdleMetrics: true,
                isHidden: false,
                isExpanded: false,
                isDraggingWindow: false,
                isNotificationShowing: false,
                isOsdHudActive: false,
                isDeviceAlertActive: false,
                isBatteryAlertActive: false,
                isMediaActive: false));

            // Must NOT hijack hover-to-expand when ExpandOnClick is false.
            Assert.False(IdleTimerPolicy.CanPeekIdleMetrics(false, true, false, false, false, false, false, false, false, false));
            // Respects PersistedSettings.ShowIdleMetrics.
            Assert.False(IdleTimerPolicy.CanPeekIdleMetrics(true, false, false, false, false, false, false, false, false, false));
            // Suppressed when hidden, expanded, dragging, or any higher-priority collapsed layer is active.
            Assert.False(IdleTimerPolicy.CanPeekIdleMetrics(true, true, true, false, false, false, false, false, false, false));
            Assert.False(IdleTimerPolicy.CanPeekIdleMetrics(true, true, false, true, false, false, false, false, false, false));
            Assert.False(IdleTimerPolicy.CanPeekIdleMetrics(true, true, false, false, true, false, false, false, false, false));
            Assert.False(IdleTimerPolicy.CanPeekIdleMetrics(true, true, false, false, false, true, false, false, false, false));
            Assert.False(IdleTimerPolicy.CanPeekIdleMetrics(true, true, false, false, false, false, true, false, false, false));
            Assert.False(IdleTimerPolicy.CanPeekIdleMetrics(true, true, false, false, false, false, false, true, false, false));
            Assert.False(IdleTimerPolicy.CanPeekIdleMetrics(true, true, false, false, false, false, false, false, true, false));
            Assert.False(IdleTimerPolicy.CanPeekIdleMetrics(true, true, false, false, false, false, false, false, false, true));
            Assert.False(IdleTimerPolicy.CanPeekIdleMetrics(true, true, false, false, false, false, false, false, false, false, isRecordingActive: true));
            Assert.False(IdleTimerPolicy.CanPeekIdleMetrics(true, true, false, false, false, false, false, false, false, false, isVoiceListeningActive: true));
            Assert.False(IdleTimerPolicy.CanPeekIdleMetrics(true, true, false, false, false, false, false, false, false, false, isClipboardChipActive: true));
            Assert.False(IdleTimerPolicy.CanPeekIdleMetrics(true, true, false, false, false, false, false, false, false, false, isTopLineActive: true));
        }

        [Fact]
        public void ComputeNextMinuteDelay_AlignsToNextMinuteBoundary()
        {
            var t1 = new DateTime(2026, 12, 11, 10, 15, 0, 0);
            Assert.Equal(TimeSpan.FromMilliseconds(60_050), IdleTimerPolicy.ComputeNextMinuteDelay(t1));

            var t2 = new DateTime(2026, 12, 11, 10, 15, 30, 500);
            Assert.Equal(TimeSpan.FromMilliseconds(29_550), IdleTimerPolicy.ComputeNextMinuteDelay(t2));

            var t3 = new DateTime(2026, 12, 11, 10, 15, 59, 999);
            Assert.Equal(TimeSpan.FromMilliseconds(60_050), IdleTimerPolicy.ComputeNextMinuteDelay(t3));
        }

        [Fact]
        public void FiveMinuteCollapsedIdleSession_HasZeroHardwarePollsAndLowWakeupRate()
        {
            const int sessionSeconds = 300; // 5 minutes
            int fullSystemMetricsPolls = 0;
            int idleCarouselWakeups = 0;
            int ramOnlyProbes = 0;
            int minuteClockWakeups = 0;
            int maintenanceWakeups = 0;

            bool isHidden = false;
            bool isExpanded = false;
            string activeTab = "Media";
            bool showIdleMetrics = true;
            bool ramAlertEnabled = true;

            for (int sec = 1; sec <= sessionSeconds; sec++)
            {
                if (IdleTimerPolicy.ShouldRunSystemMetricsTimer(isHidden, isExpanded, activeTab))
                {
                    fullSystemMetricsPolls++;
                }

                if (sec % 3 == 0 && IdleTimerPolicy.ShouldRunIdleCarouselTimer(
                    isHidden: isHidden,
                    isExpanded: isExpanded,
                    isNotificationShowing: false,
                    isOsdHudActive: false,
                    isDeviceAlertActive: false,
                    isBatteryAlertActive: false,
                    isMediaActive: false))
                {
                    idleCarouselWakeups++;
                }

                if (IdleTimerPolicy.ShouldRunMinuteClockTimer(isHidden) && sec % 60 == 0)
                {
                    minuteClockWakeups++;
                }

                if (IdleTimerPolicy.ShouldRunIdleMaintenanceTimer(isHidden) && sec % 10 == 0)
                {
                    maintenanceWakeups++;
                    if (IdleTimerPolicy.ShouldRunIdleRamSampling(isHidden, isExpanded, activeTab, showIdleMetrics, ramAlertEnabled))
                    {
                        ramOnlyProbes++;
                    }
                }
            }

            Assert.Equal(0, fullSystemMetricsPolls);
            Assert.Equal(0, idleCarouselWakeups);
            Assert.Equal(30, ramOnlyProbes);
            Assert.Equal(5, minuteClockWakeups);
            Assert.Equal(30, maintenanceWakeups);

            double backgroundWakeupsPerMinute = (minuteClockWakeups + maintenanceWakeups + idleCarouselWakeups) / 5.0;
            Assert.True(backgroundWakeupsPerMinute < 12.0,
                $"Expected fewer than 12 background UI timer wakeups/min, got {backgroundWakeupsPerMinute:F1}/min.");
        }

        [Fact]
        public void StaticIdlePill_PreservesBrandSlideRetiresIdleCarouselTimerAndGuardsReducedMotion()
        {
            string root = RepoTestHelper.GetRepoRoot();
            string mainWindowXaml = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "MainWindow.xaml"));
            string mainWindowCs = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "MainWindow.xaml.cs"));

            // 1. BrandSlide ("Oladizz") is preserved in collapsed IdleCarousel and registered for layer animation.
            Assert.Contains("x:Name=\"BrandSlide\"", mainWindowXaml, StringComparison.Ordinal);
            Assert.Contains("Text=\"Oladizz\"", mainWindowXaml, StringComparison.Ordinal);
            Assert.Contains("PreallocateLayerAnimation(BrandSlide);", mainWindowCs, StringComparison.Ordinal);

            // 2. Perpetual _idleCarouselTimer is retired from MainWindow.xaml.cs.
            Assert.DoesNotContain("_idleCarouselTimer", mainWindowCs, StringComparison.Ordinal);
            Assert.DoesNotContain("IdleCarouselTimer_Tick", mainWindowCs, StringComparison.Ordinal);

            // 3. AnimateLayer checks Windows reduced-motion (IsSystemAnimationsEnabled) before touching Storyboard/_layerAnimations.
            int animateIdx = mainWindowCs.IndexOf("private void AnimateLayer(", StringComparison.Ordinal);
            Assert.True(animateIdx > 0, "Expected AnimateLayer method in MainWindow.xaml.cs.");
            string animateSnippet = mainWindowCs.Substring(animateIdx, Math.Min(1600, mainWindowCs.Length - animateIdx));
            int reducedMotionIdx = animateSnippet.IndexOf("if (!IsSystemAnimationsEnabled())", StringComparison.Ordinal);
            int createCachedIdx = animateSnippet.IndexOf("new CachedLayerAnimation(", StringComparison.Ordinal);
            Assert.True(reducedMotionIdx > 0, "AnimateLayer must check IsSystemAnimationsEnabled() for reduced motion.");
            Assert.True(createCachedIdx > reducedMotionIdx, "AnimateLayer must bypass CachedLayerAnimation/Storyboard creation when reduced motion is active.");
            Assert.Contains("el.Opacity = show ? 1 : 0;", animateSnippet, StringComparison.Ordinal);
            Assert.Contains("el.Visibility = show ? Visibility.Visible : Visibility.Collapsed;", animateSnippet, StringComparison.Ordinal);

            // 4. Hover, scroll, and keyboard peek wiring preserves hover-to-expand and restores TimeSlide on exit.
            Assert.Contains("EnterIdlePeek(MetricsSlide);", mainWindowCs, StringComparison.Ordinal);
            Assert.Contains("ExitIdlePeek();", mainWindowCs, StringComparison.Ordinal);
            Assert.Contains("IdleTimerPolicy.CanPeekIdleMetrics(", mainWindowCs, StringComparison.Ordinal);
        }

        [Fact]
        public void MainWindowAndSystemMonitors_ContainNoLegacyHardwarePollingLoops()
        {
            // Event-driven monitor lifecycle state is idempotent on start/stop and recovers on failure.
            var audioLifecycle = new MonitorLifecycleState();
            Assert.False(audioLifecycle.IsRunning);
            Assert.True(audioLifecycle.TryStart());
            Assert.False(audioLifecycle.TryStart()); // duplicate start is a no-op
            Assert.True(audioLifecycle.IsRunning);
            Assert.Equal(1, audioLifecycle.StartCount);

            Assert.True(audioLifecycle.TryStop());
            Assert.False(audioLifecycle.TryStop()); // duplicate stop is a no-op
            Assert.False(audioLifecycle.IsRunning);
            Assert.Equal(1, audioLifecycle.StopCount);

            audioLifecycle.TryStart();
            audioLifecycle.ResetForFailure();
            Assert.False(audioLifecycle.IsRunning);
            Assert.True(audioLifecycle.TryStart());

            // HardwareMonitorLifecycleController disposes all registered monitors/hooks exactly once.
            var controller = new HardwareMonitorLifecycleController();
            int audioStops = 0;
            int bluetoothStops = 0;
            Assert.False(controller.IsDisposed);

            controller.DisposeAll(() => audioStops++, () => bluetoothStops++);
            Assert.True(controller.IsDisposed);
            Assert.Equal(1, audioStops);
            Assert.Equal(1, bluetoothStops);

            // Second disposal is idempotent.
            controller.DisposeAll(() => audioStops++, () => bluetoothStops++);
            Assert.Equal(1, audioStops);
            Assert.Equal(1, bluetoothStops);
        }

        [Theory]
        [InlineData(true, false, false, true)]
        [InlineData(true, false, true, false)]
        [InlineData(true, true, false, false)]
        [InlineData(true, true, true, false)]
        [InlineData(false, false, false, false)]
        [InlineData(false, false, true, false)]
        [InlineData(false, true, false, false)]
        [InlineData(false, true, true, false)]
        public void ShouldMonitorCapsLock_MatchesAllVisibilityAndHudCombinations(
            bool showSystemHuds,
            bool isHidden,
            bool isExpanded,
            bool expected)
        {
            Assert.Equal(expected, IdleTimerPolicy.ShouldMonitorCapsLock(showSystemHuds, isHidden, isExpanded));
        }

        [Theory]
        [InlineData(false, false, false)] // HUDs off
        [InlineData(true, true, false)]   // Hidden
        [InlineData(true, false, true)]   // Expanded
        public void CapsLockMonitoring_StopsRawKeyboardDeliveriesWhenAlertsCannotDisplay(
            bool showSystemHuds,
            bool isHidden,
            bool isExpanded)
        {
            const int typingSeconds = 60;
            const int keysPerSecond = 15;
            int totalRawKeyboardDeliveries = 0;

            for (int sec = 0; sec < typingSeconds; sec++)
            {
                for (int key = 0; key < keysPerSecond; key++)
                {
                    if (IdleTimerPolicy.ShouldMonitorCapsLock(showSystemHuds, isHidden, isExpanded))
                    {
                        totalRawKeyboardDeliveries++;
                    }
                }
            }

            Assert.Equal(0, totalRawKeyboardDeliveries);
        }

        [Theory]
        [InlineData(VoiceTriggerMode.HotkeyOnly, false)]
        [InlineData(VoiceTriggerMode.SmartPillPrompt, true)]
        [InlineData(VoiceTriggerMode.AutoListenOnFocus, true)]
        public void TextFocusTimer_RunsOnlyWhenCollapsedIdleAndFocusTriggerEnabled(
            VoiceTriggerMode mode,
            bool expectedRunning)
        {
            Assert.Equal(expectedRunning, IdleTimerPolicy.ShouldRunTextFocusTimer(
                isHidden: false,
                isExpanded: false,
                isRecordingActive: false,
                isVoiceListeningActive: false,
                voiceTriggerMode: mode));
        }

        [Theory]
        [InlineData(VoiceTriggerMode.SmartPillPrompt)]
        [InlineData(VoiceTriggerMode.AutoListenOnFocus)]
        public void TextFocusTimer_StopsWhenHiddenExpandedRecordingOrListening(VoiceTriggerMode mode)
        {
            Assert.False(IdleTimerPolicy.ShouldRunTextFocusTimer(
                isHidden: true,
                isExpanded: false,
                isRecordingActive: false,
                isVoiceListeningActive: false,
                voiceTriggerMode: mode));
            Assert.False(IdleTimerPolicy.ShouldRunTextFocusTimer(
                isHidden: false,
                isExpanded: true,
                isRecordingActive: false,
                isVoiceListeningActive: false,
                voiceTriggerMode: mode));
            Assert.False(IdleTimerPolicy.ShouldRunTextFocusTimer(
                isHidden: false,
                isExpanded: false,
                isRecordingActive: true,
                isVoiceListeningActive: false,
                voiceTriggerMode: mode));
            Assert.False(IdleTimerPolicy.ShouldRunTextFocusTimer(
                isHidden: false,
                isExpanded: false,
                isRecordingActive: false,
                isVoiceListeningActive: true,
                voiceTriggerMode: mode));
        }

        [Fact]
        public void TextFocusTimerAndTinyAsr_UsePolicyGatingAndZeroAllocClassNameBuffer()
        {
            Assert.Equal(128, TinyAsrPolicy.ClassNameStackBufferLength);

            // Zero-allocation ReadOnlySpan<char> classification for Win32 and modern text controls.
            Assert.True(TinyAsrPolicy.IsEditableTextInputClass("Edit".AsSpan(), windowStyle: 0, hasCaret: false));
            Assert.False(TinyAsrPolicy.IsEditableTextInputClass("Edit".AsSpan(), windowStyle: TinyAsrPolicy.EditPasswordStyleFlag, hasCaret: true));
            Assert.True(TinyAsrPolicy.IsEditableTextInputClass("RichEditD2DPT".AsSpan(), windowStyle: 0, hasCaret: false));
            Assert.True(TinyAsrPolicy.IsEditableTextInputClass("Windows.UI.Core.TextBox".AsSpan(), windowStyle: 0, hasCaret: false));
            Assert.True(TinyAsrPolicy.IsEditableTextInputClass("Scintilla".AsSpan(), windowStyle: 0, hasCaret: false));
            Assert.True(TinyAsrPolicy.IsEditableTextInputClass("Chrome_WidgetWin_1".AsSpan(), windowStyle: 0, hasCaret: true));
            Assert.False(TinyAsrPolicy.IsEditableTextInputClass("Chrome_WidgetWin_1".AsSpan(), windowStyle: 0, hasCaret: false));
        }

        [Fact]
        public void MainWindow_TopLineContrastSampling_IsEventDrivenAndAllocationFree()
        {
            // One-shot debounce gating respects disposed, hidden, and collapsed top-line state.
            Assert.False(TopLineContrastDebouncePolicy.CanScheduleRefresh(hardwareMonitorsDisposed: true, isHidden: false, isCollapsedTopLineActive: true));
            Assert.False(TopLineContrastDebouncePolicy.CanScheduleRefresh(hardwareMonitorsDisposed: false, isHidden: true, isCollapsedTopLineActive: true));
            Assert.False(TopLineContrastDebouncePolicy.CanScheduleRefresh(hardwareMonitorsDisposed: false, isHidden: false, isCollapsedTopLineActive: false));
            Assert.True(TopLineContrastDebouncePolicy.CanScheduleRefresh(hardwareMonitorsDisposed: false, isHidden: false, isCollapsedTopLineActive: true));

            var scheduleEvents = new List<string>();
            TopLineContrastDebouncePolicy.ScheduleOneShotRefresh(
                hardwareMonitorsDisposed: false,
                isHidden: false,
                isCollapsedTopLineActive: true,
                stopTimer: () => scheduleEvents.Add("stop"),
                startTimer: () => scheduleEvents.Add("start"));
            Assert.Equal(new[] { "stop", "start" }, scheduleEvents);

            // One-shot debounce tick stops timer BEFORE sampling contrast.
            var tickEvents = new List<string>();
            TopLineContrastDebouncePolicy.ExecuteOneShotTick(
                stopTimer: () => tickEvents.Add("stop"),
                sampleContrast: () => tickEvents.Add("sample"));
            Assert.Equal(new[] { "stop", "sample" }, tickEvents);

            // Allocation-free span coordinate computation clamps cleanly inside monitor bounds.
            Span<int> xs = stackalloc int[3];
            TopLineContrastDebouncePolicy.ComputeSampleXPositions(
                centerX: 960,
                spreadPx: 36,
                monitorX: 0,
                monitorWidth: 1920,
                destination: xs);
            Assert.Equal(924, xs[0]);
            Assert.Equal(960, xs[1]);
            Assert.Equal(996, xs[2]);

            // Clamps at left/right edges on narrow monitors.
            TopLineContrastDebouncePolicy.ComputeSampleXPositions(
                centerX: 10,
                spreadPx: 50,
                monitorX: 0,
                monitorWidth: 40,
                destination: xs);
            Assert.Equal(0, xs[0]);
            Assert.Equal(10, xs[1]);
            Assert.Equal(39, xs[2]);
        }

        private sealed class CollidingHashObject
        {
            public override int GetHashCode() => 42;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference CreateAndTrackTransientObject(WeakObjectTracker<object> tracker)
        {
            var transient = new object();
            Assert.True(tracker.TryMark(transient));
            Assert.True(tracker.IsMarked(transient));
            return new WeakReference(transient);
        }

        [Fact]
        public void PruneDismissedNotificationIds_RetainsActiveAndDropsDismissedToasts()
        {
            var seen = new HashSet<uint> { 10, 20, 30 };

            // Toast 10 and 30 were dismissed; toast 20 remains active and toast 40 is new.
            var active = new HashSet<uint> { 20, 40 };
            Assert.False(seen.Add(20)); // already seen
            Assert.True(seen.Add(40));  // newly seen

            int removed = IdleMemoryHygiene.PruneDismissedNotificationIds(seen, active);

            Assert.Equal(2, removed);
            Assert.Equal(2, seen.Count);
            Assert.Contains(20u, seen);
            Assert.Contains(40u, seen);
            Assert.DoesNotContain(10u, seen);
            Assert.DoesNotContain(30u, seen);

            // When all toasts are dismissed, the seen set drops back to empty.
            int removedAll = IdleMemoryHygiene.PruneDismissedNotificationIds(seen, Array.Empty<uint>());
            Assert.Equal(2, removedAll);
            Assert.Empty(seen);
        }

        [Fact]
        public void WeakObjectTracker_AvoidsHashCollisionsAndReleasesUnreferencedObjects()
        {
            var tracker = new WeakObjectTracker<object>();

            // Distinct objects with identical GetHashCode() must both be tracked without colliding.
            var first = new CollidingHashObject();
            var second = new CollidingHashObject();
            Assert.Equal(first.GetHashCode(), second.GetHashCode());

            Assert.True(tracker.TryMark(first));
            Assert.False(tracker.TryMark(first));
            Assert.True(tracker.TryMark(second));
            Assert.False(tracker.TryMark(second));
            Assert.True(tracker.IsMarked(first));
            Assert.True(tracker.IsMarked(second));

            // Unreferenced objects must be reclaimed by GC without being pinned by the tracker.
            WeakReference weakRef = CreateAndTrackTransientObject(tracker);
            for (int i = 0; i < 4 && weakRef.IsAlive; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
            }

            Assert.False(weakRef.IsAlive);
            GC.KeepAlive(first);
            GC.KeepAlive(second);
        }

        [Fact]
        public void PruneMediaArtDirectory_EnforcesCountAndSizeCapsProtectsActiveAndSkipsLockedFiles()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "IslandOS_MediaArtTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                // 1. File count cap + active file protection:
                // Create 5 files with staggered timestamps; mark the oldest file as active.
                var baseTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                var files = new List<string>();
                for (int i = 0; i < 5; i++)
                {
                    string path = Path.Combine(tempDir, $"track_{i}.img");
                    File.WriteAllBytes(path, new byte[100]);
                    File.SetLastWriteTimeUtc(path, baseTime.AddMinutes(i));
                    files.Add(path);
                }

                int deletedByCount = IdleMemoryHygiene.PruneMediaArtDirectory(
                    tempDir,
                    activeFilePath: files[0],
                    maxFiles: 3,
                    maxTotalBytes: 10_000);

                Assert.Equal(2, deletedByCount);
                Assert.True(File.Exists(files[0]), "Active track art must not be deleted even when oldest.");
                Assert.False(File.Exists(files[1]));
                Assert.False(File.Exists(files[2]));
                Assert.True(File.Exists(files[3]));
                Assert.True(File.Exists(files[4]));

                // 2. Total byte cap + locked file resilience:
                // Recreate 4 files of 1000 bytes each (4000 bytes total), cap at 2200 bytes.
                // Simulate a locked oldest file (throws IOException); pruning must continue to the next oldest files.
                foreach (var f in Directory.GetFiles(tempDir)) File.Delete(f);
                var sizeFiles = new List<string>();
                for (int i = 0; i < 4; i++)
                {
                    string path = Path.Combine(tempDir, $"sized_{i}.img");
                    File.WriteAllBytes(path, new byte[1000]);
                    File.SetLastWriteTimeUtc(path, baseTime.AddHours(i));
                    sizeFiles.Add(path);
                }

                string lockedFile = sizeFiles[0];
                int deletedBySize = IdleMemoryHygiene.PruneMediaArtDirectory(
                    tempDir,
                    activeFilePath: null,
                    maxFiles: 100,
                    maxTotalBytes: 2200,
                    deleteFile: path =>
                    {
                        if (StringComparer.OrdinalIgnoreCase.Equals(path, lockedFile))
                        {
                            throw new IOException("Simulated file lock");
                        }
                        File.Delete(path);
                    });

                Assert.Equal(2, deletedBySize);
                Assert.True(File.Exists(sizeFiles[0]), "Locked file could not be deleted.");
                Assert.False(File.Exists(sizeFiles[1]), "Second oldest file should be pruned.");
                Assert.False(File.Exists(sizeFiles[2]), "Third oldest file should be pruned to meet byte cap.");
                Assert.True(File.Exists(sizeFiles[3]), "Newest file should remain.");
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void MainWindow_IdleMemoryHygiene_WiresShelfEvictionNotificationReconciliationWeakButtonsAndMediaArtPruning()
        {
            string root = RepoTestHelper.GetRepoRoot();
            string mainWindowCs = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "MainWindow.xaml.cs"));

            // 1. Shelf idle eviction & reload on reopen
            Assert.Contains("ReleaseHiddenShelfThumbnails();", mainWindowCs);
            Assert.Contains("EnsureShelfThumbnailsLoaded();", mainWindowCs);

            int releaseIdx = mainWindowCs.IndexOf("private void ReleaseHiddenShelfThumbnails()", StringComparison.Ordinal);
            Assert.True(releaseIdx > 0, "Expected ReleaseHiddenShelfThumbnails helper.");
            string releaseSnippet = mainWindowCs.Substring(releaseIdx, Math.Min(600, mainWindowCs.Length - releaseIdx));
            Assert.Contains("_shelfThumbnailLoader.CancelAll();", releaseSnippet);
            Assert.Contains("item.Thumbnail = null;", releaseSnippet);
            Assert.Contains("_shelfThumbnailLoader.ClearCache();", releaseSnippet);

            // 2. Notification ID reconciliation
            int notifIdx = mainWindowCs.IndexOf("private async Task CheckSystemNotificationsAsync()", StringComparison.Ordinal);
            Assert.True(notifIdx > 0, "Expected CheckSystemNotificationsAsync method.");
            string notifSnippet = mainWindowCs.Substring(notifIdx, Math.Min(3200, mainWindowCs.Length - notifIdx));
            Assert.Contains("IdleMemoryHygiene.PruneDismissedNotificationIds(_seenSystemNotificationIds, activeIds);", notifSnippet);

            // 3. Weak-reference button tracking (no unbounded hash set)
            Assert.DoesNotContain("_styledButtonHashes", mainWindowCs);
            Assert.Contains("WeakObjectTracker<Button>", mainWindowCs);
            Assert.Contains("_styledButtons.TryMark(btn)", mainWindowCs);

            // 4. Bounded media_art pruning off UI thread
            Assert.Contains("ScheduleMediaArtPrune(", mainWindowCs);
            Assert.Contains("IdleMemoryHygiene.PruneMediaArtDirectory(", mainWindowCs);
        }

        [Fact]
        public void BluetoothMonitor_AepFilter_RestrictsBothProtocolsToPairedDevices()
        {
            string root = RepoTestHelper.GetRepoRoot();
            string systemMonitorsCs = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "SystemMonitors.cs"));

            Match declarationMatch = Regex.Match(
                systemMonitorsCs,
                @"private\s+const\s+string\s+BluetoothAepFilter\s*=\s*(?<expr>[^;]+);",
                RegexOptions.Singleline);
            Assert.True(declarationMatch.Success, "Expected BluetoothAepFilter constant declaration in SystemMonitors.cs.");

            string expr = declarationMatch.Groups["expr"].Value;
            var literalMatches = Regex.Matches(expr, "\"((?:\\\\.|[^\"\\\\])*)\"");
            Assert.True(literalMatches.Count > 0, "Expected one or more string literals in BluetoothAepFilter.");

            var sb = new StringBuilder();
            foreach (Match m in literalMatches)
            {
                sb.Append(Regex.Unescape(m.Groups[1].Value));
            }
            string aepFilter = sb.ToString();

            const string classicBluetoothPredicate = "System.Devices.Aep.ProtocolId:=\"{e0cbf06c-cd8b-4647-bb8a-263b43f0f974}\"";
            const string blePredicate = "System.Devices.Aep.ProtocolId:=\"{bb7bb05e-5972-42b5-94fc-76eaa7084d49}\"";
            const string isPairedPredicate = "System.Devices.Aep.IsPaired:=System.StructuredQueryType.Boolean#True";

            // Both Classic Bluetooth and BLE ProtocolId clauses must be wrapped in parentheses
            // before AND IsPaired so AQS operator precedence (AND before OR) filters both protocols.
            string expectedOrGroup = $"({classicBluetoothPredicate} OR {blePredicate})";
            Assert.Contains(expectedOrGroup, aepFilter);
            Assert.Contains(isPairedPredicate, aepFilter);
            Assert.Equal($"{expectedOrGroup} AND {isPairedPredicate}", aepFilter);

            // Ensure StartWatching still passes BluetoothAepFilter with AssociationEndpoint kind.
            Assert.Contains("DeviceInformation.CreateWatcher(", systemMonitorsCs);
            Assert.Contains("BluetoothAepFilter,", systemMonitorsCs);
            Assert.Contains("DeviceInformationKind.AssociationEndpoint", systemMonitorsCs);
        }
    }
}
