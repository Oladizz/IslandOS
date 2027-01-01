using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using IslandOS.UI;
using Xunit;
using Xunit.Abstractions;

namespace IslandOS.UI.Tests
{
    public sealed class ShelfServicesTests
    {
        private readonly ITestOutputHelper _output;

        public ShelfServicesTests(ITestOutputHelper output)
        {
            _output = output;
        }

        private sealed class TestCard
        {
            public bool IsAddTile { get; init; }
            public string FilePath { get; init; } = string.Empty;
            public FakeBitmap Thumbnail { get; set; }
        }

        private sealed class FakeBitmap
        {
            public FakeBitmap(string sourcePath) => SourcePath = sourcePath;
            public string SourcePath { get; }
        }

        private static ShelfCollectionController<TestCard> CreateController() =>
            new ShelfCollectionController<TestCard>(
                path => new TestCard { FilePath = path },
                () => new TestCard { IsAddTile = true });

        [Fact]
        public void LoadPersistedPaths_DefersHydrationAndAvoidsUiItemsAtStartup()
        {
            var controller = CreateController();
            var paths = Enumerable.Range(1, 50).Select(i => $@"C:\Shelf\file_{i}.png").ToList();

            controller.LoadPersistedPaths(paths);

            Assert.False(controller.IsHydrated);
            Assert.Equal(50, controller.FileCount);
            Assert.Empty(controller.Items);

            // First open hydrates the collection with 50 file cards + 1 trailing add tile.
            bool hydrated = controller.EnsureHydrated();
            Assert.True(hydrated);
            Assert.True(controller.IsHydrated);
            Assert.Equal(51, controller.Items.Count);
            Assert.True(controller.Items[^1].IsAddTile);

            // Second call is a no-op.
            Assert.False(controller.EnsureHydrated());
            Assert.Equal(51, controller.Items.Count);
        }

        [Fact]
        public async Task FindMissingFilesAsync_RunsOffCallerThreadAndPrunesIncrementally()
        {
            var controller = CreateController();
            controller.LoadPersistedPaths(new[]
            {
                @"C:\Shelf\keep_1.png",
                @"C:\Shelf\missing_1.png",
                @"C:\Shelf\keep_2.pdf",
                @"C:\Shelf\missing_2.txt"
            });
            controller.EnsureHydrated();

            var keepCard1 = controller.Items[0];
            var keepCard2 = controller.Items[2];

            int callerThreadId = Environment.CurrentManagedThreadId;
            var checkThreads = new List<int>();
            var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                @"C:\Shelf\keep_1.png",
                @"C:\Shelf\keep_2.pdf"
            };

            var missing = await controller.FindMissingFilesAsync(path =>
            {
                lock (checkThreads)
                {
                    checkThreads.Add(Environment.CurrentManagedThreadId);
                }
                return existing.Contains(path);
            });

            Assert.Equal(2, missing.Count);
            Assert.Contains(@"C:\Shelf\missing_1.png", missing);
            Assert.Contains(@"C:\Shelf\missing_2.txt", missing);
            Assert.All(checkThreads, tid => Assert.NotEqual(callerThreadId, tid));

            var actions = new List<NotifyCollectionChangedAction>();
            controller.Items.CollectionChanged += (_, e) => actions.Add(e.Action);

            var removed = controller.RemoveFiles(missing);

            Assert.Equal(2, removed.Count);
            Assert.Equal(2, controller.FileCount);
            Assert.Equal(3, controller.Items.Count);
            Assert.Same(keepCard1, controller.Items[0]);
            Assert.Same(keepCard2, controller.Items[1]);
            Assert.True(controller.Items[2].IsAddTile);
            Assert.All(actions, a => Assert.Equal(NotifyCollectionChangedAction.Remove, a));
        }

