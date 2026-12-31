using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using IslandOS.UI;
using Xunit;

namespace IslandOS.Tests
{
    public sealed class SmartClipboardTests
    {
        private sealed class FakeClipboardEntry
        {
            public string Id { get; init; }
            public bool IsPinned { get; init; }
            public string ImagePath { get; init; }
        }

        private static string GetRepoRoot()
        {
            string dir = AppContext.BaseDirectory;
            while (!string.IsNullOrEmpty(dir))
            {
                if (Directory.Exists(Path.Combine(dir, "IslandOS.UI")))
                {
                    return dir;
                }
                dir = Directory.GetParent(dir)?.FullName;
            }
            throw new DirectoryNotFoundException("Could not locate repository root containing IslandOS.UI.");
        }

        // ====================================================================
        // 1. Sequence-Number Self-Capture Suppression Tests
        // ====================================================================

        [Fact]
        public void SequenceTracker_SuppressesSelfWriteAcrossDuplicateNotifications_AndCapturesNextExternalCopy()
        {
            var tracker = new ClipboardSequenceTracker();
            tracker.MarkObserved(100);

            // IslandOS writes clicked item to clipboard -> sequence becomes 101
            tracker.MarkSuppressed(101);
            Assert.True(tracker.IsSuppressed(101));

            // Both WM_CLIPBOARDUPDATE and WinRT Clipboard.ContentChanged fire for seq 101
            Assert.True(tracker.ShouldSkipCapture(101));
            Assert.True(tracker.ShouldSkipCapture(101));
            Assert.True(tracker.IsSuppressed(101));

            // External app copies new text -> sequence becomes 102
            Assert.False(tracker.IsSuppressed(102));
            Assert.False(tracker.ShouldSkipCapture(102));
            Assert.Null(tracker.SuppressedSequence);
            Assert.Equal(102u, tracker.LastObservedSequence);

            // Duplicate notification for seq 102 is skipped
            Assert.True(tracker.ShouldSkipCapture(102));
        }

        [Fact]
        public void SequenceTracker_CapturesRapidConsecutiveExternalCopiesInOrder()
        {
            var tracker = new ClipboardSequenceTracker();
            tracker.MarkObserved(50);

            Assert.False(tracker.ShouldSkipCapture(51));
            Assert.False(tracker.ShouldSkipCapture(52));
            Assert.False(tracker.ShouldSkipCapture(53));
            Assert.Equal(53u, tracker.LastObservedSequence);
        }

        [Fact]
        public void SequenceTracker_ZeroSequence_NeverSuppressesOrSkips()
        {
            var tracker = new ClipboardSequenceTracker();
            tracker.MarkSuppressed(0);
            Assert.Null(tracker.SuppressedSequence);
            Assert.False(tracker.IsSuppressed(0));
            Assert.False(tracker.ShouldSkipCapture(0));
        }

        // ====================================================================
        // 2. Separate Pinned and Unpinned Eviction Cap Tests
        // ====================================================================

        [Fact]
        public void EvictExcessUnpinned_With25PinnedItems_PreservesNewUnpinnedCopy()
        {
            var items = new List<FakeClipboardEntry>();
            for (int i = 0; i < 25; i++)
            {
                items.Add(new FakeClipboardEntry { Id = $"pin-{i}", IsPinned = true });
            }

            // Insert 26th overall item (1st unpinned item) after pinned items
            items.Insert(25, new FakeClipboardEntry { Id = "unpinned-new", IsPinned = false });

            var evicted = ClipboardCapturePolicy.EvictExcessUnpinned(
                items,
                x => x.IsPinned,
                ClipboardCapturePolicy.MaxUnpinnedItems);

            Assert.Empty(evicted);
            Assert.Equal(26, items.Count);
            Assert.Equal(25, items.Count(x => x.IsPinned));
            Assert.Contains(items, x => x.Id == "unpinned-new");
        }

        [Fact]
        public void EvictExcessUnpinned_With25PinnedAnd26Unpinned_EvictsOnlyOldestUnpinned()
        {
            var items = new List<FakeClipboardEntry>();
            for (int i = 0; i < 25; i++)
            {
                items.Add(new FakeClipboardEntry { Id = $"pin-{i}", IsPinned = true });
            }

            // Unpinned items ordered newest-first (index 25 = newest, index 50 = oldest)
            for (int i = 0; i < 26; i++)
            {
                items.Add(new FakeClipboardEntry { Id = $"unpinned-{i}", IsPinned = false });
            }

            var evicted = ClipboardCapturePolicy.EvictExcessUnpinned(
                items,
                x => x.IsPinned,
                ClipboardCapturePolicy.MaxUnpinnedItems);

            Assert.Single(evicted);
            Assert.Equal("unpinned-25", evicted[0].Id);
            Assert.Equal(50, items.Count);
            Assert.Equal(25, items.Count(x => x.IsPinned));
            Assert.Equal(25, items.Count(x => !x.IsPinned));
            Assert.Contains(items, x => x.Id == "unpinned-0");
            Assert.DoesNotContain(items, x => x.Id == "unpinned-25");
        }

