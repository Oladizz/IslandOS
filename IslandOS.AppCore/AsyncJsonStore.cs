using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;

namespace IslandOS.UI
{
    /// <summary>
    /// Thread-safe asynchronous JSON persistence store with per-file serialization,
    /// coalesced debounced writes, atomic temp-file replacement, and bounded shutdown flushing.
    /// Uses System.Text.Json source-generated metadata exclusively (no reflection fallback).
    /// </summary>
    public sealed class AsyncJsonStore : IDisposable
    {
        private sealed class FileWriteState
        {
            public readonly string FullPath;
            public readonly SemaphoreSlim IoLock = new SemaphoreSlim(1, 1);
            public readonly object SyncRoot = new object();
            public Func<Stream, CancellationToken, Task> PendingSerializer;
            public CancellationTokenSource DebounceCts;
            public long Version;
            private int _activeIoOps;
            private bool _ioDisposeRequested;
            private bool _ioDisposed;

            public FileWriteState(string fullPath)
            {
                FullPath = fullPath;
            }

            public bool TryBeginIo()
            {
                lock (SyncRoot)
                {
                    if (_ioDisposeRequested)
                    {
                        return false;
                    }

                    _activeIoOps++;
                    return true;
                }
            }

            public void EndIo()
            {
                bool shouldDispose = false;
                lock (SyncRoot)
                {
                    _activeIoOps--;
                    if (_ioDisposeRequested && _activeIoOps == 0 && !_ioDisposed)
                    {
                        _ioDisposed = true;
                        shouldDispose = true;
                    }
                }

                if (shouldDispose)
                {
                    try { IoLock.Dispose(); } catch { }
                }
            }

            public void RequestIoDispose()
            {
                bool shouldDispose = false;
                lock (SyncRoot)
                {
                    _ioDisposeRequested = true;
                    if (_activeIoOps == 0 && !_ioDisposed)
                    {
                        _ioDisposed = true;
                        shouldDispose = true;
                    }
                }

                if (shouldDispose)
                {
                    try { IoLock.Dispose(); } catch { }
                }
            }
        }

        private readonly ConcurrentDictionary<string, FileWriteState> _states =
            new ConcurrentDictionary<string, FileWriteState>(StringComparer.OrdinalIgnoreCase);

        private readonly object _lifecycleLock = new object();
        private readonly CancellationTokenSource _disposeCts = new CancellationTokenSource();
        private readonly TimeSpan _defaultDebounceDelay;
        private readonly JsonSerializerContext _serializerContext;
        private long _completedWriteCount;
        private int _activeStoreOps;
        private bool _disposeRequested;
        private bool _storeResourcesDisposed;
        private int _disposed;

        public AsyncJsonStore(TimeSpan? defaultDebounceDelay = null, JsonSerializerContext serializerContext = null)
        {
            _defaultDebounceDelay = defaultDebounceDelay ?? TimeSpan.FromMilliseconds(250);
            _serializerContext = serializerContext ?? IslandOSJsonContext.Default;
        }

        /// <summary>
        /// Total number of atomic disk writes completed by this store instance.
        /// </summary>
        public long CompletedWriteCount => Interlocked.Read(ref _completedWriteCount);

        /// <summary>
        /// Reads and deserializes a JSON file asynchronously on a background thread using source-generated metadata.
        /// Returns default(T) if the file does not exist, exceeds maxBytes, or cannot be parsed.
        /// </summary>
        public Task<T> ReadAsync<T>(
            string filePath,
            CancellationToken cancellationToken = default,
            JsonSerializerContext serializerContext = null,
            long? maxBytes = null)
        {
            JsonTypeInfo<T> typeInfo = IslandOSJsonContext.GetRequiredTypeInfo<T>(serializerContext ?? _serializerContext);
            return ReadAsync(filePath, typeInfo, cancellationToken, maxBytes);
        }

