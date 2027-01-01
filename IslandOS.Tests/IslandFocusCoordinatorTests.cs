using System;
using System.Collections.Generic;
using IslandOS.UI;
using Xunit;

namespace IslandOS.Tests
{
    public class IslandFocusCoordinatorTests
    {
        [Theory]
        [InlineData(IslandActivationSource.None, false)]
        [InlineData(IslandActivationSource.PointerHover, false)]
        [InlineData(IslandActivationSource.PointerClick, false)]
        [InlineData(IslandActivationSource.KeyboardHotkey, true)]
        [InlineData(IslandActivationSource.TextInput, true)]
        public void ShouldActivateWindowOnExpand_OnlyActivatesForKeyboardHotkeyAndTextInput(
            IslandActivationSource source,
            bool expected)
        {
            var coordinator = new IslandFocusCoordinator(
                getForegroundWindow: () => IntPtr.Zero,
                isWindow: _ => false,
                setForegroundWindow: _ => false);

            Assert.Equal(expected, coordinator.ShouldActivateWindowOnExpand(source));
        }

        [Fact]
        public void PromoteAndDemoteInputFocus_TogglesWsExNoActivate_AndRestoresPreviousWindow()
        {
            var externalHwnd = new IntPtr(0x1001);
            var islandHwnd = new IntPtr(0x2002);
            IntPtr currentForeground = externalHwnd;
            int exStyle = IslandFocusCoordinator.WsExNoActivate | 0x00000080; // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
            int frameChangeCalls = 0;
            var foregroundCalls = new List<IntPtr>();

            var coordinator = new IslandFocusCoordinator(
                getForegroundWindow: () => currentForeground,
                isWindow: hwnd => hwnd == externalHwnd || hwnd == islandHwnd,
                setForegroundWindow: hwnd =>
                {
                    foregroundCalls.Add(hwnd);
                    currentForeground = hwnd;
                    return true;
                },
                getWindowLong: (_, _) => exStyle,
                setWindowLong: (_, _, nextStyle) =>
                {
                    exStyle = nextStyle;
                    return exStyle;
                },
                applyFrameChange: _ =>
                {
                    frameChangeCalls++;
                    return true;
                });

            Assert.True(coordinator.IsNonActivatingMode);
            Assert.False(coordinator.ShouldAllowMouseActivation());
            Assert.NotEqual(0, coordinator.ApplyNoActivateFlag(0x00000080) & IslandFocusCoordinator.WsExNoActivate);

            // Promote on text input click -> clears WS_EX_NOACTIVATE and activates island
            Assert.True(coordinator.PromoteInputFocus(islandHwnd, IslandActivationSource.TextInput));
            Assert.True(coordinator.IsInputFocusPromoted);
            Assert.True(coordinator.ShouldAllowMouseActivation());
            Assert.Equal(0, exStyle & IslandFocusCoordinator.WsExNoActivate);
            Assert.Equal(0, coordinator.ApplyNoActivateFlag(exStyle) & IslandFocusCoordinator.WsExNoActivate);
            Assert.Equal(externalHwnd, coordinator.PreviousForegroundHwnd);
            Assert.Equal(islandHwnd, currentForeground);
            Assert.Equal(1, frameChangeCalls);

            // Demote with restore -> re-applies WS_EX_NOACTIVATE and restores external window
            Assert.True(coordinator.DemoteInputFocus(islandHwnd, restorePreviousFocus: true));
            Assert.True(coordinator.IsNonActivatingMode);
            Assert.False(coordinator.ShouldAllowMouseActivation());
            Assert.NotEqual(0, exStyle & IslandFocusCoordinator.WsExNoActivate);
            Assert.Equal(externalHwnd, currentForeground);
            Assert.Equal(IntPtr.Zero, coordinator.PreviousForegroundHwnd);
            Assert.Equal(IslandActivationSource.None, coordinator.ActivationSource);
            Assert.Equal(2, frameChangeCalls);
            Assert.Equal(new[] { islandHwnd, externalHwnd }, foregroundCalls);
        }

