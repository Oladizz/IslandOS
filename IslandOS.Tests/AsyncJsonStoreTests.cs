using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using IslandOS.UI;
using Xunit;

namespace IslandOS.Tests
{
    internal sealed class AsyncJsonStoreTestSamplePayload
    {
        public int Sequence { get; set; }
        public string Value { get; set; } = "";
    }

    [JsonSerializable(typeof(AsyncJsonStoreTestSamplePayload))]
    internal partial class AsyncJsonStoreTestJsonContext : JsonSerializerContext
    {
    }

    [JsonSourceGenerationOptions(WriteIndented = true, PropertyNameCaseInsensitive = true)]
    [JsonSerializable(typeof(AsyncJsonStoreTestSamplePayload))]
    internal partial class AsyncJsonStoreIndentedTestJsonContext : JsonSerializerContext
    {
    }

    public sealed class AsyncJsonStoreTests : IDisposable
    {
        private readonly string _tempDir;

        public AsyncJsonStoreTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "IslandOS_Tests_" + Guid.NewGuid().ToString("N"));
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

        [Fact]
        public async Task ScheduleSave_CoalescesRapidConsecutiveWrites()
        {
            using var store = new AsyncJsonStore(
                defaultDebounceDelay: TimeSpan.FromMilliseconds(120),
                serializerContext: AsyncJsonStoreTestJsonContext.Default);
            string path = Path.Combine(_tempDir, "coalesce.json");

            for (int i = 1; i <= 50; i++)
            {
                store.ScheduleSave(path, new AsyncJsonStoreTestSamplePayload { Sequence = i, Value = $"v{i}" });
            }

            await Task.Delay(350);
            await store.FlushAllAsync(TimeSpan.FromSeconds(3));

            var loaded = await store.ReadAsync<AsyncJsonStoreTestSamplePayload>(path);
            Assert.NotNull(loaded);
            Assert.Equal(50, loaded.Sequence);
            Assert.Equal("v50", loaded.Value);
            Assert.True(store.CompletedWriteCount <= 2, $"Expected coalesced writes (<= 2), but got {store.CompletedWriteCount}");
        }

        [Fact]
        public async Task ScheduleSave_ConcurrentCallsPreserveLatestSnapshot()
        {
            using var store = new AsyncJsonStore(
                defaultDebounceDelay: TimeSpan.FromMilliseconds(20),
                serializerContext: AsyncJsonStoreTestJsonContext.Default);
            string path = Path.Combine(_tempDir, "concurrent.json");

            var tasks = Enumerable.Range(1, 24).Select(i => Task.Run(() =>
            {
                for (int j = 0; j < 10; j++)
                {
                    store.ScheduleSave(path, new AsyncJsonStoreTestSamplePayload { Sequence = i * 100 + j, Value = $"worker-{i}-{j}" });
                }
            })).ToArray();

            await Task.WhenAll(tasks);

            // Final authoritative write after all concurrent writers finish scheduling.
            store.ScheduleSave(path, new AsyncJsonStoreTestSamplePayload { Sequence = 99999, Value = "final-authoritative" });
            await store.FlushAllAsync(TimeSpan.FromSeconds(3));

            var loaded = await store.ReadAsync<AsyncJsonStoreTestSamplePayload>(path);
            Assert.NotNull(loaded);
            Assert.Equal(99999, loaded.Sequence);
            Assert.Equal("final-authoritative", loaded.Value);
        }

