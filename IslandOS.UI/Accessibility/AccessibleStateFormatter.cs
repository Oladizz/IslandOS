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

        public static string GetRecorderPauseAccessibleName(bool isPaused) =>
            isPaused
                ? "Resume recording (Ctrl+Shift+P)"
                : "Pause recording (Ctrl+Shift+P)";

        public static string GetRecorderMicAccessibleName(bool micEnabled) =>
            micEnabled
                ? "Microphone on (Ctrl+Shift+M)"
                : "Microphone muted (Ctrl+Shift+M)";

        public static string GetRecorderNoiseCancellationAccessibleName(bool ncEnabled) =>
            ncEnabled
                ? "Noise cancellation on (Ctrl+Shift+N)"
                : "Noise cancellation off (Ctrl+Shift+N)";

        public static string GetRecorderCaptionsAccessibleName(bool captionsEnabled) =>
            captionsEnabled
                ? "Video captions on (.srt)"
                : "Video captions off (.srt)";

        public static string GetRecorderSystemAudioAccessibleName(bool systemAudioEnabled) =>
            systemAudioEnabled
                ? "System audio on (Ctrl+Shift+A)"
                : "System audio muted (Ctrl+Shift+A)";

        public static string GetRecorderCameraAccessibleName(bool cameraEnabled) =>
            cameraEnabled
                ? "Front camera on (Ctrl+Shift+C)"
                : "Front camera off (Ctrl+Shift+C)";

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
