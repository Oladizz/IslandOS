using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using IslandOS.UI;
using Xunit;

namespace IslandOS.UI.Tests
{
    public sealed class ScreenshotCueMonitorTests
    {
        private sealed class FakeCueTimer : IEphemeralCueTimer
        {
            public event EventHandler Tick;
            public bool IsRunning { get; private set; }
            public TimeSpan LastInterval { get; private set; }

            public void Start(TimeSpan interval)
            {
                IsRunning = true;
                LastInterval = interval;
            }

            public void Stop()
            {
                IsRunning = false;
            }

            public void Fire()
            {
                IsRunning = false;
                Tick?.Invoke(this, EventArgs.Empty);
            }
        }

        private static string GetRepoRoot()
        {
            string dir = AppContext.BaseDirectory;
            for (int i = 0; i < 8; i++)
            {
                if (File.Exists(Path.Combine(dir, "IslandOS.UI", "MainWindow.xaml")))
                {
                    return dir;
                }
                dir = Path.GetDirectoryName(dir);
                if (string.IsNullOrEmpty(dir)) break;
            }
            throw new DirectoryNotFoundException("Could not locate repository root.");
        }

        [Fact]
        public void KnownFolderResolver_ExposesExactFolderIdScreenshotsGuid()
        {
            Assert.Equal(new Guid("B7BEDE81-DF94-4682-A7D8-57A52620B86F"), KnownFolderResolver.FOLDERID_Screenshots);
        }

        [Theory]
        [InlineData("ScreenClippingHost", null, true)]
        [InlineData("ScreenClippingHost.exe", null, true)]
        [InlineData("screenclippinghost", null, true)]
        [InlineData("SnippingTool", null, true)]
        [InlineData("SnippingTool.exe", null, true)]
        [InlineData("explorer", "Microsoft.ScreenSketch_8wekyb3d8bbwe", true)]
        [InlineData("notepad", null, false)]
        [InlineData("chrome", "Google.Chrome", false)]
        [InlineData("", null, false)]
        [InlineData(null, null, false)]
        public void Attribution_IdentifiesSnippingToolProcesses(string processName, string packageName, bool expected)
        {
            Assert.Equal(expected, ScreenshotCueAttribution.IsSnippingToolProcess(processName, packageName));
        }

        [Theory]
        [InlineData("Screenshot_01.png", true)]
        [InlineData("Screenshot_01.PNG", true)]
        [InlineData("capture.jpg", true)]
        [InlineData("capture.jpeg", true)]
        [InlineData("capture.tmp", false)]
        [InlineData("notes.txt", false)]
        [InlineData("desktop.ini", false)]
        [InlineData("", false)]
        public void Attribution_FiltersSupportedImageExtensions(string fileName, bool expected)
        {
            Assert.Equal(expected, ScreenshotCueAttribution.IsSupportedScreenshotExtension(fileName));
        }

        [Fact]
        public void Attribution_ComputesDownscaledThumbnailDimensionsWithoutFullResolutionBuffers()
        {
            var (w1080, h1080) = ScreenshotCueAttribution.ComputeThumbnailDimensions(1920, 1080);
            Assert.True(w1080 <= ScreenshotCueAttribution.DefaultMaxThumbnailWidth);
            Assert.True(h1080 <= ScreenshotCueAttribution.DefaultMaxThumbnailHeight);
            Assert.Equal(96u, w1080);
            Assert.Equal(54u, h1080);

            var (w4k, h4k) = ScreenshotCueAttribution.ComputeThumbnailDimensions(3840, 2160);
            Assert.Equal(96u, w4k);
            Assert.Equal(54u, h4k);

            var (wSmall, hSmall) = ScreenshotCueAttribution.ComputeThumbnailDimensions(40, 30);
            Assert.Equal(40u, wSmall);
            Assert.Equal(30u, hSmall);
        }