        [Fact]
        public void PromoteInputFocus_IgnoresPointerClickAndPointerHover()
        {
            var externalHwnd = new IntPtr(0x1001);
            var islandHwnd = new IntPtr(0x2002);
            int exStyle = IslandFocusCoordinator.WsExNoActivate;
            bool activated = false;

            var coordinator = new IslandFocusCoordinator(
                getForegroundWindow: () => externalHwnd,
                isWindow: _ => true,
                setForegroundWindow: _ =>
                {
                    activated = true;
                    return true;
                },
                getWindowLong: (_, _) => exStyle,
                setWindowLong: (_, _, s) => exStyle = s);

            Assert.False(coordinator.PromoteInputFocus(islandHwnd, IslandActivationSource.PointerClick));
            Assert.False(coordinator.PromoteInputFocus(islandHwnd, IslandActivationSource.PointerHover));
            Assert.False(coordinator.IsInputFocusPromoted);
            Assert.False(activated);
            Assert.NotEqual(0, exStyle & IslandFocusCoordinator.WsExNoActivate);
        }

        [Fact]
        public void ShouldRestoreFocusOnCollapse_ReturnsFalseOnOutsideClick_EvenWhenIslandIsForeground()
        {
            var externalHwnd = new IntPtr(0x1001);
            var islandHwnd = new IntPtr(0x2002);
            IntPtr currentForeground = externalHwnd;

            var coordinator = new IslandFocusCoordinator(
                getForegroundWindow: () => currentForeground,
                isWindow: _ => true,
                setForegroundWindow: hwnd =>
                {
                    currentForeground = hwnd;
                    return true;
                });

            coordinator.PromoteInputFocus(islandHwnd, IslandActivationSource.TextInput);
            Assert.True(coordinator.IsIslandForeground(islandHwnd));

            // Outside click must NEVER restore PreviousForegroundHwnd so the click lands on the newly clicked app
            Assert.False(coordinator.ShouldRestoreFocusOnCollapse(
                islandHwnd,
                explicitRestoreRequest: false,
                collapsedByOutsideClick: true));
            Assert.False(coordinator.ShouldRestoreFocusOnCollapse(
                islandHwnd,
                explicitRestoreRequest: true,
                collapsedByOutsideClick: true));
        }

        [Fact]
        public void ShouldRestoreFocusOnCollapse_ReturnsTrueForCloseButtonAutoCollapseAndRecording_WhenIslandIsForegroundOrPromoted()
        {
            var externalHwnd = new IntPtr(0x1001);
            var islandHwnd = new IntPtr(0x2002);
            IntPtr currentForeground = externalHwnd;

            var coordinator = new IslandFocusCoordinator(
                getForegroundWindow: () => currentForeground,
                isWindow: _ => true,
                setForegroundWindow: hwnd =>
                {
                    currentForeground = hwnd;
                    return true;
                });

            // Non-activating hover/click expand while external app stays foreground: no restore needed
            coordinator.BeginExpansion(IslandActivationSource.PointerClick, islandHwnd);
            Assert.False(coordinator.ShouldRestoreFocusOnCollapse(islandHwnd, explicitRestoreRequest: false));

            // Once promoted (or if IslandOS holds foreground), close button / auto-collapse / recording start must restore
            coordinator.PromoteInputFocus(islandHwnd, IslandActivationSource.TextInput);
            Assert.True(coordinator.ShouldRestoreFocusOnCollapse(islandHwnd, explicitRestoreRequest: false));
        }

        [Fact]
        public void DemoteInputFocus_WithoutRestore_RestoresWsExNoActivate_WithoutStealingFocusFromClickedApp()
        {
            var priorAppHwnd = new IntPtr(0x1001);
            var newlyClickedAppHwnd = new IntPtr(0x3003);
            var islandHwnd = new IntPtr(0x2002);
            IntPtr currentForeground = priorAppHwnd;
            int exStyle = IslandFocusCoordinator.WsExNoActivate;
            var setForegroundCalls = new List<IntPtr>();

            var coordinator = new IslandFocusCoordinator(
                getForegroundWindow: () => currentForeground,
                isWindow: _ => true,
                setForegroundWindow: hwnd =>
                {
                    setForegroundCalls.Add(hwnd);
                    currentForeground = hwnd;
                    return true;
                },
                getWindowLong: (_, _) => exStyle,
                setWindowLong: (_, _, s) => exStyle = s);

            coordinator.PromoteInputFocus(islandHwnd, IslandActivationSource.TextInput);
            Assert.Equal(0, exStyle & IslandFocusCoordinator.WsExNoActivate);

            // Simulate user clicking directly on another external app
            currentForeground = newlyClickedAppHwnd;
            bool restored = coordinator.DemoteInputFocus(islandHwnd, restorePreviousFocus: false);

            Assert.False(restored);
            Assert.NotEqual(0, exStyle & IslandFocusCoordinator.WsExNoActivate);
            Assert.Equal(newlyClickedAppHwnd, currentForeground);
            Assert.Single(setForegroundCalls); // Only the initial PromoteInputFocus call
            Assert.Equal(IntPtr.Zero, coordinator.PreviousForegroundHwnd);
        }

