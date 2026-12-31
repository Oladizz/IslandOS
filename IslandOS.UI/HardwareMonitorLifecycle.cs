using System;
using System.Threading.Tasks;

namespace IslandOS.UI
{
    /// <summary>
    /// Idempotent start/stop lifecycle tracker for event-driven hardware monitors
    /// (AudioVolumeController, BluetoothMonitor, power/raw-input listeners).
    /// </summary>
    public sealed class MonitorLifecycleState
    {
        private readonly object _sync = new object();
        private bool _isRunning;
        private int _startCount;
        private int _stopCount;

        public bool IsRunning
        {
            get
            {
                lock (_sync) return _isRunning;
            }
        }

        public int StartCount
        {
            get
            {
                lock (_sync) return _startCount;
            }
        }

        public int StopCount
        {
            get
            {
                lock (_sync) return _stopCount;
            }
        }

        public bool TryStart()
        {
            lock (_sync)
            {
                if (_isRunning) return false;
                _isRunning = true;
                _startCount++;
                return true;
            }
        }

        public bool TryStop()
        {
            lock (_sync)
            {
                if (!_isRunning) return false;
                _isRunning = false;
                _stopCount++;
                return true;
            }
        }

        public void ResetForFailure()
        {
            lock (_sync)
            {
                _isRunning = false;
            }
        }
    }

    /// <summary>
    /// Coordinates idempotent disposal of all hardware monitors and WinEvent hooks on shutdown.
    /// </summary>
    public sealed class HardwareMonitorLifecycleController
    {
        private bool _disposed;

        public bool IsDisposed => _disposed;

        public bool TryBeginDispose()
        {
            if (_disposed) return false;
            _disposed = true;
            return true;
        }

        public void DisposeAll(params Action[] cleanupActions)
        {
            if (!TryBeginDispose() || cleanupActions == null) return;

            for (int i = 0; i < cleanupActions.Length; i++)
            {
                try { cleanupActions[i]?.Invoke(); } catch { }
            }
        }
    }

    /// <summary>
    /// Pure one-shot debounce and allocation-free sample coordinate policy for adaptive Top Edge Line contrast.
    /// </summary>
    public static class TopLineContrastDebouncePolicy
    {
        public static readonly TimeSpan DebounceInterval = TimeSpan.FromMilliseconds(160);

        public static bool CanScheduleRefresh(
            bool hardwareMonitorsDisposed,
            bool isHidden,
            bool isCollapsedTopLineActive)
        {
            return !hardwareMonitorsDisposed && !isHidden && isCollapsedTopLineActive;
        }

        public static void ScheduleOneShotRefresh(
            bool hardwareMonitorsDisposed,
            bool isHidden,
            bool isCollapsedTopLineActive,
            Action stopTimer,
            Action startTimer)
        {
            if (!CanScheduleRefresh(hardwareMonitorsDisposed, isHidden, isCollapsedTopLineActive))
            {
                return;
            }

            stopTimer?.Invoke();
            startTimer?.Invoke();
        }

        public static void ExecuteOneShotTick(Action stopTimer, Action sampleContrast)
        {
            stopTimer?.Invoke();
            sampleContrast?.Invoke();
        }

        public static void ComputeSampleXPositions(
            int centerX,
            int spreadPx,
            int monitorX,
            int monitorWidth,
            Span<int> destination)
        {
            int maxX = monitorX + Math.Max(1, monitorWidth) - 1;
            if (destination.Length >= 1) destination[0] = Math.Clamp(centerX - spreadPx, monitorX, maxX);
            if (destination.Length >= 2) destination[1] = Math.Clamp(centerX, monitorX, maxX);
            if (destination.Length >= 3) destination[2] = Math.Clamp(centerX + spreadPx, monitorX, maxX);
        }
    }

    /// <summary>
    /// Pure one-time gate ensuring expanded-panel styling is deferred until first expansion.
    /// </summary>
    public sealed class DeferredExpandedStyleGate
    {
        public bool IsStyled { get; private set; }

        public bool EnsureStyled(Action applyStyling)
        {
            if (IsStyled) return false;
            IsStyled = true;
            applyStyling?.Invoke();
            return true;
        }
    }

    /// <summary>
    /// Pure lifecycle orchestrator for update-install handoff and clean application exit ordering.
    /// </summary>
    public static class ShellLifecycleCoordinator
    {
        public static async Task<bool> ExecuteUpdateInstallSequenceAsync(
            Func<Task> flushJsonStoreAsync,
            Action releaseSingleInstanceLock,
            Func<bool> tryLaunchPendingUpdate,
            Func<Task> shutdownAndExitAsync,
            Action reacquireSingleInstanceLock)
        {
            if (flushJsonStoreAsync != null)
            {
                try { await flushJsonStoreAsync().ConfigureAwait(false); } catch { }
            }

            releaseSingleInstanceLock?.Invoke();

            bool launched = tryLaunchPendingUpdate != null && tryLaunchPendingUpdate();
            if (launched)
            {
                if (shutdownAndExitAsync != null)
                {
                    await shutdownAndExitAsync().ConfigureAwait(false);
                }
                return true;
            }

            reacquireSingleInstanceLock?.Invoke();
            return false;
        }

        public static async Task ExecuteAppExitSequenceAsync(
            Func<Task> shutdownDataGuardAsync,
            Action cleanupHardwareMonitors,
            Func<Task> flushAndDisposeResourcesAsync,
            Action exitApplication)
        {
            if (shutdownDataGuardAsync != null)
            {
                await shutdownDataGuardAsync().ConfigureAwait(false);
            }

            cleanupHardwareMonitors?.Invoke();

            if (flushAndDisposeResourcesAsync != null)
            {
                await flushAndDisposeResourcesAsync().ConfigureAwait(false);
            }

            exitApplication?.Invoke();
        }
    }
}
