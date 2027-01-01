using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using IslandOS.UI;
using Xunit;

namespace IslandOS.Tests
{
    public sealed class DesktopUtilityControllerTests
    {
        private sealed class FakeOneShotTimer : IDisposable
        {
            public TimeSpan DueTime { get; }
            public Action Callback { get; }
            public bool IsDisposed { get; private set; }

            public FakeOneShotTimer(TimeSpan dueTime, Action callback)
            {
                DueTime = dueTime;
                Callback = callback;
            }

            public void Fire()
            {
                if (!IsDisposed)
                {
                    Callback();
                }
            }

            public void Dispose()
            {
                IsDisposed = true;
            }
        }

        private sealed class FakeWin32Harness
        {
            public sealed record SetWindowPosCall(IntPtr Hwnd, IntPtr InsertAfter, uint Flags);

            public HashSet<IntPtr> ValidWindows { get; } = new HashSet<IntPtr>();
            public Dictionary<IntPtr, int> ExStyles { get; } = new Dictionary<IntPtr, int>();
            public Dictionary<IntPtr, string> ClassNames { get; } = new Dictionary<IntPtr, string>();
            public Dictionary<IntPtr, string> Titles { get; } = new Dictionary<IntPtr, string>();
            public Dictionary<IntPtr, int> FailingSetWindowPosErrors { get; } = new Dictionary<IntPtr, int>();

            public List<SetWindowPosCall> SetWindowPosCalls { get; } = new List<SetWindowPosCall>();
            public List<uint> ExecutionStateCalls { get; } = new List<uint>();
            public List<FakeOneShotTimer> CreatedTimers { get; } = new List<FakeOneShotTimer>();
            public DateTimeOffset UtcNow { get; set; } = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
            public uint ExecutionStateReturnValue { get; set; } = DesktopUtilityController.EsContinuous;

            public void AddWindow(IntPtr hwnd, string title, string className = "Chrome_WidgetWin_1", bool topmost = false)
            {
                ValidWindows.Add(hwnd);
                Titles[hwnd] = title;
                ClassNames[hwnd] = className;
                ExStyles[hwnd] = topmost ? DesktopUtilityController.WsExTopmost : 0;
            }

            public DesktopUtilityController CreateController()
            {
                return new DesktopUtilityController(
                    isWindow: hwnd => ValidWindows.Contains(hwnd),
                    getWindowLong: (hwnd, idx) =>
                        idx == DesktopUtilityController.GwlExStyle && ExStyles.TryGetValue(hwnd, out int style)
                            ? style
                            : 0,
                    setWindowPos: (IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags, out int err) =>
                    {
                        SetWindowPosCalls.Add(new SetWindowPosCall(hwnd, insertAfter, flags));
                        if (FailingSetWindowPosErrors.TryGetValue(hwnd, out int errorCode))
                        {
                            err = errorCode;
                            return false;
                        }

                        if (insertAfter == DesktopUtilityController.HwndTopmost)
                        {
                            ExStyles[hwnd] = ExStyles.GetValueOrDefault(hwnd) | DesktopUtilityController.WsExTopmost;
                        }
                        else if (insertAfter == DesktopUtilityController.HwndNoTopmost)
                        {
                            ExStyles[hwnd] = ExStyles.GetValueOrDefault(hwnd) & ~DesktopUtilityController.WsExTopmost;
                        }

                        err = 0;
                        return true;
                    },
                    getClassName: hwnd => ClassNames.TryGetValue(hwnd, out string cls) ? cls : string.Empty,
                    getWindowText: hwnd => Titles.TryGetValue(hwnd, out string title) ? title : string.Empty,
                    setThreadExecutionState: flags =>
                    {
                        ExecutionStateCalls.Add(flags);
                        return ExecutionStateReturnValue;
                    },
                    utcNow: () => UtcNow,
                    createOneShotTimer: (due, cb) =>
                    {
                        var timer = new FakeOneShotTimer(due, cb);
                        CreatedTimers.Add(timer);
                        return timer;
                    });
            }
        }

