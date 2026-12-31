using System;
using System.Collections.Generic;
using IslandOS.UI;
using Xunit;

namespace IslandOS.UI.Tests
{
    public class IslandFocusCoordinatorTests
    {
        [Fact]
        public void ShouldShowInTaskSwitcher_ReturnsTrue_WhenRecordingIsActiveUnderDefaultSettings()
        {
            var coordinator = new IslandFocusCoordinator(
                getForegroundWindow: () => IntPtr.Zero,
                isWindow: _ => false,
                setForegroundWindow: _ => false);

            Assert.True(coordinator.ShouldShowInTaskSwitcher(
                isExpanded: false,
                alwaysShowInAltTab: false,
                isRecordingActive: true));
        }

        [Fact]
        public void ShouldShowInTaskSwitcher_ReturnsFalse_WhenIdleCollapsedUnderDefaultSettings()
        {
            var coordinator = new IslandFocusCoordinator(
                getForegroundWindow: () => IntPtr.Zero,
                isWindow: _ => false,
                setForegroundWindow: _ => false);

            Assert.False(coordinator.ShouldShowInTaskSwitcher(
                isExpanded: false,
                alwaysShowInAltTab: false));
            Assert.False(coordinator.ShouldShowInTaskSwitcher(
                isExpanded: false,
                alwaysShowInAltTab: false,
                isRecordingActive: false));
        }

        [Theory]
        [InlineData(true, false, false, true)]
        [InlineData(false, true, false, true)]
        [InlineData(false, false, true, true)]
        [InlineData(true, true, true, true)]
        [InlineData(false, false, false, false)]
        public void ShouldShowInTaskSwitcher_MatchesExpectedVisibilityMatrix(
            bool isExpanded,
            bool alwaysShowInAltTab,
            bool isRecordingActive,
            bool expected)
        {
            var coordinator = new IslandFocusCoordinator(
                getForegroundWindow: () => IntPtr.Zero,
                isWindow: _ => false,
                setForegroundWindow: _ => false);

            Assert.Equal(expected, coordinator.ShouldShowInTaskSwitcher(
                isExpanded,
                alwaysShowInAltTab,
                isRecordingActive));
        }

        [Fact]
        public void RecordingPillActivation_CapturesPreviousWindow_ActivatesIsland_AndRestoresPreviousWindow()
        {
            var externalHwnd = new IntPtr(0x1001);
            var islandHwnd = new IntPtr(0x2002);
            var foregroundCalls = new List<IntPtr>();

            var coordinator = new IslandFocusCoordinator(
                getForegroundWindow: () => externalHwnd,
                isWindow: hwnd => hwnd == externalHwnd,
                setForegroundWindow: hwnd =>
                {
                    foregroundCalls.Add(hwnd);
                    return true;
                });

            Assert.True(coordinator.ShouldActivateWindowOnExpand(IslandActivationSource.KeyboardHotkey));
            Assert.True(coordinator.ShouldActivateWindowOnExpand(IslandActivationSource.TextInput));
            Assert.False(coordinator.ShouldActivateWindowOnExpand(IslandActivationSource.PointerClick));
            Assert.False(coordinator.ShouldActivateWindowOnExpand(IslandActivationSource.PointerHover));

            coordinator.BeginExpansion(IslandActivationSource.KeyboardHotkey, islandHwnd);
            Assert.Equal(externalHwnd, coordinator.PreviousForegroundHwnd);
            Assert.Equal(IslandActivationSource.KeyboardHotkey, coordinator.ActivationSource);

            Assert.True(coordinator.TryActivateIslandWindow(islandHwnd));
            Assert.Single(foregroundCalls);
            Assert.Equal(islandHwnd, foregroundCalls[0]);

            Assert.True(coordinator.TryRestorePreviousForegroundWindow(islandHwnd, restorePreviousFocus: true));
            Assert.Equal(2, foregroundCalls.Count);
            Assert.Equal(externalHwnd, foregroundCalls[1]);
            Assert.Equal(IntPtr.Zero, coordinator.PreviousForegroundHwnd);
            Assert.Equal(IslandActivationSource.None, coordinator.ActivationSource);
        }

        [Fact]
        public void TryRestorePreviousForegroundWindow_ReturnsFalse_WhenPreviousWindowNoLongerExists()
        {
            var closedExternalHwnd = new IntPtr(0x3003);
            var islandHwnd = new IntPtr(0x2002);
            bool setCalled = false;

            var coordinator = new IslandFocusCoordinator(
                getForegroundWindow: () => closedExternalHwnd,
                isWindow: _ => false,
                setForegroundWindow: _ =>
                {
                    setCalled = true;
                    return true;
                });

            coordinator.BeginExpansion(IslandActivationSource.KeyboardHotkey, islandHwnd);
            Assert.Equal(closedExternalHwnd, coordinator.PreviousForegroundHwnd);

            Assert.False(coordinator.TryRestorePreviousForegroundWindow(islandHwnd, restorePreviousFocus: true));
            Assert.False(setCalled);
            Assert.Equal(IntPtr.Zero, coordinator.PreviousForegroundHwnd);
            Assert.Equal(IslandActivationSource.None, coordinator.ActivationSource);
        }

