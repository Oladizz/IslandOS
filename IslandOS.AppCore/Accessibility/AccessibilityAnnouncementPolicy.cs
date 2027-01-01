using System;

namespace IslandOS.UI.Accessibility
{
    public enum AnnouncementProfile
    {
        PoliteStatus,
        ActionCompleted,
        ImportantAlert,
        TransientValue
    }

    /// <summary>
    /// Pure formatting and gating rules for WinUI 3 UI Automation status and alert announcements.
    /// Kept free of WinUI/WinRT types so it can be unit-tested directly under net8.0.
    /// </summary>
    public static class AccessibilityAnnouncementPolicy
    {
        public const string NotificationActivityId = "islandos-notification";
        public const string OsdVolumeActivityId = "islandos-osd-volume";
        public const string OsdBrightnessActivityId = "islandos-osd-brightness";
        public const string DeviceAlertActivityId = "islandos-device-alert";
        public const string BatteryAlertActivityId = "islandos-battery-alert";
        public const string RamAlertActivityId = "islandos-ram-alert";
        public const string StatusActivityId = "islandos-status";
        public const int DefaultOsdDebounceMs = 150;

        public static bool ShouldAnnounce(
            AnnouncementProfile profile,
            string message,
            bool isInitialized,
            bool muteNonCritical)
        {
            if (!isInitialized || string.IsNullOrWhiteSpace(message))
            {
                return false;
            }

            if (muteNonCritical && profile != AnnouncementProfile.ImportantAlert)
            {
                return false;
            }

            return true;
        }

        public static string FormatNotificationBanner(string appName, string title, string body)
        {
            string safeApp = string.IsNullOrWhiteSpace(appName) ? "ISLANDOS" : appName.Trim();
            string safeTitle = string.IsNullOrWhiteSpace(title) ? "Notification" : title.Trim();
            string safeBody = body?.Trim() ?? string.Empty;

            return string.IsNullOrEmpty(safeBody)
                ? $"{safeApp}: {safeTitle}"
                : $"{safeApp}: {safeTitle}. {safeBody}";
        }

        public static string FormatOsdValue(string mode, int percent, bool isMuted)
        {
            int clamped = Math.Clamp(percent, 0, 100);
            if (string.Equals(mode, "Volume", StringComparison.OrdinalIgnoreCase))
            {
                return isMuted ? "Volume muted" : $"Volume {clamped}%";
            }

            return $"Brightness {clamped}%";
        }

        public static string GetOsdActivityId(string mode)
        {
            return string.Equals(mode, "Volume", StringComparison.OrdinalIgnoreCase)
                ? OsdVolumeActivityId
                : OsdBrightnessActivityId;
        }

        public static string FormatDeviceAlert(string title, string subtitle)
        {
            string safeTitle = title?.Trim() ?? string.Empty;
            string safeSubtitle = subtitle?.Trim() ?? string.Empty;

            if (string.IsNullOrEmpty(safeTitle))
            {
                return safeSubtitle;
            }

            return string.IsNullOrEmpty(safeSubtitle)
                ? safeTitle
                : $"{safeTitle} {safeSubtitle}";
        }

        public static string FormatBatteryAlert(string stateLabel, string chargeText)
        {
            string safeState = stateLabel?.Trim() ?? string.Empty;
            string safeCharge = chargeText?.Trim() ?? string.Empty;

            if (string.IsNullOrEmpty(safeState))
            {
                return safeCharge;
            }

            return string.IsNullOrEmpty(safeCharge)
                ? safeState
                : $"{safeState} {safeCharge}";
        }

        public static string FormatRamAlert(int ramPercent, double ramUsedGb, bool isCritical)
        {
            int clamped = Math.Clamp(ramPercent, 0, 100);
            string label = isCritical ? "RAM Critical" : "High RAM";
            return $"{label} {clamped}% ({ramUsedGb:F1} GB)";
        }

        public static bool ShouldAnnounceRamTransition(
            bool ramAlertEnabled,
            bool allowAlerts,
            bool wasRamHigh,
            bool isRamHigh,
            bool wasRamCritical,
            bool isRamCritical,
            bool announcedViaDeviceAlert)
        {
            if (!ramAlertEnabled || !allowAlerts || !isRamHigh || announcedViaDeviceAlert)
            {
                return false;
            }

            bool enteredHigh = !wasRamHigh && isRamHigh;
            bool escalatedToCritical = !wasRamCritical && isRamCritical;
            return enteredHigh || escalatedToCritical;
        }

        public static string FormatTimerStatus(bool isRunning, bool isBreakPhase, int timeRemaining, int totalSeconds)
        {
            string phase = isBreakPhase ? "Break" : "Focus";
            if (isRunning)
            {
                return $"{phase} timer running";
            }

            if (timeRemaining > 0 && timeRemaining < totalSeconds)
            {
                return $"{phase} timer paused";
            }

            return $"{phase} timer ready";
        }
    }
}
