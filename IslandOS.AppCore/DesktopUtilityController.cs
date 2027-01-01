using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace IslandOS.UI
{
    public enum KeepAwakePreset
    {
        Off = 0,
        Indefinite = 1,
        Minutes30 = 2,
        Hours1 = 3,
        Hours2 = 4,
        Custom = 5
    }

    public sealed record PinnedWindowEntry(
        IntPtr Hwnd,
        string Title,
        DateTimeOffset PinnedAtUtc);

    public sealed record DesktopUtilityOperationResult(
        bool Success,
        string Message,
        IntPtr TargetHwnd = default,
        bool IsPinned = false,
        string WindowTitle = "",
        int Win32Error = 0,
        bool IsElevationError = false);

    public sealed record KeepAwakeStateSnapshot(
        bool IsActive,
        KeepAwakePreset Preset,
        DateTimeOffset? ExpiresAtUtc,
        TimeSpan? Remaining,
        string BadgeText,
        string StatusText);

    /// <summary>
    /// Encapsulates always-on-top external window pinning and Windows keep-awake execution state
    /// with injectable Win32 delegates for deterministic unit testing and clean shutdown recovery.
    /// </summary>
    public sealed class DesktopUtilityController : IDisposable
    {
        public const int GwlExStyle = -20;
        public const int WsExTopmost = 0x00000008;

        public static readonly IntPtr HwndTopmost = new IntPtr(-1);
        public static readonly IntPtr HwndNoTopmost = new IntPtr(-2);

        public const uint SwpNoSize = 0x0001;
        public const uint SwpNoMove = 0x0002;
        public const uint SwpNoActivate = 0x0010;
        public const uint PinWindowPosFlags = SwpNoMove | SwpNoSize | SwpNoActivate;

        public const uint EsContinuous = 0x80000000;
        public const uint EsSystemRequired = 0x00000001;
        public const uint EsDisplayRequired = 0x00000002;
        public const uint EsKeepAwakeFlags = EsContinuous | EsSystemRequired | EsDisplayRequired;

        public const int ErrorAccessDenied = 5;

        private static readonly HashSet<string> BlockedShellWindowClasses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Progman",
            "WorkerW",
            "Shell_TrayWnd",
            "Shell_SecondaryTrayWnd"
        };

        public delegate bool SetWindowPosDelegate(
            IntPtr hWnd,
            IntPtr hWndInsertAfter,
            int x,
            int y,
            int cx,
            int cy,
            uint uFlags,
            out int win32Error);

        private readonly Func<IntPtr, bool> _isWindow;
        private readonly Func<IntPtr, int, int> _getWindowLong;
        private readonly SetWindowPosDelegate _setWindowPos;
        private readonly Func<IntPtr, string> _getClassName;
        private readonly Func<IntPtr, string> _getWindowText;
        private readonly Func<uint, uint> _setThreadExecutionState;
        private readonly Func<DateTimeOffset> _utcNow;
        private readonly Func<TimeSpan, Action, IDisposable> _createOneShotTimer;

        private readonly object _sync = new object();
        private readonly Dictionary<IntPtr, PinnedWindowEntry> _pinnedWindows = new Dictionary<IntPtr, PinnedWindowEntry>();

        private IDisposable _keepAwakeTimer;
        private bool _isKeepAwakeActive;
        private KeepAwakePreset _keepAwakePreset = KeepAwakePreset.Off;
        private DateTimeOffset? _keepAwakeExpiresAtUtc;
        private bool _isShutdown;

        public event Action StateChanged;
        public event Action KeepAwakeExpired;

        public DesktopUtilityController()
            : this(
                NativeIsWindow,
                NativeGetWindowLong,
                NativeSetWindowPosWithError,
                NativeGetClassName,
                NativeGetWindowText,
                NativeSetThreadExecutionState,
                () => DateTimeOffset.UtcNow,
                CreateThreadPoolOneShotTimer)
        {
        }

        public DesktopUtilityController(
            Func<IntPtr, bool> isWindow,
            Func<IntPtr, int, int> getWindowLong,
            SetWindowPosDelegate setWindowPos,
            Func<IntPtr, string> getClassName,
            Func<IntPtr, string> getWindowText,
            Func<uint, uint> setThreadExecutionState,
            Func<DateTimeOffset> utcNow = null,
            Func<TimeSpan, Action, IDisposable> createOneShotTimer = null)
        {
            _isWindow = isWindow ?? throw new ArgumentNullException(nameof(isWindow));
            _getWindowLong = getWindowLong ?? throw new ArgumentNullException(nameof(getWindowLong));
            _setWindowPos = setWindowPos ?? throw new ArgumentNullException(nameof(setWindowPos));
            _getClassName = getClassName ?? throw new ArgumentNullException(nameof(getClassName));
            _getWindowText = getWindowText ?? throw new ArgumentNullException(nameof(getWindowText));
            _setThreadExecutionState = setThreadExecutionState ?? throw new ArgumentNullException(nameof(setThreadExecutionState));
            _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
            _createOneShotTimer = createOneShotTimer ?? CreateThreadPoolOneShotTimer;
        }

        public bool IsKeepAwakeActive
        {
            get
            {
                lock (_sync)
                {
                    return _isKeepAwakeActive;
                }
            }
        }

        public KeepAwakePreset CurrentKeepAwakePreset
        {
            get
            {
                lock (_sync)
                {
                    return _keepAwakePreset;
                }
            }
        }

        public DateTimeOffset? KeepAwakeExpiresAtUtc
        {
            get
            {
                lock (_sync)
                {
                    return _keepAwakeExpiresAtUtc;
                }
            }
        }

        public int PinnedWindowCount
        {
            get
            {
                PruneClosedWindows();
                lock (_sync)
                {
                    return _pinnedWindows.Count;
                }
            }
        }

        public IReadOnlyList<PinnedWindowEntry> GetPinnedWindows()
        {
            PruneClosedWindows();
            lock (_sync)
            {
                return _pinnedWindows.Values.OrderBy(e => e.PinnedAtUtc).ToList();
            }
        }

        public bool IsWindowPinned(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero)
            {
                return false;
            }

            PruneClosedWindows();
            if (!SafeIsWindow(hwnd))
            {
                return false;
            }

            lock (_sync)
            {
                if (_pinnedWindows.ContainsKey(hwnd))
                {
                    return true;
                }
            }

            return IsWindowTopmost(hwnd);
        }

        public bool IsWindowTopmost(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || !SafeIsWindow(hwnd))
            {
                return false;
            }

            try
            {
                int exStyle = _getWindowLong(hwnd, GwlExStyle);
                return (exStyle & WsExTopmost) != 0;
            }
            catch
            {
                return false;
            }
        }

        public int PruneClosedWindows()
        {
            int removed = 0;
            lock (_sync)
            {
                if (_pinnedWindows.Count == 0)
                {
                    return 0;
                }

                List<IntPtr> closed = null;
                foreach (IntPtr hwnd in _pinnedWindows.Keys)
                {
                    if (!SafeIsWindow(hwnd))
                    {
                        closed ??= new List<IntPtr>();
                        closed.Add(hwnd);
                    }
                }

                if (closed != null)
                {
                    foreach (IntPtr hwnd in closed)
                    {
                        if (_pinnedWindows.Remove(hwnd))
                        {
                            removed++;
                        }
                    }
                }
            }

            if (removed > 0)
            {
                RaiseStateChanged();
            }

            return removed;
        }

        public DesktopUtilityOperationResult TogglePinWindow(IntPtr targetHwnd, IntPtr islandHwnd)
        {
            PruneClosedWindows();

            if (!TryValidateTargetWindow(targetHwnd, islandHwnd, out string validationError))
            {
                return new DesktopUtilityOperationResult(false, validationError, TargetHwnd: targetHwnd);
            }

            bool currentlyPinned;
            lock (_sync)
            {
                currentlyPinned = _pinnedWindows.ContainsKey(targetHwnd) || IsWindowTopmost(targetHwnd);
            }

            return SetWindowPinned(targetHwnd, !currentlyPinned, islandHwnd);
        }

        public DesktopUtilityOperationResult SetWindowPinned(IntPtr targetHwnd, bool pin, IntPtr islandHwnd)
        {
            PruneClosedWindows();

            if (!TryValidateTargetWindow(targetHwnd, islandHwnd, out string validationError))
            {
                return new DesktopUtilityOperationResult(false, validationError, TargetHwnd: targetHwnd);
            }

            string title = SafeGetWindowTitle(targetHwnd);
            string displayTitle = string.IsNullOrWhiteSpace(title) ? "window" : title;

            bool ok;
            int win32Error;
            try
            {
                ok = _setWindowPos(
                    targetHwnd,
                    pin ? HwndTopmost : HwndNoTopmost,
                    0,
                    0,
                    0,
                    0,
                    PinWindowPosFlags,
                    out win32Error);
            }
            catch
            {
                ok = false;
                win32Error = 0;
            }

            if (!ok)
            {
                bool isElevationError = win32Error == ErrorAccessDenied;
                string failMsg = isElevationError
                    ? $"Cannot {(pin ? "pin" : "unpin")} {displayTitle} (elevated administrator window)."
                    : $"Could not {(pin ? "pin" : "unpin")} {displayTitle}.";
                return new DesktopUtilityOperationResult(
                    Success: false,
                    Message: failMsg,
                    TargetHwnd: targetHwnd,
                    IsPinned: IsWindowPinned(targetHwnd),
                    WindowTitle: title,
                    Win32Error: win32Error,
                    IsElevationError: isElevationError);
            }

            lock (_sync)
            {
                if (pin)
                {
                    _pinnedWindows[targetHwnd] = new PinnedWindowEntry(targetHwnd, title, _utcNow());
                }
                else
                {
                    _pinnedWindows.Remove(targetHwnd);
                }
            }

            // Re-assert IslandOS topmost z-order so a pinned external window never covers the island.
            if (pin)
            {
                ReassertIslandTopmost(islandHwnd);
            }

            RaiseStateChanged();

            string successMsg = pin
                ? $"Pinned {displayTitle} on top."
                : $"Unpinned {displayTitle}.";

            return new DesktopUtilityOperationResult(
                Success: true,
                Message: successMsg,
                TargetHwnd: targetHwnd,
                IsPinned: pin,
                WindowTitle: title);
        }

        public int UnpinAll(IntPtr islandHwnd = default)
        {
            List<IntPtr> handles;
            lock (_sync)
            {
                handles = _pinnedWindows.Keys.ToList();
                _pinnedWindows.Clear();
            }

            int unpinnedCount = 0;
            foreach (IntPtr hwnd in handles)
            {
                if (!SafeIsWindow(hwnd))
                {
                    continue;
                }

                try
                {
                    if (_setWindowPos(hwnd, HwndNoTopmost, 0, 0, 0, 0, PinWindowPosFlags, out _))
                    {
                        unpinnedCount++;
                    }
                }
                catch
                {
                    // Best-effort unpin during cleanup.
                }
            }

            if (handles.Count > 0)
            {
                RaiseStateChanged();
            }

            return unpinnedCount;
        }

        public DesktopUtilityOperationResult EnableKeepAwakePreset(KeepAwakePreset preset)
        {
            return preset switch
            {
                KeepAwakePreset.Off => DisableKeepAwake(),
                KeepAwakePreset.Indefinite => EnableKeepAwake(null, KeepAwakePreset.Indefinite),
                KeepAwakePreset.Minutes30 => EnableKeepAwake(TimeSpan.FromMinutes(30), KeepAwakePreset.Minutes30),
                KeepAwakePreset.Hours1 => EnableKeepAwake(TimeSpan.FromHours(1), KeepAwakePreset.Hours1),
                KeepAwakePreset.Hours2 => EnableKeepAwake(TimeSpan.FromHours(2), KeepAwakePreset.Hours2),
                _ => EnableKeepAwake(null, KeepAwakePreset.Indefinite)
            };
        }

        public DesktopUtilityOperationResult EnableKeepAwake(TimeSpan? duration = null)
        {
            KeepAwakePreset preset;
            if (!duration.HasValue || duration.Value <= TimeSpan.Zero)
            {
                preset = KeepAwakePreset.Indefinite;
                duration = null;
            }
            else if (duration.Value == TimeSpan.FromMinutes(30))
            {
                preset = KeepAwakePreset.Minutes30;
            }
            else if (duration.Value == TimeSpan.FromHours(1))
            {
                preset = KeepAwakePreset.Hours1;
            }
            else if (duration.Value == TimeSpan.FromHours(2))
            {
                preset = KeepAwakePreset.Hours2;
            }
            else
            {
                preset = KeepAwakePreset.Custom;
            }

            return EnableKeepAwake(duration, preset);
        }

        private DesktopUtilityOperationResult EnableKeepAwake(TimeSpan? duration, KeepAwakePreset preset)
        {
            uint result;
            try
            {
                result = _setThreadExecutionState(EsKeepAwakeFlags);
            }
            catch
            {
                result = 0;
            }

            if (result == 0)
            {
                return new DesktopUtilityOperationResult(false, "Could not enable Keep Awake.");
            }

            IDisposable previousTimer;
            IDisposable newTimer = null;
            DateTimeOffset? expiresAt = null;

            if (duration.HasValue && duration.Value > TimeSpan.Zero)
            {
                expiresAt = _utcNow().Add(duration.Value);
                newTimer = _createOneShotTimer(duration.Value, OnKeepAwakeTimerElapsed);
            }

            lock (_sync)
            {
                previousTimer = _keepAwakeTimer;
                _keepAwakeTimer = newTimer;
                _isKeepAwakeActive = true;
                _keepAwakePreset = preset;
                _keepAwakeExpiresAtUtc = expiresAt;
            }

            SafeDispose(previousTimer);
            RaiseStateChanged();

            string msg = expiresAt.HasValue
                ? $"Keep Awake on for {FormatDurationFriendly(duration.Value)}."
                : "Keep Awake on (indefinite).";

            return new DesktopUtilityOperationResult(true, msg);
        }

        public DesktopUtilityOperationResult DisableKeepAwake()
        {
            IDisposable previousTimer;
            bool wasActive;

            lock (_sync)
            {
                wasActive = _isKeepAwakeActive;
                previousTimer = _keepAwakeTimer;
                _keepAwakeTimer = null;
                _isKeepAwakeActive = false;
                _keepAwakePreset = KeepAwakePreset.Off;
                _keepAwakeExpiresAtUtc = null;
            }

            SafeDispose(previousTimer);
            ResetExecutionStateSafe();

            if (wasActive)
            {
                RaiseStateChanged();
            }

            return new DesktopUtilityOperationResult(true, "Keep Awake off.");
        }

        public DesktopUtilityOperationResult ToggleKeepAwake(TimeSpan? defaultDuration = null)
        {
            if (IsKeepAwakeActive)
            {
                return DisableKeepAwake();
            }

            return EnableKeepAwake(defaultDuration);
        }

        public bool CheckKeepAwakeExpiration()
        {
            bool shouldExpire;
            lock (_sync)
            {
                shouldExpire = _isKeepAwakeActive
                    && _keepAwakeExpiresAtUtc.HasValue
                    && _utcNow() >= _keepAwakeExpiresAtUtc.Value;
            }

            if (!shouldExpire)
            {
                return false;
            }

            ExpireKeepAwakeInternal();
            return true;
        }

        public KeepAwakeStateSnapshot GetKeepAwakeSnapshot()
        {
            CheckKeepAwakeExpiration();

            bool isActive;
            KeepAwakePreset preset;
            DateTimeOffset? expiresAt;
            lock (_sync)
            {
                isActive = _isKeepAwakeActive;
                preset = _keepAwakePreset;
                expiresAt = _keepAwakeExpiresAtUtc;
            }

            if (!isActive)
            {
                return new KeepAwakeStateSnapshot(
                    IsActive: false,
                    Preset: KeepAwakePreset.Off,
                    ExpiresAtUtc: null,
                    Remaining: null,
                    BadgeText: string.Empty,
                    StatusText: "Off");
            }

            if (!expiresAt.HasValue)
            {
                return new KeepAwakeStateSnapshot(
                    IsActive: true,
                    Preset: KeepAwakePreset.Indefinite,
                    ExpiresAtUtc: null,
                    Remaining: null,
                    BadgeText: "Awake",
                    StatusText: "On (indefinite)");
            }

            TimeSpan remaining = expiresAt.Value - _utcNow();
            if (remaining < TimeSpan.Zero)
            {
                remaining = TimeSpan.Zero;
            }

            string badgeText = FormatCompactRemaining(remaining);
            string statusText = $"On ({FormatDurationFriendly(remaining)} left)";

            return new KeepAwakeStateSnapshot(
                IsActive: true,
                Preset: preset,
                ExpiresAtUtc: expiresAt,
                Remaining: remaining,
                BadgeText: badgeText,
                StatusText: statusText);
        }

        public void Shutdown(bool unpinTrackedWindows = true)
        {
            IDisposable timerToDispose;
            lock (_sync)
            {
                if (_isShutdown)
                {
                    return;
                }

                _isShutdown = true;
                timerToDispose = _keepAwakeTimer;
                _keepAwakeTimer = null;
                _isKeepAwakeActive = false;
                _keepAwakePreset = KeepAwakePreset.Off;
                _keepAwakeExpiresAtUtc = null;
            }

            SafeDispose(timerToDispose);
            ResetExecutionStateSafe();

            if (unpinTrackedWindows)
            {
                UnpinAll();
            }
        }

        public void Dispose()
        {
            Shutdown(unpinTrackedWindows: true);
        }

        private void OnKeepAwakeTimerElapsed()
        {
            ExpireKeepAwakeInternal();
        }

        private void ExpireKeepAwakeInternal()
        {
            IDisposable previousTimer;
            lock (_sync)
            {
                if (!_isKeepAwakeActive)
                {
                    return;
                }

                previousTimer = _keepAwakeTimer;
                _keepAwakeTimer = null;
                _isKeepAwakeActive = false;
                _keepAwakePreset = KeepAwakePreset.Off;
                _keepAwakeExpiresAtUtc = null;
            }

            SafeDispose(previousTimer);
            ResetExecutionStateSafe();

            RaiseStateChanged();
            try
            {
                KeepAwakeExpired?.Invoke();
            }
            catch
            {
                // Event subscribers must not crash timer callbacks.
            }
        }

        private bool TryValidateTargetWindow(IntPtr targetHwnd, IntPtr islandHwnd, out string error)
        {
            if (targetHwnd == IntPtr.Zero)
            {
                error = "No external window focused to pin.";
                return false;
            }

            if (islandHwnd != IntPtr.Zero && targetHwnd == islandHwnd)
            {
                error = "IslandOS is already pinned on top.";
                return false;
            }

            if (!SafeIsWindow(targetHwnd))
            {
                error = "Target window is no longer open.";
                return false;
            }

            string className = SafeGetClassName(targetHwnd);
            if (!string.IsNullOrWhiteSpace(className) && BlockedShellWindowClasses.Contains(className))
            {
                error = "Cannot pin the Windows desktop or taskbar.";
                return false;
            }

            error = null;
            return true;
        }

        private void ReassertIslandTopmost(IntPtr islandHwnd)
        {
            if (islandHwnd == IntPtr.Zero)
            {
                return;
            }

            try
            {
                _setWindowPos(islandHwnd, HwndTopmost, 0, 0, 0, 0, PinWindowPosFlags, out _);
            }
            catch
            {
                // Best-effort z-order re-assertion.
            }
        }

        private void ResetExecutionStateSafe()
        {
            try
            {
                _setThreadExecutionState(EsContinuous);
            }
            catch
            {
                // Best-effort execution state reset.
            }
        }

        private bool SafeIsWindow(IntPtr hwnd)
        {
            try
            {
                return hwnd != IntPtr.Zero && _isWindow(hwnd);
            }
            catch
            {
                return false;
            }
        }

        private string SafeGetClassName(IntPtr hwnd)
        {
            try
            {
                return (_getClassName(hwnd) ?? string.Empty).Trim();
            }
            catch
            {
                return string.Empty;
            }
        }

        private string SafeGetWindowTitle(IntPtr hwnd)
        {
            try
            {
                return (_getWindowText(hwnd) ?? string.Empty).Trim();
            }
            catch
            {
                return string.Empty;
            }
        }

        private void RaiseStateChanged()
        {
            try
            {
                StateChanged?.Invoke();
            }
            catch
            {
                // Keep controller resilient to UI subscriber errors.
            }
        }

        private static void SafeDispose(IDisposable disposable)
        {
            if (disposable == null)
            {
                return;
            }

            try
            {
                disposable.Dispose();
            }
            catch
            {
            }
        }

        public static string FormatCompactRemaining(TimeSpan remaining)
        {
            if (remaining <= TimeSpan.Zero)
            {
                return "<1m";
            }

            int totalMinutes = (int)Math.Ceiling(remaining.TotalMinutes);
            if (totalMinutes < 1)
            {
                return "<1m";
            }

            if (totalMinutes >= 60)
            {
                int hours = totalMinutes / 60;
                int mins = totalMinutes % 60;
                return mins == 0 ? $"{hours}h" : $"{hours}h{mins:D2}";
            }

            return $"{totalMinutes}m";
        }

        public static string FormatDurationFriendly(TimeSpan duration)
        {
            int totalMinutes = Math.Max(1, (int)Math.Ceiling(duration.TotalMinutes));
            if (totalMinutes >= 60)
            {
                int hours = totalMinutes / 60;
                int mins = totalMinutes % 60;
                if (mins == 0)
                {
                    return hours == 1 ? "1 hour" : $"{hours} hours";
                }

                return $"{hours}h {mins}m";
            }

            return totalMinutes == 1 ? "1 min" : $"{totalMinutes} min";
        }

        private static IDisposable CreateThreadPoolOneShotTimer(TimeSpan dueTime, Action callback)
        {
            TimeSpan clamped = dueTime < TimeSpan.FromMilliseconds(1)
                ? TimeSpan.FromMilliseconds(1)
                : dueTime;
            return new Timer(_ => callback(), null, clamped, Timeout.InfiniteTimeSpan);
        }

        [DllImport("user32.dll", EntryPoint = "IsWindow")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool NativeIsWindow(IntPtr hWnd);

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

        [DllImport("user32.dll", EntryPoint = "GetClassNameW", CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int NativeGetClassNameWin32(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll", EntryPoint = "GetWindowTextW", CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int NativeGetWindowTextWin32(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("kernel32.dll", EntryPoint = "SetThreadExecutionState", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint NativeSetThreadExecutionState(uint esFlags);

        private static bool NativeSetWindowPosWithError(
            IntPtr hWnd,
            IntPtr hWndInsertAfter,
            int x,
            int y,
            int cx,
            int cy,
            uint uFlags,
            out int win32Error)
        {
            bool ok = NativeSetWindowPos(hWnd, hWndInsertAfter, x, y, cx, cy, uFlags);
            win32Error = ok ? 0 : Marshal.GetLastWin32Error();
            return ok;
        }

        private static string NativeGetClassName(IntPtr hWnd)
        {
            var sb = new StringBuilder(128);
            int len = NativeGetClassNameWin32(hWnd, sb, sb.Capacity);
            return len > 0 ? sb.ToString(0, len) : string.Empty;
        }

        private static string NativeGetWindowText(IntPtr hWnd)
        {
            var sb = new StringBuilder(256);
            int len = NativeGetWindowTextWin32(hWnd, sb, sb.Capacity);
            return len > 0 ? sb.ToString(0, len) : string.Empty;
        }
    }
}
