using System;
using System.Runtime.InteropServices;

namespace IslandOS.UI
{
    public enum IslandActivationSource
    {
        None = 0,
        PointerHover = 1,
        PointerClick = 2,
        KeyboardHotkey = 3,
        TextInput = 4
    }

    public enum IslandFocusKind
    {
        Programmatic = 0,
        Keyboard = 1
    }

    /// <summary>
    /// Coordinates focus lifecycle, activation source tracking, WS_EX_NOACTIVATE toggling,
    /// and previous external HWND restoration across the IslandOS shell.
    /// </summary>
    public sealed class IslandFocusCoordinator
    {
        public const int GwlExStyle = -20;
        public const int WsExNoActivate = 0x08000000;
        public const uint WmMouseActivate = 0x0021;
        public const int MaNoActivate = 3;

        private const uint SwpNoSize = 0x0001;
        private const uint SwpNoMove = 0x0002;
        private const uint SwpNoZOrder = 0x0004;
        private const uint SwpNoActivate = 0x0010;
        private const uint SwpFrameChanged = 0x0020;
        private const long SelfDemoteCollapseSuppressionMs = 350;

        private readonly Func<IntPtr> _getForegroundWindow;
        private readonly Func<IntPtr, bool> _isWindow;
        private readonly Func<IntPtr, bool> _setForegroundWindow;
        private readonly Func<IntPtr, int, int> _getWindowLong;
        private readonly Func<IntPtr, int, int, int> _setWindowLong;
        private readonly Func<IntPtr, bool> _applyFrameChange;
        private readonly Func<IntPtr, uint> _getWindowThreadId;
        private readonly Func<uint> _getCurrentThreadId;
        private readonly Func<uint, uint, bool, bool> _attachThreadInput;
        private readonly Func<IntPtr, bool> _bringWindowToTop;
        private readonly Action<string, Exception> _errorLogger;
        private readonly Func<long> _getTickCount;
        private bool _isSelfDemoting;
        private IntPtr _lastSelfDemotedTargetHwnd = IntPtr.Zero;
        private long _lastSelfDemoteTick = -SelfDemoteCollapseSuppressionMs - 1;

        public IslandActivationSource ActivationSource { get; private set; } = IslandActivationSource.None;
        public IntPtr PreviousForegroundHwnd { get; private set; } = IntPtr.Zero;
        public bool IsInputFocusPromoted { get; private set; }
        public bool IsNonActivatingMode => !IsInputFocusPromoted;
        public bool IsKeyboardInitiated { get; private set; }

        public IslandFocusCoordinator()
            : this(
                NativeGetForegroundWindow,
                NativeIsWindow,
                NativeSetForegroundWindow,
                NativeGetWindowLong,
                NativeSetWindowLong,
                NativeApplyFrameChange,
                NativeGetWindowThreadId,
                NativeGetCurrentThreadId,
                NativeAttachThreadInput,
                NativeBringWindowToTop)
        {
        }

        public IslandFocusCoordinator(
            Func<IntPtr> getForegroundWindow,
            Func<IntPtr, bool> isWindow,
            Func<IntPtr, bool> setForegroundWindow)
            : this(
                getForegroundWindow,
                isWindow,
                setForegroundWindow,
                (_, _) => 0,
                (_, _, style) => style,
                _ => true,
                null,
                null,
                null,
                null)
        {
        }

        public IslandFocusCoordinator(
            Func<IntPtr> getForegroundWindow,
            Func<IntPtr, bool> isWindow,
            Func<IntPtr, bool> setForegroundWindow,
            Func<IntPtr, int, int> getWindowLong,
            Func<IntPtr, int, int, int> setWindowLong,
            Func<IntPtr, bool> applyFrameChange = null,
            Action<string, Exception> errorLogger = null,
            Func<long> getTickCount = null)
            : this(
                getForegroundWindow,
                isWindow,
                setForegroundWindow,
                getWindowLong,
                setWindowLong,
                applyFrameChange,
                null,
                null,
                null,
                null,
                errorLogger,
                getTickCount)
        {
        }

