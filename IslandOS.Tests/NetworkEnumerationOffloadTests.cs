using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using IslandOS.UI;
using Xunit;
using Xunit.Abstractions;

namespace IslandOS.Tests
{
    public sealed class NetworkEnumerationOffloadTests
    {
        private readonly ITestOutputHelper _output;

        public NetworkEnumerationOffloadTests(ITestOutputHelper output)
        {
            _output = output;
        }

        [Fact]
        public async Task SystemMetricsCollector_ConcurrentCollectRamOnlyAndResetSamples_IsThreadSafeAndCountsAccurately()
        {
            var collector = new SystemMetricsCollector();
            const int fullIterationsPerWorker = 10;
            const int fullWorkers = 3;
            const int ramIterationsPerWorker = 50;
            const int ramWorkers = 3;
            const int resetIterations = 60;

            var exceptions = new ConcurrentBag<Exception>();
            var tasks = new Task[fullWorkers + ramWorkers + 1];

            for (int w = 0; w < fullWorkers; w++)
            {
                tasks[w] = Task.Run(() =>
                {
                    try
                    {
                        for (int i = 0; i < fullIterationsPerWorker; i++)
                        {
                            var snap = collector.Collect();
                            Assert.NotNull(snap);
                            Assert.True(snap.CpuPercent >= 0 && snap.CpuPercent <= 100);
                            Assert.True(snap.NetDownBytesPerSec >= 0);
                            Assert.True(snap.NetUpBytesPerSec >= 0);
                        }
                    }
                    catch (Exception ex)
                    {
                        exceptions.Add(ex);
                    }
                });
            }

            for (int w = 0; w < ramWorkers; w++)
            {
                tasks[fullWorkers + w] = Task.Run(() =>
                {
                    try
                    {
                        for (int i = 0; i < ramIterationsPerWorker; i++)
                        {
                            var ram = collector.CollectRamOnly();
                            Assert.True(ram.RamPercent >= 0 && ram.RamPercent <= 100);
                        }
                    }
                    catch (Exception ex)
                    {
                        exceptions.Add(ex);
                    }
                });
            }

            tasks[fullWorkers + ramWorkers] = Task.Run(() =>
            {
                try
                {
                    for (int i = 0; i < resetIterations; i++)
                    {
                        collector.ResetSamples();
                        Thread.Yield();
                    }
                }
                catch (Exception ex)
                {
                    exceptions.Add(ex);
                }
            });

            await Task.WhenAll(tasks);

            Assert.Empty(exceptions);
            Assert.Equal(fullWorkers * fullIterationsPerWorker, collector.FullCollectCount);
            Assert.Equal(ramWorkers * ramIterationsPerWorker, collector.RamOnlyCollectCount);
        }

        [Fact]
        public void SystemMetricsRefreshGate_EnforcesSingleFlightCoalescingAndGenerationStalenessGuard()
        {
            var gate = new SystemMetricsRefreshGate();

            // First tick acquires single-flight slot.
            Assert.True(gate.TryBegin(out int gen1));
            Assert.True(gate.IsInFlight);
            Assert.Equal(0, gen1);

            // Overlapping ticks are skipped while a collection is active.
            Assert.False(gate.TryBegin(out _));
            Assert.False(gate.TryBegin(out _));

            // Matching generation applies only when not disposed and System panel is visible.
            Assert.True(gate.ShouldApply(gen1, isDisposed: false, isSystemPanelVisible: true));
            Assert.False(gate.ShouldApply(gen1, isDisposed: true, isSystemPanelVisible: true));
            Assert.False(gate.ShouldApply(gen1, isDisposed: false, isSystemPanelVisible: false));

            // Advancing generation (e.g. SelectTabUI ResetSamples) invalidates the in-flight snapshot.
            int gen2 = gate.AdvanceGeneration();
            Assert.Equal(1, gen2);
            Assert.False(gate.ShouldApply(gen1, isDisposed: false, isSystemPanelVisible: true));
            Assert.True(gate.ShouldApply(gen2, isDisposed: false, isSystemPanelVisible: true));

            // Completing releases single-flight so the next tick captures the new generation.
            gate.Complete();
            Assert.False(gate.IsInFlight);
            Assert.True(gate.TryBegin(out int capturedGen2));
            Assert.Equal(gen2, capturedGen2);
            gate.Complete();
        }