        [Theory]
        [InlineData(false, false, false)]
        [InlineData(true, false, true)]
        [InlineData(false, true, true)]
        [InlineData(true, true, true)]
        public void ShouldYieldEscapeToInlineInput_YieldsWhenPopupOrInlineTextInputIsFocused(
            bool hasOpenPopups,
            bool isInlineTextInputFocused,
            bool expected)
        {
            var coordinator = new IslandFocusCoordinator(
                getForegroundWindow: () => IntPtr.Zero,
                isWindow: _ => false,
                setForegroundWindow: _ => false);

            Assert.Equal(expected, coordinator.ShouldYieldEscapeToInlineInput(hasOpenPopups, isInlineTextInputFocused));
        }

        [Fact]
        public void ShouldDemoteFocusOnTextInputLostFocus_OnlyDemotesForTextInputPromotion()
        {
            var externalHwnd = new IntPtr(0x1001);
            var islandHwnd = new IntPtr(0x2002);

            var coordinator = new IslandFocusCoordinator(
                getForegroundWindow: () => externalHwnd,
                isWindow: _ => true,
                setForegroundWindow: _ => true);

            // Not promoted -> never demote
            Assert.False(coordinator.ShouldDemoteFocusOnTextInputLostFocus(
                isEditableTextInputFocused: false,
                hasOpenPopups: false,
                suppressDemote: false));

            // Promoted via KeyboardHotkey -> keep keyboard navigation active when leaving a TextBox
            coordinator.PromoteInputFocus(islandHwnd, IslandActivationSource.KeyboardHotkey);
            Assert.False(coordinator.ShouldDemoteFocusOnTextInputLostFocus(
                isEditableTextInputFocused: false,
                hasOpenPopups: false,
                suppressDemote: false));

            // Demote, then promote via TextInput click
            coordinator.DemoteInputFocus(islandHwnd, restorePreviousFocus: false);
            coordinator.PromoteInputFocus(islandHwnd, IslandActivationSource.TextInput);

            // Still inside another editable TextBox -> stay promoted
            Assert.False(coordinator.ShouldDemoteFocusOnTextInputLostFocus(
                isEditableTextInputFocused: true,
                hasOpenPopups: false,
                suppressDemote: false));

            // Popup open -> stay promoted
            Assert.False(coordinator.ShouldDemoteFocusOnTextInputLostFocus(
                isEditableTextInputFocused: false,
                hasOpenPopups: true,
                suppressDemote: false));

            // Suppressed (first Escape closing inline input) -> stay promoted for second Escape
            Assert.False(coordinator.ShouldDemoteFocusOnTextInputLostFocus(
                isEditableTextInputFocused: false,
                hasOpenPopups: false,
                suppressDemote: true));

            // Focus left editable TextBox normally -> demote back to WS_EX_NOACTIVATE
            Assert.True(coordinator.ShouldDemoteFocusOnTextInputLostFocus(
                isEditableTextInputFocused: false,
                hasOpenPopups: false,
                suppressDemote: false));
        }

