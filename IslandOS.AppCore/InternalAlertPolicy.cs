using System;

namespace IslandOS.UI
{
    public enum NotificationSource
    {
        ExternalToast,
        Internal
    }

    public enum NotificationActionKind
    {
        ExpandTab,
        LaunchMeetingUrl,
        OpenDataGuard
    }

    public sealed record NotificationBannerAction(
        NotificationActionKind Kind,
        string TargetTab = null,
        string ActionLabel = null,
        string MeetingUrl = null,
        string BlockedAppPath = null,
        string BlockedAppName = null)
    {
        public static NotificationBannerAction ExpandTab(string targetTab, string actionLabel = null) =>
            new NotificationBannerAction(NotificationActionKind.ExpandTab, TargetTab: targetTab, ActionLabel: actionLabel);

        public static NotificationBannerAction ForMeeting(string meetingUrl, string platformTag)
        {
            if (CalendarMeetingHelper.TryParseAllowedMeetingUri(meetingUrl, out Uri uri))
            {
                string label = string.IsNullOrWhiteSpace(platformTag) ? "Join" : $"Join · {platformTag}";
                return new NotificationBannerAction(
                    NotificationActionKind.LaunchMeetingUrl,
                    TargetTab: "Calendar",
                    ActionLabel: label,
                    MeetingUrl: uri.AbsoluteUri);
            }

            return new NotificationBannerAction(
                NotificationActionKind.ExpandTab,
                TargetTab: "Calendar",
                ActionLabel: "Calendar");
        }

        public static NotificationBannerAction ForDataGuardBlock(string blockedAppPath, string blockedAppName) =>
            new NotificationBannerAction(
                NotificationActionKind.OpenDataGuard,
                TargetTab: "DataGuard",
                ActionLabel: "Data Guard",
                BlockedAppPath: blockedAppPath ?? "",
                BlockedAppName: blockedAppName ?? "");
    }

    /// <summary>
    /// Pure gating rules separating external Windows toast popups from internal IslandOS alerts
    /// and transient collapsed-pill confirmation chips.
    /// </summary>
    public static class InternalAlertPolicy
    {
        public static bool ShouldShowBanner(
            NotificationSource source,
            bool autoNotificationExpand,
            bool internalAlertsEnabled,
            bool isRecordingActive,
            bool isVoiceListeningActive,
            bool isPassive = true)
        {
            if (isPassive && (isRecordingActive || isVoiceListeningActive))
            {
                return false;
            }

            return source switch
            {
                NotificationSource.ExternalToast => autoNotificationExpand,
                NotificationSource.Internal => internalAlertsEnabled,
                _ => false
            };
        }

        public static bool ShouldShowClipboardChip(
            bool internalAlertsEnabled,
            bool isExpanded,
            bool isNotificationShowing,
            bool isRecordingActive,
            bool isVoiceListeningActive,
            bool isOsdHudActive,
            bool isDeviceAlertActive,
            bool isBatteryAlertActive)
        {
            return internalAlertsEnabled
                && !isExpanded
                && !isNotificationShowing
                && !isRecordingActive
                && !isVoiceListeningActive
                && !isOsdHudActive
                && !isDeviceAlertActive
                && !isBatteryAlertActive;
        }
    }
}
