using System;
using System.Runtime.InteropServices;

namespace IslandOS.UI
{
    public enum IslandActivationSource
    {
        None = 0,
        PointerHover = 1,
        PointerClick = 2,
        KeyboardHotkey = 3
    }

    /// <summary>
    /// Coordinates focus lifecycle, activation source tracking, and previous external HWND restoration
    /// across the IslandOS shell.
    /// </summary>
    public sealed class IslandFocusCoordinator
    {
        private readonly Func<IntPtr> _getForegroundWindow;
        private readonly Func<IntPtr, bool> _isWindow;
        private readonly Func<IntPtr, bool> _setForegroundWindow;

        public IslandActivationSource ActivationSource { get; private set; } = IslandActivationSource.None;
        public IntPtr PreviousForegroundHwnd { get; private set; } = IntPtr.Zero;

        public IslandFocusCoordinator()
            : this(NativeGetForegroundWindow, NativeIsWindow, NativeSetForegroundWindow)
        {
        }

        public IslandFocusCoordinator(
            Func<IntPtr> getForegroundWindow,
            Func<IntPtr, bool> isWindow,
            Func<IntPtr, bool> setForegroundWindow)
        {
            _getForegroundWindow = getForegroundWindow ?? throw new ArgumentNullException(nameof(getForegroundWindow));
            _isWindow = isWindow ?? throw new ArgumentNullException(nameof(isWindow));
            _setForegroundWindow = setForegroundWindow ?? throw new ArgumentNullException(nameof(setForegroundWindow));
        }

        /// <summary>
        /// Captures the currently active external foreground window handle if it is valid and not the island itself.
        /// </summary>
        public void CapturePreviousForegroundWindow(IntPtr islandHwnd)
        {
            try
            {
                IntPtr fg = _getForegroundWindow();
                if (fg != IntPtr.Zero && fg != islandHwnd)
                {
                    PreviousForegroundHwnd = fg;
                }
            }
            catch
            {
                // Ignore interop errors when querying foreground window
            }
        }

        /// <summary>
        /// Records a shell expansion with the given activation source and captures the prior external foreground window.
        /// </summary>
        public void BeginExpansion(IslandActivationSource source, IntPtr islandHwnd)
        {
            CapturePreviousForegroundWindow(islandHwnd);
            ActivationSource = source;
        }

        /// <summary>
        /// Returns true when the island should explicitly take foreground activation on expand.
        /// Passive pointer hover does not steal foreground focus.
        /// </summary>
        public bool ShouldActivateWindowOnExpand(IslandActivationSource source)
        {
            return source == IslandActivationSource.KeyboardHotkey || source == IslandActivationSource.PointerClick;
        }

        /// <summary>
        /// Brings the island window to the foreground.
        /// </summary>
        public bool TryActivateIslandWindow(IntPtr islandHwnd)
        {
            if (islandHwnd == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                return _setForegroundWindow(islandHwnd);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Restores foreground focus to the previously captured external window when collapsing via
        /// keyboard dismissal or global hotkey, provided the saved HWND is still a valid window.
        /// </summary>
        public bool TryRestorePreviousForegroundWindow(IntPtr islandHwnd, bool restorePreviousFocus)
        {
            IntPtr target = PreviousForegroundHwnd;
            ActivationSource = IslandActivationSource.None;
            PreviousForegroundHwnd = IntPtr.Zero;

            if (!restorePreviousFocus || target == IntPtr.Zero || target == islandHwnd)
            {
                return false;
            }

            try
            {
                if (_isWindow(target))
                {
                    return _setForegroundWindow(target);
                }
            }
            catch
            {
                // Ignore interop errors when restoring foreground window
            }

            return false;
        }

        /// <summary>
        /// Determines whether cursor-outside auto-collapse must be skipped (WCAG 2.2 SC 1.4.13 / SCR39).
        /// Skips when activated by keyboard hotkey, when the island is foreground with focus inside RootLayout,
        /// or when click-to-expand mode is enabled.
        /// </summary>
        public bool ShouldSkipCursorOutsideAutoCollapse(
            bool expandOnClick,
            bool isIslandForeground,
            bool hasFocusInsideRoot)
        {
            if (ActivationSource == IslandActivationSource.KeyboardHotkey)
            {
                return true;
            }

            if (isIslandForeground && hasFocusInsideRoot)
            {
                return true;
            }

            return expandOnClick;
        }

        /// <summary>
        /// Determines whether IslandOS should appear in the Windows Alt+Tab task switcher.
        /// </summary>
        public bool ShouldShowInTaskSwitcher(bool isExpanded, bool alwaysShowInAltTab, bool isRecordingActive = false)
        {
            return isExpanded || alwaysShowInAltTab || isRecordingActive;
        }

        /// <summary>
        /// Determines whether opt-in hover tab switching should be ignored (e.g., while keyboard focus
        /// is navigating TopNav, avoiding WCAG 2.2 SC 3.2.1 On Focus surprises).
        /// </summary>
        public bool ShouldIgnoreHoverTabSwitch(
            bool switchTabsOnHover,
            bool isExpanded,
            bool isKeyboardNavigatingTopNav)
        {
            return !switchTabsOnHover || !isExpanded || isKeyboardNavigatingTopNav;
        }

        /// <summary>
        /// Determines whether the NotificationBanner auto-hide timer should remain paused.
        /// </summary>
        public bool ShouldPauseNotificationAutoHide(bool isBannerHovered, bool isBannerFocused)
        {
            return isBannerHovered || isBannerFocused;
        }

        [DllImport("user32.dll", EntryPoint = "GetForegroundWindow")]
        private static extern IntPtr NativeGetForegroundWindow();

        [DllImport("user32.dll", EntryPoint = "IsWindow")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool NativeIsWindow(IntPtr hWnd);

        [DllImport("user32.dll", EntryPoint = "SetForegroundWindow")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool NativeSetForegroundWindow(IntPtr hWnd);
    }
}