        [Fact]
        public void ShouldSkipCursorOutsideAutoCollapse_EnforcesWcag22HoverAndKeyboardRules()
        {
            var islandHwnd = new IntPtr(0x2002);
            var coordinator = new IslandFocusCoordinator(
                getForegroundWindow: () => IntPtr.Zero,
                isWindow: _ => false,
                setForegroundWindow: _ => false);

            // Pointer hover with expandOnClick=false and no focus inside -> allows auto-collapse
            coordinator.BeginExpansion(IslandActivationSource.PointerHover, islandHwnd);
            Assert.False(coordinator.ShouldSkipCursorOutsideAutoCollapse(
                expandOnClick: false,
                isIslandForeground: false,
                hasFocusInsideRoot: false));

            // Click-to-expand mode -> skips cursor-outside auto-collapse
            Assert.True(coordinator.ShouldSkipCursorOutsideAutoCollapse(
                expandOnClick: true,
                isIslandForeground: false,
                hasFocusInsideRoot: false));

            // Foreground with focus inside RootLayout -> skips auto-collapse (WCAG 2.2 SC 1.4.13)
            Assert.True(coordinator.ShouldSkipCursorOutsideAutoCollapse(
                expandOnClick: false,
                isIslandForeground: true,
                hasFocusInsideRoot: true));

            // Keyboard hotkey activation -> always skips cursor-outside auto-collapse
            coordinator.BeginExpansion(IslandActivationSource.KeyboardHotkey, islandHwnd);
            Assert.True(coordinator.ShouldSkipCursorOutsideAutoCollapse(
                expandOnClick: false,
                isIslandForeground: false,
                hasFocusInsideRoot: false));
        }

        [Theory]
        [InlineData(false, true, false, true)]
        [InlineData(true, false, false, true)]
        [InlineData(true, true, true, true)]
        [InlineData(true, true, false, false)]
        public void ShouldIgnoreHoverTabSwitch_ProtectsKeyboardTopNavNavigation(
            bool switchTabsOnHover,
            bool isExpanded,
            bool isKeyboardNavigatingTopNav,
            bool expectedIgnore)
        {
            var coordinator = new IslandFocusCoordinator(
                getForegroundWindow: () => IntPtr.Zero,
                isWindow: _ => false,
                setForegroundWindow: _ => false);

            Assert.Equal(expectedIgnore, coordinator.ShouldIgnoreHoverTabSwitch(
                switchTabsOnHover,
                isExpanded,
                isKeyboardNavigatingTopNav));
        }

        [Theory]
        [InlineData(false, false, false)]
        [InlineData(true, false, true)]
        [InlineData(false, true, true)]
        [InlineData(true, true, true)]
        public void ShouldPauseNotificationAutoHide_PausesWhenHoveredOrFocused(
            bool isHovered,
            bool isFocused,
            bool expectedPause)
        {
            var coordinator = new IslandFocusCoordinator(
                getForegroundWindow: () => IntPtr.Zero,
                isWindow: _ => false,
                setForegroundWindow: _ => false);

            Assert.Equal(expectedPause, coordinator.ShouldPauseNotificationAutoHide(isHovered, isFocused));
        }

        [Fact]
        public void TryActivateIslandWindow_FallsBackToAttachThreadInputAndDetaches_WhenDirectSetForegroundFails()
        {
            var externalHwnd = new IntPtr(0x1001);
            var islandHwnd = new IntPtr(0x2002);
            IntPtr currentForeground = externalHwnd;
            int setForegroundAttempts = 0;
            int bringToTopCalls = 0;
            var attachCalls = new List<(uint FgThread, uint CurThread, bool Attach)>();

            var coordinator = new IslandFocusCoordinator(
                getForegroundWindow: () => currentForeground,
                isWindow: _ => true,
                setForegroundWindow: hwnd =>
                {
                    setForegroundAttempts++;
                    // First attempt blocked by Windows foreground lock; second succeeds while attached.
                    if (setForegroundAttempts == 1)
                    {
                        return false;
                    }
                    currentForeground = hwnd;
                    return true;
                },
                getWindowLong: (_, _) => IslandFocusCoordinator.WsExNoActivate,
                setWindowLong: (_, _, style) => style,
                applyFrameChange: _ => true,
                getWindowThreadId: hwnd => hwnd == externalHwnd ? 111u : 222u,
                getCurrentThreadId: () => 222u,
                attachThreadInput: (fgTid, curTid, attach) =>
                {
                    attachCalls.Add((fgTid, curTid, attach));
                    return true;
                },
                bringWindowToTop: hwnd =>
                {
                    if (hwnd == islandHwnd) bringToTopCalls++;
                    return true;
                });

            bool activated = coordinator.PromoteInputFocus(islandHwnd, IslandActivationSource.TextInput);

            Assert.True(activated);
            Assert.Equal(islandHwnd, currentForeground);
            Assert.Equal(2, setForegroundAttempts);
            Assert.Equal(1, bringToTopCalls);
            Assert.Equal(new[] { (111u, 222u, true), (111u, 222u, false) }, attachCalls);
        }

