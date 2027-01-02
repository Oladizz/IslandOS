using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace IslandOS.UI
{
    /// <summary>
    /// Detects system-wide OLE/Shell file drags with zero idle polling by watching Windows
    /// <c>SysDragImage</c> window events via <c>SetWinEventHook</c>.
    /// A lightweight watchdog timer runs ONLY while a drag window is active so cancelling with Esc
    /// (which can skip EVENT_OBJECT_DESTROY) always ends the drag session cleanly.
    /// </summary>
    public sealed partial class GlobalFileDragMonitor : IDisposable
    {
        private const uint EVENT_OBJECT_CREATE = 0x8000;
        private const uint EVENT_OBJECT_DESTROY = 0x8001;
        private const uint EVENT_OBJECT_SHOW = 0x8002;
        private const uint EVENT_OBJECT_HIDE = 0x8003;
        private const int OBJID_WINDOW = 0;
        private const int CHILDID_SELF = 0;
        private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
        private const uint WINEVENT_SKIPOWNPROCESS = 0x0002;
        private const int VK_LBUTTON = 0x01;
        private const int VK_RBUTTON = 0x02;
        private const int WatchdogIntervalMs = 120;

        private delegate void WinEventDelegate(
            IntPtr hWinEventHook,
            uint eventType,
            IntPtr hwnd,
            int idObject,
            int idChild,
            uint dwEventThread,
            uint dwmsEventTime);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr SetWinEventHook(
            uint eventMin,
            uint eventMax,
            IntPtr hmodWinEventProc,
            WinEventDelegate lpfnWinEventProc,
            uint idProcess,
            uint idThread,
            uint dwFlags);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int GetClassNameW(IntPtr hWnd, [Out] char[] lpClassName, int nMaxCount);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern short GetAsyncKeyState(int vKey);

        private readonly object _sync = new object();
        private readonly char[] _classNameBuffer = new char[64];
        private readonly WinEventDelegate _winEventProc;
        private Timer _watchdogTimer;
        private IntPtr _hookHandle;
        private IntPtr _activeDragHwnd;
        private bool _started;
        private bool _disposed;

        public event Action DragStarted;
        public event Action DragEnded;

        public GlobalFileDragMonitor()
        {
            _winEventProc = OnWinEvent;
        }

        public void Start()
        {
            if (!OperatingSystem.IsWindows())
            {
                return;
            }

            lock (_sync)
            {
                if (_started || _disposed)
                {
                    return;
                }

                _watchdogTimer = new Timer(OnWatchdogTick, null, Timeout.Infinite, Timeout.Infinite);
                _hookHandle = SetWinEventHook(
                    EVENT_OBJECT_CREATE,
                    EVENT_OBJECT_HIDE,
                    IntPtr.Zero,
                    _winEventProc,
                    0,
                    0,
                    WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);

                _started = _hookHandle != IntPtr.Zero;
                if (!_started)
                {
                    _watchdogTimer.Dispose();
                    _watchdogTimer = null;
                }
            }
        }

        private void OnWinEvent(
            IntPtr hWinEventHook,
            uint eventType,
            IntPtr hwnd,
            int idObject,
            int idChild,
            uint dwEventThread,
            uint dwmsEventTime)
        {
            if (hwnd == IntPtr.Zero || idObject != OBJID_WINDOW || idChild != CHILDID_SELF)
            {
                return;
            }

            if (eventType == EVENT_OBJECT_CREATE || eventType == EVENT_OBJECT_SHOW)
            {
                if (!IsAnyDragMouseButtonDown())
                {
                    return;
                }

                if (!IsSysDragImageWindow(hwnd))
                {
                    return;
                }

                ActivateDrag(hwnd);
                return;
            }

            if (eventType == EVENT_OBJECT_DESTROY || eventType == EVENT_OBJECT_HIDE)
            {
                bool shouldNotifyEnd = false;
                lock (_sync)
                {
                    if (!_disposed && _activeDragHwnd != IntPtr.Zero && _activeDragHwnd == hwnd)
                    {
                        _activeDragHwnd = IntPtr.Zero;
                        _watchdogTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                        shouldNotifyEnd = true;
                    }
                }

                if (shouldNotifyEnd)
                {
                    DragEnded?.Invoke();
                }
            }
        }

        private void ActivateDrag(IntPtr hwnd)
        {
            bool shouldNotifyStart = false;
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }

                if (_activeDragHwnd == IntPtr.Zero)
                {
                    _activeDragHwnd = hwnd;
                    _watchdogTimer?.Change(WatchdogIntervalMs, WatchdogIntervalMs);
                    shouldNotifyStart = true;
                }
                else
                {
                    _activeDragHwnd = hwnd;
                }
            }

            if (shouldNotifyStart)
            {
                DragStarted?.Invoke();
            }
        }

        private void OnWatchdogTick(object state)
        {
            if (!OperatingSystem.IsWindows())
            {
                return;
            }

            bool shouldNotifyEnd = false;
            lock (_sync)
            {
                if (_disposed || _activeDragHwnd == IntPtr.Zero)
                {
                    _watchdogTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                    return;
                }

                IntPtr dragHwnd = _activeDragHwnd;
                bool stillDragging =
                    IsWindow(dragHwnd)
                    && IsWindowVisible(dragHwnd)
                    && IsAnyDragMouseButtonDown();

                if (!stillDragging)
                {
                    _activeDragHwnd = IntPtr.Zero;
                    _watchdogTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                    shouldNotifyEnd = true;
                }
            }

            if (shouldNotifyEnd)
            {
                DragEnded?.Invoke();
            }
        }

        private bool IsSysDragImageWindow(IntPtr hwnd)
        {
            lock (_sync)
            {
                if (_disposed)
                {
                    return false;
                }

                int length = GetClassNameW(hwnd, _classNameBuffer, _classNameBuffer.Length);
                if (length <= 0)
                {
                    return false;
                }

                return GlobalFileDragPolicy.IsDragImageClassName(new string(_classNameBuffer, 0, length));
            }
        }

        private static bool IsAnyDragMouseButtonDown()
        {
            return (GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0
                || (GetAsyncKeyState(VK_RBUTTON) & 0x8000) != 0;
        }

        public void Dispose()
        {
            IntPtr hookToRelease;
            Timer timerToDispose;

            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _started = false;
                _activeDragHwnd = IntPtr.Zero;
                hookToRelease = _hookHandle;
                _hookHandle = IntPtr.Zero;
                timerToDispose = _watchdogTimer;
                _watchdogTimer = null;
            }

            DragStarted = null;
            DragEnded = null;

            try
            {
                timerToDispose?.Dispose();
            }
            catch { }

            if (hookToRelease != IntPtr.Zero && OperatingSystem.IsWindows())
            {
                try
                {
                    UnhookWinEvent(hookToRelease);
                }
                catch { }
            }
        }
    }
}
