using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using IslandOS.UI;
using Xunit;

namespace IslandOS.Tests
{
    public sealed class EventDrivenSubscriptionsTests
    {
        private static string GetRepoRoot()
        {
            string dir = AppContext.BaseDirectory;
            while (!string.IsNullOrEmpty(dir))
            {
                if (File.Exists(Path.Combine(dir, "IslandOS.UI", "MainWindow.xaml.cs")))
                {
                    return dir;
                }
                dir = Directory.GetParent(dir)?.FullName;
            }

            throw new DirectoryNotFoundException("Could not locate repository root containing IslandOS.UI/MainWindow.xaml.cs.");
        }

        // ====================================================================
        // 1. UI Automation Editable Control Policy Tests (TinyAsrPolicy)
        // ====================================================================

        [Theory]
        [InlineData(TinyAsrPolicy.UiaControlTypeEdit, true, false, false, false, false, true)]
        [InlineData(TinyAsrPolicy.UiaControlTypeEdit, true, false, false, true, false, true)]
        [InlineData(TinyAsrPolicy.UiaControlTypeEdit, true, false, false, true, true, false)]
        [InlineData(TinyAsrPolicy.UiaControlTypeEdit, true, true, false, true, false, false)]
        [InlineData(TinyAsrPolicy.UiaControlTypeEdit, false, false, true, true, false, false)]
        [InlineData(TinyAsrPolicy.UiaControlTypeDocument, true, false, true, false, false, true)]
        [InlineData(TinyAsrPolicy.UiaControlTypeDocument, true, false, false, true, false, true)]
        [InlineData(TinyAsrPolicy.UiaControlTypeDocument, true, false, false, true, true, false)]
        [InlineData(TinyAsrPolicy.UiaControlTypeDocument, true, false, false, false, false, false)]
        [InlineData(50000 /* Button */, true, false, false, false, false, false)]
        [InlineData(50000 /* Button */, true, false, false, true, false, true)]
        [InlineData(50000 /* Button */, true, false, false, true, true, false)]
        public void IsEditableUiaControl_EvaluatesControlTypeAndPatternsAccurately(
            int controlTypeId,
            bool isEnabled,
            bool isPassword,
            bool hasTextPattern,
            bool hasValuePattern,
            bool isValueReadOnly,
            bool expected)
        {
            bool actual = TinyAsrPolicy.IsEditableUiaControl(
                controlTypeId: controlTypeId,
                isPassword: isPassword,
                isEnabled: isEnabled,
                hasTextPattern: hasTextPattern,
                hasValuePattern: hasValuePattern,
                isValueReadOnly: isValueReadOnly);

            Assert.Equal(expected, actual);
        }

        // ====================================================================
        // 2. Event-Driven Monitor Policy Tests (IdleTimerPolicy)
        // ====================================================================

        [Theory]
        [InlineData(true, false, "Media", true, false)]   // Hidden -> never monitor
        [InlineData(false, false, "Media", false, false)] // RAM alert disabled
        [InlineData(false, false, "Media", true, true)]   // RAM alert enabled, collapsed
        [InlineData(false, true, "Media", true, true)]    // Expanded on non-System tab
        [InlineData(false, true, "System", true, false)]  // Expanded on System tab (active high-freq timer)
        public void ShouldMonitorLowMemory_RespectsVisibilityTabAndSettings(
            bool isHidden,
            bool isExpanded,
            string activeTab,
            bool ramAlertEnabled,
            bool expected)
        {
            bool actual = IdleTimerPolicy.ShouldMonitorLowMemory(
                isHidden,
                isExpanded,
                activeTab,
                ramAlertEnabled);

            Assert.Equal(expected, actual);
        }

        [Theory]
        [InlineData(true, false, false, false, VoiceTriggerMode.SmartPillPrompt, false)]
        [InlineData(false, true, false, false, VoiceTriggerMode.SmartPillPrompt, false)]
        [InlineData(false, false, true, false, VoiceTriggerMode.SmartPillPrompt, false)]
        [InlineData(false, false, false, true, VoiceTriggerMode.SmartPillPrompt, false)]
        [InlineData(false, false, false, false, VoiceTriggerMode.HotkeyOnly, false)]
        [InlineData(false, false, false, false, VoiceTriggerMode.SmartPillPrompt, true)]
        [InlineData(false, false, false, false, VoiceTriggerMode.AutoListenOnFocus, true)]
        public void ShouldMonitorTextFocus_RequiresVisibleCollapsedIdleAndAutoTriggerMode(
            bool isHidden,
            bool isExpanded,
            bool isRecordingActive,
            bool isVoiceListeningActive,
            VoiceTriggerMode mode,
            bool expected)
        {
            bool actual = IdleTimerPolicy.ShouldMonitorTextFocus(
                isHidden,
                isExpanded,
                isRecordingActive,
                isVoiceListeningActive,
                mode);
            Assert.Equal(expected, actual);
        }

        // ====================================================================
        // 3. Monitor Lifecycle Safety Tests
        // ====================================================================

