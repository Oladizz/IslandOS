using System;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Threading;

namespace IslandOS.UI
{
    /// <summary>
    /// Gentle memory optimizer tuned for 8 GB RAM Windows laptops.
    /// Uses managed Gen2/LOH compaction during normal idle periods and reserves OS working-set
    /// eviction for explicit user requests or extreme system memory pressure (> 85%).
    /// Enforces a cooldown so startup/idle maintenance never causes page-fault thrashing.
    /// </summary>
    public static class MemoryOptimizer
    {
        public const long DefaultMinIntervalMs = 30_000;
        public const long IdleSafetyNetMinIntervalMs = 5 * 60_000;
        public const long DefaultIdleTrimWorkingSetThresholdBytes = 180L * 1024 * 1024;
        public const int DefaultIdleTrimMemoryLoadThresholdPercent = 80;
        public const int HighMemoryEvictionThresholdPercent = 85;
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
        /// Pure policy deciding whether to invoke OS working-set eviction (SetProcessWorkingSetSize).
        /// Eviction is reserved for explicit user requests or extreme system memory pressure (> 85%).
        /// </summary>
        public static bool ShouldEvictWorkingSet(bool allowWorkingSetEviction, int? systemMemoryLoadPercent)
        {
            if (allowWorkingSetEviction)
            {
                return true;
            }

            return systemMemoryLoadPercent.HasValue &&
                   systemMemoryLoadPercent.Value > HighMemoryEvictionThresholdPercent;
        }

        /// <summary>
        /// Computes integer system memory load percentage from GC memory info counters.
        /// Returns null when total available memory is unavailable (zero or negative) so
        /// constrained environments safely skip hard working-set eviction.
        /// </summary>
        public static int? ComputeMemoryLoadPercent(long memoryLoadBytes, long totalAvailableMemoryBytes)
        {
            if (totalAvailableMemoryBytes <= 0 || memoryLoadBytes < 0)
            {
                return null;
            }

            double percent = (double)memoryLoadBytes * 100.0 / totalAvailableMemoryBytes;
            if (percent > 100.0)
            {
                return 100;
            }

            return (int)percent;
        }

        private static int? TryGetSystemMemoryLoadPercent()
        {
            try
            {
                GCMemoryInfo gcInfo = GC.GetGCMemoryInfo();
                return ComputeMemoryLoadPercent(gcInfo.MemoryLoadBytes, gcInfo.TotalAvailableMemoryBytes);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Pure pressure-gated policy for idle working-set trimming.
        /// With Windows App SDK 1.6 IL trimming reducing resident memory directly,
        /// idle working-set page-out is only used as an optional safety net when the
        /// process working set or overall system memory load exceeds thresholds.
        /// </summary>
        public static bool ShouldRunIdleSafetyNetTrim(
            long workingSetBytes,
            int systemMemoryLoadPercent,
            long workingSetThresholdBytes = DefaultIdleTrimWorkingSetThresholdBytes,
            int systemMemoryLoadThresholdPercent = DefaultIdleTrimMemoryLoadThresholdPercent)
        {
            bool exceedsWorkingSet = workingSetThresholdBytes > 0 && workingSetBytes >= workingSetThresholdBytes;
            bool exceedsSystemLoad = systemMemoryLoadThresholdPercent > 0 && systemMemoryLoadPercent >= systemMemoryLoadThresholdPercent;
            return exceedsWorkingSet || exceedsSystemLoad;
        }

        /// <summary>
        /// Runs working-set trimming only if process or system memory pressure warrants it.
        /// Returns true if a trim actually executed.
        /// </summary>
        public static bool TryTrimWorkingSetAsSafetyNet(
            int systemMemoryLoadPercent,
            bool triggerOptimizedGc = true,
            long minIntervalMs = IdleSafetyNetMinIntervalMs,
            long workingSetThresholdBytes = DefaultIdleTrimWorkingSetThresholdBytes,
            int systemMemoryLoadThresholdPercent = DefaultIdleTrimMemoryLoadThresholdPercent)
        {
            long workingSetBytes = Environment.WorkingSet;
            if (!ShouldRunIdleSafetyNetTrim(
                workingSetBytes,
                systemMemoryLoadPercent,
                workingSetThresholdBytes,
                systemMemoryLoadThresholdPercent))
            {
                return false;
            }

            return TrimWorkingSet(
                triggerOptimizedGc: triggerOptimizedGc,
                minIntervalMs: minIntervalMs,
                allowWorkingSetEviction: false,
                systemMemoryLoadPercent: systemMemoryLoadPercent);
        }

        /// <summary>
        /// Optionally triggers a non-blocking compacting Gen2 + LOH GC, and invokes OS
        /// working-set eviction only on explicit user requests or when system RAM load
        /// exceeds <see cref="HighMemoryEvictionThresholdPercent"/>.
        /// Returns true if optimization actually executed (not skipped by cooldown).
        /// </summary>
        public static bool TrimWorkingSet(
            bool triggerOptimizedGc = false,
            long minIntervalMs = DefaultMinIntervalMs,
            bool allowWorkingSetEviction = false,
            int? systemMemoryLoadPercent = null)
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
                    GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                    GC.Collect(2, GCCollectionMode.Optimized, blocking: false, compacting: true);
                }

                int? effectiveMemoryLoadPercent = allowWorkingSetEviction
                    ? systemMemoryLoadPercent
                    : (systemMemoryLoadPercent ?? TryGetSystemMemoryLoadPercent());

                if (OperatingSystem.IsWindows() && ShouldEvictWorkingSet(allowWorkingSetEviction, effectiveMemoryLoadPercent))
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