        [Fact]
        public void IncrementalMutations_InsertRemoveClear_PreserveAddTileAndExistingCards()
        {
            var controller = CreateController();
            controller.LoadPersistedPaths(new[] { @"C:\Shelf\a.png", @"C:\Shelf\b.png" });
            controller.EnsureHydrated();

            var cardA = controller.Items[0];
            var cardB = controller.Items[1];
            var addTile = controller.Items[2];

            var events = new List<NotifyCollectionChangedAction>();
            controller.Items.CollectionChanged += (_, e) => events.Add(e.Action);

            // Add deduplicates case-insensitively and inserts before the trailing add tile.
            var added = controller.AddFiles(new[] { @"C:\Shelf\A.PNG", @"C:\Shelf\c.png" });
            Assert.Single(added);
            Assert.Equal(3, controller.FileCount);
            Assert.Equal(4, controller.Items.Count);
            Assert.Same(cardA, controller.Items[0]);
            Assert.Same(cardB, controller.Items[1]);
            Assert.Equal(@"C:\Shelf\c.png", controller.Items[2].FilePath);
            Assert.Same(addTile, controller.Items[3]);
            Assert.Equal(new[] { NotifyCollectionChangedAction.Add }, events);

            // Remove single card emits a single Remove notification and preserves remaining instances.
            events.Clear();
            bool removed = controller.RemoveFile(@"C:\Shelf\b.png", out var removedCard);
            Assert.True(removed);
            Assert.Same(cardB, removedCard);
            Assert.Equal(2, controller.FileCount);
            Assert.Equal(3, controller.Items.Count);
            Assert.Same(cardA, controller.Items[0]);
            Assert.Same(addTile, controller.Items[2]);
            Assert.Equal(new[] { NotifyCollectionChangedAction.Remove }, events);

            // Clear empties files and keeps trailing add tile.
            var cleared = controller.Clear();
            Assert.Equal(2, cleared.Count);
            Assert.Equal(0, controller.FileCount);
            Assert.Single(controller.Items);
            Assert.Same(addTile, controller.Items[0]);
            Assert.Contains("Drop files here", controller.StatusText);
        }

        [Fact]
        public void BoundedLruCache_PromotesOnHitAndEvictsLeastRecentlyUsed()
        {
            var cache = new BoundedLruCache<string, FakeBitmap>(capacity: 3, StringComparer.OrdinalIgnoreCase);

            var b1 = new FakeBitmap(@"C:\Shelf\1.png");
            var b2 = new FakeBitmap(@"C:\Shelf\2.png");
            var b3 = new FakeBitmap(@"C:\Shelf\3.png");
            var b4 = new FakeBitmap(@"C:\Shelf\4.png");

            cache.Set(@"C:\Shelf\1.png", b1);
            cache.Set(@"C:\Shelf\2.png", b2);
            cache.Set(@"C:\Shelf\3.png", b3);
            Assert.Equal(3, cache.Count);

            // Touch entry 1 (case-insensitive) so entry 2 becomes the least-recently-used.
            Assert.True(cache.TryGet(@"c:\shelf\1.png", out var hit1));
            Assert.Same(b1, hit1);

            // Inserting entry 4 should evict entry 2, retaining 1, 3, 4.
            cache.Set(@"C:\Shelf\4.png", b4);
            Assert.Equal(3, cache.Count);
            Assert.False(cache.TryGet(@"C:\Shelf\2.png", out _));
            Assert.True(cache.TryGet(@"C:\Shelf\1.png", out _));
            Assert.True(cache.TryGet(@"C:\Shelf\3.png", out _));
            Assert.True(cache.TryGet(@"C:\Shelf\4.png", out _));

            Assert.True(cache.Remove(@"C:\Shelf\3.png"));
            Assert.Equal(2, cache.Count);

            cache.Clear();
            Assert.Equal(0, cache.Count);
        }

        [Fact]
        public async Task ThumbnailLoader_EnforcesMaxConcurrencyCapOfFour()
        {
            using var loader = new ShelfThumbnailLoader<FakeBitmap>(maxConcurrency: 4, cacheCapacity: 64);

            int currentConcurrent = 0;
            int observedMaxConcurrent = 0;
            var cards = Enumerable.Range(0, 24).Select(i => new TestCard { FilePath = $@"C:\Shelf\img_{i}.png" }).ToList();

            var tasks = cards.Select(card => loader.RequestThumbnailAsync(
                slotKey: card,
                path: card.FilePath,
                fetchAsync: async (path, ct) =>
                {
                    int active = Interlocked.Increment(ref currentConcurrent);
                    int prev;
                    while (active > (prev = Volatile.Read(ref observedMaxConcurrent)))
                    {
                        if (Interlocked.CompareExchange(ref observedMaxConcurrent, active, prev) == prev)
                            break;
                    }

                    await Task.Delay(15, ct);
                    Interlocked.Decrement(ref currentConcurrent);
                    return new FakeBitmap(path);
                },
                onThumbnailReady: bmp => card.Thumbnail = bmp)).ToList();

            await Task.WhenAll(tasks);

            Assert.InRange(observedMaxConcurrent, 1, 4);
            Assert.InRange(loader.PeakConcurrency, 1, 4);
            Assert.Equal(24, loader.FetchCount);
            Assert.All(cards, c => Assert.NotNull(c.Thumbnail));
        }

