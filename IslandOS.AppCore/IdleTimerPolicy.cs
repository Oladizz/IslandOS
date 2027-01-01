using System;

namespace IslandOS.UI
{
    /// <summary>
    /// Pure scheduling policy for IslandOS UI timers.
    /// Ensures full telemetry and hidden panel work only run when visible,
    /// and all non-essential UI timers pause while the island is hidden.
    /// </summary>
    public static class IdleTimerPolicy
    {
        public static readonly TimeSpan SystemMetricsInterval = TimeSpan.FromSeconds(1);
        public static readonly TimeSpan MediaTimelineInterval = TimeSpan.FromSeconds(1);
        public static readonly TimeSpan IdleCarouselInterval = TimeSpan.FromSeconds(3);
        public static readonly TimeSpan IdleMaintenanceInterval = TimeSpan.FromSeconds(10);

        public static bool IsSystemPanelVisible(bool isHidden, bool isExpanded, string activeTab)
        {
            return !isHidden && isExpanded && string.Equals(activeTab, "System", StringComparison.Ordinal);
        }

        public static bool ShouldRunSystemMetricsTimer(bool isHidden, bool isExpanded, string activeTab)
        {
            return IsSystemPanelVisible(isHidden, isExpanded, activeTab);
        }

        public static bool ShouldRunMediaTimelineTimer(
            bool isHidden,
            bool isExpanded,
            string activeTab,
            bool hasSession,
            bool isMediaPlaying)
        {
            return !isHidden
                && isExpanded
                && string.Equals(activeTab, "Media", StringComparison.Ordinal)
                && hasSession
                && isMediaPlaying;
        }

        public static bool ShouldRunIdleCarouselTimer(
            bool isHidden,
            bool isExpanded,
            bool isNotificationShowing,
            bool isOsdHudActive,
            bool isDeviceAlertActive,
            bool isBatteryAlertActive,
            bool isMediaActive)
        {
            // Perpetual idle carousel rotation is retired: the collapsed pill remains static on TimeSlide
            // and reveals live RAM/battery metrics only on explicit hover, scroll, or keyboard peek.
            return false;
        }

        public static bool ShouldRunIdleRamSampling(
            bool isHidden,
            bool isExpanded,
            string activeTab,
            bool showIdleMetrics,
            bool ramAlertEnabled,
            bool isPeekActive = false)
        {
            if (isHidden) return false;
            if (IsSystemPanelVisible(isHidden, isExpanded, activeTab)) return false;
            return ramAlertEnabled || (showIdleMetrics && isPeekActive);
        }

        public static bool CanPeekIdleMetrics(
            bool expandOnClick,
            bool showIdleMetrics,
            bool isHidden,
            bool isExpanded,
            bool isDraggingWindow,
            bool isNotificationShowing,
            bool isOsdHudActive,
            bool isDeviceAlertActive,
            bool isBatteryAlertActive,
            bool isMediaActive,
            bool isRecordingActive = false,
            bool isVoiceListeningActive = false,
            bool isClipboardChipActive = false,
            bool isTopLineActive = false)
        {
            return expandOnClick
                && showIdleMetrics
                && !isHidden
                && !isExpanded
                && !isDraggingWindow
                && !isNotificationShowing
                && !isOsdHudActive
                && !isDeviceAlertActive
                && !isBatteryAlertActive
                && !isMediaActive
                && !isRecordingActive
                && !isVoiceListeningActive
                && !isClipboardChipActive
                && !isTopLineActive;
        }

        public static bool ShouldRunMinuteClockTimer(bool isHidden)
        {
            return !isHidden;
        }

        public static bool ShouldRunIdleMaintenanceTimer(bool isHidden)
        {
            return !isHidden;
        }

        public static bool ShouldRunTextFocusTimer(
            bool isHidden,
            bool isExpanded,
            bool isRecordingActive,
            bool isVoiceListeningActive,
            VoiceTriggerMode voiceTriggerMode)
        {
            return !isHidden
                && !isExpanded
                && !isRecordingActive
                && !isVoiceListeningActive
                && (voiceTriggerMode == VoiceTriggerMode.SmartPillPrompt
                    || voiceTriggerMode == VoiceTriggerMode.AutoListenOnFocus);
        }

        public static bool ShouldMonitorLowMemory(
            bool isHidden,
            bool isExpanded,
            string activeTab,
            bool ramAlertEnabled)
        {
            if (isHidden || !ramAlertEnabled) return false;
            if (IsSystemPanelVisible(isHidden, isExpanded, activeTab)) return false;
            return true;
        }

        public static bool ShouldMonitorTextFocus(
            bool isHidden,
            bool isExpanded,
            bool isRecordingActive,
            bool isVoiceListeningActive,
            VoiceTriggerMode voiceTriggerMode)
        {
            return ShouldRunTextFocusTimer(
                isHidden,
                isExpanded,
                isRecordingActive,
                isVoiceListeningActive,
                voiceTriggerMode);
        }

        public static bool ShouldMonitorCapsLock(bool showSystemHuds, bool isHidden, bool isExpanded)
        {
            return showSystemHuds && !isHidden && !isExpanded;
        }

        /// <summary>
        /// Determines whether input state cue monitoring (Caps Lock, Num Lock, password cues, and keyboard layout)
        /// should run. Explicitly decoupled from <see cref="ShouldRunTextFocusTimer"/> so default HotkeyOnly users
        /// receive cues without enabling voice dictation modes.
        /// </summary>
        public static bool ShouldMonitorInputStateCues(bool showSystemHuds, bool isHidden, bool isExpanded)
        {
            return ShouldMonitorCapsLock(showSystemHuds, isHidden, isExpanded);
        }

        /// <summary>
        /// Computes the delay until the next wall-clock minute boundary (with a 50ms cushion
        /// so DateTime.Now reliably reflects the new minute when the timer fires).
        /// </summary>
        public static TimeSpan ComputeNextMinuteDelay(DateTime now)
        {
            int elapsedMsInMinute = now.Second * 1000 + now.Millisecond;
            int remainingMs = 60_000 - elapsedMsInMinute + 50;
            if (remainingMs < 250)
            {
                remainingMs = 60_050;
            }
            return TimeSpan.FromMilliseconds(remainingMs);
        }
    }
}