        internal IslandFocusCoordinator(
            Func<IntPtr> getForegroundWindow,
            Func<IntPtr, bool> isWindow,
            Func<IntPtr, bool> setForegroundWindow,
            Func<IntPtr, int, int> getWindowLong,
            Func<IntPtr, int, int, int> setWindowLong,
            Func<IntPtr, bool> applyFrameChange,
            Func<IntPtr, uint> getWindowThreadId,
            Func<uint> getCurrentThreadId,
            Func<uint, uint, bool, bool> attachThreadInput,
            Func<IntPtr, bool> bringWindowToTop,
            Action<string, Exception> errorLogger = null,
            Func<long> getTickCount = null)
        {
            _getForegroundWindow = getForegroundWindow ?? throw new ArgumentNullException(nameof(getForegroundWindow));
            _isWindow = isWindow ?? throw new ArgumentNullException(nameof(isWindow));
            _setForegroundWindow = setForegroundWindow ?? throw new ArgumentNullException(nameof(setForegroundWindow));
            _getWindowLong = getWindowLong ?? throw new ArgumentNullException(nameof(getWindowLong));
            _setWindowLong = setWindowLong ?? throw new ArgumentNullException(nameof(setWindowLong));
            _applyFrameChange = applyFrameChange ?? (_ => true);
            _getWindowThreadId = getWindowThreadId;
            _getCurrentThreadId = getCurrentThreadId;
            _attachThreadInput = attachThreadInput;
            _bringWindowToTop = bringWindowToTop;
            _errorLogger = errorLogger;
            _getTickCount = getTickCount ?? (() => Environment.TickCount64);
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
            catch (Exception ex)
            {
                UiExceptionGuard.LogException("IslandFocusCoordinator.CapturePreviousForegroundWindow failed", ex, _errorLogger);
            }
        }

        /// <summary>
        /// Records a shell expansion with the given activation source and captures the prior external foreground window.
        /// </summary>
        public void BeginExpansion(IslandActivationSource source, IntPtr islandHwnd)
        {
            _lastSelfDemotedTargetHwnd = IntPtr.Zero;
            CapturePreviousForegroundWindow(islandHwnd);
            ActivationSource = source;
            IsKeyboardInitiated = source == IslandActivationSource.KeyboardHotkey;
        }

        /// <summary>
        /// Marks the active interaction as keyboard-initiated so subsequent focus transitions
        /// render visible WinUI 3 keyboard focus indicators.
        /// </summary>
        public void RecordKeyboardInteraction()
        {
            IsKeyboardInitiated = true;
        }

        /// <summary>
        /// Marks the active interaction as pointer-initiated so passive mouse flows do not
        /// render spurious keyboard focus indicators.
        /// </summary>
        public void RecordPointerInteraction()
        {
            IsKeyboardInitiated = false;
        }

        /// <summary>
        /// Returns whether a focus transition should use keyboard or programmatic focus state.
        /// Never returns Keyboard for passive pointer hover unless explicitly overridden.
        /// </summary>
        public IslandFocusKind ResolveFocusKind(bool? isKeyboardOverride = null)
        {
            if (isKeyboardOverride.HasValue)
            {
                return isKeyboardOverride.Value
                    ? IslandFocusKind.Keyboard
                    : IslandFocusKind.Programmatic;
            }

            if (ActivationSource == IslandActivationSource.PointerHover)
            {
                return IslandFocusKind.Programmatic;
            }

            return IsKeyboardInitiated
                ? IslandFocusKind.Keyboard
                : IslandFocusKind.Programmatic;
        }

        /// <summary>
        /// Returns true when the island should explicitly take foreground activation on expand.
        /// Only explicit keyboard hotkey activation or text input focus promotes foreground activation;
        /// pointer hover and pointer click keep the background application focused.
        /// </summary>
        public bool ShouldActivateWindowOnExpand(IslandActivationSource source)
        {
            return source == IslandActivationSource.KeyboardHotkey || source == IslandActivationSource.TextInput;
        }

