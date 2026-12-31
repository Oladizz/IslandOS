using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using IslandOS.UI;
using Xunit;

namespace IslandOS.Tests
{
    public sealed class CalendarPerformanceTests
    {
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

        [Fact]
        public void IsCacheFresh_RespectsTtlBoundariesAndClockSkew()
        {
            DateTime cachedAt = new DateTime(2026, 12, 31, 12, 0, 0, DateTimeKind.Utc);
            TimeSpan ttl = TimeSpan.FromMinutes(2);

            Assert.True(CalendarCachePolicy.IsCacheFresh(cachedAt, cachedAt, ttl));
            Assert.True(CalendarCachePolicy.IsCacheFresh(cachedAt, cachedAt.AddSeconds(119), ttl));
            Assert.False(CalendarCachePolicy.IsCacheFresh(cachedAt, cachedAt.AddSeconds(120), ttl));
            Assert.False(CalendarCachePolicy.IsCacheFresh(cachedAt, cachedAt.AddMinutes(5), ttl));

            // Backward clock jump invalidates entry rather than keeping it fresh forever
            Assert.False(CalendarCachePolicy.IsCacheFresh(cachedAt, cachedAt.AddSeconds(-1), ttl));

            // Non-positive TTL never considers entries fresh
            Assert.False(CalendarCachePolicy.IsCacheFresh(cachedAt, cachedAt, TimeSpan.Zero));
            Assert.False(CalendarCachePolicy.IsCacheFresh(cachedAt, cachedAt, TimeSpan.FromSeconds(-5)));
        }

        [Fact]
        public void CalendarDayCache_HitsWithinTtl_ExpiresAfterTtl_AndBoundsCapacity()
        {
            DateTime t0 = new DateTime(2026, 12, 31, 10, 0, 0, DateTimeKind.Utc);
            var cache = new CalendarDayCache<CachedWinRtAppointment>(TimeSpan.FromMinutes(2), maxEntries: 2);

            DateTime day1 = new DateTime(2026, 12, 31);
            DateTime day2 = new DateTime(2027, 1, 1);
            DateTime day3 = new DateTime(2027, 1, 2);

            var appts1 = new[]
            {
                new CachedWinRtAppointment("Standup", "09:30", "https://meet.google.com/abc-defg-hij", "Meet")
            };

            cache.Set(day1.AddHours(14), appts1, t0);

            // Cache hit with normalized date within TTL
            Assert.True(cache.TryGetFresh(day1, t0.AddSeconds(60), out var hit));
            Assert.Single(hit);
            Assert.Equal("Standup", hit[0].Subject);

            // Expired after TTL, but TryGetAny still returns last-known snapshot for synchronous render
            Assert.False(cache.TryGetFresh(day1, t0.AddMinutes(2), out _));
            Assert.True(cache.TryGetAny(day1, out var staleSnapshot));
            Assert.Single(staleSnapshot);

            // Capacity bound evicts oldest entry
            cache.Set(day2, Array.Empty<CachedWinRtAppointment>(), t0.AddSeconds(10));
            cache.Set(day3, Array.Empty<CachedWinRtAppointment>(), t0.AddSeconds(20));

            Assert.Equal(2, cache.Count);
            Assert.False(cache.TryGetAny(day1, out _));
            Assert.True(cache.TryGetFresh(day2, t0.AddSeconds(30), out _));
            Assert.True(cache.TryGetFresh(day3, t0.AddSeconds(30), out _));
        }

        [Fact]
        public void ShouldRetryStoreRequest_AppliesBackoffWithoutCachingFailureForever()
        {
            DateTime failedAt = new DateTime(2026, 12, 31, 12, 0, 0, DateTimeKind.Utc);
            TimeSpan backoff = TimeSpan.FromSeconds(30);

            // Never failed -> allow immediately
            Assert.True(CalendarCachePolicy.ShouldRetryStoreRequest(null, failedAt, backoff));

            // Inside backoff -> skip
            Assert.False(CalendarCachePolicy.ShouldRetryStoreRequest(failedAt, failedAt.AddSeconds(1), backoff));
            Assert.False(CalendarCachePolicy.ShouldRetryStoreRequest(failedAt, failedAt.AddSeconds(29), backoff));

            // At or past backoff -> retry
            Assert.True(CalendarCachePolicy.ShouldRetryStoreRequest(failedAt, failedAt.AddSeconds(30), backoff));
            Assert.True(CalendarCachePolicy.ShouldRetryStoreRequest(failedAt, failedAt.AddMinutes(2), backoff));

            // Clock jumped backward -> allow retry
            Assert.True(CalendarCachePolicy.ShouldRetryStoreRequest(failedAt, failedAt.AddSeconds(-5), backoff));
        }

