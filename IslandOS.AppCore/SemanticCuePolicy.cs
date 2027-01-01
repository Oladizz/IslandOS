using System;

namespace IslandOS.UI
{
    /// <summary>
    /// Non-color visual state cue rendered by <see cref="Controls.SemanticCueView"/> so
    /// color-blind users can distinguish active, warning, critical, paused, and inactive states.
    /// </summary>
    public enum SemanticCueState
    {
        None = 0,
        Active = 1,
        Warning = 2,
        Critical = 3,
        Paused = 4,
        Inactive = 5
    }

    /// <summary>
    /// Resolved visual model for the collapsed recording pill status icon and elapsed timer.
    /// </summary>
    public readonly record struct RecordingPillCueVisual(
        string Glyph,
        string TimerText,
        SemanticCueState State,
        string AccessibleTimerName);

    /// <summary>
    /// Resolved visual model for a collapsed device/system alert pill.
    /// </summary>
    public readonly record struct DeviceAlertCueVisual(
        string Glyph,
        string ValueText,
        SemanticCueState State);

    /// <summary>
    /// Pure, WinRT-free semantic cue presentation rules decoupled from WinUI controls
    /// for deterministic unit testing and consistent icon-first collapsed pill rendering.
    /// </summary>
    public static class SemanticCuePolicy
    {
        public const string ClockGlyph = "\uE823";
        public const string RecordGlyph = "\uE7C8";
        public const string PauseGlyph = "\uE769";
        public const string MicOnGlyph = "\uE720";
        public const string MicMutedGlyph = "\uF781";
        public const string AssistantGlyph = "\uE99A";
        public const string LockGlyph = "\uE72E";
        public const string UnlockGlyph = "\uE785";
        public const string WarningGlyph = "\uE7BA";
        public const string CriticalGlyph = "\uEA39";
        public const string TimerGlyph = "\uE916";
        public const string BreakTimerGlyph = "\uEC32";
        public const string CopyGlyph = "\uE8C8";
        public const string ImageCopyGlyph = "\uEB9F";
        public const string CheckMarkGlyph = "\uE73E";
        public const string NoiseCancelGlyph = "\uE9D2";
        public const string CaptionsGlyph = "\uED1E";
        public const string UpdateGlyph = "\uE896";

        /// <summary>
        /// Formats the collapsed RAM badge value as a compact numeric percentage without redundant words.
        /// </summary>
        public static string FormatRamBadgeValue(int ramPercent)
        {
            int clamped = Math.Clamp(ramPercent, 0, 100);
            return $"{clamped}%";
        }

        /// <summary>
        /// Resolves the semantic glyph and non-color state for RAM warning vs critical severity.
        /// </summary>
        public static (string Glyph, SemanticCueState State) ResolveRamCue(int ramPercent, int criticalThreshold = 90)
        {
            return ramPercent >= criticalThreshold
                ? (CriticalGlyph, SemanticCueState.Critical)
                : (WarningGlyph, SemanticCueState.Warning);
        }

        /// <summary>
        /// Resolves the semantic glyph and non-color state for the collapsed Pomodoro badge.
        /// </summary>
        public static (string Glyph, SemanticCueState State) ResolvePomodoroCue(bool isBreakPhase)
        {
            return isBreakPhase
                ? (BreakTimerGlyph, SemanticCueState.Paused)
                : (TimerGlyph, SemanticCueState.Active);
        }

        /// <summary>
        /// Resolves the collapsed recording status icon, elapsed timer text (never overwritten with "PAUSED"),
        /// non-color state, and screen-reader name.
        /// </summary>
        public static RecordingPillCueVisual ResolveRecordingCue(TimeSpan elapsed, bool isPaused)
        {
            string formattedDuration = ScreenRecorderPathHelper.FormatDuration(elapsed);
            return isPaused
                ? new RecordingPillCueVisual(
                    Glyph: PauseGlyph,
                    TimerText: formattedDuration,
                    State: SemanticCueState.Paused,
                    AccessibleTimerName: $"Recording paused at {formattedDuration}")
                : new RecordingPillCueVisual(
                    Glyph: RecordGlyph,
                    TimerText: formattedDuration,
                    State: SemanticCueState.Active,
                    AccessibleTimerName: $"Recording elapsed time {formattedDuration}");
        }

        /// <summary>
        /// Resolves the live transcript text for the collapsed voice pill.
        /// Returns empty when neither partial nor committed transcript words exist so the pill stays icon + equalizer only.
        /// </summary>
        public static string ResolveVoicePillTranscript(string partial, string committed)
        {
            if (!string.IsNullOrWhiteSpace(partial))
            {
                return partial.Trim();
            }

            if (!string.IsNullOrWhiteSpace(committed))
            {
                return committed.Trim();
            }

            return string.Empty;
        }

        /// <summary>
        /// Resolves the semantic mode glyph for the collapsed voice pill (distinct for assistant vs dictation).
        /// </summary>
        public static string ResolveVoiceModeGlyph(bool assistantMode)
        {
            return assistantMode ? AssistantGlyph : MicOnGlyph;
        }