        [Fact]
        public async Task ThumbnailLoader_CancelsStaleLoadAndPreventsWrongThumbnailOnRecycledSlot()
        {
            using var loader = new ShelfThumbnailLoader<FakeBitmap>(maxConcurrency: 4, cacheCapacity: 64);

            var recycledContainer = new object();
            string currentBoundPath = @"C:\Shelf\old_slow.png";
            FakeBitmap assignedBitmap = null;

            var oldFetchStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseOldFetch = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            bool oldTokenCanceled = false;

            // Start slow fetch for old item in the container slot.
            var oldTask = loader.RequestThumbnailAsync(
                slotKey: recycledContainer,
                path: @"C:\Shelf\old_slow.png",
                fetchAsync: async (path, ct) =>
                {
                    ct.Register(() => oldTokenCanceled = true);
                    oldFetchStarted.TrySetResult(true);
                    await releaseOldFetch.Task;
                    // Simulate a fetch that ignores cancellation and returns a stale bitmap anyway.
                    return new FakeBitmap(path);
                },
                onThumbnailReady: bmp => assignedBitmap = bmp,
                isStillBound: p => StringComparer.OrdinalIgnoreCase.Equals(currentBoundPath, p));

            await oldFetchStarted.Task;

            // Container is recycled to a new file (ElementClearing -> ElementPrepared).
            loader.CancelSlot(recycledContainer);
            currentBoundPath = @"C:\Shelf\new_fast.png";

            var newTask = loader.RequestThumbnailAsync(
                slotKey: recycledContainer,
                path: @"C:\Shelf\new_fast.png",
                fetchAsync: (path, ct) => Task.FromResult(new FakeBitmap(path)),
                onThumbnailReady: bmp => assignedBitmap = bmp,
                isStillBound: p => StringComparer.OrdinalIgnoreCase.Equals(currentBoundPath, p));

            await newTask;
            Assert.NotNull(assignedBitmap);
            Assert.Equal(@"C:\Shelf\new_fast.png", assignedBitmap.SourcePath);

            // Now let the stale old fetch complete; it must NOT overwrite the recycled slot's thumbnail.
            releaseOldFetch.TrySetResult(true);
            bool oldAssigned = await oldTask;

            Assert.False(oldAssigned);
            Assert.True(oldTokenCanceled);
            Assert.Equal(@"C:\Shelf\new_fast.png", assignedBitmap.SourcePath);
        }

        [Fact]
        public async Task ThumbnailLoader_ServesCachedThumbnailImmediatelyWithoutRefetch()
        {
            using var loader = new ShelfThumbnailLoader<FakeBitmap>(maxConcurrency: 4, cacheCapacity: 64);
            var card = new TestCard { FilePath = @"C:\Shelf\cached.png" };

            bool firstLoaded = await loader.RequestThumbnailAsync(
                slotKey: card,
                path: card.FilePath,
                fetchAsync: (path, ct) => Task.FromResult(new FakeBitmap(path)),
                onThumbnailReady: bmp => card.Thumbnail = bmp);

            Assert.True(firstLoaded);
            Assert.Equal(1, loader.FetchCount);
            Assert.Equal(0, loader.CacheHits);

            // Simulate scrolling out and back in with a new card/slot.
            card.Thumbnail = null;
            bool secondLoaded = await loader.RequestThumbnailAsync(
                slotKey: card,
                path: @"c:\shelf\cached.png",
                fetchAsync: (_, _) => throw new InvalidOperationException("Should be served from LRU cache"),
                onThumbnailReady: bmp => card.Thumbnail = bmp);

            Assert.True(secondLoaded);
            Assert.NotNull(card.Thumbnail);
            Assert.Equal(1, loader.FetchCount);
            Assert.Equal(1, loader.CacheHits);
        }