        /// <summary>
        /// Reads and deserializes a JSON file asynchronously on a background thread using explicit source-generated JsonTypeInfo.
        /// Returns default(T) if the file does not exist, exceeds maxBytes, or cannot be parsed.
        /// </summary>
        public Task<T> ReadAsync<T>(
            string filePath,
            JsonTypeInfo<T> jsonTypeInfo,
            CancellationToken cancellationToken = default,
            long? maxBytes = null)
        {
            ArgumentNullException.ThrowIfNull(jsonTypeInfo);

            if (string.IsNullOrWhiteSpace(filePath))
            {
                return Task.FromResult(default(T));
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromCanceled<T>(cancellationToken);
            }

            if (!TryBeginStoreOp())
            {
                return Task.FromResult(default(T));
            }

            string fullPath = Path.GetFullPath(filePath);
            var state = GetOrCreateState(fullPath);

            return Task.Run(async () =>
            {
                bool ioEntered = false;
                bool lockAcquired = false;
                try
                {
                    if (!state.TryBeginIo())
                    {
                        return default(T);
                    }
                    ioEntered = true;

                    using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token, cancellationToken);
                    CancellationToken effectiveToken = linkedCts.Token;

                    await state.IoLock.WaitAsync(effectiveToken).ConfigureAwait(false);
                    lockAcquired = true;

                    if (Volatile.Read(ref _disposed) != 0 || !File.Exists(fullPath))
                    {
                        return default(T);
                    }

                    using var fs = new FileStream(
                        fullPath,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete,
                        bufferSize: 4096,
                        useAsync: true);

                    if (fs.Length == 0 || (maxBytes.HasValue && fs.Length > maxBytes.Value))
                    {
                        return default(T);
                    }

                    return await JsonSerializer.DeserializeAsync(fs, jsonTypeInfo, effectiveToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    return default(T);
                }
                catch
                {
                    return default(T);
                }
                finally
                {
                    if (lockAcquired)
                    {
                        state.IoLock.Release();
                    }
                    if (ioEntered)
                    {
                        state.EndIo();
                    }
                    EndStoreOp();
                }
            });
        }

        /// <summary>
        /// Schedules a coalesced, debounced atomic JSON write for an already-captured immutable snapshot
        /// using source-generated metadata.
        /// </summary>
        public void ScheduleSave<T>(
            string filePath,
            T snapshot,
            TimeSpan? debounceDelay = null,
            JsonSerializerContext serializerContext = null)
        {
            JsonTypeInfo<T> typeInfo = IslandOSJsonContext.GetRequiredTypeInfo<T>(serializerContext ?? _serializerContext);
            ScheduleSave(filePath, snapshot, typeInfo, debounceDelay);
        }

        /// <summary>
        /// Schedules a coalesced, debounced atomic JSON write for an already-captured immutable snapshot
        /// using explicit source-generated JsonTypeInfo.
        /// Rapid consecutive calls for the same path cancel earlier timers and persist only the latest snapshot.
        /// </summary>
        public void ScheduleSave<T>(
            string filePath,
            T snapshot,
            JsonTypeInfo<T> jsonTypeInfo,
            TimeSpan? debounceDelay = null)
        {
            ArgumentNullException.ThrowIfNull(jsonTypeInfo);

            ScheduleSaveCustom(
                filePath,
                (stream, ct) => JsonSerializer.SerializeAsync(stream, snapshot, jsonTypeInfo, ct),
                debounceDelay);
        }

        /// <summary>
        /// Schedules a coalesced, debounced atomic encrypted JSON write for an already-captured immutable snapshot
        /// using source-generated metadata. Serialization and encryption run off the calling thread.
        /// </summary>
        public void ScheduleSaveEncrypted<T>(
            string filePath,
            T snapshot,
            Func<byte[], byte[]> protectFunc = null,
            TimeSpan? debounceDelay = null,
            JsonSerializerContext serializerContext = null)
        {
            JsonTypeInfo<T> typeInfo = IslandOSJsonContext.GetRequiredTypeInfo<T>(serializerContext ?? _serializerContext);
            ScheduleSaveEncrypted(filePath, snapshot, typeInfo, protectFunc, debounceDelay);
        }

        /// <summary>
        /// Schedules a coalesced, debounced atomic encrypted JSON write for an already-captured immutable snapshot
        /// using explicit source-generated JsonTypeInfo. Serialization and encryption run off the calling thread.
        /// </summary>
        public void ScheduleSaveEncrypted<T>(
            string filePath,
            T snapshot,
            JsonTypeInfo<T> jsonTypeInfo,
            Func<byte[], byte[]> protectFunc = null,
            TimeSpan? debounceDelay = null)
        {
            ArgumentNullException.ThrowIfNull(jsonTypeInfo);

            Func<byte[], byte[]> protect = protectFunc ?? ClipboardSecurityHelper.ProtectDpapi;
            ScheduleSaveCustom(
                filePath,
                async (stream, ct) =>
                {
                    byte[] plainBytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, jsonTypeInfo);
                    byte[] protectedBytes = protect(plainBytes);
                    await stream.WriteAsync(protectedBytes, ct).ConfigureAwait(false);
                },
                debounceDelay);
        }

