using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace IslandOS.UI
{
    public enum BackgroundTrayEndTaskOutcome
    {
        StoppedGracefully = 0,
        Terminated = 1,
        AlreadyExited = 2,
        AccessDenied = 3,
        ExcludedOrSystemProcess = 4,
        Failed = 5
    }

    public sealed class BackgroundTrayTransitionEventArgs : EventArgs
    {
        public BackgroundTrayTransitionEventArgs(
            int processId,
            string executableName,
            string executablePath,
            string displayName)
        {
            ProcessId = processId;
            ExecutableName = executableName ?? string.Empty;
            ExecutablePath = executablePath ?? string.Empty;
            DisplayName = string.IsNullOrWhiteSpace(displayName) ? ExecutableName : displayName;
        }

        public int ProcessId { get; }
        public string ExecutableName { get; }
        public string ExecutablePath { get; }
        public string DisplayName { get; }
        public string CueText => $"{DisplayName} running in background";
    }

    internal delegate void BackgroundTrayWinEventDelegate(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime);

    internal interface IBackgroundTrayPlatform
    {
        IntPtr SetWinEventHook(uint eventMin, uint eventMax, BackgroundTrayWinEventDelegate callback);
        bool UnhookWinEvent(IntPtr hookHandle);
        IntPtr GetForegroundWindow();
        IntPtr GetRootWindow(IntPtr hwnd);
        bool IsWindowVisible(IntPtr hwnd);
        bool IsWindowCloaked(IntPtr hwnd);
        bool IsEligibleTopLevelWindow(IntPtr hwnd);
        bool TryGetWindowProcessId(IntPtr hwnd, out int processId);
        bool TryGetProcessExecutableInfo(
            int processId,
            out string executablePath,
            out string executableName,
            out string displayName);
        bool IsProcessStillActive(int processId, string expectedExecutableName);
        bool HasAnyVisibleOrCloakedTopLevelWindow(int processId);
        BackgroundTrayEndTaskOutcome EndProcess(
            int processId,
            string expectedExecutableName,
            int gracefulWaitMs);
    }

    /// <summary>
    /// Event-driven monitor that detects when a user-interacted desktop app closes or hides
    /// its last visible top-level window while its process remains alive in the background
    /// (e.g., hiding to the Windows 11 system tray).
    /// </summary>
    public sealed partial class BackgroundTrayTransitionMonitor : IDisposable
    {
        public const uint EVENT_SYSTEM_FOREGROUND = 0x0003u;
        public const uint EVENT_OBJECT_DESTROY = 0x8001u;
        public const uint EVENT_OBJECT_HIDE = 0x8003u;
        public const uint WINEVENT_OUTOFCONTEXT = 0x0000u;
        public const uint WINEVENT_SKIPOWNPROCESS = 0x0002u;
        public const int OBJID_WINDOW = 0;
        public const int CHILDID_SELF = 0;
        public const int DWMWA_CLOAKED = 14;
        public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000u;
        public const uint PROCESS_TERMINATE = 0x0001u;
        public const uint STILL_ACTIVE = 259u;

        public const int DefaultGracePeriodMs = 700;
        public const int DefaultMaxTrackedWindows = 64;
        public const int DefaultMaxPendingVerifications = 16;
        public const int DefaultPerAppCooldownMs = 30_000;
        public const int DefaultGracefulCloseWaitMs = 350;

        private static readonly HashSet<string> ExcludedExecutableNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "islandos.exe",
            "explorer.exe",
            "shellexperiencehost.exe",
            "startmenuexperiencehost.exe",
            "searchhost.exe",
            "searchapp.exe",
            "searchui.exe",
            "textinputhost.exe",
            "applicationframehost.exe",
            "lockapp.exe",
            "logonui.exe",
            "dwm.exe",
            "sihost.exe",
            "taskhostw.exe",
            "runtimebroker.exe",
            "ctfmon.exe",
            "widgetservice.exe",
            "widgets.exe",
            "screenclippinghost.exe",
            "shellhost.exe",
            "systemsettings.exe",
            "consent.exe",
            "credentialuibroker.exe",
            "pickerhost.exe",
            "openwith.exe",
            "taskmgr.exe",
            "conhost.exe",
            "csrss.exe",
            "winlogon.exe",
            "wininit.exe",
            "services.exe",
            "lsass.exe",
            "smss.exe",
            "svchost.exe",
            "fontdrvhost.exe",
            "spoolsv.exe",
            "audiodg.exe",
            "dllhost.exe",
            "rundll32.exe",
            "msiexec.exe",
            "smartscreen.exe",
            "securityhealthsystray.exe",
            "securityhealthhost.exe",
            "tiworker.exe",
            "trustedinstaller.exe",
            "wermgr.exe",
            "werfault.exe"
        };

        internal static readonly HashSet<string> ExcludedWindowClasses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Shell_TrayWnd",
            "Shell_SecondaryTrayWnd",
            "Progman",
            "WorkerW",
            "NotifyIconOverflowWindow",
            "TopLevelWindowForOverflowXamlIsland",
            "MultitaskingViewFrame",
            "ForegroundStaging",
            "XamlExplorerHostIslandWindow",
            "Windows.UI.Core.CoreWindow"
        };

        private sealed class TrackedWindowEntry
        {
            public IntPtr Hwnd { get; init; }
            public int ProcessId { get; init; }
            public string ExecutableName { get; init; }
            public string ExecutablePath { get; init; }
            public string DisplayName { get; init; }
            public long LastTouchedSeq { get; set; }
        }

        private readonly object _sync = new object();
        private readonly IBackgroundTrayPlatform _platform;
        private readonly Func<long> _clockMs;
        private readonly Func<int, CancellationToken, Task> _delayAsync;
        private readonly int _gracePeriodMs;
        private readonly int _maxTrackedWindows;
        private readonly int _maxPendingVerifications;
        private readonly int _perAppCooldownMs;
        private readonly int _currentProcessId;

        private readonly Dictionary<IntPtr, TrackedWindowEntry> _trackedWindows = new Dictionary<IntPtr, TrackedWindowEntry>();
        private readonly Dictionary<int, CancellationTokenSource> _pendingVerifications = new Dictionary<int, CancellationTokenSource>();
        private readonly Dictionary<string, long> _lastAlertByExeMs = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _mutedApps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private readonly BackgroundTrayWinEventDelegate _winEventProc;
        private IntPtr _foregroundHook;
        private IntPtr _hideHook;
        private IntPtr _destroyHook;
        private long _touchSequence;
        private bool _isRunning;
        private bool _disposed;

        public BackgroundTrayTransitionMonitor()
            : this(
                platform: new Win32BackgroundTrayPlatform(),
                clockMs: null,
                delayAsync: null,
                gracePeriodMs: DefaultGracePeriodMs,
                maxTrackedWindows: DefaultMaxTrackedWindows,
                maxPendingVerifications: DefaultMaxPendingVerifications,
                perAppCooldownMs: DefaultPerAppCooldownMs,
                currentProcessId: Environment.ProcessId)
        {
        }

        internal BackgroundTrayTransitionMonitor(
            IBackgroundTrayPlatform platform,
            Func<long> clockMs = null,
            Func<int, CancellationToken, Task> delayAsync = null,
            int gracePeriodMs = DefaultGracePeriodMs,
            int maxTrackedWindows = DefaultMaxTrackedWindows,
            int maxPendingVerifications = DefaultMaxPendingVerifications,
            int perAppCooldownMs = DefaultPerAppCooldownMs,
            int currentProcessId = 0)
        {
            _platform = platform ?? throw new ArgumentNullException(nameof(platform));
            _clockMs = clockMs ?? (() => Environment.TickCount64);
            _delayAsync = delayAsync ?? ((ms, ct) => Task.Delay(ms, ct));
            _gracePeriodMs = Math.Max(0, gracePeriodMs);
            _maxTrackedWindows = Math.Max(1, maxTrackedWindows);
            _maxPendingVerifications = Math.Max(1, maxPendingVerifications);
            _perAppCooldownMs = Math.Max(0, perAppCooldownMs);
            _currentProcessId = currentProcessId > 0 ? currentProcessId : Environment.ProcessId;
            _winEventProc = OnWinEvent;
        }

        public event EventHandler<BackgroundTrayTransitionEventArgs> BackgroundTrayTransitionDetected;

        public bool IsRunning
        {
            get
            {
                lock (_sync)
                {
                    return _isRunning;
                }
            }
        }

        public int TrackedWindowCount
        {
            get
            {
                lock (_sync)
                {
                    return _trackedWindows.Count;
                }
            }
        }

        public int PendingVerificationCount
        {
            get
            {
                lock (_sync)
                {
                    return _pendingVerifications.Count;
                }
            }
        }

        public static string NormalizeExecutableKey(string executableNameOrPath)
        {
            if (string.IsNullOrWhiteSpace(executableNameOrPath))
            {
                return string.Empty;
            }

            string trimmed = executableNameOrPath.Trim();
            int lastSep = trimmed.LastIndexOfAny(new[] { '\\', '/' });
            string fileName = lastSep >= 0 ? trimmed.Substring(lastSep + 1) : trimmed;
            return fileName.Trim().ToLowerInvariant();
        }

        public static string DeriveDisplayName(string executableName)
        {
            string normalized = NormalizeExecutableKey(executableName);
            if (string.IsNullOrEmpty(normalized))
            {
                return "App";
            }

            string stem = normalized.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? normalized.Substring(0, normalized.Length - 4)
                : normalized;

            if (string.IsNullOrWhiteSpace(stem))
            {
                return "App";
            }

            return char.ToUpperInvariant(stem[0]) + (stem.Length > 1 ? stem.Substring(1) : string.Empty);
        }

        public static bool IsExcludedProcess(
            int processId,
            string executableName,
            string executablePath,
            int currentProcessId)
        {
            if (processId <= 4 || processId == currentProcessId)
            {
                return true;
            }

            string normalized = NormalizeExecutableKey(executableName);
            if (string.IsNullOrEmpty(normalized) || ExcludedExecutableNames.Contains(normalized))
            {
                return true;
            }

            if (!string.IsNullOrWhiteSpace(executablePath))
            {
                string pathNormalized = executablePath.Replace('/', '\\');
                if (pathNormalized.IndexOf("\\Windows\\SystemApps\\", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    pathNormalized.IndexOf("\\Windows\\ImmersiveControlPanel\\", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }

            return false;
        }

        public void SetMutedApps(IEnumerable<string> mutedExecutables)
        {
            lock (_sync)
            {
                _mutedApps.Clear();
                if (mutedExecutables == null)
                {
                    return;
                }

                foreach (string entry in mutedExecutables)
                {
                    string key = NormalizeExecutableKey(entry);
                    if (!string.IsNullOrEmpty(key))
                    {
                        _mutedApps.Add(key);
                    }
                }
            }
        }

        public bool MuteApp(string executableNameOrPath)
        {
            string key = NormalizeExecutableKey(executableNameOrPath);
            if (string.IsNullOrEmpty(key))
            {
                return false;
            }

            lock (_sync)
            {
                return _mutedApps.Add(key);
            }
        }

        public bool IsAppMuted(string executableNameOrPath)
        {
            string key = NormalizeExecutableKey(executableNameOrPath);
            if (string.IsNullOrEmpty(key))
            {
                return false;
            }

            lock (_sync)
            {
                return _mutedApps.Contains(key);
            }
        }

        public void Start()
        {
            lock (_sync)
            {
                if (_disposed || _isRunning)
                {
                    return;
                }

                _foregroundHook = _platform.SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, _winEventProc);
                _hideHook = _platform.SetWinEventHook(EVENT_OBJECT_HIDE, EVENT_OBJECT_HIDE, _winEventProc);
                _destroyHook = _platform.SetWinEventHook(EVENT_OBJECT_DESTROY, EVENT_OBJECT_DESTROY, _winEventProc);
                _isRunning = true;
            }

            try
            {
                IntPtr currentForeground = _platform.GetForegroundWindow();
                if (currentForeground != IntPtr.Zero)
                {
                    TrackWindowIfEligible(currentForeground);
                }
            }
            catch
            {
                // Best-effort initial foreground seed.
            }
        }

        public void Stop()
        {
            IntPtr foregroundHook;
            IntPtr hideHook;
            IntPtr destroyHook;
            List<CancellationTokenSource> pendingToCancel;

            lock (_sync)
            {
                foregroundHook = _foregroundHook;
                hideHook = _hideHook;
                destroyHook = _destroyHook;
                _foregroundHook = IntPtr.Zero;
                _hideHook = IntPtr.Zero;
                _destroyHook = IntPtr.Zero;
                _isRunning = false;

                pendingToCancel = new List<CancellationTokenSource>(_pendingVerifications.Values);
                _pendingVerifications.Clear();
                _trackedWindows.Clear();
            }

            UnhookSafe(foregroundHook);
            UnhookSafe(hideHook);
            UnhookSafe(destroyHook);

            foreach (CancellationTokenSource cts in pendingToCancel)
            {
                try { cts.Cancel(); } catch { }
                try { cts.Dispose(); } catch { }
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }
                _disposed = true;
            }

            Stop();
        }

        public Task<BackgroundTrayEndTaskOutcome> TryEndBackgroundProcessAsync(
            int processId,
            string expectedExecutableName,
            int gracefulWaitMs = DefaultGracefulCloseWaitMs)
        {
            if (IsExcludedProcess(processId, expectedExecutableName, null, _currentProcessId))
            {
                return Task.FromResult(BackgroundTrayEndTaskOutcome.ExcludedOrSystemProcess);
            }

            return Task.Run(() => _platform.EndProcess(
                processId,
                NormalizeExecutableKey(expectedExecutableName),
                Math.Max(0, gracefulWaitMs)));
        }

        internal void HandleWinEventForTesting(
            uint eventType,
            IntPtr hwnd,
            int idObject,
            int idChild)
        {
            OnWinEvent(IntPtr.Zero, eventType, hwnd, idObject, idChild, 0, 0);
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
            try
            {
                // Fast-path rejection before allocating or calling any Win32 APIs.
                if (idObject != OBJID_WINDOW || idChild != CHILDID_SELF || hwnd == IntPtr.Zero)
                {
                    return;
                }

                if (eventType == EVENT_SYSTEM_FOREGROUND)
                {
                    lock (_sync)
                    {
                        if (_disposed || !_isRunning)
                        {
                            return;
                        }
                    }

                    TrackWindowIfEligible(hwnd);
                    return;
                }

                if (eventType != EVENT_OBJECT_HIDE && eventType != EVENT_OBJECT_DESTROY)
                {
                    return;
                }

                TrackedWindowEntry tracked;
                lock (_sync)
                {
                    if (_disposed || !_isRunning || !_trackedWindows.TryGetValue(hwnd, out tracked))
                    {
                        return;
                    }
                }

                // Ignore windows cloaked by virtual-desktop switches or shell transitions.
                if (eventType == EVENT_OBJECT_HIDE && _platform.IsWindowCloaked(hwnd))
                {
                    return;
                }

                lock (_sync)
                {
                    _trackedWindows.Remove(hwnd);
                }

                ScheduleGracePeriodVerification(tracked);
            }
            catch (Exception ex)
            {
                UiExceptionGuard.LogException("BackgroundTrayTransitionMonitor.OnWinEvent failed", ex);
            }
        }

        private void TrackWindowIfEligible(IntPtr hwnd)
        {
            IntPtr root = _platform.GetRootWindow(hwnd);
            if (root == IntPtr.Zero)
            {
                root = hwnd;
            }

            lock (_sync)
            {
                if (_disposed || !_isRunning)
                {
                    return;
                }

                if (_trackedWindows.TryGetValue(root, out TrackedWindowEntry existing))
                {
                    existing.LastTouchedSeq = ++_touchSequence;
                    return;
                }
            }

            if (!_platform.IsEligibleTopLevelWindow(root))
            {
                return;
            }

            if (!_platform.TryGetWindowProcessId(root, out int pid))
            {
                return;
            }

            if (pid <= 4 || pid == _currentProcessId)
            {
                return;
            }

            if (!_platform.TryGetProcessExecutableInfo(pid, out string exePath, out string exeName, out string displayName))
            {
                return;
            }

            if (IsExcludedProcess(pid, exeName, exePath, _currentProcessId))
            {
                return;
            }

            lock (_sync)
            {
                if (_disposed || !_isRunning)
                {
                    return;
                }

                if (_trackedWindows.Count >= _maxTrackedWindows && !_trackedWindows.ContainsKey(root))
                {
                    EvictOldestTrackedWindowLocked();
                }

                _trackedWindows[root] = new TrackedWindowEntry
                {
                    Hwnd = root,
                    ProcessId = pid,
                    ExecutableName = NormalizeExecutableKey(exeName),
                    ExecutablePath = exePath ?? string.Empty,
                    DisplayName = string.IsNullOrWhiteSpace(displayName) ? DeriveDisplayName(exeName) : displayName,
                    LastTouchedSeq = ++_touchSequence
                };
            }
        }

        private void EvictOldestTrackedWindowLocked()
        {
            IntPtr oldestKey = IntPtr.Zero;
            long oldestSeq = long.MaxValue;
            foreach (KeyValuePair<IntPtr, TrackedWindowEntry> kvp in _trackedWindows)
            {
                if (kvp.Value.LastTouchedSeq < oldestSeq)
                {
                    oldestSeq = kvp.Value.LastTouchedSeq;
                    oldestKey = kvp.Key;
                }
            }

            if (oldestKey != IntPtr.Zero)
            {
                _trackedWindows.Remove(oldestKey);
            }
        }

        private void ScheduleGracePeriodVerification(TrackedWindowEntry tracked)
        {
            CancellationTokenSource cts;
            CancellationTokenSource previousCts = null;

            lock (_sync)
            {
                if (_disposed || !_isRunning)
                {
                    return;
                }

                if (_mutedApps.Contains(tracked.ExecutableName))
                {
                    return;
                }

                if (_pendingVerifications.TryGetValue(tracked.ProcessId, out previousCts))
                {
                    _pendingVerifications.Remove(tracked.ProcessId);
                }
                else if (_pendingVerifications.Count >= _maxPendingVerifications)
                {
                    return;
                }

                cts = new CancellationTokenSource();
                _pendingVerifications[tracked.ProcessId] = cts;
            }

            if (previousCts != null)
            {
                try { previousCts.Cancel(); } catch { }
                try { previousCts.Dispose(); } catch { }
            }

            _ = VerifyAfterGracePeriodAsync(tracked, cts);
        }

        private async Task VerifyAfterGracePeriodAsync(TrackedWindowEntry tracked, CancellationTokenSource cts)
        {
            try
            {
                if (_gracePeriodMs > 0)
                {
                    await _delayAsync(_gracePeriodMs, cts.Token).ConfigureAwait(false);
                }

                if (cts.IsCancellationRequested)
                {
                    return;
                }

                lock (_sync)
                {
                    if (_disposed || !_isRunning || _mutedApps.Contains(tracked.ExecutableName))
                    {
                        return;
                    }
                }

                // Verify process is still alive via OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION) + GetExitCodeProcess.
                if (!_platform.IsProcessStillActive(tracked.ProcessId, tracked.ExecutableName))
                {
                    return;
                }

                // Verify process has no remaining visible or virtual-desktop-cloaked top-level windows.
                if (_platform.HasAnyVisibleOrCloakedTopLevelWindow(tracked.ProcessId))
                {
                    return;
                }

                long nowMs = _clockMs();
                lock (_sync)
                {
                    if (_disposed || !_isRunning || _mutedApps.Contains(tracked.ExecutableName))
                    {
                        return;
                    }

                    if (_perAppCooldownMs > 0 &&
                        _lastAlertByExeMs.TryGetValue(tracked.ExecutableName, out long lastMs) &&
                        nowMs - lastMs < _perAppCooldownMs)
                    {
                        return;
                    }

                    if (_lastAlertByExeMs.Count >= _maxTrackedWindows)
                    {
                        _lastAlertByExeMs.Clear();
                    }

                    _lastAlertByExeMs[tracked.ExecutableName] = nowMs;
                }

                BackgroundTrayTransitionDetected?.Invoke(
                    this,
                    new BackgroundTrayTransitionEventArgs(
                        tracked.ProcessId,
                        tracked.ExecutableName,
                        tracked.ExecutablePath,
                        tracked.DisplayName));
            }
            catch (OperationCanceledException)
            {
                // Expected when superseded or disposed.
            }
            catch
            {
                // Never propagate unhandled background task exceptions.
            }
            finally
            {
                lock (_sync)
                {
                    if (_pendingVerifications.TryGetValue(tracked.ProcessId, out CancellationTokenSource current) &&
                        ReferenceEquals(current, cts))
                    {
                        _pendingVerifications.Remove(tracked.ProcessId);
                    }
                }

                try { cts.Dispose(); } catch { }
            }
        }

        private void UnhookSafe(IntPtr hookHandle)
        {
            if (hookHandle == IntPtr.Zero)
            {
                return;
            }

            try
            {
                _platform.UnhookWinEvent(hookHandle);
            }
            catch
            {
                // Best-effort cleanup during teardown.
            }
        }

        private sealed class Win32BackgroundTrayPlatform : IBackgroundTrayPlatform
        {
            private const uint GA_ROOT = 2u;
            private const uint GW_OWNER = 4u;
            private const int GWL_EXSTYLE = -20;
            private const int WS_EX_TOOLWINDOW = 0x00000080;
            private const int WS_EX_APPWINDOW = 0x00040000;
            private const uint WM_CLOSE = 0x0010u;
            private const int ERROR_ACCESS_DENIED = 5;
            private const int ERROR_INVALID_PARAMETER = 87;

            private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

            [DllImport("user32.dll")]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            private static extern IntPtr SetWinEventHook(
                uint eventMin,
                uint eventMax,
                IntPtr hmodWinEventProc,
                BackgroundTrayWinEventDelegate lpfnWinEventProc,
                uint idProcess,
                uint idThread,
                uint dwFlags);

            [DllImport("user32.dll")]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            [return: MarshalAs(UnmanagedType.Bool)]
            private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

            [DllImport("user32.dll", EntryPoint = "GetForegroundWindow")]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            private static extern IntPtr Win32GetForegroundWindow();

            [DllImport("user32.dll")]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

            [DllImport("user32.dll")]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

            [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

            [DllImport("user32.dll")]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            [return: MarshalAs(UnmanagedType.Bool)]
            private static extern bool IsWindowVisible(IntPtr hWnd);

            [DllImport("user32.dll", CharSet = CharSet.Unicode)]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

            [DllImport("user32.dll")]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

            [DllImport("user32.dll")]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            [return: MarshalAs(UnmanagedType.Bool)]
            private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

            [DllImport("user32.dll", EntryPoint = "PostMessageW")]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            [return: MarshalAs(UnmanagedType.Bool)]
            private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

            [DllImport("dwmapi.dll")]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            private static extern int DwmGetWindowAttribute(
                IntPtr hwnd,
                int dwAttribute,
                out int pvAttribute,
                int cbAttribute);

            [DllImport("kernel32.dll", SetLastError = true)]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            private static extern IntPtr OpenProcess(
                uint dwDesiredAccess,
                [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
                uint dwProcessId);

            [DllImport("kernel32.dll", SetLastError = true)]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            [return: MarshalAs(UnmanagedType.Bool)]
            private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            [return: MarshalAs(UnmanagedType.Bool)]
            private static extern bool QueryFullProcessImageName(
                IntPtr hProcess,
                uint dwFlags,
                StringBuilder lpExeName,
                ref uint lpdwSize);

            [DllImport("kernel32.dll", SetLastError = true)]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            [return: MarshalAs(UnmanagedType.Bool)]
            private static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

            [DllImport("kernel32.dll", SetLastError = true)]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            [return: MarshalAs(UnmanagedType.Bool)]
            private static extern bool CloseHandle(IntPtr hObject);

            public IntPtr SetWinEventHook(uint eventMin, uint eventMax, BackgroundTrayWinEventDelegate callback)
            {
                if (!OperatingSystem.IsWindows())
                {
                    return IntPtr.Zero;
                }

                return SetWinEventHook(
                    eventMin,
                    eventMax,
                    IntPtr.Zero,
                    callback,
                    0,
                    0,
                    WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
            }

            bool IBackgroundTrayPlatform.UnhookWinEvent(IntPtr hookHandle)
            {
                if (!OperatingSystem.IsWindows() || hookHandle == IntPtr.Zero)
                {
                    return false;
                }

                return UnhookWinEvent(hookHandle);
            }

            public IntPtr GetForegroundWindow()
            {
                if (!OperatingSystem.IsWindows())
                {
                    return IntPtr.Zero;
                }

                return Win32GetForegroundWindow();
            }

            public IntPtr GetRootWindow(IntPtr hwnd)
            {
                if (!OperatingSystem.IsWindows() || hwnd == IntPtr.Zero)
                {
                    return IntPtr.Zero;
                }

                IntPtr root = GetAncestor(hwnd, GA_ROOT);
                return root != IntPtr.Zero ? root : hwnd;
            }

            bool IBackgroundTrayPlatform.IsWindowVisible(IntPtr hwnd)
            {
                return OperatingSystem.IsWindows() && hwnd != IntPtr.Zero && IsWindowVisible(hwnd);
            }

            public bool IsWindowCloaked(IntPtr hwnd)
            {
                if (!OperatingSystem.IsWindows() || hwnd == IntPtr.Zero)
                {
                    return false;
                }

                try
                {
                    int hr = DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int));
                    return hr == 0 && cloaked != 0;
                }
                catch
                {
                    return false;
                }
            }

            public bool IsEligibleTopLevelWindow(IntPtr hwnd)
            {
                if (!OperatingSystem.IsWindows() || hwnd == IntPtr.Zero)
                {
                    return false;
                }

                if (!IsWindowVisible(hwnd) || IsWindowCloaked(hwnd))
                {
                    return false;
                }

                if (GetWindow(hwnd, GW_OWNER) != IntPtr.Zero)
                {
                    return false;
                }

                int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
                if ((exStyle & WS_EX_TOOLWINDOW) != 0 && (exStyle & WS_EX_APPWINDOW) == 0)
                {
                    return false;
                }

                var classBuf = new StringBuilder(128);
                if (GetClassName(hwnd, classBuf, classBuf.Capacity) > 0 &&
                    ExcludedWindowClasses.Contains(classBuf.ToString()))
                {
                    return false;
                }

                return true;
            }

            public bool TryGetWindowProcessId(IntPtr hwnd, out int processId)
            {
                processId = 0;
                if (!OperatingSystem.IsWindows() || hwnd == IntPtr.Zero)
                {
                    return false;
                }

                GetWindowThreadProcessId(hwnd, out uint pid);
                if (pid == 0)
                {
                    return false;
                }

                processId = unchecked((int)pid);
                return true;
            }

            public bool TryGetProcessExecutableInfo(
                int processId,
                out string executablePath,
                out string executableName,
                out string displayName)
            {
                executablePath = string.Empty;
                executableName = string.Empty;
                displayName = string.Empty;

                if (!OperatingSystem.IsWindows() || processId <= 4)
                {
                    return false;
                }

                IntPtr hProcess = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, unchecked((uint)processId));
                if (hProcess == IntPtr.Zero)
                {
                    return false;
                }

                try
                {
                    if (!TryQueryImagePath(hProcess, out string path))
                    {
                        return false;
                    }

                    executablePath = path;
                    executableName = Path.GetFileName(path);
                    displayName = DeriveDisplayName(executableName);
                    return !string.IsNullOrWhiteSpace(executableName);
                }
                finally
                {
                    CloseHandle(hProcess);
                }
            }

            public bool IsProcessStillActive(int processId, string expectedExecutableName)
            {
                if (!OperatingSystem.IsWindows() || processId <= 4)
                {
                    return false;
                }

                IntPtr hProcess = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, unchecked((uint)processId));
                if (hProcess == IntPtr.Zero)
                {
                    return false;
                }

                try
                {
                    if (!GetExitCodeProcess(hProcess, out uint exitCode) || exitCode != STILL_ACTIVE)
                    {
                        return false;
                    }

                    if (!string.IsNullOrEmpty(expectedExecutableName) &&
                        TryQueryImagePath(hProcess, out string currentPath))
                    {
                        string currentExe = NormalizeExecutableKey(currentPath);
                        if (!string.Equals(currentExe, NormalizeExecutableKey(expectedExecutableName), StringComparison.OrdinalIgnoreCase))
                        {
                            return false;
                        }
                    }

                    return true;
                }
                finally
                {
                    CloseHandle(hProcess);
                }
            }

            public bool HasAnyVisibleOrCloakedTopLevelWindow(int processId)
            {
                if (!OperatingSystem.IsWindows() || processId <= 4)
                {
                    return false;
                }

                bool found = false;
                uint targetPid = unchecked((uint)processId);
                EnumWindows((hwnd, _) =>
                {
                    GetWindowThreadProcessId(hwnd, out uint pid);
                    if (pid != targetPid)
                    {
                        return true;
                    }

                    if (GetWindow(hwnd, GW_OWNER) != IntPtr.Zero)
                    {
                        return true;
                    }

                    int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
                    if ((exStyle & WS_EX_TOOLWINDOW) != 0 && (exStyle & WS_EX_APPWINDOW) == 0)
                    {
                        return true;
                    }

                    if (IsWindowVisible(hwnd) || IsWindowCloaked(hwnd))
                    {
                        found = true;
                        return false;
                    }

                    return true;
                }, IntPtr.Zero);

                return found;
            }

            public BackgroundTrayEndTaskOutcome EndProcess(
                int processId,
                string expectedExecutableName,
                int gracefulWaitMs)
            {
                if (!OperatingSystem.IsWindows() || processId <= 4)
                {
                    return BackgroundTrayEndTaskOutcome.ExcludedOrSystemProcess;
                }

                uint targetPid = unchecked((uint)processId);

                // 1. Verify liveness & executable identity before sending WM_CLOSE.
                IntPtr hQuery = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, targetPid);
                if (hQuery == IntPtr.Zero)
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err == ERROR_ACCESS_DENIED)
                    {
                        return BackgroundTrayEndTaskOutcome.AccessDenied;
                    }
                    if (err == ERROR_INVALID_PARAMETER)
                    {
                        return BackgroundTrayEndTaskOutcome.AlreadyExited;
                    }
                    return BackgroundTrayEndTaskOutcome.Failed;
                }

                try
                {
                    if (!GetExitCodeProcess(hQuery, out uint exitCode) || exitCode != STILL_ACTIVE)
                    {
                        return BackgroundTrayEndTaskOutcome.AlreadyExited;
                    }

                    if (!string.IsNullOrEmpty(expectedExecutableName) &&
                        TryQueryImagePath(hQuery, out string currentPath) &&
                        !string.Equals(NormalizeExecutableKey(currentPath), expectedExecutableName, StringComparison.OrdinalIgnoreCase))
                    {
                        return BackgroundTrayEndTaskOutcome.AlreadyExited;
                    }
                }
                finally
                {
                    CloseHandle(hQuery);
                }

                // 2. Request graceful close via WM_CLOSE on windows owned by this process.
                EnumWindows((hwnd, _) =>
                {
                    GetWindowThreadProcessId(hwnd, out uint pid);
                    if (pid == targetPid)
                    {
                        PostMessage(hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                    }
                    return true;
                }, IntPtr.Zero);

                if (gracefulWaitMs > 0)
                {
                    int waited = 0;
                    const int stepMs = 50;
                    while (waited < gracefulWaitMs)
                    {
                        Thread.Sleep(Math.Min(stepMs, gracefulWaitMs - waited));
                        waited += stepMs;
                        if (!IsProcessStillActive(processId, expectedExecutableName))
                        {
                            return BackgroundTrayEndTaskOutcome.StoppedGracefully;
                        }
                    }
                }

                // 3. Fallback to TerminateProcess for user-owned process; never fail silently on permission error.
                IntPtr hTerminate = OpenProcess(PROCESS_TERMINATE | PROCESS_QUERY_LIMITED_INFORMATION, false, targetPid);
                if (hTerminate == IntPtr.Zero)
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err == ERROR_ACCESS_DENIED)
                    {
                        return BackgroundTrayEndTaskOutcome.AccessDenied;
                    }
                    if (err == ERROR_INVALID_PARAMETER)
                    {
                        return BackgroundTrayEndTaskOutcome.AlreadyExited;
                    }
                    return BackgroundTrayEndTaskOutcome.Failed;
                }

                try
                {
                    if (!GetExitCodeProcess(hTerminate, out uint exitCode) || exitCode != STILL_ACTIVE)
                    {
                        return BackgroundTrayEndTaskOutcome.StoppedGracefully;
                    }

                    if (!string.IsNullOrEmpty(expectedExecutableName) &&
                        TryQueryImagePath(hTerminate, out string currentPath) &&
                        !string.Equals(NormalizeExecutableKey(currentPath), expectedExecutableName, StringComparison.OrdinalIgnoreCase))
                    {
                        return BackgroundTrayEndTaskOutcome.AlreadyExited;
                    }

                    if (!TerminateProcess(hTerminate, 1))
                    {
                        int err = Marshal.GetLastWin32Error();
                        return err == ERROR_ACCESS_DENIED
                            ? BackgroundTrayEndTaskOutcome.AccessDenied
                            : BackgroundTrayEndTaskOutcome.Failed;
                    }

                    return BackgroundTrayEndTaskOutcome.Terminated;
                }
                finally
                {
                    CloseHandle(hTerminate);
                }
            }

            private static bool TryQueryImagePath(IntPtr hProcess, out string imagePath)
            {
                var buffer = new StringBuilder(1024);
                uint size = (uint)buffer.Capacity;
                if (QueryFullProcessImageName(hProcess, 0, buffer, ref size) && size > 0)
                {
                    imagePath = buffer.ToString();
                    return true;
                }

                imagePath = string.Empty;
                return false;
            }
        }
    }
}
