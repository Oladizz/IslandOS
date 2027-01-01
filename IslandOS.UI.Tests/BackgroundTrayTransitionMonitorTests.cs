using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using IslandOS.UI;
using Xunit;

namespace IslandOS.UI.Tests
{
    public sealed class BackgroundTrayTransitionMonitorTests
    {
        private sealed class FakeWindowState
        {
            public int ProcessId { get; set; }
            public bool IsVisible { get; set; } = true;
            public bool IsCloaked { get; set; }
            public bool IsEligible { get; set; } = true;
            public IntPtr RootHwnd { get; set; }
        }

        private sealed class FakeProcessState
        {
            public string ExecutablePath { get; set; } = string.Empty;
            public string ExecutableName { get; set; } = string.Empty;
            public string DisplayName { get; set; } = string.Empty;
            public bool IsStillActive { get; set; } = true;
            public bool HasVisibleOrCloakedWindow { get; set; }
            public BackgroundTrayEndTaskOutcome EndOutcome { get; set; } = BackgroundTrayEndTaskOutcome.StoppedGracefully;
        }

        private sealed class FakeBackgroundTrayPlatform : IBackgroundTrayPlatform
        {
            private long _nextHookId = 100;
            public List<(uint EventMin, uint EventMax, IntPtr Handle)> RegisteredHooks { get; } = new();
            public List<IntPtr> UnhookedHandles { get; } = new();
            public Dictionary<IntPtr, FakeWindowState> Windows { get; } = new();
            public Dictionary<int, FakeProcessState> Processes { get; } = new();
            public IntPtr CurrentForeground { get; set; }
            public int QueryCallCount { get; private set; }
            public int EndProcessCallCount { get; private set; }

            public IntPtr SetWinEventHook(uint eventMin, uint eventMax, BackgroundTrayWinEventDelegate callback)
            {
                IntPtr handle = new IntPtr(Interlocked.Increment(ref _nextHookId));
                RegisteredHooks.Add((eventMin, eventMax, handle));
                return handle;
            }

            public bool UnhookWinEvent(IntPtr hookHandle)
            {
                UnhookedHandles.Add(hookHandle);
                return true;
            }

            public IntPtr GetForegroundWindow() => CurrentForeground;

            public IntPtr GetRootWindow(IntPtr hwnd)
            {
                QueryCallCount++;
                if (Windows.TryGetValue(hwnd, out var state) && state.RootHwnd != IntPtr.Zero)
                {
                    return state.RootHwnd;
                }
                return hwnd;
            }

            public bool IsWindowVisible(IntPtr hwnd)
            {
                QueryCallCount++;
                return Windows.TryGetValue(hwnd, out var state) && state.IsVisible;
            }

            public bool IsWindowCloaked(IntPtr hwnd)
            {
                QueryCallCount++;
                return Windows.TryGetValue(hwnd, out var state) && state.IsCloaked;
            }

            public bool IsEligibleTopLevelWindow(IntPtr hwnd)
            {
                QueryCallCount++;
                return Windows.TryGetValue(hwnd, out var state) && state.IsEligible && state.IsVisible && !state.IsCloaked;
            }

            public bool TryGetWindowProcessId(IntPtr hwnd, out int processId)
            {
                QueryCallCount++;
                if (Windows.TryGetValue(hwnd, out var state))
                {
                    processId = state.ProcessId;
                    return true;
                }
                processId = 0;
                return false;
            }

            public bool TryGetProcessExecutableInfo(
                int processId,
                out string executablePath,
                out string executableName,
                out string displayName)
            {
                QueryCallCount++;
                if (Processes.TryGetValue(processId, out var proc))
                {
                    executablePath = proc.ExecutablePath;
                    executableName = proc.ExecutableName;
                    displayName = proc.DisplayName;
                    return true;
                }
                executablePath = string.Empty;
                executableName = string.Empty;
                displayName = string.Empty;
                return false;
            }

