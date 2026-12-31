using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace IslandOS.UI
{
    public sealed class WifiSessionAppUsage
    {
        public string AppName { get; set; } = "";
        public long BytesReceived { get; set; }
        public long BytesSent { get; set; }
        public long TotalBytes => Math.Max(0, BytesReceived) + Math.Max(0, BytesSent);
        public double SharePercent { get; set; }
        public string FormattedTotal => WifiSessionFormatter.FormatBytes(TotalBytes);
        public string FormattedBreakdown => $"↓ {WifiSessionFormatter.FormatBytes(BytesReceived)}  ↑ {WifiSessionFormatter.FormatBytes(BytesSent)}";
    }

    public sealed class WifiSessionRecord
    {
        public string Ssid { get; set; } = "Wi-Fi";
        public DateTime ConnectedAtUtc { get; set; }
        public DateTime? EndedAtUtc { get; set; }
        public long BytesReceived { get; set; }
        public long BytesSent { get; set; }
        public List<WifiSessionAppUsage> TopApps { get; set; } = new List<WifiSessionAppUsage>();

        public long TotalBytes => Math.Max(0, BytesReceived) + Math.Max(0, BytesSent);

        public WifiSessionRecord Clone()
        {
            return new WifiSessionRecord
            {
                Ssid = Ssid,
                ConnectedAtUtc = ConnectedAtUtc,
                EndedAtUtc = EndedAtUtc,
                BytesReceived = BytesReceived,
                BytesSent = BytesSent,
                TopApps = TopApps?.Select(a => new WifiSessionAppUsage
                {
                    AppName = a.AppName,
                    BytesReceived = a.BytesReceived,
                    BytesSent = a.BytesSent,
                    SharePercent = a.SharePercent
                }).ToList() ?? new List<WifiSessionAppUsage>()
            };
        }
    }

    public sealed class PersistedWifiSessionState
    {
        public WifiSessionRecord LastSession { get; set; }
    }

    public sealed class WifiSessionSnapshot
    {
        public bool IsConnected { get; init; }
        public bool HasData => ActiveRecord != null;
        public WifiSessionRecord ActiveRecord { get; init; }
        public WifiSessionRecord LastSession { get; init; }
        public bool SessionJustFinalized { get; init; }
    }

    public static class WifiSessionFormatter
    {
        public static string FormatBytes(long bytes)
        {
            if (bytes < 0) bytes = 0;
            if (bytes >= 1024L * 1024L * 1024L)
            {
                return string.Format(CultureInfo.InvariantCulture, "{0:F2} GB", bytes / (1024.0 * 1024.0 * 1024.0));
            }
            if (bytes >= 1024L * 1024L)
            {
                return string.Format(CultureInfo.InvariantCulture, "{0:F1} MB", bytes / (1024.0 * 1024.0));
            }
            if (bytes >= 1024L)
            {
                return string.Format(CultureInfo.InvariantCulture, "{0:F0} KB", bytes / 1024.0);
            }
            return string.Format(CultureInfo.InvariantCulture, "{0} B", bytes);
        }

        public static string FormatDuration(TimeSpan duration)
        {
            if (duration < TimeSpan.Zero) duration = TimeSpan.Zero;
            if (duration.TotalMinutes < 1) return "<1m";
            if (duration.TotalHours < 1) return $"{(int)duration.TotalMinutes}m";
            int hours = (int)duration.TotalHours;
            int mins = duration.Minutes;
            return mins > 0 ? $"{hours}h {mins}m" : $"{hours}h";
        }

        public static string CleanAttributionAppName(string attributionName, string attributionId)
        {
            string candidate = (attributionName ?? "").Trim();
            if (string.IsNullOrWhiteSpace(candidate))
            {
                candidate = (attributionId ?? "").Trim();
            }

            if (string.IsNullOrWhiteSpace(candidate))
            {
                return "System / Other";
            }

            // If it looks like a Windows file path, extract a clean friendly name
            if (candidate.Contains('\\') || candidate.Contains('/'))
            {
                try
                {
                    string fileName = Path.GetFileName(candidate);
                    if (!string.IsNullOrWhiteSpace(fileName))
                    {
                        return DataGuardAppResolver.GetFriendlyAppName(candidate);
                    }
                }
                catch { }
            }

            if (candidate.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                return DataGuardAppResolver.GetFriendlyAppName(candidate);
            }

            return candidate;
        }

        public static List<WifiSessionAppUsage> RankAndMergeApps(IEnumerable<WifiSessionAppUsage> rawEntries, int maxCount = 6)
        {
            if (rawEntries == null) return new List<WifiSessionAppUsage>();

            var merged = new Dictionary<string, WifiSessionAppUsage>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in rawEntries)
            {
                if (entry == null || entry.TotalBytes <= 0) continue;
                string name = string.IsNullOrWhiteSpace(entry.AppName) ? "System / Other" : entry.AppName.Trim();
                if (!merged.TryGetValue(name, out var existing))
                {
                    merged[name] = new WifiSessionAppUsage
                    {
                        AppName = name,
                        BytesReceived = Math.Max(0, entry.BytesReceived),
                        BytesSent = Math.Max(0, entry.BytesSent)
                    };
                }
                else
                {
                    existing.BytesReceived += Math.Max(0, entry.BytesReceived);
                    existing.BytesSent += Math.Max(0, entry.BytesSent);
                }
            }

            var ranked = merged.Values
                .OrderByDescending(a => a.TotalBytes)
                .Take(Math.Max(1, maxCount))
                .ToList();

            long maxBytes = ranked.Count > 0 ? Math.Max(1L, ranked[0].TotalBytes) : 1L;
            foreach (var app in ranked)
            {
                app.SharePercent = Math.Clamp((app.TotalBytes * 100.0) / maxBytes, 4.0, 100.0);
            }

            return ranked;
        }

        public static bool AppUsageEquals(WifiSessionAppUsage a, WifiSessionAppUsage b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null) return false;
            return string.Equals(a.AppName, b.AppName, StringComparison.Ordinal)
                && a.BytesReceived == b.BytesReceived
                && a.BytesSent == b.BytesSent
                && Math.Abs(a.SharePercent - b.SharePercent) < 0.0001;
        }

        public static bool SyncAppsCollection(IList<WifiSessionAppUsage> target, IReadOnlyList<WifiSessionAppUsage> source)
        {
            if (target == null) return false;

            int sourceCount = source?.Count ?? 0;
            if (sourceCount == 0)
            {
                if (target.Count == 0) return false;
                target.Clear();
                return true;
            }

            if (target.Count == sourceCount)
            {
                bool allMatch = true;
                for (int i = 0; i < sourceCount; i++)
                {
                    if (!AppUsageEquals(target[i], source[i]))
                    {
                        allMatch = false;
                        break;
                    }
                }

                if (allMatch) return false;
            }

            bool changed = false;
            int sharedCount = Math.Min(target.Count, sourceCount);
            for (int i = 0; i < sharedCount; i++)
            {
                if (!AppUsageEquals(target[i], source[i]))
                {
                    target[i] = source[i];
                    changed = true;
                }
            }

            for (int i = sharedCount; i < sourceCount; i++)
            {
                target.Add(source[i]);
                changed = true;
            }

            for (int i = target.Count - 1; i >= sourceCount; i--)
            {
                target.RemoveAt(i);
                changed = true;
            }

            return changed;
        }
    }

    /// <summary>
    /// Pure cross-platform state machine that tracks data used during the current Wi-Fi session
    /// and preserves the last completed Wi-Fi session when disconnected.
    /// </summary>
    public sealed class WifiSessionStateMachine
    {
        private WifiSessionRecord _currentSession;
        private WifiSessionRecord _lastSession;
        private long _prevNicRx;
        private long _prevNicTx;
        private bool _hasNicBaseline;

        public WifiSessionRecord CurrentSession => _currentSession;
        public WifiSessionRecord LastSession => _lastSession;
        public bool IsConnected => _currentSession != null;

        public void LoadLastSession(WifiSessionRecord persistedLast)
        {
            if (persistedLast != null && _lastSession == null)
            {
                _lastSession = persistedLast.Clone();
            }
        }

        public WifiSessionSnapshot OnSample(
            bool isWifiConnected,
            string ssid,
            long nicBytesReceived,
            long nicBytesSent,
            DateTime nowUtc)
        {
            long rx = Math.Max(0, nicBytesReceived);
            long tx = Math.Max(0, nicBytesSent);
            string cleanSsid = string.IsNullOrWhiteSpace(ssid) ? "Wi-Fi" : ssid.Trim();
            bool finalized = false;

            if (isWifiConnected)
            {
                bool switchedSsid = _currentSession != null &&
                                    !string.Equals(_currentSession.Ssid, cleanSsid, StringComparison.OrdinalIgnoreCase);

                if (switchedSsid)
                {
                    _currentSession.EndedAtUtc = nowUtc;
                    _lastSession = _currentSession.Clone();
                    _currentSession = null;
                    _hasNicBaseline = false;
                    finalized = true;
                }

                if (_currentSession == null)
                {
                    _currentSession = new WifiSessionRecord
                    {
                        Ssid = cleanSsid,
                        ConnectedAtUtc = nowUtc,
                        BytesReceived = 0,
                        BytesSent = 0,
                        TopApps = new List<WifiSessionAppUsage>()
                    };
                    _prevNicRx = rx;
                    _prevNicTx = tx;
                    _hasNicBaseline = true;
                }
                else
                {
                    if (_hasNicBaseline)
                    {
                        long dRx = rx >= _prevNicRx ? (rx - _prevNicRx) : rx;
                        long dTx = tx >= _prevNicTx ? (tx - _prevNicTx) : tx;
                        _currentSession.BytesReceived += dRx;
                        _currentSession.BytesSent += dTx;
                    }
                    _prevNicRx = rx;
                    _prevNicTx = tx;
                    _hasNicBaseline = true;
                }
            }
            else if (_currentSession != null)
            {
                // Flush one final delta if adapter still reported higher counters before going down
                if (_hasNicBaseline)
                {
                    if (rx > _prevNicRx) _currentSession.BytesReceived += (rx - _prevNicRx);
                    if (tx > _prevNicTx) _currentSession.BytesSent += (tx - _prevNicTx);
                }

                _currentSession.EndedAtUtc = nowUtc;
                _lastSession = _currentSession.Clone();
                _currentSession = null;
                _hasNicBaseline = false;
                finalized = true;
            }

            return BuildSnapshot(finalized);
        }

        public void UpdateCurrentSessionApps(List<WifiSessionAppUsage> rankedApps)
        {
            if (_currentSession == null) return;
            _currentSession.TopApps = rankedApps ?? new List<WifiSessionAppUsage>();
        }

        public void UpdateLastSessionAppsIfEmpty(List<WifiSessionAppUsage> rankedApps)
        {
            if (_lastSession == null || rankedApps == null || rankedApps.Count == 0) return;
            _lastSession.TopApps = rankedApps;
        }

        public WifiSessionSnapshot ResetCurrentSession(long nicBytesReceived, long nicBytesSent, DateTime nowUtc)
        {
            if (_currentSession != null)
            {
                _currentSession.ConnectedAtUtc = nowUtc;
                _currentSession.BytesReceived = 0;
                _currentSession.BytesSent = 0;
                _currentSession.TopApps = new List<WifiSessionAppUsage>();
                _prevNicRx = Math.Max(0, nicBytesReceived);
                _prevNicTx = Math.Max(0, nicBytesSent);
                _hasNicBaseline = true;
            }
            return BuildSnapshot(false);
        }

        public WifiSessionSnapshot BuildSnapshot(bool finalized = false)
        {
            return new WifiSessionSnapshot
            {
                IsConnected = _currentSession != null,
                ActiveRecord = (_currentSession ?? _lastSession)?.Clone(),
                LastSession = _lastSession?.Clone(),
                SessionJustFinalized = finalized
            };
        }
    }
}
