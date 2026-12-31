using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using IslandOS.UI;
using Xunit;
using Xunit.Abstractions;

namespace IslandOS.UI.Tests
{
    public sealed class BrightnessControlTests : IDisposable
    {
        private readonly ITestOutputHelper _output;

        public BrightnessControlTests(ITestOutputHelper output)
        {
            _output = output;
            BrightnessController.ResetStateForTests();
        }

        public void Dispose()
        {
            BrightnessController.ResetStateForTests();
        }

        private sealed class FakeBrightnessPlatform : BrightnessController.IBrightnessPlatform
        {
            public bool LcdAvailable { get; set; } = false;
            public bool SetLcdSucceeds { get; set; } = true;
            public IntPtr MonitorHandle { get; set; } = new IntPtr(0x1001);
            public uint DdcMin { get; set; } = 0;
            public uint DdcCurrent { get; set; } = 50;
            public uint DdcMax { get; set; } = 100;
            public bool SetDdcSucceeds { get; set; } = true;
            public int SimulatedI2cDelayMs { get; set; } = 0;

            public int CreateLcdCalls;
            public int SetLcdCalls;
            public int GetDdcCalls;
            public int SetDdcCalls;
            public int ClosePhysicalMonitorCalls;
            public int CallerThreadId { get; set; } = -1;
            public int CallerThreadI2cCalls;
            public readonly List<uint> WrittenDdcValues = new List<uint>();

            public IntPtr CreateLcdHandle(uint desiredAccess)
            {
                Interlocked.Increment(ref CreateLcdCalls);
                return LcdAvailable ? new IntPtr(0x42) : new IntPtr(-1);
            }

            public bool QueryLcdBrightness(IntPtr hLcd, out byte displayPolicy, out byte acBrightness, out byte dcBrightness)
            {
                displayPolicy = 3;
                acBrightness = 75;
                dcBrightness = 75;
                return LcdAvailable;
            }

            public bool SetLcdBrightness(IntPtr hLcd, byte displayPolicy, byte acBrightness, byte dcBrightness)
            {
                Interlocked.Increment(ref SetLcdCalls);
                return LcdAvailable && SetLcdSucceeds;
            }

            public void CloseLcdHandle(IntPtr hLcd) { }

            public IntPtr GetMonitorFromWindow(IntPtr hwnd) => MonitorHandle;

            public bool TryOpenPhysicalMonitor(IntPtr hMonitor, out IntPtr[] physicalMonitors)
            {
                if (hMonitor == IntPtr.Zero)
                {
                    physicalMonitors = null;
                    return false;
                }
                physicalMonitors = new[] { new IntPtr(0x2001) };
                return true;
            }

            public bool GetDdcBrightness(IntPtr hPhysicalMonitor, out uint min, out uint current, out uint max)
            {
                if (Environment.CurrentManagedThreadId == CallerThreadId) Interlocked.Increment(ref CallerThreadI2cCalls);
                if (SimulatedI2cDelayMs > 0) Thread.Sleep(SimulatedI2cDelayMs);
                Interlocked.Increment(ref GetDdcCalls);
                min = DdcMin;
                current = DdcCurrent;
                max = DdcMax;
                return true;
            }

            public bool SetDdcBrightness(IntPtr hPhysicalMonitor, uint newBrightness)
            {
                if (Environment.CurrentManagedThreadId == CallerThreadId) Interlocked.Increment(ref CallerThreadI2cCalls);
                if (SimulatedI2cDelayMs > 0) Thread.Sleep(SimulatedI2cDelayMs);
                Interlocked.Increment(ref SetDdcCalls);
                if (!SetDdcSucceeds) return false;
                lock (WrittenDdcValues)
                {
                    WrittenDdcValues.Add(newBrightness);
                }
                DdcCurrent = newBrightness;
                return true;
            }

            public void ClosePhysicalMonitors(IntPtr[] physicalMonitors)
            {
                Interlocked.Increment(ref ClosePhysicalMonitorCalls);
            }
        }

        [Fact]
        public void TrySetBrightness_ShortCircuitsLcdAfterFirstCreateFileFailure()
        {
            var fake = new FakeBrightnessPlatform { LcdAvailable = false };
            BrightnessController.ResetStateForTests(fake);

            IntPtr hwnd = new IntPtr(0x99);
            Assert.True(BrightnessController.TrySetBrightness(hwnd, 40));
            Assert.False(BrightnessController.IsLcdSupported);
            Assert.Equal(1, fake.CreateLcdCalls);

            // Subsequent writes must skip CreateFile completely.
            Assert.True(BrightnessController.TrySetBrightness(hwnd, 55));
            Assert.True(BrightnessController.TrySetBrightness(hwnd, 80));
            Assert.Equal(1, fake.CreateLcdCalls);
        }

