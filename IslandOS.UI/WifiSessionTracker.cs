using System;
using System.Collections.Generic;
using System.Net.NetworkInformation;
using System.Threading.Tasks;
using Windows.Networking.Connectivity;

namespace IslandOS.UI
{
    /// <summary>
    /// Windows Wi-Fi session data collector combining exact Wireless80211 interface byte counters
    /// with WinRT ConnectionProfile.GetAttributedNetworkUsageAsync per-app usage attribution.
    /// </summary>
    public sealed class WifiSessionTracker
    {
        private readonly object _lock = new object();
        private readonly WifiSessionStateMachine _stateMachine = new WifiSessionStateMachine();
        private DateTime _lastAppQueryUtc = DateTime.MinValue;
        private bool _isQueryingApps;

        public void LoadPersistedState(PersistedWifiSessionState persisted)
        {
            if (persisted?.LastSession == null) return;
            lock (_lock)
            {
                _stateMachine.LoadLastSession(persisted.LastSession);
            }
        }

        public PersistedWifiSessionState ExportPersistedState()
        {
            lock (_lock)
            {
                return new PersistedWifiSessionState
                {
                    LastSession = _stateMachine.LastSession?.Clone()
                };
            }
        }

        public WifiSessionSnapshot SampleNow(bool isWifiConnected, string ssid)
        {
            var (rx, tx) = ReadWifiInterfaceTotals();
            bool isMetered = isWifiConnected && QueryIsMeteredWifi(ssid);
            lock (_lock)
            {
                return _stateMachine.OnSample(isWifiConnected, ssid, rx, tx, DateTime.UtcNow, isMetered);
            }
        }

        public WifiSessionSnapshot ResetCurrentSession()
        {
            var (rx, tx) = ReadWifiInterfaceTotals();
            lock (_lock)
            {
                _lastAppQueryUtc = DateTime.MinValue;
                return _stateMachine.ResetCurrentSession(rx, tx, DateTime.UtcNow);
            }
        }

        public WifiSessionSnapshot GetSnapshot()
        {
            lock (_lock)
            {
                return _stateMachine.BuildSnapshot();
            }
        }

        public async Task<WifiSessionSnapshot> RefreshPerAppUsageAsync(bool force = false)
        {
            string targetSsid;
            DateTime startUtc;
            DateTime endUtc;
            bool isCurrent;

            lock (_lock)
            {
                if (_isQueryingApps) return _stateMachine.BuildSnapshot();
                if (!force && (DateTime.UtcNow - _lastAppQueryUtc) < TimeSpan.FromSeconds(12))
                {
                    return _stateMachine.BuildSnapshot();
                }

                if (_stateMachine.CurrentSession != null)
                {
                    isCurrent = true;
                    targetSsid = _stateMachine.CurrentSession.Ssid;
                    startUtc = _stateMachine.CurrentSession.ConnectedAtUtc;
                    endUtc = DateTime.UtcNow;
                }
                else if (_stateMachine.LastSession != null)
                {
                    isCurrent = false;
                    targetSsid = _stateMachine.LastSession.Ssid;
                    startUtc = _stateMachine.LastSession.ConnectedAtUtc;
                    endUtc = _stateMachine.LastSession.EndedAtUtc ?? DateTime.UtcNow;
                }
                else
                {
                    return _stateMachine.BuildSnapshot();
                }

                // Wait at least 3 seconds after connect before querying SRUM
                if ((endUtc - startUtc).TotalSeconds < 3)
                {
                    return _stateMachine.BuildSnapshot();
                }

                _isQueryingApps = true;
                _lastAppQueryUtc = DateTime.UtcNow;
            }

            try
            {
                var ranked = await QueryAttributedAppsAsync(targetSsid, startUtc, endUtc).ConfigureAwait(false);
                lock (_lock)
                {
                    if (isCurrent)
                    {
                        _stateMachine.UpdateCurrentSessionApps(ranked);
                    }
                    else
                    {
                        _stateMachine.UpdateLastSessionAppsIfEmpty(ranked);
                    }
                    return _stateMachine.BuildSnapshot();
                }
            }
            catch
            {
                lock (_lock)
                {
                    return _stateMachine.BuildSnapshot();
                }
            }
            finally
            {
                lock (_lock)
                {
                    _isQueryingApps = false;
                }
            }
        }

