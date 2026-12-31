using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace IslandOS.UI
{
    /// <summary>
    /// Structured validation outcome returned by <see cref="FormInputValidator"/> so UI handlers
    /// can present consistent inline errors and correction suggestions.
    /// </summary>
    public sealed class ValidationResult
    {
        public bool IsValid { get; }
        public string FieldName { get; }
        public string ErrorMessage { get; }
        public string Suggestion { get; }
        public string NormalizedValue { get; }

        private ValidationResult(
            bool isValid,
            string fieldName,
            string errorMessage,
            string suggestion,
            string normalizedValue)
        {
            IsValid = isValid;
            FieldName = fieldName ?? string.Empty;
            ErrorMessage = errorMessage ?? string.Empty;
            Suggestion = suggestion ?? string.Empty;
            NormalizedValue = normalizedValue ?? string.Empty;
        }

        public static ValidationResult Success(string fieldName, string normalizedValue)
        {
            return new ValidationResult(
                isValid: true,
                fieldName: fieldName,
                errorMessage: string.Empty,
                suggestion: string.Empty,
                normalizedValue: normalizedValue);
        }

        public static ValidationResult Failure(string fieldName, string errorMessage, string suggestion)
        {
            return new ValidationResult(
                isValid: false,
                fieldName: fieldName,
                errorMessage: errorMessage,
                suggestion: suggestion,
                normalizedValue: string.Empty);
        }
    }

    /// <summary>
    /// Pure C# validation rules for Calendar, Tasks, and Pomodoro form inputs.
    /// Linked directly into IslandOS.Tests for platform-neutral unit testing.
    /// </summary>
    public static class FormInputValidator
    {
        public const int DefaultMinPomodoroMinutes = 1;
        public const int DefaultMaxPomodoroMinutes = 240;

        // Matches inline task time clauses that look like a time expression:
        // either containing a colon (e.g. "at 14:00", "at 25:99", "at 4:30 pm")
        // or an explicit am/pm suffix (e.g. "at 4pm", "at 13pm").
        // Plain numbers without a colon or am/pm (e.g. "Look at 3 options") are not treated as times.
        private static readonly Regex InlineTaskTimeCandidateRegex = new Regex(
            @"\bat\s+(?<time>\d{1,2}:\d{1,2}(?:\s*(?:am|pm))?|\d{1,2}\s*(?:am|pm))\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly string[] CalendarTimeFormats = { "H:mm", "HH:mm" };
        private static readonly string[] InlineTaskTime12HourFormats = { "h:mm tt", "h:mmtt", "h tt", "htt" };
        private static readonly string[] InlineTaskTime24HourFormats = { "H:mm", "HH:mm" };

        /// <summary>
        /// Formats a failed <see cref="ValidationResult"/> into a concise, non-color-only
        /// inline message with an explicit "Error:" prefix and correction suggestion.
        /// </summary>
        public static string FormatErrorText(ValidationResult result)
        {
            if (result == null || result.IsValid)
            {
                return string.Empty;
            }

            if (string.IsNullOrWhiteSpace(result.Suggestion))
            {
                return $"Error: {result.ErrorMessage}";
            }

            return $"Error: {result.ErrorMessage} {result.Suggestion}";
        }

        /// <summary>
        /// Validates a Calendar event title (required field, WCAG G83).
        /// </summary>
        public static ValidationResult ValidateCalendarTitle(string rawTitle)
        {
            string trimmed = rawTitle?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(trimmed))
            {
                return ValidationResult.Failure(
                    fieldName: "Event title",
                    errorMessage: "Event title is required.",
                    suggestion: "Enter a title or paste an https:// meeting link.");
            }

            return ValidationResult.Success("Event title", trimmed);
        }

        /// <summary>
        /// Validates a Calendar event time in 24-hour HH:mm format (WCAG G85 + G177).
        /// Blank input defaults to <paramref name="defaultTime"/> (or current local HH:mm).
        /// </summary>
        public static ValidationResult ValidateCalendarTime(string rawTime, string defaultTime = null)
        {
            string trimmed = rawTime?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(trimmed))
            {
                string fallback = !string.IsNullOrWhiteSpace(defaultTime)
                    ? defaultTime.Trim()
                    : DateTime.Now.ToString("HH:mm", CultureInfo.InvariantCulture);
                return ValidationResult.Success("Event time", fallback);
            }

            if (DateTime.TryParseExact(
                    trimmed,
                    CalendarTimeFormats,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out DateTime parsed))
            {
                return ValidationResult.Success(
                    "Event time",
                    parsed.ToString("HH:mm", CultureInfo.InvariantCulture));
            }

            return ValidationResult.Failure(
                fieldName: "Event time",
                errorMessage: "Event time must use 24-hour HH:mm format.",
                suggestion: "Try 14:00 or leave blank for current time.");
        }

        /// <summary>
        /// Validates a Calendar meeting URL using <see cref="CalendarMeetingHelper.TryParseAllowedMeetingUri"/>.
        /// </summary>
        public static ValidationResult ValidateMeetingUrl(string rawUrl)
        {
            string trimmed = rawUrl?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(trimmed))
            {
                return ValidationResult.Failure(
                    fieldName: "Meeting link",
                    errorMessage: "Meeting link is missing.",
                    suggestion: "Check that the event includes a valid https:// URL.");
            }

            if (CalendarMeetingHelper.TryParseAllowedMeetingUri(trimmed, out _))
            {
                return ValidationResult.Success("Meeting link", trimmed);
            }

            if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            {
                return ValidationResult.Failure(
                    fieldName: "Meeting link",
                    errorMessage: "Meeting link must use https://.",
                    suggestion: "Update http:// to https:// and try again.");
            }

            return ValidationResult.Failure(
                fieldName: "Meeting link",
                errorMessage: "Meeting link is not a valid https:// URL.",
                suggestion: "Check that the URL starts with https://, such as https://zoom.us/j/123.");
        }

        /// <summary>
        /// Validates that task input text is non-empty (WCAG G83).
        /// </summary>
        public static ValidationResult ValidateTaskText(string rawInput)
        {
            string trimmed = rawInput?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(trimmed))
            {
                return ValidationResult.Failure(
                    fieldName: "Task",
                    errorMessage: "Task title is required.",
                    suggestion: "Enter a task such as \"Review notes at 4:00 PM\".");
            }

            return ValidationResult.Success("Task", trimmed);
        }

        /// <summary>
        /// Validates an inline task time expression (e.g. "4pm", "4:00 PM", "14:30")
        /// and normalizes it to 12-hour "h:mm tt" format (WCAG G85 + G177).
        /// </summary>
        public static ValidationResult ValidateInlineTaskTime(string rawTimeText)
        {
            string trimmed = rawTimeText?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(trimmed))
            {
                return ValidationResult.Failure(
                    fieldName: "Task time",
                    errorMessage: "Inline task time is invalid.",
                    suggestion: "Try \"at 4:00 PM\" or use the time picker button.");
            }

            // Collapse multiple internal spaces between time and am/pm (e.g., "4:00   pm" -> "4:00 pm")
            string normalizedInput = Regex.Replace(trimmed, @"\s+", " ");
            bool hasMeridiem = normalizedInput.EndsWith("am", StringComparison.OrdinalIgnoreCase)
                            || normalizedInput.EndsWith("pm", StringComparison.OrdinalIgnoreCase);

            // In 12-hour clock format with AM/PM, hour 0 (e.g., "0am", "0:30pm") is invalid even though
            // DateTime.TryParseExact("0am", "htt") accepts it.
            if (hasMeridiem && Regex.IsMatch(normalizedInput, @"^0+(?::|\s|[ap]m)", RegexOptions.IgnoreCase))
            {
                return ValidationResult.Failure(
                    fieldName: "Task time",
                    errorMessage: $"\"{trimmed}\" is not a valid task time.",
                    suggestion: "Try \"at 4:00 PM\" or use the time picker button.");
            }

            string[] formats = hasMeridiem ? InlineTaskTime12HourFormats : InlineTaskTime24HourFormats;
            if (DateTime.TryParseExact(
                    normalizedInput,
                    formats,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out DateTime parsed))
            {
                return ValidationResult.Success(
                    "Task time",
                    parsed.ToString("h:mm tt", CultureInfo.InvariantCulture));
            }

            return ValidationResult.Failure(
                fieldName: "Task time",
                errorMessage: $"\"{trimmed}\" is not a valid task time.",
                suggestion: "Try \"at 4:00 PM\" or use the time picker button.");
        }

        /// <summary>
        /// Validates full task input, extracting and validating any inline "at &lt;time&gt;" clause
        /// when <paramref name="pendingPickerTime"/> is not set.
        /// </summary>
        public static ValidationResult ValidateTaskInput(
            string rawInput,
            string pendingPickerTime,
            out string cleanTitle,
            out string dueTime)
        {
            cleanTitle = string.Empty;
            dueTime = pendingPickerTime;

            ValidationResult textResult = ValidateTaskText(rawInput);
            if (!textResult.IsValid)
            {
                return textResult;
            }

            string trimmed = textResult.NormalizedValue;
            cleanTitle = trimmed;

            if (string.IsNullOrEmpty(dueTime))
            {
                Match match = InlineTaskTimeCandidateRegex.Match(trimmed);
                if (match.Success)
                {
                    string rawTimeToken = match.Groups["time"].Value;
                    ValidationResult timeResult = ValidateInlineTaskTime(rawTimeToken);
                    if (!timeResult.IsValid)
                    {
                        cleanTitle = string.Empty;
                        return timeResult;
                    }

                    string strippedTitle = trimmed.Remove(match.Index, match.Length).Trim();
                    strippedTitle = Regex.Replace(strippedTitle, @"\s{2,}", " ");
                    if (string.IsNullOrWhiteSpace(strippedTitle))
                    {
                        cleanTitle = string.Empty;
                        return ValidationResult.Failure(
                            fieldName: "Task",
                            errorMessage: "Task title is required before the time.",
                            suggestion: "Try \"Review notes at 4:00 PM\".");
                    }

                    cleanTitle = strippedTitle;
                    dueTime = timeResult.NormalizedValue;
                }
            }

            return ValidationResult.Success("Task", cleanTitle);
        }

        /// <summary>
        /// Validates Pomodoro custom duration minutes within [<paramref name="minMinutes"/>, <paramref name="maxMinutes"/>]
        /// without silent clamping or reverting (WCAG G84 + G177).
        /// </summary>
        public static ValidationResult ValidatePomodoroMinutes(
            string rawInput,
            int minMinutes = DefaultMinPomodoroMinutes,
            int maxMinutes = DefaultMaxPomodoroMinutes,
            int fallbackMinutes = 25)
        {
            int safeFallback = Math.Clamp(fallbackMinutes, minMinutes, maxMinutes);
            string trimmed = rawInput?.Trim() ?? string.Empty;

            if (string.IsNullOrEmpty(trimmed))
            {
                return ValidationResult.Failure(
                    fieldName: "Focus duration",
                    errorMessage: $"Duration must be between {minMinutes} and {maxMinutes} minutes.",
                    suggestion: $"Try {safeFallback}.");
            }

            if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out int minutes))
            {
                if (minutes < minMinutes)
                {
                    return ValidationResult.Failure(
                        fieldName: "Focus duration",
                        errorMessage: $"Duration must be between {minMinutes} and {maxMinutes} minutes.",
                        suggestion: $"Try {minMinutes}.");
                }

                if (minutes > maxMinutes)
                {
                    return ValidationResult.Failure(
                        fieldName: "Focus duration",
                        errorMessage: $"Duration must be between {minMinutes} and {maxMinutes} minutes.",
                        suggestion: $"Try {maxMinutes}.");
                }

                return ValidationResult.Success(
                    "Focus duration",
                    minutes.ToString(CultureInfo.InvariantCulture));
            }

            // Handle integer strings that overflow Int32 (e.g. "999999999999" or "-999999999999")
            // so users still receive a nearest-bound suggestion.
            if (IsSignedIntegerLiteral(trimmed))
            {
                int nearestBound = trimmed[0] == '-' ? minMinutes : maxMinutes;
                return ValidationResult.Failure(
                    fieldName: "Focus duration",
                    errorMessage: $"Duration must be between {minMinutes} and {maxMinutes} minutes.",
                    suggestion: $"Try {nearestBound}.");
            }

            return ValidationResult.Failure(
                fieldName: "Focus duration",
                errorMessage: $"Enter a whole number from {minMinutes} to {maxMinutes} minutes.",
                suggestion: $"Try {safeFallback}.");
        }

        private static bool IsSignedIntegerLiteral(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return false;
            }

            int start = (value[0] == '+' || value[0] == '-') ? 1 : 0;
            if (start >= value.Length)
            {
                return false;
            }

            for (int i = start; i < value.Length; i++)
            {
                if (value[i] < '0' || value[i] > '9')
                {
                    return false;
                }
            }

            return true;
        }
    }
}