        [Fact]
        public void MemoryPressureMonitor_StopAndDispose_AreIdempotent()
        {
            var monitor = new MemoryPressureMonitor(cooldownMs: 5000);
            monitor.Stop();
            monitor.Dispose();
            monitor.Stop();
            monitor.Dispose();
            // Calling Start after Dispose is a safe no-op
            monitor.Start();
        }

        [Fact]
        public void ExternalTextFocusMonitor_StopAndDispose_AreIdempotent()
        {
            var monitor = new ExternalTextFocusMonitor();
            monitor.Stop();
            monitor.Dispose();
            monitor.Stop();
            monitor.Dispose();
            // Calling Start after Dispose is a safe no-op
            monitor.Start(IntPtr.Zero);
        }

        // ====================================================================
        // 4. Data Guard Push Channel Protocol & Reader Tests
        // ====================================================================

        [Fact]
        public void GetEventPipeName_AppendsEventsSuffix()
        {
            string pipe = DataGuardPipeProtocol.GetEventPipeName("IslandOS.DataGuard.abc123");
            Assert.Equal("IslandOS.DataGuard.abc123.events", pipe);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public void GetEventPipeName_ThrowsOnEmptyPipeName(string invalid)
        {
            Assert.Throws<ArgumentException>(() => DataGuardPipeProtocol.GetEventPipeName(invalid));
        }

        [Fact]
        public async Task DataGuardController_RunBlockedEventPushReaderAsync_DeliversPushedEventsWithCooldown()
        {
            using var controller = new DataGuardController();

            var receivedEvents = new List<DataGuardBlockedEvent>();
            var detectedNotifications = new List<DataGuardBlockedEvent>();

            controller.BlockedEventReceived += ev => receivedEvents.Add(ev);
            controller.BlockedAppDetected += ev => detectedNotifications.Add(ev);

            var now = DateTime.UtcNow;
            var ev1 = new DataGuardBlockedEvent
            {
                ExecutablePath = @"C:\Apps\One.exe",
                DisplayName = "One",
                BlockedAtUtc = now,
                LastBlockedUtc = now,
                BlockCount = 1
            };
            var ev2SameApp = new DataGuardBlockedEvent
            {
                ExecutablePath = @"C:\Apps\One.exe",
                DisplayName = "One",
                BlockedAtUtc = now,
                LastBlockedUtc = now.AddSeconds(2),
                BlockCount = 2
            };
            var ev3OtherApp = new DataGuardBlockedEvent
            {
                ExecutablePath = @"C:\Apps\Two.exe",
                DisplayName = "Two",
                BlockedAtUtc = now.AddSeconds(5),
                LastBlockedUtc = now.AddSeconds(5),
                BlockCount = 1
            };

            using var ms = new MemoryStream();
            await DataGuardPipeProtocol.WriteMessageAsync(ms, new DataGuardResponse
            {
                Ok = true,
                BlockedEvents = new List<DataGuardBlockedEvent> { ev1 }
            }, CancellationToken.None);
            await DataGuardPipeProtocol.WriteMessageAsync(ms, new DataGuardResponse
            {
                Ok = true,
                BlockedEvents = new List<DataGuardBlockedEvent> { ev2SameApp, ev3OtherApp }
            }, CancellationToken.None);
            ms.Position = 0;

            await controller.RunBlockedEventPushReaderAsync(ms, CancellationToken.None);

            // All 3 pushed events delivered to BlockedEventReceived for UI list updates
            Assert.Equal(3, receivedEvents.Count);
            Assert.Equal(@"C:\Apps\One.exe", receivedEvents[0].ExecutablePath);
            Assert.Equal(@"C:\Apps\One.exe", receivedEvents[1].ExecutablePath);
            Assert.Equal(@"C:\Apps\Two.exe", receivedEvents[2].ExecutablePath);

            // BlockedAppDetected deduplicated by 10-minute cooldown for One.exe, fires for Two.exe
            Assert.Equal(2, detectedNotifications.Count);
            Assert.Equal(@"C:\Apps\One.exe", detectedNotifications[0].ExecutablePath);
            Assert.Equal(@"C:\Apps\Two.exe", detectedNotifications[1].ExecutablePath);
        }

        // ====================================================================
        // 5. Source-Level Regression Tests: Zero Polling Loops Remain
        // ====================================================================

        [Fact]
        public void MainWindowAndDataGuard_RemovedAllFivePeriodicPollingLoops()
        {
            string root = GetRepoRoot();
            string mainWindowCs = RepoTestHelper.ReadAllMainWindowSources();
            string controllerCs = File.ReadAllText(Path.Combine(root, "IslandOS.AppCore", "DataGuardController.cs"));

            // 1. No 450 ms text-focus polling timer
            Assert.DoesNotContain("_textFocusTimer", mainWindowCs);
            Assert.DoesNotContain("TextFocusTimer_Tick", mainWindowCs);

            // 2. No 10 s idle maintenance polling timer (toast + RAM polling)
            Assert.DoesNotContain("_idleMaintenanceTimer", mainWindowCs);
            Assert.DoesNotContain("IdleMaintenanceTimer_Tick", mainWindowCs);

            // 3. No 40 ms AnimTimer input polling loop
            Assert.DoesNotContain("_animTimer", mainWindowCs);
            Assert.DoesNotContain("AnimTimer_Tick", mainWindowCs);

            // 4. No 2 s Data Guard blocked-event polling timer or loop
            Assert.DoesNotContain("_dataGuardBlockedPollTimer", mainWindowCs);
            Assert.DoesNotContain("RunBlockedEventPollLoopAsync", controllerCs);
            Assert.DoesNotContain("StartBlockedEventPolling", controllerCs);
            Assert.DoesNotContain("BlockedEventPollInterval", controllerCs);
        }

        [Fact]
        public void NativeEventSubscriptionsAndCleanups_AreWiredAcrossProductionFiles()
        {
            string root = GetRepoRoot();
            string mainWindowCs = RepoTestHelper.ReadAllMainWindowSources();
            string tinyAsrCs = File.ReadAllText(Path.Combine(root, "IslandOS.AppCore", "TinyAsrService.cs"));
            string sysMonitorsCs = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "SystemMonitors.cs"));
            string helperHostCs = File.ReadAllText(Path.Combine(root, "IslandOS.AppCore", "DataGuardHelperHost.cs"));
            string wfpEngineCs = File.ReadAllText(Path.Combine(root, "IslandOS.AppCore", "DataGuardWfpEngine.cs"));

