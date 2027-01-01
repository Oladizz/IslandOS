using IslandOS.UI;
using Xunit;

namespace IslandOS.UI.Tests
{
    public class CollapsedContextRouterTests
    {
        [Fact]
        public void ReturnsNull_WhenAllStatesAreIdle()
        {
            string target = CollapsedContextRouter.ResolveTargetTab(
                isNotificationShowing: false,
                notificationTargetTab: null,
                isVoiceListeningActive: false,
                isOsdHudActive: false,
                isDeviceAlertActive: false,
                deviceAlertTargetTab: "System",
                isBatteryAlertActive: false,
                isMediaActive: false,
                isTimerRunning: false);

            Assert.Null(target);
        }

        [Theory]
        [InlineData("Tasks")]
        [InlineData("Media")]
        [InlineData("Pomodoro")]
        [InlineData("Record")]
        [InlineData("Settings")]
        [InlineData("Voice")]
        [InlineData("Clipboard")]
        public void ReturnsNotificationTargetTab_WhenNotificationIsShowingWithExplicitTarget(string expectedTab)
        {
            string target = CollapsedContextRouter.ResolveTargetTab(
                isNotificationShowing: true,
                notificationTargetTab: expectedTab,
                isVoiceListeningActive: true,
                isOsdHudActive: true,
                isDeviceAlertActive: true,
                deviceAlertTargetTab: "Bluetooth",
                isBatteryAlertActive: true,
                isMediaActive: true,
                isTimerRunning: true);

            Assert.Equal(expectedTab, target);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public void FallsBackToCollapsedPrecedence_WhenNotificationBannerHasNoTargetTab(string notificationTargetTab)
        {
            string target = CollapsedContextRouter.ResolveTargetTab(
                isNotificationShowing: true,
                notificationTargetTab: notificationTargetTab,
                isVoiceListeningActive: false,
                isOsdHudActive: false,
                isDeviceAlertActive: false,
                deviceAlertTargetTab: "System",
                isBatteryAlertActive: false,
                isMediaActive: true,
                isTimerRunning: true);

            Assert.Equal("Media", target);
        }

        [Fact]
        public void FallsBackToNull_WhenExternalToastIsShowingAndAllOtherStatesAreIdle()
        {
            string target = CollapsedContextRouter.ResolveTargetTab(
                isNotificationShowing: true,
                notificationTargetTab: null,
                isVoiceListeningActive: false,
                isOsdHudActive: false,
                isDeviceAlertActive: false,
                deviceAlertTargetTab: "System",
                isBatteryAlertActive: false,
                isMediaActive: false,
                isTimerRunning: false);

            Assert.Null(target);
        }

        [Fact]
        public void IgnoresNotificationTargetTab_WhenNotificationIsNotShowing()
        {
            string target = CollapsedContextRouter.ResolveTargetTab(
                isNotificationShowing: false,
                notificationTargetTab: "Tasks",
                isVoiceListeningActive: false,
                isOsdHudActive: false,
                isDeviceAlertActive: false,
                deviceAlertTargetTab: "System",
                isBatteryAlertActive: false,
                isMediaActive: false,
                isTimerRunning: false);

            Assert.Null(target);
        }

        [Fact]
        public void ReturnsVoice_WhenVoiceListeningIsActiveOverAllLowerOverlays()
        {
            string target = CollapsedContextRouter.ResolveTargetTab(
                isNotificationShowing: false,
                notificationTargetTab: null,
                isVoiceListeningActive: true,
                isOsdHudActive: true,
                isDeviceAlertActive: true,
                deviceAlertTargetTab: "Bluetooth",
                isBatteryAlertActive: true,
                isMediaActive: true,
                isTimerRunning: true);

            Assert.Equal("Voice", target);
        }

        [Fact]
        public void ReturnsSystem_WhenOsdHudAndMediaAreBothActive()
        {
            string target = CollapsedContextRouter.ResolveTargetTab(
                isNotificationShowing: false,
                notificationTargetTab: null,
                isVoiceListeningActive: false,
                isOsdHudActive: true,
                isDeviceAlertActive: false,
                deviceAlertTargetTab: "System",
                isBatteryAlertActive: false,
                isMediaActive: true,
                isTimerRunning: true);

            Assert.Equal("System", target);
        }

        [Fact]
        public void ReturnsSystem_WhenOsdHudPreemptsDeviceAlertAndBatteryAlert()
        {
            string target = CollapsedContextRouter.ResolveTargetTab(
                isNotificationShowing: false,
                notificationTargetTab: null,
                isVoiceListeningActive: false,
                isOsdHudActive: true,
                isDeviceAlertActive: true,
                deviceAlertTargetTab: "Media",
                isBatteryAlertActive: true,
                isMediaActive: true,
                isTimerRunning: true);

            Assert.Equal("System", target);
        }

        [Fact]
        public void ReturnsDeviceAlertTargetTab_WhenDeviceAlertIsHighestActiveState()
        {
            string target = CollapsedContextRouter.ResolveTargetTab(
                isNotificationShowing: false,
                notificationTargetTab: null,
                isVoiceListeningActive: false,
                isOsdHudActive: false,
                isDeviceAlertActive: true,
                deviceAlertTargetTab: "Media",
                isBatteryAlertActive: true,
                isMediaActive: true,
                isTimerRunning: true);

            Assert.Equal("Media", target);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public void ReturnsSystem_WhenDeviceAlertIsActiveWithBlankTargetTab(string deviceAlertTargetTab)
        {
            string target = CollapsedContextRouter.ResolveTargetTab(
                isNotificationShowing: false,
                notificationTargetTab: null,
                isVoiceListeningActive: false,
                isOsdHudActive: false,
                isDeviceAlertActive: true,
                deviceAlertTargetTab: deviceAlertTargetTab,
                isBatteryAlertActive: false,
                isMediaActive: true,
                isTimerRunning: true);

            Assert.Equal("System", target);
        }

        [Fact]
        public void ReturnsSystem_WhenBatteryAlertIsActiveOverMediaAndTimer()
        {
            string target = CollapsedContextRouter.ResolveTargetTab(
                isNotificationShowing: false,
                notificationTargetTab: null,
                isVoiceListeningActive: false,
                isOsdHudActive: false,
                isDeviceAlertActive: false,
                deviceAlertTargetTab: "System",
                isBatteryAlertActive: true,
                isMediaActive: true,
                isTimerRunning: true);

            Assert.Equal("System", target);
        }

        [Fact]
        public void ReturnsClipboard_WhenClipboardChipIsActiveOverMediaAndTimer()
        {
            string target = CollapsedContextRouter.ResolveTargetTab(
                isNotificationShowing: false,
                notificationTargetTab: null,
                isVoiceListeningActive: false,
                isOsdHudActive: false,
                isDeviceAlertActive: false,
                deviceAlertTargetTab: "System",
                isBatteryAlertActive: false,
                isClipboardChipActive: true,
                isMediaActive: true,
                isTimerRunning: true);

            Assert.Equal("Clipboard", target);
        }

        [Fact]
        public void FallsBackToClipboard_WhenNotificationBannerHasNoTargetTabAndClipboardChipIsActive()
        {
            string target = CollapsedContextRouter.ResolveTargetTab(
                isNotificationShowing: true,
                notificationTargetTab: null,
                isVoiceListeningActive: false,
                isOsdHudActive: false,
                isDeviceAlertActive: false,
                deviceAlertTargetTab: "System",
                isBatteryAlertActive: false,
                isClipboardChipActive: true,
                isMediaActive: true,
                isTimerRunning: true);

            Assert.Equal("Clipboard", target);
        }

        [Fact]
        public void ReturnsHigherPrecedenceCues_OverClipboardChip()
        {
            Assert.Equal("Record", CollapsedContextRouter.ResolveTargetTab(
                isNotificationShowing: true,
                notificationTargetTab: "Record",
                isVoiceListeningActive: false,
                isOsdHudActive: false,
                isDeviceAlertActive: false,
                deviceAlertTargetTab: "System",
                isBatteryAlertActive: false,
                isClipboardChipActive: true,
                isMediaActive: true,
                isTimerRunning: true));

            Assert.Equal("Voice", CollapsedContextRouter.ResolveTargetTab(
                isNotificationShowing: false,
                notificationTargetTab: null,
                isVoiceListeningActive: true,
                isOsdHudActive: false,
                isDeviceAlertActive: false,
                deviceAlertTargetTab: "System",
                isBatteryAlertActive: false,
                isClipboardChipActive: true,
                isMediaActive: true,
                isTimerRunning: true));

            Assert.Equal("System", CollapsedContextRouter.ResolveTargetTab(
                isNotificationShowing: false,
                notificationTargetTab: null,
                isVoiceListeningActive: false,
                isOsdHudActive: true,
                isDeviceAlertActive: false,
                deviceAlertTargetTab: "System",
                isBatteryAlertActive: false,
                isClipboardChipActive: true,
                isMediaActive: true,
                isTimerRunning: true));

            Assert.Equal("Media", CollapsedContextRouter.ResolveTargetTab(
                isNotificationShowing: false,
                notificationTargetTab: null,
                isVoiceListeningActive: false,
                isOsdHudActive: false,
                isDeviceAlertActive: true,
                deviceAlertTargetTab: "Media",
                isBatteryAlertActive: false,
                isClipboardChipActive: true,
                isMediaActive: true,
                isTimerRunning: true));

            Assert.Equal("System", CollapsedContextRouter.ResolveTargetTab(
                isNotificationShowing: false,
                notificationTargetTab: null,
                isVoiceListeningActive: false,
                isOsdHudActive: false,
                isDeviceAlertActive: false,
                deviceAlertTargetTab: "System",
                isBatteryAlertActive: true,
                isClipboardChipActive: true,
                isMediaActive: true,
                isTimerRunning: true));
        }

        [Fact]
        public void ReturnsMedia_WhenMediaIsActiveOverRunningTimer()
        {
            string target = CollapsedContextRouter.ResolveTargetTab(
                isNotificationShowing: false,
                notificationTargetTab: null,
                isVoiceListeningActive: false,
                isOsdHudActive: false,
                isDeviceAlertActive: false,
                deviceAlertTargetTab: "System",
                isBatteryAlertActive: false,
                isMediaActive: true,
                isTimerRunning: true);

            Assert.Equal("Media", target);
        }

        [Fact]
        public void ReturnsPomodoro_WhenOnlyTimerIsRunning()
        {
            string target = CollapsedContextRouter.ResolveTargetTab(
                isNotificationShowing: false,
                notificationTargetTab: null,
                isVoiceListeningActive: false,
                isOsdHudActive: false,
                isDeviceAlertActive: false,
                deviceAlertTargetTab: "System",
                isBatteryAlertActive: false,
                isMediaActive: false,
                isTimerRunning: true);

            Assert.Equal("Pomodoro", target);
        }

        [Theory]
        [InlineData(true, "Tasks", false, false, false, null, false, "Tasks")]
        [InlineData(false, null, true, false, false, null, false, "Voice")]
        [InlineData(false, null, false, true, false, null, false, "System")]
        [InlineData(false, null, false, false, true, "Bluetooth", false, "Bluetooth")]
        [InlineData(false, null, false, false, false, null, true, "System")]
        public void HigherPriorityOverlays_PreemptClipboardChipRouting(
            bool isNotificationShowing,
            string notificationTargetTab,
            bool isVoiceListeningActive,
            bool isOsdHudActive,
            bool isDeviceAlertActive,
            string deviceAlertTargetTab,
            bool isBatteryAlertActive,
            string expectedTab)
        {
            string target = CollapsedContextRouter.ResolveTargetTab(
                isNotificationShowing: isNotificationShowing,
                notificationTargetTab: notificationTargetTab,
                isVoiceListeningActive: isVoiceListeningActive,
                isOsdHudActive: isOsdHudActive,
                isDeviceAlertActive: isDeviceAlertActive,
                deviceAlertTargetTab: deviceAlertTargetTab,
                isBatteryAlertActive: isBatteryAlertActive,
                isMediaActive: true,
                isTimerRunning: true,
                isClipboardChipActive: true);

            Assert.Equal(expectedTab, target);
        }
    }
}