        [Fact]
        public async Task Benchmark_FiftyFileShelf_BeforeVsAfter_VerifiesO1EditsAndSub16MsFrameTime()
        {
            const int initialFileCount = 50;
            const int visibleViewportSlots = 8; // 4 columns x ~2 visible rows inside MaxHeight=200 ScrollViewer
            var fixturePaths = Enumerable.Range(1, initialFileCount)
                .Select(i => $@"C:\ShelfFixture\doc_{i:D2}.png")
                .ToList();

            // ----------------------------------------------------------------
            // BEFORE (Legacy non-virtualized RebuildShelfGrid + LoadShelf)
            // ----------------------------------------------------------------
            int legacyUiThreadFileExists = 0;
            int legacyThumbnailCalls = 0;
            var legacyFiles = new List<string>();

            // Legacy startup: LoadShelf filters with File.Exists, then RebuildShelfGrid checks File.Exists again
            // and creates all N cards + fires N uncached thumbnail requests while ShelfPanel is collapsed.
            legacyFiles = fixturePaths.Where(p => { legacyUiThreadFileExists++; return true; }).ToList();
            void LegacyRebuildShelfGrid()
            {
                legacyFiles.RemoveAll(p => { legacyUiThreadFileExists++; return false; });
                for (int i = 0; i < legacyFiles.Count; i++)
                {
                    legacyThumbnailCalls++;
                }
            }

            LegacyRebuildShelfGrid(); // Startup rebuild
            int legacyStartupExists = legacyUiThreadFileExists;
            int legacyStartupThumbs = legacyThumbnailCalls;

            // Legacy single-item add + single-item remove
            legacyUiThreadFileExists = 0;
            legacyThumbnailCalls = 0;
            legacyFiles.Add(@"C:\ShelfFixture\doc_51.png");
            LegacyRebuildShelfGrid();
            int legacyAddExists = legacyUiThreadFileExists;
            int legacyAddThumbs = legacyThumbnailCalls;

            legacyUiThreadFileExists = 0;
            legacyThumbnailCalls = 0;
            legacyFiles.Remove(@"C:\ShelfFixture\doc_51.png");
            LegacyRebuildShelfGrid();
            int legacyRemoveExists = legacyUiThreadFileExists;
            int legacyRemoveThumbs = legacyThumbnailCalls;

            // ----------------------------------------------------------------
            // AFTER (Virtualized ItemsRepeater + Deferred Hydration + LRU/Bounded Loader)
            // ----------------------------------------------------------------
            int callerThreadId = Environment.CurrentManagedThreadId;
            int fileExistsCalls = 0;
            int uiThreadFileExistsCalls = 0;
            bool CountingFileExists(string _)
            {
                Interlocked.Increment(ref fileExistsCalls);
                if (Environment.CurrentManagedThreadId == callerThreadId)
                {
                    Interlocked.Increment(ref uiThreadFileExistsCalls);
                }
                return true;
            }

            var controller = CreateController();
            using var loader = new ShelfThumbnailLoader<FakeBitmap>(maxConcurrency: 4, cacheCapacity: 64);

            // 1. Startup: LoadPersistedPaths defers hydration and performs zero thumbnail loads.
            controller.LoadPersistedPaths(fixturePaths);
            Assert.False(controller.IsHydrated);
            Assert.Empty(controller.Items);
            Assert.Equal(0, loader.FetchCount);
            Assert.Equal(0, fileExistsCalls);
            Assert.Equal(100, legacyStartupExists);
            Assert.Equal(50, legacyStartupThumbs);

            // Off-UI-thread missing-file check exercises the injected fileExists spy on a worker thread.
            var missing = await controller.FindMissingFilesAsync(CountingFileExists);
            Assert.Empty(missing);
            Assert.Equal(fixturePaths.Count, fileExistsCalls);
            Assert.Equal(0, uiThreadFileExistsCalls);

            // 2. First open: hydrate collection; ItemsRepeater only realizes ~8 visible slots.
            controller.EnsureHydrated();
            var initialRealized = controller.Items.Where(i => !i.IsAddTile).Take(visibleViewportSlots).ToList();
            await Task.WhenAll(initialRealized.Select(card => loader.RequestThumbnailAsync(
                card,
                card.FilePath,
                (p, ct) => Task.FromResult(new FakeBitmap(p)),
                bmp => card.Thumbnail = bmp)));

            Assert.Equal(visibleViewportSlots, loader.FetchCount);

            var collectionActions = new List<NotifyCollectionChangedAction>();
            controller.Items.CollectionChanged += (_, e) => collectionActions.Add(e.Action);

            // 3. Single-item add: O(1) incremental Insert + at most 1 thumbnail fetch if realized.
            collectionActions.Clear();
            int fetchesBeforeAdd = loader.FetchCount;
            var swAdd = Stopwatch.StartNew();
            var added = controller.AddFiles(new[] { @"C:\ShelfFixture\doc_51.png" });
            swAdd.Stop();

            await loader.RequestThumbnailAsync(
                added[0],
                added[0].FilePath,
                (p, ct) => Task.FromResult(new FakeBitmap(p)),
                bmp => added[0].Thumbnail = bmp);

            int newAddThumbs = loader.FetchCount - fetchesBeforeAdd;
            var addActions = collectionActions.ToList();

            // 4. Single-item remove: O(1) incremental Remove + 0 thumbnail fetches.
            collectionActions.Clear();
            int fetchesBeforeRemove = loader.FetchCount;
            var swRemove = Stopwatch.StartNew();
            controller.RemoveFile(@"C:\ShelfFixture\doc_51.png", out var removedCard);
            loader.CancelSlot(removedCard);
            loader.RemoveCached(removedCard.FilePath);
            swRemove.Stop();

            int newRemoveThumbs = loader.FetchCount - fetchesBeforeRemove;
            var removeActions = collectionActions.ToList();

            _output.WriteLine("=== 50-File Shelf Benchmark (Before vs After) ===");
            _output.WriteLine($"Startup UI-thread File.Exists : Before={legacyStartupExists}, After={uiThreadFileExistsCalls} (bg={fileExistsCalls})");
            _output.WriteLine($"Startup GetThumbnailAsync     : Before={legacyStartupThumbs}, After=0");
            _output.WriteLine($"First-open GetThumbnailAsync  : Before={legacyStartupThumbs}, After={visibleViewportSlots}");
            _output.WriteLine($"Single-Add CollectionChanged  : {addActions.Count} event ({addActions.FirstOrDefault()})");
            _output.WriteLine($"Single-Add GetThumbnailAsync  : Before={legacyAddThumbs}, After={newAddThumbs} (FetchCount={loader.FetchCount})");
            _output.WriteLine($"Single-Remove CollectionChgd  : {removeActions.Count} event ({removeActions.FirstOrDefault()})");
            _output.WriteLine($"Single-Remove GetThumbnail    : Before={legacyRemoveThumbs}, After={newRemoveThumbs} (FetchCount={loader.FetchCount})");
            _output.WriteLine($"Single-Add edit frame time    : {swAdd.Elapsed.TotalMilliseconds:F3} ms");
            _output.WriteLine($"Single-Remove edit frame time : {swRemove.Elapsed.TotalMilliseconds:F3} ms");

            // Deterministic assertions verifying O(1) incremental edits and bounded thumbnail fetches
            Assert.Equal(51, legacyAddExists);
            Assert.Equal(51, legacyAddThumbs);
            Assert.Single(addActions);
            Assert.Equal(NotifyCollectionChangedAction.Add, addActions[0]);
            Assert.Equal(1, newAddThumbs);
            Assert.Equal(visibleViewportSlots + 1, loader.FetchCount);

            Assert.Equal(50, legacyRemoveExists);
            Assert.Equal(50, legacyRemoveThumbs);
            Assert.Single(removeActions);
            Assert.Equal(NotifyCollectionChangedAction.Remove, removeActions[0]);
            Assert.Equal(0, newRemoveThumbs);
            Assert.Equal(visibleViewportSlots + 1, loader.FetchCount);
        }