        [Fact]
        public async Task NetworkStatusDebouncer_CoalescesRapidBurstsIntoSingleProbe()
        {
            using var debouncer = new NetworkStatusDebouncer(debounceMs: 120);
            debouncer.MarkBaselineCompleted();

            int probeCount = 0;
            int appliedCount = 0;
            bool lastAllowAlert = false;
            var appliedTcs = new TaskCompletionSource<WifiConnectionSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);

            for (int i = 0; i < 15; i++)
            {
                int eventIndex = i;
                bool scheduled = debouncer.Schedule(
                    allowAlert: true,
                    probeOnBackground: _ =>
                    {
                        Interlocked.Increment(ref probeCount);
                        return new WifiConnectionSnapshot
                        {
                            IsWifiConnected = true,
                            WifiSsid = $"OfficeWiFi-{eventIndex}",
                            IsEthernetConnected = false,
                            EthernetName = "",
                            EthernetSpeedMbps = 0
                        };
                    },
                    onSnapshotReady: (snap, effectiveAllowAlert, seq, token) =>
                    {
                        if (!token.IsCancellationRequested && debouncer.IsCurrent(seq))
                        {
                            Interlocked.Increment(ref appliedCount);
                            lastAllowAlert = effectiveAllowAlert;
                            appliedTcs.TrySetResult(snap);
                        }
                    });

                Assert.True(scheduled);
                await Task.Delay(5);
            }

            var completed = await Task.WhenAny(appliedTcs.Task, Task.Delay(2000));
            Assert.Same(appliedTcs.Task, completed);

            // Give any stray tasks time to settle and confirm strictly one probe ran.
            await Task.Delay(180);
            Assert.Equal(1, Volatile.Read(ref probeCount));
            Assert.Equal(1, Volatile.Read(ref appliedCount));
            Assert.True(lastAllowAlert);
            var appliedSnap = await appliedTcs.Task;
            Assert.Equal("OfficeWiFi-14", appliedSnap.WifiSsid);
        }

        [Fact]
        public async Task NetworkStatusDebouncer_SuppressesAlertsBeforeBaselineAndCancelsOnDispose()
        {
            using var debouncer = new NetworkStatusDebouncer(debounceMs: 60);

            // 1. Before MarkBaselineCompleted(), allowAlert must be suppressed to prevent false startup alerts.
            var earlyApplied = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Assert.True(debouncer.Schedule(
                allowAlert: true,
                probeOnBackground: _ => new WifiConnectionSnapshot { IsWifiConnected = true, WifiSsid = "Home" },
                onSnapshotReady: (_, effectiveAllowAlert, _, _) => earlyApplied.TrySetResult(effectiveAllowAlert)));

            var earlyDone = await Task.WhenAny(earlyApplied.Task, Task.Delay(1500));
            Assert.Same(earlyApplied.Task, earlyDone);
            bool earlyAllowAlert = await earlyApplied.Task;
            Assert.False(earlyAllowAlert, "Alerts must be suppressed before baseline completes.");

            // 2. Dispose() cancels any pending debounced probe before it executes.
            int probeAfterDispose = 0;
            Assert.True(debouncer.Schedule(
                allowAlert: true,
                probeOnBackground: _ =>
                {
                    Interlocked.Increment(ref probeAfterDispose);
                    return new WifiConnectionSnapshot { IsWifiConnected = true, WifiSsid = "Cancelled" };
                },
                onSnapshotReady: (_, _, _, _) => { }));

            debouncer.Dispose();
            await Task.Delay(150);

            Assert.Equal(0, Volatile.Read(ref probeAfterDispose));
            Assert.True(debouncer.IsDisposed);
            Assert.False(debouncer.Schedule(
                allowAlert: true,
                probeOnBackground: _ => new WifiConnectionSnapshot(),
                onSnapshotReady: (_, _, _, _) => { }));
        }

