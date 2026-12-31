using System;
using System.Diagnostics;
using System.Threading;

namespace IslandOS.UI
{
    public sealed class AppLaunchOptions
    {
        public bool IsAutoStartup { get; init; }
        public bool IsSmokeTest { get; init; }
    }

    /// <summary>
    /// Pure, platform-independent startup argument and single-instance lock policy (unit tested).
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