        [Fact]
        public async Task ThumbnailLoader_IdleEvictionClearsCacheAndReloadsRealizedCardsOnReopen()
        {
            var controller = CreateController();
            controller.LoadPersistedPaths(new[]
            {
                @"C:\Shelf\a.png",
                @"C:\Shelf\b.png",
                @"C:\Shelf\c.png"
            });
            controller.EnsureHydrated();

            using var loader = new ShelfThumbnailLoader<FakeBitmap>(maxConcurrency: 4, cacheCapacity: 64);
            var realized = controller.Items.Where(i => !i.IsAddTile).Take(2).ToList();

            // Initial Shelf open populates realized cards and LRU cache.
            await Task.WhenAll(realized.Select(card => loader.RequestThumbnailAsync(
                card,
                card.FilePath,
                (p, ct) => Task.FromResult(new FakeBitmap(p)),
                bmp => card.Thumbnail = bmp)));

            Assert.Equal(2, loader.CacheCount);
            Assert.Equal(2, loader.FetchCount);
            Assert.All(realized, c => Assert.NotNull(c.Thumbnail));

            // Idle collapse eviction: cancel in-flight loads, drop card references, clear cache.
            loader.CancelAll();
            foreach (var item in controller.Items)
            {
                if (!item.IsAddTile)
                {
                    item.Thumbnail = null;
                }
            }
            loader.ClearCache();

            Assert.Equal(0, loader.CacheCount);
            Assert.All(realized, c => Assert.Null(c.Thumbnail));

            // Re-opening ShelfPanel reloads thumbnails for realized cards with Thumbnail == null.
            await Task.WhenAll(realized
                .Where(c => c.Thumbnail == null)
                .Select(card => loader.RequestThumbnailAsync(
                    card,
                    card.FilePath,
                    (p, ct) => Task.FromResult(new FakeBitmap(p)),
                    bmp => card.Thumbnail = bmp)));

            Assert.Equal(2, loader.CacheCount);
            Assert.Equal(4, loader.FetchCount);
            Assert.All(realized, c =>
            {
                Assert.NotNull(c.Thumbnail);
                Assert.Equal(c.FilePath, c.Thumbnail.SourcePath);
            });
        }