        /// <summary>
        /// Schedules a coalesced, debounced atomic write using a custom asynchronous stream writer delegate.
        /// Rapid consecutive calls for the same path cancel earlier timers and persist only the latest writer.
        /// </summary>
        public void ScheduleSaveCustom(
            string filePath,
            Func<Stream, CancellationToken, Task> writer,
            TimeSpan? debounceDelay = null)
        {
            ArgumentNullException.ThrowIfNull(writer);

            if (string.IsNullOrWhiteSpace(filePath) || !TryBeginStoreOp())
            {
                return;
            }

            bool scheduledBackgroundOp = false;
            try
            {
                string fullPath = Path.GetFullPath(filePath);
                var state = GetOrCreateState(fullPath);
                TimeSpan delay = debounceDelay ?? _defaultDebounceDelay;

                CancellationTokenSource newCts = null;
                CancellationTokenSource oldCts = null;
                long version = 0;

                lock (state.SyncRoot)
                {
                    if (Volatile.Read(ref _disposed) != 0)
                    {
                        return;
                    }

                    state.PendingSerializer = writer;
                    state.Version++;
                    version = state.Version;

                    oldCts = state.DebounceCts;
                    newCts = new CancellationTokenSource();
                    state.DebounceCts = newCts;
                }

                CancelAndDisposeQuietly(oldCts);

                scheduledBackgroundOp = true;
                _ = Task.Run(() => DebouncedWriteAsync(state, version, delay, newCts));
            }
            finally
            {
                if (!scheduledBackgroundOp)
                {
                    EndStoreOp();
                }
            }
        }

        /// <summary>
        /// Immediately cancels pending debounce timers and flushes all pending and in-flight writes
        /// in parallel, bounded by the specified timeout.
        /// </summary>
        public async Task FlushAllAsync(TimeSpan timeout)
        {
            if (_states.IsEmpty || !TryBeginStoreOp())
            {
                return;
            }

            try
            {
                using var timeoutCts = timeout > TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan
                    ? new CancellationTokenSource(timeout)
                    : new CancellationTokenSource();
                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token, timeoutCts.Token);

                var states = _states.Values;
                var flushTasks = new Task[states.Count];
                int idx = 0;

                foreach (var state in states)
                {
                    CancellationTokenSource ctsToCancel;
                    lock (state.SyncRoot)
                    {
                        ctsToCancel = state.DebounceCts;
                        state.DebounceCts = null;
                    }
                    CancelAndDisposeQuietly(ctsToCancel);

                    flushTasks[idx++] = FlushStateAsync(state, linkedCts.Token);
                }

                var allTask = Task.WhenAll(flushTasks);
                if (timeout > TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
                {
                    await Task.WhenAny(allTask, Task.Delay(timeout)).ConfigureAwait(false);
                }
                else
                {
                    await allTask.ConfigureAwait(false);
                }
            }
            finally
            {
                EndStoreOp();
            }
        }

        /// <summary>
        /// Synchronous bounded flush safe to invoke from WinUI Window.Closed without deadlocking
        /// the DispatcherQueue synchronization context.
        /// </summary>
        public void FlushAll(TimeSpan timeout)
        {
            try
            {
                Task.Run(() => FlushAllAsync(timeout)).GetAwaiter().GetResult();
            }
            catch
            {
                // Best-effort flush on shutdown; never crash during window close.
            }
        }

        private FileWriteState GetOrCreateState(string fullPath)
        {
            return _states.GetOrAdd(fullPath, static p => new FileWriteState(p));
        }

