using System;

namespace IslandOS.UI.Accessibility
{
    /// <summary>
    /// Pure, WinRT-free helpers for formatting accessible names, toggle states,
    /// and non-color error status text across IslandOS controls.
    /// </summary>
    public static class AccessibleStateFormatter
    {
        public const string DataGuardErrorBadgeText = "ERROR";

        public static string GetMediaShuffleAccessibleName(bool isShuffleActive) =>
            isShuffleActive ? "Shuffle on" : "Shuffle off";

        public static string GetMediaRepeatAccessibleName(int repeatMode) =>
            repeatMode switch
            {
                1 => "Repeat track", // MediaPlaybackAutoRepeatMode.Track
                2 => "Repeat all",   // MediaPlaybackAutoRepeatMode.List
                _ => "Repeat off"    // MediaPlaybackAutoRepeatMode.None
            };

        /// <summary>
        /// Maps MediaPlaybackAutoRepeatMode (0=None, 1=Track, 2=List) to ToggleButton.IsChecked:
        /// None -> false, List -> true, Track -> null (Indeterminate).
        /// </summary>
        public static bool? GetMediaRepeatToggleState(int repeatMode) =>
            repeatMode switch
            {
                2 => true,  // List (Repeat all)
                1 => null,  // Track (Repeat track / indeterminate third state)
                _ => false  // None (Repeat off)
            };

        public static string GetTaskTimeToggleAccessibleName(string pendingTaskTime) =>
            string.IsNullOrWhiteSpace(pendingTaskTime)
                ? "Set reminder time"
                : $"Reminder time set for {pendingTaskTime.Trim()}";

        public static string FormatLabelWithShortcut(string baseLabel, string shortcutText)
        {
            if (string.IsNullOrWhiteSpace(shortcutText))
            {
                return baseLabel;
            }

            return $"{baseLabel} ({shortcutText.Trim()})";
        }

        public static string GetVoiceTriggerHotkeyOnlyLabel(string shortcutText = "Ctrl+Alt+Shift+Space") =>
            FormatLabelWithShortcut("Shortcut only", shortcutText);

        public static string GetRecordStartTooltip(string shortcutText = "Ctrl+Alt+Shift+R") =>
            FormatLabelWithShortcut("Start Recording", shortcutText);

        public static string GetRecordStopTooltip(string shortcutText = "Ctrl+Alt+Shift+R") =>
            FormatLabelWithShortcut("Stop Recording", shortcutText);

        public static string GetRecorderPauseAccessibleName(bool isPaused, string shortcutText = "Ctrl+Shift+P") =>
            FormatLabelWithShortcut(isPaused ? "Resume recording" : "Pause recording", shortcutText);

        public static string GetRecorderMicAccessibleName(bool micEnabled, string shortcutText = "Ctrl+Shift+M") =>
            FormatLabelWithShortcut(micEnabled ? "Microphone on" : "Microphone muted", shortcutText);

        public static string GetRecorderNoiseCancellationAccessibleName(bool ncEnabled, string shortcutText = "Ctrl+Shift+N") =>
            FormatLabelWithShortcut(ncEnabled ? "Noise cancellation on" : "Noise cancellation off", shortcutText);

        public static string GetRecorderCaptionsAccessibleName(bool captionsEnabled) =>
            captionsEnabled
                ? "Video captions on (.srt)"
                : "Video captions off (.srt)";

        public static string GetRecorderSystemAudioAccessibleName(bool systemAudioEnabled, string shortcutText = "Ctrl+Shift+A") =>
            FormatLabelWithShortcut(systemAudioEnabled ? "System audio on" : "System audio muted", shortcutText);

        public static string GetRecorderCameraAccessibleName(bool cameraEnabled, string shortcutText = "Ctrl+Shift+C") =>
            FormatLabelWithShortcut(cameraEnabled ? "Front camera on" : "Front camera off", shortcutText);

        public static string GetVoiceNoiseCancellationAccessibleName(bool ncEnabled) =>
            ncEnabled
                ? "Voice noise cancellation: On"
                : "Voice noise cancellation: Off";

        public static string FormatDataGuardErrorText(string rawError)
        {
            if (string.IsNullOrWhiteSpace(rawError))
            {
                return "Error: Data Guard error";
            }

            string trimmed = rawError.Trim();
            if (trimmed.StartsWith("Error:", StringComparison.OrdinalIgnoreCase))
            {
                return trimmed;
            }

            return $"Error: {trimmed}";
        }
    }
}
