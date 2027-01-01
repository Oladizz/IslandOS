using System;
using System.IO;
using IslandOS.UI;
using Xunit;

namespace IslandOS.Tests
{
    public sealed class IslandTopMostCoordinatorTests
    {
        [Fact]
        public void EnsureTopMost_CallsSetWindowPosWithHwndTopMostAndNoActivateFlags()
        {
            IntPtr capturedHwnd = IntPtr.Zero;
            IntPtr capturedInsertAfter = IntPtr.Zero;
            uint capturedFlags = 0;
            int callCount = 0;

            var coordinator = new IslandTopMostCoordinator(
                getWindowLong: (_, _) => 0,
                setWindowPos: (hwnd, insertAfter, x, y, cx, cy, flags) =>
                {
                    callCount++;
                    capturedHwnd = hwnd;
                    capturedInsertAfter = insertAfter;
                    capturedFlags = flags;
                    Assert.Equal(0, x);
                    Assert.Equal(0, y);
                    Assert.Equal(0, cx);
                    Assert.Equal(0, cy);
                    return true;
                });

            IntPtr windowHandle = new(0x1234);
            bool applied = coordinator.EnsureTopMost(windowHandle, isHidden: false, isDisposed: false, hasOpenPopups: false);

            Assert.True(applied);
            Assert.Equal(1, callCount);
            Assert.Equal(windowHandle, capturedHwnd);
            Assert.Equal(IslandTopMostCoordinator.HwndTopMost, capturedInsertAfter);
            Assert.Equal(IslandTopMostCoordinator.TopMostNoActivateFlags, capturedFlags);
            Assert.NotEqual(0u, capturedFlags & IslandTopMostCoordinator.SwpNoActivate);
            Assert.NotEqual(0u, capturedFlags & IslandTopMostCoordinator.SwpNoMove);
            Assert.NotEqual(0u, capturedFlags & IslandTopMostCoordinator.SwpNoSize);
            Assert.NotEqual(0u, capturedFlags & IslandTopMostCoordinator.SwpNoOwnerZOrder);
        }

        [Theory]
        [InlineData(true, false, false)]
        [InlineData(false, true, false)]
        [InlineData(false, false, true)]
        public void EnsureTopMost_SkipsWhenHiddenDisposedOrPopupOpen(bool isHidden, bool isDisposed, bool hasOpenPopups)
        {
            int callCount = 0;
            var coordinator = new IslandTopMostCoordinator(
                getWindowLong: (_, _) => 0,
                setWindowPos: (_, _, _, _, _, _, _) =>
                {
                    callCount++;
                    return true;
                });

            bool applied = coordinator.EnsureTopMost(new IntPtr(0x1234), isHidden, isDisposed, hasOpenPopups);

            Assert.False(applied);
            Assert.Equal(0, callCount);
            Assert.False(IslandTopMostCoordinator.ShouldAssertTopMost(isHidden, isDisposed, hasOpenPopups));
        }

        [Fact]
        public void EnsureTopMost_SkipsWhenHandleIsZero()
        {
            int callCount = 0;
            var coordinator = new IslandTopMostCoordinator(
                getWindowLong: (_, _) => 0,
                setWindowPos: (_, _, _, _, _, _, _) =>
                {
                    callCount++;
                    return true;
                });

            Assert.False(coordinator.EnsureTopMost(IntPtr.Zero, isHidden: false, isDisposed: false, hasOpenPopups: false));
            Assert.Equal(0, callCount);
        }

        [Fact]
        public void IsTopMostStyleMissing_DetectsClearedWsExTopMostBit()
        {
            int currentExStyle = 0x08000000; // WS_EX_NOACTIVATE without WS_EX_TOPMOST
            var coordinator = new IslandTopMostCoordinator(
                getWindowLong: (_, index) =>
                {
                    Assert.Equal(IslandTopMostCoordinator.GwlExStyle, index);
                    return currentExStyle;
                },
                setWindowPos: (_, _, _, _, _, _, _) => true);

            Assert.True(IslandTopMostCoordinator.HasLostTopMostStyle(currentExStyle));
            Assert.True(coordinator.IsTopMostStyleMissing(new IntPtr(0x42)));

            currentExStyle |= IslandTopMostCoordinator.WsExTopMost;
            Assert.False(IslandTopMostCoordinator.HasLostTopMostStyle(currentExStyle));
            Assert.False(coordinator.IsTopMostStyleMissing(new IntPtr(0x42)));
            Assert.False(coordinator.IsTopMostStyleMissing(IntPtr.Zero));
        }