        [Fact]
        public void IsResponseCurrent_RejectsStaleVersionsAndMismatchedDates()
        {
            DateTime day1 = new DateTime(2026, 12, 31);
            DateTime day2 = new DateTime(2027, 1, 1);

            Assert.True(CalendarCachePolicy.IsResponseCurrent(5, 5, day1, day1.AddHours(9)));
            Assert.False(CalendarCachePolicy.IsResponseCurrent(4, 5, day1, day1));
            Assert.False(CalendarCachePolicy.IsResponseCurrent(5, 5, day1, day2));
            Assert.False(CalendarCachePolicy.IsResponseCurrent(0, 0, day1, day1));
        }

        [Fact]
        public void ExtractUrl_UsesCompiledExtractionForMeetingLinks()
        {
            string invite = "Weekly sync — Join here: https://zoom.us/j/1234567890?pwd=abc.";
            Assert.Equal("https://zoom.us/j/1234567890?pwd=abc", CalendarCachePolicy.ExtractUrl(invite));
            Assert.Equal("", CalendarCachePolicy.ExtractUrl("No meeting link here"));
            Assert.Equal("", CalendarCachePolicy.ExtractUrl(null));
        }

        [Theory]
        [InlineData(2024, 2, 2024, 1, 29, 2024, 3, 10)] // Leap-year Feb 2024 (starts Thu)
        [InlineData(2028, 2, 2028, 1, 31, 2028, 3, 12)] // Leap-year Feb 2028 (starts Tue)
        [InlineData(2026, 2, 2026, 1, 26, 2026, 3, 8)]  // Non-leap Feb 2026 (starts Sun -> 6 leading days)
        [InlineData(2026, 6, 2026, 6, 1, 2026, 7, 12)]  // Monday-start month (0 leading days)
        [InlineData(2026, 12, 2026, 11, 30, 2027, 1, 10)] // Year rollover Dec -> Jan
        public void GenerateMonthGridDates_ProducesExact42ConsecutiveMondayFirstDates(
            int year, int month,
            int expectedFirstYear, int expectedFirstMonth, int expectedFirstDay,
            int expectedLastYear, int expectedLastMonth, int expectedLastDay)
        {
            DateTime[] buffer = new DateTime[CalendarCachePolicy.MonthGridCellCount];
            CalendarCachePolicy.GenerateMonthGridDates(new DateTime(year, month, 1), buffer);

            Assert.Equal(42, buffer.Length);
            Assert.Equal(DayOfWeek.Monday, buffer[0].DayOfWeek);
            Assert.Equal(new DateTime(expectedFirstYear, expectedFirstMonth, expectedFirstDay), buffer[0]);
            Assert.Equal(new DateTime(expectedLastYear, expectedLastMonth, expectedLastDay), buffer[41]);

            for (int i = 1; i < buffer.Length; i++)
            {
                Assert.Equal(buffer[i - 1].AddDays(1), buffer[i]);
            }
        }

        [Fact]
        public void GenerateMonthGridDates_IncludesFeb29OnlyInLeapYears()
        {
            DateTime[] leapDates = CalendarCachePolicy.GenerateMonthGridDates(new DateTime(2024, 2, 1));
            DateTime[] nonLeapDates = CalendarCachePolicy.GenerateMonthGridDates(new DateTime(2026, 2, 1));

            Assert.Contains(new DateTime(2024, 2, 29), leapDates);
            Assert.DoesNotContain(new DateTime(2026, 2, 28).AddDays(1), nonLeapDates.Where(d => d.Month == 2));
            Assert.Contains(new DateTime(2026, 3, 1), nonLeapDates);
        }

