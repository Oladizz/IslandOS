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
        /// Flags passed to SetWindowPos when asserting HWND_TOPMOST after mutating GWL_STYLE or GWL_EXSTYLE
        /// so Win32 flushes the updated frame/ex-style cache atomically without activating the window.
        /// </summary>
        public const uint TopMostFrameChangedFlags = TopMostNoActivateFlags | SwpFrameChanged;

        private readonly Func<IntPtr, int, int> _getWindowLong;
        private readonly Func<IntPtr, IntPtr, int, int, int, int, uint, bool> _setWindowPos;

        public IslandTopMostCoordinator()
            : this(NativeGetWindowLong, NativeSetWindowPos)
        {
        }

        public IslandTopMostCoordinator(
            Func<IntPtr, int, int> getWindowLong,
            Func<IntPtr, IntPtr, int, int, int, int, uint, bool> setWindowPos)
        {
            _getWindowLong = getWindowLong ?? throw new ArgumentNullException(nameof(getWindowLong));
            _setWindowPos = setWindowPos ?? throw new ArgumentNullException(nameof(setWindowPos));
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
        /// Applies overlay extended window style flags so the island appears across all virtual desktops
        /// as a floating tool overlay (WS_EX_TOOLWINDOW, without WS_EX_APPWINDOW) when hidden from task
        /// switchers, or as an app window (WS_EX_APPWINDOW, without WS_EX_TOOLWINDOW) when shown in switchers,
        /// while always preserving WS_EX_TOPMOST.
        /// </summary>
        public static int ApplyOverlayExStyle(int exStyle, bool showInSwitchers)
        {
            int updated = showInSwitchers
                ? (exStyle | WsExAppWindow) & ~WsExToolWindow
                : (exStyle | WsExToolWindow) & ~WsExAppWindow;
            return updated | WsExTopMost;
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
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Re-asserts HWND_TOPMOST z-order using SWP_NOACTIVATE so the island stays visible above
        /// other windows without stealing foreground focus. Pass <paramref name="frameChanged"/> = true
        /// after mutating GWL_STYLE or GWL_EXSTYLE to flush the Win32 frame cache atomically.
        /// </summary>
        public bool EnsureTopMost(IntPtr hwnd, bool isHidden, bool isDisposed, bool hasOpenPopups, bool frameChanged = false)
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
            catch
            {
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