        [Fact]
        public async Task ScheduleSave_WritesAtomicallyWithoutLeavingTempFilesOrPartialJson()
        {
            using var store = new AsyncJsonStore(
                defaultDebounceDelay: TimeSpan.FromMilliseconds(5),
                serializerContext: AsyncJsonStoreTestJsonContext.Default);
            string path = Path.Combine(_tempDir, "atomic.json");

            // Seed initial valid file.
            store.ScheduleSave(path, new AsyncJsonStoreTestSamplePayload { Sequence = 0, Value = new string('A', 4096) });
            await store.FlushAllAsync(TimeSpan.FromSeconds(3));

            using var cts = new CancellationTokenSource();
            var readerTask = Task.Run(() =>
            {
                while (!cts.Token.IsCancellationRequested)
                {
                    try
                    {
                        string json = File.ReadAllText(path);
                        var parsed = JsonSerializer.Deserialize(json, AsyncJsonStoreTestJsonContext.Default.AsyncJsonStoreTestSamplePayload);
                        Assert.NotNull(parsed);
                        Assert.Equal(4096, parsed.Value.Length);
                    }
                    catch (IOException)
                    {
                        // Transient sharing/move race on raw File.ReadAllText is acceptable;
                        // what must NEVER happen is JsonException from partial/truncated content.
                    }
                }
            });

            for (int i = 1; i <= 25; i++)
            {
                char fill = (char)('A' + (i % 26));
                store.ScheduleSave(path, new AsyncJsonStoreTestSamplePayload { Sequence = i, Value = new string(fill, 4096) });
                await Task.Delay(10);
            }

            await store.FlushAllAsync(TimeSpan.FromSeconds(3));
            cts.Cancel();
            await readerTask;

            string[] tmpFiles = Directory.GetFiles(_tempDir, "*.tmp");
            Assert.Empty(tmpFiles);

            var finalPayload = await store.ReadAsync<AsyncJsonStoreTestSamplePayload>(path);
            Assert.NotNull(finalPayload);
            Assert.Equal(25, finalPayload.Sequence);
        }

        [Fact]
        public async Task FlushAllAsync_FlushesPendingDebouncedWritesImmediatelyOnShutdown()
        {
            // Very long debounce delay to prove FlushAllAsync bypasses waiting for debounce.
            using var store = new AsyncJsonStore(
                defaultDebounceDelay: TimeSpan.FromSeconds(30),
                serializerContext: AsyncJsonStoreTestJsonContext.Default);

            string[] paths =
            {
                Path.Combine(_tempDir, "settings.json"),
                Path.Combine(_tempDir, "tasks.json"),
                Path.Combine(_tempDir, "clipboard.json"),
                Path.Combine(_tempDir, "calendar.json"),
                Path.Combine(_tempDir, "shelf.json"),
                Path.Combine(_tempDir, "media_history.json")
            };

            for (int i = 0; i < paths.Length; i++)
            {
                store.ScheduleSave(paths[i], new AsyncJsonStoreTestSamplePayload { Sequence = i + 1, Value = Path.GetFileName(paths[i]) });
            }

            var sw = Stopwatch.StartNew();
            await store.FlushAllAsync(TimeSpan.FromSeconds(3));
            sw.Stop();

            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"FlushAllAsync took too long: {sw.Elapsed.TotalMilliseconds:F1}ms");

