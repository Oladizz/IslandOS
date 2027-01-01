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

            // IdleMaintenanceTimer_Tick has been removed completely (replaced by native event subscriptions)
            Assert.DoesNotContain("private void IdleMaintenanceTimer_Tick(", mainWindowCs);
            Assert.DoesNotContain("_idleMaintenanceTimer", mainWindowCs);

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

        // ====================================================================
        // 6. Captured Text Length Cap & Deterministic FNV-1a Image Path Tests
        // ====================================================================

        [Fact]
        public void TruncateCapturedText_EnforcesCapAndPreservesValidUnicodeSurrogatePairs()
        {
            Assert.Null(ClipboardCapturePolicy.TruncateCapturedText(null));
            Assert.Equal(string.Empty, ClipboardCapturePolicy.TruncateCapturedText(string.Empty));
            Assert.Equal(string.Empty, ClipboardCapturePolicy.TruncateCapturedText("abc", maxLength: 0));

            string shortText = "Hello IslandOS";
            Assert.Equal(shortText, ClipboardCapturePolicy.TruncateCapturedText(shortText));

            string oversized = new string('x', ClipboardCapturePolicy.MaxCapturedTextLength + 500);
            string capped = ClipboardCapturePolicy.TruncateCapturedText(oversized);
            Assert.Equal(ClipboardCapturePolicy.MaxCapturedTextLength, capped.Length);

            // Place a surrogate pair ("😀" = 2 UTF-16 code units) straddling the cut boundary at index 4..5 with maxLength = 5.
            string withEmojiAtBoundary = "abcd\U0001F600efg";
            string safeSplit = ClipboardCapturePolicy.TruncateCapturedText(withEmojiAtBoundary, maxLength: 5);
            Assert.Equal("abcd", safeSplit);
            Assert.False(char.IsHighSurrogate(safeSplit[^1]));

            // When maxLength = 6, the entire surrogate pair fits and is preserved intact.
            string intactPair = ClipboardCapturePolicy.TruncateCapturedText(withEmojiAtBoundary, maxLength: 6);
            Assert.Equal("abcd\U0001F600", intactPair);

            // Edge case: single-char limit on leading surrogate pair returns empty instead of lone high surrogate.
            Assert.Equal(string.Empty, ClipboardCapturePolicy.TruncateCapturedText("\U0001F600", maxLength: 1));
        }

        [Fact]
        public void ComputeExplorerImageDestPath_UsesDeterministicFnv1aHash()
        {
            string imagesDir = Path.Combine(Path.GetTempPath(), "IslandOS_Fnv1a_Test");
            string sourcePath = Path.Combine(Path.GetTempPath(), "Pictures", "shot.png");

            string dest1 = ClipboardCapturePolicy.ComputeExplorerImageDestPath(sourcePath, imagesDir);
            string dest2 = ClipboardCapturePolicy.ComputeExplorerImageDestPath(sourcePath, imagesDir);
            Assert.NotNull(dest1);
            Assert.Equal(dest1, dest2);

            string normalized = Path.GetFullPath(sourcePath)
                .Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
            if (OperatingSystem.IsWindows())
            {
                normalized = normalized.ToUpperInvariant();
            }

            uint expectedHash = ClipboardCapturePolicy.ComputeFnv1a32(normalized);
            Assert.Equal(Path.Combine(imagesDir, $"file_{expectedHash:X8}_shot.png"), dest1);

            // Known stable FNV-1a vector independent of per-process string.GetHashCode().
            Assert.Equal(2166136261u, ClipboardCapturePolicy.ComputeFnv1a32(string.Empty));
            Assert.Equal(ClipboardCapturePolicy.ComputeFnv1a32("abc"), ClipboardCapturePolicy.ComputeFnv1a32("abc"));
            Assert.NotEqual(ClipboardCapturePolicy.ComputeFnv1a32("abc"), ClipboardCapturePolicy.ComputeFnv1a32("abd"));
        }

        [Fact]
        public void MainWindow_WiresClipboardChipRecopyRoutingTopLineAndAsyncEncryptedSave()
        {
            string root = GetRepoRoot();
            string mainWindowCs = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "MainWindow.xaml.cs"));

            // UpsertClipboardItemOnUI triggers chip unconditionally (both new and recopied items).
            int upsertIdx = mainWindowCs.IndexOf("private void UpsertClipboardItemOnUI(", StringComparison.Ordinal);
            int captureIdx = mainWindowCs.IndexOf("private async Task CaptureCurrentClipboardAsync()", StringComparison.Ordinal);
            Assert.True(upsertIdx > 0 && captureIdx > upsertIdx);
            string upsertBody = mainWindowCs.Substring(upsertIdx, captureIdx - upsertIdx);
            Assert.Contains("TryShowClipboardConfirmationChip(incoming.IsImage);", upsertBody);
            Assert.DoesNotContain("if (isNewItem)", upsertBody);

            // SaveClipboardHistory schedules async encrypted writes via _jsonStore.
            int saveIdx = mainWindowCs.IndexOf("private void SaveClipboardHistory()", StringComparison.Ordinal);
            int deleteImgIdx = mainWindowCs.IndexOf("private void DeleteOrphanedClipboardImage(", StringComparison.Ordinal);
            Assert.True(saveIdx > 0 && deleteImgIdx > saveIdx);
            string saveBody = mainWindowCs.Substring(saveIdx, deleteImgIdx - saveIdx);
            Assert.Contains("_jsonStore.ScheduleSaveEncrypted(", saveBody);
            Assert.DoesNotContain("ClipboardSecurityHelper.SaveEncryptedJson(", saveBody);

            // CaptureCurrentClipboardAsync truncates captured text via ClipboardCapturePolicy.
            int nextMethodIdx = mainWindowCs.IndexOf("private void ClipboardListView_ItemClick(", captureIdx, StringComparison.Ordinal);
            Assert.True(nextMethodIdx > captureIdx);
            string captureBody = mainWindowCs.Substring(captureIdx, nextMethodIdx - captureIdx);
            Assert.Contains("ClipboardCapturePolicy.TruncateCapturedText(", captureBody);

            // CopyShelfItem_Click suppresses via _clipboardSequenceTracker and has no undeclared _lastClipboardSequenceNumber.
            Assert.DoesNotContain("_lastClipboardSequenceNumber", mainWindowCs);
        }
    }
}
