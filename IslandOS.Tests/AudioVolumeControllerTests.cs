using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using IslandOS.UI;
using Xunit;
using Xunit.Abstractions;

namespace IslandOS.Tests
{
    public sealed class AudioVolumeControllerTests
    {
        private readonly ITestOutputHelper _output;

        public AudioVolumeControllerTests(ITestOutputHelper output)
        {
            _output = output;
        }

        [Fact]
        public void StartMonitoring_HydratesSnapshotAndEmitsBaselineEventsAsynchronously()
        {
            var startedGate = new ManualResetEventSlim(false);
            string receivedDevice = null;
            int receivedVol = -1;
            bool receivedVolMute = true;
            bool? receivedMicMute = null;
            int? workerThreadId = null;

            using var queue = new AudioCommandQueue(new AudioCommandBackend
            {
                StartMonitoring = () =>
                {
                    workerThreadId = Thread.CurrentThread.ManagedThreadId;
                    startedGate.Wait(TimeSpan.FromSeconds(2));
                    return new AudioStateSnapshot
                    {
                        HasVolume = true,
                        VolumePercent = 64,
                        IsMuted = false,
                        HasMicMute = true,
                        IsMicMuted = true,
                        OutputDeviceName = "Studio Speakers"
                    };
                },
                OnDefaultOutputDeviceChanged = name => receivedDevice = name,
                OnVolumeChanged = (vol, muted) =>
                {
                    receivedVol = vol;
                    receivedVolMute = muted;
                },
                OnMicMuteChanged = muted => receivedMicMute = muted
            });

            var sw = Stopwatch.StartNew();
            queue.EnqueueStartMonitoring();
            sw.Stop();

            Assert.True(sw.Elapsed.TotalMilliseconds < 25, $"StartMonitoring blocked caller for {sw.Elapsed.TotalMilliseconds:F2}ms");
            Assert.False(queue.TryGetVolume(out _, out _));
            Assert.False(queue.TryGetMicMute(out _));
            Assert.Equal("", queue.GetDefaultOutputDeviceName());

            startedGate.Set();
            Assert.True(queue.WaitForIdle(TimeSpan.FromSeconds(3)));

            Assert.NotNull(workerThreadId);
            Assert.NotEqual(Thread.CurrentThread.ManagedThreadId, workerThreadId.Value);

            Assert.Equal("Studio Speakers", receivedDevice);
            Assert.Equal(64, receivedVol);
            Assert.False(receivedVolMute);
            Assert.True(receivedMicMute);

            Assert.True(queue.TryGetVolume(out int cachedVol, out bool cachedMuted));
            Assert.Equal(64, cachedVol);
            Assert.False(cachedMuted);
            Assert.True(queue.TryGetMicMute(out bool cachedMicMuted));
            Assert.True(cachedMicMuted);
            Assert.Equal("Studio Speakers", queue.GetDefaultOutputDeviceName());
        }

        [Fact]
        public void RapidVolumeDrag_CoalescesWritesToLatestValueAndUpdatesSnapshotOptimistically()
        {
            var firstWriteEntered = new ManualResetEventSlim(false);
            var releaseFirstWrite = new ManualResetEventSlim(false);
            var appliedVolumes = new List<int>();
            object listLock = new object();

            using var queue = new AudioCommandQueue(new AudioCommandBackend
            {
                SetVolume = pct =>
                {
                    int count;
                    lock (listLock)
                    {
                        appliedVolumes.Add(pct);
                        count = appliedVolumes.Count;
                    }
                    if (count == 1)
                    {
                        firstWriteEntered.Set();
                        releaseFirstWrite.Wait(TimeSpan.FromSeconds(2));
                    }
                    return true;
                }
            });

            // Trigger first write and wait until worker is busy inside it.
            Assert.True(queue.TrySetVolume(1));
            Assert.True(firstWriteEntered.Wait(TimeSpan.FromSeconds(2)));

            // Simulate rapid drag of 50 steps while worker is occupied.
            for (int v = 2; v <= 51; v++)
            {
                Assert.True(queue.TrySetVolume(v));
            }

            // Cached snapshot must reflect latest requested value immediately.
            Assert.True(queue.TryGetVolume(out int snapVol, out bool snapMuted));
            Assert.Equal(51, snapVol);
            Assert.False(snapMuted);

            releaseFirstWrite.Set();
            Assert.True(queue.WaitForIdle(TimeSpan.FromSeconds(3)));

            lock (listLock)
            {
                Assert.Equal(2, appliedVolumes.Count);
                Assert.Equal(1, appliedVolumes[0]);
                Assert.Equal(51, appliedVolumes[1]);
            }
        }

