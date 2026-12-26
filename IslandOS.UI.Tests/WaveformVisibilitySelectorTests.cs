using IslandOS.UI;
using Xunit;

namespace IslandOS.UI.Tests
{
    public class WaveformVisibilitySelectorTests
    {
        [Fact]
        public void ReturnsCollapsed_WhenCollapsedMediaIsVisibleAndPlaying()
        {
            var group = WaveformVisibilitySelector.DetermineActiveWaveformGroup(
                isMediaPlaying: true,
                isHidden: false,
                isExpanded: false,
                isNotificationShowing: false,
                isOsdHudActive: false,
                isDeviceAlertActive: false,
                isBatteryAlertActive: false,
                isMediaActive: true,
                activeTab: "Media");

            Assert.Equal(WaveformGroup.Collapsed, group);
        }

        [Fact]
        public void ReturnsCollapsed_WhenCollapsedMediaIsVisibleEvenIfLastExpandedTabWasNonMedia()
        {
            var group = WaveformVisibilitySelector.DetermineActiveWaveformGroup(
                isMediaPlaying: true,
                isHidden: false,
                isExpanded: false,
                isNotificationShowing: false,
                isOsdHudActive: false,
                isDeviceAlertActive: false,
                isBatteryAlertActive: false,
                isMediaActive: true,
                activeTab: "System");

            Assert.Equal(WaveformGroup.Collapsed, group);
        }

        [Fact]
        public void ReturnsExpanded_WhenExpandedOnMediaTabAndPlaying()
        {
            var group = WaveformVisibilitySelector.DetermineActiveWaveformGroup(
                isMediaPlaying: true,
                isHidden: false,
                isExpanded: true,
                isNotificationShowing: false,
                isOsdHudActive: false,
                isDeviceAlertActive: false,
                isBatteryAlertActive: false,
                isMediaActive: true,
                activeTab: "Media");

            Assert.Equal(WaveformGroup.Expanded, group);
        }

        [Fact]
        public void ReturnsExpanded_WhenExpandedOnMediaTabEvenIfCollapsedOverlayFlagsAreSet()
        {
            var group = WaveformVisibilitySelector.DetermineActiveWaveformGroup(
                isMediaPlaying: true,
                isHidden: false,
                isExpanded: true,
                isNotificationShowing: false,
                isOsdHudActive: true,
                isDeviceAlertActive: true,
                isBatteryAlertActive: true,
                isMediaActive: true,
                activeTab: "Media");

            Assert.Equal(WaveformGroup.Expanded, group);
        }

        [Theory]
        [InlineData("System")]
        [InlineData("Calendar")]
        [InlineData("Tasks")]
        [InlineData("Clipboard")]
        [InlineData("Shelf")]
        [InlineData("Pomodoro")]
        [InlineData("Settings")]
        [InlineData("")]
        [InlineData(null)]
        public void ReturnsNone_WhenExpandedOnNonMediaTab(string activeTab)
        {
            var group = WaveformVisibilitySelector.DetermineActiveWaveformGroup(
                isMediaPlaying: true,
                isHidden: false,
                isExpanded: true,
                isNotificationShowing: false,
                isOsdHudActive: false,
                isDeviceAlertActive: false,
                isBatteryAlertActive: false,
                isMediaActive: true,
                activeTab: activeTab);

            Assert.Equal(WaveformGroup.None, group);
        }

        [Theory]
        [InlineData(true, false, false, true)]
        [InlineData(false, true, false, true)]
        [InlineData(false, false, true, true)]
        [InlineData(false, false, false, false)]
        public void ReturnsNone_WhenCollapsedMediaIsOccludedOrInactive(
            bool isOsdHudActive,
            bool isDeviceAlertActive,
            bool isBatteryAlertActive,
            bool isMediaActive)
        {
            var group = WaveformVisibilitySelector.DetermineActiveWaveformGroup(
                isMediaPlaying: true,
                isHidden: false,
                isExpanded: false,
                isNotificationShowing: false,
                isOsdHudActive: isOsdHudActive,
                isDeviceAlertActive: isDeviceAlertActive,
                isBatteryAlertActive: isBatteryAlertActive,
                isMediaActive: isMediaActive,
                activeTab: "Media");

            Assert.Equal(WaveformGroup.None, group);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ReturnsNone_WhenNotificationBannerIsShowing(bool isExpanded)
        {
            var group = WaveformVisibilitySelector.DetermineActiveWaveformGroup(
                isMediaPlaying: true,
                isHidden: false,
                isExpanded: isExpanded,
                isNotificationShowing: true,
                isOsdHudActive: false,
                isDeviceAlertActive: false,
                isBatteryAlertActive: false,
                isMediaActive: true,
                activeTab: "Media");

            Assert.Equal(WaveformGroup.None, group);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ReturnsNone_WhenWindowIsHidden(bool isExpanded)
        {
            var group = WaveformVisibilitySelector.DetermineActiveWaveformGroup(
                isMediaPlaying: true,
                isHidden: true,
                isExpanded: isExpanded,
                isNotificationShowing: false,
                isOsdHudActive: false,
                isDeviceAlertActive: false,
                isBatteryAlertActive: false,
                isMediaActive: true,
                activeTab: "Media");

            Assert.Equal(WaveformGroup.None, group);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ReturnsNone_WhenMediaIsPausedOrStopped(bool isExpanded)
        {
            var group = WaveformVisibilitySelector.DetermineActiveWaveformGroup(
                isMediaPlaying: false,
                isHidden: false,
                isExpanded: isExpanded,
                isNotificationShowing: false,
                isOsdHudActive: false,
                isDeviceAlertActive: false,
                isBatteryAlertActive: false,
                isMediaActive: true,
                activeTab: "Media");

            Assert.Equal(WaveformGroup.None, group);
        }
    }
}