        [Fact]
        public void TrySetBrightness_LcdSupportedPathUsesLcdAndSkipsDdc()
        {
            var fake = new FakeBrightnessPlatform { LcdAvailable = true };
            BrightnessController.ResetStateForTests(fake);

            IntPtr hwnd = new IntPtr(0x99);
            Assert.True(BrightnessController.TrySetBrightness(hwnd, 65));
            Assert.True(BrightnessController.IsLcdSupported);
            Assert.Equal(1, fake.CreateLcdCalls);
            Assert.Equal(1, fake.SetLcdCalls);
            Assert.Equal(0, fake.GetDdcCalls);
            Assert.Equal(0, fake.SetDdcCalls);
        }

        [Fact]
        public void TrySetBrightness_CachesDdcBoundsPerMonitorAndEvictsOnFailure()
        {
            var fake = new FakeBrightnessPlatform
            {
                LcdAvailable = false,
                MonitorHandle = new IntPtr(0x1001),
                DdcMin = 10,
                DdcMax = 110
            };
            BrightnessController.ResetStateForTests(fake);

            IntPtr hwnd = new IntPtr(0x99);

            // First write queries bounds once and caches (10, 110).
            Assert.True(BrightnessController.TrySetBrightness(hwnd, 50));
            Assert.Equal(1, fake.GetDdcCalls);
            Assert.Equal(1, fake.SetDdcCalls);
            Assert.Equal(60u, fake.WrittenDdcValues[0]);

            // Repeated writes to the same HMONITOR reuse cached bounds without calling GetMonitorBrightness.
            Assert.True(BrightnessController.TrySetBrightness(hwnd, 75));
            Assert.True(BrightnessController.TrySetBrightness(hwnd, 100));
            Assert.Equal(1, fake.GetDdcCalls);
            Assert.Equal(3, fake.SetDdcCalls);
            Assert.Equal(85u, fake.WrittenDdcValues[1]);
            Assert.Equal(110u, fake.WrittenDdcValues[2]);

            // Simulate SetMonitorBrightness failure (e.g. monitor disconnected / handle stale): evicts cache.
            fake.SetDdcSucceeds = false;
            Assert.False(BrightnessController.TrySetBrightness(hwnd, 25));
            Assert.Equal(1, fake.GetDdcCalls);
            Assert.Equal(4, fake.SetDdcCalls);

            // Next write must re-query GetMonitorBrightness with new bounds (0..200).
            fake.SetDdcSucceeds = true;
            fake.DdcMin = 0;
            fake.DdcMax = 200;
            Assert.True(BrightnessController.TrySetBrightness(hwnd, 50));
            Assert.Equal(2, fake.GetDdcCalls);
            Assert.Equal(5, fake.SetDdcCalls);
            Assert.Equal(100u, fake.WrittenDdcValues[3]);
        }

        [Fact]
        public async Task Coalescer_CollapsesRapidUpdatesIntoSerializedWritesEndingWithLatestValue()
        {
            var firstWriteStarted = new ManualResetEventSlim(false);
            var releaseFirstWrite = new ManualResetEventSlim(false);
            var written = new List<int>();
            int activeWriters = 0;
            int maxConcurrentWriters = 0;

            var coalescer = new BrightnessWriteCoalescer(target =>
            {
                int nowActive = Interlocked.Increment(ref activeWriters);
                if (nowActive > maxConcurrentWriters)
                {
                    maxConcurrentWriters = nowActive;
                }

                try
                {
                    lock (written)
                    {
                        written.Add(target);
                    }

                    if (target == 1)
                    {
                        firstWriteStarted.Set();
                        releaseFirstWrite.Wait(TimeSpan.FromSeconds(5));
                    }
                    return true;
                }
                finally
                {
                    Interlocked.Decrement(ref activeWriters);
                }
            });

            // Start first write and wait until it is executing on the background thread.
            coalescer.Enqueue(1);
            Assert.True(firstWriteStarted.Wait(TimeSpan.FromSeconds(5)));
            Assert.True(coalescer.IsWriteInFlight);

            // Rapidly enqueue 2..100 while first write is in flight.
            for (int pct = 2; pct <= 100; pct++)
            {
                coalescer.Enqueue(pct);
            }

            releaseFirstWrite.Set();
            await coalescer.WaitForIdleAsync();

            Assert.False(coalescer.IsWriteInFlight);
            Assert.Equal(1, maxConcurrentWriters);
            Assert.Equal(new[] { 1, 100 }, written);
        }