        [Fact]
        public void PositiveVolumeUnmutesAndPreservesRelativeOrderWithMuteToggles()
        {
            var gate = new ManualResetEventSlim(false);
            var ops = new List<string>();

            using var queue = new AudioCommandQueue(new AudioCommandBackend
            {
                StartMonitoring = () =>
                {
                    gate.Wait(TimeSpan.FromSeconds(2));
                    return new AudioStateSnapshot
                    {
                        HasVolume = true,
                        VolumePercent = 30,
                        IsMuted = true
                    };
                },
                SetVolume = pct =>
                {
                    ops.Add($"vol:{pct}");
                    return true;
                },
                SetMute = mute =>
                {
                    ops.Add($"mute:{mute}");
                    return true;
                }
            });

            queue.EnqueueStartMonitoring();

            // Case 1: Mute(true) followed by positive SetVolume(45) -> unmutes, stale mute is superseded.
            queue.TrySetMute(true);
            queue.TrySetVolume(45);
            Assert.True(queue.TryGetVolume(out int vol1, out bool muted1));
            Assert.Equal(45, vol1);
            Assert.False(muted1);

            gate.Set();
            Assert.True(queue.WaitForIdle(TimeSpan.FromSeconds(3)));
            Assert.Equal(new[] { "vol:45" }, ops);

            // Case 2: SetVolume(60) followed by SetMute(true) -> optimistic mute=true, worker runs vol then mute.
            ops.Clear();
            var gate2 = new ManualResetEventSlim(false);
            using var queue2 = new AudioCommandQueue(new AudioCommandBackend
            {
                StartMonitoring = () =>
                {
                    gate2.Wait(TimeSpan.FromSeconds(2));
                    return new AudioStateSnapshot { HasVolume = true, VolumePercent = 20, IsMuted = false };
                },
                SetVolume = pct => { ops.Add($"vol:{pct}"); return true; },
                SetMute = mute => { ops.Add($"mute:{mute}"); return true; }
            });
            queue2.EnqueueStartMonitoring();
            queue2.TrySetVolume(60);
            queue2.TrySetMute(true);
            Assert.True(queue2.TryGetVolume(out int vol2, out bool muted2));
            Assert.Equal(60, vol2);
            Assert.True(muted2);
            gate2.Set();
            Assert.True(queue2.WaitForIdle(TimeSpan.FromSeconds(3)));
            Assert.Equal(new[] { "vol:60", "mute:True" }, ops);
        }

        [Fact]
        public void FailedWrites_ReReadActualEndpointStateAndEmitReconciliationEvents()
        {
            var volumeEvents = new List<(int Percent, bool Muted)>();
            var micEvents = new List<bool>();

            using var queue = new AudioCommandQueue(new AudioCommandBackend
            {
                SetVolume = _ => false,
                SetMute = _ => false,
                SetMicMute = _ => false,
                TryReadVolume = () => (true, 37, true),
                TryReadMicMute = () => (true, false),
                OnVolumeChanged = (vol, muted) => volumeEvents.Add((vol, muted)),
                OnMicMuteChanged = muted => micEvents.Add(muted)
            });

            // Optimistic write to 85% fails -> must reconcile back to 37%, muted=true.
            Assert.True(queue.TrySetVolume(85));
            Assert.True(queue.WaitForIdle(TimeSpan.FromSeconds(3)));

            Assert.Single(volumeEvents);
            Assert.Equal((37, true), volumeEvents[0]);
            Assert.True(queue.TryGetVolume(out int reconciledVol, out bool reconciledMuted));
            Assert.Equal(37, reconciledVol);
            Assert.True(reconciledMuted);

            // Optimistic mic mute=true fails -> must reconcile back to false.
            Assert.True(queue.TrySetMicMute(true));
            Assert.True(queue.WaitForIdle(TimeSpan.FromSeconds(3)));

            Assert.Single(micEvents);
            Assert.False(micEvents[0]);
            Assert.True(queue.TryGetMicMute(out bool reconciledMic));
            Assert.False(reconciledMic);
        }

