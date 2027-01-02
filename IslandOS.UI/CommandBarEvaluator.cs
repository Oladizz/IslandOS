using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace IslandOS.UI
{
    public enum CommandBarResultKind
    {
        None = 0,
        Calculation = 1,
        UnitConversion = 2,
        TimezoneConversion = 3,
        Command = 4,
        Unsupported = 5,
        Unmatched = 6
    }

    public sealed class CommandBarEvaluation
    {
        public static readonly CommandBarEvaluation Empty = new CommandBarEvaluation(
            CommandBarResultKind.None,
            string.Empty,
            string.Empty,
            string.Empty,
            string.Empty,
            null);

        public CommandBarResultKind Kind { get; }
        public string DisplayText { get; }
        public string CopyText { get; }
        public string CategoryBadge { get; }
        public string ActionHint { get; }
        public VoiceIntent MatchedIntent { get; }

        public bool HasResult => Kind != CommandBarResultKind.None;
        public bool CanCopy =>
            (Kind == CommandBarResultKind.Calculation ||
             Kind == CommandBarResultKind.UnitConversion ||
             Kind == CommandBarResultKind.TimezoneConversion) &&
            !string.IsNullOrEmpty(CopyText);
        public bool CanExecute => Kind == CommandBarResultKind.Command && MatchedIntent?.IsMatched == true;

        public CommandBarEvaluation(
            CommandBarResultKind kind,
            string displayText,
            string copyText,
            string categoryBadge,
            string actionHint,
            VoiceIntent matchedIntent = null)
        {
            Kind = kind;
            DisplayText = displayText ?? string.Empty;
            CopyText = copyText ?? string.Empty;
            CategoryBadge = categoryBadge ?? string.Empty;
            ActionHint = actionHint ?? string.Empty;
            MatchedIntent = matchedIntent;
        }
    }

    /// <summary>
    /// 100% offline, deterministic evaluator for the persistent top command &amp; calculator bar.
    /// Supports imperative VoiceIntent commands, arithmetic expressions (with parentheses,
    /// percentages, and common math functions), unit conversions (length, weight, temperature,
    /// data size, duration), timezone conversions via .NET TimeZoneInfo, and offline currency notices.
    /// </summary>
    public static class CommandBarEvaluator
    {
        private enum UnitCategory
        {
            Length,
            Weight,
            Temperature,
            DataSize,
            Duration
        }

        private readonly struct UnitDefinition
        {
            public UnitCategory Category { get; }
            public string CanonicalSymbol { get; }
            public double FactorToBase { get; }

            public UnitDefinition(UnitCategory category, string canonicalSymbol, double factorToBase)
            {
                Category = category;
                CanonicalSymbol = canonicalSymbol;
                FactorToBase = factorToBase;
            }
        }

        private readonly struct TimezoneSpec
        {
            public string DisplayLabel { get; }
            public TimeSpan? FixedOffset { get; }
            public string WindowsId { get; }
            public string IanaId { get; }

            public TimezoneSpec(string displayLabel, TimeSpan fixedOffset)
            {
                DisplayLabel = displayLabel;
                FixedOffset = fixedOffset;
                WindowsId = null;
                IanaId = null;
            }

            public TimezoneSpec(string displayLabel, string windowsId, string ianaId)
            {
                DisplayLabel = displayLabel;
                FixedOffset = null;
                WindowsId = windowsId;
                IanaId = ianaId;
            }
        }

        private static readonly Regex CurrencyStandaloneRegex = new Regex(
            @"^(?:(?<sym>[$€£¥₦])\s*(?<amt>\d[\d,]*(?:\.\d+)?)|(?<amt2>\d[\d,]*(?:\.\d+)?)\s*(?<code>usd|eur|gbp|jpy|cad|aud|chf|cny|inr|ngn|zar|krw|brl|mxn|sgd|hkd|btc|eth|dollars?|euros?|pounds?|yen|naira))(?:\s+(?:to|in|as|->|=)\s+(?<target>[a-z$€£¥₦]+))?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex PercentOfRegex = new Regex(
            @"^(?<pct>[+-]?\d[\d,]*(?:\.\d+)?)\s*%\s+of\s+(?<val>.+)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex UnitConversionRegex = new Regex(
            @"^(?<val>[+-]?\d[\d,]*(?:\.\d+)?)\s*(?<from>°?[a-zA-Z]+)\s+(?:to|in|as|->|=)\s+(?<to>°?[a-zA-Z]+)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex TimezoneConversionRegex = new Regex(
            @"^(?<time>(?:now|\d{1,2}(?::\d{2})?\s*(?:am|pm)|\d{1,2}:\d{2}))\s+(?<from>[a-zA-Z0-9_+\-:/ ]+?)\s+(?:to|in|as|->)\s+(?<to>[a-zA-Z0-9_+\-:/ ]+?)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex CurrentTimeInTzRegex = new Regex(
            @"^(?:now|time|current\s+time)\s+(?:in|at)\s+(?<to>[a-zA-Z0-9_+\-:/ ]+?)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex FixedUtcOffsetRegex = new Regex(
            @"^(?:utc|gmt)\s*(?<sign>[+-])\s*(?<hours>\d{1,2})(?::?(?<mins>\d{2}))?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Dictionary<string, UnitDefinition> Units = BuildUnitTable();
        private static readonly Dictionary<string, TimezoneSpec> Timezones = BuildTimezoneTable();

        public static CommandBarEvaluation Evaluate(string rawInput, DateTimeOffset? nowOverride = null)
        {
            return Evaluate(rawInput, profile: null, nowOverride: nowOverride);
        }

        public static CommandBarEvaluation Evaluate(string rawInput, VoiceProfile profile, DateTimeOffset? nowOverride = null)
        {
            string trimmed = (rawInput ?? string.Empty).Trim();
            if (trimmed.Length == 0)
            {
                return CommandBarEvaluation.Empty;
            }

            string effective = profile != null
                ? VoicePersonalizer.ApplyCorrections(trimmed, profile)
                : trimmed;

            // 0. Resolve built-in or user-defined voice macros and custom aliases when a profile is available.
            if (profile != null)
            {
                if (VoicePersonalizer.TryResolveMacro(effective, profile, out var macro) && macro?.Commands?.Count > 0)
                {
                    string summary = string.IsNullOrWhiteSpace(macro.Name)
                        ? $"Run macro ({macro.Commands.Count} steps)"
                        : $"Macro: {macro.Name} ({macro.Commands.Count} steps)";
                    return new CommandBarEvaluation(
                        CommandBarResultKind.Command,
                        summary,
                        string.Empty,
                        "CMD",
                        "Enter to run");
                }

                if (VoicePersonalizer.TryResolveAlias(effective, profile, out string aliasTarget) &&
                    !string.IsNullOrWhiteSpace(aliasTarget))
                {
                    var aliasIntent = VoiceIntentParser.Parse(aliasTarget);
                    string preview = aliasIntent.IsMatched
                        ? FormatIntentPreview(aliasIntent)
                        : $"Run alias → {aliasTarget}";
                    return new CommandBarEvaluation(
                        CommandBarResultKind.Command,
                        preview,
                        string.Empty,
                        "CMD",
                        "Enter to run",
                        aliasIntent.IsMatched ? aliasIntent : null);
                }
            }

            // 1. Route imperative commands through VoiceIntentParser so all existing commands work.
            var intent = VoiceIntentParser.Parse(effective);
            if (intent.IsMatched)
            {
                string preview = FormatIntentPreview(intent);
                return new CommandBarEvaluation(
                    CommandBarResultKind.Command,
                    preview,
                    string.Empty,
                    "CMD",
                    "Enter to run",
                    intent);
            }

            // 2. Explicit offline currency check (no network calls allowed).
            if (TryEvaluateCurrencyUnsupported(effective, out var currencyResult))
            {
                return currencyResult;
            }

            // 3. Timezone conversion using .NET TimeZoneInfo.
            if (TryEvaluateTimezone(effective, nowOverride ?? DateTimeOffset.UtcNow, out var tzResult))
            {
                return tzResult;
            }

            // 4. Unit conversion (length, weight, temperature, data size, duration).
            if (TryEvaluateUnitConversion(effective, out var unitResult))
            {
                return unitResult;
            }

            // 5. Arithmetic expression evaluator (parentheses, percentages, functions).
            if (TryEvaluateMath(effective, out var mathResult))
            {
                return mathResult;
            }

            return new CommandBarEvaluation(
                CommandBarResultKind.Unmatched,
                $"No calculation or command match for \"{trimmed}\"",
                string.Empty,
                "INFO",
                "Try math, units, timezones, or \"help\"");
        }

        private static bool TryEvaluateCurrencyUnsupported(string input, out CommandBarEvaluation result)
        {
            result = null;
            if (!CurrencyStandaloneRegex.IsMatch(input))
            {
                return false;
            }

            result = new CommandBarEvaluation(
                CommandBarResultKind.Unsupported,
                "Currency conversion is unavailable offline",
                string.Empty,
                "OFFLINE",
                "No network");
            return true;
        }

        private static bool TryEvaluateTimezone(string input, DateTimeOffset referenceNow, out CommandBarEvaluation result)
        {
            result = null;

            var nowMatch = CurrentTimeInTzRegex.Match(input);
            if (nowMatch.Success)
            {
                string toToken = nowMatch.Groups["to"].Value.Trim();
                if (!TryResolveTimezone(toToken, out var toTz, out string toLabel))
                {
                    return false;
                }

                DateTimeOffset converted = TimeZoneInfo.ConvertTime(referenceNow, toTz);
                string formatted = $"{converted:HH:mm} {toLabel}";
                result = new CommandBarEvaluation(
                    CommandBarResultKind.TimezoneConversion,
                    $"Now in {toLabel} = {formatted}",
                    formatted,
                    "TIME",
                    "Enter to copy");
                return true;
            }

            var match = TimezoneConversionRegex.Match(input);
            if (!match.Success)
            {
                return false;
            }

            string timeToken = match.Groups["time"].Value.Trim();
            string fromToken = match.Groups["from"].Value.Trim();
            string toToken2 = match.Groups["to"].Value.Trim();

            if (!TryResolveTimezone(fromToken, out var fromTz, out string fromLabel) ||
                !TryResolveTimezone(toToken2, out var toTz2, out string toLabel2))
            {
                return false;
            }

            DateTimeOffset sourceInstant;
            bool prefer12Hour = false;
            string sourceTimeLabel;

            if (string.Equals(timeToken, "now", StringComparison.OrdinalIgnoreCase))
            {
                sourceInstant = TimeZoneInfo.ConvertTime(referenceNow, fromTz);
                sourceTimeLabel = $"{sourceInstant:HH:mm} {fromLabel}";
            }
            else
            {
                if (!TryParseClockTime(timeToken, out int hour, out int minute, out prefer12Hour))
                {
                    return false;
                }

                DateTimeOffset nowInFrom = TimeZoneInfo.ConvertTime(referenceNow, fromTz);
                DateTime localDateTime = new DateTime(
                    nowInFrom.Year,
                    nowInFrom.Month,
                    nowInFrom.Day,
                    hour,
                    minute,
                    0,
                    DateTimeKind.Unspecified);

                TimeSpan offset = fromTz.GetUtcOffset(localDateTime);
                sourceInstant = new DateTimeOffset(localDateTime, offset);
                sourceTimeLabel = prefer12Hour
                    ? $"{Format12Hour(sourceInstant)} {fromLabel}"
                    : $"{sourceInstant:HH:mm} {fromLabel}";
            }

            DateTimeOffset targetInstant = TimeZoneInfo.ConvertTime(sourceInstant, toTz2);
            int dayDiff = (targetInstant.Date - sourceInstant.Date).Days;
            string daySuffix = dayDiff == 1 ? " (+1d)" : dayDiff == -1 ? " (-1d)" : dayDiff != 0 ? $" ({dayDiff:+#;-#}d)" : string.Empty;

            string targetFormatted = prefer12Hour
                ? $"{Format12Hour(targetInstant)} {toLabel2}{daySuffix}"
                : $"{targetInstant:HH:mm} {toLabel2}{daySuffix}";

            result = new CommandBarEvaluation(
                CommandBarResultKind.TimezoneConversion,
                $"{sourceTimeLabel} = {targetFormatted}",
                targetFormatted,
                "TIME",
                "Enter to copy");
            return true;
        }

        private static string Format12Hour(DateTimeOffset dt)
        {
            return dt.ToString("h:mm tt", CultureInfo.InvariantCulture);
        }

        private static bool TryParseClockTime(string token, out int hour24, out int minute, out bool is12Hour)
        {
            hour24 = 0;
            minute = 0;
            is12Hour = false;

            string s = token.Trim().ToLowerInvariant();
            bool hasAm = s.EndsWith("am", StringComparison.Ordinal);
            bool hasPm = s.EndsWith("pm", StringComparison.Ordinal);
            if (hasAm || hasPm)
            {
                is12Hour = true;
                s = s.Substring(0, s.Length - 2).Trim();
            }

            string[] parts = s.Split(':');
            if (parts.Length == 1)
            {
                if (!is12Hour || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int h))
                {
                    return false;
                }
                if (h < 1 || h > 12) return false;
                hour24 = hasPm ? (h == 12 ? 12 : h + 12) : (h == 12 ? 0 : h);
                minute = 0;
                return true;
            }

            if (parts.Length == 2 &&
                int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int parsedHour) &&
                int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int parsedMinute) &&
                parsedMinute >= 0 && parsedMinute <= 59)
            {
                if (is12Hour)
                {
                    if (parsedHour < 1 || parsedHour > 12) return false;
                    hour24 = hasPm ? (parsedHour == 12 ? 12 : parsedHour + 12) : (parsedHour == 12 ? 0 : parsedHour);
                    minute = parsedMinute;
                    return true;
                }

                if (parsedHour >= 0 && parsedHour <= 23)
                {
                    hour24 = parsedHour;
                    minute = parsedMinute;
                    return true;
                }
            }

            return false;
        }

        private static bool TryResolveTimezone(string rawToken, out TimeZoneInfo tzInfo, out string label)
        {
            tzInfo = null;
            label = null;

            string token = (rawToken ?? string.Empty).Trim();
            if (token.Length == 0) return false;

            var offsetMatch = FixedUtcOffsetRegex.Match(token);
            if (offsetMatch.Success)
            {
                int sign = offsetMatch.Groups["sign"].Value == "-" ? -1 : 1;
                if (!int.TryParse(offsetMatch.Groups["hours"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int hrs))
                {
                    return false;
                }
                int mins = 0;
                if (offsetMatch.Groups["mins"].Success &&
                    !int.TryParse(offsetMatch.Groups["mins"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out mins))
                {
                    return false;
                }
                if (hrs > 14 || mins > 59) return false;

                var offset = new TimeSpan(sign * hrs, sign * mins, 0);
                string formattedLabel = mins == 0
                    ? $"UTC{(sign < 0 ? "-" : "+")}{hrs}"
                    : $"UTC{(sign < 0 ? "-" : "+")}{hrs}:{mins:D2}";
                tzInfo = TimeZoneInfo.CreateCustomTimeZone(formattedLabel, offset, formattedLabel, formattedLabel);
                label = formattedLabel;
                return true;
            }

            if (Timezones.TryGetValue(token, out var spec))
            {
                if (spec.FixedOffset.HasValue)
                {
                    tzInfo = spec.FixedOffset.Value == TimeSpan.Zero
                        ? TimeZoneInfo.Utc
                        : TimeZoneInfo.CreateCustomTimeZone(spec.DisplayLabel, spec.FixedOffset.Value, spec.DisplayLabel, spec.DisplayLabel);
                    label = spec.DisplayLabel;
                    return true;
                }

                if (TryFindSystemTimeZone(spec.IanaId, spec.WindowsId, out tzInfo))
                {
                    label = spec.DisplayLabel;
                    return true;
                }
            }

            // Direct .NET TimeZoneInfo ID lookup (e.g. "America/New_York" or "Pacific Standard Time")
            if (token.Length >= 3 && TryFindSystemTimeZone(token, token, out tzInfo))
            {
                label = token;
                return true;
            }

            return false;
        }

        private static bool TryFindSystemTimeZone(string firstId, string secondId, out TimeZoneInfo tzInfo)
        {
            tzInfo = null;
            if (!string.IsNullOrWhiteSpace(firstId))
            {
                try
                {
                    tzInfo = TimeZoneInfo.FindSystemTimeZoneById(firstId);
                    return true;
                }
                catch { }
            }

            if (!string.IsNullOrWhiteSpace(secondId) && !string.Equals(firstId, secondId, StringComparison.Ordinal))
            {
                try
                {
                    tzInfo = TimeZoneInfo.FindSystemTimeZoneById(secondId);
                    return true;
                }
                catch { }
            }

            return false;
        }

        private static bool TryEvaluateUnitConversion(string input, out CommandBarEvaluation result)
        {
            result = null;
            var match = UnitConversionRegex.Match(input);
            if (!match.Success)
            {
                return false;
            }

            string rawValue = match.Groups["val"].Value.Replace(",", string.Empty);
            if (!double.TryParse(rawValue, NumberStyles.Float, CultureInfo.InvariantCulture, out double amount) ||
                double.IsNaN(amount) || double.IsInfinity(amount))
            {
                return false;
            }

            string fromKey = match.Groups["from"].Value.Trim();
            string toKey = match.Groups["to"].Value.Trim();

            if (!Units.TryGetValue(fromKey, out var fromUnit) ||
                !Units.TryGetValue(toKey, out var toUnit) ||
                fromUnit.Category != toUnit.Category)
            {
                return false;
            }

            double converted;
            if (fromUnit.Category == UnitCategory.Temperature)
            {
                converted = ConvertTemperature(amount, fromUnit.CanonicalSymbol, toUnit.CanonicalSymbol);
            }
            else
            {
                double baseValue = amount * fromUnit.FactorToBase;
                converted = baseValue / toUnit.FactorToBase;
            }

            if (double.IsNaN(converted) || double.IsInfinity(converted))
            {
                return false;
            }

            string formattedInput = FormatNumberForDisplay(amount, maxDecimals: 6);
            string formattedOutput = FormatNumberForDisplay(converted, maxDecimals: 4);
            string copyValue = $"{FormatNumberForCopy(converted, maxDecimals: 4)} {toUnit.CanonicalSymbol}";
            string displayValue = $"{formattedInput} {fromUnit.CanonicalSymbol} = {formattedOutput} {toUnit.CanonicalSymbol}";

            result = new CommandBarEvaluation(
                CommandBarResultKind.UnitConversion,
                displayValue,
                copyValue,
                "UNIT",
                "Enter to copy");
            return true;
        }

        private static double ConvertTemperature(double value, string fromSymbol, string toSymbol)
        {
            if (fromSymbol == toSymbol) return value;

            double celsius = fromSymbol switch
            {
                "°C" => value,
                "°F" => (value - 32.0) * 5.0 / 9.0,
                "K" => value - 273.15,
                _ => value
            };

            return toSymbol switch
            {
                "°C" => celsius,
                "°F" => (celsius * 9.0 / 5.0) + 32.0,
                "K" => celsius + 273.15,
                _ => celsius
            };
        }

        private static bool TryEvaluateMath(string input, out CommandBarEvaluation result)
        {
            result = null;

            // Handle "X% of Y" syntax (e.g., "18% of 240", "12.5% of (400 + 80)")
            var pctMatch = PercentOfRegex.Match(input);
            if (pctMatch.Success)
            {
                string pctStr = pctMatch.Groups["pct"].Value.Replace(",", string.Empty);
                string rhsExpr = pctMatch.Groups["val"].Value.Trim();
                if (double.TryParse(pctStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double pct))
                {
                    var rhsParser = new MathExpressionParser(rhsExpr);
                    if (rhsParser.TryEvaluate(out double rhsValue, out string rhsError, out _))
                    {
                        double ans = (pct / 100.0) * rhsValue;
                        return TryBuildMathResult(ans, null, out result);
                    }
                    if (!string.IsNullOrEmpty(rhsError))
                    {
                        return TryBuildMathResult(double.NaN, rhsError, out result);
                    }
                }
            }

            var parser = new MathExpressionParser(input);
            if (!parser.TryEvaluate(out double value, out string error, out bool hasOperation))
            {
                if (!string.IsNullOrEmpty(error))
                {
                    return TryBuildMathResult(double.NaN, error, out result);
                }
                return false;
            }

            // Do not treat a bare single number like "42" as a calculation unless an operator,
            // percentage, function, constant, or grouping was used.
            if (!hasOperation)
            {
                return false;
            }

            return TryBuildMathResult(value, null, out result);
        }

        private static bool TryBuildMathResult(double value, string error, out CommandBarEvaluation result)
        {
            if (!string.IsNullOrEmpty(error))
            {
                result = new CommandBarEvaluation(
                    CommandBarResultKind.Unsupported,
                    error,
                    string.Empty,
                    "CALC",
                    string.Empty);
                return true;
            }

            if (double.IsNaN(value) || double.IsInfinity(value))
            {
                result = new CommandBarEvaluation(
                    CommandBarResultKind.Unsupported,
                    "Math result out of range",
                    string.Empty,
                    "CALC",
                    string.Empty);
                return true;
            }

            string displayNum = FormatNumberForDisplay(value, maxDecimals: 10);
            string copyNum = FormatNumberForCopy(value, maxDecimals: 10);

            result = new CommandBarEvaluation(
                CommandBarResultKind.Calculation,
                $"= {displayNum}",
                copyNum,
                "CALC",
                "Enter to copy");
            return true;
        }

        private static double CleanFloatingNoise(double value, int maxDecimals)
        {
            if (Math.Abs(value) < 1e-12) return 0.0;
            if (Math.Abs(value) < 1e14)
            {
                return Math.Round(value, Math.Min(maxDecimals, 10), MidpointRounding.AwayFromZero);
            }
            return value;
        }

        private static string FormatNumberForDisplay(double value, int maxDecimals)
        {
            double cleaned = CleanFloatingNoise(value, maxDecimals);
            if (Math.Abs(cleaned) >= 1e15 || (cleaned != 0.0 && Math.Abs(cleaned) < 1e-8))
            {
                return cleaned.ToString("G10", CultureInfo.InvariantCulture);
            }

            string decimals = new string('#', maxDecimals);
            return cleaned.ToString($"#,##0.{decimals}", CultureInfo.InvariantCulture);
        }

        private static string FormatNumberForCopy(double value, int maxDecimals)
        {
            double cleaned = CleanFloatingNoise(value, maxDecimals);
            if (Math.Abs(cleaned) >= 1e15 || (cleaned != 0.0 && Math.Abs(cleaned) < 1e-8))
            {
                return cleaned.ToString("G10", CultureInfo.InvariantCulture);
            }

            string decimals = new string('#', maxDecimals);
            return cleaned.ToString($"0.{decimals}", CultureInfo.InvariantCulture);
        }

        private static string FormatIntentPreview(VoiceIntent intent)
        {
            return intent.Kind switch
            {
                VoiceIntentKind.Help => "Show available IslandOS commands",
                VoiceIntentKind.OpenApp => $"Launch {intent.Target}",
                VoiceIntentKind.OpenUrl => $"Open {intent.Target}",
                VoiceIntentKind.WebSearch => $"Search web for \"{intent.Target}\"",
                VoiceIntentKind.OpenWindowsSetting => $"Open Windows Settings ({intent.Target})",
                VoiceIntentKind.SetVolume => $"Set volume to {intent.NumericValue ?? 0}%",
                VoiceIntentKind.AdjustVolume => (intent.NumericValue ?? 0) >= 0 ? "Increase volume" : "Decrease volume",
                VoiceIntentKind.SetMute => intent.BoolValue == true ? "Mute system audio" : "Unmute system audio",
                VoiceIntentKind.SetBrightness => $"Set brightness to {intent.NumericValue ?? 50}%",
                VoiceIntentKind.AdjustBrightness => (intent.NumericValue ?? 0) >= 0 ? "Increase brightness" : "Decrease brightness",
                VoiceIntentKind.SetMicMute => intent.BoolValue == true ? "Mute microphone" : "Unmute microphone",
                VoiceIntentKind.MediaCommand => intent.Target switch
                {
                    "play" => "Play media",
                    "pause" => "Pause media",
                    "next" => "Next track",
                    "prev" => "Previous track",
                    _ => $"Media: {intent.Target}"
                },
                VoiceIntentKind.RecorderCommand => $"Screen recorder: {intent.Target}",
                VoiceIntentKind.DataGuardToggle => intent.BoolValue == true ? "Enable Data Guard" : "Disable Data Guard",
                VoiceIntentKind.DataGuardAppRule => intent.BoolValue == true ? $"Allow {intent.Target} in Data Guard" : $"Block {intent.Target} in Data Guard",
                VoiceIntentKind.AddTask => $"Add task: {intent.Target}",
                VoiceIntentKind.StartFocusTimer => $"Start {intent.NumericValue ?? 25}m focus timer",
                VoiceIntentKind.FocusTimerControl => intent.Target switch
                {
                    "pause" => "Pause focus timer",
                    "resume" => "Resume focus timer",
                    "reset" => "Reset focus timer",
                    "skip" => "Skip focus phase",
                    "break" => intent.NumericValue.HasValue ? $"Start {intent.NumericValue.Value}m break" : "Start break",
                    "extend" => $"Add {intent.NumericValue ?? 5}m to focus timer",
                    _ => $"Focus timer: {intent.Target}"
                },
                VoiceIntentKind.TaskControl => $"Tasks: {intent.Target}" + (string.IsNullOrWhiteSpace(intent.Detail) ? string.Empty : $" \"{intent.Detail}\""),
                VoiceIntentKind.SetShellStyle => $"Switch shell style to {intent.Target}",
                VoiceIntentKind.SetFocusUiMode => intent.BoolValue == true ? "Enable compact tabs" : "Disable compact tabs",
                VoiceIntentKind.OpenIslandTab => $"Switch to {intent.Target} tab",
                VoiceIntentKind.CheckForUpdates => "Check for IslandOS updates",
                VoiceIntentKind.LockScreen => "Lock Windows screen",
                VoiceIntentKind.TakeScreenshot => "Take a screenshot",
                VoiceIntentKind.LiveTextCopy => "Copy text from screen (Live Text)",
                VoiceIntentKind.OpenScreenshotsFolder => "Open screenshots folder",
                VoiceIntentKind.IslandWindowControl => $"Island window: {intent.Target.Replace('_', ' ')}",
                VoiceIntentKind.IslandSettingToggle => $"Set {intent.Target.Replace('_', ' ')} {(intent.BoolValue == true ? "on" : "off")}",
                VoiceIntentKind.ClipboardControl => "Clear clipboard history",
                VoiceIntentKind.ShelfControl => "Clear shelf items",
                VoiceIntentKind.OptimizeMemory => "Optimize system memory",
                VoiceIntentKind.ActiveWindowAction => intent.Target switch
                {
                    "pin" => "Pin active window on top",
                    "unpin" => "Unpin active window",
                    "unpin_all" => "Unpin all windows",
                    "record" => "Record active window",
                    "allow" => "Allow active app in Data Guard",
                    "block" => "Block active app in Data Guard",
                    _ => $"Active window: {intent.Target}"
                },
                VoiceIntentKind.KeepAwakeControl => intent.BoolValue == true
                    ? (intent.NumericValue.HasValue ? $"Keep awake for {intent.NumericValue.Value}m" : "Enable Keep Awake")
                    : "Disable Keep Awake",
                VoiceIntentKind.PickColor => "Launch screen color picker",
                _ => $"Run \"{intent.RawText}\""
            };
        }

        private static Dictionary<string, UnitDefinition> BuildUnitTable()
        {
            var map = new Dictionary<string, UnitDefinition>(StringComparer.OrdinalIgnoreCase);

            void Add(UnitCategory cat, string symbol, double factor, params string[] aliases)
            {
                var def = new UnitDefinition(cat, symbol, factor);
                map[symbol] = def;
                foreach (string alias in aliases)
                {
                    map[alias] = def;
                }
            }

            // Length (base: meter)
            Add(UnitCategory.Length, "mm", 0.001, "millimeter", "millimeters", "millimetre", "millimetres");
            Add(UnitCategory.Length, "cm", 0.01, "centimeter", "centimeters", "centimetre", "centimetres");
            Add(UnitCategory.Length, "m", 1.0, "meter", "meters", "metre", "metres");
            Add(UnitCategory.Length, "km", 1000.0, "kilometer", "kilometers", "kilometre", "kilometres");
            Add(UnitCategory.Length, "in", 0.0254, "inch", "inches");
            Add(UnitCategory.Length, "ft", 0.3048, "foot", "feet");
            Add(UnitCategory.Length, "yd", 0.9144, "yard", "yards");
            Add(UnitCategory.Length, "mi", 1609.344, "mile", "miles");
            Add(UnitCategory.Length, "nmi", 1852.0, "nauticalmile", "nauticalmiles");

            // Weight / Mass (base: kilogram)
            Add(UnitCategory.Weight, "mg", 1e-6, "milligram", "milligrams");
            Add(UnitCategory.Weight, "g", 0.001, "gram", "grams");
            Add(UnitCategory.Weight, "kg", 1.0, "kilogram", "kilograms", "kilo", "kilos");
            Add(UnitCategory.Weight, "oz", 0.028349523125, "ounce", "ounces");
            Add(UnitCategory.Weight, "lb", 0.45359237, "lbs", "pound", "pounds");
            Add(UnitCategory.Weight, "st", 6.35029318, "stone", "stones");
            Add(UnitCategory.Weight, "t", 1000.0, "tonne", "tonnes", "ton", "tons");

            // Temperature (handled specially via ConvertTemperature)
            Add(UnitCategory.Temperature, "°C", 1.0, "c", "celsius", "centigrade");
            Add(UnitCategory.Temperature, "°F", 1.0, "f", "fahrenheit");
            Add(UnitCategory.Temperature, "K", 1.0, "k", "kelvin");

            // Data Size (base: byte; SI decimal for KB/MB/GB/TB/PB, IEC binary for KiB/MiB/GiB/TiB)
            Add(UnitCategory.DataSize, "B", 1.0, "b", "byte", "bytes");
            Add(UnitCategory.DataSize, "KB", 1000.0, "kb", "kilobyte", "kilobytes");
            Add(UnitCategory.DataSize, "MB", 1_000_000.0, "mb", "megabyte", "megabytes");
            Add(UnitCategory.DataSize, "GB", 1_000_000_000.0, "gb", "gigabyte", "gigabytes");
            Add(UnitCategory.DataSize, "TB", 1_000_000_000_000.0, "tb", "terabyte", "terabytes");
            Add(UnitCategory.DataSize, "PB", 1_000_000_000_000_000.0, "pb", "petabyte", "petabytes");
            Add(UnitCategory.DataSize, "KiB", 1024.0, "kib", "kibibyte", "kibibytes");
            Add(UnitCategory.DataSize, "MiB", 1024.0 * 1024.0, "mib", "mebibyte", "mebibytes");
            Add(UnitCategory.DataSize, "GiB", 1024.0 * 1024.0 * 1024.0, "gib", "gibibyte", "gibibytes");
            Add(UnitCategory.DataSize, "TiB", 1024.0 * 1024.0 * 1024.0 * 1024.0, "tib", "tebibyte", "tebibytes");

            // Duration (base: second)
            Add(UnitCategory.Duration, "ms", 0.001, "millisecond", "milliseconds");
            Add(UnitCategory.Duration, "s", 1.0, "sec", "secs", "second", "seconds");
            Add(UnitCategory.Duration, "min", 60.0, "mins", "minute", "minutes");
            Add(UnitCategory.Duration, "hr", 3600.0, "hrs", "h", "hour", "hours");
            Add(UnitCategory.Duration, "day", 86400.0, "days", "d");
            Add(UnitCategory.Duration, "wk", 604800.0, "wks", "week", "weeks");

            return map;
        }

        private static Dictionary<string, TimezoneSpec> BuildTimezoneTable()
        {
            var map = new Dictionary<string, TimezoneSpec>(StringComparer.OrdinalIgnoreCase);

            void AddFixed(string label, TimeSpan offset, params string[] aliases)
            {
                var spec = new TimezoneSpec(label, offset);
                map[label] = spec;
                foreach (string alias in aliases)
                {
                    map[alias] = spec;
                }
            }

            void AddZone(string label, string windowsId, string ianaId, params string[] aliases)
            {
                var spec = new TimezoneSpec(label, windowsId, ianaId);
                map[label] = spec;
                foreach (string alias in aliases)
                {
                    map[alias] = spec;
                }
            }

            // Standard fixed-offset abbreviations (deterministic across DST & OS)
            AddFixed("UTC", TimeSpan.Zero, "z", "zulu");
            AddFixed("GMT", TimeSpan.Zero);
            AddFixed("EST", TimeSpan.FromHours(-5));
            AddFixed("EDT", TimeSpan.FromHours(-4));
            AddFixed("CST", TimeSpan.FromHours(-6));
            AddFixed("CDT", TimeSpan.FromHours(-5));
            AddFixed("MST", TimeSpan.FromHours(-7));
            AddFixed("MDT", TimeSpan.FromHours(-6));
            AddFixed("PST", TimeSpan.FromHours(-8));
            AddFixed("PDT", TimeSpan.FromHours(-7));
            AddFixed("AKST", TimeSpan.FromHours(-9));
            AddFixed("HST", TimeSpan.FromHours(-10));
            AddFixed("BST", TimeSpan.FromHours(1));
            AddFixed("CET", TimeSpan.FromHours(1));
            AddFixed("CEST", TimeSpan.FromHours(2));
            AddFixed("EET", TimeSpan.FromHours(2));
            AddFixed("EEST", TimeSpan.FromHours(3));
            AddFixed("WAT", TimeSpan.FromHours(1));
            AddFixed("CAT", TimeSpan.FromHours(2));
            AddFixed("EAT", TimeSpan.FromHours(3));
            AddFixed("IST", new TimeSpan(5, 30, 0));
            AddFixed("SGT", TimeSpan.FromHours(8));
            AddFixed("HKT", TimeSpan.FromHours(8));
            AddFixed("JST", TimeSpan.FromHours(9));
            AddFixed("KST", TimeSpan.FromHours(9));
            AddFixed("AEST", TimeSpan.FromHours(10));
            AddFixed("AEDT", TimeSpan.FromHours(11));
            AddFixed("NZST", TimeSpan.FromHours(12));
            AddFixed("NZDT", TimeSpan.FromHours(13));

            // Regional & city timezones (DST-aware via TimeZoneInfo)
            AddZone("ET", "Eastern Standard Time", "America/New_York", "new york", "nyc", "eastern");
            AddZone("CT", "Central Standard Time", "America/Chicago", "chicago", "central");
            AddZone("MT", "Mountain Standard Time", "America/Denver", "denver", "mountain");
            AddZone("PT", "Pacific Standard Time", "America/Los_Angeles", "los angeles", "la", "sf", "san francisco", "pacific");
            AddZone("London", "GMT Standard Time", "Europe/London", "uk");
            AddZone("Paris", "Romance Standard Time", "Europe/Paris", "berlin", "cet-eu");
            AddZone("Lagos", "W. Central Africa Standard Time", "Africa/Lagos");
            AddZone("Dubai", "Arabian Standard Time", "Asia/Dubai");
            AddZone("India", "India Standard Time", "Asia/Kolkata", "mumbai", "delhi", "bangalore");
            AddZone("Singapore", "Singapore Standard Time", "Asia/Singapore");
            AddZone("Tokyo", "Tokyo Standard Time", "Asia/Tokyo", "japan");
            AddZone("Sydney", "AUS Eastern Standard Time", "Australia/Sydney", "melbourne");

            return map;
        }

        private sealed class MathExpressionParser
        {
            private readonly string _src;
            private int _pos;
            private bool _hasOperation;
            private string _error;

            public MathExpressionParser(string source)
            {
                _src = (source ?? string.Empty)
                    .Replace('×', '*')
                    .Replace('÷', '/')
                    .Replace('−', '-')
                    .Replace('–', '-')
                    .Replace("π", "pi");
            }

            public bool TryEvaluate(out double result, out string error, out bool hasOperation)
            {
                result = 0;
                error = null;
                hasOperation = false;

                SkipWhitespace();
                if (_pos >= _src.Length)
                {
                    return false;
                }

                if (!TryParseAdditive(out double val))
                {
                    error = _error;
                    return false;
                }

                SkipWhitespace();
                if (_pos != _src.Length)
                {
                    error = _error;
                    return false;
                }

                result = val;
                error = null;
                hasOperation = _hasOperation;
                return true;
            }

            private bool TryParseAdditive(out double value)
            {
                if (!TryParseMultiplicative(out value))
                {
                    return false;
                }

                while (true)
                {
                    SkipWhitespace();
                    if (_pos >= _src.Length) break;

                    char op = _src[_pos];
                    if (op != '+' && op != '-') break;

                    _pos++;
                    _hasOperation = true;

                    int termStart = _pos;
                    if (!TryParseMultiplicative(out double rhs, out bool rhsWasStandalonePercent))
                    {
                        return false;
                    }

                    // Support standard calculator semantics: "200 + 10%" = 220, "200 - 15%" = 170
                    if (rhsWasStandalonePercent)
                    {
                        rhs = value * rhs;
                    }

                    value = op == '+' ? value + rhs : value - rhs;
                }

                return true;
            }

            private bool TryParseMultiplicative(out double value)
            {
                return TryParseMultiplicative(out value, out _);
            }

            private bool TryParseMultiplicative(out double value, out bool wasStandalonePercent)
            {
                wasStandalonePercent = false;
                if (!TryParsePower(out value, out bool firstWasPercent))
                {
                    return false;
                }

                bool hadMulOp = false;
                while (true)
                {
                    SkipWhitespace();
                    if (_pos >= _src.Length) break;

                    char op = _src[_pos];
                    if (op == '*' || op == '/' || op == '%')
                    {
                        _pos++;
                        _hasOperation = true;
                        hadMulOp = true;

                        if (!TryParsePower(out double rhs, out _))
                        {
                            return false;
                        }

                        if (op == '*')
                        {
                            value *= rhs;
                        }
                        else if (op == '/')
                        {
                            if (rhs == 0.0)
                            {
                                _error = "Cannot divide by zero";
                                return false;
                            }
                            value /= rhs;
                        }
                        else
                        {
                            if (rhs == 0.0)
                            {
                                _error = "Cannot modulo by zero";
                                return false;
                            }
                            value %= rhs;
                        }
                    }
                    else if (op == '(' || char.IsLetter(op))
                    {
                        // Implicit multiplication: 2(3+4), 2pi, 3sqrt(9)
                        _hasOperation = true;
                        hadMulOp = true;
                        if (!TryParsePower(out double rhs, out _))
                        {
                            return false;
                        }
                        value *= rhs;
                    }
                    else
                    {
                        break;
                    }
                }

                wasStandalonePercent = firstWasPercent && !hadMulOp;
                return true;
            }

            private bool TryParsePower(out double value, out bool wasPercent)
            {
                wasPercent = false;
                if (!TryParseUnary(out value, out bool basePercent))
                {
                    return false;
                }

                SkipWhitespace();
                if (_pos < _src.Length && _src[_pos] == '^')
                {
                    _pos++;
                    _hasOperation = true;
                    if (!TryParsePower(out double exponent, out _))
                    {
                        return false;
                    }
                    value = Math.Pow(value, exponent);
                    return true;
                }

                wasPercent = basePercent;
                return true;
            }

            private bool TryParseUnary(out double value, out bool wasPercent)
            {
                wasPercent = false;
                SkipWhitespace();
                if (_pos < _src.Length && (_src[_pos] == '+' || _src[_pos] == '-'))
                {
                    char sign = _src[_pos++];
                    if (!TryParseUnary(out double inner, out bool innerPercent))
                    {
                        value = 0;
                        return false;
                    }
                    value = sign == '-' ? -inner : inner;
                    wasPercent = innerPercent;
                    return true;
                }

                return TryParsePostfix(out value, out wasPercent);
            }

            private bool TryParsePostfix(out double value, out bool wasPercent)
            {
                wasPercent = false;
                if (!TryParsePrimary(out value))
                {
                    return false;
                }

                SkipWhitespace();
                // Treat '%' as postfix percent unless followed by a number, '(', or identifier (which means modulo)
                if (_pos < _src.Length && _src[_pos] == '%')
                {
                    int lookahead = _pos + 1;
                    while (lookahead < _src.Length && char.IsWhiteSpace(_src[lookahead])) lookahead++;
                    bool isModulo = lookahead < _src.Length &&
                        (char.IsDigit(_src[lookahead]) || _src[lookahead] == '.' || _src[lookahead] == '(' || char.IsLetter(_src[lookahead]));
                    if (!isModulo)
                    {
                        _pos++;
                        _hasOperation = true;
                        value /= 100.0;
                        wasPercent = true;
                    }
                }

                return true;
            }

            private bool TryParsePrimary(out double value)
            {
                value = 0;
                SkipWhitespace();
                if (_pos >= _src.Length) return false;

                char c = _src[_pos];

                if (c == '(')
                {
                    _pos++;
                    _hasOperation = true;
                    if (!TryParseAdditive(out value))
                    {
                        return false;
                    }
                    SkipWhitespace();
                    if (_pos >= _src.Length || _src[_pos] != ')')
                    {
                        return false;
                    }
                    _pos++;
                    return true;
                }

                if (char.IsDigit(c) || c == '.')
                {
                    return TryParseNumber(out value);
                }

                if (char.IsLetter(c))
                {
                    return TryParseIdentifier(out value);
                }

                return false;
            }

            private bool TryParseNumber(out double value)
            {
                value = 0;
                int start = _pos;
                bool seenDot = false;
                bool seenDigit = false;

                while (_pos < _src.Length)
                {
                    char c = _src[_pos];
                    if (char.IsDigit(c))
                    {
                        seenDigit = true;
                        _pos++;
                    }
                    else if (c == ',' && seenDigit && !seenDot && _pos + 3 < _src.Length &&
                             char.IsDigit(_src[_pos + 1]) && char.IsDigit(_src[_pos + 2]) && char.IsDigit(_src[_pos + 3]))
                    {
                        _pos++;
                    }
                    else if (c == '.' && !seenDot)
                    {
                        seenDot = true;
                        _pos++;
                    }
                    else
                    {
                        break;
                    }
                }

                if (!seenDigit) return false;

                // Optional scientific notation: 1e6, 2.5e-3
                if (_pos < _src.Length && (_src[_pos] == 'e' || _src[_pos] == 'E'))
                {
                    int expSave = _pos;
                    _pos++;
                    if (_pos < _src.Length && (_src[_pos] == '+' || _src[_pos] == '-'))
                    {
                        _pos++;
                    }
                    int expDigitsStart = _pos;
                    while (_pos < _src.Length && char.IsDigit(_src[_pos]))
                    {
                        _pos++;
                    }
                    if (_pos == expDigitsStart)
                    {
                        _pos = expSave;
                    }
                    else
                    {
                        _hasOperation = true;
                    }
                }

                string raw = _src.Substring(start, _pos - start).Replace(",", string.Empty);
                return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
            }

            private bool TryParseIdentifier(out double value)
            {
                value = 0;
                int start = _pos;
                while (_pos < _src.Length && char.IsLetter(_src[_pos]))
                {
                    _pos++;
                }

                string name = _src.Substring(start, _pos - start).ToLowerInvariant();
                SkipWhitespace();

                if (_pos < _src.Length && _src[_pos] == '(')
                {
                    _pos++;
                    _hasOperation = true;
                    var args = new List<double>();
                    SkipWhitespace();
                    if (_pos < _src.Length && _src[_pos] != ')')
                    {
                        while (true)
                        {
                            if (!TryParseAdditive(out double arg))
                            {
                                return false;
                            }
                            args.Add(arg);
                            SkipWhitespace();
                            if (_pos < _src.Length && _src[_pos] == ',')
                            {
                                _pos++;
                                continue;
                            }
                            break;
                        }
                    }

                    if (_pos >= _src.Length || _src[_pos] != ')')
                    {
                        return false;
                    }
                    _pos++;

                    return TryEvaluateFunction(name, args, out value);
                }

                // Constants
                if (name == "pi")
                {
                    _hasOperation = true;
                    value = Math.PI;
                    return true;
                }

                if (name == "e" && _src.Trim().Length > 1)
                {
                    _hasOperation = true;
                    value = Math.E;
                    return true;
                }

                return false;
            }

            private bool TryEvaluateFunction(string name, List<double> args, out double value)
            {
                value = 0;
                if (args.Count == 1)
                {
                    double x = args[0];
                    switch (name)
                    {
                        case "sqrt":
                            if (x < 0) { _error = "Square root of negative number"; return false; }
                            value = Math.Sqrt(x);
                            return true;
                        case "abs":
                            value = Math.Abs(x);
                            return true;
                        case "round":
                            value = Math.Round(x, MidpointRounding.AwayFromZero);
                            return true;
                        case "floor":
                            value = Math.Floor(x);
                            return true;
                        case "ceil":
                        case "ceiling":
                            value = Math.Ceiling(x);
                            return true;
                        case "sin":
                            value = Math.Sin(x);
                            return true;
                        case "cos":
                            value = Math.Cos(x);
                            return true;
                        case "tan":
                            value = Math.Tan(x);
                            return true;
                        case "log":
                        case "log10":
                            if (x <= 0) { _error = "Logarithm domain error"; return false; }
                            value = Math.Log10(x);
                            return true;
                        case "ln":
                            if (x <= 0) { _error = "Logarithm domain error"; return false; }
                            value = Math.Log(x);
                            return true;
                        case "exp":
                            value = Math.Exp(x);
                            return true;
                    }
                }

                if (args.Count == 2 && name == "pow")
                {
                    value = Math.Pow(args[0], args[1]);
                    return true;
                }

                if (args.Count >= 2 && name == "min")
                {
                    double min = args[0];
                    for (int i = 1; i < args.Count; i++) if (args[i] < min) min = args[i];
                    value = min;
                    return true;
                }

                if (args.Count >= 2 && name == "max")
                {
                    double max = args[0];
                    for (int i = 1; i < args.Count; i++) if (args[i] > max) max = args[i];
                    value = max;
                    return true;
                }

                return false;
            }

            private void SkipWhitespace()
            {
                while (_pos < _src.Length && char.IsWhiteSpace(_src[_pos]))
                {
                    _pos++;
                }
            }
        }
    }
}
