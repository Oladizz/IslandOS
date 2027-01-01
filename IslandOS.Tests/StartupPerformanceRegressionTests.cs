using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using IslandOS.UI;
using Xunit;

namespace IslandOS.Tests
{
    public sealed class StartupPerformanceRegressionTests
    {
        private sealed class StubTinyAsrBridge : ITinyAsrNativeBridge
        {
            public int LoadModels(string asrPath, string vadPath, uint threads) => 0;
            public int UnloadModels() => 1;
            public int SetNoiseCancellation(int enabled) => 0;
            public int DictationStart(string lang, int autoStopOnSilence) => 0;
            public int DictationPoll(byte[] committedBuf, UIntPtr committedMax, byte[] partialBuf, UIntPtr partialMax, out int isActive, out int eouTriggered)
            {
                isActive = 0;
                eouTriggered = 0;
                return 0;
            }
            public int DictationStop(byte[] finalBuf, UIntPtr finalMax) => 0;
            public int TranscribeRecordingToSrt(string srtPath, string lang) => 0;
            public int ClearRecordingCaptionAudio() => 0;
            public string GetLastError() => "";
        }

        [Fact]
        public void StartupSettingsCache_ReadsOnceAndConsumesOnce()
        {
            StartupSettingsCache.ResetForTest();
            string tempDir = Path.Combine(Path.GetTempPath(), "IslandOS_SettingsCache_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            string settingsPath = Path.Combine(tempDir, "settings.json");

            try
            {
                File.WriteAllText(settingsPath, "{\"AutoUpdateEnabled\":false,\"ExpandOnClick\":false,\"RamAlertThreshold\":78}");

                var preloaded = StartupSettingsCache.ReadAndCacheSync(settingsPath);
                Assert.NotNull(preloaded);
                Assert.False(preloaded.AutoUpdateEnabled);
                Assert.False(preloaded.ExpandOnClick);
                Assert.Equal(78, preloaded.RamAlertThreshold);

                // First Wave 1 consume returns the cached object without re-reading disk.
                Assert.True(StartupSettingsCache.TryConsumeCached(settingsPath, out var consumed));
                Assert.Same(preloaded, consumed);

                // Second consume returns false (consume-once).
                Assert.False(StartupSettingsCache.TryConsumeCached(settingsPath, out var second));
                Assert.Null(second);
            }
            finally
            {
                StartupSettingsCache.ResetForTest();
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void StartupSettingsCache_MissingOrCorruptFile_ReturnsNullAndDoesNotCache()
        {
            StartupSettingsCache.ResetForTest();
            string tempDir = Path.Combine(Path.GetTempPath(), "IslandOS_SettingsCacheBad_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            string missingPath = Path.Combine(tempDir, "missing.json");
            string corruptPath = Path.Combine(tempDir, "corrupt.json");

            try
            {
                Assert.Null(StartupSettingsCache.ReadAndCacheSync(missingPath));
                Assert.False(StartupSettingsCache.TryConsumeCached(missingPath, out _));

                File.WriteAllText(corruptPath, "{not-valid-json");
                Assert.Null(StartupSettingsCache.ReadAndCacheSync(corruptPath));
                Assert.False(StartupSettingsCache.TryConsumeCached(corruptPath, out _));
            }
            finally
            {
                StartupSettingsCache.ResetForTest();
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void TryApplyPendingUpdateOnLaunch_SkipsSettingsReadWhenNoPendingUpdateExists()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "IslandOS_NoPendingUpdate_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);

            try
            {
                int settingsReadCount = 0;
                bool launched = AppUpdateService.TryApplyPendingUpdateOnLaunch(
                    detectInstalledCopy: () => true,
                    readAutoUpdateSetting: () =>
                    {
                        settingsReadCount++;
                        return true;
                    },
                    getCurrentVersion: () => new Version(1, 0, 50, 0),
                    updatesDirectory: tempDir,
                    launchInstaller: (_, _) => true);

                Assert.False(launched);
                Assert.Equal(0, settingsReadCount);
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public async Task AppUpdateService_DeferredInstallCheck_DefersDiskProbeOffConstructionThread()
        {
            int detectCalls = 0;
            using var svc = new AppUpdateService(
                new Version(1, 0, 50, 0),
                isInstalledCopy: null,
                detectInstalledCopy: () =>
                {
                    Interlocked.Increment(ref detectCalls);
                    return true;
                });

            // Construction must not touch the filesystem synchronously.
            Assert.Equal(0, Volatile.Read(ref detectCalls));
            Assert.False(svc.IsInstalledCopy);

            // Running an async check resolves DetectInstalledCopy on a background thread.
            svc.HttpGetOverride = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            await svc.CheckAndDownloadAsync(manual: true);

            Assert.Equal(1, Volatile.Read(ref detectCalls));
            Assert.True(svc.IsInstalledCopy);
        }

        [Fact]
        public async Task TinyAsrService_DeferredConstruction_AvoidsSyncDiskChecksOnCtorAndGetSnapshot()
        {
            int diskCheckCalls = 0;
            using var svc = new TinyAsrService(
                new StubTinyAsrBridge(),
                areModelsDownloaded: () =>
                {
                    Interlocked.Increment(ref diskCheckCalls);
                    return true;
                },
                deferModelCheck: true);

            Assert.Equal(0, Volatile.Read(ref diskCheckCalls));
            Assert.False(svc.ModelsDownloadedCached);

            var initialSnap = svc.GetSnapshot();
            Assert.False(initialSnap.ModelsDownloaded);
            Assert.Equal(0, Volatile.Read(ref diskCheckCalls));

            TinyAsrStatusSnapshot published = null;
            svc.StatusChanged += snap => published = snap;

            bool downloaded = await svc.RefreshModelsDownloadedAsync();
            Assert.True(downloaded);
            Assert.Equal(1, Volatile.Read(ref diskCheckCalls));
            Assert.True(svc.ModelsDownloadedCached);
            Assert.True(svc.GetSnapshot().ModelsDownloaded);
            Assert.Equal("Offline · Ready", svc.GetSnapshot().StatusMessage);
            Assert.NotNull(published);
            Assert.True(published.ModelsDownloaded);

            // Subsequent GetSnapshot calls still do not hit disk.
            _ = svc.GetSnapshot();
            Assert.Equal(1, Volatile.Read(ref diskCheckCalls));
        }

        [Fact]
        public async Task LazyStoreHydrationCoordinator_IsIdempotentDeduplicatesConcurrentCallersAndKeepsOtherStoresUnloaded()
        {
            var coordinator = new LazyStoreHydrationCoordinator();
            Assert.Equal(0, coordinator.StartedStoreCount);
            Assert.Equal(0, coordinator.HydratedStoreCount);

            int tasksLoads = 0;
            var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            Task load1 = coordinator.EnsureHydratedAsync(SecondaryStoreKind.Tasks, async () =>
            {
                Interlocked.Increment(ref tasksLoads);
                await gate.Task;
            });
            Task load2 = coordinator.EnsureHydratedAsync(SecondaryStoreKind.Tasks, async () =>
            {
                Interlocked.Increment(ref tasksLoads);
                await gate.Task;
            });

            Assert.Same(load1, load2);
            Assert.True(coordinator.IsStarted(SecondaryStoreKind.Tasks));
            Assert.False(coordinator.IsHydrated(SecondaryStoreKind.Tasks));
            Assert.Equal(1, coordinator.StartedStoreCount);

            // Other 5 stores remain untouched.
            Assert.False(coordinator.IsStarted(SecondaryStoreKind.Clipboard));
            Assert.False(coordinator.IsStarted(SecondaryStoreKind.Shelf));
            Assert.False(coordinator.IsStarted(SecondaryStoreKind.Calendar));
            Assert.False(coordinator.IsStarted(SecondaryStoreKind.MediaHistory));
            Assert.False(coordinator.IsStarted(SecondaryStoreKind.WifiSession));

            gate.SetResult(true);
            await Task.WhenAll(load1, load2);

            Assert.Equal(1, Volatile.Read(ref tasksLoads));
            Assert.True(coordinator.IsHydrated(SecondaryStoreKind.Tasks));
            Assert.Equal(1, coordinator.HydratedStoreCount);

            // Subsequent call returns immediately without re-invoking loader.
            await coordinator.EnsureHydratedAsync(SecondaryStoreKind.Tasks, () =>
            {
                Interlocked.Increment(ref tasksLoads);
                return Task.CompletedTask;
            });
            Assert.Equal(1, Volatile.Read(ref tasksLoads));
        }

        [Fact]
        public async Task LazyStoreHydrationCoordinator_BackgroundWriterPreHydratesSoExistingRecordsArePreserved()
        {
            var coordinator = new LazyStoreHydrationCoordinator();
            var persistedOnDisk = new List<string> { "persisted-clip-1", "persisted-clip-2" };
            var inMemory = new List<string>();

            Task LoadClipboardAsync()
            {
                inMemory.AddRange(persistedOnDisk);
                return Task.CompletedTask;
            }

            // Simulate a background clipboard capture while the island is collapsed and Clipboard tab has never opened.
            await coordinator.EnsureHydratedAsync(SecondaryStoreKind.Clipboard, LoadClipboardAsync);
            inMemory.Insert(0, "new-background-clip");
            persistedOnDisk = new List<string>(inMemory);

            Assert.Equal(new[] { "new-background-clip", "persisted-clip-1", "persisted-clip-2" }, persistedOnDisk);
        }

        [Fact]
        public void MainWindowStartup_DoesNotEagerlyLoadSecondaryStoresOrRunSyncUiDiskChecks()
        {
            string mainWindowPath = Path.Combine(RepoTestHelper.GetRepoRoot(), "IslandOS.UI", "MainWindow.xaml.cs");
            string code = File.ReadAllText(mainWindowPath);

            // Wave 2 InitializeSecondaryPersistenceAsync must not eagerly load any of the 6 secondary JSON stores.
            var secondaryMatch = Regex.Match(
                code,
                @"private async Task InitializeSecondaryPersistenceAsync\(\)[\s\S]*?private Task EnqueueOnUiThreadAsync");
            Assert.True(secondaryMatch.Success, "Could not locate InitializeSecondaryPersistenceAsync.");
            string secondaryBody = secondaryMatch.Value;

            Assert.DoesNotContain("LoadTasksAsync()", secondaryBody);
            Assert.DoesNotContain("LoadClipboardHistoryAsync()", secondaryBody);
            Assert.DoesNotContain("LoadShelfAsync()", secondaryBody);
            Assert.DoesNotContain("LoadCalendarDataAsync()", secondaryBody);
            Assert.DoesNotContain("LoadMediaHistoryAsync()", secondaryBody);
            Assert.DoesNotContain("LoadWifiSessionAsync()", secondaryBody);

            // LoadSettingsAsync must check StartupSettingsCache before reading settings.json from disk.
            Assert.Contains("StartupSettingsCache.TryConsumeCached(_settingsDataPath", code);

            // Wave 1 AppUpdateService & TinyAsrService initialization must use deferred non-blocking factories.
            Assert.Contains("AppUpdateService.CreateDeferredInstallCheck()", code);
            Assert.Contains("TinyAsrService.CreateDeferred()", code);
            Assert.Contains("_tinyAsrService.RefreshModelsDownloadedAsync()", code);
            Assert.DoesNotContain("TinyAsrService.AreModelsDownloaded()", code);
        }

        [Fact]
        public void LoadSettingsAsync_GatesWindowPlacementAndShellUpdatesOnSettingDiffs()
        {
            string mainWindowPath = Path.Combine(RepoTestHelper.GetRepoRoot(), "IslandOS.UI", "MainWindow.xaml.cs");
            string code = File.ReadAllText(mainWindowPath);

            var loadMatch = Regex.Match(
                code,
                @"private async Task LoadSettingsAsync\(\)[\s\S]*?private void SaveSettings\(\)");
            Assert.True(loadMatch.Success, "Could not locate LoadSettingsAsync.");
            string loadBody = loadMatch.Value;

            // Snapshots of layout and shell settings must be captured before applying doc.
            int docIndex = loadBody.IndexOf("if (doc != null)", StringComparison.Ordinal);
            Assert.True(docIndex > 0, "Could not locate 'if (doc != null)' inside LoadSettingsAsync.");
            string preDocSection = loadBody.Substring(0, docIndex);

            Assert.Contains("prevTargetMonitorId = _targetMonitorId", preDocSection);
            Assert.Contains("prevCustomOffsetX = _customOffsetX", preDocSection);
            Assert.Contains("prevCustomOffsetY = _customOffsetY", preDocSection);
            Assert.Contains("prevCollapsedShellStyle = _collapsedShellStyle", preDocSection);
            Assert.Contains("prevAlwaysShowInAltTab = _alwaysShowInAltTab", preDocSection);
            Assert.Contains("prevShowIdleMetrics = _showIdleMetrics", preDocSection);
            Assert.Contains("prevFocusUiMode = _focusUiMode", preDocSection);

            // Post-startup placement calls must be gated by their governing diff flags.
            var startupGateMatch = Regex.Match(
                loadBody,
                @"if \(_startupConfigurationComplete\)\s*\{[\s\S]*?\n                \}");
            Assert.True(startupGateMatch.Success, "Could not locate _startupConfigurationComplete block in LoadSettingsAsync.");
            string gateBlock = startupGateMatch.Value;

            Assert.Matches(@"if\s*\(\s*monitorChanged\s*\)\s*\{\s*RefreshActiveMonitorBounds\(updateMonitorSelector:\s*true\);\s*\}", gateBlock);
            Assert.Matches(@"if\s*\(\s*altTabChanged\s*\)\s*\{\s*UpdateWindowSwitcherVisibility\(_isExpanded\);\s*\}", gateBlock);
            Assert.Matches(@"if\s*\(\s*monitorChanged\s*\|\|\s*offsetChanged\s*\|\|\s*shellStyleChanged\s*\)\s*\{\s*PlaceCanvasWindow\(\);\s*\}", gateBlock);
            Assert.Matches(@"if\s*\(\s*shellStyleChanged\s*\|\|\s*idleMetricsChanged\s*\|\|\s*focusUiModeChanged\s*\)\s*\{\s*UpdateCollapsedState\(\);\s*\}", gateBlock);
        }

        [Fact]
        public void SyncHardwareSlidersFromSystem_UsesCachedBrightnessAndOffloadsColdProbeOffUiThread()
        {
            string mainWindowPath = Path.Combine(RepoTestHelper.GetRepoRoot(), "IslandOS.UI", "MainWindow.xaml.cs");
            string code = File.ReadAllText(mainWindowPath);

            var syncMatch = Regex.Match(
                code,
                @"private void SyncHardwareSlidersFromSystem\(\)[\s\S]*?private void SyncVolumeSliderUI");
            Assert.True(syncMatch.Success, "Could not locate SyncHardwareSlidersFromSystem.");
            string syncBody = syncMatch.Value;

            // Cached brightness path renders immediately when _lastBrightnessPercent >= 0.
            Assert.Contains("if (_lastBrightnessPercent >= 0)", syncBody);
            Assert.Contains("SyncBrightnessSliderUI(_lastBrightnessPercent);", syncBody);

            // TryGetBrightness must only run inside Task.Run, never synchronously before Task.Run.
            int taskRunIndex = syncBody.IndexOf("Task.Run(", StringComparison.Ordinal);
            int tryGetIndex = syncBody.IndexOf("BrightnessController.TryGetBrightness(", StringComparison.Ordinal);
            Assert.True(taskRunIndex > 0, "SyncHardwareSlidersFromSystem must offload cold-start brightness queries via Task.Run.");
            Assert.True(tryGetIndex > taskRunIndex, "BrightnessController.TryGetBrightness must not execute synchronously before Task.Run.");

            // UI update must be marshaled back via DispatcherQueue and guard against intervening updates or writes.
            string asyncPortion = syncBody.Substring(taskRunIndex);
            Assert.Contains("DispatcherQueue?.TryEnqueue(", asyncPortion);
            Assert.Contains("_lastBrightnessPercent >= 0", asyncPortion);
            Assert.Contains("IsBrightnessWriteInFlight()", asyncPortion);
            Assert.Contains("_hardwareMonitorsDisposed", asyncPortion);
        }

        [Fact]
        public void HydrateTabPanelOnFirstRealization_RecordTab_OffloadsFileExistsOffUiThread()
        {
            string mainWindowPath = Path.Combine(RepoTestHelper.GetRepoRoot(), "IslandOS.UI", "MainWindow.xaml.cs");
            string code = File.ReadAllText(mainWindowPath);

            var recordMatch = Regex.Match(
                code,
                @"case ""Record"":[\s\S]*?case ""Voice"":");
            Assert.True(recordMatch.Success, "Could not locate Record case in HydrateTabPanelOnFirstRealization.");
            string recordBody = recordMatch.Value;

            // File.Exists must only execute inside Task.Run, not synchronously on the UI thread.
            int taskRunIndex = recordBody.IndexOf("Task.Run(", StringComparison.Ordinal);
            int fileExistsIndex = recordBody.IndexOf("File.Exists(", StringComparison.Ordinal);
            Assert.True(taskRunIndex > 0, "Record tab hydration must offload File.Exists via Task.Run.");
            Assert.True(fileExistsIndex > taskRunIndex, "Record tab hydration must not call File.Exists synchronously before Task.Run.");

            // UI callback must verify disposal, active recording state, and matching LastOutputPath.
            string asyncPortion = recordBody.Substring(taskRunIndex);
            Assert.Contains("DispatcherQueue?.TryEnqueue(", asyncPortion);
            Assert.Contains("_hardwareMonitorsDisposed", asyncPortion);
            Assert.Contains("_recorderController?.State.LastOutputPath", asyncPortion);
            Assert.Contains("RecordLastFileNameText", asyncPortion);
            Assert.Contains("RecordLastFileCard", asyncPortion);
        }
    }
}
