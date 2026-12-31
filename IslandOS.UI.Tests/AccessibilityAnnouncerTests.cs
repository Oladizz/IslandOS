using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using IslandOS.UI.Accessibility;
using Xunit;

namespace IslandOS.UI.Tests
{
    public class AccessibilityAnnouncerTests
    {
        private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";

        private static string LocateUiFile(params string[] relativePathParts)
        {
            string dir = AppContext.BaseDirectory;
            while (!string.IsNullOrEmpty(dir))
            {
                string[] parts = new string[relativePathParts.Length + 2];
                parts[0] = dir;
                parts[1] = "IslandOS.UI";
                Array.Copy(relativePathParts, 0, parts, 2, relativePathParts.Length);

                string candidate = Path.Combine(parts);
                if (File.Exists(candidate))
                {
                    return candidate;
                }

                dir = Path.GetDirectoryName(dir);
            }

            throw new FileNotFoundException(
                $"Could not locate IslandOS.UI/{string.Join("/", relativePathParts)} from test base directory.");
        }

        private static string GetAttributeValue(XElement element, string localAttributeName)
        {
            return element.Attributes()
                .FirstOrDefault(a => a.Name.LocalName == localAttributeName)?.Value ?? string.Empty;
        }

        [Fact]
        public void ShouldAnnounce_SuppressesAllProfilesBeforeInitialization()
        {
            Assert.False(AccessibilityAnnouncementPolicy.ShouldAnnounce(AnnouncementProfile.PoliteStatus, "No tasks", isInitialized: false, muteNonCritical: false));
            Assert.False(AccessibilityAnnouncementPolicy.ShouldAnnounce(AnnouncementProfile.ActionCompleted, "Focus timer running", isInitialized: false, muteNonCritical: false));
            Assert.False(AccessibilityAnnouncementPolicy.ShouldAnnounce(AnnouncementProfile.TransientValue, "Volume 50%", isInitialized: false, muteNonCritical: false));
            Assert.False(AccessibilityAnnouncementPolicy.ShouldAnnounce(AnnouncementProfile.ImportantAlert, "High RAM 85%", isInitialized: false, muteNonCritical: false));
        }

        [Fact]
        public void ShouldAnnounce_MuteNonCritical_SilencesStatusAndHudButKeepsImportantAlerts()
        {
            Assert.False(AccessibilityAnnouncementPolicy.ShouldAnnounce(AnnouncementProfile.PoliteStatus, "No tasks", isInitialized: true, muteNonCritical: true));
            Assert.False(AccessibilityAnnouncementPolicy.ShouldAnnounce(AnnouncementProfile.ActionCompleted, "3 files on shelf", isInitialized: true, muteNonCritical: true));
            Assert.False(AccessibilityAnnouncementPolicy.ShouldAnnounce(AnnouncementProfile.TransientValue, "Volume 70%", isInitialized: true, muteNonCritical: true));
            Assert.True(AccessibilityAnnouncementPolicy.ShouldAnnounce(AnnouncementProfile.ImportantAlert, "Low Battery 15%", isInitialized: true, muteNonCritical: true));
        }

        [Fact]
        public void ShouldAnnounce_SuppressesEmptyOrWhitespaceMessages()
        {
            Assert.False(AccessibilityAnnouncementPolicy.ShouldAnnounce(AnnouncementProfile.ImportantAlert, "", isInitialized: true, muteNonCritical: false));
            Assert.False(AccessibilityAnnouncementPolicy.ShouldAnnounce(AnnouncementProfile.ImportantAlert, "   ", isInitialized: true, muteNonCritical: false));
            Assert.False(AccessibilityAnnouncementPolicy.ShouldAnnounce(AnnouncementProfile.PoliteStatus, null, isInitialized: true, muteNonCritical: false));
        }

        [Theory]
        [InlineData("SPOTIFY", "Track Title", "Artist Name", "SPOTIFY: Track Title. Artist Name")]
        [InlineData("FOCUS TIMER", "Focus session complete", "", "FOCUS TIMER: Focus session complete")]
        [InlineData("", "", "Hello", "ISLANDOS: Notification. Hello")]
        public void FormatNotificationBanner_ProducesConciseCompleteString(
            string appName,
            string title,
            string body,
            string expected)
        {
            Assert.Equal(expected, AccessibilityAnnouncementPolicy.FormatNotificationBanner(appName, title, body));
        }