        [Fact]
        public void CapturePreviousForegroundWindow_IgnoresIslandSelfHwnd()
        {
            var islandHwnd = new IntPtr(0x2002);
            var coordinator = new IslandFocusCoordinator(
                getForegroundWindow: () => islandHwnd,
                isWindow: _ => true,
                setForegroundWindow: _ => true);

            coordinator.BeginExpansion(IslandActivationSource.KeyboardHotkey, islandHwnd);

            Assert.Equal(IntPtr.Zero, coordinator.PreviousForegroundHwnd);
            Assert.False(coordinator.TryRestorePreviousForegroundWindow(islandHwnd, restorePreviousFocus: true));
        }

        [Fact]
        public void TryActivateIslandWindow_ReturnsFalse_WhenIslandHwndIsZero()
        {
            bool setCalled = false;
            var coordinator = new IslandFocusCoordinator(
                getForegroundWindow: () => IntPtr.Zero,
                isWindow: _ => true,
                setForegroundWindow: _ =>
                {
                    setCalled = true;
                    return true;
                });

            Assert.False(coordinator.TryActivateIslandWindow(IntPtr.Zero));
            Assert.False(setCalled);
        }

        [Fact]
        public void ResolveFocusKind_ReturnsKeyboardForKeyboardHotkey_AndProgrammaticForPointerFlows()
        {
            var islandHwnd = new IntPtr(0x2002);
            var coordinator = new IslandFocusCoordinator(
                getForegroundWindow: () => IntPtr.Zero,
                isWindow: _ => false,
                setForegroundWindow: _ => true);

            Assert.False(coordinator.IsKeyboardInitiated);
            Assert.Equal(IslandFocusKind.Programmatic, coordinator.ResolveFocusKind());

            coordinator.BeginExpansion(IslandActivationSource.KeyboardHotkey, islandHwnd);
            Assert.True(coordinator.IsKeyboardInitiated);
            Assert.Equal(IslandFocusKind.Keyboard, coordinator.ResolveFocusKind());

            coordinator.BeginExpansion(IslandActivationSource.PointerHover, islandHwnd);
            Assert.False(coordinator.IsKeyboardInitiated);
            Assert.Equal(IslandFocusKind.Programmatic, coordinator.ResolveFocusKind());

            coordinator.BeginExpansion(IslandActivationSource.PointerClick, islandHwnd);
            Assert.False(coordinator.IsKeyboardInitiated);
            Assert.Equal(IslandFocusKind.Programmatic, coordinator.ResolveFocusKind());
        }

        [Fact]
        public void ResolveFocusKind_PreservesKeyboardStateAcrossTextInputPromotion_AndResetsOnDemote()
        {
            var islandHwnd = new IntPtr(0x2002);
            var coordinator = new IslandFocusCoordinator(
                getForegroundWindow: () => IntPtr.Zero,
                isWindow: _ => false,
                setForegroundWindow: _ => true);

            coordinator.BeginExpansion(IslandActivationSource.KeyboardHotkey, islandHwnd);
            coordinator.PromoteInputFocus(islandHwnd, IslandActivationSource.TextInput);

            Assert.Equal(IslandActivationSource.KeyboardHotkey, coordinator.ActivationSource);
            Assert.True(coordinator.IsKeyboardInitiated);
            Assert.Equal(IslandFocusKind.Keyboard, coordinator.ResolveFocusKind());

            coordinator.DemoteInputFocus(islandHwnd, restorePreviousFocus: false);
            Assert.False(coordinator.IsKeyboardInitiated);
            Assert.Equal(IslandFocusKind.Programmatic, coordinator.ResolveFocusKind());
        }

        [Fact]
        public void ResolveFocusKind_NeverReturnsKeyboardForPassivePointerHover_WithoutExplicitOverride()
        {
            var islandHwnd = new IntPtr(0x2002);
            var coordinator = new IslandFocusCoordinator(
                getForegroundWindow: () => IntPtr.Zero,
                isWindow: _ => false,
                setForegroundWindow: _ => true);

            coordinator.BeginExpansion(IslandActivationSource.PointerHover, islandHwnd);
            coordinator.RecordKeyboardInteraction();

            Assert.Equal(IslandFocusKind.Programmatic, coordinator.ResolveFocusKind());
            Assert.Equal(IslandFocusKind.Keyboard, coordinator.ResolveFocusKind(isKeyboardOverride: true));

            coordinator.RecordPointerInteraction();
            Assert.False(coordinator.IsKeyboardInitiated);
            Assert.Equal(IslandFocusKind.Programmatic, coordinator.ResolveFocusKind());
        }
    }
}
