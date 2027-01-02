using System;
using System.Diagnostics;
using System.Threading;

namespace IslandOS.UI
{
    public enum StartupRouteKind
    {
        NormalUi,
        DataGuardHelper,
        RecorderCliCommand,
        OcrImageCli
    }

    public sealed class StartupDispatchPlan
    {
        public StartupRouteKind Route { get; init; }
        public string CliCommandText { get; init; } = "";
        public AppLaunchOptions LaunchOptions { get; init; } = new AppLaunchOptions();
        public bool IsPostUpdateRelaunch { get; init; }
    }

    public sealed class AppLaunchOptions
    {
        public bool IsAutoStartup { get; init; }
        public bool IsSmokeTest { get; init; }
    }

    /// <summary>
    /// Pure, platform-independent startup argument routing, launch lifecycle, and single-instance lock policy (unit tested).
    /// </summary>
    public static class AppLaunchPolicy
    {
        public const string StartupFlag = "--startup";
        public const string SmokeTestFlag = "--smoke-test";
        public const string SingleInstanceMutexName = @"Local\IslandOS_SingleInstance_Mutex_v1";

        /// <summary>
        /// Bounded window for a relaunched instance (e.g., after silent /RELAUNCH=1 upgrade)
        /// to wait for an exiting instance to release the single-instance mutex.
        /// </summary>
        public static readonly TimeSpan SingleInstanceAcquireTimeout = TimeSpan.FromSeconds(5);

        public static readonly TimeSpan SingleInstanceRetryInterval = TimeSpan.FromMilliseconds(100);
        public static readonly TimeSpan SmokeTestExitDelay = TimeSpan.FromSeconds(2);
        public static readonly TimeSpan SmokeTestInitialSettleDelay = TimeSpan.FromMilliseconds(400);
        public static readonly TimeSpan SmokeTestStepDelay = TimeSpan.FromMilliseconds(100);
        public static readonly TimeSpan SmokeTestCollapseSettleDelay = TimeSpan.FromMilliseconds(350);
        public const string SmokeTestCompletedMarker = "Smoke test completed cleanly.";

        /// <summary>
        /// Ordered list of all 11 tabs exercised during --smoke-test expansion and tab switching.
        /// </summary>
        public static readonly string[] SmokeTestTabSequence =
        {
            "Media",
            "System",
            "DataGuard",
            "Record",
            "Voice",
            "Calendar",
            "Tasks",
            "Clipboard",
            "Shelf",
            "Pomodoro",
            "Settings"
        };

        public static bool ShouldScheduleSmokeTestExit(bool isSmokeTest)
        {
            return isSmokeTest;
        }

