using System;
using System.Runtime.InteropServices;

namespace IslandOS.UI
{
    /// <summary>
    /// Coordinates Win32 always-on-top (HWND_TOPMOST) z-order enforcement and recovery
    /// without activating or stealing focus from the user's active window.
    /// </summary>
    public sealed class IslandTopMostCoordinator
    {
        public static readonly IntPtr HwndTopMost = new(-1);
        public const int GwlExStyle = -20;
        public const int WsExTopMost = 0x00000008;
        public const int WsExToolWindow = 0x00000080;
        public const int WsExAppWindow = 0x00040000;
        public const uint WmWindowPosChanged = 0x0047;

        public const uint SwpNoSize = 0x0001;
        public const uint SwpNoMove = 0x0002;
        public const uint SwpNoActivate = 0x0010;
        public const uint SwpFrameChanged = 0x0020;
        public const uint SwpNoOwnerZOrder = 0x0200;

        /// <summary>
        /// Flags passed to SetWindowPos when asserting or recovering HWND_TOPMOST:
        /// preserves position/size, never activates or steals focus, and preserves owner z-order.
        /// </summary>
        public const uint TopMostNoActivateFlags = SwpNoMove | SwpNoSize | SwpNoActivate | SwpNoOwnerZOrder;

        /// <summary>
        /// Flags passed to SetWindowPos when flushing GWL_STYLE / GWL_EXSTYLE frame changes atomically
        /// while asserting HWND_TOPMOST without activating or stealing focus.
        /// </summary>
        public const uint TopMostFrameChangedFlags = TopMostNoActivateFlags | SwpFrameChanged;

        private readonly Func<IntPtr, int, int> _getWindowLong;
        private readonly Func<IntPtr, IntPtr, int, int, int, int, uint, bool> _setWindowPos;
        private readonly Action<string, Exception> _errorLogger;

        public IslandTopMostCoordinator()
            : this(NativeGetWindowLong, NativeSetWindowPos)
        {
        }

        public IslandTopMostCoordinator(
            Func<IntPtr, int, int> getWindowLong,
            Func<IntPtr, IntPtr, int, int, int, int, uint, bool> setWindowPos,
            Action<string, Exception> errorLogger = null)
        {
            _getWindowLong = getWindowLong ?? throw new ArgumentNullException(nameof(getWindowLong));
            _setWindowPos = setWindowPos ?? throw new ArgumentNullException(nameof(setWindowPos));
            _errorLogger = errorLogger;
        }

        /// <summary>
        /// Returns true when the island window should assert or recover topmost z-order.
        /// Skips while hidden, disposed, or while one of the island's own popups/flyouts is open
        /// so the main window never covers its own flyout menus.
        /// </summary>
        public static bool ShouldAssertTopMost(bool isHidden, bool isDisposed, bool hasOpenPopups)
        {
            return !isHidden && !isDisposed && !hasOpenPopups;
        }

        /// <summary>
        /// Returns true if the extended window style bitmask is missing WS_EX_TOPMOST.
        /// </summary>
        public static bool HasLostTopMostStyle(int exStyle)
        {
            return (exStyle & WsExTopMost) == 0;
        }

        /// <summary>
        /// Checks the current window extended style and returns true if WS_EX_TOPMOST has been cleared.
        /// </summary>
        public bool IsTopMostStyleMissing(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                int exStyle = _getWindowLong(hwnd, GwlExStyle);
                return HasLostTopMostStyle(exStyle);
            }
            catch (Exception ex)
            {
                UiExceptionGuard.LogException("IslandTopMostCoordinator.IsTopMostStyleMissing failed", ex, _errorLogger);
                return false;
            }
        }

        /// <summary>
        /// Applies WS_EX_TOOLWINDOW (when hidden from task switchers) or WS_EX_APPWINDOW (when shown),
        /// while preserving WS_EX_TOPMOST and all unrelated extended style bits.
        /// </summary>
        public static int ApplyOverlayExStyle(int exStyle, bool showInSwitchers)
        {
            int updated = showInSwitchers
                ? (exStyle & ~WsExToolWindow) | WsExAppWindow
                : (exStyle | WsExToolWindow) & ~WsExAppWindow;
            return updated | WsExTopMost;
        }

        /// <summary>
        /// Re-asserts HWND_TOPMOST z-order using SWP_NOACTIVATE so the island stays visible above
        /// other windows without stealing foreground focus.
        /// </summary>
        public bool EnsureTopMost(
            IntPtr hwnd,
            bool isHidden,
            bool isDisposed,
            bool hasOpenPopups,
            bool frameChanged = false)
        {
            if (hwnd == IntPtr.Zero || !ShouldAssertTopMost(isHidden, isDisposed, hasOpenPopups))
            {
                return false;
            }

            try
            {
                uint flags = frameChanged ? TopMostFrameChangedFlags : TopMostNoActivateFlags;
                return _setWindowPos(
                    hwnd,
                    HwndTopMost,
                    0,
                    0,
                    0,
                    0,
                    flags);
            }
            catch (Exception ex)
            {
                UiExceptionGuard.LogException("IslandTopMostCoordinator.EnsureTopMost failed", ex, _errorLogger);
                return false;
            }
        }

        [DllImport("user32.dll", EntryPoint = "GetWindowLong")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int NativeGetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "SetWindowPos", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool NativeSetWindowPos(
            IntPtr hWnd,
            IntPtr hWndInsertAfter,
            int x,
            int y,
            int cx,
            int cy,
            uint uFlags);
    }
}
