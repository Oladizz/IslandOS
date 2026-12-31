using System;
using System.IO;
using IslandOS.UI;
using Xunit;

namespace IslandOS.Tests
{
    public sealed class WifiSessionTests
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
        public void SessionLifecycle_TracksCurrentAndFreezesLastOnDisconnect()
        {
            var sm = new WifiSessionStateMachine();
            var t0 = new DateTime(2026, 12, 30, 10, 0, 0, DateTimeKind.Utc);

            // Connect to HomeWiFi with baseline 100 MB rx / 20 MB tx
            var s1 = sm.OnSample(true, "HomeWiFi", 100_000_000, 20_000_000, t0);
            Assert.True(s1.IsConnected);
            Assert.Equal("HomeWiFi", s1.ActiveRecord.Ssid);
            Assert.Equal(0, s1.ActiveRecord.TotalBytes);

            // Use 5 MB down and 1 MB up
            var s2 = sm.OnSample(true, "HomeWiFi", 105_000_000, 21_000_000, t0.AddMinutes(5));
            Assert.True(s2.IsConnected);
            Assert.Equal(5_000_000, s2.ActiveRecord.BytesReceived);
            Assert.Equal(1_000_000, s2.ActiveRecord.BytesSent);
            Assert.Equal(6_000_000, s2.ActiveRecord.TotalBytes);

            // Disconnect -> freezes as LastSession and ActiveRecord now shows that last session
            var s3 = sm.OnSample(false, "", 105_500_000, 21_200_000, t0.AddMinutes(8));
            Assert.False(s3.IsConnected);
            Assert.True(s3.SessionJustFinalized);
            Assert.NotNull(s3.ActiveRecord);
            Assert.Equal("HomeWiFi", s3.ActiveRecord.Ssid);
            Assert.Equal(6_700_000, s3.ActiveRecord.TotalBytes);
            Assert.Equal(t0.AddMinutes(8), s3.ActiveRecord.EndedAtUtc);
        }

        [Fact]
        public void SwitchingSsid_FinalizesPreviousSessionAndStartsFreshSession()
        {
            var sm = new WifiSessionStateMachine();
            var t0 = new DateTime(2026, 12, 30, 10, 0, 0, DateTimeKind.Utc);

            sm.OnSample(true, "OfficeWiFi", 10_000, 2_000, t0);
            sm.OnSample(true, "OfficeWiFi", 50_000, 12_000, t0.AddMinutes(2));

            var switched = sm.OnSample(true, "Hotspot5G", 50_000, 12_000, t0.AddMinutes(3));
            Assert.True(switched.IsConnected);
            Assert.True(switched.SessionJustFinalized);
            Assert.Equal("Hotspot5G", switched.ActiveRecord.Ssid);
            Assert.Equal(0, switched.ActiveRecord.TotalBytes);
            Assert.NotNull(switched.LastSession);
            Assert.Equal("OfficeWiFi", switched.LastSession.Ssid);
            Assert.Equal(50_000, switched.LastSession.TotalBytes);
        }

        [Fact]
        public void ResetCurrentSession_ZeroesCountersWithoutLosingConnection()
        {
            var sm = new WifiSessionStateMachine();
            var t0 = new DateTime(2026, 12, 30, 10, 0, 0, DateTimeKind.Utc);

            sm.OnSample(true, "MyWiFi", 1_000, 500, t0);
            sm.OnSample(true, "MyWiFi", 11_000, 2_500, t0.AddMinutes(1));

            var reset = sm.ResetCurrentSession(11_000, 2_500, t0.AddMinutes(2));
            Assert.True(reset.IsConnected);
            Assert.Equal(0, reset.ActiveRecord.TotalBytes);

            var after = sm.OnSample(true, "MyWiFi", 13_000, 3_000, t0.AddMinutes(3));
            Assert.Equal(2_500, after.ActiveRecord.TotalBytes);
        }

        [Fact]
        public void Formatter_FormatsBytesDurationAndMergesRankedApps()
        {
            Assert.Equal("0 B", WifiSessionFormatter.FormatBytes(0));
            Assert.Equal("512 KB", WifiSessionFormatter.FormatBytes(512 * 1024));
            Assert.Equal("12.5 MB", WifiSessionFormatter.FormatBytes((long)(12.5 * 1024 * 1024)));
            Assert.Equal("1.50 GB", WifiSessionFormatter.FormatBytes((long)(1.5 * 1024 * 1024 * 1024)));

            Assert.Equal("<1m", WifiSessionFormatter.FormatDuration(TimeSpan.FromSeconds(20)));
            Assert.Equal("15m", WifiSessionFormatter.FormatDuration(TimeSpan.FromMinutes(15)));
            Assert.Equal("2h 10m", WifiSessionFormatter.FormatDuration(new TimeSpan(2, 10, 0)));

            Assert.Equal("Google Chrome", WifiSessionFormatter.CleanAttributionAppName("", @"C:\Program Files\Google\Chrome\Application\chrome.exe"));

            var ranked = WifiSessionFormatter.RankAndMergeApps(new[]
            {
                new WifiSessionAppUsage { AppName = "Chrome", BytesReceived = 40_000_000, BytesSent = 5_000_000 },
                new WifiSessionAppUsage { AppName = "chrome", BytesReceived = 15_000_000, BytesSent = 0 },
                new WifiSessionAppUsage { AppName = "Spotify", BytesReceived = 20_000_000, BytesSent = 1_000_000 },
                new WifiSessionAppUsage { AppName = "EmptyApp", BytesReceived = 0, BytesSent = 0 }
            });

            Assert.Equal(2, ranked.Count);
            Assert.Equal("Chrome", ranked[0].AppName);
            Assert.Equal(60_000_000, ranked[0].TotalBytes);
            Assert.Equal(100.0, ranked[0].SharePercent);
            Assert.Equal("Spotify", ranked[1].AppName);
            Assert.InRange(ranked[1].SharePercent, 34.0, 36.0);
        }

