using System;

namespace IslandOS.UI
{
    internal static class CollapsedContextRouter
    {
        public static string ResolveTargetTab(
            bool isNotificationShowing,
            string notificationTargetTab,
            bool isVoiceListeningActive,
            bool isOsdHudActive,
            bool isDeviceAlertActive,
            string deviceAlertTargetTab,
            bool isBatteryAlertActive,
            bool isClipboardChipActive = false,
            bool isMediaActive = false,
            bool isTimerRunning = false)
        {
            if (isNotificationShowing && !string.IsNullOrWhiteSpace(notificationTargetTab))
            {
                return notificationTargetTab;
            }

            if (isVoiceListeningActive)
            {
                return "Voice";
            }

            if (isOsdHudActive)
            {
                return "System";
            }

            if (isDeviceAlertActive)
            {
                return !string.IsNullOrWhiteSpace(deviceAlertTargetTab)
                    ? deviceAlertTargetTab
                    : "System";
            }

            if (isBatteryAlertActive)
            {
                return "System";
            }

            if (isClipboardChipActive)
            {
                return "Clipboard";
            }

            if (isMediaActive)
            {
                return "Media";
            }

            if (isTimerRunning)
            {
                return "Pomodoro";
            }

            return null;
        }
    }
}
