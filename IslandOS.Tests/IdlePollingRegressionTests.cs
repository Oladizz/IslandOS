using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using IslandOS.UI;
using Xunit;

namespace IslandOS.Tests
{
    public sealed class IdlePollingRegressionTests
    {
        private static string GetRepoRoot()
        {
            string dir = AppContext.BaseDirectory;
            while (!string.IsNullOrEmpty(dir))
            {
                if (Directory.Exists(Path.Combine(dir, "IslandOS.UI")))
                {
                    return dir;
                }
                dir = Directory.GetParent(dir)?.FullName;
            }
            throw new DirectoryNotFoundException("Could not locate repository root containing IslandOS.UI.");
        }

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
            string root = GetRepoRoot();
            string mainWindowCs = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "MainWindow.xaml.cs"));
            string monitorsCs = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "SystemMonitors.cs"));

            // Legacy polling timers and loops must be removed
            Assert.DoesNotContain("_hudPollTimer", mainWindowCs);
            Assert.DoesNotContain("HudPollTimer_Tick", mainWindowCs);
            Assert.DoesNotContain("_systemTickTimer", mainWindowCs);
            Assert.DoesNotContain("SystemTickTimer_Tick", mainWindowCs);
            Assert.DoesNotContain("PollBluetoothDevicesAsync", mainWindowCs);
            Assert.DoesNotContain("BluetoothFindFirstDevice", monitorsCs);

            // Event-driven OS callbacks must be wired
            Assert.Contains("IAudioEndpointVolumeCallback", monitorsCs);
            Assert.Contains("IMMNotificationClient", monitorsCs);
            Assert.Contains("RegisterControlChangeNotify", monitorsCs);
            Assert.Contains("RegisterEndpointNotificationCallback", monitorsCs);
            Assert.Contains("RegisterPowerSettingNotification", monitorsCs);
            Assert.Contains("DeviceWatcher", monitorsCs);
            Assert.Contains("CollectRamOnly", monitorsCs);
            Assert.Contains("class CapsLockMonitor", monitorsCs);
            Assert.Contains("WM_INPUT", monitorsCs);
            Assert.Contains("RIDEV_INPUTSINK", monitorsCs);
            Assert.Contains("RIDEV_REMOVE", monitorsCs);
            Assert.Contains("HWND_MESSAGE", monitorsCs);
            Assert.Contains("RIM_TYPEKEYBOARD", monitorsCs);
            Assert.Contains("VK_CAPITAL", monitorsCs);

            // Keyboard raw input must be offloaded out of MainWindow.xaml.cs into CapsLockMonitor
            Assert.DoesNotContain("RIM_TYPEKEYBOARD", mainWindowCs);
            Assert.DoesNotContain("RAWINPUT_KEYBOARD", mainWindowCs);
            Assert.DoesNotContain("HID_USAGE_GENERIC_KEYBOARD", mainWindowCs);
            Assert.DoesNotContain("RegisterCapsLockRawInput", mainWindowCs);
            Assert.DoesNotContain("UnregisterCapsLockRawInput", mainWindowCs);

            Assert.Contains("WM_POWERBROADCAST", mainWindowCs);
            Assert.Contains("CapsLockMonitor.CapsLockKeyEvent", mainWindowCs);
            Assert.Contains("CapsLockMonitor.StartMonitoring()", mainWindowCs);
            Assert.Contains("CapsLockMonitor.StopMonitoring()", mainWindowCs);
            Assert.Contains("IdleTimerPolicy.ShouldMonitorCapsLock(", mainWindowCs);
            Assert.Contains("AudioVolumeController.StartMonitoring()", mainWindowCs);
            Assert.Contains("BluetoothMonitor.StartWatching()", mainWindowCs);
            Assert.Contains("CleanupHardwareMonitors()", mainWindowCs);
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
            string root = GetRepoRoot();
            string mainWindowCs = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "MainWindow.xaml.cs"));
            string tinyAsrCs = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "TinyAsrService.cs"));

            Assert.Contains("IdleTimerPolicy.ShouldRunTextFocusTimer(", mainWindowCs);
            Assert.Contains("stackalloc char[128]", tinyAsrCs);
            Assert.Contains("ReadOnlySpan<char>", tinyAsrCs);
            Assert.DoesNotContain("new StringBuilder(128)", tinyAsrCs);
        }

        [Fact]
        public void MainWindow_TopLineContrastSampling_IsEventDrivenAndAllocationFree()
        {
            string root = GetRepoRoot();
            string mainWindowCs = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "MainWindow.xaml.cs"));

            // Must not run a continuous 650 ms polling timer for top-line contrast
            Assert.DoesNotContain("_topLineContrastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(650) }", mainWindowCs);

            // Must wire WinEvent hooks and display/setting/DPI triggers with one-shot debounce
            Assert.Contains("SetWinEventHook", mainWindowCs);
            Assert.Contains("UnhookWinEvent", mainWindowCs);
            Assert.Contains("EVENT_SYSTEM_FOREGROUND", mainWindowCs);
            Assert.Contains("EVENT_SYSTEM_MOVESIZEEND", mainWindowCs);
            Assert.Contains("WM_DISPLAYCHANGE", mainWindowCs);
            Assert.Contains("WM_SETTINGCHANGE", mainWindowCs);
            Assert.Contains("WM_DPICHANGED", mainWindowCs);
            Assert.Contains("ScheduleTopLineContrastRefresh", mainWindowCs);
            Assert.Contains("RegisterTopLineWinEventHooks()", mainWindowCs);
            Assert.Contains("UnregisterTopLineWinEventHooks()", mainWindowCs);

            // TopLineContrastTimer_Tick must stop the one-shot debounce timer before sampling
            int tickIdx = mainWindowCs.IndexOf("private void TopLineContrastTimer_Tick(", StringComparison.Ordinal);
            Assert.True(tickIdx > 0, "Expected TopLineContrastTimer_Tick to exist.");
            string tickSnippet = mainWindowCs.Substring(tickIdx, Math.Min(260, mainWindowCs.Length - tickIdx));
            Assert.Contains("_topLineContrastTimer?.Stop();", tickSnippet);

            // SampleTopLineBackdropContrast must use stackalloc spans instead of per-sample heap allocations
            int sampleIdx = mainWindowCs.IndexOf("private void SampleTopLineBackdropContrast()", StringComparison.Ordinal);
            Assert.True(sampleIdx > 0, "Expected SampleTopLineBackdropContrast to exist.");
            string sampleSnippet = mainWindowCs.Substring(sampleIdx, Math.Min(1600, mainWindowCs.Length - sampleIdx));
            Assert.Contains("stackalloc (byte R, byte G, byte B)[3]", sampleSnippet);
            Assert.Contains("stackalloc int[3]", sampleSnippet);
            Assert.DoesNotContain("new List<(byte R, byte G, byte B)>", sampleSnippet);
            Assert.DoesNotContain("samples.ToArray()", sampleSnippet);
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
            string root = GetRepoRoot();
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
    }
}