        [Theory]
        [InlineData("Volume", 42, false, "Volume 42%", "islandos-osd-volume")]
        [InlineData("Volume", 42, true, "Volume muted", "islandos-osd-volume")]
        [InlineData("Volume", 150, false, "Volume 100%", "islandos-osd-volume")]
        [InlineData("Brightness", 75, false, "Brightness 75%", "islandos-osd-brightness")]
        [InlineData("Brightness", -5, false, "Brightness 0%", "islandos-osd-brightness")]
        public void FormatOsdValueAndActivityId_MapsVolumeAndBrightnessCorrectly(
            string mode,
            int percent,
            bool isMuted,
            string expectedText,
            string expectedActivityId)
        {
            Assert.Equal(expectedText, AccessibilityAnnouncementPolicy.FormatOsdValue(mode, percent, isMuted));
            Assert.Equal(expectedActivityId, AccessibilityAnnouncementPolicy.GetOsdActivityId(mode));
        }

        [Theory]
        [InlineData("Wi-Fi Connected", "HomeNet", "Wi-Fi Connected HomeNet")]
        [InlineData("Caps Lock", "ON", "Caps Lock ON")]
        [InlineData("Bluetooth", "", "Bluetooth")]
        public void FormatDeviceAlert_JoinsTitleAndSubtitleCleanly(string title, string subtitle, string expected)
        {
            Assert.Equal(expected, AccessibilityAnnouncementPolicy.FormatDeviceAlert(title, subtitle));
        }

        [Theory]
        [InlineData("Charging", "82%", "Charging 82%")]
        [InlineData("Low Battery", "18%", "Low Battery 18%")]
        [InlineData("Battery", "", "Battery")]
        public void FormatBatteryAlert_JoinsStateAndChargeCleanly(string stateLabel, string chargeText, string expected)
        {
            Assert.Equal(expected, AccessibilityAnnouncementPolicy.FormatBatteryAlert(stateLabel, chargeText));
        }

        [Fact]
        public void ShouldAnnounceRamTransition_AnnouncesOnEntryOrCriticalEscalationWithoutDuplicatingDeviceAlert()
        {
            // Entry into high RAM when collapsed device alert did NOT fire (e.g., island expanded)
            Assert.True(AccessibilityAnnouncementPolicy.ShouldAnnounceRamTransition(
                ramAlertEnabled: true, allowAlerts: true,
                wasRamHigh: false, isRamHigh: true,
                wasRamCritical: false, isRamCritical: false,
                announcedViaDeviceAlert: false));

            // Escalation from high RAM (>= threshold) to critical (>= 90%)
            Assert.True(AccessibilityAnnouncementPolicy.ShouldAnnounceRamTransition(
                ramAlertEnabled: true, allowAlerts: true,
                wasRamHigh: true, isRamHigh: true,
                wasRamCritical: false, isRamCritical: true,
                announcedViaDeviceAlert: false));

            // Suppressed when ShowDeviceAlert already announced it
            Assert.False(AccessibilityAnnouncementPolicy.ShouldAnnounceRamTransition(
                ramAlertEnabled: true, allowAlerts: true,
                wasRamHigh: false, isRamHigh: true,
                wasRamCritical: false, isRamCritical: true,
                announcedViaDeviceAlert: true));

            // Suppressed during startup (allowAlerts == false)
            Assert.False(AccessibilityAnnouncementPolicy.ShouldAnnounceRamTransition(
                ramAlertEnabled: true, allowAlerts: false,
                wasRamHigh: false, isRamHigh: true,
                wasRamCritical: false, isRamCritical: false,
                announcedViaDeviceAlert: false));

            // Suppressed on repeated polls while already high and not escalating
            Assert.False(AccessibilityAnnouncementPolicy.ShouldAnnounceRamTransition(
                ramAlertEnabled: true, allowAlerts: true,
                wasRamHigh: true, isRamHigh: true,
                wasRamCritical: false, isRamCritical: false,
                announcedViaDeviceAlert: false));
        }

        [Theory]
        [InlineData(true, false, 1200, 1500, "Focus timer running")]
        [InlineData(false, false, 1200, 1500, "Focus timer paused")]
        [InlineData(false, false, 1500, 1500, "Focus timer ready")]
        [InlineData(true, true, 240, 300, "Break timer running")]
        [InlineData(false, true, 300, 300, "Break timer ready")]
        public void FormatTimerStatus_DescribesPhaseAndState(
            bool isRunning,
            bool isBreakPhase,
            int remaining,
            int total,
            string expected)
        {
            Assert.Equal(expected, AccessibilityAnnouncementPolicy.FormatTimerStatus(isRunning, isBreakPhase, remaining, total));
        }