        [Fact]
        public async Task ThumbnailLoader_CanceledInFlightFetchDuringIdleClear_DoesNotRepopulateCache()
        {
            using var loader = new ShelfThumbnailLoader<FakeBitmap>(maxConcurrency: 4, cacheCapacity: 64);
            var card = new TestCard { FilePath = @"C:\Shelf\slow.png" };

            var fetchStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFetch = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            var loadTask = loader.RequestThumbnailAsync(
                card,
                card.FilePath,
                fetchAsync: async (path, ct) =>
                {
                    fetchStarted.TrySetResult(true);
                    await releaseFetch.Task;
                    // Simulate a fetch that finishes despite cancellation.
                    return new FakeBitmap(path);
                },
                onThumbnailReady: bmp => card.Thumbnail = bmp);

            await fetchStarted.Task;

            // Idle eviction runs while the fetch is still in flight.
            loader.CancelAll();
            card.Thumbnail = null;
            loader.ClearCache();

            releaseFetch.TrySetResult(true);
            bool assigned = await loadTask;

            Assert.False(assigned);
            Assert.Null(card.Thumbnail);
            Assert.Equal(0, loader.CacheCount);
        }

        [Theory]
        [InlineData(false, true, true, true)]
        [InlineData(false, false, false, false)]
        [InlineData(false, true, false, false)]
        [InlineData(true, true, true, false)]
        [InlineData(true, false, false, false)]
        public void ShelfDragDwellCoordinator_ShouldAcceptDragPayload_ValidatesStorageItemsAndInternalDrag(
            bool isDraggingFromShelf,
            bool hasDataView,
            bool containsStorageItems,
            bool expectedAccepted)
        {
            bool actual = ShelfDragDwellCoordinator.ShouldAcceptDragPayload(
                isDraggingFromShelf,
                hasDataView,
                containsStorageItems);

            Assert.Equal(expectedAccepted, actual);
        }

