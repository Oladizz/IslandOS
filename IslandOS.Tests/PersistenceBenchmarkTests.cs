using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using IslandOS.UI;
using Xunit;
using Xunit.Abstractions;

namespace IslandOS.Tests
{
    public sealed class PersistenceBenchmarkTests : IDisposable
    {
        private readonly ITestOutputHelper _output;
        private readonly string _tempDir;
        private readonly string _shelfFilesDir;
        private readonly string _clipboardImagesDir;

        public PersistenceBenchmarkTests(ITestOutputHelper output)
        {
            _output = output;
            _tempDir = Path.Combine(Path.GetTempPath(), "IslandOS_Bench_" + Guid.NewGuid().ToString("N"));
            _shelfFilesDir = Path.Combine(_tempDir, "shelf_targets");
            _clipboardImagesDir = Path.Combine(_tempDir, "clipboard_images");
            Directory.CreateDirectory(_tempDir);
            Directory.CreateDirectory(_shelfFilesDir);
            Directory.CreateDirectory(_clipboardImagesDir);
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

        // Mirror DTOs matching exact property names from IslandOS.UI/MainWindow.xaml.cs
        private sealed class PersistedSettingsDto
        {
            public bool ExpandOnClick { get; set; } = false;
            public bool SwitchTabsOnHover { get; set; } = true;
            public bool AutoNotification { get; set; } = true;
            public int CustomFocusMinutes { get; set; } = 25;
            public int CustomBreakMinutes { get; set; } = 5;
            public bool IsPositionLocked { get; set; } = true;
            public double CustomOffsetX { get; set; } = 0;
            public double CustomOffsetY { get; set; } = 8;
            public bool RamAlertEnabled { get; set; } = true;
            public int RamAlertThreshold { get; set; } = 80;
            public bool ShowSystemHuds { get; set; } = true;
            public bool ShowIdleMetrics { get; set; } = true;
            public string PreferredMusicApp { get; set; } = "Spotify";
        }

        private sealed class PersistedTaskItemDto
        {
            public string Id { get; set; }
            public string Title { get; set; }
            public string DueTimeText { get; set; }
            public DateTime CreatedAt { get; set; }
            public bool IsCompleted { get; set; }
            public bool Notified { get; set; }
        }

        private sealed class PersistedClipboardItemDto
        {
            public string Id { get; set; }
            public string Text { get; set; }
            public string SourceApp { get; set; }
            public string TimeString { get; set; }
            public bool IsPinned { get; set; }
            public bool IsMasked { get; set; }
            public bool IsImage { get; set; }
            public string ImagePath { get; set; }
            public string ImageDimensions { get; set; }
        }

        private sealed class PersistedCalendarEventDto
        {
            public string Id { get; set; }
            public DateTime Date { get; set; }
            public string Title { get; set; }
            public string TimeText { get; set; }
            public string MeetingUrl { get; set; }
        }

        private sealed class MediaHistoryItemDto
        {
            public string Title { get; set; } = "";
            public string Artist { get; set; } = "";
            public string AppName { get; set; } = "Spotify";
            public string ThumbnailPath { get; set; } = "";
            public DateTime PlayedAtUtc { get; set; } = DateTime.UtcNow;
        }

        [Fact]
        public async Task Benchmark_SeededPayloads_PostFixUiThreadPersistenceStaysUnder16ms()
        {
            string settingsPath = Path.Combine(_tempDir, "settings.json");
            string tasksPath = Path.Combine(_tempDir, "tasks.json");
            string clipboardPath = Path.Combine(_tempDir, "clipboard.json");
            string calendarPath = Path.Combine(_tempDir, "calendar.json");
            string shelfPath = Path.Combine(_tempDir, "shelf.json");
            string mediaPath = Path.Combine(_tempDir, "media_history.json");

            // Seed exact benchmark dataset: 500 tasks, 500 calendar events, 200 shelf paths, 100 clipboard items
            var settings = new PersistedSettingsDto { CustomFocusMinutes = 45, PreferredMusicApp = "Spotify" };

            var tasks = Enumerable.Range(0, 500).Select(i => new PersistedTaskItemDto
            {
                Id = Guid.NewGuid().ToString(),
                Title = $"Benchmark task #{i} - review quarterly roadmap and deliverables",
                DueTimeText = i % 3 == 0 ? "5:00 PM" : null,
                CreatedAt = DateTime.UtcNow.AddMinutes(-i),
                IsCompleted = i % 4 == 0,
                Notified = false
            }).ToList();

            var calendarEvents = Enumerable.Range(0, 500).Select(i => new PersistedCalendarEventDto
            {
                Id = Guid.NewGuid().ToString(),
                Date = DateTime.Today.AddDays(i % 60),
                Title = $"Engineering Sync #{i}",
                TimeText = $"{9 + (i % 8)}:00",
                MeetingUrl = $"https://meet.google.com/abc-defg-{i:D3}"
            }).ToList();

            var shelfPaths = new List<string>(200);
            for (int i = 0; i < 200; i++)
            {
                string filePath = Path.Combine(_shelfFilesDir, $"shelf_doc_{i:D3}.txt");
                await File.WriteAllTextAsync(filePath, $"shelf content {i}");
                shelfPaths.Add(filePath);
            }

            var clipboardItems = new List<PersistedClipboardItemDto>(100);
            for (int i = 0; i < 100; i++)
            {
                bool isImage = i < 25;
                string imgPath = "";
                if (isImage)
                {
                    imgPath = Path.Combine(_clipboardImagesDir, $"clip_{i:D3}.png");
                    await File.WriteAllBytesAsync(imgPath, new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
                }

                clipboardItems.Add(new PersistedClipboardItemDto
                {
                    Id = Guid.NewGuid().ToString(),
                    Text = isImage ? "" : $"Copied snippet #{i}: https://example.com/resource/{i}?token=abc123",
                    SourceApp = "Code",
                    TimeString = "10:15",
                    IsPinned = i < 5,
                    IsMasked = false,
                    IsImage = isImage,
                    ImagePath = imgPath,
                    ImageDimensions = isImage ? "1920x1080" : ""
                });
            }

            var mediaHistory = Enumerable.Range(0, 8).Select(i => new MediaHistoryItemDto
            {
                Title = $"Track {i}",
                Artist = $"Artist {i}",
                AppName = "Spotify",
                ThumbnailPath = "",
                PlayedAtUtc = DateTime.UtcNow.AddMinutes(-i * 5)
            }).ToList();

            await File.WriteAllTextAsync(settingsPath, JsonSerializer.Serialize(settings));
            await File.WriteAllTextAsync(tasksPath, JsonSerializer.Serialize(tasks));
            await File.WriteAllTextAsync(clipboardPath, JsonSerializer.Serialize(clipboardItems));
            await File.WriteAllTextAsync(calendarPath, JsonSerializer.Serialize(calendarEvents));
            await File.WriteAllTextAsync(shelfPath, JsonSerializer.Serialize(shelfPaths));
            await File.WriteAllTextAsync(mediaPath, JsonSerializer.Serialize(mediaHistory));

            // Warm up System.Text.Json reflection metadata before measuring steady-state UI blocking time.
            _ = JsonSerializer.Deserialize<PersistedSettingsDto>(await File.ReadAllTextAsync(settingsPath));
            _ = JsonSerializer.Deserialize<List<PersistedTaskItemDto>>(await File.ReadAllTextAsync(tasksPath));
            _ = JsonSerializer.Deserialize<List<PersistedClipboardItemDto>>(await File.ReadAllTextAsync(clipboardPath));
            _ = JsonSerializer.Deserialize<List<PersistedCalendarEventDto>>(await File.ReadAllTextAsync(calendarPath));
            _ = JsonSerializer.Deserialize<List<string>>(await File.ReadAllTextAsync(shelfPath));
            _ = JsonSerializer.Deserialize<List<MediaHistoryItemDto>>(await File.ReadAllTextAsync(mediaPath));

            // --- BEFORE: Synchronous UI-thread startup load + save (mirrors pre-fix MainWindow.xaml.cs) ---
            var swBeforeLoad = Stopwatch.StartNew();
            var syncSettings = File.Exists(settingsPath) ? JsonSerializer.Deserialize<PersistedSettingsDto>(File.ReadAllText(settingsPath)) : null;
            var syncTasks = File.Exists(tasksPath) ? JsonSerializer.Deserialize<List<PersistedTaskItemDto>>(File.ReadAllText(tasksPath)) : null;
            var syncClipboard = File.Exists(clipboardPath)
                ? JsonSerializer.Deserialize<List<PersistedClipboardItemDto>>(File.ReadAllText(clipboardPath))
                    .Where(i => !i.IsImage || (!string.IsNullOrWhiteSpace(i.ImagePath) && File.Exists(i.ImagePath)))
                    .ToList()
                : null;
            var syncShelf = File.Exists(shelfPath)
                ? JsonSerializer.Deserialize<List<string>>(File.ReadAllText(shelfPath))
                    .Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p))
                    .Distinct()
                    .ToList()
                : null;
            var syncCalendar = File.Exists(calendarPath) ? JsonSerializer.Deserialize<List<PersistedCalendarEventDto>>(File.ReadAllText(calendarPath)) : null;
            var syncMedia = File.Exists(mediaPath) ? JsonSerializer.Deserialize<List<MediaHistoryItemDto>>(File.ReadAllText(mediaPath)) : null;
            swBeforeLoad.Stop();

            var swBeforeSave = Stopwatch.StartNew();
            File.WriteAllText(settingsPath, JsonSerializer.Serialize(syncSettings));
            File.WriteAllText(tasksPath, JsonSerializer.Serialize(syncTasks));
            File.WriteAllText(clipboardPath, JsonSerializer.Serialize(syncClipboard));
            File.WriteAllText(calendarPath, JsonSerializer.Serialize(syncCalendar));
            File.WriteAllText(shelfPath, JsonSerializer.Serialize(syncShelf));
            File.WriteAllText(mediaPath, JsonSerializer.Serialize(syncMedia));
            swBeforeSave.Stop();

            // --- AFTER: AsyncJsonStore UI-thread startup kick-off + snapshot schedule ---
            using var store = new AsyncJsonStore(defaultDebounceDelay: TimeSpan.FromMilliseconds(50));

            var swAfterStartupUiThread = Stopwatch.StartNew();
            Task<PersistedSettingsDto> settingsLoadTask = store.ReadAsync<PersistedSettingsDto>(settingsPath);
            Task<List<PersistedTaskItemDto>> tasksLoadTask = store.ReadAsync<List<PersistedTaskItemDto>>(tasksPath);
            Task<List<PersistedClipboardItemDto>> clipboardLoadTask = Task.Run(async () =>
            {
                var items = await store.ReadAsync<List<PersistedClipboardItemDto>>(clipboardPath);
                return items?.Where(i => !i.IsImage || (!string.IsNullOrWhiteSpace(i.ImagePath) && File.Exists(i.ImagePath))).ToList();
            });
            Task<List<string>> shelfLoadTask = Task.Run(async () =>
            {
                var data = await store.ReadAsync<List<string>>(shelfPath);
                return data?.Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p)).Distinct().ToList();
            });
            Task<List<PersistedCalendarEventDto>> calendarLoadTask = store.ReadAsync<List<PersistedCalendarEventDto>>(calendarPath);
            Task<List<MediaHistoryItemDto>> mediaLoadTask = store.ReadAsync<List<MediaHistoryItemDto>>(mediaPath);
            swAfterStartupUiThread.Stop();