        [Fact]
        public void EvictExcessUnpinned_WithZeroPinnedAnd26Unpinned_CapsAt25()
        {
            var items = new List<FakeClipboardEntry>();
            for (int i = 0; i < 26; i++)
            {
                items.Add(new FakeClipboardEntry { Id = $"unpinned-{i}", IsPinned = false });
            }

            var evicted = ClipboardCapturePolicy.EvictExcessUnpinned(
                items,
                x => x.IsPinned,
                ClipboardCapturePolicy.MaxUnpinnedItems);

            Assert.Single(evicted);
            Assert.Equal("unpinned-25", evicted[0].Id);
            Assert.Equal(25, items.Count);
        }

        // ====================================================================
        // 3. Tracked Image Path Deduplication Tests
        // ====================================================================

        [Fact]
        public void TryMatchTrackedImagePath_MatchesDirectAndDerivedExplorerPaths()
        {
            string imagesDir = Path.Combine(Path.GetTempPath(), "IslandOS_ClipDedup_" + Guid.NewGuid().ToString("N"));
            string explorerSource = Path.Combine(Path.GetTempPath(), "Pictures", "diagram.png");
            string cachedExplorerPath = ClipboardCapturePolicy.ComputeExplorerImageDestPath(explorerSource, imagesDir);
            var trackedPaths = new[] { cachedExplorerPath };

            // Direct match (e.g., IslandOS wrote cachedExplorerPath to StorageItems)
            Assert.True(ClipboardCapturePolicy.TryMatchTrackedImagePath(
                new[] { cachedExplorerPath },
                imagesDir,
                trackedPaths,
                out string directMatch));
            Assert.Equal(cachedExplorerPath, directMatch);

            // Derived Explorer source path match (e.g., re-copying the same file from Explorer)
            Assert.True(ClipboardCapturePolicy.TryMatchTrackedImagePath(
                new[] { explorerSource },
                imagesDir,
                trackedPaths,
                out string derivedMatch));
            Assert.Equal(cachedExplorerPath, derivedMatch);

            // Different untracked file does not match
            string otherFile = Path.Combine(Path.GetTempPath(), "Pictures", "other.png");
            Assert.False(ClipboardCapturePolicy.TryMatchTrackedImagePath(
                new[] { otherFile },
                imagesDir,
                trackedPaths,
                out string noMatch));
            Assert.Null(noMatch);
        }

        [Fact]
        public void IsTrackedImagePath_DetectsExistingClipHashPath()
        {
            string imagesDir = Path.Combine(Path.GetTempPath(), "IslandOS_ClipHash_" + Guid.NewGuid().ToString("N"));
            string clipPath = Path.Combine(imagesDir, "clip_0123456789ABCDEF.png");
            string otherPath = Path.Combine(imagesDir, "clip_FEDCBA9876543210.png");

            Assert.True(ClipboardCapturePolicy.IsTrackedImagePath(clipPath, new[] { clipPath }));
            Assert.False(ClipboardCapturePolicy.IsTrackedImagePath(otherPath, new[] { clipPath }));
        }

        // ====================================================================
        // 4. Click-to-Paste Focus Verification Tests
        // ====================================================================

        [Fact]
        public void ShouldInjectPaste_RequiresRestoredValidExternalForegroundWindow()
        {
            var islandHwnd = new IntPtr(0x2002);
            var externalHwnd = new IntPtr(0x1001);

            Assert.True(ClipboardCapturePolicy.ShouldInjectPaste(
                focusRestored: true,
                currentForegroundHwnd: externalHwnd,
                islandHwnd: islandHwnd));

            // Focus restoration failed (e.g. previous window closed)
            Assert.False(ClipboardCapturePolicy.ShouldInjectPaste(
                focusRestored: false,
                currentForegroundHwnd: externalHwnd,
                islandHwnd: islandHwnd));

            // Foreground focus remained on IslandOS
            Assert.False(ClipboardCapturePolicy.ShouldInjectPaste(
                focusRestored: true,
                currentForegroundHwnd: islandHwnd,
                islandHwnd: islandHwnd));

            // No foreground window
            Assert.False(ClipboardCapturePolicy.ShouldInjectPaste(
                focusRestored: true,
                currentForegroundHwnd: IntPtr.Zero,
                islandHwnd: islandHwnd));
        }