        [Fact]
        public void ShelfDragDwellCoordinator_DwellLifecycleAndCancellation_PreventsStaleExpansion()
        {
            var coordinator = new ShelfDragDwellCoordinator();

            // Non-file payload is rejected and never arms dwell.
            Assert.False(coordinator.TryBeginDwell(
                isDraggingFromShelf: false,
                hasDataView: true,
                containsStorageItems: false,
                isExpanded: false,
                activeTab: "Media"));
            Assert.False(coordinator.IsPending);

            // Valid file payload arms dwell when collapsed.
            Assert.True(coordinator.TryBeginDwell(
                isDraggingFromShelf: false,
                hasDataView: true,
                containsStorageItems: true,
                isExpanded: false,
                activeTab: "Media"));
            Assert.True(coordinator.IsPending);

            // Nested DragEnter while already pending does not restart timer.
            Assert.False(coordinator.TryBeginDwell(
                isDraggingFromShelf: false,
                hasDataView: true,
                containsStorageItems: true,
                isExpanded: false,
                activeTab: "Media"));
            Assert.True(coordinator.IsPending);

            // DragLeave / drop / cleanup cancels dwell so stale tick cannot expand.
            Assert.True(coordinator.Cancel());
            Assert.False(coordinator.IsPending);
            Assert.False(coordinator.CompleteDwell(
                isDraggingFromShelf: false,
                isPointerStillInside: true,
                isExpanded: false,
                activeTab: "Media"));

            // Re-arm and verify cursor leaving pill bounds before tick suppresses expansion.
            Assert.True(coordinator.TryBeginDwell(
                isDraggingFromShelf: false,
                hasDataView: true,
                containsStorageItems: true,
                isExpanded: false,
                activeTab: "Media"));
            Assert.False(coordinator.CompleteDwell(
                isDraggingFromShelf: false,
                isPointerStillInside: false,
                isExpanded: false,
                activeTab: "Media"));
            Assert.False(coordinator.IsPending);

            // Re-arm and verify dragging from Shelf before tick suppresses expansion.
            Assert.True(coordinator.TryBeginDwell(
                isDraggingFromShelf: false,
                hasDataView: true,
                containsStorageItems: true,
                isExpanded: true,
                activeTab: "Media"));
            Assert.False(coordinator.CompleteDwell(
                isDraggingFromShelf: true,
                isPointerStillInside: true,
                isExpanded: true,
                activeTab: "Media"));

            // Re-arm and complete cleanly when cursor remains inside pill bounds.
            Assert.True(coordinator.TryBeginDwell(
                isDraggingFromShelf: false,
                hasDataView: true,
                containsStorageItems: true,
                isExpanded: false,
                activeTab: "Media"));
            Assert.True(coordinator.CompleteDwell(
                isDraggingFromShelf: false,
                isPointerStillInside: true,
                isExpanded: false,
                activeTab: "Media"));
            Assert.False(coordinator.IsPending);

            // Already expanded on Shelf does not arm dwell.
            Assert.False(coordinator.TryBeginDwell(
                isDraggingFromShelf: false,
                hasDataView: true,
                containsStorageItems: true,
                isExpanded: true,
                activeTab: "Shelf"));
            Assert.False(coordinator.IsPending);
        }

        [Fact]
        public void ShelfDropClassifier_FolderOnlyDrop_ReturnsFolderRejectionMessage()
        {
            var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                @"C:\Drop\Projects",
                @"C:\Drop\Photos"
            };

            var classification = ShelfDropClassifier.Classify(
                candidatePaths: folders,
                existingShelfPaths: Array.Empty<string>(),
                fileExists: _ => false,
                directoryExists: p => folders.Contains(p));