        [Fact]
        public void ExternalNotifications_UpdateCachedSnapshotImmediately()
        {
            using var queue = new AudioCommandQueue(new AudioCommandBackend());

            queue.ApplyExternalVolumeNotification(73, isMuted: true);
            queue.ApplyExternalMicMuteNotification(isMuted: true);

            Assert.True(queue.TryGetVolume(out int vol, out bool muted));
            Assert.Equal(73, vol);
            Assert.True(muted);
            Assert.True(queue.TryGetMicMute(out bool micMuted));
            Assert.True(micMuted);
        }

        [Fact]
        public void StopMonitoring_WhileWorkerIsMidRebind_ReturnsImmediatelyAndSuppressesStaleEvents()
        {
            var rebindEntered = new ManualResetEventSlim(false);
            var releaseRebind = new ManualResetEventSlim(false);
            int stopCount = 0;
            int rebindDispatchedCount = 0;

            using var queue = new AudioCommandQueue(new AudioCommandBackend
            {
                StartMonitoring = () => new AudioStateSnapshot
                {
                    HasVolume = true,
                    VolumePercent = 50,
                    IsMuted = false,
                    OutputDeviceName = "Speakers"
                },
                RebindFlow = flow =>
                {
                    rebindEntered.Set();
                    releaseRebind.Wait(TimeSpan.FromSeconds(3));
                    return new AudioRebindResult
                    {
                        Flow = flow,
                        OutputDeviceName = "Headphones",
                        HasVolume = true,
                        VolumePercent = 80,
                        IsMuted = false
                    };
                },
                StopMonitoring = () => Interlocked.Increment(ref stopCount),
                OnRebindCompleted = _ => Interlocked.Increment(ref rebindDispatchedCount)
            });

            queue.EnqueueStartMonitoring();
            Assert.True(queue.WaitForIdle(TimeSpan.FromSeconds(3)));

            queue.EnqueueRebindFlow(0);
            Assert.True(rebindEntered.Wait(TimeSpan.FromSeconds(2)));

            // StopMonitoring must not block on the in-flight rebind.
            var sw = Stopwatch.StartNew();
            queue.EnqueueStopMonitoring();
            sw.Stop();

            Assert.True(sw.Elapsed.TotalMilliseconds < 15, $"StopMonitoring blocked for {sw.Elapsed.TotalMilliseconds:F2}ms");

            releaseRebind.Set();
            Assert.True(queue.WaitForIdle(TimeSpan.FromSeconds(3)));

            Assert.Equal(1, Volatile.Read(ref stopCount));
            Assert.Equal(0, Volatile.Read(ref rebindDispatchedCount));
            Assert.False(queue.GetSnapshot().HasVolume);
        }

