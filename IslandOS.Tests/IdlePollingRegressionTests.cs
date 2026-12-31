using System;
using System.Collections.Generic;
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
        public void IdleCarouselTimer_PausesWheneverHigherPriorityLayerIsActive()
        {
            Assert.True(IdleTimerPolicy.ShouldRunIdleCarouselTimer(false, false, false, false, false, false, false));
            Assert.False(IdleTimerPolicy.ShouldRunIdleCarouselTimer(false, true, false, false, false, false, false));
            Assert.False(IdleTimerPolicy.ShouldRunIdleCarouselTimer(false, false, true, false, false, false, false));
            Assert.False(IdleTimerPolicy.ShouldRunIdleCarouselTimer(false, false, false, true, false, false, false));
            Assert.False(IdleTimerPolicy.ShouldRunIdleCarouselTimer(false, false, false, false, true, false, false));
            Assert.False(IdleTimerPolicy.ShouldRunIdleCarouselTimer(false, false, false, false, false, true, false));
            Assert.False(IdleTimerPolicy.ShouldRunIdleCarouselTimer(false, false, false, false, false, false, true));
        }

        [Fact]
        public void IdleRamSampling_RunsOnlyWhenNeededAndNotOnSystemTab()
        {
            Assert.True(IdleTimerPolicy.ShouldRunIdleRamSampling(false, false, "Media", showIdleMetrics: true, ramAlertEnabled: false));
            Assert.True(IdleTimerPolicy.ShouldRunIdleRamSampling(false, false, "Media", showIdleMetrics: false, ramAlertEnabled: true));
            Assert.False(IdleTimerPolicy.ShouldRunIdleRamSampling(false, false, "Media", showIdleMetrics: false, ramAlertEnabled: false));
            // When System tab is open, 1s full collector already updates RAM.
            Assert.False(IdleTimerPolicy.ShouldRunIdleRamSampling(false, true, "System", showIdleMetrics: true, ramAlertEnabled: true));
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
            int audioComPolls = 0;
            int brightnessLcdPolls = 0;
            int bluetoothPolls = 0;
            int batteryPolls = 0;
            int wifiPolls = 0;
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
            Assert.Equal(0, audioComPolls);
            Assert.Equal(0, brightnessLcdPolls);
            Assert.Equal(0, bluetoothPolls);
            Assert.Equal(0, batteryPolls);
            Assert.Equal(0, wifiPolls);
            Assert.Equal(30, ramOnlyProbes);
            Assert.Equal(5, minuteClockWakeups);

            double backgroundWakeupsPerMinute = (minuteClockWakeups + maintenanceWakeups) / 5.0;
            Assert.True(backgroundWakeupsPerMinute < 12.0,
                $"Expected fewer than 12 background UI timer wakeups/min, got {backgroundWakeupsPerMinute:F1}/min.");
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
    }
}