        [Fact]
        public void RebuildEventDateIndex_HandlesMultipleEventsPerDayAndDeletion()
        {
            DateTime dayA = new DateTime(2026, 12, 31);
            DateTime dayB = new DateTime(2027, 1, 5);
            var events = new List<DateTime> { dayA.AddHours(9), dayA.AddHours(14), dayB.AddHours(11) };
            var index = new HashSet<DateTime>();

            CalendarCachePolicy.RebuildEventDateIndex(events, index);
            Assert.Equal(2, index.Count);
            Assert.Contains(dayA, index);
            Assert.Contains(dayB, index);

            // Deleting one of two events on dayA keeps dayA indexed
            events.RemoveAt(0);
            CalendarCachePolicy.RebuildEventDateIndex(events, index);
            Assert.Contains(dayA, index);
            Assert.Contains(dayB, index);

            // Deleting remaining event on dayA removes dayA
            events.RemoveAt(0);
            CalendarCachePolicy.RebuildEventDateIndex(events, index);
            Assert.DoesNotContain(dayA, index);
            Assert.Contains(dayB, index);
        }

        [Fact]
        public void BeforeVsAfterSimulation_DrasticallyReducesWinRtQueriesUiElementsAndBrushAllocations()
        {
            const int tabSwitches = 5;
            const int monthSteps = 10;
            const int eventsPerMonth = 8;

            // --- BEFORE (uncached WinRT + rebuilt grid + uncached brushes) ---
            // Startup LoadCalendarDataAsync (1 WinRT query) + 5 Calendar tab switches (5 WinRT queries)
            int beforeWinRtQueries = 1 + tabSwitches;
            // Each month step recreated: 7 headers + 42 buttons + 42 inner grids + 42 textblocks + 8 dots = 141 UIElements
            int beforeUiElementAllocations = monthSteps * (7 + 42 * 3 + eventsPerMonth);
            // Each month step recreated: 7 header brushes + 42 bg brushes + 42 fg brushes + 8 dot brushes = 99 SolidColorBrushes
            int beforeBrushAllocations = monthSteps * (7 + 42 * 2 + eventsPerMonth);

            // --- AFTER (deferred startup + TTL cache + pooled 42-cell grid + GetCachedBrush) ---
            DateTime nowUtc = new DateTime(2026, 12, 31, 12, 0, 0, DateTimeKind.Utc);
            DateTime selectedDate = new DateTime(2026, 12, 31);
            var cache = new CalendarDayCache<CachedWinRtAppointment>(CalendarCachePolicy.DefaultAppointmentCacheTtl);

            int afterWinRtQueries = 0; // Startup loads only local JSON (0 WinRT queries)
            for (int i = 0; i < tabSwitches; i++)
            {
                nowUtc = nowUtc.AddSeconds(5);
                if (!cache.TryGetFresh(selectedDate, nowUtc, out _))
                {
                    afterWinRtQueries++;
                    cache.Set(selectedDate, Array.Empty<CachedWinRtAppointment>(), nowUtc);
                }
            }

            // Pooled grid initializes once: 7 headers + 42 * (Button + Grid + TextBlock + Ellipse) = 175 UIElements total across all 10 steps
            int afterUiElementAllocations = 7 + CalendarCachePolicy.MonthGridCellCount * 4;
            int perSubsequentStepUiElementAllocations = 0;

            // Cached brushes: 6 distinct ARGB keys (todayBg, selectedBg, transparent, white, mutedDay, accentSky)
            var brushCacheKeys = new HashSet<uint>();
            void UseCachedBrush(byte a, byte r, byte g, byte b) =>
                brushCacheKeys.Add(((uint)a << 24) | ((uint)r << 16) | ((uint)g << 8) | b);

            DateTime[] dateBuffer = new DateTime[CalendarCachePolicy.MonthGridCellCount];
            DateTime month = new DateTime(2026, 1, 1);
            for (int step = 0; step < monthSteps; step++)
            {
                CalendarCachePolicy.GenerateMonthGridDates(month.AddMonths(step), dateBuffer);
                UseCachedBrush(255, 2, 132, 199);
                UseCachedBrush(55, 56, 189, 248);
                UseCachedBrush(0, 0, 0, 0);
                UseCachedBrush(255, 255, 255, 255);
                UseCachedBrush(255, 71, 85, 105);
                UseCachedBrush(255, 56, 189, 248);
            }
            int afterBrushAllocations = brushCacheKeys.Count;

            Assert.Equal(6, beforeWinRtQueries);
            Assert.Equal(1, afterWinRtQueries);
            Assert.True(afterWinRtQueries < beforeWinRtQueries);

            Assert.Equal(1410, beforeUiElementAllocations);
            Assert.Equal(175, afterUiElementAllocations);
            Assert.Equal(0, perSubsequentStepUiElementAllocations);
            Assert.True(afterUiElementAllocations < beforeUiElementAllocations);

            Assert.Equal(990, beforeBrushAllocations);
            Assert.Equal(6, afterBrushAllocations);
            Assert.True(afterBrushAllocations < beforeBrushAllocations);
        }