        [Fact]
        public void EnsureTopMost_IncludesSwpFrameChangedWhenRequested()
        {
            uint capturedFlags = 0;
            var coordinator = new IslandTopMostCoordinator(
                getWindowLong: (_, _) => 0,
                setWindowPos: (_, _, _, _, _, _, flags) =>
                {
                    capturedFlags = flags;
                    return true;
                });

            bool applied = coordinator.EnsureTopMost(
                new IntPtr(0x1234),
                isHidden: false,
                isDisposed: false,
                hasOpenPopups: false,
                frameChanged: true);

            Assert.True(applied);
            Assert.Equal(IslandTopMostCoordinator.TopMostFrameChangedFlags, capturedFlags);
            Assert.NotEqual(0u, capturedFlags & IslandTopMostCoordinator.SwpFrameChanged);
            Assert.NotEqual(0u, capturedFlags & IslandTopMostCoordinator.SwpNoActivate);
        }

        [Fact]
        public void ApplyOverlayExStyle_SetsToolWindowWhenHiddenFromSwitchersAndPreservesTopMost()
        {
            int initialExStyle = IslandTopMostCoordinator.WsExAppWindow | 0x08000000;

            int hiddenExStyle = IslandTopMostCoordinator.ApplyOverlayExStyle(initialExStyle, showInSwitchers: false);
            Assert.NotEqual(0, hiddenExStyle & IslandTopMostCoordinator.WsExToolWindow);
            Assert.NotEqual(0, hiddenExStyle & IslandTopMostCoordinator.WsExTopMost);
            Assert.Equal(0, hiddenExStyle & IslandTopMostCoordinator.WsExAppWindow);
            Assert.NotEqual(0, hiddenExStyle & 0x08000000);

            int shownExStyle = IslandTopMostCoordinator.ApplyOverlayExStyle(hiddenExStyle, showInSwitchers: true);
            Assert.NotEqual(0, shownExStyle & IslandTopMostCoordinator.WsExAppWindow);
            Assert.NotEqual(0, shownExStyle & IslandTopMostCoordinator.WsExTopMost);
            Assert.Equal(0, shownExStyle & IslandTopMostCoordinator.WsExToolWindow);
        }

        [Fact]
        public void MainWindowCodeBehind_WiresAlwaysOnTopEnforcementAndRecovery()
        {
            string codeBehind = File.ReadAllText(Path.Combine(RepoTestHelper.GetRepoRoot(), "IslandOS.UI", "MainWindow.xaml.cs"));

            Assert.Contains("private readonly IslandTopMostCoordinator _topMostCoordinator = new IslandTopMostCoordinator();", codeBehind);
            Assert.Contains("_topMostCoordinator.EnsureTopMost(_hwnd, _isHidden, _hardwareMonitorsDisposed, HasOpenPopups(), frameChanged);", codeBehind);
            Assert.Contains("IslandTopMostCoordinator.ApplyOverlayExStyle(exStyle, showInSwitchers);", codeBehind);
            Assert.Contains("EnsureAlwaysOnTop(frameChanged: true);", codeBehind);
            Assert.Contains("RegisterTopMostForegroundHook();", codeBehind);
            Assert.Contains("UnregisterTopMostForegroundHook();", codeBehind);
            Assert.Contains("IslandTopMostCoordinator.WmWindowPosChanged", codeBehind);
            Assert.Contains("_topMostCoordinator.IsTopMostStyleMissing(_hwnd)", codeBehind);
        }

        [Fact]
        public void InteropFailures_LogExceptionsInsteadOfSwallowingSilently()
        {
            var logged = new System.Collections.Generic.List<(string Stage, Exception Ex)>();
            var coordinator = new IslandTopMostCoordinator(
                getWindowLong: (_, _) => throw new InvalidOperationException("getWindowLong boom"),
                setWindowPos: (_, _, _, _, _, _, _) => throw new InvalidOperationException("setWindowPos boom"),
                errorLogger: (stage, ex) => logged.Add((stage, ex)));

            Assert.False(coordinator.IsTopMostStyleMissing(new IntPtr(0x42)));
            Assert.False(coordinator.EnsureTopMost(new IntPtr(0x42), isHidden: false, isDisposed: false, hasOpenPopups: false));

            Assert.Contains(logged, entry => entry.Stage.Contains("IsTopMostStyleMissing") && entry.Ex.Message == "getWindowLong boom");
            Assert.Contains(logged, entry => entry.Stage.Contains("EnsureTopMost") && entry.Ex.Message == "setWindowPos boom");
        }
    }
}
