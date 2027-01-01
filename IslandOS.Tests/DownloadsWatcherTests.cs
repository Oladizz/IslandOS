using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using IslandOS.UI;
using Xunit;

namespace IslandOS.Tests
{
    public sealed class DownloadsWatcherTests : IDisposable
    {
        private readonly string _tempDir;

        public DownloadsWatcherTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "IslandOS_DownloadsWatcherTests_" + Guid.NewGuid().ToString("N"));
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
            catch { }
        }

        [Theory]
        [InlineData("archive.zip.crdownload", true, "archive.zip")]
        [InlineData("video.mp4.part", true, "video.mp4")]
        [InlineData("installer.exe.tmp", true, "installer.exe")]
        [InlineData("UPPER.CRDOWNLOAD", true, "UPPER")]
        [InlineData("readme.pdf", false, "readme.pdf")]
        [InlineData("", false, "Download")]
        public void StagingFileDetection_MatchesBrowserExtensionsAndDerivesDisplayName(
            string fileName,
            bool expectedIsStaging,
            string expectedDisplayName)
        {
            string fullPath = string.IsNullOrEmpty(fileName) ? string.Empty : Path.Combine(_tempDir, fileName);
            Assert.Equal(expectedIsStaging, DownloadsWatcherService.IsBrowserStagingFile(fullPath));
            Assert.Equal(expectedDisplayName, DownloadsWatcherService.DeriveDisplayName(fullPath));
        }

        [Fact]
        public void StagingCreationGrowthAndRenameToFinal_TransitionsToCompletion()
        {
            DateTime now = new DateTime(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            var snapshots = new List<DownloadsWatcherSnapshot>();

            using var watcher = new DownloadsWatcherService(
                downloadsFolderProvider: () => _tempDir,
                throttleInterval: TimeSpan.FromMilliseconds(500),
                staleEntryTimeout: TimeSpan.FromSeconds(30),
                utcNowProvider: () => now);
            watcher.SnapshotChanged += snap => snapshots.Add(snap);

            Assert.True(watcher.Start());

            string stagingPath = Path.Combine(_tempDir, "ubuntu.iso.crdownload");
            string finalPath = Path.Combine(_tempDir, "ubuntu.iso");

            File.WriteAllBytes(stagingPath, new byte[4096]);
            watcher.ProcessFileActivity(stagingPath, 4096);

            Assert.Single(snapshots);
            Assert.Single(snapshots[0].ActiveDownloads);
            Assert.Equal("ubuntu.iso", snapshots[0].ActiveDownloads[0].DisplayName);
            Assert.Equal(4096, snapshots[0].ActiveDownloads[0].BytesTransferred);

            // Simulate growth after 1 second -> computes transfer speed
            now = now.AddSeconds(1);
            watcher.ProcessFileActivity(stagingPath, 4096 + 1024 * 1024);

            Assert.Equal(2, snapshots.Count);
            Assert.True(snapshots[1].ActiveDownloads[0].BytesPerSecond >= 1024 * 1024 - 1);

            // Simulate browser rename-to-final completion
            File.Move(stagingPath, finalPath);
            now = now.AddMilliseconds(200);
            watcher.ProcessFileRenamed(stagingPath, finalPath, 4096 + 1024 * 1024);

            Assert.Equal(3, snapshots.Count);
            Assert.Empty(snapshots[2].ActiveDownloads);
            Assert.NotNull(snapshots[2].LatestCompletion);
            Assert.Equal(finalPath, snapshots[2].LatestCompletion.FinalPath);
            Assert.Equal("ubuntu.iso", snapshots[2].LatestCompletion.DisplayName);
            Assert.Equal(1, snapshots[2].CompletionSequence);
        }

        [Fact]
        public void StagingToStagingRename_TransfersTrackingWithoutPrematureCompletion()
        {
            DateTime now = new DateTime(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            var snapshots = new List<DownloadsWatcherSnapshot>();

            using var watcher = new DownloadsWatcherService(
                downloadsFolderProvider: () => _tempDir,
                throttleInterval: TimeSpan.FromMilliseconds(500),
                utcNowProvider: () => now);
            watcher.SnapshotChanged += snap => snapshots.Add(snap);
            Assert.True(watcher.Start());

            string unconfirmed = Path.Combine(_tempDir, "Unconfirmed 1234.crdownload");
            string namedStaging = Path.Combine(_tempDir, "report.pdf.crdownload");

            watcher.ProcessFileActivity(unconfirmed, 2048);
            now = now.AddMilliseconds(600);
            watcher.ProcessFileRenamed(unconfirmed, namedStaging, 2048);

            var latest = watcher.GetSnapshot();
            Assert.Single(latest.ActiveDownloads);
            Assert.Equal("report.pdf", latest.ActiveDownloads[0].DisplayName);
            Assert.Null(latest.LatestCompletion);
            Assert.Equal(0, latest.CompletionSequence);
        }

        [Fact]
        public void DeletingStagingFile_ClearsActiveDownloadWithoutStuckState()
        {
            DateTime now = new DateTime(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            var snapshots = new List<DownloadsWatcherSnapshot>();

            using var watcher = new DownloadsWatcherService(
                downloadsFolderProvider: () => _tempDir,
                throttleInterval: TimeSpan.FromMilliseconds(500),
                utcNowProvider: () => now);
            watcher.SnapshotChanged += snap => snapshots.Add(snap);
            Assert.True(watcher.Start());

            string partPath = Path.Combine(_tempDir, "movie.mkv.part");
            watcher.ProcessFileActivity(partPath, 500_000);
            Assert.Single(watcher.GetSnapshot().ActiveDownloads);

            watcher.ProcessFileDeleted(partPath);
            Assert.Empty(watcher.GetSnapshot().ActiveDownloads);
            Assert.Null(watcher.GetSnapshot().LatestCompletion);
        }

        [Fact]
        public void SustainedRapidWrites_AreThrottledToAtMostOncePer500Ms()
        {
            DateTime now = new DateTime(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            var emitTimes = new List<DateTime>();

            using var watcher = new DownloadsWatcherService(
                downloadsFolderProvider: () => _tempDir,
                throttleInterval: TimeSpan.FromMilliseconds(500),
                utcNowProvider: () => now);
            watcher.SnapshotChanged += _ => emitTimes.Add(now);
            Assert.True(watcher.Start());

            string stagingPath = Path.Combine(_tempDir, "large.bin.crdownload");

            // Simulate 50 rapid writes over 2.0 seconds (every 40ms)
            for (int i = 0; i < 50; i++)
            {
                watcher.ProcessFileActivity(stagingPath, (i + 1) * 65536L);
                now = now.AddMilliseconds(40);
            }

            // Over 2.0s with a 500ms throttle window, immediate emits should be at most 5 (t=0, 520ms, 1040ms, 1560ms...)
            Assert.InRange(emitTimes.Count, 1, 5);
            for (int i = 1; i < emitTimes.Count; i++)
            {
                Assert.True(
                    emitTimes[i] - emitTimes[i - 1] >= TimeSpan.FromMilliseconds(500),
                    $"Expected >= 500ms between throttled emits, got {(emitTimes[i] - emitTimes[i - 1]).TotalMilliseconds}ms.");
            }
        }

        [Fact]
        public void SimulatedBufferOverflow_TriggersBoundedTopLevelRescanAndIgnoresSubdirectories()
        {
            DateTime now = new DateTime(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);

            using var watcher = new DownloadsWatcherService(
                downloadsFolderProvider: () => _tempDir,
                throttleInterval: TimeSpan.FromMilliseconds(500),
                utcNowProvider: () => now);
            Assert.True(watcher.Start());

            // Track a stale entry that no longer exists on disk
            string stalePath = Path.Combine(_tempDir, "canceled.zip.tmp");
            watcher.ProcessFileActivity(stalePath, 1024);
            Assert.Single(watcher.GetSnapshot().ActiveDownloads);

            // Create a real top-level staging file AND a nested subdirectory staging file (must be ignored)
            string topLevelActive = Path.Combine(_tempDir, "active.tar.gz.part");
            File.WriteAllBytes(topLevelActive, new byte[8192]);

            string subDir = Path.Combine(_tempDir, "nested");
            Directory.CreateDirectory(subDir);
            string nestedStaging = Path.Combine(subDir, "ignored.zip.crdownload");
            File.WriteAllBytes(nestedStaging, new byte[8192]);

            // Simulate FileSystemWatcher buffer overflow
            watcher.HandleWatcherError(new InternalBufferOverflowException("Simulated overflow"));

            Assert.Equal(1, watcher.OverflowRecoveryCount);
            var snap = watcher.GetSnapshot();
            Assert.Single(snap.ActiveDownloads);
            Assert.Equal("active.tar.gz", snap.ActiveDownloads[0].DisplayName);
            Assert.Equal(8192, snap.ActiveDownloads[0].BytesTransferred);
        }

        [Fact]
        public void StaleStagingFile_ExpiresAutomaticallyAfterTimeout()
        {
            DateTime now = new DateTime(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);

            using var watcher = new DownloadsWatcherService(
                downloadsFolderProvider: () => _tempDir,
                throttleInterval: TimeSpan.FromMilliseconds(500),
                staleEntryTimeout: TimeSpan.FromSeconds(10),
                utcNowProvider: () => now);
            Assert.True(watcher.Start());

            string abandoned = Path.Combine(_tempDir, "abandoned.tmp");
            File.WriteAllBytes(abandoned, new byte[2048]);
            watcher.ProcessFileActivity(abandoned, 2048);
            Assert.Single(watcher.GetSnapshot().ActiveDownloads);

            // Advance beyond stale timeout with no further size growth
            now = now.AddSeconds(11);
            watcher.PruneStaleEntriesNow();

            Assert.Empty(watcher.GetSnapshot().ActiveDownloads);
        }

        [Fact]
        public void UnifiedDownloadFeed_TracksAppUpdateAndTinyAsrDeterminateProgressAndAnnouncements()
        {
            DateTime now = new DateTime(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            var emitted = new List<UnifiedDownloadSnapshot>();

            using var feed = new UnifiedDownloadFeed(
                completionDisplayDuration: TimeSpan.FromSeconds(10),
                utcNowProvider: () => now);
            feed.StateChanged += s => emitted.Add(s);

            // 1. AppUpdateService active download -> determinate ring, NO screen reader announcement during progress
            feed.ReportAppUpdateStatus(new UpdateStatusSnapshot
            {
                Stage = UpdateStage.Downloading,
                AvailableVersion = "1.2.3",
                DownloadPercent = 42,
                Message = "Downloading v1.2.3..."
            });

            var activeUpdate = feed.CurrentSnapshot;
            Assert.Equal(DownloadVisualState.Active, activeUpdate.State);
            Assert.False(activeUpdate.PrimaryDownload.IsIndeterminate);
            Assert.Equal(42, activeUpdate.PrimaryDownload.Percent);
            Assert.Equal("42%", activeUpdate.PrimaryDownload.CompactLabel);
            Assert.Equal("Settings", activeUpdate.PrimaryDownload.TargetTab);
            Assert.Null(activeUpdate.Announcement);

            // 2. AppUpdateService finishes -> completion cue + announcement
            feed.ReportAppUpdateStatus(new UpdateStatusSnapshot
            {
                Stage = UpdateStage.ReadyToInstall,
                AvailableVersion = "1.2.3",
                DownloadPercent = 100,
                Message = "v1.2.3 ready"
            });

            var completedUpdate = feed.CurrentSnapshot;
            Assert.Equal(DownloadVisualState.Completed, completedUpdate.State);
            Assert.Equal("Done", completedUpdate.PrimaryDownload.CompactLabel);
            Assert.Equal("Settings", completedUpdate.PrimaryDownload.TargetTab);
            Assert.NotNull(completedUpdate.Announcement);
            Assert.False(completedUpdate.Announcement.IsAlert);

            // 3. TinyAsrService starts downloading -> determinate ring routing to Voice, no progress announcement
            feed.ReportTinyAsrStatus(new TinyAsrStatusSnapshot
            {
                IsDownloading = true,
                DownloadPercent = 65,
                StatusMessage = "Downloading TinyASR... 65%"
            });

            var activeVoice = feed.CurrentSnapshot;
            Assert.Equal(DownloadVisualState.Active, activeVoice.State);
            Assert.Equal(DownloadSource.TinyAsr, activeVoice.PrimaryDownload.Source);
            Assert.False(activeVoice.PrimaryDownload.IsIndeterminate);
            Assert.Equal(65, activeVoice.PrimaryDownload.Percent);
            Assert.Equal("65%", activeVoice.PrimaryDownload.CompactLabel);
            Assert.Equal("Voice", activeVoice.PrimaryDownload.TargetTab);
            Assert.Null(activeVoice.Announcement);

            // 4. TinyAsrService fails -> failure cue + alert announcement
            feed.ReportTinyAsrStatus(new TinyAsrStatusSnapshot
            {
                IsDownloading = false,
                ModelsDownloaded = false,
                ModelsLoaded = false,
                DownloadPercent = 65,
                StatusMessage = "TinyASR download failed: network error"
            });

            var failedVoice = feed.CurrentSnapshot;
            Assert.Equal(DownloadVisualState.Failed, failedVoice.State);
            Assert.Equal("Voice", failedVoice.PrimaryDownload.TargetTab);
            Assert.NotNull(failedVoice.Announcement);
            Assert.True(failedVoice.Announcement.IsAlert);
        }

        [Fact]
        public void DisablingBrowserDownloads_ClearsBrowserRingWhileKeepingInternalAppRingsActive()
        {
            using var feed = new UnifiedDownloadFeed();

            // Report both a browser download and a TinyASR model download
            feed.ReportBrowserSnapshot(new DownloadsWatcherSnapshot(
                new[]
                {
                    new BrowserDownloadEntry(
                        Path.Combine(_tempDir, "file.zip.crdownload"),
                        "file.zip",
                        2_500_000,
                        1_500_000,
                        DateTime.UtcNow,
                        DateTime.UtcNow)
                },
                null,
                0));

            feed.ReportTinyAsrStatus(new TinyAsrStatusSnapshot
            {
                IsDownloading = true,
                DownloadPercent = 30,
                StatusMessage = "Downloading TinyASR... 30%"
            });

            Assert.Equal(2, feed.CurrentSnapshot.ActiveCount);

            // User disables Downloads folder watching in Settings
            feed.ClearBrowserDownloads();

            Assert.Equal(DownloadVisualState.Active, feed.CurrentSnapshot.State);
            Assert.Equal(1, feed.CurrentSnapshot.ActiveCount);
            Assert.Equal(DownloadSource.TinyAsr, feed.CurrentSnapshot.PrimaryDownload.Source);
            Assert.Equal(30, feed.CurrentSnapshot.PrimaryDownload.Percent);
        }

        [Fact]
        public void CollapsedPillLayout_CoexistsCleanlyWithMediaRamUpdateAndDownloadBadges()
        {
            var badges = new CollapsedStatusBadgesState(
                ShowRamBadge: true,
                ShowDataGuardBadge: false,
                ShowVoicePromptBadge: false,
                ShowUpdateBadge: true,
                ShowPomodoroBadge: false,
                ShowTaskBadge: false,
                ShowDownloadBadge: true);

            Assert.Equal(3, badges.VisibleCount);
            Assert.True(badges.HasAnyVisible);

            double railWidth = IslandLayoutMath.ComputeBadgeRailWidth(badges);
            double expectedRail = IslandLayoutMath.RamBadgeWidthDip
                + IslandLayoutMath.UpdateBadgeWidthDip
                + IslandLayoutMath.DownloadBadgeWidthDip
                + (2 * IslandLayoutMath.BadgeRailItemSpacingDip);
            Assert.Equal(expectedRail, railWidth);

            var mediaLayout = IslandLayoutMath.ComputeCollapsedMediaLayout(
                hasTrackTitle: true,
                badges: badges);
            Assert.True(mediaLayout.TargetWidthDip <= IslandLayoutMath.DefaultCanvasLogicalWidth);
            Assert.True(mediaLayout.TrackTitleMaxWidthDip >= IslandLayoutMath.MinMediaTrackTitleMaxWidthDip);
        }

        [Fact]
        public void UnifiedDownloadFeed_PauseAndResumeCompletionExpiry_PreservesRemainingWindow()
        {
            DateTime now = new DateTime(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            using var feed = new UnifiedDownloadFeed(
                completionDisplayDuration: TimeSpan.FromSeconds(12),
                utcNowProvider: () => now);

            string filePath = Path.Combine(_tempDir, "report.pdf");
            feed.ReportBrowserSnapshot(new DownloadsWatcherSnapshot(
                Array.Empty<BrowserDownloadEntry>(),
                new BrowserDownloadCompletion(filePath, "report.pdf", 4096, now),
                1));

            Assert.Equal(DownloadVisualState.Completed, feed.CurrentSnapshot.State);
            Assert.Equal(filePath, feed.CurrentSnapshot.PrimaryDownload.FinalFilePath);

            // Pause at t=4s (8s remaining)
            now = now.AddSeconds(4);
            feed.PauseCompletionExpiry();
            Assert.True(feed.IsCompletionExpiryPaused);

            // Leaving the menu open for >12s must NOT expire the completion cue
            now = now.AddSeconds(20);
            feed.ExpireTransientCueNow();
            Assert.Equal(DownloadVisualState.Completed, feed.CurrentSnapshot.State);
            Assert.Equal(filePath, feed.CurrentSnapshot.PrimaryDownload.FinalFilePath);

            // Resume at t=24s -> 8s remaining (expires at t=32s)
            feed.ResumeCompletionExpiry();
            Assert.False(feed.IsCompletionExpiryPaused);

            now = now.AddSeconds(7);
            feed.ExpireTransientCueNow();
            Assert.Equal(DownloadVisualState.Completed, feed.CurrentSnapshot.State);

            now = now.AddSeconds(2);
            feed.ExpireTransientCueNow();
            Assert.Equal(DownloadVisualState.Idle, feed.CurrentSnapshot.State);
        }

        [Fact]
        public async Task UnifiedDownloadFeed_PauseCompletionExpiry_HaltsLiveTimerUntilResumed()
        {
            using var feed = new UnifiedDownloadFeed(
                completionDisplayDuration: TimeSpan.FromMilliseconds(120));

            string filePath = Path.Combine(_tempDir, "archive.zip");
            feed.ReportBrowserSnapshot(new DownloadsWatcherSnapshot(
                Array.Empty<BrowserDownloadEntry>(),
                new BrowserDownloadCompletion(filePath, "archive.zip", 1024, DateTime.UtcNow),
                1));

            feed.PauseCompletionExpiry();
            await Task.Delay(260);
            Assert.Equal(DownloadVisualState.Completed, feed.CurrentSnapshot.State);

            feed.ResumeCompletionExpiry();
            DateTime deadline = DateTime.UtcNow.AddSeconds(2);
            while (DateTime.UtcNow < deadline && feed.CurrentSnapshot.State != DownloadVisualState.Idle)
            {
                await Task.Delay(25);
            }

            Assert.Equal(DownloadVisualState.Idle, feed.CurrentSnapshot.State);
        }

        [Fact]
        public void UnifiedDownloadFeed_NewCompletionWhilePaused_DoesNotExpireUntilResumed()
        {
            DateTime now = new DateTime(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            using var feed = new UnifiedDownloadFeed(
                completionDisplayDuration: TimeSpan.FromSeconds(12),
                utcNowProvider: () => now);

            feed.PauseCompletionExpiry();

            string filePath = Path.Combine(_tempDir, "installer.exe");
            feed.ReportBrowserSnapshot(new DownloadsWatcherSnapshot(
                Array.Empty<BrowserDownloadEntry>(),
                new BrowserDownloadCompletion(filePath, "installer.exe", 8192, now),
                1));

            now = now.AddSeconds(30);
            feed.ExpireTransientCueNow();
            Assert.Equal(DownloadVisualState.Completed, feed.CurrentSnapshot.State);

            feed.ResumeCompletionExpiry();
            now = now.AddSeconds(11);
            feed.ExpireTransientCueNow();
            Assert.Equal(DownloadVisualState.Completed, feed.CurrentSnapshot.State);

            now = now.AddSeconds(2);
            feed.ExpireTransientCueNow();
            Assert.Equal(DownloadVisualState.Idle, feed.CurrentSnapshot.State);
        }

        [Fact]
        public void UnifiedDownloadFeed_DismissWhilePausedThenResume_StaysIdle()
        {
            DateTime now = new DateTime(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            using var feed = new UnifiedDownloadFeed(
                completionDisplayDuration: TimeSpan.FromSeconds(12),
                utcNowProvider: () => now);

            feed.ReportBrowserSnapshot(new DownloadsWatcherSnapshot(
                Array.Empty<BrowserDownloadEntry>(),
                new BrowserDownloadCompletion(Path.Combine(_tempDir, "doc.txt"), "doc.txt", 256, now),
                1));

            feed.PauseCompletionExpiry();
            feed.DismissCompletionCue();
            Assert.Equal(DownloadVisualState.Idle, feed.CurrentSnapshot.State);

            feed.ResumeCompletionExpiry();
            Assert.False(feed.IsCompletionExpiryPaused);
            Assert.Equal(DownloadVisualState.Idle, feed.CurrentSnapshot.State);
        }
    }
}