        /// <summary>
        /// Returns true when WM_MOUSEACTIVATE should allow Windows to activate the window.
        /// When false, the window procedure must return MA_NOACTIVATE.
        /// </summary>
        public bool ShouldAllowMouseActivation()
        {
            return IsInputFocusPromoted;
        }

        /// <summary>
        /// Applies or clears WS_EX_NOACTIVATE on a GWL_EXSTYLE bitmask based on whether input focus is promoted.
        /// </summary>
        public int ApplyNoActivateFlag(int exStyle)
        {
            return IsInputFocusPromoted
                ? (exStyle & ~WsExNoActivate)
                : (exStyle | WsExNoActivate);
        }

        /// <summary>
        /// Ensures the window's extended style has WS_EX_NOACTIVATE applied when in non-activating mode.
        /// </summary>
        public void ApplyNonActivatingStyle(IntPtr islandHwnd)
        {
            IsInputFocusPromoted = false;
            SetNoActivateStyle(islandHwnd, enableNoActivate: true);
        }

        /// <summary>
        /// Temporarily clears WS_EX_NOACTIVATE and activates the island window for explicit keyboard input
        /// (global keyboard hotkey or clicking/opening an editable text control).
        /// </summary>
        public bool PromoteInputFocus(IntPtr islandHwnd, IslandActivationSource source = IslandActivationSource.TextInput)
        {
            if (islandHwnd == IntPtr.Zero || !ShouldActivateWindowOnExpand(source))
            {
                return false;
            }

            _lastSelfDemotedTargetHwnd = IntPtr.Zero;
            CapturePreviousForegroundWindow(islandHwnd);

            // Preserve KeyboardHotkey when user tabs into a TextBox during keyboard navigation
            if (ActivationSource != IslandActivationSource.KeyboardHotkey || source == IslandActivationSource.KeyboardHotkey)
            {
                ActivationSource = source;
            }

            if (source == IslandActivationSource.KeyboardHotkey)
            {
                IsKeyboardInitiated = true;
            }

            IsInputFocusPromoted = true;
            SetNoActivateStyle(islandHwnd, enableNoActivate: false);
            return TryActivateIslandWindow(islandHwnd);
        }

        /// <summary>
        /// Restores WS_EX_NOACTIVATE on the island window and optionally restores foreground focus
        /// to the previously captured external window.
        /// </summary>
        public bool DemoteInputFocus(IntPtr islandHwnd, bool restorePreviousFocus)
        {
            IsInputFocusPromoted = false;
            SetNoActivateStyle(islandHwnd, enableNoActivate: true);
            return TryRestorePreviousForegroundWindow(islandHwnd, restorePreviousFocus);
        }

        /// <summary>
        /// Returns true if the island window currently holds Win32 foreground focus.
        /// </summary>
        public bool IsIslandForeground(IntPtr islandHwnd)
        {
            if (islandHwnd == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                return _getForegroundWindow() == islandHwnd;
            }
            catch (Exception ex)
            {
                UiExceptionGuard.LogException("IslandFocusCoordinator.IsIslandForeground failed", ex, _errorLogger);
                return false;
            }
        }

        /// <summary>
        /// Determines whether collapsing the island should restore focus to PreviousForegroundHwnd.
        /// Outside clicks must never restore PreviousForegroundHwnd so the click reaches the newly clicked app.
        /// Other collapse paths (close button, auto-collapse, screen recording start, Escape, hotkey, dictation)
        /// restore focus whenever explicitly requested or whenever IslandOS currently holds/promoted focus.
        /// </summary>
        public bool ShouldRestoreFocusOnCollapse(
            IntPtr islandHwnd,
            bool explicitRestoreRequest,
            bool collapsedByOutsideClick = false)
        {
            if (collapsedByOutsideClick)
            {
                return false;
            }

            if (explicitRestoreRequest)
            {
                return true;
            }

            return IsInputFocusPromoted || IsIslandForeground(islandHwnd);
        }

