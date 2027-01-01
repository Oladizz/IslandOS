using System;

namespace IslandOS.UI
{
    internal enum WaveformGroup
    {
        None,
        Collapsed,
        Expanded
    }

    internal static class WaveformVisibilitySelector
    {
        public static WaveformGroup DetermineActiveWaveformGroup(
            bool isMediaPlaying,
            bool isHidden,
            bool isExpanded,
            bool isNotificationShowing,
            bool isOsdHudActive,
            bool isDeviceAlertActive,
            bool isBatteryAlertActive,
            bool isMediaActive,
            string activeTab)
        {
            if (!isMediaPlaying || isHidden || isNotificationShowing)
            {
                return WaveformGroup.None;
            }

            if (isExpanded)
            {
                return string.Equals(activeTab, "Media", StringComparison.Ordinal)
                    ? WaveformGroup.Expanded
                    : WaveformGroup.None;
            }

            if (isOsdHudActive || isDeviceAlertActive || isBatteryAlertActive || !isMediaActive)
            {
                return WaveformGroup.None;
            }

            return WaveformGroup.Collapsed;
        }
    }
}