        [Fact]
        public void Deduplicator_UpgradesClipboardSnipWhenAutoSaveArrivesWithinWindow()
        {
            DateTime now = new DateTime(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            var dedup = new ScreenshotCueDeduplicator(TimeSpan.FromSeconds(3), () => now);

            Assert.Equal(
                ScreenshotCueDeduplicationOutcome.Present,
                dedup.Evaluate(ScreenshotCueSource.ClipboardSnip));

            now = now.AddMilliseconds(500);
            Assert.Equal(
                ScreenshotCueDeduplicationOutcome.UpgradeExistingFile,
                dedup.Evaluate(ScreenshotCueSource.FolderWatcher, @"C:\Users\Test\Pictures\Screenshots\snip.png"));

            // Duplicate watcher notification for the exact same file is suppressed.
            now = now.AddMilliseconds(100);
            Assert.Equal(
                ScreenshotCueDeduplicationOutcome.Suppress,
                dedup.Evaluate(ScreenshotCueSource.FolderWatcher, @"C:\Users\Test\Pictures\Screenshots\snip.png"));

            // A brand-new Win+PrintScreen file with a different path presents normally.
            now = now.AddMilliseconds(200);
            Assert.Equal(
                ScreenshotCueDeduplicationOutcome.Present,
                dedup.Evaluate(ScreenshotCueSource.FolderWatcher, @"C:\Users\Test\Pictures\Screenshots\shot2.png"));
        }

        [Fact]
        public void Deduplicator_SuppressesClipboardSnipIfFolderWatcherFiredFirst()
        {
            DateTime now = new DateTime(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            var dedup = new ScreenshotCueDeduplicator(TimeSpan.FromSeconds(3), () => now);

            Assert.Equal(
                ScreenshotCueDeduplicationOutcome.Present,
                dedup.Evaluate(ScreenshotCueSource.FolderWatcher, @"C:\Users\Test\Pictures\Screenshots\snip.png"));

            now = now.AddMilliseconds(300);
            Assert.Equal(
                ScreenshotCueDeduplicationOutcome.Suppress,
                dedup.Evaluate(ScreenshotCueSource.ClipboardSnip));

            // After window elapses, next clipboard snip presents again.
            now = now.AddSeconds(4);
            Assert.Equal(
                ScreenshotCueDeduplicationOutcome.Present,
                dedup.Evaluate(ScreenshotCueSource.ClipboardSnip));
        }

        [Fact]
        public void Deduplicator_AllowsRapidDistinctVoiceCaptures()
        {
            DateTime now = new DateTime(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            var dedup = new ScreenshotCueDeduplicator(TimeSpan.FromSeconds(3), () => now);

            Assert.Equal(
                ScreenshotCueDeduplicationOutcome.Present,
                dedup.Evaluate(ScreenshotCueSource.VoiceCapture, "/shots/a.png"));

            now = now.AddMilliseconds(200);
            Assert.Equal(
                ScreenshotCueDeduplicationOutcome.Present,
                dedup.Evaluate(ScreenshotCueSource.VoiceCapture, "/shots/b.png"));

            // Same file echoed by folder watcher is suppressed.
            Assert.Equal(
                ScreenshotCueDeduplicationOutcome.Suppress,
                dedup.Evaluate(ScreenshotCueSource.FolderWatcher, "/shots/b.png"));
        }

        [Fact]
        public void Monitor_GracefullyDisablesWhenFolderUnavailableOrThrows()
        {
            using var missingMonitor = new ScreenshotCueMonitor(
                screenshotsFolderProvider: () => Path.Combine(Path.GetTempPath(), $"missing_{Guid.NewGuid():N}"));
            Assert.False(missingMonitor.Start());
            Assert.False(missingMonitor.IsWatching);
            Assert.Null(missingMonitor.WatchedDirectory);

            using var throwingMonitor = new ScreenshotCueMonitor(
                screenshotsFolderProvider: () => throw new IOException("Drive disconnected"));
            Assert.False(throwingMonitor.Start());
            Assert.False(throwingMonitor.IsWatching);
        }

        [Fact]
        public async Task Monitor_DetectsNewScreenshotFilesAndIgnoresNonImages()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"islandos_watch_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            try
            {
                var detected = new List<string>();
                var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

                using var monitor = new ScreenshotCueMonitor(
                    screenshotsFolderProvider: () => tempDir,
                    debounceDelay: TimeSpan.FromMilliseconds(30),
                    retryInterval: TimeSpan.FromMilliseconds(25),
                    maxReadAttempts: 20);

                monitor.ScreenshotDetected += (_, e) =>
                {
                    lock (detected)
                    {
                        detected.Add(e.FilePath);
                    }
                    tcs.TrySetResult(e.FilePath);
                };

                Assert.True(monitor.Start());
                Assert.True(monitor.IsWatching);
                Assert.Equal(tempDir, monitor.WatchedDirectory);

                // Write non-image file (must be ignored)
                File.WriteAllText(Path.Combine(tempDir, "ignore.tmp"), "temp");

                // Write PNG file
                string pngPath = Path.Combine(tempDir, "Screenshot_01.png");
                File.WriteAllBytes(pngPath, new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });

                Task completed = await Task.WhenAny(tcs.Task, Task.Delay(3000));
                Assert.Same(tcs.Task, completed);
                Assert.Equal(pngPath, await tcs.Task);

                await Task.Delay(100);
                lock (detected)
                {
                    Assert.Single(detected);
                }

                monitor.Dispose();
                Assert.False(monitor.IsWatching);
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public async Task Monitor_WaitsForPartiallyWrittenFileUntilNonEmptyAndReadable()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"islandos_retry_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            try
            {
                var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var monitor = new ScreenshotCueMonitor(
                    screenshotsFolderProvider: () => tempDir,
                    debounceDelay: TimeSpan.FromMilliseconds(20),
                    retryInterval: TimeSpan.FromMilliseconds(30),
                    maxReadAttempts: 30);

                monitor.ScreenshotDetected += (_, e) => tcs.TrySetResult(e.FilePath);
                Assert.True(monitor.Start());

                string jpgPath = Path.Combine(tempDir, "Screenshot_02.jpg");
                // Create an empty file first to simulate Windows creating the file before flushing image bytes.
                using (var writer = new FileStream(jpgPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    await Task.Delay(100);
                    Assert.False(tcs.Task.IsCompleted);
                    writer.Write(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }, 0, 4);
                    writer.Flush();
                }

                Task completed = await Task.WhenAny(tcs.Task, Task.Delay(3000));
                Assert.Same(tcs.Task, completed);
                Assert.Equal(jpgPath, await tcs.Task);
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void EphemeralCueCoordinator_RespectsScreenshotCuePriorityAndHoverPause()
        {
            long clock = 1000;
            var timer = new FakeCueTimer();
            var coordinator = new EphemeralCueCoordinator(
                timer: timer,
                clockMs: () => clock,
                notificationStateProvider: () => UserNotificationState.AcceptsNotifications);

            // ScreenshotCue beats ClipboardChip
            coordinator.Submit(new EphemeralCueRequest(
                EphemeralCueKind.ClipboardChip, EphemeralCuePriority.ClipboardChip, "clipboard", 1500));
            Assert.Equal(EphemeralCueKind.ClipboardChip, coordinator.ActiveCueKind);

            coordinator.Submit(new EphemeralCueRequest(
                EphemeralCueKind.ScreenshotCue, EphemeralCuePriority.ScreenshotCue, "screenshot-cue", 4500));
            Assert.Equal(EphemeralCueKind.ScreenshotCue, coordinator.ActiveCueKind);

            // Hovering over ScreenshotCue pauses auto-dismiss so user can click Open / Reveal / Copy
            Assert.True(EphemeralCueCoordinator.IsInteractiveCueKind(EphemeralCueKind.ScreenshotCue));
            coordinator.SetPointerHovered(true);
            Assert.True(coordinator.IsTimerPaused);
            Assert.False(timer.IsRunning);

            coordinator.SetPointerHovered(false);
            Assert.False(coordinator.IsTimerPaused);
            Assert.True(timer.IsRunning);

            // Higher-priority HUD (OsdHud) preempts ScreenshotCue
            coordinator.Submit(new EphemeralCueRequest(
                EphemeralCueKind.OsdHud, EphemeralCuePriority.OsdHud, "osd:Volume", 2100, IsPassive: false, RequeueOnPreempt: false));
            Assert.Equal(EphemeralCueKind.OsdHud, coordinator.ActiveCueKind);

            // CollapsedLayerResolver maps ScreenshotCue and preserves Recording / VoiceListening precedence
            var shotLayer = CollapsedLayerResolver.Resolve(
                isRecordingActive: false,
                isVoiceListeningActive: false,
                activeCueKind: EphemeralCueKind.ScreenshotCue,
                isCollapsedTopLineActive: false,
                isMediaActive: true,
                hasAnyVisibleStatusBadges: true);
            Assert.Equal(CollapsedLayerKind.ScreenshotCue, shotLayer.Layer);
            Assert.True(shotLayer.IsTransientCue);

            var recordingLayer = CollapsedLayerResolver.Resolve(
                isRecordingActive: true,
                isVoiceListeningActive: false,
                activeCueKind: EphemeralCueKind.ScreenshotCue,
                isCollapsedTopLineActive: false,
                isMediaActive: false,
                hasAnyVisibleStatusBadges: false);
            Assert.Equal(CollapsedLayerKind.Recording, recordingLayer.Layer);
        }

        [Fact]
        public void MainWindowAndScreenshotService_WireCollapsedScreenshotPillAndSuppression()
        {
            string root = GetRepoRoot();

            // 1. MainWindow.xaml contains CollapsedScreenshotCue with thumbnail and Open/Reveal/Copy buttons.
            string xamlPath = Path.Combine(root, "IslandOS.UI", "MainWindow.xaml");
            XDocument doc = XDocument.Load(xamlPath);
            XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
            bool HasNamedElement(string name)
            {
                foreach (var el in doc.Descendants())
                {
                    if (string.Equals(el.Attribute(x + "Name")?.Value, name, StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
                return false;
            }

            Assert.True(HasNamedElement("CollapsedScreenshotCue"));
            Assert.True(HasNamedElement("ScreenshotCueThumbnail"));
            Assert.True(HasNamedElement("ScreenshotCueOpenBtn"));
            Assert.True(HasNamedElement("ScreenshotCueRevealBtn"));
            Assert.True(HasNamedElement("ScreenshotCueCopyBtn"));

            // 2. TakeScreenshot suppresses clipboard self-capture and passes DispatcherQueue.
            string mainWindowCs = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "MainWindow.xaml.cs"));
            int takeShotIdx = mainWindowCs.IndexOf("case VoiceIntentKind.TakeScreenshot:", StringComparison.Ordinal);
            int pickColorIdx = mainWindowCs.IndexOf("case VoiceIntentKind.PickColor:", takeShotIdx, StringComparison.Ordinal);
            Assert.True(takeShotIdx > 0 && pickColorIdx > takeShotIdx);
            string takeShotBody = mainWindowCs.Substring(takeShotIdx, pickColorIdx - takeShotIdx);
            Assert.Contains("_isSettingClipboardInternally = true;", takeShotBody);
            Assert.Contains("_clipboardSequenceTracker.MarkSuppressed(GetClipboardSequenceNumber());", takeShotBody);
            Assert.Contains("_isSettingClipboardInternally = false;", takeShotBody);
            Assert.Contains("ShowScreenshotCueFromFileAsync(shot.FilePath, ScreenshotCueSource.VoiceCapture)", takeShotBody);

            // 3. ScreenshotService uses CreateUniqueScreenshotFile and marshals SetExcludeFromCapture on DispatcherQueue.
            string screenshotServiceCs = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "ScreenshotService.cs"));
            Assert.Contains("ScreenshotPathHelper.CreateUniqueScreenshotFile(", screenshotServiceCs);
            Assert.Contains("DispatcherQueue", screenshotServiceCs);
            Assert.Contains("MarshalCaptureExclusionOnUiThreadAsync(", screenshotServiceCs);
        }
    }
}