            public bool IsProcessStillActive(int processId, string expectedExecutableName)
            {
                QueryCallCount++;
                return Processes.TryGetValue(processId, out var proc) &&
                       proc.IsStillActive &&
                       (string.IsNullOrEmpty(expectedExecutableName) ||
                        string.Equals(
                            BackgroundTrayTransitionMonitor.NormalizeExecutableKey(proc.ExecutableName),
                            BackgroundTrayTransitionMonitor.NormalizeExecutableKey(expectedExecutableName),
                            StringComparison.OrdinalIgnoreCase));
            }

            public bool HasAnyVisibleOrCloakedTopLevelWindow(int processId)
            {
                QueryCallCount++;
                return Processes.TryGetValue(processId, out var proc) && proc.HasVisibleOrCloakedWindow;
            }

            public BackgroundTrayEndTaskOutcome EndProcess(int processId, string expectedExecutableName, int gracefulWaitMs)
            {
                EndProcessCallCount++;
                return Processes.TryGetValue(processId, out var proc)
                    ? proc.EndOutcome
                    : BackgroundTrayEndTaskOutcome.AlreadyExited;
            }
        }

        private sealed class FakeDelayScheduler
        {
            private readonly List<(int DelayMs, CancellationToken Ct, TaskCompletionSource<bool> Tcs)> _pending = new();

            public int PendingCount
            {
                get { lock (_pending) { return _pending.Count; } }
            }

            public int LastRequestedDelayMs { get; private set; }

            public Task DelayAsync(int ms, CancellationToken ct)
            {
                LastRequestedDelayMs = ms;
                var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                if (ct.IsCancellationRequested)
                {
                    tcs.TrySetCanceled(ct);
                    return tcs.Task;
                }

                ct.Register(() => tcs.TrySetCanceled(ct));
                lock (_pending)
                {
                    _pending.Add((ms, ct, tcs));
                }
                return tcs.Task;
            }

            public void CompleteAll()
            {
                List<(int DelayMs, CancellationToken Ct, TaskCompletionSource<bool> Tcs)> snapshot;
                lock (_pending)
                {
                    snapshot = new List<(int, CancellationToken, TaskCompletionSource<bool>)>(_pending);
                    _pending.Clear();
                }

                foreach (var item in snapshot)
                {
                    if (!item.Ct.IsCancellationRequested)
                    {
                        item.Tcs.TrySetResult(true);
                    }
                }
            }
        }