            await Task.WhenAll(settingsLoadTask, tasksLoadTask, clipboardLoadTask, shelfLoadTask, calendarLoadTask, mediaLoadTask);

            var loadedSettings = await settingsLoadTask;
            var loadedTasks = await tasksLoadTask;
            var loadedClipboard = await clipboardLoadTask;
            var loadedShelf = await shelfLoadTask;
            var loadedCalendar = await calendarLoadTask;
            var loadedMedia = await mediaLoadTask;

            Assert.Equal(500, loadedTasks.Count);
            Assert.Equal(500, loadedCalendar.Count);
            Assert.Equal(200, loadedShelf.Count);
            Assert.Equal(100, loadedClipboard.Count);
            Assert.Equal(8, loadedMedia.Count);

            var swAfterSaveUiThread = Stopwatch.StartNew();
            store.ScheduleSave(settingsPath, new PersistedSettingsDto
            {
                ExpandOnClick = loadedSettings.ExpandOnClick,
                SwitchTabsOnHover = loadedSettings.SwitchTabsOnHover,
                AutoNotification = loadedSettings.AutoNotification,
                CustomFocusMinutes = loadedSettings.CustomFocusMinutes,
                CustomBreakMinutes = loadedSettings.CustomBreakMinutes,
                IsPositionLocked = loadedSettings.IsPositionLocked,
                CustomOffsetX = loadedSettings.CustomOffsetX,
                CustomOffsetY = loadedSettings.CustomOffsetY,
                RamAlertEnabled = loadedSettings.RamAlertEnabled,
                RamAlertThreshold = loadedSettings.RamAlertThreshold,
                ShowSystemHuds = loadedSettings.ShowSystemHuds,
                ShowIdleMetrics = loadedSettings.ShowIdleMetrics,
                PreferredMusicApp = loadedSettings.PreferredMusicApp
            });
            store.ScheduleSave(tasksPath, loadedTasks.Select(t => new PersistedTaskItemDto
            {
                Id = t.Id, Title = t.Title, DueTimeText = t.DueTimeText,
                CreatedAt = t.CreatedAt, IsCompleted = t.IsCompleted, Notified = t.Notified
            }).ToList());
            store.ScheduleSave(clipboardPath, loadedClipboard.Select(c => new PersistedClipboardItemDto
            {
                Id = c.Id, Text = c.Text, SourceApp = c.SourceApp, TimeString = c.TimeString,
                IsPinned = c.IsPinned, IsMasked = c.IsMasked, IsImage = c.IsImage,
                ImagePath = c.ImagePath, ImageDimensions = c.ImageDimensions
            }).ToList());
            store.ScheduleSave(calendarPath, loadedCalendar.Select(e => new PersistedCalendarEventDto
            {
                Id = e.Id, Date = e.Date, Title = e.Title, TimeText = e.TimeText, MeetingUrl = e.MeetingUrl
            }).ToList());
            store.ScheduleSave(shelfPath, new List<string>(loadedShelf));
            store.ScheduleSave(mediaPath, loadedMedia.Select(m => new MediaHistoryItemDto
            {
                Title = m.Title, Artist = m.Artist, AppName = m.AppName,
                ThumbnailPath = m.ThumbnailPath, PlayedAtUtc = m.PlayedAtUtc
            }).ToList());
            swAfterSaveUiThread.Stop();

            await store.FlushAllAsync(TimeSpan.FromSeconds(5));

            _output.WriteLine($"BEFORE (sync UI thread) - Startup Load: {swBeforeLoad.Elapsed.TotalMilliseconds:F2} ms, Save All 6: {swBeforeSave.Elapsed.TotalMilliseconds:F2} ms");
            _output.WriteLine($"AFTER  (async UI thread) - Startup Kickoff: {swAfterStartupUiThread.Elapsed.TotalMilliseconds:F2} ms, Snapshot+Schedule All 6: {swAfterSaveUiThread.Elapsed.TotalMilliseconds:F2} ms");

            Assert.True(swAfterStartupUiThread.Elapsed.TotalMilliseconds < 16.0,
                $"Post-fix startup UI-thread blocking time exceeded 16ms: {swAfterStartupUiThread.Elapsed.TotalMilliseconds:F2} ms");
            Assert.True(swAfterSaveUiThread.Elapsed.TotalMilliseconds < 16.0,
                $"Post-fix save UI-thread blocking time exceeded 16ms: {swAfterSaveUiThread.Elapsed.TotalMilliseconds:F2} ms");
        }
    }
}
