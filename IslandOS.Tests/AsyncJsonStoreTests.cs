using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using IslandOS.UI;
using Xunit;

namespace IslandOS.Tests
{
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

        private sealed class SamplePayload
        {
            public int Sequence { get; set; }
            public string Value { get; set; } = "";
        }

        [Fact]
        public async Task ScheduleSave_CoalescesRapidConsecutiveWrites()
        {
            using var store = new AsyncJsonStore(defaultDebounceDelay: TimeSpan.FromMilliseconds(120));
            string path = Path.Combine(_tempDir, "coalesce.json");

            for (int i = 1; i <= 50; i++)
            {
                store.ScheduleSave(path, new SamplePayload { Sequence = i, Value = $"v{i}" });
            }

            await Task.Delay(350);
            await store.FlushAllAsync(TimeSpan.FromSeconds(3));

            var loaded = await store.ReadAsync<SamplePayload>(path);
            Assert.NotNull(loaded);
            Assert.Equal(50, loaded.Sequence);
            Assert.Equal("v50", loaded.Value);
            Assert.True(store.CompletedWriteCount <= 2, $"Expected coalesced writes (<= 2), but got {store.CompletedWriteCount}");
        }

        [Fact]
        public async Task ScheduleSave_ConcurrentCallsPreserveLatestSnapshot()
        {
            using var store = new AsyncJsonStore(defaultDebounceDelay: TimeSpan.FromMilliseconds(20));
            string path = Path.Combine(_tempDir, "concurrent.json");

            var tasks = Enumerable.Range(1, 24).Select(i => Task.Run(() =>
            {
                for (int j = 0; j < 10; j++)
                {
                    store.ScheduleSave(path, new SamplePayload { Sequence = i * 100 + j, Value = $"worker-{i}-{j}" });
                }
            })).ToArray();

            await Task.WhenAll(tasks);

            // Final authoritative write after all concurrent writers finish scheduling.
            store.ScheduleSave(path, new SamplePayload { Sequence = 99999, Value = "final-authoritative" });
            await store.FlushAllAsync(TimeSpan.FromSeconds(3));

            var loaded = await store.ReadAsync<SamplePayload>(path);
            Assert.NotNull(loaded);
            Assert.Equal(99999, loaded.Sequence);
            Assert.Equal("final-authoritative", loaded.Value);
        }

        [Fact]
        public async Task ScheduleSave_WritesAtomicallyWithoutLeavingTempFilesOrPartialJson()
        {
            using var store = new AsyncJsonStore(defaultDebounceDelay: TimeSpan.FromMilliseconds(5));
            string path = Path.Combine(_tempDir, "atomic.json");

            // Seed initial valid file.
            store.ScheduleSave(path, new SamplePayload { Sequence = 0, Value = new string('A', 4096) });
            await store.FlushAllAsync(TimeSpan.FromSeconds(3));

            using var cts = new CancellationTokenSource();
            var readerTask = Task.Run(() =>
            {
                while (!cts.Token.IsCancellationRequested)
                {
                    try
                    {
                        string json = File.ReadAllText(path);
                        var parsed = JsonSerializer.Deserialize<SamplePayload>(json);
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
                store.ScheduleSave(path, new SamplePayload { Sequence = i, Value = new string(fill, 4096) });
                await Task.Delay(10);
            }

            await store.FlushAllAsync(TimeSpan.FromSeconds(3));
            cts.Cancel();
            await readerTask;

            string[] tmpFiles = Directory.GetFiles(_tempDir, "*.tmp");
            Assert.Empty(tmpFiles);

            var finalPayload = await store.ReadAsync<SamplePayload>(path);
            Assert.NotNull(finalPayload);
            Assert.Equal(25, finalPayload.Sequence);
        }

        [Fact]
        public async Task FlushAllAsync_FlushesPendingDebouncedWritesImmediatelyOnShutdown()
        {
            // Very long debounce delay to prove FlushAllAsync bypasses waiting for debounce.
            using var store = new AsyncJsonStore(defaultDebounceDelay: TimeSpan.FromSeconds(30));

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
                store.ScheduleSave(paths[i], new SamplePayload { Sequence = i + 1, Value = Path.GetFileName(paths[i]) });
            }

            var sw = Stopwatch.StartNew();
            await store.FlushAllAsync(TimeSpan.FromSeconds(3));
            sw.Stop();

            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"FlushAllAsync took too long: {sw.Elapsed.TotalMilliseconds:F1}ms");

            for (int i = 0; i < paths.Length; i++)
            {
                Assert.True(File.Exists(paths[i]), $"Expected {paths[i]} to be flushed on shutdown");
                var loaded = await store.ReadAsync<SamplePayload>(paths[i]);
                Assert.NotNull(loaded);
                Assert.Equal(i + 1, loaded.Sequence);
            }
        }

        [Fact]
        public async Task FlushAll_SynchronousFlushDoesNotDeadlockWithCustomSyncContext()
        {
            using var store = new AsyncJsonStore(defaultDebounceDelay: TimeSpan.FromSeconds(30));
            string path = Path.Combine(_tempDir, "sync_flush.json");

            var previousContext = SynchronizationContext.Current;
            try
            {
                // Simulate a non-pumping UI SynchronizationContext (like WinUI during Window.Closed).
                SynchronizationContext.SetSynchronizationContext(new BlockingSyncContext());
                store.ScheduleSave(path, new SamplePayload { Sequence = 42, Value = "window-closed" });
                store.FlushAll(TimeSpan.FromSeconds(3));
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previousContext);
            }

            var loaded = await store.ReadAsync<SamplePayload>(path);
            Assert.NotNull(loaded);
            Assert.Equal(42, loaded.Sequence);
            Assert.Equal("window-closed", loaded.Value);
        }