        private static string LocateUiFile(string fileName)
        {
            string dir = AppContext.BaseDirectory;
            while (!string.IsNullOrEmpty(dir))
            {
                string candidate = Path.Combine(dir, "IslandOS.UI", fileName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
                dir = Path.GetDirectoryName(dir);
            }

            throw new FileNotFoundException($"Could not locate IslandOS.UI/{fileName}.");
        }

        [Fact]
        public async Task TrackedApp_HidesLastWindowAndStaysAlive_TriggersCueAfter700msGracePeriod()
        {
            var platform = new FakeBackgroundTrayPlatform();
            var scheduler = new FakeDelayScheduler();
            long nowMs = 10_000;

            IntPtr discordHwnd = new IntPtr(0x1001);
            platform.Windows[discordHwnd] = new FakeWindowState { ProcessId = 4200, IsVisible = true };
            platform.Processes[4200] = new FakeProcessState
            {
                ExecutablePath = @"C:\Users\Alex\AppData\Local\Discord\Discord.exe",
                ExecutableName = "Discord.exe",
                DisplayName = "Discord",
                IsStillActive = true,
                HasVisibleOrCloakedWindow = false
            };

            var detected = new TaskCompletionSource<BackgroundTrayTransitionEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var monitor = new BackgroundTrayTransitionMonitor(
                platform,
                clockMs: () => nowMs,
                delayAsync: scheduler.DelayAsync,
                gracePeriodMs: BackgroundTrayTransitionMonitor.DefaultGracePeriodMs,
                currentProcessId: 9999);
            monitor.BackgroundTrayTransitionDetected += (_, e) => detected.TrySetResult(e);

            monitor.Start();
            monitor.HandleWinEventForTesting(
                BackgroundTrayTransitionMonitor.EVENT_SYSTEM_FOREGROUND,
                discordHwnd,
                BackgroundTrayTransitionMonitor.OBJID_WINDOW,
                BackgroundTrayTransitionMonitor.CHILDID_SELF);

            Assert.Equal(1, monitor.TrackedWindowCount);

            platform.Windows[discordHwnd].IsVisible = false;
            monitor.HandleWinEventForTesting(
                BackgroundTrayTransitionMonitor.EVENT_OBJECT_HIDE,
                discordHwnd,
                BackgroundTrayTransitionMonitor.OBJID_WINDOW,
                BackgroundTrayTransitionMonitor.CHILDID_SELF);

            Assert.Equal(BackgroundTrayTransitionMonitor.DefaultGracePeriodMs, scheduler.LastRequestedDelayMs);
            Assert.False(detected.Task.IsCompleted);

            scheduler.CompleteAll();
            BackgroundTrayTransitionEventArgs args = await detected.Task.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Equal(4200, args.ProcessId);
            Assert.Equal("discord.exe", args.ExecutableName);
            Assert.Equal("Discord", args.DisplayName);
            Assert.Equal("Discord running in background", args.CueText);
        }

        [Fact]
        public async Task TrackedApp_ExitsWithinGracePeriod_ProducesNoCue()
        {
            var platform = new FakeBackgroundTrayPlatform();
            var scheduler = new FakeDelayScheduler();

            IntPtr appHwnd = new IntPtr(0x1002);
            platform.Windows[appHwnd] = new FakeWindowState { ProcessId = 4300, IsVisible = true };
            platform.Processes[4300] = new FakeProcessState
            {
                ExecutablePath = @"C:\Program Files\Notepad++\notepad++.exe",
                ExecutableName = "notepad++.exe",
                DisplayName = "Notepad++",
                IsStillActive = true,
                HasVisibleOrCloakedWindow = false
            };

            int eventCount = 0;
            using var monitor = new BackgroundTrayTransitionMonitor(
                platform,
                delayAsync: scheduler.DelayAsync,
                currentProcessId: 9999);
            monitor.BackgroundTrayTransitionDetected += (_, _) => Interlocked.Increment(ref eventCount);

            monitor.Start();
            monitor.HandleWinEventForTesting(BackgroundTrayTransitionMonitor.EVENT_SYSTEM_FOREGROUND, appHwnd, 0, 0);

            // Window closes and process exits before the 700ms grace period finishes.
            monitor.HandleWinEventForTesting(BackgroundTrayTransitionMonitor.EVENT_OBJECT_DESTROY, appHwnd, 0, 0);
            platform.Processes[4300].IsStillActive = false;

            scheduler.CompleteAll();
            await Task.Delay(50);

            Assert.Equal(0, Volatile.Read(ref eventCount));
        }

        [Fact]
        public async Task TrackedApp_WithRemainingVisibleOrMinimizedWindow_ProducesNoCue()
        {
            var platform = new FakeBackgroundTrayPlatform();
            var scheduler = new FakeDelayScheduler();

            IntPtr hwnd = new IntPtr(0x1003);
            platform.Windows[hwnd] = new FakeWindowState { ProcessId = 4400, IsVisible = true };
            platform.Processes[4400] = new FakeProcessState
            {
                ExecutablePath = @"C:\Apps\Steam\steam.exe",
                ExecutableName = "steam.exe",
                DisplayName = "Steam",
                IsStillActive = true,
                HasVisibleOrCloakedWindow = true // Another top-level or minimized window still exists
            };

            int eventCount = 0;
            using var monitor = new BackgroundTrayTransitionMonitor(
                platform,
                delayAsync: scheduler.DelayAsync,
                currentProcessId: 9999);
            monitor.BackgroundTrayTransitionDetected += (_, _) => Interlocked.Increment(ref eventCount);

            monitor.Start();
            monitor.HandleWinEventForTesting(BackgroundTrayTransitionMonitor.EVENT_SYSTEM_FOREGROUND, hwnd, 0, 0);
            monitor.HandleWinEventForTesting(BackgroundTrayTransitionMonitor.EVENT_OBJECT_HIDE, hwnd, 0, 0);

            scheduler.CompleteAll();
            await Task.Delay(50);

            Assert.Equal(0, Volatile.Read(ref eventCount));
        }

        [Fact]
        public void CloakedWindow_VirtualDesktopSwitch_IsIgnoredAndProducesNoCue()
        {
            var platform = new FakeBackgroundTrayPlatform();
            var scheduler = new FakeDelayScheduler();

            IntPtr hwnd = new IntPtr(0x1004);
            platform.Windows[hwnd] = new FakeWindowState { ProcessId = 4500, IsVisible = true, IsCloaked = false };
            platform.Processes[4500] = new FakeProcessState
            {
                ExecutablePath = @"C:\Apps\Slack\slack.exe",
                ExecutableName = "slack.exe",
                DisplayName = "Slack",
                IsStillActive = true,
                HasVisibleOrCloakedWindow = false
            };

            using var monitor = new BackgroundTrayTransitionMonitor(
                platform,
                delayAsync: scheduler.DelayAsync,
                currentProcessId: 9999);

            monitor.Start();
            monitor.HandleWinEventForTesting(BackgroundTrayTransitionMonitor.EVENT_SYSTEM_FOREGROUND, hwnd, 0, 0);
            Assert.Equal(1, monitor.TrackedWindowCount);

            // Virtual desktop switch cloaks the window via DWMWA_CLOAKED.
            platform.Windows[hwnd].IsCloaked = true;
            monitor.HandleWinEventForTesting(BackgroundTrayTransitionMonitor.EVENT_OBJECT_HIDE, hwnd, 0, 0);

            Assert.Equal(0, scheduler.PendingCount);
            Assert.Equal(0, monitor.PendingVerificationCount);
        }

        [Fact]
        public void FastPathFiltering_RejectsChildObjectsAndUntrackedHandlesWithoutPlatformQueries()
        {
            var platform = new FakeBackgroundTrayPlatform();
            var scheduler = new FakeDelayScheduler();

            using var monitor = new BackgroundTrayTransitionMonitor(
                platform,
                delayAsync: scheduler.DelayAsync,
                currentProcessId: 9999);
            monitor.Start();

            int queriesAfterStart = platform.QueryCallCount;

            // Non-OBJID_WINDOW or non-CHILDID_SELF or IntPtr.Zero
            monitor.HandleWinEventForTesting(BackgroundTrayTransitionMonitor.EVENT_OBJECT_HIDE, new IntPtr(0x9001), idObject: -4, idChild: 0);
            monitor.HandleWinEventForTesting(BackgroundTrayTransitionMonitor.EVENT_OBJECT_HIDE, new IntPtr(0x9001), idObject: 0, idChild: 1);
            monitor.HandleWinEventForTesting(BackgroundTrayTransitionMonitor.EVENT_OBJECT_DESTROY, IntPtr.Zero, idObject: 0, idChild: 0);

            // Untracked top-level window handle
            monitor.HandleWinEventForTesting(BackgroundTrayTransitionMonitor.EVENT_OBJECT_HIDE, new IntPtr(0x9002), idObject: 0, idChild: 0);
            monitor.HandleWinEventForTesting(BackgroundTrayTransitionMonitor.EVENT_OBJECT_DESTROY, new IntPtr(0x9003), idObject: 0, idChild: 0);

            Assert.Equal(queriesAfterStart, platform.QueryCallCount);
            Assert.Equal(0, scheduler.PendingCount);
        }

        [Fact]
        public void TrackedWindowTable_IsStrictlyBoundedAndEvictsOldestEntry()
        {
            var platform = new FakeBackgroundTrayPlatform();
            using var monitor = new BackgroundTrayTransitionMonitor(
                platform,
                maxTrackedWindows: 3,
                currentProcessId: 9999);
            monitor.Start();

            for (int i = 1; i <= 5; i++)
            {
                IntPtr hwnd = new IntPtr(0x2000 + i);
                int pid = 5000 + i;
                platform.Windows[hwnd] = new FakeWindowState { ProcessId = pid, IsVisible = true };
                platform.Processes[pid] = new FakeProcessState
                {
                    ExecutablePath = $@"C:\Apps\App{i}\App{i}.exe",
                    ExecutableName = $"App{i}.exe",
                    DisplayName = $"App{i}"
                };

                monitor.HandleWinEventForTesting(BackgroundTrayTransitionMonitor.EVENT_SYSTEM_FOREGROUND, hwnd, 0, 0);
            }

            Assert.Equal(3, monitor.TrackedWindowCount);
        }

        [Theory]
        [InlineData(4, "System", "", true)]
        [InlineData(9999, "Discord.exe", @"C:\Apps\Discord.exe", true)] // Current process (IslandOS)
        [InlineData(5100, "IslandOS.exe", @"C:\Program Files\IslandOS\IslandOS.exe", true)]
        [InlineData(5101, "explorer.exe", @"C:\Windows\explorer.exe", true)]
        [InlineData(5102, "ShellExperienceHost.exe", @"C:\Windows\SystemApps\ShellExperienceHost\ShellExperienceHost.exe", true)]
        [InlineData(5103, "StartMenuExperienceHost.exe", @"C:\Windows\SystemApps\StartMenu\StartMenuExperienceHost.exe", true)]
        [InlineData(5104, "SearchHost.exe", @"C:\Windows\SystemApps\Search\SearchHost.exe", true)]
        [InlineData(5105, "CustomOverlay.exe", @"C:\Windows\SystemApps\CustomOverlay\CustomOverlay.exe", true)]
        [InlineData(5106, "Discord.exe", @"C:\Users\Alex\AppData\Local\Discord\Discord.exe", false)]
        [InlineData(5107, "Spotify.exe", @"C:\Users\Alex\AppData\Roaming\Spotify\Spotify.exe", false)]
        public void IsExcludedProcess_FiltersShellHostsIslandOsAndSystemProcesses(
            int pid,
            string exeName,
            string exePath,
            bool expectedExcluded)
        {
            Assert.Equal(
                expectedExcluded,
                BackgroundTrayTransitionMonitor.IsExcludedProcess(pid, exeName, exePath, currentProcessId: 9999));
        }

        [Fact]
        public void MutedApp_IsSuppressedAndPersistsInPersistedSettingsJson()
        {
            var platform = new FakeBackgroundTrayPlatform();
            var scheduler = new FakeDelayScheduler();

            IntPtr hwnd = new IntPtr(0x3001);
            platform.Windows[hwnd] = new FakeWindowState { ProcessId = 6100, IsVisible = true };
            platform.Processes[6100] = new FakeProcessState
            {
                ExecutablePath = @"C:\Apps\Spotify\Spotify.exe",
                ExecutableName = "Spotify.exe",
                DisplayName = "Spotify",
                IsStillActive = true,
                HasVisibleOrCloakedWindow = false
            };

            using var monitor = new BackgroundTrayTransitionMonitor(
                platform,
                delayAsync: scheduler.DelayAsync,
                currentProcessId: 9999);
            monitor.Start();
            monitor.MuteApp(@"C:\Apps\Spotify\Spotify.exe");
            Assert.True(monitor.IsAppMuted("spotify.exe"));

            monitor.HandleWinEventForTesting(BackgroundTrayTransitionMonitor.EVENT_SYSTEM_FOREGROUND, hwnd, 0, 0);
            monitor.HandleWinEventForTesting(BackgroundTrayTransitionMonitor.EVENT_OBJECT_HIDE, hwnd, 0, 0);
            Assert.Equal(0, scheduler.PendingCount);

            // Verify source-generated PersistedSettings JSON round-trip.
            var settings = new PersistedSettings
            {
                MutedBackgroundTrayApps = new List<string> { "spotify.exe", "discord.exe" }
            };
            string json = JsonSerializer.Serialize(settings, IslandOSJsonContext.Default.PersistedSettings);
            PersistedSettings restored = JsonSerializer.Deserialize(json, IslandOSJsonContext.Default.PersistedSettings);

            Assert.NotNull(restored);
            Assert.Equal(new[] { "spotify.exe", "discord.exe" }, restored.MutedBackgroundTrayApps);
        }

        [Fact]
        public void InternalAlertPolicy_ShouldShowBackgroundTrayCue_RespectsGatingRules()
        {
            Assert.True(InternalAlertPolicy.ShouldShowBackgroundTrayCue(
                internalAlertsEnabled: true,
                isExpanded: false,
                isRecordingActive: false,
                isVoiceListeningActive: false,
                isAppMuted: false));

            Assert.False(InternalAlertPolicy.ShouldShowBackgroundTrayCue(false, false, false, false, false));
            Assert.False(InternalAlertPolicy.ShouldShowBackgroundTrayCue(true, true, false, false, false));
            Assert.False(InternalAlertPolicy.ShouldShowBackgroundTrayCue(true, false, true, false, false));
            Assert.False(InternalAlertPolicy.ShouldShowBackgroundTrayCue(true, false, false, true, false));
            Assert.False(InternalAlertPolicy.ShouldShowBackgroundTrayCue(true, false, false, false, true));
        }

        [Fact]
        public void EphemeralCueCoordinator_BackgroundTrayCue_DoesNotPreemptHigherPriorityAlerts()
        {
            long nowMs = 1000;
            var coordinator = new EphemeralCueCoordinator(
                timer: null,
                clockMs: () => nowMs,
                notificationStateProvider: () => UserNotificationState.AcceptsNotifications);

            // Higher-priority NotificationBanner is active.
            coordinator.Submit(new EphemeralCueRequest(
                EphemeralCueKind.NotificationBanner,
                EphemeralCuePriority.NotificationBanner,
                "notif:high",
                4200,
                Payload: "High"));

            // BackgroundTrayCue has lower priority and queues behind it instead of preempting.
            EphemeralCueSubmissionResult result = coordinator.Submit(new EphemeralCueRequest(
                EphemeralCueKind.NotificationBanner,
                EphemeralCuePriority.BackgroundTrayCue,
                "bgtray:discord.exe",
                5500,
                Payload: "Discord running in background"));

            Assert.Equal(EphemeralCueSubmissionResult.Queued, result);
            Assert.Equal("High", coordinator.ActiveCue.Payload);

            // Once dismissed, BackgroundTrayCue promotes cleanly.
            coordinator.DismissActive(promoteNext: true);
            Assert.Equal("Discord running in background", coordinator.ActiveCue.Payload);
        }

        [Fact]
        public async Task TryEndBackgroundProcessAsync_RefusesSystemProcessAndReportsAccessDenied()
        {
            var platform = new FakeBackgroundTrayPlatform();
            platform.Processes[7001] = new FakeProcessState
            {
                ExecutableName = "ElevatedApp.exe",
                EndOutcome = BackgroundTrayEndTaskOutcome.AccessDenied
            };
            platform.Processes[7002] = new FakeProcessState
            {
                ExecutableName = "Discord.exe",
                EndOutcome = BackgroundTrayEndTaskOutcome.StoppedGracefully
            };

            using var monitor = new BackgroundTrayTransitionMonitor(platform, currentProcessId: 9999);

            // System/shell process is rejected before calling platform EndProcess.
            Assert.Equal(
                BackgroundTrayEndTaskOutcome.ExcludedOrSystemProcess,
                await monitor.TryEndBackgroundProcessAsync(500, "explorer.exe"));
            Assert.Equal(
                BackgroundTrayEndTaskOutcome.ExcludedOrSystemProcess,
                await monitor.TryEndBackgroundProcessAsync(9999, "IslandOS.exe"));
            Assert.Equal(0, platform.EndProcessCallCount);

            // Elevated app returns AccessDenied cleanly.
            Assert.Equal(
                BackgroundTrayEndTaskOutcome.AccessDenied,
                await monitor.TryEndBackgroundProcessAsync(7001, "ElevatedApp.exe"));

            // User-owned app stops cleanly.
            Assert.Equal(
                BackgroundTrayEndTaskOutcome.StoppedGracefully,
                await monitor.TryEndBackgroundProcessAsync(7002, "Discord.exe"));
        }

        [Fact]
        public void StopAndDispose_UnhookAllRegisteredWinEventHandlesCleanly()
        {
            var platform = new FakeBackgroundTrayPlatform();
            var monitor = new BackgroundTrayTransitionMonitor(platform, currentProcessId: 9999);

            monitor.Start();
            Assert.True(monitor.IsRunning);
            Assert.Equal(3, platform.RegisteredHooks.Count);
            Assert.Contains(platform.RegisteredHooks, h => h.EventMin == BackgroundTrayTransitionMonitor.EVENT_SYSTEM_FOREGROUND);
            Assert.Contains(platform.RegisteredHooks, h => h.EventMin == BackgroundTrayTransitionMonitor.EVENT_OBJECT_HIDE);
            Assert.Contains(platform.RegisteredHooks, h => h.EventMin == BackgroundTrayTransitionMonitor.EVENT_OBJECT_DESTROY);

            monitor.Dispose();
            Assert.False(monitor.IsRunning);
            Assert.Equal(
                platform.RegisteredHooks.Select(h => h.Handle).OrderBy(h => h.ToInt64()),
                platform.UnhookedHandles.OrderBy(h => h.ToInt64()));

            // Repeated Dispose is idempotent and does not double-unhook.
            monitor.Dispose();
            Assert.Equal(3, platform.UnhookedHandles.Count);
        }

        [Fact]
        public void SourceContracts_VerifyWinEventHooksDwmCloakedAndCleanTeardown()
        {
            string monitorSource = File.ReadAllText(LocateUiFile("BackgroundTrayTransitionMonitor.cs"));
            Assert.Contains("EVENT_OBJECT_HIDE", monitorSource);
            Assert.Contains("EVENT_OBJECT_DESTROY", monitorSource);
            Assert.Contains("SetWinEventHook(", monitorSource);
            Assert.Contains("UnhookWinEvent(", monitorSource);
            Assert.Contains("DWMWA_CLOAKED", monitorSource);
            Assert.Contains("DwmGetWindowAttribute(", monitorSource);
            Assert.Contains("PROCESS_QUERY_LIMITED_INFORMATION", monitorSource);
            Assert.Contains("GetExitCodeProcess(", monitorSource);
            Assert.Contains("STILL_ACTIVE", monitorSource);
            Assert.DoesNotContain("Shell_TrayWnd\");", monitorSource); // Never scrapes Shell_TrayWnd via FindWindow

            // Every DllImport must specify DefaultDllImportSearchPaths(DllImportSearchPath.System32) for CA5392.
            int dllImportCount = Regex.Matches(monitorSource, @"\[DllImport\(").Count;
            int searchPathCount = Regex.Matches(monitorSource, @"\[DefaultDllImportSearchPaths\(DllImportSearchPath\.System32\)\]").Count;
            Assert.True(dllImportCount > 0);
            Assert.Equal(dllImportCount, searchPathCount);

            // MainWindow disposes BackgroundTrayTransitionMonitor alongside UnregisterTopLineWinEventHooks.
            string mainWindowSource = File.ReadAllText(LocateUiFile("MainWindow.xaml.cs"));
            Assert.Contains("UnregisterTopLineWinEventHooks();\n            DisposeBackgroundTrayMonitor();", mainWindowSource.Replace("\r\n", "\n"));
        }
    }
}