        private static (long Rx, long Tx) ReadWifiInterfaceTotals()
        {
            long rx = 0;
            long tx = 0;
            try
            {
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.NetworkInterfaceType != NetworkInterfaceType.Wireless80211)
                        continue;
                    if (nic.OperationalStatus != OperationalStatus.Up)
                        continue;

                    string descLower = (nic.Description ?? "").ToLowerInvariant();
                    if (descLower.Contains("virtual") || descLower.Contains("wi-fi direct"))
                        continue;

                    try
                    {
                        var stats = nic.GetIPStatistics();
                        rx += Math.Max(0, stats.BytesReceived);
                        tx += Math.Max(0, stats.BytesSent);
                    }
                    catch { }
                }
            }
            catch { }

            return (rx, tx);
        }

        private static async Task<List<WifiSessionAppUsage>> QueryAttributedAppsAsync(
            string targetSsid,
            DateTime startUtc,
            DateTime endUtc)
        {
            ConnectionProfile profile = FindMatchingWlanProfile(targetSsid);
            if (profile == null) return new List<WifiSessionAppUsage>();

            if (endUtc <= startUtc) endUtc = startUtc.AddSeconds(1);

            var states = new NetworkUsageStates
            {
                Roaming = TriStates.DoNotCare,
                Shared = TriStates.DoNotCare
            };

            var rawUsages = await profile.GetAttributedNetworkUsageAsync(
                new DateTimeOffset(startUtc, TimeSpan.Zero),
                new DateTimeOffset(endUtc, TimeSpan.Zero),
                states);

            var entries = new List<WifiSessionAppUsage>();
            if (rawUsages != null)
            {
                foreach (var item in rawUsages)
                {
                    long rec = item.BytesReceived > (ulong)long.MaxValue ? long.MaxValue : (long)item.BytesReceived;
                    long snt = item.BytesSent > (ulong)long.MaxValue ? long.MaxValue : (long)item.BytesSent;
                    if (rec + snt <= 0) continue;

                    entries.Add(new WifiSessionAppUsage
                    {
                        AppName = WifiSessionFormatter.CleanAttributionAppName(item.AttributionName, item.AttributionId),
                        AttributionId = item.AttributionId ?? "",
                        BytesReceived = rec,
                        BytesSent = snt
                    });
                }
            }

            return WifiSessionFormatter.RankAndMergeApps(entries, maxCount: 6);
        }

        private static bool QueryIsMeteredWifi(string targetSsid)
        {
            try
            {
                ConnectionProfile profile = FindMatchingWlanProfile(targetSsid);
                ConnectionCost cost = profile?.GetConnectionCost();
                if (cost == null)
                {
                    return false;
                }

                return WifiSessionFormatter.IsMeteredConnectionCost(
                    (int)cost.NetworkCostType,
                    cost.Roaming,
                    cost.OverDataLimit,
                    cost.ApproachingDataLimit);
            }
            catch
            {
                return false;
            }
        }

        private static ConnectionProfile FindMatchingWlanProfile(string targetSsid)
        {
            try
            {
                var internet = NetworkInformation.GetInternetConnectionProfile();
                if (internet != null && internet.IsWlanConnectionProfile)
                {
                    string ssid = "";
                    try { ssid = internet.WlanConnectionProfileDetails?.GetConnectedSsid() ?? ""; } catch { }
                    if (string.IsNullOrWhiteSpace(ssid)) ssid = internet.ProfileName ?? "";

                    if (string.IsNullOrWhiteSpace(targetSsid) ||
                        string.Equals(ssid, targetSsid, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(internet.ProfileName, targetSsid, StringComparison.OrdinalIgnoreCase))
                    {
                        return internet;
                    }
                }

                ConnectionProfile fallbackWlan = null;
                var all = NetworkInformation.GetConnectionProfiles();
                if (all != null)
                {
                    foreach (var p in all)
                    {
                        if (p == null || !p.IsWlanConnectionProfile) continue;
                        fallbackWlan ??= p;
                        if (string.Equals(p.ProfileName, targetSsid, StringComparison.OrdinalIgnoreCase))
                        {
                            return p;
                        }
                        try
                        {
                            string s = p.WlanConnectionProfileDetails?.GetConnectedSsid();
                            if (!string.IsNullOrWhiteSpace(s) &&
                                string.Equals(s, targetSsid, StringComparison.OrdinalIgnoreCase))
                            {
                                return p;
                            }
                        }
                        catch { }
                    }
                }

                return fallbackWlan;
            }
            catch
            {
                return null;
            }
        }
    }
}