        [Fact]
        public void TryActivateIslandWindow_DetachesThreadInputEvenWhenRetryFails()
        {
            var externalHwnd = new IntPtr(0x1001);
            var islandHwnd = new IntPtr(0x2002);
            var attachCalls = new List<bool>();

            var coordinator = new IslandFocusCoordinator(
                getForegroundWindow: () => externalHwnd,
                isWindow: _ => true,
                setForegroundWindow: _ => false,
                getWindowLong: (_, _) => IslandFocusCoordinator.WsExNoActivate,
                setWindowLong: (_, _, style) => style,
                applyFrameChange: _ => true,
                getWindowThreadId: _ => 500u,
                getCurrentThreadId: () => 600u,
                attachThreadInput: (_, _, attach) =>
                {
                    attachCalls.Add(attach);
                    return true;
                },
                bringWindowToTop: _ => true);

            bool activated = coordinator.TryActivateIslandWindow(islandHwnd);

            Assert.False(activated);
            Assert.Equal(new[] { true, false }, attachCalls);
        }

        [Fact]
        public void InteropFailures_LogExceptionsInsteadOfSwallowingSilently()
        {
            var logged = new List<(string Stage, Exception Ex)>();
            var islandHwnd = new IntPtr(0x2002);
            var externalHwnd = new IntPtr(0x1001);
            bool throwForeground = true;

            var coordinator = new IslandFocusCoordinator(
                getForegroundWindow: () => throwForeground ? throw new InvalidOperationException("fg boom") : externalHwnd,
                isWindow: _ => throw new InvalidOperationException("isWindow boom"),
                setForegroundWindow: _ => throw new InvalidOperationException("setFg boom"),
                getWindowLong: (_, _) => throw new InvalidOperationException("getStyle boom"),
                setWindowLong: (_, _, s) => s,
                applyFrameChange: _ => true,
                errorLogger: (stage, ex) => logged.Add((stage, ex)));

            coordinator.CapturePreviousForegroundWindow(islandHwnd);
            Assert.False(coordinator.IsIslandForeground(islandHwnd));
            Assert.False(coordinator.TryActivateIslandWindow(islandHwnd));
            coordinator.ApplyNonActivatingStyle(islandHwnd);

            throwForeground = false;
            coordinator.CapturePreviousForegroundWindow(islandHwnd);
            Assert.False(coordinator.TryRestorePreviousForegroundWindow(islandHwnd, restorePreviousFocus: true));

            Assert.Contains(logged, entry => entry.Stage.Contains("CapturePreviousForegroundWindow") && entry.Ex.Message == "fg boom");
            Assert.Contains(logged, entry => entry.Stage.Contains("IsIslandForeground") && entry.Ex.Message == "fg boom");
            Assert.Contains(logged, entry => entry.Stage.Contains("TryActivateIslandWindow") && entry.Ex.Message == "setFg boom");
            Assert.Contains(logged, entry => entry.Stage.Contains("SetNoActivateStyle") && entry.Ex.Message == "getStyle boom");
            Assert.Contains(logged, entry => entry.Stage.Contains("TryRestorePreviousForegroundWindow") && entry.Ex.Message == "isWindow boom");
        }