        [Fact]
        public void DataGuardTwoStateCheck_DeleteRecordingIcon_AndWifiSessionUi_AreWired()
        {
            string root = GetRepoRoot();
            string xaml = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "MainWindow.xaml"));
            string codeBehind = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "MainWindow.xaml.cs"));

            // Data Guard uses pure two-state CheckedOpacity / UncheckedOpacity (no 3-state CheckBox)
            Assert.Contains("Opacity=\"{Binding CheckedOpacity}\"", xaml);
            Assert.Contains("Opacity=\"{Binding UncheckedOpacity}\"", xaml);
            Assert.DoesNotContain("IsChecked=\"{Binding IsAllowed", xaml);

            var entry = new DataGuardAppEntry { DisplayName = "Chrome", IsAllowed = false };
            Assert.Equal(0.0, entry.CheckedOpacity);
            Assert.Equal(1.0, entry.UncheckedOpacity);
            entry.IsAllowed = true;
            Assert.Equal(1.0, entry.CheckedOpacity);
            Assert.Equal(0.0, entry.UncheckedOpacity);

            // Last recorded item has Delete icon button & handler
            Assert.Contains("x:Name=\"RecordDeleteLastVideoBtn\"", xaml);
            Assert.Contains("RecordDeleteLastVideo_Click", codeBehind);

            // Compact Wi-Fi session data usage UI wired
            Assert.Contains("x:Name=\"DataGuardWifiUsageView\"", xaml);
            Assert.Contains("x:Name=\"WifiSessionAppsListView\"", xaml);
            Assert.Contains("x:Name=\"SysWifiSessionSummaryText\"", xaml);
            Assert.Contains("SystemNetworkCard_Click", codeBehind);
            Assert.Contains("SampleAndRenderWifiSession", codeBehind);
        }

        [Fact]
        public void IsMeteredConnectionCost_DetectsFixedVariableRoamingAndLimitFlags()
        {
            Assert.False(WifiSessionFormatter.IsMeteredConnectionCost(0, false, false, false)); // Unknown
            Assert.False(WifiSessionFormatter.IsMeteredConnectionCost(1, false, false, false)); // Unrestricted
            Assert.True(WifiSessionFormatter.IsMeteredConnectionCost(2, false, false, false));  // Fixed
            Assert.True(WifiSessionFormatter.IsMeteredConnectionCost(3, false, false, false));  // Variable
            Assert.True(WifiSessionFormatter.IsMeteredConnectionCost(1, true, false, false));   // Roaming
            Assert.True(WifiSessionFormatter.IsMeteredConnectionCost(1, false, true, false));   // OverDataLimit
            Assert.True(WifiSessionFormatter.IsMeteredConnectionCost(1, false, false, true));   // ApproachingDataLimit
        }

        [Fact]
        public void StateMachine_TracksMeteredTransitionsAndSetsMeteredJustDetectedOnce()
        {
            var sm = new WifiSessionStateMachine();
            var t0 = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);

            // Connect to unmetered Wi-Fi
            var s1 = sm.OnSample(true, "HomeWifi", 1000, 500, t0, isMetered: false);
            Assert.False(s1.IsMetered);
            Assert.False(s1.MeteredJustDetected);

            // Switch to metered hotspot
            var s2 = sm.OnSample(true, "PhoneHotspot", 2000, 1000, t0.AddMinutes(1), isMetered: true);
            Assert.True(s2.IsMetered);
            Assert.True(s2.MeteredJustDetected);
            Assert.True(s2.ActiveRecord.IsMetered);

            // Subsequent sample on same metered network should not re-trigger MeteredJustDetected
            var s3 = sm.OnSample(true, "PhoneHotspot", 3000, 1500, t0.AddMinutes(2), isMetered: true);
            Assert.True(s3.IsMetered);
            Assert.False(s3.MeteredJustDetected);

            // Disconnect clears live metered state
            var s4 = sm.OnSample(false, "", 0, 0, t0.AddMinutes(3), isMetered: false);
            Assert.False(s4.IsMetered);
            Assert.False(s4.MeteredJustDetected);

            // Reconnecting to metered network triggers MeteredJustDetected again
            var s5 = sm.OnSample(true, "PhoneHotspot", 4000, 2000, t0.AddMinutes(4), isMetered: true);
            Assert.True(s5.IsMetered);
            Assert.True(s5.MeteredJustDetected);
        }

        [Fact]
        public void WifiSessionAppUsage_NotifiesDataGuardActionLabelAndAccessibleName()
        {
            var usage = new WifiSessionAppUsage { AppName = "Chrome" };
            var changedProps = new System.Collections.Generic.List<string>();
            usage.PropertyChanged += (_, e) => changedProps.Add(e.PropertyName);

            Assert.Equal("Allow", usage.DataGuardActionLabel);
            Assert.Equal("Allow Chrome in Data Guard", usage.DataGuardActionAccessibleName);

            usage.IsAllowedInDataGuard = true;
            Assert.Equal("Block", usage.DataGuardActionLabel);
            Assert.Equal("Block Chrome in Data Guard", usage.DataGuardActionAccessibleName);
            Assert.Contains(nameof(WifiSessionAppUsage.IsAllowedInDataGuard), changedProps);
            Assert.Contains(nameof(WifiSessionAppUsage.DataGuardActionLabel), changedProps);
            Assert.Contains(nameof(WifiSessionAppUsage.DataGuardActionAccessibleName), changedProps);
        }
    }
}