            // UI Automation focus-change subscription on MTA worker thread
            Assert.Contains("IUIAutomationFocusChangedEventHandler", tinyAsrCs);
            Assert.Contains("AddFocusChangedEventHandler", tinyAsrCs);
            Assert.Contains("RemoveFocusChangedEventHandler", tinyAsrCs);
            Assert.Contains("ApartmentState.MTA", tinyAsrCs);
            Assert.Contains("TinyAsrPolicy.IsEditableUiaControl", tinyAsrCs);
            Assert.Contains("UIA_IsTextPatternAvailablePropertyId", tinyAsrCs);
            Assert.Contains("UIA_IsValuePatternAvailablePropertyId", tinyAsrCs);

            // UserNotificationListener.NotificationChanged subscription + cleanup
            Assert.Contains("NotificationChanged += OnSystemNotificationChanged", mainWindowCs);
            Assert.Contains("NotificationChanged -= OnSystemNotificationChanged", mainWindowCs);

            // Kernel LowMemoryResourceNotification monitor + cleanup
            Assert.Contains("CreateMemoryResourceNotification", sysMonitorsCs);
            Assert.Contains("LowMemoryResourceNotification", sysMonitorsCs);
            Assert.Contains("WaitForMultipleObjects", sysMonitorsCs);
            Assert.Contains("MemoryPressureMonitor", mainWindowCs);
            Assert.Contains("_memoryPressureMonitor", mainWindowCs);

            // Expanded-only foreground hook + raw input Escape registration + cleanup
            Assert.Contains("EVENT_SYSTEM_FOREGROUND", mainWindowCs);
            Assert.Contains("RegisterExpandedForegroundHook", mainWindowCs);
            Assert.Contains("UnregisterExpandedForegroundHook", mainWindowCs);
            Assert.Contains("RegisterExpandedEscapeRawInput", mainWindowCs);
            Assert.Contains("UnregisterExpandedEscapeRawInput", mainWindowCs);

            // Kernel-level Win32 SetWindowRgn enforces true cross-process click-through outside the active pill
            Assert.Contains("InputNonClientPointerSource.GetForWindowId", mainWindowCs);
            Assert.Contains("ClearRegionRects(NonClientRegionKind.Passthrough)", mainWindowCs);
            Assert.Contains("SetWindowRgn", mainWindowCs);
            Assert.Contains("CreateRectRgn", mainWindowCs);
            Assert.Contains("DeleteObject", mainWindowCs);
            Assert.DoesNotContain("RegisterMouseClickThroughRawInput", mainWindowCs);
            Assert.DoesNotContain("UnregisterMouseClickThroughRawInput", mainWindowCs);
            Assert.DoesNotContain("RIM_TYPEMOUSE", mainWindowCs);
            Assert.DoesNotContain("WS_EX_TRANSPARENT", mainWindowCs);
            Assert.DoesNotContain("SetCanvasClickThrough", mainWindowCs);
            Assert.DoesNotContain("UpdateCanvasClickThroughForCursor", mainWindowCs);

            // Data Guard push pipe from WFP engine -> helper host -> controller -> MainWindow
            Assert.Contains("BlockedEventRecorded", wfpEngineCs);
            Assert.Contains("BlockedEventRecorded", helperHostCs);
            Assert.Contains("GetEventPipeName", helperHostCs);
            Assert.Contains("Channel.CreateBounded", helperHostCs);
            Assert.Contains("BlockedEventReceived", mainWindowCs);
        }
    }
}
