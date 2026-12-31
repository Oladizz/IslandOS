using IslandOS.UI.Accessibility;
using Xunit;

namespace IslandOS.Tests
{
    public class AccessibleStateFormatterTests
    {
        [Theory]
        [InlineData(true, "Shuffle on")]
        [InlineData(false, "Shuffle off")]
        public void GetMediaShuffleAccessibleName_ReturnsExpectedLabel(bool active, string expected)
        {
            Assert.Equal(expected, AccessibleStateFormatter.GetMediaShuffleAccessibleName(active));
        }

        [Theory]
        [InlineData(0, "Repeat off")]
        [InlineData(1, "Repeat track")]
        [InlineData(2, "Repeat all")]
        [InlineData(99, "Repeat off")]
        public void GetMediaRepeatAccessibleName_ReturnsExpectedLabel(int repeatMode, string expected)
        {
            Assert.Equal(expected, AccessibleStateFormatter.GetMediaRepeatAccessibleName(repeatMode));
        }

        [Fact]
        public void GetMediaRepeatToggleState_MapsThreeStatesCorrectly()
        {
            Assert.Equal(false, AccessibleStateFormatter.GetMediaRepeatToggleState(0));
            Assert.Null(AccessibleStateFormatter.GetMediaRepeatToggleState(1));
            Assert.Equal(true, AccessibleStateFormatter.GetMediaRepeatToggleState(2));
        }

        [Theory]
        [InlineData(null, "Set reminder time")]
        [InlineData("", "Set reminder time")]
        [InlineData("   ", "Set reminder time")]
        [InlineData("4:00 PM", "Reminder time set for 4:00 PM")]
        [InlineData(" 9:30 AM ", "Reminder time set for 9:30 AM")]
        public void GetTaskTimeToggleAccessibleName_ReflectsPendingReminder(string pendingTime, string expected)
        {
            Assert.Equal(expected, AccessibleStateFormatter.GetTaskTimeToggleAccessibleName(pendingTime));
        }

        [Fact]
        public void RecorderToggleNames_ReflectActiveAndInactiveStates()
        {
            Assert.Contains("Pause", AccessibleStateFormatter.GetRecorderPauseAccessibleName(false));
            Assert.Contains("Resume", AccessibleStateFormatter.GetRecorderPauseAccessibleName(true));

            Assert.Contains("on", AccessibleStateFormatter.GetRecorderMicAccessibleName(true));
            Assert.Contains("muted", AccessibleStateFormatter.GetRecorderMicAccessibleName(false));

            Assert.Contains("on", AccessibleStateFormatter.GetRecorderNoiseCancellationAccessibleName(true));
            Assert.Contains("off", AccessibleStateFormatter.GetRecorderNoiseCancellationAccessibleName(false));

            Assert.Contains("on", AccessibleStateFormatter.GetRecorderCaptionsAccessibleName(true));
            Assert.Contains("off", AccessibleStateFormatter.GetRecorderCaptionsAccessibleName(false));

            Assert.Contains("on", AccessibleStateFormatter.GetRecorderSystemAudioAccessibleName(true));
            Assert.Contains("muted", AccessibleStateFormatter.GetRecorderSystemAudioAccessibleName(false));

            Assert.Contains("on", AccessibleStateFormatter.GetRecorderCameraAccessibleName(true));
            Assert.Contains("off", AccessibleStateFormatter.GetRecorderCameraAccessibleName(false));

            Assert.Equal("Voice noise cancellation: On", AccessibleStateFormatter.GetVoiceNoiseCancellationAccessibleName(true));
            Assert.Equal("Voice noise cancellation: Off", AccessibleStateFormatter.GetVoiceNoiseCancellationAccessibleName(false));
        }

        [Fact]
        public void FormatDataGuardErrorText_AlwaysProvidesExplicitTextPrefix_AndDynamicShortcutLabels()
        {
            Assert.Equal("Shortcut only (Alt+D)", AccessibleStateFormatter.GetVoiceTriggerHotkeyOnlyLabel("Alt+D"));
            Assert.Equal("Shortcut only", AccessibleStateFormatter.GetVoiceTriggerHotkeyOnlyLabel(null));
            Assert.Equal("Shortcut only", AccessibleStateFormatter.GetVoiceTriggerHotkeyOnlyLabel("   "));

            Assert.Equal("Start Recording (Ctrl+Alt+R)", AccessibleStateFormatter.GetRecordStartTooltip("Ctrl+Alt+R"));
            Assert.Equal("Start Recording", AccessibleStateFormatter.GetRecordStartTooltip(null));
            Assert.Equal("Stop Recording (Ctrl+Alt+R)", AccessibleStateFormatter.GetRecordStopTooltip("Ctrl+Alt+R"));
            Assert.Equal("Stop Recording", AccessibleStateFormatter.GetRecordStopTooltip(string.Empty));

            Assert.Equal("Pause recording (Alt+P)", AccessibleStateFormatter.GetRecorderPauseAccessibleName(false, "Alt+P"));
            Assert.Equal("Resume recording", AccessibleStateFormatter.GetRecorderPauseAccessibleName(true, null));
            Assert.Equal("Microphone on", AccessibleStateFormatter.GetRecorderMicAccessibleName(true, null));
            Assert.Equal("Noise cancellation off", AccessibleStateFormatter.GetRecorderNoiseCancellationAccessibleName(false, ""));
            Assert.Equal("System audio muted", AccessibleStateFormatter.GetRecorderSystemAudioAccessibleName(false, null));
            Assert.Equal("Front camera on (Ctrl+Alt+C)", AccessibleStateFormatter.GetRecorderCameraAccessibleName(true, "Ctrl+Alt+C"));
        }

        [Theory]
        [InlineData("Firewall service unavailable", "Error: Firewall service unavailable")]
        [InlineData("  Access denied  ", "Error: Access denied")]
        [InlineData("Error: Already prefixed", "Error: Already prefixed")]
        [InlineData("error: lowercase prefix", "error: lowercase prefix")]
        [InlineData("", "Error: Data Guard error")]
        [InlineData(null, "Error: Data Guard error")]
        public void FormatDataGuardErrorText_AlwaysProvidesExplicitTextPrefix(string rawError, string expected)
        {
            Assert.Equal(expected, AccessibleStateFormatter.FormatDataGuardErrorText(rawError));
            Assert.Equal("ERROR", AccessibleStateFormatter.DataGuardErrorBadgeText);
        }
    }
}