        [Fact]
        public void TogglePinWindow_PinsAndUnpinsExternalWindowAndReassertsIslandTopmost()
        {
            var harness = new FakeWin32Harness();
            IntPtr islandHwnd = new IntPtr(0x1000);
            IntPtr browserHwnd = new IntPtr(0x2000);
            harness.AddWindow(islandHwnd, "IslandOS", "WinUIDesktopWin32WindowClass", topmost: true);
            harness.AddWindow(browserHwnd, "Mozilla Firefox");

            using var controller = harness.CreateController();

            // Pin browser window
            var pinResult = controller.TogglePinWindow(browserHwnd, islandHwnd);
            Assert.True(pinResult.Success);
            Assert.True(pinResult.IsPinned);
            Assert.Equal("Mozilla Firefox", pinResult.WindowTitle);
            Assert.True(controller.IsWindowPinned(browserHwnd));
            Assert.Equal(1, controller.PinnedWindowCount);

            // Verify SetWindowPos called for browser HWND_TOPMOST followed immediately by island HWND_TOPMOST
            Assert.Equal(2, harness.SetWindowPosCalls.Count);
            Assert.Equal(browserHwnd, harness.SetWindowPosCalls[0].Hwnd);
            Assert.Equal(DesktopUtilityController.HwndTopmost, harness.SetWindowPosCalls[0].InsertAfter);
            Assert.Equal(DesktopUtilityController.PinWindowPosFlags, harness.SetWindowPosCalls[0].Flags);

            Assert.Equal(islandHwnd, harness.SetWindowPosCalls[1].Hwnd);
            Assert.Equal(DesktopUtilityController.HwndTopmost, harness.SetWindowPosCalls[1].InsertAfter);
            Assert.Equal(DesktopUtilityController.PinWindowPosFlags, harness.SetWindowPosCalls[1].Flags);

            // Toggle again -> Unpins browser window
            var unpinResult = controller.TogglePinWindow(browserHwnd, islandHwnd);
            Assert.True(unpinResult.Success);
            Assert.False(unpinResult.IsPinned);
            Assert.False(controller.IsWindowPinned(browserHwnd));
            Assert.Equal(0, controller.PinnedWindowCount);

            Assert.Equal(3, harness.SetWindowPosCalls.Count);
            Assert.Equal(browserHwnd, harness.SetWindowPosCalls[2].Hwnd);
            Assert.Equal(DesktopUtilityController.HwndNoTopmost, harness.SetWindowPosCalls[2].InsertAfter);
        }