        [Fact]
        public void TryRestorePreviousForegroundWindow_ReturnsTrueWhenExternalWindowRemainsForegroundInNoActivateMode()
        {
            var externalHwnd = new IntPtr(0x1001);
            var islandHwnd = new IntPtr(0x2002);

            var coordinator = new IslandFocusCoordinator(
                getForegroundWindow: () => externalHwnd,
                isWindow: hwnd => hwnd == externalHwnd,
                setForegroundWindow: _ => false);

            coordinator.BeginExpansion(IslandActivationSource.PointerClick, islandHwnd);
            Assert.True(coordinator.TryRestorePreviousForegroundWindow(islandHwnd, restorePreviousFocus: true));
        }

        [Fact]
        public void TryRestorePreviousForegroundWindow_ReturnsFalseWhenSetForegroundFailsAndIslandRemainsForeground()
        {
            var externalHwnd = new IntPtr(0x1001);
            var islandHwnd = new IntPtr(0x2002);
            IntPtr currentForeground = externalHwnd;

            var coordinator = new IslandFocusCoordinator(
                getForegroundWindow: () => currentForeground,
                isWindow: hwnd => hwnd == externalHwnd,
                setForegroundWindow: _ => false);

            coordinator.BeginExpansion(IslandActivationSource.KeyboardHotkey, islandHwnd);
            currentForeground = islandHwnd;

            Assert.False(coordinator.TryRestorePreviousForegroundWindow(islandHwnd, restorePreviousFocus: true));
        }

        // ====================================================================
        // 5. MainWindow Source-Level Wiring & No-Polling Regression Tests
        // ====================================================================

        [Fact]
        public void MainWindow_UsesNativeClipboardFormatListener_AndHasNoClipboardPollingInIdleMaintenance()
        {
            string root = GetRepoRoot();
            string mainWindowCs = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "MainWindow.xaml.cs"));

            // Native Win32 clipboard format listener wired in setup and teardown
            Assert.Contains("AddClipboardFormatListener", mainWindowCs);
            Assert.Contains("RemoveClipboardFormatListener", mainWindowCs);
            Assert.Contains("WM_CLIPBOARDUPDATE", mainWindowCs);
            Assert.Contains("RegisterClipboardFormatListener();", mainWindowCs);
            Assert.Contains("UnregisterClipboardFormatListener();", mainWindowCs);

            // IdleMaintenanceTimer_Tick must NOT poll clipboard sequence numbers
            int tickIdx = mainWindowCs.IndexOf("private void IdleMaintenanceTimer_Tick(", StringComparison.Ordinal);
            int crashIdx = mainWindowCs.IndexOf("internal void RunBestEffortCrashCleanup()", StringComparison.Ordinal);
            Assert.True(tickIdx > 0 && crashIdx > tickIdx, "Expected IdleMaintenanceTimer_Tick method body.");
            string idleMaintenanceBody = mainWindowCs.Substring(tickIdx, crashIdx - tickIdx);
            Assert.DoesNotContain("GetClipboardSequenceNumber", idleMaintenanceBody);
            Assert.DoesNotContain("CaptureCurrentClipboardAsync", idleMaintenanceBody);

            // Password-manager exclusion check stays active in CaptureCurrentClipboardAsync
            int captureIdx = mainWindowCs.IndexOf("private async Task CaptureCurrentClipboardAsync()", StringComparison.Ordinal);
            Assert.True(captureIdx > 0, "Expected CaptureCurrentClipboardAsync.");
            string captureSnippet = mainWindowCs.Substring(captureIdx, Math.Min(2000, mainWindowCs.Length - captureIdx));
            Assert.Contains("ShouldExcludeClipboardContentAsync", captureSnippet);
            Assert.Contains("_clipboardSequenceTracker.IsSuppressed", captureSnippet);

            // ClipboardListView_ItemClick collapses with focus restore and injects Ctrl+V via SendInput
            int clickIdx = mainWindowCs.IndexOf("private void ClipboardListView_ItemClick(", StringComparison.Ordinal);
            int dragIdx = mainWindowCs.IndexOf("private void ClipboardItem_DragStarting(", StringComparison.Ordinal);
            Assert.True(clickIdx > 0 && dragIdx > clickIdx, "Expected ClipboardListView_ItemClick method body.");
            string clickSnippet = mainWindowCs.Substring(clickIdx, dragIdx - clickIdx);
            Assert.Contains("_clipboardSequenceTracker.MarkSuppressed", clickSnippet);
            Assert.Contains("CollapseIsland(restorePreviousFocus: true)", clickSnippet);
            Assert.Contains("ClipboardCapturePolicy.ShouldInjectPaste", clickSnippet);
            Assert.Contains("TrySendCtrlVPaste()", clickSnippet);
        }
    }
}