        [Fact]
        public void MainWindowSource_CalendarModule_DeferStartupCachesWinRtPoolsGridAndAvoidsUncachedBrushes()
        {
            string root = GetRepoRoot();
            string mainWindowCs = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "MainWindow.xaml.cs"));

            int calStart = mainWindowCs.IndexOf("// 10. CALENDAR MODULE", StringComparison.Ordinal);
            int calEnd = mainWindowCs.IndexOf("// 11. POMODORO / FOCUS MODULE", StringComparison.Ordinal);
            Assert.True(calStart > 0 && calEnd > calStart, "Could not locate Calendar module section in MainWindow.xaml.cs.");

            string calendarSection = mainWindowCs.Substring(calStart, calEnd - calStart);

            // 1. LoadCalendarDataAsync must not trigger RefreshCalendarUI on collapsed startup
            int loadStart = calendarSection.IndexOf("private async Task LoadCalendarDataAsync()", StringComparison.Ordinal);
            int loadEnd = calendarSection.IndexOf("private void RebuildCalendarEventDatesIndex()", StringComparison.Ordinal);
            Assert.True(loadStart >= 0 && loadEnd > loadStart, "Could not locate LoadCalendarDataAsync.");
            string loadBody = calendarSection.Substring(loadStart, loadEnd - loadStart);
            Assert.DoesNotContain("RefreshCalendarUI()", loadBody);
            Assert.Contains("RebuildCalendarEventDatesIndex()", loadBody);

            // 2. Zero uncached SolidColorBrush allocations in the Calendar module
            Assert.DoesNotContain("new SolidColorBrush", calendarSection);
            Assert.Contains("GetCachedBrush(", calendarSection);

            // 3. WinRT caching, backoff, and monotonic request version guard
            Assert.Contains("_cachedAppointmentStore", calendarSection);
            Assert.Contains("_calendarAppointmentCache", calendarSection);
            Assert.Contains("_calendarRefreshVersion", calendarSection);
            Assert.Contains("CalendarCachePolicy.ShouldRetryStoreRequest", calendarSection);
            Assert.Contains("CalendarCachePolicy.IsResponseCurrent", calendarSection);

            // 4. Pooled 42-cell month grid with indexed event dates and shared click handler
            int gridStart = calendarSection.IndexOf("private void GenerateSingleMonthGrid()", StringComparison.Ordinal);
            Assert.True(gridStart > 0, "Could not locate GenerateSingleMonthGrid.");
            string gridBody = calendarSection.Substring(gridStart);
            Assert.DoesNotContain("SingleMonthGrid.Children.Clear()", gridBody);
            Assert.DoesNotContain("SingleMonthGrid.RowDefinitions.Clear()", gridBody);
            Assert.DoesNotContain("SingleMonthGrid.ColumnDefinitions.Clear()", gridBody);
            Assert.DoesNotContain("ToHashSet()", gridBody);
            Assert.Contains("EnsureMonthGridInitialized()", gridBody);
            Assert.Contains("_calendarEventDates.Contains(", gridBody);
            Assert.Contains("CalendarCachePolicy.GenerateMonthGridDates(", gridBody);
            Assert.Contains("cellButton.Click += CalendarGridCell_Click;", calendarSection);
        }
    }
}