            for (int i = 0; i < paths.Length; i++)
            {
                Assert.True(File.Exists(paths[i]), $"Expected {paths[i]} to be flushed on shutdown");
                var loaded = await store.ReadAsync<AsyncJsonStoreTestSamplePayload>(paths[i]);
                Assert.NotNull(loaded);
                Assert.Equal(i + 1, loaded.Sequence);
            }
        }

        [Fact]
        public async Task FlushAll_SynchronousFlushDoesNotDeadlockWithCustomSyncContext()
        {
            using var store = new AsyncJsonStore(
                defaultDebounceDelay: TimeSpan.FromSeconds(30),
                serializerContext: AsyncJsonStoreTestJsonContext.Default);
            string path = Path.Combine(_tempDir, "sync_flush.json");

            var previousContext = SynchronizationContext.Current;
            try
            {
                // Simulate a non-pumping UI SynchronizationContext (like WinUI during Window.Closed).
                SynchronizationContext.SetSynchronizationContext(new BlockingSyncContext());
                store.ScheduleSave(path, new AsyncJsonStoreTestSamplePayload { Sequence = 42, Value = "window-closed" });
                store.FlushAll(TimeSpan.FromSeconds(3));
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previousContext);
            }

            var loaded = await store.ReadAsync<AsyncJsonStoreTestSamplePayload>(path);
            Assert.NotNull(loaded);
            Assert.Equal(42, loaded.Sequence);
            Assert.Equal("window-closed", loaded.Value);
        }

        [Fact]
        public async Task ReadAsync_ReturnsDefaultForMissingEmptyOrCorruptFile()
        {
            using var store = new AsyncJsonStore(serializerContext: AsyncJsonStoreTestJsonContext.Default);

            string missing = Path.Combine(_tempDir, "missing.json");
            Assert.Null(await store.ReadAsync<AsyncJsonStoreTestSamplePayload>(missing));

            string empty = Path.Combine(_tempDir, "empty.json");
            await File.WriteAllTextAsync(empty, "");
            Assert.Null(await store.ReadAsync<AsyncJsonStoreTestSamplePayload>(empty));

            string corrupt = Path.Combine(_tempDir, "corrupt.json");
            await File.WriteAllTextAsync(corrupt, "{not valid json");
            Assert.Null(await store.ReadAsync<AsyncJsonStoreTestSamplePayload>(corrupt));
        }

        [Fact]
        public async Task ReadAsync_EnforcesMaxBytesCap()
        {
            using var store = new AsyncJsonStore(serializerContext: AsyncJsonStoreTestJsonContext.Default);
            string path = Path.Combine(_tempDir, "capped.json");

            var payload = new AsyncJsonStoreTestSamplePayload { Sequence = 7, Value = new string('x', 512) };
            store.ScheduleSave(path, payload);
            await store.FlushAllAsync(TimeSpan.FromSeconds(3));

            long fileSize = new FileInfo(path).Length;
            Assert.True(fileSize > 128);

            // Exceeding maxBytes returns default(T).
            var rejected = await store.ReadAsync<AsyncJsonStoreTestSamplePayload>(path, maxBytes: fileSize - 1);
            Assert.Null(rejected);

            // Exactly at maxBytes succeeds.
            var accepted = await store.ReadAsync<AsyncJsonStoreTestSamplePayload>(path, maxBytes: fileSize);
            Assert.NotNull(accepted);
            Assert.Equal(7, accepted.Sequence);
            Assert.Equal(512, accepted.Value.Length);
        }

        [Fact]
        public async Task ScheduleSaveAndReadAsync_RespectPerCallSerializerOptions()
        {
            using var store = new AsyncJsonStore(
                defaultDebounceDelay: TimeSpan.FromMilliseconds(10),
                serializerContext: AsyncJsonStoreTestJsonContext.Default);
            string indentedPath = Path.Combine(_tempDir, "indented.json");
            string compactPath = Path.Combine(_tempDir, "compact.json");

            store.ScheduleSave(
                indentedPath,
                new AsyncJsonStoreTestSamplePayload { Sequence = 11, Value = "pretty" },
                serializerContext: AsyncJsonStoreIndentedTestJsonContext.Default);
            store.ScheduleSave(compactPath, new AsyncJsonStoreTestSamplePayload { Sequence = 12, Value = "compact" });
            await store.FlushAllAsync(TimeSpan.FromSeconds(3));

            string indentedJson = await File.ReadAllTextAsync(indentedPath);
            string compactJson = await File.ReadAllTextAsync(compactPath);
            Assert.Contains("\n", indentedJson);
            Assert.DoesNotContain("\n", compactJson);

            string lowerCasePath = Path.Combine(_tempDir, "lowercase.json");
            await File.WriteAllTextAsync(lowerCasePath, "{\"sequence\":99,\"value\":\"ci\"}");

            var loadedCaseInsensitive = await store.ReadAsync<AsyncJsonStoreTestSamplePayload>(
                lowerCasePath,
                serializerContext: AsyncJsonStoreIndentedTestJsonContext.Default);
            Assert.NotNull(loadedCaseInsensitive);
            Assert.Equal(99, loadedCaseInsensitive.Sequence);
            Assert.Equal("ci", loadedCaseInsensitive.Value);
        }

        [Fact]
        public async Task ScheduleSaveEncrypted_CoalescesEncryptsOffCallerThreadAndFlushesOnShutdown()
        {
            using var store = new AsyncJsonStore(
                defaultDebounceDelay: TimeSpan.FromSeconds(30),
                serializerContext: IslandOSJsonContext.Default);
            string path = Path.Combine(_tempDir, "clipboard_history.dat");

            int encryptCallCount = 0;
            int encryptThreadId = -1;

            static byte[] XorProtect(byte[] data)
            {
                byte[] copy = new byte[data.Length];
                for (int i = 0; i < data.Length; i++) copy[i] = (byte)(data[i] ^ 0x5A);
                return copy;
            }

            byte[] TrackingProtect(byte[] data)
            {
                Interlocked.Increment(ref encryptCallCount);
                Volatile.Write(ref encryptThreadId, Environment.CurrentManagedThreadId);
                return XorProtect(data);
            }

            // Schedule rapid consecutive snapshots from a dedicated thread to simulate the UI thread.
            int dedicatedCallerThreadId = -1;
            var uiThread = new Thread(() =>
            {
                dedicatedCallerThreadId = Environment.CurrentManagedThreadId;
                for (int i = 1; i <= 10; i++)
                {
                    var snapshot = new List<PersistedClipboardItem>
                    {
                        new PersistedClipboardItem
                        {
                            Id = $"clip-{i}",
                            Text = $"secret-copy-{i}",
                            SourceApp = "Notepad",
                            TimeString = "10:15",
                            IsPinned = false
                        }
                    };

                    store.ScheduleSaveEncrypted(
                        path,
                        snapshot,
                        IslandOSJsonContext.Default.ListPersistedClipboardItem,
                        protectFunc: TrackingProtect);
                }

                // Because debounce is 30s, encryption must not have executed synchronously on the caller thread.
                Assert.Equal(0, Volatile.Read(ref encryptCallCount));
            });
            uiThread.Start();
            uiThread.Join();

            // Flush via FlushAll (the shutdown path used on Window.Closed) so encryption executes off the caller thread.
            store.FlushAll(TimeSpan.FromSeconds(3));

            Assert.True(dedicatedCallerThreadId > 0);
            Assert.NotEqual(dedicatedCallerThreadId, Volatile.Read(ref encryptThreadId));
            Assert.Equal(1, Volatile.Read(ref encryptCallCount));
            Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));

            // Raw file on disk must not contain plaintext.
            string rawDiskText = await File.ReadAllTextAsync(path);
            Assert.DoesNotContain("secret-copy-10", rawDiskText);

            // Round-trip decrypt via ClipboardSecurityHelper.LoadEncryptedHistoryWithMigration.
            var loaded = ClipboardSecurityHelper.LoadEncryptedHistoryWithMigration<PersistedClipboardItem>(
                encryptedPath: path,
                legacyPlaintextPath: null,
                jsonTypeInfo: IslandOSJsonContext.Default.ListPersistedClipboardItem,
                protectFunc: XorProtect,
                unprotectFunc: XorProtect);

            Assert.Single(loaded);
            Assert.Equal("clip-10", loaded[0].Id);
            Assert.Equal("secret-copy-10", loaded[0].Text);
        }

        private sealed class BlockingSyncContext : SynchronizationContext
        {
            public override void Post(SendOrPostCallback d, object state)
            {
                // Intentionally never pumps to verify FlushAll never deadlocks waiting on caller context.
            }
        }
    }
}