        /// <summary>
        /// Resolves the icon-first collapsed visual for a device/system alert while suppressing redundant status words
        /// (such as "Caps Lock", "ON", "OFF", "RAM Critical", "High RAM", "Muted", "Connected", "Disconnected").
        /// Full title and subtitle remain intact for AccessibilityAnnouncer.
        /// </summary>
        public static DeviceAlertCueVisual ResolveDeviceAlertVisual(string title, string subtitle, string defaultGlyph)
        {
            string safeTitle = (title ?? string.Empty).Trim();
            string safeSubtitle = (subtitle ?? string.Empty).Trim();
            string fallbackGlyph = string.IsNullOrWhiteSpace(defaultGlyph) ? WarningGlyph : defaultGlyph;

            if (string.Equals(safeTitle, "Caps Lock", StringComparison.OrdinalIgnoreCase))
            {
                bool isOn = string.Equals(safeSubtitle, "ON", StringComparison.OrdinalIgnoreCase);
                return new DeviceAlertCueVisual(
                    Glyph: isOn ? LockGlyph : UnlockGlyph,
                    ValueText: string.Empty,
                    State: isOn ? SemanticCueState.Active : SemanticCueState.Inactive);
            }

            if (string.Equals(safeTitle, InputStateCuePolicy.CapsLockWarningTitle, StringComparison.OrdinalIgnoreCase))
            {
                return new DeviceAlertCueVisual(
                    Glyph: WarningGlyph,
                    ValueText: string.IsNullOrWhiteSpace(safeSubtitle) ? "CAPS ON" : safeSubtitle,
                    State: SemanticCueState.Warning);
            }

            if (string.Equals(safeTitle, InputStateCuePolicy.NumLockTitle, StringComparison.OrdinalIgnoreCase))
            {
                bool isOn = string.Equals(safeSubtitle, "ON", StringComparison.OrdinalIgnoreCase);
                return new DeviceAlertCueVisual(
                    Glyph: isOn ? LockGlyph : UnlockGlyph,
                    ValueText: isOn ? "NUM ON" : "NUM OFF",
                    State: isOn ? SemanticCueState.Active : SemanticCueState.Inactive);
            }

            if (string.Equals(safeTitle, InputStateCuePolicy.KeyboardLayoutTitle, StringComparison.OrdinalIgnoreCase))
            {
                return new DeviceAlertCueVisual(
                    Glyph: fallbackGlyph,
                    ValueText: safeSubtitle,
                    State: SemanticCueState.Active);
            }

            if (string.Equals(safeTitle, "RAM Critical", StringComparison.OrdinalIgnoreCase))
            {
                return new DeviceAlertCueVisual(
                    Glyph: CriticalGlyph,
                    ValueText: safeSubtitle,
                    State: SemanticCueState.Critical);
            }

            if (string.Equals(safeTitle, "High RAM", StringComparison.OrdinalIgnoreCase))
            {
                return new DeviceAlertCueVisual(
                    Glyph: WarningGlyph,
                    ValueText: safeSubtitle,
                    State: SemanticCueState.Warning);
            }

            if (string.Equals(safeTitle, "Microphone", StringComparison.OrdinalIgnoreCase))
            {
                bool isMuted = string.Equals(safeSubtitle, "Muted", StringComparison.OrdinalIgnoreCase);
                return new DeviceAlertCueVisual(
                    Glyph: isMuted ? MicMutedGlyph : MicOnGlyph,
                    ValueText: string.Empty,
                    State: isMuted ? SemanticCueState.Critical : SemanticCueState.Active);
            }

            if (string.Equals(safeTitle, "Keep Awake", StringComparison.OrdinalIgnoreCase))
            {
                bool isOff = string.Equals(safeSubtitle, "Off", StringComparison.OrdinalIgnoreCase);
                return new DeviceAlertCueVisual(
                    Glyph: fallbackGlyph,
                    ValueText: string.Empty,
                    State: isOff ? SemanticCueState.Inactive : SemanticCueState.Active);
            }

            bool isDisconnected =
                safeTitle.Contains("Disconnected", StringComparison.OrdinalIgnoreCase)
                || safeTitle.Contains("Unpinned", StringComparison.OrdinalIgnoreCase)
                || safeTitle.Contains("Failed", StringComparison.OrdinalIgnoreCase)
                || string.Equals(safeSubtitle, "Disconnected", StringComparison.OrdinalIgnoreCase)
                || string.Equals(safeSubtitle, "Off", StringComparison.OrdinalIgnoreCase);

            bool isRedundantStatusWord =
                string.Equals(safeSubtitle, "Connected", StringComparison.OrdinalIgnoreCase)
                || string.Equals(safeSubtitle, "Disconnected", StringComparison.OrdinalIgnoreCase)
                || string.Equals(safeSubtitle, "ON", StringComparison.OrdinalIgnoreCase)
                || string.Equals(safeSubtitle, "OFF", StringComparison.OrdinalIgnoreCase)
                || string.Equals(safeSubtitle, "Muted", StringComparison.OrdinalIgnoreCase)
                || string.Equals(safeSubtitle, "Unmuted", StringComparison.OrdinalIgnoreCase);

            return new DeviceAlertCueVisual(
                Glyph: fallbackGlyph,
                ValueText: isRedundantStatusWord ? string.Empty : safeSubtitle,
                State: isDisconnected ? SemanticCueState.Inactive : SemanticCueState.Active);
        }
    }
}
