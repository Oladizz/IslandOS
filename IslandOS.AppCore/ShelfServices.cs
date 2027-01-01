using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace IslandOS.UI
{
    /// <summary>
    /// Normalizes file paths for case-insensitive Shelf deduplication and thumbnail cache keys.
    /// </summary>
    public static class ShelfPathNormalizer
    {
        public static string Normalize(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return string.Empty;
            }

            string trimmed = path.Trim();
            try
            {
                // Avoid calling Path.GetFullPath on malformed paths that could throw.
                if (trimmed.IndexOfAny(Path.GetInvalidPathChars()) < 0 && Path.IsPathRooted(trimmed))
                {
                    trimmed = Path.GetFullPath(trimmed);
                }
            }
            catch
            {
                // Keep trimmed path if normalization fails.
            }

            return trimmed.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }

    /// <summary>
    /// O(1) bounded LRU cache for Shelf thumbnail bitmaps keyed by normalized file path.
    /// </summary>
    public sealed class BoundedLruCache<TKey, TValue> where TKey : notnull
    {
        private sealed class CacheEntry
        {
            public CacheEntry(TKey key, TValue value)
            {
                Key = key;
                Value = value;
            }

            public TKey Key { get; }
            public TValue Value { get; set; }
        }

        private readonly int _capacity;
        private readonly Dictionary<TKey, LinkedListNode<CacheEntry>> _map;
        private readonly LinkedList<CacheEntry> _lruList = new LinkedList<CacheEntry>();
        private readonly object _gate = new object();

        public BoundedLruCache(int capacity, IEqualityComparer<TKey> comparer = null)
        {
            if (capacity <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(capacity), "Cache capacity must be positive.");
            }

            _capacity = capacity;
            _map = new Dictionary<TKey, LinkedListNode<CacheEntry>>(capacity, comparer);
        }

        public int Capacity => _capacity;

        public int Count
        {
            get
            {
                lock (_gate)
                {
                    return _map.Count;
                }
            }
        }

        public bool TryGet(TKey key, out TValue value)
        {
            lock (_gate)
            {
                if (_map.TryGetValue(key, out var node))
                {
                    if (!ReferenceEquals(node, _lruList.First))
                    {
                        _lruList.Remove(node);
                        _lruList.AddFirst(node);
                    }

                    value = node.Value.Value;
                    return true;
                }
            }

            value = default;
            return false;
        }

        public void Set(TKey key, TValue value)
        {
            lock (_gate)
            {
                if (_map.TryGetValue(key, out var existing))
                {
                    existing.Value.Value = value;
                    if (!ReferenceEquals(existing, _lruList.First))
                    {
                        _lruList.Remove(existing);
                        _lruList.AddFirst(existing);
                    }
                    return;
                }

                if (_map.Count >= _capacity && _lruList.Last != null)
                {
                    var oldest = _lruList.Last;
                    _lruList.RemoveLast();
                    _map.Remove(oldest.Value.Key);
                }

                var node = new LinkedListNode<CacheEntry>(new CacheEntry(key, value));
                _lruList.AddFirst(node);
                _map[key] = node;
            }
        }

        public bool Remove(TKey key)
        {
            lock (_gate)
            {
                if (_map.TryGetValue(key, out var node))
                {
                    _lruList.Remove(node);
                    _map.Remove(key);
                    return true;
                }

                return false;
            }
        }

        public void Clear()
        {
            lock (_gate)
            {
                _map.Clear();
                _lruList.Clear();
            }
        }
    }

    /// <summary>
    /// Bounded, LRU-cached, cancelable thumbnail loader with per-slot generation tracking
    /// to prevent recycled containers from displaying stale thumbnails.
    /// </summary>
    public sealed class ShelfThumbnailLoader<TBitmap> : IDisposable where TBitmap : class
    {
        private sealed class ActiveRequest
        {
            public long Generation;
            public string NormalizedPath;
            public CancellationTokenSource Cts;
        }

        private readonly SemaphoreSlim _concurrencyGate;
        private readonly object _gateLifecycleLock = new object();
        private readonly CancellationTokenSource _disposeCts = new CancellationTokenSource();
        private readonly BoundedLruCache<string, TBitmap> _cache;
        private readonly Dictionary<object, ActiveRequest> _activeRequests = new Dictionary<object, ActiveRequest>();
        private readonly object _requestLock = new object();
        private long _nextGeneration;
        private int _inFlightCount;
        private int _peakConcurrency;
        private int _cacheHits;
        private int _cacheMisses;
        private int _fetchCount;
        private int _canceledCount;
        private int _activeGateOps;
        private bool _gateDisposeRequested;
        private bool _gateResourcesDisposed;
        private int _disposed;

        public ShelfThumbnailLoader(int maxConcurrency = 4, int cacheCapacity = 64)
        {
            if (maxConcurrency <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxConcurrency));
            }

            _concurrencyGate = new SemaphoreSlim(maxConcurrency, maxConcurrency);
            _cache = new BoundedLruCache<string, TBitmap>(cacheCapacity, StringComparer.OrdinalIgnoreCase);
        }

        public int CacheCount => _cache.Count;
        public int CacheCapacity => _cache.Capacity;
        public int CacheHits => Volatile.Read(ref _cacheHits);
        public int CacheMisses => Volatile.Read(ref _cacheMisses);
        public int FetchCount => Volatile.Read(ref _fetchCount);
        public int PeakConcurrency => Volatile.Read(ref _peakConcurrency);
        public int CanceledCount => Volatile.Read(ref _canceledCount);

        public bool TryGetCached(string path, out TBitmap bitmap)
        {
            string normalized = ShelfPathNormalizer.Normalize(path);
            if (string.IsNullOrEmpty(normalized))
            {
                bitmap = null;
                return false;
            }

            return _cache.TryGet(normalized, out bitmap);
        }

        public bool RemoveCached(string path)
        {
            string normalized = ShelfPathNormalizer.Normalize(path);
            if (string.IsNullOrEmpty(normalized))
            {
                return false;
            }

            return _cache.Remove(normalized);
        }

        public void ClearCache()
        {
            _cache.Clear();
        }

        public void CancelSlot(object slotKey)
        {
            if (slotKey == null) return;

            CancellationTokenSource toCancel = null;
            lock (_requestLock)
            {
                if (_activeRequests.TryGetValue(slotKey, out var active))
                {
                    _activeRequests.Remove(slotKey);
                    toCancel = active.Cts;
                }
            }

            if (toCancel != null)
            {
                Interlocked.Increment(ref _canceledCount);
                try { toCancel.Cancel(); } catch { }
            }
        }

        public void CancelAll()
        {
            List<CancellationTokenSource> toCancel;
            lock (_requestLock)
            {
                toCancel = _activeRequests.Values.Select(r => r.Cts).ToList();
                _activeRequests.Clear();
            }

            foreach (var cts in toCancel)
            {
                Interlocked.Increment(ref _canceledCount);
                try { cts.Cancel(); } catch { }
            }
        }

        /// <summary>
        /// Requests a thumbnail for the given slot and path.
        /// Serves cached bitmaps synchronously when available; otherwise queues an async fetch
        /// gated by the concurrency semaphore and guarded against stale recycled-slot assignments.
        /// </summary>
        public async Task<bool> RequestThumbnailAsync(
            object slotKey,
            string path,
            Func<string, CancellationToken, Task<TBitmap>> fetchAsync,
            Action<TBitmap> onThumbnailReady,
            Func<string, bool> isStillBound = null,
            Action<string, Exception> onFetchFailed = null)
        {
            if (slotKey == null || string.IsNullOrWhiteSpace(path) || fetchAsync == null || onThumbnailReady == null)
            {
                return false;
            }

            if (!TryBeginGateOp())
            {
                return false;
            }

            CancellationTokenSource cts = null;
            long generation = 0;
            bool acquired = false;
            try
            {
                string normalized = ShelfPathNormalizer.Normalize(path);
                if (string.IsNullOrEmpty(normalized))
                {
                    return false;
                }

                // Cancel any previous in-flight load for this slot.
                CancelSlot(slotKey);

                if (Volatile.Read(ref _disposed) != 0)
                {
                    return false;
                }

                if (_cache.TryGet(normalized, out var cached) && cached != null)
                {
                    Interlocked.Increment(ref _cacheHits);
                    if (isStillBound == null || isStillBound(path))
                    {
                        onThumbnailReady(cached);
                        return true;
                    }
                    return false;
                }

                Interlocked.Increment(ref _cacheMisses);

                cts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
                var ct = cts.Token;
                generation = Interlocked.Increment(ref _nextGeneration);

                lock (_requestLock)
                {
                    if (Volatile.Read(ref _disposed) != 0)
                    {
                        return false;
                    }

                    _activeRequests[slotKey] = new ActiveRequest
                    {
                        Generation = generation,
                        NormalizedPath = normalized,
                        Cts = cts
                    };
                }

                await _concurrencyGate.WaitAsync(ct);
                acquired = true;

                if (Volatile.Read(ref _disposed) != 0 || ct.IsCancellationRequested || !IsRequestCurrent(slotKey, generation, normalized))
                {
                    return false;
                }

                // Re-check cache after waiting on semaphore in case another slot populated it.
                if (_cache.TryGet(normalized, out cached) && cached != null)
                {
                    Interlocked.Increment(ref _cacheHits);
                    if (Volatile.Read(ref _disposed) == 0 &&
                        !ct.IsCancellationRequested &&
                        IsRequestCurrent(slotKey, generation, normalized) &&
                        (isStillBound == null || isStillBound(path)))
                    {
                        onThumbnailReady(cached);
                        return true;
                    }
                    return false;
                }

                int current = Interlocked.Increment(ref _inFlightCount);
                UpdatePeakConcurrency(current);
                Interlocked.Increment(ref _fetchCount);

                TBitmap bitmap;
                try
                {
                    bitmap = await fetchAsync(path, ct);
                }
                finally
                {
                    Interlocked.Decrement(ref _inFlightCount);
                }

                if (bitmap != null &&
                    Volatile.Read(ref _disposed) == 0 &&
                    !ct.IsCancellationRequested &&
                    IsRequestCurrent(slotKey, generation, normalized))
                {
                    _cache.Set(normalized, bitmap);
                }

                if (bitmap != null &&
                    Volatile.Read(ref _disposed) == 0 &&
                    !ct.IsCancellationRequested &&
                    IsRequestCurrent(slotKey, generation, normalized) &&
                    (isStillBound == null || isStillBound(path)))
                {
                    onThumbnailReady(bitmap);
                    return true;
                }

                return false;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (Exception ex)
            {
                if (Volatile.Read(ref _disposed) == 0 && (cts == null || !cts.IsCancellationRequested))
                {
                    onFetchFailed?.Invoke(path, ex);
                }
                return false;
            }
            finally
            {
                if (acquired)
                {
                    _concurrencyGate.Release();
                }

                if (cts != null)
                {
                    CompleteRequest(slotKey, generation, cts);
                }

                EndGateOp();
            }
        }

        private bool IsRequestCurrent(object slotKey, long generation, string normalizedPath)
        {
            lock (_requestLock)
            {
                return _activeRequests.TryGetValue(slotKey, out var active) &&
                       active.Generation == generation &&
                       StringComparer.OrdinalIgnoreCase.Equals(active.NormalizedPath, normalizedPath);
            }
        }

        private void CompleteRequest(object slotKey, long generation, CancellationTokenSource cts)
        {
            lock (_requestLock)
            {
                if (_activeRequests.TryGetValue(slotKey, out var active) && active.Generation == generation)
                {
                    _activeRequests.Remove(slotKey);
                }
            }

            try { cts.Dispose(); } catch { }
        }

        private void UpdatePeakConcurrency(int candidate)
        {
            int observed;
            while (candidate > (observed = Volatile.Read(ref _peakConcurrency)))
            {
                if (Interlocked.CompareExchange(ref _peakConcurrency, candidate, observed) == observed)
                {
                    break;
                }
            }
        }

        private bool TryBeginGateOp()
        {
            lock (_gateLifecycleLock)
            {
                if (_gateDisposeRequested || Volatile.Read(ref _disposed) != 0)
                {
                    return false;
                }

                _activeGateOps++;
                return true;
            }
        }

        private void EndGateOp()
        {
            bool shouldDispose = false;
            lock (_gateLifecycleLock)
            {
                _activeGateOps--;
                if (_gateDisposeRequested && _activeGateOps == 0 && !_gateResourcesDisposed)
                {
                    _gateResourcesDisposed = true;
                    shouldDispose = true;
                }
            }

            if (shouldDispose)
            {
                DisposeGateManagedResources();
            }
        }

        private void RequestGateDispose()
        {
            bool shouldDispose = false;
            lock (_gateLifecycleLock)
            {
                _gateDisposeRequested = true;
                if (_activeGateOps == 0 && !_gateResourcesDisposed)
                {
                    _gateResourcesDisposed = true;
                    shouldDispose = true;
                }
            }

            if (shouldDispose)
            {
                DisposeGateManagedResources();
            }
        }

        private void DisposeGateManagedResources()
        {
            try { _disposeCts.Dispose(); } catch { }
            try { _concurrencyGate.Dispose(); } catch { }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            try { _disposeCts.Cancel(); } catch { }
            CancelAll();
            RequestGateDispose();
        }
    }

    /// <summary>
    /// Manages Shelf persisted paths, deferred UI hydration, off-UI-thread missing-file pruning,
    /// and O(1) incremental ObservableCollection updates while keeping the trailing Add tile intact.
    /// </summary>
    public sealed class ShelfCollectionController<TItem> where TItem : class
    {
        private readonly List<string> _files = new List<string>();
        private readonly HashSet<string> _normalizedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, TItem> _itemsByNormalizedPath = new Dictionary<string, TItem>(StringComparer.OrdinalIgnoreCase);
        private readonly Func<string, TItem> _createFileItem;
        private readonly TItem _addTileItem;

        public ShelfCollectionController(Func<string, TItem> createFileItem, Func<TItem> createAddTile)
        {
            _createFileItem = createFileItem ?? throw new ArgumentNullException(nameof(createFileItem));
            if (createAddTile == null) throw new ArgumentNullException(nameof(createAddTile));
            _addTileItem = createAddTile();
        }

        public ObservableCollection<TItem> Items { get; } = new ObservableCollection<TItem>();
        public IReadOnlyList<string> Files => _files;
        public TItem AddTileItem => _addTileItem;
        public bool IsHydrated { get; private set; }
        public int FileCount => _files.Count;
        public bool CanZipAll => _files.Count >= 2;

        public string StatusText => _files.Count == 0
            ? "Drop files here"
            : $"{_files.Count} {(_files.Count == 1 ? "file" : "files")}";

        /// <summary>
        /// Loads persisted paths into memory without touching File.Exists or populating UI items.
        /// </summary>
        public void LoadPersistedPaths(IEnumerable<string> paths)
        {
            _files.Clear();
            _normalizedSet.Clear();
            _itemsByNormalizedPath.Clear();
            Items.Clear();
            IsHydrated = false;

            if (paths == null) return;

            foreach (string raw in paths)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string normalized = ShelfPathNormalizer.Normalize(raw);
                if (string.IsNullOrEmpty(normalized)) continue;
                if (_normalizedSet.Add(normalized))
                {
                    _files.Add(raw);
                }
            }
        }

        /// <summary>
        /// Hydrates the ObservableCollection on first Shelf open. Returns true if hydration occurred.
        /// </summary>
        public bool EnsureHydrated()
        {
            if (IsHydrated)
            {
                return false;
            }

            IsHydrated = true;
            Items.Clear();
            _itemsByNormalizedPath.Clear();

            foreach (string path in _files)
            {
                var item = _createFileItem(path);
                string normalized = ShelfPathNormalizer.Normalize(path);
                _itemsByNormalizedPath[normalized] = item;
                Items.Add(item);
            }

            Items.Add(_addTileItem);
            return true;
        }

        /// <summary>
        /// Checks persisted file existence off the UI thread via Task.Run and returns missing paths.
        /// </summary>
        public Task<List<string>> FindMissingFilesAsync(Func<string, bool> fileExists = null, CancellationToken cancellationToken = default)
        {
            var snapshot = _files.ToList();
            var existsCheck = fileExists ?? File.Exists;

            return Task.Run(() =>
            {
                var missing = new List<string>();
                foreach (string path in snapshot)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (string.IsNullOrWhiteSpace(path) || !existsCheck(path))
                    {
                        missing.Add(path);
                    }
                }
                return missing;
            }, cancellationToken);
        }

        /// <summary>
        /// Incrementally inserts new file items right before the trailing Add tile.
        /// </summary>
        public List<TItem> AddFiles(IEnumerable<string> paths)
        {
            var addedItems = new List<TItem>();
            if (paths == null) return addedItems;

            foreach (string raw in paths)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string normalized = ShelfPathNormalizer.Normalize(raw);
                if (string.IsNullOrEmpty(normalized) || !_normalizedSet.Add(normalized))
                {
                    continue;
                }

                _files.Add(raw);

                if (IsHydrated)
                {
                    var item = _createFileItem(raw);
                    _itemsByNormalizedPath[normalized] = item;
                    int insertIndex = Math.Max(0, Items.Count - 1);
                    Items.Insert(insertIndex, item);
                    addedItems.Add(item);
                }
            }

            return addedItems;
        }

        /// <summary>
        /// Incrementally removes a single file from the Shelf without rebuilding other cards.
        /// </summary>
        public bool RemoveFile(string path, out TItem removedItem)
        {
            removedItem = null;
            if (string.IsNullOrWhiteSpace(path)) return false;

            string normalized = ShelfPathNormalizer.Normalize(path);
            if (!_normalizedSet.Remove(normalized))
            {
                return false;
            }

            int fileIndex = _files.FindIndex(p =>
                StringComparer.OrdinalIgnoreCase.Equals(ShelfPathNormalizer.Normalize(p), normalized));
            if (fileIndex >= 0)
            {
                _files.RemoveAt(fileIndex);
            }

            if (_itemsByNormalizedPath.TryGetValue(normalized, out removedItem))
            {
                _itemsByNormalizedPath.Remove(normalized);
                if (IsHydrated)
                {
                    Items.Remove(removedItem);
                }
            }

            return true;
        }

        /// <summary>
        /// Incrementally removes multiple missing files (e.g. after off-UI-thread pruning).
        /// </summary>
        public List<TItem> RemoveFiles(IEnumerable<string> paths)
        {
            var removed = new List<TItem>();
            if (paths == null) return removed;

            foreach (string path in paths)
            {
                if (RemoveFile(path, out var item) && item != null)
                {
                    removed.Add(item);
                }
            }

            return removed;
        }

        /// <summary>
        /// Clears all Shelf file items while keeping the trailing Add tile when hydrated.
        /// </summary>
        public List<TItem> Clear()
        {
            var removedItems = _itemsByNormalizedPath.Values.ToList();
            _files.Clear();
            _normalizedSet.Clear();
            _itemsByNormalizedPath.Clear();

            if (IsHydrated)
            {
                Items.Clear();
                Items.Add(_addTileItem);
            }

            return removedItems;
        }
    }

    /// <summary>
    /// Coordinates drag-enter payload validation and dwell-before-expand state for Shelf drops.
    /// Pure logic with no WinUI/Win32 dependencies.
    /// </summary>
    public sealed class ShelfDragDwellCoordinator
    {
        public bool IsPending { get; private set; }

        public static bool ShouldAcceptDragPayload(
            bool isDraggingFromShelf,
            bool hasDataView,
            bool containsStorageItems)
        {
            return !isDraggingFromShelf && hasDataView && containsStorageItems;
        }

        /// <summary>
        /// Begins a drag dwell session when a valid file payload enters the island and Shelf is not already active.
        /// Returns true only when transitioning from idle to pending so nested DragEnter events do not reset the timer.
        /// </summary>
        public bool TryBeginDwell(
            bool isDraggingFromShelf,
            bool hasDataView,
            bool containsStorageItems,
            bool isExpanded,
            string activeTab)
        {
            if (!ShouldAcceptDragPayload(isDraggingFromShelf, hasDataView, containsStorageItems))
            {
                IsPending = false;
                return false;
            }

            if (isExpanded && string.Equals(activeTab, "Shelf", StringComparison.Ordinal))
            {
                IsPending = false;
                return false;
            }

            if (IsPending)
            {
                return false;
            }

            IsPending = true;
            return true;
        }

        /// <summary>
        /// Cancels any pending drag dwell session. Returns true if a dwell was active.
        /// </summary>
        public bool Cancel()
        {
            bool wasPending = IsPending;
            IsPending = false;
            return wasPending;
        }

        /// <summary>
        /// Evaluates whether the island should expand or switch to Shelf when the drag dwell timer elapses.
        /// </summary>
        public bool CompleteDwell(
            bool isDraggingFromShelf,
            bool isPointerStillInside,
            bool isExpanded,
            string activeTab)
        {
            if (!IsPending)
            {
                return false;
            }

            IsPending = false;

            if (isDraggingFromShelf || !isPointerStillInside)
            {
                return false;
            }

            if (isExpanded && string.Equals(activeTab, "Shelf", StringComparison.Ordinal))
            {
                return false;
            }

            return true;
        }
    }

    /// <summary>
    /// Result of classifying storage item paths dropped onto the Shelf.
    /// </summary>
    public sealed class ShelfDropClassification
    {
        public ShelfDropClassification(
            IReadOnlyList<string> validFiles,
            int folderCount,
            int duplicateCount,
            int unsupportedCount)
        {
            ValidFiles = validFiles ?? Array.Empty<string>();
            FolderCount = Math.Max(0, folderCount);
            DuplicateCount = Math.Max(0, duplicateCount);
            UnsupportedCount = Math.Max(0, unsupportedCount);
        }

        public IReadOnlyList<string> ValidFiles { get; }
        public int FolderCount { get; }
        public int DuplicateCount { get; }
        public int UnsupportedCount { get; }
        public int SkippedCount => FolderCount + DuplicateCount + UnsupportedCount;
        public int TotalCount => ValidFiles.Count + SkippedCount;
    }

    /// <summary>
    /// Classifies dropped paths into valid files, folders, duplicates, and unsupported entries,
    /// and formats concise status messages for Shelf drop feedback.
    /// </summary>
    public static class ShelfDropClassifier
    {
        public const string UnsupportedPayloadMessage = "Only files can be dropped onto Shelf";

        public static ShelfDropClassification Classify(
            IEnumerable<string> candidatePaths,
            IEnumerable<string> existingShelfPaths,
            Func<string, bool> fileExists = null,
            Func<string, bool> directoryExists = null)
        {
            var isFile = fileExists ?? File.Exists;
            var isDirectory = directoryExists ?? Directory.Exists;

            var knownNormalized = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (existingShelfPaths != null)
            {
                foreach (string existing in existingShelfPaths)
                {
                    string normalized = ShelfPathNormalizer.Normalize(existing);
                    if (!string.IsNullOrEmpty(normalized))
                    {
                        knownNormalized.Add(normalized);
                    }
                }
            }

            var validFiles = new List<string>();
            int folderCount = 0;
            int duplicateCount = 0;
            int unsupportedCount = 0;

            if (candidatePaths != null)
            {
                foreach (string rawPath in candidatePaths)
                {
                    if (string.IsNullOrWhiteSpace(rawPath))
                    {
                        unsupportedCount++;
                        continue;
                    }

                    if (isFile(rawPath))
                    {
                        string normalized = ShelfPathNormalizer.Normalize(rawPath);
                        if (string.IsNullOrEmpty(normalized))
                        {
                            unsupportedCount++;
                        }
                        else if (!knownNormalized.Add(normalized))
                        {
                            duplicateCount++;
                        }
                        else
                        {
                            validFiles.Add(rawPath);
                        }
                    }
                    else if (isDirectory(rawPath))
                    {
                        folderCount++;
                    }
                    else
                    {
                        unsupportedCount++;
                    }
                }
            }

            return new ShelfDropClassification(validFiles, folderCount, duplicateCount, unsupportedCount);
        }

        public static string FormatStatusMessage(
            ShelfDropClassification classification,
            int? addedCountOverride = null)
        {
            if (classification == null)
            {
                return UnsupportedPayloadMessage;
            }

            int addedCount = addedCountOverride.HasValue
                ? Math.Clamp(addedCountOverride.Value, 0, classification.ValidFiles.Count)
                : classification.ValidFiles.Count;

            int extraDuplicates = Math.Max(0, classification.ValidFiles.Count - addedCount);
            int folderCount = classification.FolderCount;
            int duplicateCount = classification.DuplicateCount + extraDuplicates;
            int unsupportedCount = classification.UnsupportedCount;
            int skippedCount = folderCount + duplicateCount + unsupportedCount;

            if (addedCount > 0)
            {
                if (skippedCount == 0)
                {
                    return null;
                }

                return $"Added {FormatCount(addedCount, "file", "files")} ({FormatSkippedSummary(folderCount, duplicateCount, unsupportedCount)} skipped)";
            }

            if (skippedCount == 0)
            {
                return UnsupportedPayloadMessage;
            }

            if (folderCount > 0 && duplicateCount == 0 && unsupportedCount == 0)
            {
                return "Folders aren't supported on Shelf";
            }

            if (duplicateCount > 0 && folderCount == 0 && unsupportedCount == 0)
            {
                return duplicateCount == 1 ? "File already on Shelf" : "Files already on Shelf";
            }

            if (unsupportedCount > 0 && folderCount == 0 && duplicateCount == 0)
            {
                return UnsupportedPayloadMessage;
            }

            return $"No files added ({FormatSkippedSummary(folderCount, duplicateCount, unsupportedCount)} skipped)";
        }

        private static string FormatSkippedSummary(int folderCount, int duplicateCount, int unsupportedCount)
        {
            var parts = new List<string>(3);
            if (folderCount > 0)
            {
                parts.Add(FormatCount(folderCount, "folder", "folders"));
            }

            if (duplicateCount > 0)
            {
                parts.Add(FormatCount(duplicateCount, "duplicate", "duplicates"));
            }

            if (unsupportedCount > 0)
            {
                parts.Add($"{unsupportedCount} unsupported");
            }

            return string.Join(", ", parts);
        }

        private static string FormatCount(int count, string singular, string plural)
        {
            return $"{count} {(count == 1 ? singular : plural)}";
        }
    }
}