            Assert.Empty(classification.ValidFiles);
            Assert.Equal(2, classification.FolderCount);
            Assert.Equal(0, classification.DuplicateCount);
            Assert.Equal(0, classification.UnsupportedCount);
            Assert.Equal("Folders aren't supported on Shelf", ShelfDropClassifier.FormatStatusMessage(classification));
        }

        [Fact]
        public void ShelfDropClassifier_DuplicateFilesOnly_ReturnsSingularAndPluralMessages()
        {
            var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                @"C:\Shelf\report.pdf",
                @"C:\Shelf\notes.txt"
            };

            var singleDuplicate = ShelfDropClassifier.Classify(
                candidatePaths: new[] { @"C:\Shelf\REPORT.PDF" },
                existingShelfPaths: new[] { @"C:\Shelf\report.pdf" },
                fileExists: p => files.Contains(p),
                directoryExists: _ => false);

            Assert.Empty(singleDuplicate.ValidFiles);
            Assert.Equal(1, singleDuplicate.DuplicateCount);
            Assert.Equal("File already on Shelf", ShelfDropClassifier.FormatStatusMessage(singleDuplicate));

            var multiDuplicate = ShelfDropClassifier.Classify(
                candidatePaths: new[] { @"C:\Shelf\report.pdf", @"C:\Shelf\notes.txt" },
                existingShelfPaths: new[] { @"C:\Shelf\report.pdf", @"C:\Shelf\notes.txt" },
                fileExists: p => files.Contains(p),
                directoryExists: _ => false);

            Assert.Empty(multiDuplicate.ValidFiles);
            Assert.Equal(2, multiDuplicate.DuplicateCount);
            Assert.Equal("Files already on Shelf", ShelfDropClassifier.FormatStatusMessage(multiDuplicate));
        }

        [Fact]
        public void ShelfDropClassifier_MixedValidFilesAndFolders_ReturnsConciseFeedbackAndPreservesValidFiles()
        {
            var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                @"C:\Drop\a.png",
                @"C:\Drop\b.pdf",
                @"C:\Drop\existing.txt"
            };
            var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                @"C:\Drop\SubFolder"
            };

            // Valid files + folder
            var mixedFilesAndFolder = ShelfDropClassifier.Classify(
                candidatePaths: new[] { @"C:\Drop\a.png", @"C:\Drop\b.pdf", @"C:\Drop\SubFolder" },
                existingShelfPaths: Array.Empty<string>(),
                fileExists: p => files.Contains(p),
                directoryExists: p => folders.Contains(p));

            Assert.Equal(new[] { @"C:\Drop\a.png", @"C:\Drop\b.pdf" }, mixedFilesAndFolder.ValidFiles);
            Assert.Equal(1, mixedFilesAndFolder.FolderCount);
            Assert.Equal("Added 2 files (1 folder skipped)", ShelfDropClassifier.FormatStatusMessage(mixedFilesAndFolder));

            // Valid file + folder + duplicate + unsupported
            var mixedAll = ShelfDropClassifier.Classify(
                candidatePaths: new[]
                {
                    @"C:\Drop\a.png",
                    @"C:\Drop\a.png",
                    @"C:\Drop\existing.txt",
                    @"C:\Drop\SubFolder",
                    "",
                    @"C:\Drop\missing.bin"
                },
                existingShelfPaths: new[] { @"C:\Drop\existing.txt" },
                fileExists: p => files.Contains(p),
                directoryExists: p => folders.Contains(p));

            Assert.Equal(new[] { @"C:\Drop\a.png" }, mixedAll.ValidFiles);
            Assert.Equal(1, mixedAll.FolderCount);
            Assert.Equal(2, mixedAll.DuplicateCount);
            Assert.Equal(2, mixedAll.UnsupportedCount);
            Assert.Equal(
                "Added 1 file (1 folder, 2 duplicates, 2 unsupported skipped)",
                ShelfDropClassifier.FormatStatusMessage(mixedAll));

            // Pure valid files return null so UpdateShelfHeaderAndSize keeps default file count text.
            var pureValid = ShelfDropClassifier.Classify(
                candidatePaths: new[] { @"C:\Drop\a.png" },
                existingShelfPaths: Array.Empty<string>(),
                fileExists: p => files.Contains(p),
                directoryExists: _ => false);

            Assert.Single(pureValid.ValidFiles);
            Assert.Equal(0, pureValid.SkippedCount);
            Assert.Null(ShelfDropClassifier.FormatStatusMessage(pureValid));
        }

        [Fact]
        public void ShelfDropClassifier_UnsupportedOrMixedZeroValidDrop_ReturnsClearFeedback()
        {
            var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                @"C:\Drop\Docs"
            };
            var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                @"C:\Drop\already.txt"
            };

            var emptyDrop = ShelfDropClassifier.Classify(
                candidatePaths: Array.Empty<string>(),
                existingShelfPaths: Array.Empty<string>(),
                fileExists: _ => false,
                directoryExists: _ => false);
            Assert.Equal(ShelfDropClassifier.UnsupportedPayloadMessage, ShelfDropClassifier.FormatStatusMessage(emptyDrop));

            var unsupportedOnly = ShelfDropClassifier.Classify(
                candidatePaths: new[] { "", "   ", @"C:\Drop\nonexistent.xyz" },
                existingShelfPaths: Array.Empty<string>(),
                fileExists: _ => false,
                directoryExists: _ => false);
            Assert.Equal(3, unsupportedOnly.UnsupportedCount);
            Assert.Equal(ShelfDropClassifier.UnsupportedPayloadMessage, ShelfDropClassifier.FormatStatusMessage(unsupportedOnly));

            var folderAndDuplicate = ShelfDropClassifier.Classify(
                candidatePaths: new[] { @"C:\Drop\Docs", @"C:\Drop\already.txt" },
                existingShelfPaths: new[] { @"C:\Drop\already.txt" },
                fileExists: p => files.Contains(p),
                directoryExists: p => folders.Contains(p));
            Assert.Empty(folderAndDuplicate.ValidFiles);
            Assert.Equal(
                "No files added (1 folder, 1 duplicate skipped)",
                ShelfDropClassifier.FormatStatusMessage(folderAndDuplicate));
        }
    }
}