        [Fact]
        public void LatencyBenchmark_OffloadedQueueAchievesSub1MsCallerLatencyVsSlowSyncBackend()
        {
            const int simulatedComDelayMs = 20;
            const int iterations = 10;

            // Baseline ("before"): synchronous caller running slow COM RPCs directly on caller thread.
            Func<int, bool> slowSyncSetVolume = _ =>
            {
                Thread.Sleep(simulatedComDelayMs);
                return true;
            };

            var syncSw = Stopwatch.StartNew();
            for (int i = 1; i <= iterations; i++)
            {
                slowSyncSetVolume(i * 10);
            }
            syncSw.Stop();
            double syncAvgMs = syncSw.Elapsed.TotalMilliseconds / iterations;

            // Offloaded ("after"): AudioCommandQueue backed by the same 20ms slow backend.
            using var queue = new AudioCommandQueue(new AudioCommandBackend
            {
                StartMonitoring = () =>
                {
                    Thread.Sleep(simulatedComDelayMs);
                    return new AudioStateSnapshot
                    {
                        HasVolume = true,
                        VolumePercent = 50,
                        IsMuted = false,
                        HasMicMute = true,
                        IsMicMuted = false,
                        OutputDeviceName = "Benchmark Device"
                    };
                },
                SetVolume = pct => slowSyncSetVolume(pct),
                SetMute = _ => { Thread.Sleep(simulatedComDelayMs); return true; },
                SetMicMute = _ => { Thread.Sleep(simulatedComDelayMs); return true; }
            });

            // Warm up JIT and worker thread creation.
            queue.EnqueueStartMonitoring();
            Assert.True(queue.WaitForIdle(TimeSpan.FromSeconds(3)));
            queue.TrySetVolume(50);
            queue.TryGetVolume(out _, out _);
            queue.TryGetMicMute(out _);
            _ = queue.GetDefaultOutputDeviceName();

            var offloadedSw = Stopwatch.StartNew();
            for (int i = 1; i <= iterations; i++)
            {
                queue.TrySetVolume(i * 10);
                queue.TryGetVolume(out _, out _);
                queue.TryGetMicMute(out _);
                _ = queue.GetDefaultOutputDeviceName();
            }
            offloadedSw.Stop();
            double offloadedAvgMs = offloadedSw.Elapsed.TotalMilliseconds / iterations;

            _output.WriteLine($"Before (sync 20ms COM): total={syncSw.Elapsed.TotalMilliseconds:F2}ms, avg={syncAvgMs:F2}ms/op");
            _output.WriteLine($"After  (MTA queue):     total={offloadedSw.Elapsed.TotalMilliseconds:F4}ms, avg={offloadedAvgMs:F4}ms/op");

            Assert.True(syncAvgMs >= simulatedComDelayMs * 0.75, $"Expected slow sync baseline >= {simulatedComDelayMs * 0.75}ms, got {syncAvgMs:F2}ms");
            Assert.True(offloadedAvgMs < 1.0, $"Expected offloaded caller latency < 1.0ms/op, got {offloadedAvgMs:F4}ms/op");
            Assert.True(queue.WaitForIdle(TimeSpan.FromSeconds(3)));
        }

        [Fact]
        public void AudioVolumeController_UsesDedicatedMtaQueueWithoutCallerSyncLockOrThreadPoolRebind()
        {
            string root = FindRepoRoot();
            string monitorsCs = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "SystemMonitors.cs"));

            int start = monitorsCs.IndexOf("public static class AudioVolumeController", StringComparison.Ordinal);
            int end = monitorsCs.IndexOf("public static class BrightnessController", StringComparison.Ordinal);
            Assert.True(start >= 0 && end > start, "Could not locate AudioVolumeController in SystemMonitors.cs");

            string audioSection = monitorsCs.Substring(start, end - start);
            Assert.DoesNotContain("_syncRoot", audioSection);
            Assert.DoesNotContain("ThreadPool.QueueUserWorkItem", audioSection);
            Assert.Contains("AudioCommandQueue", audioSection);
            Assert.Contains("SelfEventContext", audioSection);
            Assert.Contains("IsSelfEventContext(data.guidEventContext)", audioSection);
            Assert.Contains("EnqueueRebindFlow", audioSection);
        }

        private static string FindRepoRoot()
        {
            string dir = AppContext.BaseDirectory;
            for (int i = 0; i < 8 && !string.IsNullOrEmpty(dir); i++)
            {
                if (File.Exists(Path.Combine(dir, "IslandOS.UI", "SystemMonitors.cs")))
                {
                    return dir;
                }
                dir = Directory.GetParent(dir)?.FullName;
            }
            throw new DirectoryNotFoundException("Could not locate repository root containing IslandOS.UI/SystemMonitors.cs.");
        }
    }
}