        private async Task DebouncedWriteAsync(FileWriteState state, long scheduledVersion, TimeSpan delay, CancellationTokenSource ownCts)
        {
            try
            {
                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token, ownCts.Token);
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, linkedCts.Token).ConfigureAwait(false);
                }

                if (linkedCts.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }

                await FlushStateAsync(state, _disposeCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Coalesced by a newer ScheduleSave or superseded by FlushAllAsync / Dispose.
            }
            catch
            {
                // Swallow background persistence errors so unobserved exceptions never crash the app.
            }
            finally
            {
                bool shouldDispose = false;
                lock (state.SyncRoot)
                {
                    if (ReferenceEquals(state.DebounceCts, ownCts) && state.Version == scheduledVersion)
                    {
                        state.DebounceCts = null;
                        shouldDispose = true;
                    }
                }

                if (shouldDispose)
                {
                    try { ownCts.Dispose(); } catch { }
                }

                EndStoreOp();
            }
        }

        private async Task FlushStateAsync(FileWriteState state, CancellationToken cancellationToken)
        {
            if (!state.TryBeginIo())
            {
                return;
            }

            bool lockAcquired = false;
            try
            {
                await state.IoLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                lockAcquired = true;

                while (true)
                {
                    Func<Stream, CancellationToken, Task> serializer;
                    lock (state.SyncRoot)
                    {
                        serializer = state.PendingSerializer;
                        state.PendingSerializer = null;
                    }

                    if (serializer == null)
                    {
                        return;
                    }

                    await WriteAtomicAsync(state.FullPath, serializer, cancellationToken).ConfigureAwait(false);
                    Interlocked.Increment(ref _completedWriteCount);
                }
            }
            catch (OperationCanceledException)
            {
                // Timed out during shutdown flush or canceled by Dispose.
            }
            catch
            {
                // Ignore disk I/O errors to keep the app resilient.
            }
            finally
            {
                if (lockAcquired)
                {
                    state.IoLock.Release();
                }
                state.EndIo();
            }
        }

        private static async Task WriteAtomicAsync(
            string fullPath,
            Func<Stream, CancellationToken, Task> serializer,
            CancellationToken cancellationToken)
        {
            string directory = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            string fileName = Path.GetFileName(fullPath);
            string tempPath = Path.Combine(
                directory ?? string.Empty,
                $".{fileName}.{Guid.NewGuid():N}.tmp");

            try
            {
                using (var fs = new FileStream(
                    tempPath,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 4096,
                    useAsync: true))
                {
                    await serializer(fs, cancellationToken).ConfigureAwait(false);
                    await fs.FlushAsync(cancellationToken).ConfigureAwait(false);
                }

                int[] retryDelaysMs = { 5, 10, 20, 30, 50, 75, 100, 150 };
                for (int attempt = 0; ; attempt++)
                {
                    try
                    {
                        File.Move(tempPath, fullPath, overwrite: true);
                        break;
                    }
                    catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) && attempt < retryDelaysMs.Length)
                    {
                        await Task.Delay(retryDelaysMs[attempt], cancellationToken).ConfigureAwait(false);
                    }
                }
            }
            catch
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch
                {
                    // Ignore cleanup errors.
                }
                throw;
            }
        }

        private static void CancelAndDisposeQuietly(CancellationTokenSource cts)
        {
            if (cts == null) return;
            try { cts.Cancel(); } catch { }
            try { cts.Dispose(); } catch { }
        }

        private bool TryBeginStoreOp()
        {
            lock (_lifecycleLock)
            {
                if (_disposeRequested || Volatile.Read(ref _disposed) != 0)
                {
                    return false;
                }

                _activeStoreOps++;
                return true;
            }
        }

        private void EndStoreOp()
        {
            bool shouldDispose = false;
            lock (_lifecycleLock)
            {
                _activeStoreOps--;
                if (_disposeRequested && _activeStoreOps == 0 && !_storeResourcesDisposed)
                {
                    _storeResourcesDisposed = true;
                    shouldDispose = true;
                }
            }

            if (shouldDispose)
            {
                DisposeStoreManagedResources();
            }
        }

        private void RequestStoreDispose()
        {
            bool shouldDispose = false;
            lock (_lifecycleLock)
            {
                _disposeRequested = true;
                if (_activeStoreOps == 0 && !_storeResourcesDisposed)
                {
                    _storeResourcesDisposed = true;
                    shouldDispose = true;
                }
            }

            if (shouldDispose)
            {
                DisposeStoreManagedResources();
            }
        }

        private void DisposeStoreManagedResources()
        {
            foreach (var state in _states.Values)
            {
                state.RequestIoDispose();
            }
            try { _disposeCts.Dispose(); } catch { }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            try { _disposeCts.Cancel(); } catch { }

            foreach (var state in _states.Values)
            {
                CancellationTokenSource cts;
                lock (state.SyncRoot)
                {
                    cts = state.DebounceCts;
                    state.DebounceCts = null;
                }
                CancelAndDisposeQuietly(cts);
                state.RequestIoDispose();
            }

            RequestStoreDispose();
        }
    }
}