        [Theory]
        [InlineData("CalendarEmptyStateText")]
        [InlineData("TasksEmptyStateText")]
        [InlineData("ClipboardEmptyStateText")]
        [InlineData("ShelfStatusText")]
        [InlineData("TimerStatus")]
        [InlineData("DataGuardStatusText")]
        [InlineData("DataGuardEmptyText")]
        [InlineData("RecordStatusText")]
        [InlineData("UpdateStatusText")]
        public void DynamicPanelStatusTextBlocks_DeclarePoliteLiveSetting(string xName)
        {
            var doc = XDocument.Load(LocateUiFile("MainWindow.xaml"), LoadOptions.SetLineInfo);
            var element = doc.Descendants()
                .FirstOrDefault(e => e.Attribute(XamlNs + "Name")?.Value == xName);

            Assert.NotNull(element);
            Assert.Equal("Polite", GetAttributeValue(element, "AutomationProperties.LiveSetting"));
        }

        [Fact]
        public void SettingsPanel_IncludesMuteStatusAnnouncementsToggle()
        {
            var doc = XDocument.Load(LocateUiFile("MainWindow.xaml"), LoadOptions.SetLineInfo);
            var toggle = doc.Descendants()
                .FirstOrDefault(e => e.Attribute(XamlNs + "Name")?.Value == "MuteStatusAnnouncementsToggle");

            Assert.NotNull(toggle);
            Assert.Equal("SettingsToggleCard", toggle.Name.LocalName);
            Assert.Equal("MuteStatusAnnouncementsToggle_Toggled", toggle.Attribute("Toggled")?.Value);
            Assert.False(string.IsNullOrWhiteSpace(toggle.Attribute("Title")?.Value));
            Assert.False(string.IsNullOrWhiteSpace(toggle.Attribute("Subtitle")?.Value));
        }

        [Fact]
        public void AccessibilityAnnouncer_UsesUiaNotificationPeerOnDispatcherWithoutFocusCalls()
        {
            string announcerCs = File.ReadAllText(LocateUiFile("Accessibility", "AccessibilityAnnouncer.cs"));

            Assert.Contains("FrameworkElementAutomationPeer.FromElement(", announcerCs, StringComparison.Ordinal);
            Assert.Contains("FrameworkElementAutomationPeer.CreatePeerForElement(", announcerCs, StringComparison.Ordinal);
            Assert.Contains("RaiseNotificationEvent(", announcerCs, StringComparison.Ordinal);
            Assert.Contains("AutomationNotificationProcessing.CurrentThenMostRecent", announcerCs, StringComparison.Ordinal);
            Assert.Contains("AutomationNotificationProcessing.ImportantAll", announcerCs, StringComparison.Ordinal);
            Assert.Contains("AutomationNotificationProcessing.MostRecent", announcerCs, StringComparison.Ordinal);
            Assert.Contains("AutomationNotificationKind.ActionCompleted", announcerCs, StringComparison.Ordinal);
            Assert.Contains("_dispatcherQueue", announcerCs, StringComparison.Ordinal);
            Assert.DoesNotContain(".Focus(", announcerCs, StringComparison.Ordinal);
        }

        [Fact]
        public void AdvanceIdleCarousel_ProducesZeroAccessibilityAnnouncements()
        {
            string mainCs = File.ReadAllText(LocateUiFile("MainWindow.xaml.cs"));
            var match = Regex.Match(
                mainCs,
                @"private\s+void\s+AdvanceIdleCarousel\s*\(\s*\)\s*\{(?<body>[\s\S]*?)\n\s*\}",
                RegexOptions.Compiled);

            Assert.True(match.Success, "Could not locate AdvanceIdleCarousel in MainWindow.xaml.cs");
            string body = match.Groups["body"].Value;

            Assert.DoesNotContain("_accessibilityAnnouncer", body, StringComparison.Ordinal);
            Assert.DoesNotContain("RaiseNotificationEvent", body, StringComparison.Ordinal);
            Assert.DoesNotContain("LiveSetting", body, StringComparison.Ordinal);
        }
    }
}
