using System;
using IslandOS.UI;
using Xunit;

namespace IslandOS.Tests
{
    public sealed class FormInputValidatorTests
    {
        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("\t\r\n")]
        public void ValidateCalendarTitle_RejectsBlankInput_WithRequiredErrorAndSuggestion(string rawTitle)
        {
            ValidationResult result = FormInputValidator.ValidateCalendarTitle(rawTitle);

            Assert.False(result.IsValid);
            Assert.Equal("Event title", result.FieldName);
            Assert.Contains("required", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("https://", result.Suggestion, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(string.Empty, result.NormalizedValue);
        }

        [Theory]
        [InlineData("Standup", "Standup")]
        [InlineData("  Design Review  ", "Design Review")]
        [InlineData("Sync https://zoom.us/j/123456", "Sync https://zoom.us/j/123456")]
        public void ValidateCalendarTitle_AcceptsNonEmptyTitles_AndTrimsWhitespace(string rawTitle, string expected)
        {
            ValidationResult result = FormInputValidator.ValidateCalendarTitle(rawTitle);

            Assert.True(result.IsValid);
            Assert.Equal("Event title", result.FieldName);
            Assert.Equal(expected, result.NormalizedValue);
            Assert.Equal(string.Empty, result.ErrorMessage);
            Assert.Equal(string.Empty, result.Suggestion);
        }

        [Theory]
        [InlineData(null, "09:15", "09:15")]
        [InlineData("", "14:00", "14:00")]
        [InlineData("   ", "23:59", "23:59")]
        public void ValidateCalendarTime_DefaultsBlankInput_ToProvidedDefaultTime(
            string rawTime, string defaultTime, string expected)
        {
            ValidationResult result = FormInputValidator.ValidateCalendarTime(rawTime, defaultTime);

            Assert.True(result.IsValid);
            Assert.Equal("Event time", result.FieldName);
            Assert.Equal(expected, result.NormalizedValue);
        }

        [Fact]
        public void ValidateCalendarTime_DefaultsBlankInput_ToCurrentTimeWhenNoDefaultProvided()
        {
            ValidationResult result = FormInputValidator.ValidateCalendarTime("");

            Assert.True(result.IsValid);
            Assert.Matches(@"^\d{2}:\d{2}$", result.NormalizedValue);
        }

        [Theory]
        [InlineData("0:00", "00:00")]
        [InlineData("00:00", "00:00")]
        [InlineData("9:05", "09:05")]
        [InlineData("14:00", "14:00")]
        [InlineData("  23:59  ", "23:59")]
        public void ValidateCalendarTime_AcceptsValid24HourTimes_AndNormalizesToHHmm(string rawTime, string expected)
        {
            ValidationResult result = FormInputValidator.ValidateCalendarTime(rawTime);

            Assert.True(result.IsValid);
            Assert.Equal("Event time", result.FieldName);
            Assert.Equal(expected, result.NormalizedValue);
        }

        [Theory]
        [InlineData("24:00")]
        [InlineData("25:99")]
        [InlineData("14:60")]
        [InlineData("14:5")]
        [InlineData("2pm")]
        [InlineData("abc")]
        [InlineData("-1:00")]
        [InlineData("14:00:00")]
        public void ValidateCalendarTime_RejectsInvalidTimes_WithHHmmFormatSuggestion(string rawTime)
        {
            ValidationResult result = FormInputValidator.ValidateCalendarTime(rawTime);

            Assert.False(result.IsValid);
            Assert.Equal("Event time", result.FieldName);
            Assert.Contains("HH:mm", result.ErrorMessage, StringComparison.Ordinal);
            Assert.Contains("14:00", result.Suggestion, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public void ValidateMeetingUrl_RejectsBlankUrl_WithHttpsSuggestion(string rawUrl)
        {
            ValidationResult result = FormInputValidator.ValidateMeetingUrl(rawUrl);

            Assert.False(result.IsValid);
            Assert.Equal("Meeting link", result.FieldName);
            Assert.Contains("missing", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("https://", result.Suggestion, StringComparison.OrdinalIgnoreCase);
        }

        [Theory]
        [InlineData("http://zoom.us/j/123456")]
        [InlineData("HTTP://meet.google.com/abc-defg-hij")]
        public void ValidateMeetingUrl_RejectsHttpUrl_AndSuggestsHttpsUpgrade(string rawUrl)
        {
            ValidationResult result = FormInputValidator.ValidateMeetingUrl(rawUrl);

            Assert.False(result.IsValid);
            Assert.Equal("Meeting link", result.FieldName);
            Assert.Contains("https://", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("https://", result.Suggestion, StringComparison.OrdinalIgnoreCase);
        }

        [Theory]
        [InlineData("not-a-url")]
        [InlineData("file:///C:/Windows/System32/cmd.exe")]
        [InlineData("javascript:alert(1)")]
        [InlineData("ms-settings:windowsupdate")]
        [InlineData("https://")]
        [InlineData("https:///no-host")]
        public void ValidateMeetingUrl_RejectsMalformedOrDisallowedSchemes_WithHttpsSuggestion(string rawUrl)
        {
            ValidationResult result = FormInputValidator.ValidateMeetingUrl(rawUrl);

            Assert.False(result.IsValid);
            Assert.Equal("Meeting link", result.FieldName);
            Assert.Contains("https://", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("https://", result.Suggestion, StringComparison.OrdinalIgnoreCase);
        }

        [Theory]
        [InlineData("https://zoom.us/j/123456789", "https://zoom.us/j/123456789")]
        [InlineData("  https://meet.google.com/abc-defg-hij  ", "https://meet.google.com/abc-defg-hij")]
        [InlineData("https://teams.microsoft.com/l/meetup-join/19%3ameeting", "https://teams.microsoft.com/l/meetup-join/19%3ameeting")]
        public void ValidateMeetingUrl_AcceptsValidHttpsUrls(string rawUrl, string expected)
        {
            ValidationResult result = FormInputValidator.ValidateMeetingUrl(rawUrl);

            Assert.True(result.IsValid);
            Assert.Equal("Meeting link", result.FieldName);
            Assert.Equal(expected, result.NormalizedValue);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public void ValidateTaskText_RejectsBlankTask_WithRequiredErrorAndExample(string rawInput)
        {
            ValidationResult result = FormInputValidator.ValidateTaskText(rawInput);

            Assert.False(result.IsValid);
            Assert.Equal("Task", result.FieldName);
            Assert.Contains("required", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("4:00 PM", result.Suggestion, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData("4pm", "4:00 PM")]
        [InlineData("4 pm", "4:00 PM")]
        [InlineData("4:30pm", "4:30 PM")]
        [InlineData("4:30 PM", "4:30 PM")]
        [InlineData("12:00am", "12:00 AM")]
        [InlineData("14:00", "2:00 PM")]
        [InlineData("9:15", "9:15 AM")]
        [InlineData("00:30", "12:30 AM")]
        [InlineData("4:00   pm", "4:00 PM")]
        public void ValidateInlineTaskTime_AcceptsValidTimes_AndNormalizesTo12HourFormat(
            string rawTime, string expected)
        {
            ValidationResult result = FormInputValidator.ValidateInlineTaskTime(rawTime);

            Assert.True(result.IsValid);
            Assert.Equal("Task time", result.FieldName);
            Assert.Equal(expected, result.NormalizedValue);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("25:99")]
        [InlineData("24:00")]
        [InlineData("13pm")]
        [InlineData("0am")]
        [InlineData("9:75")]
        [InlineData("4:5")]
        [InlineData("soon")]
        public void ValidateInlineTaskTime_RejectsInvalidTimes_WithExampleAndTimePickerSuggestion(string rawTime)
        {
            ValidationResult result = FormInputValidator.ValidateInlineTaskTime(rawTime);

            Assert.False(result.IsValid);
            Assert.Equal("Task time", result.FieldName);
            Assert.Contains("4:00 PM", result.Suggestion, StringComparison.Ordinal);
            Assert.Contains("time picker", result.Suggestion, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void ValidateTaskInput_RejectsEmptyTask()
        {
            ValidationResult result = FormInputValidator.ValidateTaskInput("   ", null, out string cleanTitle, out string dueTime);

            Assert.False(result.IsValid);
            Assert.Equal(string.Empty, cleanTitle);
            Assert.Null(dueTime);
        }

        [Fact]
        public void ValidateTaskInput_ExtractsValidInlineTime_AndStripsItFromTitle()
        {
            ValidationResult result = FormInputValidator.ValidateTaskInput(
                "Submit report at 4pm",
                null,
                out string cleanTitle,
                out string dueTime);

            Assert.True(result.IsValid);
            Assert.Equal("Submit report", cleanTitle);
            Assert.Equal("4:00 PM", dueTime);
        }

        [Theory]
        [InlineData("Buy milk at 25:99")]
        [InlineData("Call Alex at 13pm")]
        [InlineData("Deploy build at 9:75")]
        public void ValidateTaskInput_BlocksMalformedInlineTime_WithSuggestion(string rawInput)
        {
            ValidationResult result = FormInputValidator.ValidateTaskInput(
                rawInput,
                null,
                out string cleanTitle,
                out string dueTime);

            Assert.False(result.IsValid);
            Assert.Equal("Task time", result.FieldName);
            Assert.Equal(string.Empty, cleanTitle);
            Assert.Null(dueTime);
            Assert.Contains("4:00 PM", result.Suggestion, StringComparison.Ordinal);
        }

        [Fact]
        public void ValidateTaskInput_RejectsTimeOnlyInputWithNoTitle()
        {
            ValidationResult result = FormInputValidator.ValidateTaskInput(
                "at 4pm",
                null,
                out string cleanTitle,
                out string dueTime);

            Assert.False(result.IsValid);
            Assert.Equal("Task", result.FieldName);
            Assert.Contains("required", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(string.Empty, cleanTitle);
        }

        [Fact]
        public void ValidateTaskInput_DoesNotMisclassifyPlainNumbersAfterAtAsTimes()
        {
            ValidationResult result = FormInputValidator.ValidateTaskInput(
                "Look at 3 options",
                null,
                out string cleanTitle,
                out string dueTime);

            Assert.True(result.IsValid);
            Assert.Equal("Look at 3 options", cleanTitle);
            Assert.Null(dueTime);
        }

        [Fact]
        public void ValidateTaskInput_PreservesPendingPickerTime_AndSkipsInlineTimeParsing()
        {
            ValidationResult result = FormInputValidator.ValidateTaskInput(
                "Call Alex at 25:99",
                "3:30 PM",
                out string cleanTitle,
                out string dueTime);

            Assert.True(result.IsValid);
            Assert.Equal("Call Alex at 25:99", cleanTitle);
            Assert.Equal("3:30 PM", dueTime);
        }

        [Theory]
        [InlineData("1", "1")]
        [InlineData("25", "25")]
        [InlineData("  60  ", "60")]
        [InlineData("240", "240")]
        public void ValidatePomodoroMinutes_AcceptsValuesWithinRange(string rawInput, string expected)
        {
            ValidationResult result = FormInputValidator.ValidatePomodoroMinutes(rawInput);

            Assert.True(result.IsValid);
            Assert.Equal("Focus duration", result.FieldName);
            Assert.Equal(expected, result.NormalizedValue);
        }

        [Theory]
        [InlineData("0", "1")]
        [InlineData("-5", "1")]
        [InlineData("-999999999999", "1")]
        [InlineData("241", "240")]
        [InlineData("500", "240")]
        [InlineData("999999999999", "240")]
        public void ValidatePomodoroMinutes_RejectsOutOfRangeValues_AndSuggestsNearestBound(
            string rawInput, string expectedBound)
        {
            ValidationResult result = FormInputValidator.ValidatePomodoroMinutes(rawInput);

            Assert.False(result.IsValid);
            Assert.Equal("Focus duration", result.FieldName);
            Assert.Contains("1", result.ErrorMessage, StringComparison.Ordinal);
            Assert.Contains("240", result.ErrorMessage, StringComparison.Ordinal);
            Assert.Contains(expectedBound, result.Suggestion, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("abc")]
        [InlineData("25.5")]
        [InlineData("25m")]
        [InlineData("+")]
        public void ValidatePomodoroMinutes_RejectsBlankOrNonNumericValues_WithRangeAndFallbackSuggestion(string rawInput)
        {
            ValidationResult result = FormInputValidator.ValidatePomodoroMinutes(rawInput, 1, 240, fallbackMinutes: 25);

            Assert.False(result.IsValid);
            Assert.Equal("Focus duration", result.FieldName);
            Assert.Contains("1", result.ErrorMessage, StringComparison.Ordinal);
            Assert.Contains("240", result.ErrorMessage, StringComparison.Ordinal);
            Assert.Contains("25", result.Suggestion, StringComparison.Ordinal);
        }

        [Fact]
        public void ValidatePomodoroMinutes_SupportsCustomBreakRange()
        {
            ValidationResult tooHigh = FormInputValidator.ValidatePomodoroMinutes("90", 1, 60, fallbackMinutes: 5);
            ValidationResult valid = FormInputValidator.ValidatePomodoroMinutes("60", 1, 60, fallbackMinutes: 5);

            Assert.False(tooHigh.IsValid);
            Assert.Contains("60", tooHigh.ErrorMessage, StringComparison.Ordinal);
            Assert.Contains("60", tooHigh.Suggestion, StringComparison.Ordinal);
            Assert.True(valid.IsValid);
            Assert.Equal("60", valid.NormalizedValue);
        }

        [Fact]
        public void FormatErrorText_IncludesExplicitErrorPrefixAndSuggestion()
        {
            ValidationResult invalid = FormInputValidator.ValidateCalendarTime("99:99");
            ValidationResult valid = FormInputValidator.ValidateCalendarTime("14:00");
            ValidationResult noSuggestion = ValidationResult.Failure("Field", "Something failed.", "");

            string formatted = FormInputValidator.FormatErrorText(invalid);

            Assert.StartsWith("Error: ", formatted, StringComparison.Ordinal);
            Assert.Contains(invalid.ErrorMessage, formatted, StringComparison.Ordinal);
            Assert.Contains(invalid.Suggestion, formatted, StringComparison.Ordinal);
            Assert.Equal("Error: Something failed.", FormInputValidator.FormatErrorText(noSuggestion));
            Assert.Equal(string.Empty, FormInputValidator.FormatErrorText(valid));
            Assert.Equal(string.Empty, FormInputValidator.FormatErrorText(null));
        }
    }
}
