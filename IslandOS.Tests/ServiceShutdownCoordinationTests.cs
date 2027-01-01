using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using IslandOS.UI;
using Xunit;

namespace IslandOS.Tests
{
    public sealed class ServiceShutdownCoordinationTests : IDisposable
    {
        private readonly string _tempDir;

        public ServiceShutdownCoordinationTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "IslandOS_ShutdownCoord_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_tempDir))
                {
                    Directory.Delete(_tempDir, recursive: true);
                }
            }
            catch
            {
            }
        }

        [Fact]
        public async Task AppUpdateService_Dispose_WhileCheckAndDownloadInFlight_CancelsCleanlyAndRejectsSubsequentCalls()
        {
            for (int iteration = 0; iteration < 5; iteration++)
            {
                var requestEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var observedCancellation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                int httpCalls = 0;

                var service = new AppUpdateService(new Version(1, 0, 0, 0), isInstalledCopy: true)
                {
                    UpdatesDirectoryOverride = _tempDir,
                    HttpGetOverride = async (_, ct) =>
                    {
                        Interlocked.Increment(ref httpCalls);
                        requestEntered.TrySetResult(true);
                        try
                        {
                            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                            return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
                        }
                        catch (OperationCanceledException)
                        {
                            observedCancellation.TrySetResult(true);
                            throw;
                        }
                    }
                };

                Task<UpdateStatusSnapshot> checkTask = service.CheckAndDownloadAsync(manual: true);
                await requestEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

                Stopwatch sw = Stopwatch.StartNew();
                service.Dispose();
                sw.Stop();

                Assert.True(sw.ElapsedMilliseconds < 1500, $"AppUpdateService.Dispose blocked for {sw.ElapsedMilliseconds} ms.");
                Assert.True(await observedCancellation.Task.WaitAsync(TimeSpan.FromSeconds(5)));

                // In-flight check must unwind without throwing ObjectDisposedException.
                UpdateStatusSnapshot result = await checkTask.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.NotNull(result);

                // Subsequent calls after Dispose must be rejected cleanly.
                int callsBefore = Volatile.Read(ref httpCalls);
                await service.CheckAndDownloadAsync(manual: true);
                service.StartBackgroundChecks();
                Assert.False(service.TryLaunchPendingUpdateNow(out string err));
                Assert.False(string.IsNullOrWhiteSpace(err));
                Assert.Equal(callsBefore, Volatile.Read(ref httpCalls));

                // Repeated Dispose must remain idempotent.
                service.Dispose();
            }
        }

        [Fact]
        public async Task AsyncJsonStore_Dispose_WhileReadsAndFlushesInFlight_ThrowsZeroObjectDisposedExceptionsAndRejectsNewOps()
        {
            for (int iteration = 0; iteration < 4; iteration++)
            {
                var store = new AsyncJsonStore(
                    defaultDebounceDelay: TimeSpan.FromMilliseconds(5),
                    serializerContext: AsyncJsonStoreTestJsonContext.Default);

                string pathA = Path.Combine(_tempDir, $"concurrent_a_{iteration}.json");
                string pathB = Path.Combine(_tempDir, $"concurrent_b_{iteration}.json");

                store.ScheduleSave(pathA, new AsyncJsonStoreTestSamplePayload { Sequence = 1, Value = new string('A', 4096) }, TimeSpan.Zero);
                await store.FlushAllAsync(TimeSpan.FromSeconds(3));

                var exceptions = new ConcurrentBag<Exception>();
                var tasks = new List<Task>();

                for (int i = 0; i < 6; i++)
                {
                    int seq = i;
                    tasks.Add(Task.Run(async () =>
                    {
                        try
                        {
                            store.ScheduleSave(pathA, new AsyncJsonStoreTestSamplePayload { Sequence = seq, Value = new string('X', 2048) }, TimeSpan.FromMilliseconds(1));
                            store.ScheduleSave(pathB, new AsyncJsonStoreTestSamplePayload { Sequence = seq, Value = new string('Y', 2048) }, TimeSpan.FromMilliseconds(1));
                            _ = await store.ReadAsync<AsyncJsonStoreTestSamplePayload>(pathA);
                            await store.FlushAllAsync(TimeSpan.FromSeconds(2));
                        }
                        catch (Exception ex)
                        {
                            exceptions.Add(ex);
                        }
                    }));
                }

                await Task.Delay(2);
                store.Dispose();
                store.Dispose();

                await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(10));

                Assert.DoesNotContain(exceptions, ex => ex is ObjectDisposedException);
                Assert.Empty(exceptions);

                // Post-dispose operations must be rejected cleanly.
                string postPath = Path.Combine(_tempDir, $"post_dispose_{iteration}.json");
                store.ScheduleSave(postPath, new AsyncJsonStoreTestSamplePayload { Sequence = 99, Value = "ignored" }, TimeSpan.Zero);
                await store.FlushAllAsync(TimeSpan.FromSeconds(1));
                var postRead = await store.ReadAsync<AsyncJsonStoreTestSamplePayload>(pathA);
                Assert.Null(postRead);
                Assert.False(File.Exists(postPath));
            }

            // A freshly disposed store must record zero writes when ScheduleSave/FlushAllAsync are called after Dispose.
            var disposedStore = new AsyncJsonStore(
                defaultDebounceDelay: TimeSpan.Zero,
                serializerContext: AsyncJsonStoreTestJsonContext.Default);
            disposedStore.Dispose();
            string rejectedPath = Path.Combine(_tempDir, "post_dispose_fresh.json");
            disposedStore.ScheduleSave(rejectedPath, new AsyncJsonStoreTestSamplePayload { Sequence = 100, Value = "ignored" }, TimeSpan.Zero);
            await disposedStore.FlushAllAsync(TimeSpan.FromSeconds(1));
            Assert.False(File.Exists(rejectedPath));
            Assert.Equal(0, disposedStore.CompletedWriteCount);
        }

        [Fact]
        public async Task AsyncJsonStore_FlushBeforeDispose_PreservesPendingStateOnShutdown()
        {
            var store = new AsyncJsonStore(
                defaultDebounceDelay: TimeSpan.FromSeconds(30),
                serializerContext: AsyncJsonStoreTestJsonContext.Default);
            string path = Path.Combine(_tempDir, "shutdown_flush.json");

            store.ScheduleSave(path, new AsyncJsonStoreTestSamplePayload { Sequence = 77, Value = "persisted-on-close" });
            await store.FlushAllAsync(TimeSpan.FromSeconds(3));
            store.Dispose();

            using var verifier = new AsyncJsonStore(serializerContext: AsyncJsonStoreTestJsonContext.Default);
            var loaded = await verifier.ReadAsync<AsyncJsonStoreTestSamplePayload>(path);
            Assert.NotNull(loaded);
            Assert.Equal(77, loaded.Sequence);
            Assert.Equal("persisted-on-close", loaded.Value);
        }

        [Fact]
        public async Task TinyAsrService_Dispose_WhileDownloadModelsInFlight_CancelsDownloadAndThrowsZeroObjectDisposedExceptions()
        {
            for (int iteration = 0; iteration < 5; iteration++)
            {
                var downloadStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var downloadCanceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                int downloadCalls = 0;

                var bridge = new RaceDetectingTinyAsrNativeBridge();
                var service = new TinyAsrService(
                    bridge,
                    areModelsDownloaded: () => false,
                    modelsDirProvider: () => Path.Combine(_tempDir, $"asr_dl_{iteration}"),
                    downloadFileAsync: async (_, _, _, _, _, ct) =>
                    {
                        Interlocked.Increment(ref downloadCalls);
                        downloadStarted.TrySetResult(true);
                        try
                        {
                            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                        }
                        catch (OperationCanceledException)
                        {
                            downloadCanceled.TrySetResult(true);
                            throw;
                        }
                    });

                Task<(bool Ok, string Message)> downloadTask = service.DownloadModelsAsync();
                await downloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

                Stopwatch sw = Stopwatch.StartNew();
                service.Dispose();
                sw.Stop();

                Assert.True(sw.ElapsedMilliseconds < 1500, $"TinyAsrService.Dispose blocked for {sw.ElapsedMilliseconds} ms.");
                Assert.True(await downloadCanceled.Task.WaitAsync(TimeSpan.FromSeconds(5)));

                var result = await downloadTask.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.False(result.Ok);

                // Subsequent calls after Dispose must be rejected cleanly.
                int callsBefore = Volatile.Read(ref downloadCalls);
                var postDownload = await service.DownloadModelsAsync();
                var postEnsure = await service.EnsureModelsReadyAsync();
                var postStart = await service.StartListeningAsync(assistantMode: false, autoStopOnSilence: false);
                var postCaptions = await service.GenerateRecordingCaptionsAsync(Path.Combine(_tempDir, "clip.mp4"));
                var postPoll = service.PollListening();

                Assert.False(postDownload.Ok);
                Assert.False(postEnsure.Ok);
                Assert.False(postStart.Ok);
                Assert.False(postCaptions.Ok);
                Assert.False(postPoll.IsActive);
                Assert.Equal(callsBefore, Volatile.Read(ref downloadCalls));

                service.Dispose();
            }
        }

        [Fact]
        public async Task TinyAsrService_ConcurrentPollStopAndDisposeStress_NoBufferCorruptionAndNoStatusChangedUnderLock()
        {
            for (int iteration = 0; iteration < 8; iteration++)
            {
                var bridge = new RaceDetectingTinyAsrNativeBridge();
                var service = new TinyAsrService(
                    bridge,
                    areModelsDownloaded: () => true,
                    modelsDirProvider: () => Path.Combine(_tempDir, $"asr_stress_{iteration}"),
                    disposeStopTimeoutMs: 1000);

                bool statusCallbackDeadlocked = false;
                service.StatusChanged += snapshot =>
                {
                    // If StatusChanged were invoked while holding _dictationLock, calling PollListening()
                    // on another thread and joining it would immediately deadlock.
                    var probe = new Thread(() =>
                    {
                        _ = service.GetSnapshot();
                        _ = service.PollListening();
                    })
                    {
                        IsBackground = true
                    };
                    probe.Start();
                    if (!probe.Join(TimeSpan.FromSeconds(2)))
                    {
                        statusCallbackDeadlocked = true;
                    }
                };

                var start = await service.StartListeningAsync(assistantMode: false, autoStopOnSilence: false);
                Assert.True(start.Ok);

                var failures = new ConcurrentBag<string>();
                using var stopSignal = new CancellationTokenSource();

                // Spawn concurrent pollers on dedicated threads so they never starve the ThreadPool.
                Task[] pollTasks = Enumerable.Range(0, 2).Select(_ => Task.Factory.StartNew(() =>
                {
                    while (!stopSignal.IsCancellationRequested)
                    {
                        try
                        {
                            var (committed, partial, _, _) = service.PollListening();
                            if (!string.IsNullOrEmpty(committed) && !Regex.IsMatch(committed, @"^committed-\d+-payload$"))
                            {
                                failures.Add($"Corrupted committed buffer: '{committed}'");
                            }
                            if (!string.IsNullOrEmpty(partial) && !Regex.IsMatch(partial, @"^partial-\d+-payload$"))
                            {
                                failures.Add($"Corrupted partial buffer: '{partial}'");
                            }
                        }
                        catch (Exception ex)
                        {
                            failures.Add($"PollListening threw: {ex}");
                        }

                        Thread.Sleep(1);
                    }
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();

                await Task.Delay(5);

                // Race StopListening / StopListeningAsync / Dispose concurrently with active pollers.
                Task stopTask = iteration % 2 == 0
                    ? Task.Run(() =>
                    {
                        string finalText = service.StopListening();
                        if (!string.IsNullOrEmpty(finalText) && !Regex.IsMatch(finalText, @"^final-\d+-payload$"))
                        {
                            failures.Add($"Corrupted final buffer: '{finalText}'");
                        }
                    })
                    : Task.Run(async () =>
                    {
                        string finalText = await service.StopListeningAsync();
                        if (!string.IsNullOrEmpty(finalText) && !Regex.IsMatch(finalText, @"^final-\d+-payload$"))
                        {
                            failures.Add($"Corrupted final buffer: '{finalText}'");
                        }
                    });

                Task disposeTask = Task.Run(() => service.Dispose());

                await Task.WhenAll(stopTask, disposeTask).WaitAsync(TimeSpan.FromSeconds(5));
                stopSignal.Cancel();
                await Task.WhenAll(pollTasks).WaitAsync(TimeSpan.FromSeconds(5));

                Assert.False(statusCallbackDeadlocked, "StatusChanged was invoked while holding _dictationLock.");
                Assert.Equal(0, bridge.OverlapViolations);
                Assert.Empty(failures);
            }
        }

        [Fact]
        public async Task ShelfThumbnailLoader_Dispose_WhileRequestsInFlightAndQueued_CancelsCleanlyAndThrowsZeroObjectDisposedExceptions()
        {
            for (int iteration = 0; iteration < 4; iteration++)
            {
                var loader = new ShelfThumbnailLoader<string>(maxConcurrency: 2, cacheCapacity: 16);
                int activeEntered = 0;
                var twoActiveEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                int canceledFetches = 0;
                int postDisposeFetches = 0;
                var exceptions = new ConcurrentBag<Exception>();

                var requestTasks = new List<Task<bool>>();
                for (int i = 0; i < 8; i++)
                {
                    object slotKey = new object();
                    string path = Path.Combine(_tempDir, $"thumb_{iteration}_{i}.png");
                    requestTasks.Add(Task.Run(async () =>
                    {
                        try
                        {
                            return await loader.RequestThumbnailAsync(
                                slotKey: slotKey,
                                path: path,
                                fetchAsync: async (p, ct) =>
                                {
                                    if (Interlocked.Increment(ref activeEntered) == 2)
                                    {
                                        twoActiveEntered.TrySetResult(true);
                                    }

                                    try
                                    {
                                        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                                        return p;
                                    }
                                    catch (OperationCanceledException)
                                    {
                                        Interlocked.Increment(ref canceledFetches);
                                        throw;
                                    }
                                },
                                onThumbnailReady: _ => { },
                                onFetchFailed: (_, ex) => exceptions.Add(ex));
                        }
                        catch (Exception ex)
                        {
                            exceptions.Add(ex);
                            return false;
                        }
                    }));
                }

                await twoActiveEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

                Stopwatch sw = Stopwatch.StartNew();
                loader.Dispose();
                loader.Dispose();
                sw.Stop();

                Assert.True(sw.ElapsedMilliseconds < 1500, $"ShelfThumbnailLoader.Dispose blocked for {sw.ElapsedMilliseconds} ms.");

                bool[] results = await Task.WhenAll(requestTasks).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.All(results, r => Assert.False(r));
                Assert.True(Volatile.Read(ref canceledFetches) >= 1);
                Assert.DoesNotContain(exceptions, ex => ex is ObjectDisposedException);
                Assert.Empty(exceptions);

                // Post-dispose request must be rejected immediately without invoking fetchAsync.
                bool postResult = await loader.RequestThumbnailAsync(
                    slotKey: new object(),
                    path: Path.Combine(_tempDir, "post.png"),
                    fetchAsync: (_, _) =>
                    {
                        Interlocked.Increment(ref postDisposeFetches);
                        return Task.FromResult("unexpected");
                    },
                    onThumbnailReady: _ => { });

                Assert.False(postResult);
                Assert.Equal(0, Volatile.Read(ref postDisposeFetches));
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task DataGuardController_DisposeWhileCallersQueuedOnGate_ThrowsZeroObjectDisposedExceptions(bool useAsyncDispose)
        {
            for (int iteration = 0; iteration < 5; iteration++)
            {
                var controller = new DataGuardController(TimeSpan.FromMilliseconds(50));
                FieldInfo gateField = typeof(DataGuardController).GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.NotNull(gateField);
                var gate = Assert.IsType<SemaphoreSlim>(gateField.GetValue(controller));

                // Hold _gate so queued async callers block on WaitAsync.
                await gate.WaitAsync();
                var exceptions = new ConcurrentBag<Exception>();
                var apps = new List<DataGuardAppEntry>();
                var savedApps = new List<DataGuardSavedApp>();

                async Task RunGuarded(Func<Task> action)
                {
                    try
                    {
                        await action();
                    }
                    catch (Exception ex)
                    {
                        exceptions.Add(ex);
                    }
                }

                // Invoke async operations directly so each caller synchronously enters WaitAsync on _gate
                // before disposal begins (avoiding ThreadPool scheduling races).
                var queuedTaskList = new List<Task>
                {
                    RunGuarded(() => controller.SyncAllowedAppsAsync(apps)),
                    RunGuarded(() => controller.GetBlockedEventsAsync()),
                    RunGuarded(() => controller.DisableAsync()),
                    RunGuarded(() => controller.EnableAsync(apps))
                };
                if (iteration == 0)
                {
                    queuedTaskList.Add(RunGuarded(() => controller.RefreshAppsAsync(savedApps)));
                }
                Task[] queuedTasks = queuedTaskList.ToArray();

                // Begin disposal synchronously so _disposed is guaranteed to be set before releasing _gate.
                // This prevents EnableAsync on Windows from ever observing _disposed == 0 and attempting
                // Process.Start(Verb = "runas") after gate.Release().
                Task disposeTask;
                if (useAsyncDispose)
                {
                    disposeTask = controller.DisposeAsync().AsTask();
                }
                else
                {
                    controller.Dispose();
                    disposeTask = Task.CompletedTask;
                }

                // Release the external holder so queued callers and DisposeAsync unwind cleanly.
                gate.Release();

                await Task.WhenAll(queuedTasks.Append(disposeTask)).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.DoesNotContain(exceptions, ex => ex is ObjectDisposedException);
                Assert.Empty(exceptions);

                // Post-dispose operations must reject cleanly without throwing.
                Assert.False(await controller.EnableAsync(apps));
                Assert.False(await controller.SyncAllowedAppsAsync(apps));
                Assert.Empty(await controller.GetBlockedEventsAsync());
                await controller.DisableAsync();
                Assert.Empty(await controller.RefreshAppsAsync(savedApps));
            }
        }

        [Fact]
        public void MainWindow_ShutdownWiring_GuardsCheckUpdateClickAndDisposesJsonStoreAndShelfThumbnailLoader()
        {
            string root = RepoTestHelper.GetRepoRoot();
            string mainWindowCs = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "MainWindow.xaml.cs"));

            Match checkUpdateMatch = Regex.Match(
                mainWindowCs,
                @"private void CheckUpdate_Click\(object sender, RoutedEventArgs e\)\s*\{(?<body>[\s\S]*?)\r?\n\s{8}\}",
                RegexOptions.Multiline);
            Assert.True(checkUpdateMatch.Success, "Could not locate CheckUpdate_Click in MainWindow.xaml.cs.");
            string checkUpdateBody = checkUpdateMatch.Groups["body"].Value;
            Assert.Contains("RunUiAction", checkUpdateBody);
            Assert.Contains("_isExiting", checkUpdateBody);
            Assert.Contains("catch (OperationCanceledException)", checkUpdateBody);
            Assert.Contains("catch (ObjectDisposedException)", checkUpdateBody);

            Match closedMatch = Regex.Match(
                mainWindowCs,
                @"private void MainWindow_Closed\(object sender, WindowEventArgs args\)\s*\{(?<body>[\s\S]*?)\r?\n\s{8}\}",
                RegexOptions.Multiline);
            Assert.True(closedMatch.Success, "Could not locate MainWindow_Closed in MainWindow.xaml.cs.");
            string closedBody = closedMatch.Groups["body"].Value;
            int cleanupIndex = closedBody.IndexOf("CleanupHardwareMonitors();", StringComparison.Ordinal);
            int flushDisposeIndex = closedBody.IndexOf("FlushAndDisposeShutdownResources();", StringComparison.Ordinal);
            Assert.True(cleanupIndex >= 0 && flushDisposeIndex > cleanupIndex,
                "MainWindow_Closed must stop UI timers in CleanupHardwareMonitors() before FlushAndDisposeShutdownResources().");

            Match disposeResourcesMatch = Regex.Match(
                mainWindowCs,
                @"private void DisposeShutdownResources\(\)\s*\{(?<body>[\s\S]*?)\r?\n\s{8}\}",
                RegexOptions.Multiline);
            Assert.True(disposeResourcesMatch.Success, "Could not locate DisposeShutdownResources in MainWindow.xaml.cs.");
            string disposeBody = disposeResourcesMatch.Groups["body"].Value;
            Assert.Contains("_shelfThumbnailLoader?.Dispose();", disposeBody);
            Assert.Contains("_jsonStore?.Dispose();", disposeBody);
        }

        [Fact]
        public void AllFiveServices_NeverAccessSemaphoreSlimAvailableWaitHandle()
        {
            string root = RepoTestHelper.GetRepoRoot();
            string[] serviceFiles =
            {
                Path.Combine(root, "IslandOS.AppCore", "AppUpdateService.cs"),
                Path.Combine(root, "IslandOS.AppCore", "AsyncJsonStore.cs"),
                Path.Combine(root, "IslandOS.AppCore", "TinyAsrService.cs"),
                Path.Combine(root, "IslandOS.AppCore", "ShelfServices.cs"),
                Path.Combine(root, "IslandOS.AppCore", "DataGuardController.cs")
            };

            foreach (string file in serviceFiles)
            {
                string source = File.ReadAllText(file);
                Assert.DoesNotContain("AvailableWaitHandle", source);
            }
        }

        private sealed class RaceDetectingTinyAsrNativeBridge : ITinyAsrNativeBridge
        {
            private int _activeDictationFfiCalls;
            private int _overlapViolations;
            private int _seq;

            public int OverlapViolations => Volatile.Read(ref _overlapViolations);

            public int LoadModels(string asrPath, string vadPath, uint threads) => 0;
            public int UnloadModels() => 1;
            public int SetNoiseCancellation(int enabled) => 0;
            public int TranscribeRecordingToSrt(string srtPath, string lang) => 0;
            public int ClearRecordingCaptionAudio() => 0;
            public string GetLastError() => "";

            public int DictationStart(string lang, int autoStopOnSilence)
            {
                EnterDictationFfi();
                try
                {
                    Thread.SpinWait(50);
                    return 0;
                }
                finally
                {
                    ExitDictationFfi();
                }
            }

            public int DictationPoll(
                byte[] committedBuf,
                UIntPtr committedMax,
                byte[] partialBuf,
                UIntPtr partialMax,
                out int isActive,
                out int eouTriggered)
            {
                EnterDictationFfi();
                try
                {
                    int s = Interlocked.Increment(ref _seq);
                    WriteNullTerminatedUtf8Slow(committedBuf, $"committed-{s}-payload");
                    WriteNullTerminatedUtf8Slow(partialBuf, $"partial-{s}-payload");
                    isActive = 1;
                    eouTriggered = 0;
                    return 0;
                }
                finally
                {
                    ExitDictationFfi();
                }
            }

            public int DictationStop(byte[] finalBuf, UIntPtr finalMax)
            {
                EnterDictationFfi();
                try
                {
                    int s = Interlocked.Increment(ref _seq);
                    WriteNullTerminatedUtf8Slow(finalBuf, $"final-{s}-payload");
                    return 0;
                }
                finally
                {
                    ExitDictationFfi();
                }
            }

            private void EnterDictationFfi()
            {
                if (Interlocked.Increment(ref _activeDictationFfiCalls) > 1)
                {
                    Interlocked.Increment(ref _overlapViolations);
                }
            }

            private void ExitDictationFfi()
            {
                Interlocked.Decrement(ref _activeDictationFfiCalls);
            }

            private static void WriteNullTerminatedUtf8Slow(byte[] dest, string value)
            {
                byte[] bytes = Encoding.UTF8.GetBytes(value);
                int len = Math.Min(bytes.Length, dest.Length - 1);
                for (int i = 0; i < len; i++)
                {
                    dest[i] = bytes[i];
                    if ((i & 7) == 0)
                    {
                        Thread.SpinWait(10);
                    }
                }
                dest[len] = 0;
            }
        }
    }
}