        [Fact]
        public void ShouldCollapseOnForegroundLoss_SuppressesCollapseDuringAndRightAfterSelfDemote()
        {
            var priorExternalHwnd = new IntPtr(0x1001);
            var otherExternalHwnd = new IntPtr(0x3003);
            var islandHwnd = new IntPtr(0x2002);
            IntPtr currentForeground = priorExternalHwnd;
            long nowTick = 10_000;
            bool? collapseDuringSyncDeactivate = null;

            IslandFocusCoordinator coordinator = null!;
            coordinator = new IslandFocusCoordinator(
                getForegroundWindow: () => currentForeground,
                isWindow: _ => true,
                setForegroundWindow: hwnd =>
                {
                    currentForeground = hwnd;
                    if (hwnd == priorExternalHwnd)
                    {
                        // Simulate synchronous WM_ACTIVATE(WA_INACTIVE) fired inside SetForegroundWindow
                        collapseDuringSyncDeactivate = coordinator.ShouldCollapseOnForegroundLoss(
                            isExpanded: true,
                            isDragging: false,
                            hasOpenPopups: false,
                            lastExpandTick: 5_000,
                            nowTick: nowTick,
                            newForegroundHwnd: currentForeground,
                            isNewForegroundSameProcess: false);
                    }
                    return true;
                },
                getWindowLong: (_, _) => 0,
                setWindowLong: (_, _, s) => s,
                getTickCount: () => nowTick);

            coordinator.PromoteInputFocus(islandHwnd, IslandActivationSource.TextInput);
            Assert.True(coordinator.DemoteInputFocus(islandHwnd, restorePreviousFocus: true));

            // Synchronous deactivation inside DemoteInputFocus must NOT collapse
            Assert.False(collapseDuringSyncDeactivate);

            // Asynchronous EVENT_SYSTEM_FOREGROUND for the restored prior HWND within grace window must NOT collapse
            nowTick += 60;
            Assert.False(coordinator.ShouldCollapseOnForegroundLoss(
                isExpanded: true,
                isDragging: false,
                hasOpenPopups: false,
                lastExpandTick: 5_000,
                nowTick: nowTick,
                newForegroundHwnd: priorExternalHwnd,
                isNewForegroundSameProcess: false));

            // Clicking a DIFFERENT external window even within the grace window MUST collapse
            Assert.True(coordinator.ShouldCollapseOnForegroundLoss(
                isExpanded: true,
                isDragging: false,
                hasOpenPopups: false,
                lastExpandTick: 5_000,
                nowTick: nowTick,
                newForegroundHwnd: otherExternalHwnd,
                isNewForegroundSameProcess: false));

            // After grace window expires, activating even the prior external window MUST collapse
            nowTick += 400;
            Assert.True(coordinator.ShouldCollapseOnForegroundLoss(
                isExpanded: true,
                isDragging: false,
                hasOpenPopups: false,
                lastExpandTick: 5_000,
                nowTick: nowTick,
                newForegroundHwnd: priorExternalHwnd,
                isNewForegroundSameProcess: false));
        }

        [Fact]
        public void ShouldCollapseOnForegroundLoss_SuppressesCollapseForSameProcessPopupOrOpenPopup()
        {
            var popupHwnd = new IntPtr(0x4004);
            var externalHwnd = new IntPtr(0x1001);
            var coordinator = new IslandFocusCoordinator(
                getForegroundWindow: () => popupHwnd,
                isWindow: _ => true,
                setForegroundWindow: _ => true);

            // Same-process popup HWND (e.g. WinUI 3 MenuFlyout) must NOT collapse
            Assert.False(coordinator.ShouldCollapseOnForegroundLoss(
                isExpanded: true,
                isDragging: false,
                hasOpenPopups: false,
                lastExpandTick: 1_000,
                nowTick: 5_000,
                newForegroundHwnd: popupHwnd,
                isNewForegroundSameProcess: true));

            // Open popup / popup override active must NOT collapse
            Assert.False(coordinator.ShouldCollapseOnForegroundLoss(
                isExpanded: true,
                isDragging: false,
                hasOpenPopups: true,
                lastExpandTick: 1_000,
                nowTick: 5_000,
                newForegroundHwnd: externalHwnd,
                isNewForegroundSameProcess: false));

            // Real external window click with no open popups MUST collapse
            Assert.True(coordinator.ShouldCollapseOnForegroundLoss(
                isExpanded: true,
                isDragging: false,
                hasOpenPopups: false,
                lastExpandTick: 1_000,
                nowTick: 5_000,
                newForegroundHwnd: externalHwnd,
                isNewForegroundSameProcess: false));
        }
    }
}