        [Theory]
        [InlineData("Progman")]
        [InlineData("WorkerW")]
        [InlineData("Shell_TrayWnd")]
        [InlineData("Shell_SecondaryTrayWnd")]
        public void TogglePinWindow_RejectsShellAndTaskbarWindows(string shellClass)
        {
            var harness = new FakeWin32Harness();
            IntPtr islandHwnd = new IntPtr(0x1000);
            IntPtr shellHwnd = new IntPtr(0x3000);
            harness.AddWindow(islandHwnd, "IslandOS");
            harness.AddWindow(shellHwnd, "Shell", shellClass);

            using var controller = harness.CreateController();

            var result = controller.TogglePinWindow(shellHwnd, islandHwnd);

            Assert.False(result.Success);
            Assert.Contains("desktop or taskbar", result.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(harness.SetWindowPosCalls);
            Assert.Equal(0, controller.PinnedWindowCount);
        }

        [Fact]
        public void TogglePinWindow_RejectsZeroInvalidAndSelfHandles()
        {
            var harness = new FakeWin32Harness();
            IntPtr islandHwnd = new IntPtr(0x1000);
            IntPtr closedHwnd = new IntPtr(0x4000);
            harness.AddWindow(islandHwnd, "IslandOS");

            using var controller = harness.CreateController();

            var zeroResult = controller.TogglePinWindow(IntPtr.Zero, islandHwnd);
            Assert.False(zeroResult.Success);

            var selfResult = controller.TogglePinWindow(islandHwnd, islandHwnd);
            Assert.False(selfResult.Success);

            var closedResult = controller.TogglePinWindow(closedHwnd, islandHwnd);
            Assert.False(closedResult.Success);
            Assert.Contains("no longer open", closedResult.Message, StringComparison.OrdinalIgnoreCase);

            Assert.Empty(harness.SetWindowPosCalls);
        }

        [Fact]
        public void TogglePinWindow_HandlesUipiElevatedWindowFailureGracefully()
        {
            var harness = new FakeWin32Harness();
            IntPtr islandHwnd = new IntPtr(0x1000);
            IntPtr adminHwnd = new IntPtr(0x5000);
            harness.AddWindow(islandHwnd, "IslandOS");
            harness.AddWindow(adminHwnd, "Administrator: Command Prompt");
            harness.FailingSetWindowPosErrors[adminHwnd] = DesktopUtilityController.ErrorAccessDenied;

            using var controller = harness.CreateController();

            var result = controller.TogglePinWindow(adminHwnd, islandHwnd);

            Assert.False(result.Success);
            Assert.True(result.IsElevationError);
            Assert.Equal(DesktopUtilityController.ErrorAccessDenied, result.Win32Error);
            Assert.Contains("elevated", result.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, controller.PinnedWindowCount);
            Assert.False(controller.IsWindowPinned(adminHwnd));
        }

        [Fact]
        public void PruneClosedWindows_RemovesClosedHandlesAutomatically()
        {
            var harness = new FakeWin32Harness();
            IntPtr islandHwnd = new IntPtr(0x1000);
            IntPtr appHwnd = new IntPtr(0x6000);
            harness.AddWindow(islandHwnd, "IslandOS");
            harness.AddWindow(appHwnd, "Notepad");

            using var controller = harness.CreateController();
            Assert.True(controller.SetWindowPinned(appHwnd, true, islandHwnd).Success);
            Assert.Equal(1, controller.PinnedWindowCount);

            // Simulate user closing Notepad externally
            harness.ValidWindows.Remove(appHwnd);

            int pruned = controller.PruneClosedWindows();
            Assert.Equal(1, pruned);
            Assert.Equal(0, controller.PinnedWindowCount);
            Assert.Empty(controller.GetPinnedWindows());
        }

        [Fact]
        public void KeepAwake_TimedPresetSetsExecutionStateAndResetsOnTimerExpiry()
        {
            var harness = new FakeWin32Harness();
            using var controller = harness.CreateController();
            bool expiredRaised = false;
            controller.KeepAwakeExpired += () => expiredRaised = true;

            var enableResult = controller.EnableKeepAwakePreset(KeepAwakePreset.Hours1);

            Assert.True(enableResult.Success);
            Assert.True(controller.IsKeepAwakeActive);
            Assert.Equal(KeepAwakePreset.Hours1, controller.CurrentKeepAwakePreset);
            Assert.Single(harness.ExecutionStateCalls);
            Assert.Equal(DesktopUtilityController.EsKeepAwakeFlags, harness.ExecutionStateCalls[0]);

            Assert.Single(harness.CreatedTimers);
            Assert.Equal(TimeSpan.FromHours(1), harness.CreatedTimers[0].DueTime);

            var snap = controller.GetKeepAwakeSnapshot();
            Assert.True(snap.IsActive);
            Assert.Equal("1h", snap.BadgeText);

            // Advance 15 minutes -> 45m left
            harness.UtcNow = harness.UtcNow.AddMinutes(15);
            snap = controller.GetKeepAwakeSnapshot();
            Assert.Equal("45m", snap.BadgeText);

            // Fire countdown timer
            harness.CreatedTimers[0].Fire();

            Assert.True(expiredRaised);
            Assert.False(controller.IsKeepAwakeActive);
            Assert.Equal(KeepAwakePreset.Off, controller.CurrentKeepAwakePreset);
            Assert.Equal(2, harness.ExecutionStateCalls.Count);
            Assert.Equal(DesktopUtilityController.EsContinuous, harness.ExecutionStateCalls[1]);
        }

        [Fact]
        public void KeepAwake_IndefiniteModeAndShutdownResetExecutionStateAndUnpinWindows()
        {
            var harness = new FakeWin32Harness();
            IntPtr islandHwnd = new IntPtr(0x1000);
            IntPtr editorHwnd = new IntPtr(0x7000);
            harness.AddWindow(islandHwnd, "IslandOS");
            harness.AddWindow(editorHwnd, "VS Code");

            var controller = harness.CreateController();
            Assert.True(controller.SetWindowPinned(editorHwnd, true, islandHwnd).Success);
            Assert.True(controller.EnableKeepAwakePreset(KeepAwakePreset.Indefinite).Success);
            Assert.True(controller.IsKeepAwakeActive);
            Assert.Empty(harness.CreatedTimers);
            Assert.Equal("Awake", controller.GetKeepAwakeSnapshot().BadgeText);

            // Simulate application exit
            controller.Shutdown(unpinTrackedWindows: true);

            Assert.False(controller.IsKeepAwakeActive);
            Assert.Equal(0, controller.PinnedWindowCount);
            Assert.Equal(DesktopUtilityController.EsContinuous, harness.ExecutionStateCalls.Last());

            // Verify editor window was unpinned on shutdown
            Assert.Contains(harness.SetWindowPosCalls, c =>
                c.Hwnd == editorHwnd && c.InsertAfter == DesktopUtilityController.HwndNoTopmost);

            // Shutdown is idempotent
            int callCount = harness.ExecutionStateCalls.Count;
            controller.Dispose();
            Assert.Equal(callCount, harness.ExecutionStateCalls.Count);
        }

        [Theory]
        [InlineData("pin this window", VoiceIntentKind.ActiveWindowAction, "pin", null, true)]
        [InlineData("Hey Lola, pin this", VoiceIntentKind.ActiveWindowAction, "pin", null, true)]
        [InlineData("unpin this window", VoiceIntentKind.ActiveWindowAction, "unpin", null, false)]
        [InlineData("unpin all windows", VoiceIntentKind.ActiveWindowAction, "unpin_all", null, false)]
        [InlineData("keep awake", VoiceIntentKind.KeepAwakeControl, "on", null, true)]
        [InlineData("keep awake for 30 minutes", VoiceIntentKind.KeepAwakeControl, "on", 30, true)]
        [InlineData("keep pc awake for 1 hour", VoiceIntentKind.KeepAwakeControl, "on", 60, true)]
        [InlineData("stay awake for 2 hours", VoiceIntentKind.KeepAwakeControl, "on", 120, true)]
        [InlineData("keep awake off", VoiceIntentKind.KeepAwakeControl, "off", null, false)]
        [InlineData("allow sleep", VoiceIntentKind.KeepAwakeControl, "off", null, false)]
        public void VoiceIntentParser_ParsesPinAndKeepAwakeCommands(
            string input,
            VoiceIntentKind expectedKind,
            string expectedTarget,
            int? expectedMinutes,
            bool expectedBool)
        {
            var intent = VoiceIntentParser.Parse(input);
            Assert.True(intent.IsMatched);
            Assert.Equal(expectedKind, intent.Kind);
            Assert.Equal(expectedTarget, intent.Target);
            Assert.Equal(expectedMinutes, intent.NumericValue);
            Assert.Equal(expectedBool, intent.BoolValue);
        }

        [Fact]
        public void DesktopUtilityController_UsesSystem32DllImportSearchPathsForAllWin32Imports()
        {
            string source = System.IO.File.ReadAllText(RepoTestHelper.GetRepoPath("IslandOS.AppCore", "DesktopUtilityController.cs"));

            int dllImportCount = Regex.Matches(source, @"\[DllImport\(").Count;
            int searchPathCount = Regex.Matches(source, @"DefaultDllImportSearchPaths\(DllImportSearchPath\.System32\)").Count;

            Assert.True(dllImportCount >= 6, $"Expected at least 6 Win32 DllImport declarations, found {dllImportCount}.");
            Assert.Equal(dllImportCount, searchPathCount);
        }

        [Fact]
        public void MainWindowXaml_ContainsDesktopUtilityControlsAndPreservesQuickActions()
        {
            XDocument doc = RepoTestHelper.LoadXml("IslandOS.UI", "MainWindow.xaml");

            RepoTestHelper.RequireByXName(doc, "CollapsedKeepAwakeIndicator", "Button");
            RepoTestHelper.RequireByXName(doc, "CollapsedKeepAwakeText", "TextBlock");
            RepoTestHelper.RequireByXName(doc, "SysPinWindowBtn", "ToggleButton");
            RepoTestHelper.RequireByXName(doc, "SysKeepAwakeBtn", "ToggleButton");
            RepoTestHelper.RequireByXName(doc, "SysAwakePresetIndefBtn", "Button");
            RepoTestHelper.RequireByXName(doc, "SysAwakePreset30mBtn", "Button");
            RepoTestHelper.RequireByXName(doc, "SysAwakePreset1hBtn", "Button");
            RepoTestHelper.RequireByXName(doc, "SysAwakePreset2hBtn", "Button");
            RepoTestHelper.RequireByXName(doc, "SysUtilityStatusText", "TextBlock");

            // Ensure existing four quick system action buttons remain present
            var quickActionClicks = doc.Descendants()
                .Select(e => RepoTestHelper.GetAttributeValue(e, "Click"))
                .Where(v => !string.IsNullOrEmpty(v) && v.StartsWith("QuickAction_", StringComparison.Ordinal))
                .ToList();

            Assert.Contains("QuickAction_TaskMgr_Click", quickActionClicks);
            Assert.Contains("QuickAction_Sound_Click", quickActionClicks);
            Assert.Contains("QuickAction_Bluetooth_Click", quickActionClicks);
            Assert.Contains("QuickAction_Network_Click", quickActionClicks);
        }
    }
}
