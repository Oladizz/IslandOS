using System;
using System.Collections.Generic;
using System.Globalization;

namespace IslandOS.UI
{
    public sealed record ScheduledMeetingEntry(
        string Id,
        DateTime Date,
        string Title,
        string TimeText,
        string MeetingUrl,
        bool IsAllDay = false,
        DateTime? ExplicitStartTime = null);

    public sealed record UpcomingMeetingAlert(
        string DedupeKey,
        string Title,
        DateTime StartTime,
        string MeetingUrl,
        string PlatformTag,
        int MinutesRemaining)
    {
        public bool HasValidMeetingUrl => CalendarMeetingHelper.TryParseAllowedMeetingUri(MeetingUrl, out _);
    }

    public sealed record MeetingCheckResult(
        IReadOnlyList<UpcomingMeetingAlert> AlertsToEmit,
        UpcomingMeetingAlert ActiveIndicator);

    /// <summary>
    /// Evaluates today's saved calendar events and cached Windows appointments for T-5 minute alerts
    /// and collapsed-pill upcoming-meeting indicators, deduplicating each meeting to a single alert.
    /// </summary>
    public sealed class UpcomingMeetingScheduler
    {
        public static readonly TimeSpan DefaultLeadWindow = TimeSpan.FromMinutes(5);

        private static readonly string[] SupportedTimeFormats =
        {
            "HH:mm",
            "H:mm",
            "h:mm tt",
            "hh:mm tt",
            "h:mmtt",
            "hh:mmtt",
            "HH:mm:ss",
            "H:mm:ss"
        };

        private readonly Dictionary<string, DateTime> _notifiedMeetingDates = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        public static bool TryParseEventStartTime(DateTime eventDate, string timeText, out DateTime startTime)
        {
            startTime = default;
            if (string.IsNullOrWhiteSpace(timeText))
            {
                return false;
            }

            string trimmed = timeText.Trim();
            if (trimmed.Equals("All day", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("All-day", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (DateTime.TryParseExact(
                    trimmed,
                    SupportedTimeFormats,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.NoCurrentDateDefault,
                    out DateTime parsedInvariant))
            {
                startTime = eventDate.Date + parsedInvariant.TimeOfDay;
                return true;
            }

            if (DateTime.TryParseExact(
                    trimmed,
                    SupportedTimeFormats,
                    CultureInfo.CurrentCulture,
                    DateTimeStyles.NoCurrentDateDefault,
                    out DateTime parsedCurrent))
            {
                startTime = eventDate.Date + parsedCurrent.TimeOfDay;
                return true;
            }

            if (TimeSpan.TryParse(trimmed, CultureInfo.InvariantCulture, out TimeSpan ts) &&
                ts >= TimeSpan.Zero && ts < TimeSpan.FromDays(1))
            {
                startTime = eventDate.Date + ts;
                return true;
            }

            return false;
        }

        public static string BuildDedupeKey(DateTime startTime, string id, string title)
        {
            string identity = !string.IsNullOrWhiteSpace(id)
                ? id.Trim()
                : (title ?? "").Trim().ToLowerInvariant();
            return $"{startTime:yyyy-MM-dd}|{startTime:HH:mm}|{identity}";
        }

        public MeetingCheckResult Evaluate(
            IEnumerable<ScheduledMeetingEntry> entries,
            DateTime now,
            TimeSpan? leadWindowOverride = null)
        {
            PruneOldKeys(now.Date);

            TimeSpan leadWindow = leadWindowOverride ?? DefaultLeadWindow;
            var alertsToEmit = new List<UpcomingMeetingAlert>();
            UpcomingMeetingAlert soonestIndicator = null;

            if (entries == null)
            {
                return new MeetingCheckResult(alertsToEmit, null);
            }

            var seenInPass = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var entry in entries)
            {
                if (entry == null || entry.IsAllDay)
                {
                    continue;
                }

                DateTime startTime;
                if (entry.ExplicitStartTime.HasValue)
                {
                    startTime = entry.ExplicitStartTime.Value;
                }
                else if (!TryParseEventStartTime(entry.Date, entry.TimeText, out startTime))
                {
                    continue;
                }

                if (startTime.Date != now.Date)
                {
                    continue;
                }

                TimeSpan remaining = startTime - now;
                if (remaining < TimeSpan.Zero || remaining > leadWindow)
                {
                    continue;
                }

                string title = string.IsNullOrWhiteSpace(entry.Title) ? "Upcoming Meeting" : entry.Title.Trim();
                string dedupeKey = BuildDedupeKey(startTime, entry.Id, title);
                if (!seenInPass.Add(dedupeKey))
                {
                    continue;
                }

                string validatedUrl = CalendarMeetingHelper.SanitizeMeetingUrl(entry.MeetingUrl);
                string platformTag = CalendarMeetingHelper.ExtractMeetingPlatformTag(validatedUrl);
                int minutesRemaining = Math.Max(0, (int)Math.Ceiling(remaining.TotalMinutes));

                var alert = new UpcomingMeetingAlert(
                    DedupeKey: dedupeKey,
                    Title: title,
                    StartTime: startTime,
                    MeetingUrl: validatedUrl,
                    PlatformTag: platformTag,
                    MinutesRemaining: minutesRemaining);

                if (soonestIndicator == null || alert.StartTime < soonestIndicator.StartTime)
                {
                    soonestIndicator = alert;
                }

                if (!_notifiedMeetingDates.ContainsKey(dedupeKey))
                {
                    _notifiedMeetingDates[dedupeKey] = startTime.Date;
                    alertsToEmit.Add(alert);
                }
            }

            alertsToEmit.Sort((a, b) => a.StartTime.CompareTo(b.StartTime));
            return new MeetingCheckResult(alertsToEmit, soonestIndicator);
        }

        public void ClearHistory()
        {
            _notifiedMeetingDates.Clear();
        }

        private void PruneOldKeys(DateTime today)
        {
            if (_notifiedMeetingDates.Count == 0)
            {
                return;
            }

            List<string> staleKeys = null;
            foreach (var kv in _notifiedMeetingDates)
            {
                if (kv.Value < today)
                {
                    staleKeys ??= new List<string>();
                    staleKeys.Add(kv.Key);
                }
            }

            if (staleKeys != null)
            {
                for (int i = 0; i < staleKeys.Count; i++)
                {
                    _notifiedMeetingDates.Remove(staleKeys[i]);
                }
            }
        }
    }
}