        [Fact]
        public async Task ReadAsync_ReturnsDefaultForMissingEmptyOrCorruptFile()
        {
            using var store = new AsyncJsonStore();

            string missing = Path.Combine(_tempDir, "missing.json");
            Assert.Null(await store.ReadAsync<SamplePayload>(missing));

            string empty = Path.Combine(_tempDir, "empty.json");
            await File.WriteAllTextAsync(empty, "");
            Assert.Null(await store.ReadAsync<SamplePayload>(empty));

            string corrupt = Path.Combine(_tempDir, "corrupt.json");
            await File.WriteAllTextAsync(corrupt, "{not valid json");
            Assert.Null(await store.ReadAsync<SamplePayload>(corrupt));
        }

        [Fact]
        public async Task ReadAsync_EnforcesMaxBytesCap()
        {
            using var store = new AsyncJsonStore();
            string path = Path.Combine(_tempDir, "capped.json");

            var payload = new SamplePayload { Sequence = 7, Value = new string('x', 512) };
            store.ScheduleSave(path, payload);
            await store.FlushAllAsync(TimeSpan.FromSeconds(3));

            long fileSize = new FileInfo(path).Length;
            Assert.True(fileSize > 128);

            // Exceeding maxBytes returns default(T).
            var rejected = await store.ReadAsync<SamplePayload>(path, maxBytes: fileSize - 1);
            Assert.Null(rejected);

            // Exactly at maxBytes succeeds.
            var accepted = await store.ReadAsync<SamplePayload>(path, maxBytes: fileSize);
            Assert.NotNull(accepted);
            Assert.Equal(7, accepted.Sequence);
            Assert.Equal(512, accepted.Value.Length);
        }

        [Fact]
        public async Task ScheduleSaveAndReadAsync_RespectPerCallSerializerOptions()
        {
            using var store = new AsyncJsonStore(defaultDebounceDelay: TimeSpan.FromMilliseconds(10));
            string indentedPath = Path.Combine(_tempDir, "indented.json");
            string compactPath = Path.Combine(_tempDir, "compact.json");

            var indentedOptions = new JsonSerializerOptions
            {
                WriteIndented = true,
                PropertyNameCaseInsensitive = true
            };

            store.ScheduleSave(indentedPath, new SamplePayload { Sequence = 11, Value = "pretty" }, serializerOptions: indentedOptions);
            store.ScheduleSave(compactPath, new SamplePayload { Sequence = 12, Value = "compact" });
            await store.FlushAllAsync(TimeSpan.FromSeconds(3));

            string indentedJson = await File.ReadAllTextAsync(indentedPath);
            string compactJson = await File.ReadAllTextAsync(compactPath);
            Assert.Contains("\n", indentedJson);
            Assert.DoesNotContain("\n", compactJson);

            string lowerCasePath = Path.Combine(_tempDir, "lowercase.json");
            await File.WriteAllTextAsync(lowerCasePath, "{\"sequence\":99,\"value\":\"ci\"}");

            var loadedCaseInsensitive = await store.ReadAsync<SamplePayload>(
                lowerCasePath,
                serializerOptions: indentedOptions);
            Assert.NotNull(loadedCaseInsensitive);
            Assert.Equal(99, loadedCaseInsensitive.Sequence);
            Assert.Equal("ci", loadedCaseInsensitive.Value);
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
