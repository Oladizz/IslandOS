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

            public FileWriteState(string fullPath)
            {
                FullPath = fullPath;
            }
        }

        private readonly ConcurrentDictionary<string, FileWriteState> _states =
            new ConcurrentDictionary<string, FileWriteState>(StringComparer.OrdinalIgnoreCase);

        private readonly TimeSpan _defaultDebounceDelay;
        private readonly JsonSerializerContext _serializerContext;
        private long _completedWriteCount;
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

            string fullPath = Path.GetFullPath(filePath);
            var state = GetOrCreateState(fullPath);

            return Task.Run(async () =>
            {
                await state.IoLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    if (!File.Exists(fullPath))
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

                    return await JsonSerializer.DeserializeAsync(fs, jsonTypeInfo, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    return default(T);
                }
                finally
                {
                    state.IoLock.Release();
                }
            }, cancellationToken);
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

            if (string.IsNullOrWhiteSpace(filePath) || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            string fullPath = Path.GetFullPath(filePath);
            var state = GetOrCreateState(fullPath);
            TimeSpan delay = debounceDelay ?? _defaultDebounceDelay;

            CancellationTokenSource newCts;
            CancellationTokenSource oldCts;
            long version;

            lock (state.SyncRoot)
            {
                state.PendingSerializer = writer;
                state.Version++;
                version = state.Version;

                oldCts = state.DebounceCts;
                newCts = new CancellationTokenSource();
                state.DebounceCts = newCts;
            }

            CancelAndDisposeQuietly(oldCts);

            _ = Task.Run(() => DebouncedWriteAsync(state, version, delay, newCts));
        }

        /// <summary>
        /// Immediately cancels pending debounce timers and flushes all pending and in-flight writes
        /// in parallel, bounded by the specified timeout.
        /// </summary>
        public async Task FlushAllAsync(TimeSpan timeout)
        {
            if (_states.IsEmpty)
            {
                return;
            }

            using var timeoutCts = timeout > TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan
                ? new CancellationTokenSource(timeout)
                : new CancellationTokenSource();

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

                flushTasks[idx++] = FlushStateAsync(state, timeoutCts.Token);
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
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, ownCts.Token).ConfigureAwait(false);
                }

                if (ownCts.IsCancellationRequested)
                {
                    return;
                }

                await FlushStateAsync(state, CancellationToken.None).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Coalesced by a newer ScheduleSave or superseded by FlushAllAsync.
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
            }
        }

        private async Task FlushStateAsync(FileWriteState state, CancellationToken cancellationToken)
        {
            await state.IoLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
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
                // Timed out during shutdown flush.
            }
            catch
            {
                // Ignore disk I/O errors to keep the app resilient.
            }
            finally
            {
                state.IoLock.Release();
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

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            foreach (var state in _states.Values)
            {
                CancellationTokenSource cts;
                lock (state.SyncRoot)
                {
                    cts = state.DebounceCts;
                    state.DebounceCts = null;
                }
                CancelAndDisposeQuietly(cts);
                state.IoLock.Dispose();
            }
        }
    }
}
