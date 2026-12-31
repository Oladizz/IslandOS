using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace IslandOS.UI
{
    /// <summary>
    /// Gentle working-set trimmer tuned for 8 GB RAM Windows laptops.
    /// Enforces a cooldown so startup/idle trimming never causes page-fault thrashing.
    /// </summary>
    public static class MemoryOptimizer
    {
        public const long DefaultMinIntervalMs = 30_000;
        private static long _lastTrimTickMs;

        [DllImport("kernel32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetProcessWorkingSetSize(
            IntPtr hProcess,
            IntPtr dwMinimumWorkingSetSize,
            IntPtr dwMaximumWorkingSetSize);

        /// <summary>
        /// Pure cooldown check (unit-tested cross-platform).
        /// </summary>
        public static bool ShouldRunTrim(long nowTickMs, long lastTrimTickMs, long minIntervalMs = DefaultMinIntervalMs)
        {
            if (minIntervalMs <= 0) return true;
            if (lastTrimTickMs <= 0) return true;
            long elapsed = nowTickMs - lastTrimTickMs;
            return elapsed < 0 || elapsed >= minIntervalMs;
        }

        /// <summary>
        /// Optionally triggers a non-blocking compacting Gen2 GC and asks Windows
        /// to page out cold startup/idle memory from the process working set.
        /// Returns true if a trim actually executed (not skipped by cooldown).
        /// </summary>
        public static bool TrimWorkingSet(bool triggerOptimizedGc = false, long minIntervalMs = DefaultMinIntervalMs)
        {
            long now = Environment.TickCount64;
            long prev = Interlocked.Read(ref _lastTrimTickMs);
            if (!ShouldRunTrim(now, prev, minIntervalMs))
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _lastTrimTickMs, now, prev) != prev)
            {
                return false;
            }

            try
            {
                if (triggerOptimizedGc)
                {
                    GC.Collect(2, GCCollectionMode.Optimized, blocking: false, compacting: true);
                }

                if (OperatingSystem.IsWindows())
                {
                    SetProcessWorkingSetSize(GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1));
                }
            }
            catch
            {
                // Best-effort optimization; never fail the app if the OS refuses trimming.
            }

            return true;
        }
    }
}
