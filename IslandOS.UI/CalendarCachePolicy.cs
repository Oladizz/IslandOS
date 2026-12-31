using System;
using System.Collections.Generic;

namespace IslandOS.UI
{
    /// <summary>
    /// Immutable cached projection of a WinRT calendar appointment.
    /// Avoids retaining WinRT COM proxies or re-running URL extraction across renders.
    /// </summary>
    public sealed class CachedWinRtAppointment
    {
        public CachedWinRtAppointment(string subject, string timeText, string meetingUrl, string tagText)
        {
            Subject = subject ?? "";
            TimeText = string.IsNullOrWhiteSpace(timeText) ? "All day" : timeText;
            MeetingUrl = meetingUrl ?? "";
            TagText = tagText ?? "";
        }

        public string Subject { get; }
        public string TimeText { get; }
        public string MeetingUrl { get; }
        public string TagText { get; }
    }

    /// <summary>
    /// Pure C# cache TTL policy, request-version validation, compiled URL extraction,
    /// event date indexing, and 42-cell Monday-first month grid date generation.
    /// </summary>
    public static class CalendarCachePolicy
    {
        public static readonly TimeSpan DefaultAppointmentCacheTtl = TimeSpan.FromMinutes(2);
        public static readonly TimeSpan DefaultStoreRetryBackoff = TimeSpan.FromSeconds(30);
        public const int DefaultMaxCachedDates = 64;

        public const int MonthGridColumns = 7;
        public const int MonthGridDayRows = 6;
        public const int MonthGridTotalRows = 7;
        public const int MonthGridCellCount = MonthGridColumns * MonthGridDayRows;

        public static readonly string[] WeekdayHeaders = { "Mo", "Tu", "We", "Th", "Fr", "Sa", "Su" };

        private static readonly string[] DayNumberStrings =
        {
            "", "1", "2", "3", "4", "5", "6", "7", "8", "9", "10",
            "11", "12", "13", "14", "15", "16", "17", "18", "19", "20",
            "21", "22", "23", "24", "25", "26", "27", "28", "29", "30", "31"
        };

        /// <summary>
        /// Returns a pre-allocated string for day numbers 1..31 to avoid per-cell allocations.
        /// </summary>
        public static string FormatDayNumber(int day)
        {
            if (day >= 1 && day < DayNumberStrings.Length)
            {
                return DayNumberStrings[day];
            }

            return day.ToString();
        }

        /// <summary>
        /// Returns true when a cached entry recorded at <paramref name="cachedAtUtc"/> is still
        /// within <paramref name="ttl"/> at <paramref name="nowUtc"/>.
        /// </summary>
        public static bool IsCacheFresh(DateTime cachedAtUtc, DateTime nowUtc, TimeSpan ttl)
        {
            if (ttl <= TimeSpan.Zero)
            {
                return false;
            }

            TimeSpan elapsed = nowUtc - cachedAtUtc;
            return elapsed >= TimeSpan.Zero && elapsed < ttl;
        }

        /// <summary>
        /// Returns true when WinRT AppointmentStore acquisition should be attempted.
        /// Avoids caching failures forever while preventing tight retry loops on every click.
        /// </summary>
        public static bool ShouldRetryStoreRequest(DateTime? lastFailureUtc, DateTime nowUtc, TimeSpan retryBackoff)
        {
            if (!lastFailureUtc.HasValue)
            {
                return true;
            }

            if (retryBackoff <= TimeSpan.Zero)
            {
                return true;
            }

            TimeSpan elapsed = nowUtc - lastFailureUtc.Value;
            return elapsed < TimeSpan.Zero || elapsed >= retryBackoff;
        }

        /// <summary>
        /// Guards async WinRT completions against out-of-order updates caused by rapid day/tab switches.
        /// </summary>
        public static bool IsResponseCurrent(
            long requestVersion,
            long latestVersion,
            DateTime requestedDate,
            DateTime currentSelectedDate)
        {
            return requestVersion > 0
                && requestVersion == latestVersion
                && requestedDate.Date == currentSelectedDate.Date;
        }

        /// <summary>
        /// Extracts the first allowed HTTPS meeting URL using the compiled regex in CalendarMeetingHelper.
        /// </summary>
        public static string ExtractUrl(string text)
        {
            return CalendarMeetingHelper.ExtractUrl(text);
        }