        [Fact]
        public async Task NetworkStatusDebouncer_DropsLateBackgroundProbeWhenSuperseded()
        {
            using var debouncer = new NetworkStatusDebouncer(debounceMs: 20);
            debouncer.MarkBaselineCompleted();

            var firstProbeStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFirstProbe = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondApplied = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            int firstApplied = 0;

            debouncer.Schedule(
                allowAlert: true,
                probeOnBackground: _ =>
                {
                    firstProbeStarted.TrySetResult(true);
                    releaseFirstProbe.Task.Wait(TimeSpan.FromSeconds(2));
                    return new WifiConnectionSnapshot { IsWifiConnected = true, WifiSsid = "StaleSsid" };
                },
                onSnapshotReady: (_, _, _, _) => Interlocked.Increment(ref firstApplied));

            var started = await Task.WhenAny(firstProbeStarted.Task, Task.Delay(1500));
            Assert.Same(firstProbeStarted.Task, started);

            // Supersede while first probe is still blocked in OS/WinRT call.
            debouncer.Schedule(
                allowAlert: true,
                probeOnBackground: _ => new WifiConnectionSnapshot { IsWifiConnected = true, WifiSsid = "FreshSsid" },
                onSnapshotReady: (snap, _, seq, token) =>
                {
                    if (!token.IsCancellationRequested && debouncer.IsCurrent(seq))
                    {
                        secondApplied.TrySetResult(snap.WifiSsid);
                    }
                });

            releaseFirstProbe.TrySetResult(true);

            var done = await Task.WhenAny(secondApplied.Task, Task.Delay(1500));
            Assert.Same(secondApplied.Task, done);
            string appliedSsid = await secondApplied.Task;
            Assert.Equal("FreshSsid", appliedSsid);
            Assert.Equal(0, Volatile.Read(ref firstApplied));
        }