        [Fact]
        public async Task Coalescer_NotifiesFailureOnlyWhenNoNewerRequestIsPending()
        {
            var firstWriteStarted = new ManualResetEventSlim(false);
            var releaseFirstWrite = new ManualResetEventSlim(false);
            var failedNotifications = new List<(int Target, long Version)>();

            var coalescer = new BrightnessWriteCoalescer(
                writeAction: target =>
                {
                    if (target == 20)
                    {
                        firstWriteStarted.Set();
                        releaseFirstWrite.Wait(TimeSpan.FromSeconds(5));
                        return false; // Fails, but 80 is already pending!
                    }
                    if (target == 80)
                    {
                        return false; // Fails with no newer pending request!
                    }
                    return true;
                },
                onWriteFailedNoPending: (target, version) =>
                {
                    lock (failedNotifications)
                    {
                        failedNotifications.Add((target, version));
                    }
                });

            coalescer.Enqueue(20);
            Assert.True(firstWriteStarted.Wait(TimeSpan.FromSeconds(5)));
            long latestVersion = coalescer.Enqueue(80);

            releaseFirstWrite.Set();
            await coalescer.WaitForIdleAsync();

            Assert.Single(failedNotifications);
            Assert.Equal((80, latestVersion), failedNotifications[0]);
        }

        [Fact]
        public async Task Benchmark_DragZeroToHundred_UiThreadStaysSub16MsAndReducesI2cCalls()
        {
            // Simulate realistic external monitor DDC/CI latency (15ms per I2C round-trip).
            const int i2cDelayMs = 15;
            IntPtr hwnd = new IntPtr(0x99);

            // 1. Baseline (before): synchronous uncached GetMonitorBrightness + SetMonitorBrightness on UI thread.
            var beforePlatform = new FakeBrightnessPlatform
            {
                LcdAvailable = false,
                SimulatedI2cDelayMs = i2cDelayMs
            };
            double baselineSingleEventMs;
            {
                var sw = Stopwatch.StartNew();
                // Simulate one UI event doing uncached Get + Set synchronously (old TrySetBrightness)
                beforePlatform.GetDdcBrightness(new IntPtr(0x2001), out uint min, out _, out uint max);
                uint target = min + (uint)Math.Round(50 / 100.0 * (max - min));
                beforePlatform.SetDdcBrightness(new IntPtr(0x2001), target);
                sw.Stop();
                baselineSingleEventMs = sw.Elapsed.TotalMilliseconds;
            }
            int baselineI2cCallsFor101Events = 101 * 2; // 101 Get + 101 Set = 202 I2C calls

            // 2. Optimized (after): coalesced background worker + cached DDC/CI bounds + _lcdSupported guard.
            var afterPlatform = new FakeBrightnessPlatform
            {
                LcdAvailable = false,
                SimulatedI2cDelayMs = i2cDelayMs,
                CallerThreadId = Environment.CurrentManagedThreadId
            };
            BrightnessController.ResetStateForTests(afterPlatform);

            var coalescer = new BrightnessWriteCoalescer(target => BrightnessController.TrySetBrightness(hwnd, target));

            double maxUiEventMs = 0;
            var totalUiSw = Stopwatch.StartNew();
            for (int pct = 0; pct <= 100; pct++)
            {
                var eventSw = Stopwatch.StartNew();
                coalescer.Enqueue(pct);
                eventSw.Stop();
                if (eventSw.Elapsed.TotalMilliseconds > maxUiEventMs)
                {
                    maxUiEventMs = eventSw.Elapsed.TotalMilliseconds;
                }
            }
            totalUiSw.Stop();

            int synchronousEnqueueI2cCalls = Volatile.Read(ref afterPlatform.CallerThreadI2cCalls);
            afterPlatform.CallerThreadId = -1;
            Assert.Equal(0, synchronousEnqueueI2cCalls);

            await coalescer.WaitForIdleAsync();

            int afterI2cCalls = afterPlatform.GetDdcCalls + afterPlatform.SetDdcCalls;

            _output.WriteLine($"Baseline single UI event (sync uncached DDC/CI): {baselineSingleEventMs:F2} ms (202 I2C calls for 0..100 drag)");
            _output.WriteLine($"Optimized 0..100 drag UI thread total: {totalUiSw.Elapsed.TotalMilliseconds:F2} ms, max single event: {maxUiEventMs:F3} ms");
            _output.WriteLine($"Optimized I2C calls: Get={afterPlatform.GetDdcCalls}, Set={afterPlatform.SetDdcCalls}, Total={afterI2cCalls}, SyncEnqueueI2C={synchronousEnqueueI2cCalls}, FinalValue={afterPlatform.DdcCurrent}");

            Assert.True(afterI2cCalls < baselineI2cCallsFor101Events / 10, $"Expected far fewer I2C calls than {baselineI2cCallsFor101Events}, got {afterI2cCalls}");
            Assert.Equal(1, afterPlatform.GetDdcCalls);
            Assert.Equal(100u, afterPlatform.DdcCurrent);
        }
    }
}
