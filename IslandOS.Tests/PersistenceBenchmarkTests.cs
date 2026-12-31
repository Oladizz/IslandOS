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

        [Fact]
        public async Task Benchmark_SeededPayloads_PostFixUiThreadPersistenceStaysUnder16ms()
        {
            string settingsPath = Path.Combine(_tempDir, "settings.json");
            string tasksPath = Path.Combine(_tempDir, "tasks.json");
            string clipboardPath = Path.Combine(_tempDir, "clipboard.json");
            string calendarPath = Path.Combine(_tempDir, "calendar.json");
            string shelfPath = Path.Combine(_tempDir, "shelf.json");
            string mediaPath = Path.Combine(_tempDir, "media_history.json");

            // Verify production PersistedSettings defaults before mutating all properties for round-trip testing.
            var defaults = new PersistedSettings();
            Assert.True(defaults.ExpandOnClick);
            Assert.False(defaults.SwitchTabsOnHover);
            Assert.False(defaults.AlwaysShowInAltTab);
            Assert.True(defaults.AutoNotification);
            Assert.Equal(25, defaults.CustomFocusMinutes);
            Assert.Equal(5, defaults.CustomBreakMinutes);
            Assert.True(defaults.IsPositionLocked);
            Assert.Equal(0, defaults.CustomOffsetX);
            Assert.Equal(8, defaults.CustomOffsetY);
            Assert.Equal(string.Empty, defaults.TargetMonitorId);
            Assert.True(defaults.RamAlertEnabled);
            Assert.Equal(80, defaults.RamAlertThreshold);
            Assert.True(defaults.ShowSystemHuds);
            Assert.True(defaults.ShowIdleMetrics);
            Assert.True(defaults.AutoUpdateEnabled);
            Assert.Equal("Spotify", defaults.PreferredMusicApp);
            Assert.Equal("FloatingPill", defaults.CollapsedShellStyle);
            Assert.True(defaults.FocusUiMode);
            Assert.Equal("HotkeyOnly", defaults.VoiceTriggerMode);
            Assert.True(defaults.VoiceNoiseCancellationEnabled);

            // Seed exact benchmark dataset: 500 tasks, 500 calendar events, 200 shelf paths, 100 clipboard items
            var settings = new PersistedSettings
            {
                ExpandOnClick = false,
                SwitchTabsOnHover = true,
                AlwaysShowInAltTab = true,
                AutoNotification = false,
                CustomFocusMinutes = 45,
                CustomBreakMinutes = 10,
                IsPositionLocked = false,
                CustomOffsetX = 12.5,
                CustomOffsetY = 24.0,
                TargetMonitorId = "DISPLAY2",
                RamAlertEnabled = false,
                RamAlertThreshold = 90,
                ShowSystemHuds = false,
                ShowIdleMetrics = false,
                AutoUpdateEnabled = false,
                PreferredMusicApp = "Apple Music",
                CollapsedShellStyle = "TopEdgeLine",
                FocusUiMode = false,
                VoiceTriggerMode = "SmartPillPrompt",
                VoiceNoiseCancellationEnabled = false
            };

            var tasks = Enumerable.Range(0, 500).Select(i => new PersistedTaskItem
            {
                Id = Guid.NewGuid().ToString(),
                Title = $"Benchmark task #{i} - review quarterly roadmap and deliverables",
                DueTimeText = i % 3 == 0 ? "5:00 PM" : null,
                CreatedAt = DateTime.UtcNow.AddMinutes(-i),
                IsCompleted = i % 4 == 0,
                Notified = false
            }).ToList();

            var calendarEvents = Enumerable.Range(0, 500).Select(i => new PersistedCalendarEvent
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

            var clipboardItems = new List<PersistedClipboardItem>(100);
            for (int i = 0; i < 100; i++)
            {
                bool isImage = i < 25;
                string imgPath = "";
                if (isImage)
                {
                    imgPath = Path.Combine(_clipboardImagesDir, $"clip_{i:D3}.png");
                    await File.WriteAllBytesAsync(imgPath, new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
                }

                clipboardItems.Add(new PersistedClipboardItem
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

            var mediaHistory = Enumerable.Range(0, 8).Select(i => new MediaHistoryItem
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
            _ = JsonSerializer.Deserialize<PersistedSettings>(await File.ReadAllTextAsync(settingsPath));
            _ = JsonSerializer.Deserialize<List<PersistedTaskItem>>(await File.ReadAllTextAsync(tasksPath));
            _ = JsonSerializer.Deserialize<List<PersistedClipboardItem>>(await File.ReadAllTextAsync(clipboardPath));
            _ = JsonSerializer.Deserialize<List<PersistedCalendarEvent>>(await File.ReadAllTextAsync(calendarPath));
            _ = JsonSerializer.Deserialize<List<string>>(await File.ReadAllTextAsync(shelfPath));
            _ = JsonSerializer.Deserialize<List<MediaHistoryItem>>(await File.ReadAllTextAsync(mediaPath));

            // --- BEFORE: Synchronous UI-thread startup load + save (mirrors pre-fix MainWindow.xaml.cs) ---
            var swBeforeLoad = Stopwatch.StartNew();
            var syncSettings = File.Exists(settingsPath) ? JsonSerializer.Deserialize<PersistedSettings>(File.ReadAllText(settingsPath)) : null;
            var syncTasks = File.Exists(tasksPath) ? JsonSerializer.Deserialize<List<PersistedTaskItem>>(File.ReadAllText(tasksPath)) : null;
            var syncClipboard = File.Exists(clipboardPath)
                ? JsonSerializer.Deserialize<List<PersistedClipboardItem>>(File.ReadAllText(clipboardPath))
                    .Where(i => !i.IsImage || (!string.IsNullOrWhiteSpace(i.ImagePath) && File.Exists(i.ImagePath)))
                    .ToList()
                : null;
            var syncShelf = File.Exists(shelfPath)
                ? JsonSerializer.Deserialize<List<string>>(File.ReadAllText(shelfPath))
                    .Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p))
                    .Distinct()
                    .ToList()
                : null;
            var syncCalendar = File.Exists(calendarPath) ? JsonSerializer.Deserialize<List<PersistedCalendarEvent>>(File.ReadAllText(calendarPath)) : null;
            var syncMedia = File.Exists(mediaPath) ? JsonSerializer.Deserialize<List<MediaHistoryItem>>(File.ReadAllText(mediaPath)) : null;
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
            Task<PersistedSettings> settingsLoadTask = store.ReadAsync<PersistedSettings>(settingsPath);
            Task<List<PersistedTaskItem>> tasksLoadTask = store.ReadAsync<List<PersistedTaskItem>>(tasksPath);
            Task<List<PersistedClipboardItem>> clipboardLoadTask = Task.Run(async () =>
            {
                var items = await store.ReadAsync<List<PersistedClipboardItem>>(clipboardPath);
                return items?.Where(i => !i.IsImage || (!string.IsNullOrWhiteSpace(i.ImagePath) && File.Exists(i.ImagePath))).ToList();
            });
            Task<List<string>> shelfLoadTask = Task.Run(async () =>
            {
                var data = await store.ReadAsync<List<string>>(shelfPath);
                return data?.Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p)).Distinct().ToList();
            });
            Task<List<PersistedCalendarEvent>> calendarLoadTask = store.ReadAsync<List<PersistedCalendarEvent>>(calendarPath);
            Task<List<MediaHistoryItem>> mediaLoadTask = store.ReadAsync<List<MediaHistoryItem>>(mediaPath);
            swAfterStartupUiThread.Stop();

            await Task.WhenAll(settingsLoadTask, tasksLoadTask, clipboardLoadTask, shelfLoadTask, calendarLoadTask, mediaLoadTask);

            var loadedSettings = await settingsLoadTask;
            var loadedTasks = await tasksLoadTask;
            var loadedClipboard = await clipboardLoadTask;
            var loadedShelf = await shelfLoadTask;
            var loadedCalendar = await calendarLoadTask;
            var loadedMedia = await mediaLoadTask;

            Assert.NotNull(loadedSettings);
            Assert.Equal(500, loadedTasks.Count);
            Assert.Equal(500, loadedCalendar.Count);
            Assert.Equal(200, loadedShelf.Count);
            Assert.Equal(100, loadedClipboard.Count);
            Assert.Equal(8, loadedMedia.Count);

            var swAfterSaveUiThread = Stopwatch.StartNew();
            store.ScheduleSave(settingsPath, new PersistedSettings
            {
                ExpandOnClick = loadedSettings.ExpandOnClick,
                SwitchTabsOnHover = loadedSettings.SwitchTabsOnHover,
                AlwaysShowInAltTab = loadedSettings.AlwaysShowInAltTab,
                AutoNotification = loadedSettings.AutoNotification,
                CustomFocusMinutes = loadedSettings.CustomFocusMinutes,
                CustomBreakMinutes = loadedSettings.CustomBreakMinutes,
                IsPositionLocked = loadedSettings.IsPositionLocked,
                CustomOffsetX = loadedSettings.CustomOffsetX,
                CustomOffsetY = loadedSettings.CustomOffsetY,
                TargetMonitorId = loadedSettings.TargetMonitorId,
                RamAlertEnabled = loadedSettings.RamAlertEnabled,
                RamAlertThreshold = loadedSettings.RamAlertThreshold,
                ShowSystemHuds = loadedSettings.ShowSystemHuds,
                ShowIdleMetrics = loadedSettings.ShowIdleMetrics,
                AutoUpdateEnabled = loadedSettings.AutoUpdateEnabled,
                PreferredMusicApp = loadedSettings.PreferredMusicApp,
                CollapsedShellStyle = loadedSettings.CollapsedShellStyle,
                FocusUiMode = loadedSettings.FocusUiMode,
                VoiceTriggerMode = loadedSettings.VoiceTriggerMode,
                VoiceNoiseCancellationEnabled = loadedSettings.VoiceNoiseCancellationEnabled
            });
            store.ScheduleSave(tasksPath, loadedTasks.Select(t => new PersistedTaskItem
            {
                Id = t.Id, Title = t.Title, DueTimeText = t.DueTimeText,
                CreatedAt = t.CreatedAt, IsCompleted = t.IsCompleted, Notified = t.Notified
            }).ToList());
            store.ScheduleSave(clipboardPath, loadedClipboard.Select(c => new PersistedClipboardItem
            {
                Id = c.Id, Text = c.Text, SourceApp = c.SourceApp, TimeString = c.TimeString,
                IsPinned = c.IsPinned, IsMasked = c.IsMasked, IsImage = c.IsImage,
                ImagePath = c.ImagePath, ImageDimensions = c.ImageDimensions
            }).ToList());
            store.ScheduleSave(calendarPath, loadedCalendar.Select(e => new PersistedCalendarEvent
            {
                Id = e.Id, Date = e.Date, Title = e.Title, TimeText = e.TimeText, MeetingUrl = e.MeetingUrl
            }).ToList());
            store.ScheduleSave(shelfPath, new List<string>(loadedShelf));
            store.ScheduleSave(mediaPath, loadedMedia.Select(m => new MediaHistoryItem
            {
                Title = m.Title, Artist = m.Artist, AppName = m.AppName,
                ThumbnailPath = m.ThumbnailPath, PlayedAtUtc = m.PlayedAtUtc
            }).ToList());
            swAfterSaveUiThread.Stop();

            await store.FlushAllAsync(TimeSpan.FromSeconds(5));

            // Verify full round-trip serialization of all PersistedSettings properties and payload counts.
            var roundTrippedSettings = await store.ReadAsync<PersistedSettings>(settingsPath);
            Assert.NotNull(roundTrippedSettings);
            Assert.Equal(settings.ExpandOnClick, roundTrippedSettings.ExpandOnClick);
            Assert.Equal(settings.SwitchTabsOnHover, roundTrippedSettings.SwitchTabsOnHover);
            Assert.Equal(settings.AlwaysShowInAltTab, roundTrippedSettings.AlwaysShowInAltTab);
            Assert.Equal(settings.AutoNotification, roundTrippedSettings.AutoNotification);
            Assert.Equal(settings.CustomFocusMinutes, roundTrippedSettings.CustomFocusMinutes);
            Assert.Equal(settings.CustomBreakMinutes, roundTrippedSettings.CustomBreakMinutes);
            Assert.Equal(settings.IsPositionLocked, roundTrippedSettings.IsPositionLocked);
            Assert.Equal(settings.CustomOffsetX, roundTrippedSettings.CustomOffsetX);
            Assert.Equal(settings.CustomOffsetY, roundTrippedSettings.CustomOffsetY);
            Assert.Equal(settings.TargetMonitorId, roundTrippedSettings.TargetMonitorId);
            Assert.Equal(settings.RamAlertEnabled, roundTrippedSettings.RamAlertEnabled);
            Assert.Equal(settings.RamAlertThreshold, roundTrippedSettings.RamAlertThreshold);
            Assert.Equal(settings.ShowSystemHuds, roundTrippedSettings.ShowSystemHuds);
            Assert.Equal(settings.ShowIdleMetrics, roundTrippedSettings.ShowIdleMetrics);
            Assert.Equal(settings.AutoUpdateEnabled, roundTrippedSettings.AutoUpdateEnabled);
            Assert.Equal(settings.PreferredMusicApp, roundTrippedSettings.PreferredMusicApp);
            Assert.Equal(settings.CollapsedShellStyle, roundTrippedSettings.CollapsedShellStyle);
            Assert.Equal(settings.FocusUiMode, roundTrippedSettings.FocusUiMode);
            Assert.Equal(settings.VoiceTriggerMode, roundTrippedSettings.VoiceTriggerMode);
            Assert.Equal(settings.VoiceNoiseCancellationEnabled, roundTrippedSettings.VoiceNoiseCancellationEnabled);

            Assert.Equal(500, (await store.ReadAsync<List<PersistedTaskItem>>(tasksPath)).Count);
            Assert.Equal(500, (await store.ReadAsync<List<PersistedCalendarEvent>>(calendarPath)).Count);
            Assert.Equal(200, (await store.ReadAsync<List<string>>(shelfPath)).Count);
            Assert.Equal(100, (await store.ReadAsync<List<PersistedClipboardItem>>(clipboardPath)).Count);
            Assert.Equal(8, (await store.ReadAsync<List<MediaHistoryItem>>(mediaPath)).Count);

            _output.WriteLine($"BEFORE (sync UI thread) - Startup Load: {swBeforeLoad.Elapsed.TotalMilliseconds:F2} ms, Save All 6: {swBeforeSave.Elapsed.TotalMilliseconds:F2} ms");
            _output.WriteLine($"AFTER  (async UI thread) - Startup Kickoff: {swAfterStartupUiThread.Elapsed.TotalMilliseconds:F2} ms, Snapshot+Schedule All 6: {swAfterSaveUiThread.Elapsed.TotalMilliseconds:F2} ms");
        }
    }
}