        /// <summary>
        /// Determines whether tunneling/root Escape dismissal should yield to an open popup
        /// or focused inline text input so control-level Escape handlers run first.
        /// </summary>
        public bool ShouldYieldEscapeToInlineInput(bool hasOpenPopups, bool isInlineTextInputFocused)
        {
            return hasOpenPopups || isInlineTextInputFocused;
        }

        /// <summary>
        /// Determines whether losing focus from an editable text input should demote input focus
        /// back to non-activating mode. Only demotes when focus was promoted specifically for text input.
        /// </summary>
        public bool ShouldDemoteFocusOnTextInputLostFocus(
            bool isEditableTextInputFocused,
            bool hasOpenPopups,
            bool suppressDemote)
        {
            if (!IsInputFocusPromoted || ActivationSource != IslandActivationSource.TextInput)
            {
                return false;
            }

            return !isEditableTextInputFocused && !hasOpenPopups && !suppressDemote;
        }

        /// <summary>
        /// Brings the island window to the foreground, falling back to a temporary
        /// AttachThreadInput + BringWindowToTop retry when Windows' foreground lock
        /// blocks a direct SetForegroundWindow call.
        /// </summary>
        public bool TryActivateIslandWindow(IntPtr islandHwnd)
        {
            if (islandHwnd == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                if (_setForegroundWindow(islandHwnd))
                {
                    return true;
                }

                if (_getForegroundWindow() == islandHwnd)
                {
                    return true;
                }

                if (_getWindowThreadId == null || _getCurrentThreadId == null || _attachThreadInput == null)
                {
                    return false;
                }

                IntPtr fgHwnd = _getForegroundWindow();
                if (fgHwnd == IntPtr.Zero || fgHwnd == islandHwnd)
                {
                    return fgHwnd == islandHwnd;
                }

                uint fgThread = _getWindowThreadId(fgHwnd);
                uint currentThread = _getCurrentThreadId();
                if (fgThread == 0 || currentThread == 0 || fgThread == currentThread)
                {
                    return false;
                }

                bool attached = false;
                try
                {
                    attached = _attachThreadInput(fgThread, currentThread, true);
                    _bringWindowToTop?.Invoke(islandHwnd);
                    if (_setForegroundWindow(islandHwnd))
                    {
                        return true;
                    }

                    return _getForegroundWindow() == islandHwnd;
                }
                finally
                {
                    if (attached)
                    {
                        try { _attachThreadInput(fgThread, currentThread, false); }
                        catch (Exception ex) { UiExceptionGuard.LogException("IslandFocusCoordinator.TryActivateIslandWindow detach failed", ex, _errorLogger); }
                    }
                }
            }
            catch (Exception ex)
            {
                UiExceptionGuard.LogException("IslandFocusCoordinator.TryActivateIslandWindow failed", ex, _errorLogger);
                return false;
            }
        }

        /// <summary>
        /// Restores WS_EX_NOACTIVATE and foreground focus to the previously captured external window
        /// when requested, provided the saved HWND is still a valid window.
        /// </summary>
        public bool TryRestorePreviousForegroundWindow(IntPtr islandHwnd, bool restorePreviousFocus)
        {
            IntPtr target = PreviousForegroundHwnd;
            ActivationSource = IslandActivationSource.None;
            PreviousForegroundHwnd = IntPtr.Zero;
            IsInputFocusPromoted = false;
            IsKeyboardInitiated = false;
            SetNoActivateStyle(islandHwnd, enableNoActivate: true);

            if (!restorePreviousFocus || target == IntPtr.Zero || target == islandHwnd)
            {
                return false;
            }

            try
            {
                if (_isWindow(target))
                {
                    _isSelfDemoting = true;
                    _lastSelfDemotedTargetHwnd = target;
                    _lastSelfDemoteTick = _getTickCount();
                    try
                    {
                        if (_setForegroundWindow(target))
                        {
                            return true;
                        }

                        return _getForegroundWindow() == target;
                    }
                    finally
                    {
                        _isSelfDemoting = false;
                    }
                }
            }
            catch (Exception ex)
            {
                UiExceptionGuard.LogException("IslandFocusCoordinator.TryRestorePreviousForegroundWindow failed", ex, _errorLogger);
            }

            return false;
        }