        /// <summary>
        /// Computes the Monday-first start date for the 6-week (42-cell) calendar grid of <paramref name="month"/>.
        /// </summary>
        public static DateTime ComputeMonthGridStartDate(DateTime month)
        {
            DateTime firstDay = new DateTime(month.Year, month.Month, 1);
            int startDow = (int)firstDay.DayOfWeek;
            if (startDow == 0)
            {
                startDow = 7;
            }

            return firstDay.AddDays(-(startDow - 1));
        }

        /// <summary>
        /// Populates <paramref name="destination"/> (length >= 42) with all 42 dates for <paramref name="month"/>
        /// without allocating a new array.
        /// </summary>
        public static void GenerateMonthGridDates(DateTime month, DateTime[] destination)
        {
            if (destination == null)
            {
                throw new ArgumentNullException(nameof(destination));
            }

            if (destination.Length < MonthGridCellCount)
            {
                throw new ArgumentException(
                    $"Destination buffer must have at least {MonthGridCellCount} elements.",
                    nameof(destination));
            }

            DateTime current = ComputeMonthGridStartDate(month);
            for (int i = 0; i < MonthGridCellCount; i++)
            {
                destination[i] = current;
                current = current.AddDays(1);
            }
        }

        /// <summary>
        /// Allocates and returns the 42 dates for the Monday-first month grid of <paramref name="month"/>.
        /// </summary>
        public static DateTime[] GenerateMonthGridDates(DateTime month)
        {
            var dates = new DateTime[MonthGridCellCount];
            GenerateMonthGridDates(month, dates);
            return dates;
        }

        /// <summary>
        /// Rebuilds <paramref name="target"/> in place with the normalized local event dates.
        /// </summary>
        public static void RebuildEventDateIndex(IEnumerable<DateTime> eventDates, HashSet<DateTime> target)
        {
            if (target == null)
            {
                throw new ArgumentNullException(nameof(target));
            }

            target.Clear();
            if (eventDates == null)
            {
                return;
            }

            foreach (DateTime date in eventDates)
            {
                target.Add(date.Date);
            }
        }
    }

    /// <summary>
    /// Bounded, TTL-aware per-date cache for WinRT calendar appointments.
    /// </summary>
    public sealed class CalendarDayCache<T>
    {
        private readonly struct CacheEntry
        {
            public CacheEntry(IReadOnlyList<T> items, DateTime cachedAtUtc)
            {
                Items = items;
                CachedAtUtc = cachedAtUtc;
            }

            public IReadOnlyList<T> Items { get; }
            public DateTime CachedAtUtc { get; }
        }

        private readonly Dictionary<DateTime, CacheEntry> _entries = new Dictionary<DateTime, CacheEntry>();
        private readonly TimeSpan _ttl;
        private readonly int _maxEntries;

        public CalendarDayCache(TimeSpan ttl, int maxEntries = CalendarCachePolicy.DefaultMaxCachedDates)
        {
            _ttl = ttl;
            _maxEntries = Math.Max(1, maxEntries);
        }

        public int Count => _entries.Count;

        public bool TryGetFresh(DateTime date, DateTime nowUtc, out IReadOnlyList<T> items)
        {
            DateTime key = date.Date;
            if (_entries.TryGetValue(key, out CacheEntry entry) &&
                CalendarCachePolicy.IsCacheFresh(entry.CachedAtUtc, nowUtc, _ttl))
            {
                items = entry.Items;
                return true;
            }

            items = null;
            return false;
        }

        public bool TryGetAny(DateTime date, out IReadOnlyList<T> items)
        {
            DateTime key = date.Date;
            if (_entries.TryGetValue(key, out CacheEntry entry))
            {
                items = entry.Items;
                return true;
            }

            items = null;
            return false;
        }

        public void Set(DateTime date, IReadOnlyList<T> items, DateTime nowUtc)
        {
            DateTime key = date.Date;
            IReadOnlyList<T> safeItems = items ?? Array.Empty<T>();

            if (!_entries.ContainsKey(key) && _entries.Count >= _maxEntries)
            {
                EvictOldest();
            }

            _entries[key] = new CacheEntry(safeItems, nowUtc);
        }

        public void Clear()
        {
            _entries.Clear();
        }

        private void EvictOldest()
        {
            bool hasOldest = false;
            DateTime oldestKey = default;
            DateTime oldestTimestamp = DateTime.MaxValue;

            foreach (var kvp in _entries)
            {
                if (!hasOldest || kvp.Value.CachedAtUtc < oldestTimestamp)
                {
                    hasOldest = true;
                    oldestKey = kvp.Key;
                    oldestTimestamp = kvp.Value.CachedAtUtc;
                }
            }

            if (hasOldest)
            {
                _entries.Remove(oldestKey);
            }
        }
    }
}