        [Fact]
        public void MainWindowAndSystemMonitors_OffloadAllNetworkEnumerationOffUiThread()
        {
            string root = RepoTestHelper.GetRepoRoot();
            string mainWindowCs = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "MainWindow.xaml.cs"));
            string systemMonitorsCs = File.ReadAllText(Path.Combine(root, "IslandOS.AppCore", "SystemMetricsCollector.cs"));

            // 1. SystemMetricsCollector uses a private lock and dedicated ReadRamMetricsSnapshot helper.
            Assert.Contains("private readonly object _sampleLock = new object();", systemMonitorsCs);
            Assert.Contains("private static RamMetricsSnapshot ReadRamMetricsSnapshot()", systemMonitorsCs);
            Assert.DoesNotContain("RamOnlyCollectCount--;", systemMonitorsCs);

            // 2. SelectTabUI System branch bumps generation alongside ResetSamples().
            var systemTabMatch = Regex.Match(
                mainWindowCs,
                @"else if \(tag == ""System"" && _isExpanded\)\s*\{(?<body>.*?)\}",
                RegexOptions.Singleline);
            Assert.True(systemTabMatch.Success, "Could not locate System tab branch in SelectTabUI.");
            string systemTabBody = systemTabMatch.Groups["body"].Value;
            Assert.Contains("_systemMetricsRefreshGate.AdvanceGeneration();", systemTabBody);
            Assert.Contains("_metricsCollector.ResetSamples();", systemTabBody);
            Assert.Contains("RefreshSystemMetricsUI();", systemTabBody);

            // 3. RefreshSystemMetricsUI runs _metricsCollector.Collect() on Task.Run with single-flight + generation + disposal guards.
            var refreshMatch = Regex.Match(
                mainWindowCs,
                @"private void RefreshSystemMetricsUI\(\)\s*\{(?<body>.*?)\n        \}\s*\n\s*private void ApplyRamOnlySnapshot",
                RegexOptions.Singleline);
            Assert.True(refreshMatch.Success, "Could not locate RefreshSystemMetricsUI.");
            string refreshBody = refreshMatch.Groups["body"].Value;
            Assert.Contains("_hardwareMonitorsDisposed", refreshBody);
            Assert.Contains("_systemMetricsRefreshGate.TryBegin(out int generation)", refreshBody);
            Assert.Contains("Task.Run(", refreshBody);
            Assert.Contains("_metricsCollector.Collect()", refreshBody);
            Assert.Contains("_systemMetricsRefreshGate.ShouldApply(generation, _hardwareMonitorsDisposed, IsSystemPanelVisible)", refreshBody);
            Assert.Contains("_systemMetricsRefreshGate.Complete()", refreshBody);

            // 4. SetupWifiMonitorAsync runs baseline probe on Task.Run, applies with allowAlert: false before subscribing NetworkStatusChanged,
            //    and routes NetworkStatusChanged through ScheduleDebouncedWifiStatusProbe (no synchronous UI-thread CheckWifiConnectionStatus).
            Assert.DoesNotContain("private void CheckWifiConnectionStatus(", mainWindowCs);
            var setupWifiMatch = Regex.Match(
                mainWindowCs,
                @"private async Task SetupWifiMonitorAsync\(\)\s*\{(?<body>.*?)\n        \}\s*\n\s*private void ScheduleDebouncedWifiStatusProbe",
                RegexOptions.Singleline);
            Assert.True(setupWifiMatch.Success, "Could not locate SetupWifiMonitorAsync.");
            string setupWifiBody = setupWifiMatch.Groups["body"].Value;
            int probeIdx = setupWifiBody.IndexOf("ProbeWifiConnectionStatus()", StringComparison.Ordinal);
            int baselineApplyIdx = setupWifiBody.IndexOf("ApplyWifiConnectionSnapshot(baselineSnapshot.Value, allowAlert: false)", StringComparison.Ordinal);
            int subscribeIdx = setupWifiBody.IndexOf("NetworkInformation.NetworkStatusChanged +=", StringComparison.Ordinal);
            Assert.True(probeIdx > 0, "Expected background ProbeWifiConnectionStatus() in SetupWifiMonitorAsync.");
            Assert.True(baselineApplyIdx > probeIdx, "Expected baseline ApplyWifiConnectionSnapshot after background probe.");
            Assert.True(subscribeIdx > baselineApplyIdx, "Expected NetworkStatusChanged subscription after baseline snapshot is applied.");
            Assert.Contains("ScheduleDebouncedWifiStatusProbe(allowAlert: true)", setupWifiBody);

            // 5. ApplyWifiConnectionSnapshot (UI thread) must never call WinRT NetworkInformation enumeration APIs.
            var applyWifiMatch = Regex.Match(
                mainWindowCs,
                @"private void ApplyWifiConnectionSnapshot\(WifiConnectionSnapshot snapshot, bool allowAlert\)\s*\{(?<body>.*?)\n        \}\s*\n\s*// ={10,}",
                RegexOptions.Singleline);
            Assert.True(applyWifiMatch.Success, "Could not locate ApplyWifiConnectionSnapshot.");
            string applyWifiBody = applyWifiMatch.Groups["body"].Value;
            Assert.DoesNotContain("GetInternetConnectionProfile(", applyWifiBody);
            Assert.DoesNotContain("GetConnectionProfiles(", applyWifiBody);

            // 6. CleanupHardwareMonitorsUiOnly cancels and disposes _wifiStatusDebouncer.
            var cleanupMatch = Regex.Match(
                mainWindowCs,
                @"private \(DataGuardController DataGuard, ScreenRecorderController Recorder\) CleanupHardwareMonitorsUiOnly\(\)\s*\{(?<body>.*?)\n        \}",
                RegexOptions.Singleline);
            Assert.True(cleanupMatch.Success, "Could not locate CleanupHardwareMonitorsUiOnly.");
            Assert.Contains("_wifiStatusDebouncer.Dispose();", cleanupMatch.Groups["body"].Value);
        }

        [Fact]
        public async Task UiThreadElapsedTime_BeforeAndAfterOffload_StaysWellWithin16MsFrameBudget()
        {
            var collector = new SystemMetricsCollector();
            // Warm up JIT
            _ = collector.Collect();

            // --- Path 1: SelectTabUI / SystemMetricsTimer_Tick ---
            // Before: synchronous Collect() on UI thread
            var swSyncMetrics = Stopwatch.StartNew();
            collector.ResetSamples();
            _ = collector.Collect();
            swSyncMetrics.Stop();

            // After: ResetSamples() + AdvanceGeneration() + non-blocking Task.Run dispatch
            var gate = new SystemMetricsRefreshGate();
            var completedMetrics = new TaskCompletionSource<SystemMetricsSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
            var swAsyncMetricsUi = Stopwatch.StartNew();
            gate.AdvanceGeneration();
            collector.ResetSamples();
            if (gate.TryBegin(out _))
            {
                _ = Task.Run(() =>
                {
                    var snap = collector.Collect();
                    gate.Complete();
                    completedMetrics.TrySetResult(snap);
                });
            }
            swAsyncMetricsUi.Stop();
            await completedMetrics.Task;

            // --- Path 2: Simulated NetworkStatusChanged burst (10 rapid events) ---
            const int burstCount = 10;
            // Before: 10 synchronous network probes on UI thread
            var swSyncBurst = Stopwatch.StartNew();
            for (int i = 0; i < burstCount; i++)
            {
                _ = collector.Collect();
            }
            swSyncBurst.Stop();

            // After: 10 rapid events scheduled through NetworkStatusDebouncer on UI thread
            using var debouncer = new NetworkStatusDebouncer(debounceMs: 150);
            debouncer.MarkBaselineCompleted();
            var burstDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var swAsyncBurstUi = Stopwatch.StartNew();
            for (int i = 0; i < burstCount; i++)
            {
                debouncer.Schedule(
                    allowAlert: true,
                    probeOnBackground: token =>
                    {
                        collector.Collect();
                        return new WifiConnectionSnapshot { IsWifiConnected = true, WifiSsid = "BenchNet" };
                    },
                    onSnapshotReady: (_, _, _, _) => burstDone.TrySetResult(true));
            }
            swAsyncBurstUi.Stop();
            await Task.WhenAny(burstDone.Task, Task.Delay(2000));

            _output.WriteLine($"SystemMetrics UI-thread elapsed: sync={swSyncMetrics.Elapsed.TotalMilliseconds:F3} ms -> offloaded={swAsyncMetricsUi.Elapsed.TotalMilliseconds:F3} ms");
            _output.WriteLine($"NetworkStatusChanged ({burstCount}x burst) UI-thread elapsed: sync={swSyncBurst.Elapsed.TotalMilliseconds:F3} ms -> offloaded+debounced={swAsyncBurstUi.Elapsed.TotalMilliseconds:F3} ms");

            Assert.True(swAsyncMetricsUi.Elapsed.TotalMilliseconds < 16.0,
                $"Expected offloaded SystemMetrics UI-thread dispatch < 16ms, got {swAsyncMetricsUi.Elapsed.TotalMilliseconds:F3} ms.");
            Assert.True(swAsyncBurstUi.Elapsed.TotalMilliseconds < 16.0,
                $"Expected offloaded NetworkStatusChanged burst UI-thread dispatch < 16ms, got {swAsyncBurstUi.Elapsed.TotalMilliseconds:F3} ms.");
        }
    }
}