        /// <summary>
        /// Resolves startup arguments before WinUI Application.Start runs:
        /// 1) Data Guard elevated helper mode (--data-guard-helper)
        /// 2) Screen recorder CLI forwarding (--cmd / --record-cmd)
        /// 3) Standard desktop UI launch (with --startup, --smoke-test, --post-update flags)
        /// </summary>
        public static StartupDispatchPlan ResolveStartupRoute(string[] args)
        {
            if (args != null && args.Length > 0 &&
                string.Equals(args[0], DataGuardPipeProtocol.HelperFlag, StringComparison.Ordinal))
            {
                return new StartupDispatchPlan
                {
                    Route = StartupRouteKind.DataGuardHelper
                };
            }

            if (args != null && args.Length >= 2 &&
                (string.Equals(args[0], ScreenRecorderCommandParser.CliFlag, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(args[0], ScreenRecorderCommandParser.LegacyCliFlag, StringComparison.OrdinalIgnoreCase)))
            {
                return new StartupDispatchPlan
                {
                    Route = StartupRouteKind.RecorderCliCommand,
                    CliCommandText = string.Join(" ", args, 1, args.Length - 1)
                };
            }

            if (args != null && args.Length >= 2 &&
                string.Equals(args[0], LiveTextSelectionEngine.OcrImageCliFlag, StringComparison.OrdinalIgnoreCase))
            {
                string imagePath = args.Length == 2
                    ? args[1]
                    : string.Join(" ", args, 1, args.Length - 1);
                return new StartupDispatchPlan
                {
                    Route = StartupRouteKind.OcrImageCli,
                    CliCommandText = imagePath
                };
            }

            return new StartupDispatchPlan
            {
                Route = StartupRouteKind.NormalUi,
                LaunchOptions = ParseLaunchOptions(args),
                IsPostUpdateRelaunch = AppUpdatePolicy.HasPostUpdateRelaunchArg(args)
            };
        }

        /// <summary>
        /// Executes the standard UI launch lifecycle with strict ordering:
        /// 1) Acquire single-instance lock (bounded wait on post-update relaunch).
        /// 2) Unless smoke-testing, check and apply any pending update (releasing lock before handoff).
        /// 3) In smoke-test mode, verify native core exports before starting UI.
        /// 4) Start UI application and always release single-instance lock in finally.
        /// </summary>
        public static int ExecuteNormalLaunchLifecycle(
            AppLaunchOptions options,
            bool isPostUpdateRelaunch,
            Func<bool, bool> tryAcquireSingleInstanceLock,
            Action onSingleInstanceLockFailed,
            Func<bool> tryApplyPendingUpdateOnLaunch,
            Action onStartingUi,
            Action verifyNativeCoreLoaded,
            Action runUiApplication,
            Func<bool> hasSmokeTestFailed,
            Action<Exception> onFatalException,
            Action releaseSingleInstanceLock)
        {
            bool isSmokeTest = options?.IsSmokeTest ?? false;

            if (tryAcquireSingleInstanceLock == null || !tryAcquireSingleInstanceLock(isPostUpdateRelaunch))
            {
                onSingleInstanceLockFailed?.Invoke();
                return isSmokeTest ? 1 : 0;
            }

            try
            {
                if (!isSmokeTest && tryApplyPendingUpdateOnLaunch != null && tryApplyPendingUpdateOnLaunch())
                {
                    releaseSingleInstanceLock?.Invoke();
                    return 0;
                }

                onStartingUi?.Invoke();

                if (isSmokeTest)
                {
                    verifyNativeCoreLoaded?.Invoke();
                }

                runUiApplication?.Invoke();

                if (isSmokeTest)
                {
                    return (hasSmokeTestFailed != null && hasSmokeTestFailed()) ? 1 : 0;
                }

                return 0;
            }
            catch (Exception ex)
            {
                onFatalException?.Invoke(ex);
                return 1;
            }
            finally
            {
                releaseSingleInstanceLock?.Invoke();
            }
        }

        public static AppLaunchOptions ParseLaunchOptions(string[] args)
        {
            bool isAutoStartup = false;
            bool isSmokeTest = false;

            if (args != null)
            {
                for (int i = 0; i < args.Length; i++)
                {
                    if (string.Equals(args[i], StartupFlag, StringComparison.OrdinalIgnoreCase))
                    {
                        isAutoStartup = true;
                    }
                    else if (string.Equals(args[i], SmokeTestFlag, StringComparison.OrdinalIgnoreCase))
                    {
                        isSmokeTest = true;
                    }
                }
            }

            return new AppLaunchOptions
            {
                IsAutoStartup = isAutoStartup,
                IsSmokeTest = isSmokeTest
            };
        }

        public static bool TryAcquireSingleInstanceMutex(
            string mutexName,
            TimeSpan waitTimeout,
            out Mutex acquiredMutex,
            TimeSpan? retryInterval = null)
        {
            acquiredMutex = null;
            if (string.IsNullOrWhiteSpace(mutexName))
            {
                return true;
            }

            TimeSpan effectiveTimeout = waitTimeout < TimeSpan.Zero ? TimeSpan.Zero : waitTimeout;
            TimeSpan pollInterval = retryInterval ?? SingleInstanceRetryInterval;
            if (pollInterval <= TimeSpan.Zero)
            {
                pollInterval = TimeSpan.FromMilliseconds(50);
            }

            Mutex mutex = null;
            try
            {
                mutex = new Mutex(initiallyOwned: true, name: mutexName, out bool createdNew);
                if (createdNew)
                {
                    acquiredMutex = mutex;
                    return true;
                }

                var sw = Stopwatch.StartNew();
                while (true)
                {
                    TimeSpan remaining = effectiveTimeout - sw.Elapsed;
                    int waitMs = remaining <= TimeSpan.Zero
                        ? 0
                        : (int)Math.Min(remaining.TotalMilliseconds, pollInterval.TotalMilliseconds);

                    try
                    {
                        if (mutex.WaitOne(waitMs, exitContext: false))
                        {
                            acquiredMutex = mutex;
                            return true;
                        }
                    }
                    catch (AbandonedMutexException)
                    {
                        // Previous instance exited abnormally; we now own the mutex.
                        acquiredMutex = mutex;
                        return true;
                    }

                    if (sw.Elapsed >= effectiveTimeout)
                    {
                        try { mutex.Dispose(); } catch { }
                        return false;
                    }
                }
            }
            catch (UnauthorizedAccessException)
            {
                // Another instance at a different elevation owns the mutex.
                try { mutex?.Dispose(); } catch { }
                return false;
            }
            catch
            {
                try { mutex?.Dispose(); } catch { }
                return true;
            }
        }
    }
}