        /// <summary>
        /// Determines whether a window deactivation or external foreground-change event should collapse
        /// the expanded island. Suppresses collapse when popups are open, during the post-expand grace
        /// window, when focus moves to a same-process popup HWND, or when the foreground transition was
        /// triggered by IslandOS's own <see cref="DemoteInputFocus"/> restoring the prior external window.
        /// </summary>
        public bool ShouldCollapseOnForegroundLoss(
            bool isExpanded,
            bool isDragging,
            bool hasOpenPopups,
            long lastExpandTick,
            long nowTick,
            IntPtr newForegroundHwnd = default,
            bool isNewForegroundSameProcess = false,
            long expandGraceMs = 280)
        {
            if (!isExpanded || isDragging || hasOpenPopups || isNewForegroundSameProcess)
            {
                return false;
            }

            if (nowTick - lastExpandTick <= expandGraceMs)
            {
                return false;
            }

            if (_isSelfDemoting)
            {
                return false;
            }

            if (_lastSelfDemotedTargetHwnd != IntPtr.Zero &&
                nowTick - _lastSelfDemoteTick <= SelfDemoteCollapseSuppressionMs &&
                (newForegroundHwnd == IntPtr.Zero || newForegroundHwnd == _lastSelfDemotedTargetHwnd))
            {
                return false;
            }

            return true;
        }

        private void SetNoActivateStyle(IntPtr islandHwnd, bool enableNoActivate)
        {
            if (islandHwnd == IntPtr.Zero)
            {
                return;
            }

            try
            {
                int exStyle = _getWindowLong(islandHwnd, GwlExStyle);
                int updated = enableNoActivate
                    ? (exStyle | WsExNoActivate)
                    : (exStyle & ~WsExNoActivate);

                if (updated != exStyle)
                {
                    _setWindowLong(islandHwnd, GwlExStyle, updated);
                    _applyFrameChange(islandHwnd);
                }
            }
            catch (Exception ex)
            {
                UiExceptionGuard.LogException("IslandFocusCoordinator.SetNoActivateStyle failed", ex, _errorLogger);
            }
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

        [DllImport("user32.dll", EntryPoint = "GetWindowLong")]
        private static extern int NativeGetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "SetWindowLong")]
        private static extern int NativeSetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

        [DllImport("user32.dll", EntryPoint = "SetWindowPos", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool NativeSetWindowPos(
            IntPtr hWnd,
            IntPtr hWndInsertAfter,
            int x,
            int y,
            int cx,
            int cy,
            uint uFlags);

        [DllImport("user32.dll", EntryPoint = "GetWindowThreadProcessId")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint NativeGetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("kernel32.dll", EntryPoint = "GetCurrentThreadId")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint NativeGetCurrentThreadId();

        [DllImport("user32.dll", EntryPoint = "AttachThreadInput")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool NativeAttachThreadInput(uint idAttach, uint idAttachTo, [MarshalAs(UnmanagedType.Bool)] bool fAttach);

        [DllImport("user32.dll", EntryPoint = "BringWindowToTop")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool NativeBringWindowToTop(IntPtr hWnd);

        private static uint NativeGetWindowThreadId(IntPtr hWnd) => NativeGetWindowThreadProcessId(hWnd, out _);

        private static bool NativeApplyFrameChange(IntPtr hWnd)
        {
            return NativeSetWindowPos(
                hWnd,
                IntPtr.Zero,
                0,
                0,
                0,
                0,
                SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
        }
    }
}
