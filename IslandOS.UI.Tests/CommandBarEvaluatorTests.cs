using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Xunit;

namespace IslandOS.UI.Tests
{
    public sealed class CommandBarEvaluatorTests
    {
        private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";

        private static string LocateUiFile(params string[] relativePathParts)
        {
            string dir = AppContext.BaseDirectory;
            while (!string.IsNullOrEmpty(dir))
            {
                string[] parts = new string[relativePathParts.Length + 2];
                parts[0] = dir;
                parts[1] = "IslandOS.UI";
                Array.Copy(relativePathParts, 0, parts, 2, relativePathParts.Length);

                string candidate = Path.Combine(parts);
                if (File.Exists(candidate))
                {
                    return candidate;
                }

                dir = Path.GetDirectoryName(dir);
            }

            throw new FileNotFoundException(
                $"Could not locate IslandOS.UI/{string.Join("/", relativePathParts)} from test base directory.");
        }

        [Fact]
        public void Evaluate_EmptyOrWhitespace_ReturnsEmpty()
        {
            Assert.Equal(CommandBarResultKind.None, CommandBarEvaluator.Evaluate("").Kind);
            Assert.Equal(CommandBarResultKind.None, CommandBarEvaluator.Evaluate("   ").Kind);
            Assert.Equal(CommandBarResultKind.None, CommandBarEvaluator.Evaluate(null).Kind);
        }

        [Theory]
        [InlineData("25 * 48", "1200", "= 1,200")]
        [InlineData("18% of 240", "43.2", "= 43.2")]
        [InlineData("(12 + 8) * 3 - 4 / 2", "58", "= 58")]
        [InlineData("200 + 10%", "220", "= 220")]
        [InlineData("200 - 15%", "170", "= 170")]
        [InlineData("2^10", "1024", "= 1,024")]
        [InlineData("sqrt(144) + abs(-8)", "20", "= 20")]
        [InlineData("2(3 + 4)", "14", "= 14")]
        [InlineData("0.1 + 0.2", "0.3", "= 0.3")]
        [InlineData("max(4, 19, 7)", "19", "= 19")]
        [InlineData("min(4, 19, 7)", "4", "= 4")]
        [InlineData("round(3.6)", "4", "= 4")]
        [InlineData("floor(3.9)", "3", "= 3")]
        [InlineData("ceil(3.1)", "4", "= 4")]
        public void Evaluate_ArithmeticExpressions_ComputesDeterministicResults(
            string expression,
            string expectedCopyText,
            string expectedDisplayText)
        {
            var result = CommandBarEvaluator.Evaluate(expression);

            Assert.Equal(CommandBarResultKind.Calculation, result.Kind);
            Assert.True(result.CanCopy);
            Assert.Equal(expectedCopyText, result.CopyText);
            Assert.Equal(expectedDisplayText, result.DisplayText);
            Assert.Equal("CALC", result.CategoryBadge);
            Assert.Equal("Enter to copy", result.ActionHint);
        }

        [Fact]
        public void Evaluate_DivisionByZero_ReturnsFriendlyErrorWithoutThrowing()
        {
            var result = CommandBarEvaluator.Evaluate("10 / 0");

            Assert.Equal(CommandBarResultKind.Unsupported, result.Kind);
            Assert.False(result.CanCopy);
            Assert.Contains("divide by zero", result.DisplayText, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void Evaluate_BareNumber_DoesNotTriggerCalculation()
        {
            var result = CommandBarEvaluator.Evaluate("42");

            Assert.Equal(CommandBarResultKind.Unmatched, result.Kind);
            Assert.False(result.CanCopy);
        }

        [Theory]
        [InlineData("10 km to mi", "6.2137 mi")]
        [InlineData("12 km to miles", "7.4565 mi")]
        [InlineData("100 C to F", "212 °F")]
        [InlineData("32 F in C", "0 °C")]
        [InlineData("0 C to K", "273.15 K")]
        [InlineData("1 kg to lb", "2.2046 lb")]
        [InlineData("16 oz to lb", "1 lb")]
        [InlineData("2 GB to MB", "2000 MB")]
        [InlineData("1 GiB to MiB", "1024 MiB")]
        [InlineData("2 hr to min", "120 min")]
        public void Evaluate_UnitConversions_ConvertsAccurately(string query, string expectedCopyText)
        {
            var result = CommandBarEvaluator.Evaluate(query);

            Assert.Equal(CommandBarResultKind.UnitConversion, result.Kind);
            Assert.True(result.CanCopy);
            Assert.Equal(expectedCopyText, result.CopyText);
            Assert.Equal("UNIT", result.CategoryBadge);
            Assert.Equal("Enter to copy", result.ActionHint);
        }

        [Fact]
        public void Evaluate_MismatchedUnitCategories_DoesNotConvert()
        {
            var result = CommandBarEvaluator.Evaluate("10 km to kg");

            Assert.Equal(CommandBarResultKind.Unmatched, result.Kind);
            Assert.False(result.CanCopy);
        }

        [Theory]
        [InlineData("100 usd")]
        [InlineData("$100")]
        [InlineData("100 usd to eur")]
        [InlineData("50 gbp in usd")]
        public void Evaluate_CurrencyQueries_ReturnsOfflineUnsupportedCheck(string query)
        {
            var result = CommandBarEvaluator.Evaluate(query);

            Assert.Equal(CommandBarResultKind.Unsupported, result.Kind);
            Assert.False(result.CanCopy);
            Assert.False(result.CanExecute);
            Assert.Equal("OFFLINE", result.CategoryBadge);
            Assert.Contains("offline", result.DisplayText, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void Evaluate_TimezoneConversions_ConvertsUsingTimeZoneInfo()
        {
            var fixedNow = new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);

            var utcToEst = CommandBarEvaluator.Evaluate("14:00 UTC to EST", fixedNow);
            Assert.Equal(CommandBarResultKind.TimezoneConversion, utcToEst.Kind);
            Assert.True(utcToEst.CanCopy);
            Assert.Equal("09:00 EST", utcToEst.CopyText);
            Assert.Equal("TIME", utcToEst.CategoryBadge);

            var pstToUtc = CommandBarEvaluator.Evaluate("3pm PST in UTC", fixedNow);
            Assert.Equal(CommandBarResultKind.TimezoneConversion, pstToUtc.Kind);
            Assert.True(pstToUtc.CanCopy);
            Assert.Equal("11:00 PM UTC", pstToUtc.CopyText);

            var rollover = CommandBarEvaluator.Evaluate("22:00 UTC to JST", fixedNow);
            Assert.Equal(CommandBarResultKind.TimezoneConversion, rollover.Kind);
            Assert.Equal("07:00 JST (+1d)", rollover.CopyText);

            var nowUtc = CommandBarEvaluator.Evaluate("now in UTC", fixedNow);
            Assert.Equal(CommandBarResultKind.TimezoneConversion, nowUtc.Kind);
            Assert.Equal("12:00 UTC", nowUtc.CopyText);
        }

        [Theory]
        [InlineData("start focus 25", VoiceIntentKind.StartFocusTimer)]
        [InlineData("mute", VoiceIntentKind.SetMute)]
        [InlineData("unmute", VoiceIntentKind.SetMute)]
        [InlineData("volume 60", VoiceIntentKind.SetVolume)]
        [InlineData("take a screenshot", VoiceIntentKind.TakeScreenshot)]
        [InlineData("open github", VoiceIntentKind.OpenUrl)]
        [InlineData("add task finish report", VoiceIntentKind.AddTask)]
        [InlineData("pause music", VoiceIntentKind.MediaCommand)]
        [InlineData("open tasks", VoiceIntentKind.OpenIslandTab)]
        [InlineData("help", VoiceIntentKind.Help)]
        public void Evaluate_VoiceIntentCommands_RoutesToVoiceIntentParser(string command, VoiceIntentKind expectedKind)
        {
            var result = CommandBarEvaluator.Evaluate(command);

            Assert.Equal(CommandBarResultKind.Command, result.Kind);
            Assert.True(result.CanExecute);
            Assert.False(result.CanCopy);
            Assert.NotNull(result.MatchedIntent);
            Assert.Equal(expectedKind, result.MatchedIntent.Kind);
            Assert.Equal("CMD", result.CategoryBadge);
            Assert.Equal("Enter to run", result.ActionHint);
            Assert.False(string.IsNullOrWhiteSpace(result.DisplayText));
        }

        [Fact]
        public void MainWindowXaml_PlacesPersistentTopCommandBarAboveContentAreaWithNoDuplicateInput()
        {
            var doc = XDocument.Load(LocateUiFile("MainWindow.xaml"));

            var expandedContent = doc.Descendants()
                .FirstOrDefault(e => e.Attribute(XamlNs + "Name")?.Value == "ExpandedContent");
            var contentArea = doc.Descendants()
                .FirstOrDefault(e => e.Attribute(XamlNs + "Name")?.Value == "ContentArea");
            var topBarContainer = doc.Descendants()
                .FirstOrDefault(e => e.Attribute(XamlNs + "Name")?.Value == "TopCommandBarContainer");
            var commandBoxes = doc.Descendants()
                .Where(e => e.Attribute(XamlNs + "Name")?.Value == "VoiceAssistantCommandBox")
                .ToList();
            var resultRow = doc.Descendants()
                .FirstOrDefault(e => e.Attribute(XamlNs + "Name")?.Value == "TopCommandResultRow");
            var resultText = doc.Descendants()
                .FirstOrDefault(e => e.Attribute(XamlNs + "Name")?.Value == "TopCommandResultText");
            var legacyContainer = doc.Descendants()
                .FirstOrDefault(e => e.Attribute(XamlNs + "Name")?.Value == "VoiceCommandContainer");

            Assert.NotNull(expandedContent);
            Assert.NotNull(contentArea);
            Assert.NotNull(topBarContainer);
            Assert.Single(commandBoxes);
            Assert.NotNull(resultRow);
            Assert.NotNull(resultText);
            Assert.Null(legacyContainer);

            // TopCommandBarContainer must be a direct child of ExpandedContent (outside ContentArea)
            Assert.Equal(expandedContent, topBarContainer.Parent);
            Assert.Equal("1", topBarContainer.Attribute("Grid.Row")?.Value);
            Assert.Equal("2", contentArea.Attribute("Grid.Row")?.Value);
            Assert.Equal("Collapsed", topBarContainer.Attribute("Visibility")?.Value);
            Assert.Contains(doc.Descendants(), e => e.Attribute(XamlNs + "Name")?.Value == "TopCommandToggleBtn");

            // Accessibility labels and live region settings
            var commandBox = commandBoxes[0];
            Assert.False(string.IsNullOrWhiteSpace(commandBox.Attributes().FirstOrDefault(a => a.Name.LocalName == "AutomationProperties.Name")?.Value));
            Assert.False(string.IsNullOrWhiteSpace(commandBox.Attributes().FirstOrDefault(a => a.Name.LocalName == "AutomationProperties.HelpText")?.Value));
            Assert.Equal("Polite", resultRow.Attributes().FirstOrDefault(a => a.Name.LocalName == "AutomationProperties.LiveSetting")?.Value);
            Assert.Equal("Polite", resultText.Attributes().FirstOrDefault(a => a.Name.LocalName == "AutomationProperties.LiveSetting")?.Value);
            Assert.False(string.IsNullOrWhiteSpace(resultRow.Attributes().FirstOrDefault(a => a.Name.LocalName == "AutomationProperties.Name")?.Value));
        }

        [Fact]
        public void MainWindowCodeBehind_WiresQuickCommandHotkeyAndPreservesHoverFocusSafety()
        {
            string source = File.ReadAllText(LocateUiFile("MainWindow.xaml.cs"));

            Assert.Contains("hotkeyAction == HotkeyAction.QuickCommand", source, StringComparison.Ordinal);
            Assert.Contains("OpenQuickCommandBarFromHotkey", source, StringComparison.Ordinal);
            Assert.Contains("PromoteInputFocusForTextInput(VoiceAssistantCommandBox)", source, StringComparison.Ordinal);
            Assert.Contains("CommandBarEvaluator.Evaluate(", source, StringComparison.Ordinal);
            Assert.Contains("focusCommandBar: true", source, StringComparison.Ordinal);
        }

        [Fact]
        public void Evaluate_WithVoiceProfile_ResolvesBuiltInMacrosCustomAliasesAndCorrections()
        {
            var profile = VoiceProfile.CreateDefault();
            VoicePersonalizer.RecordRule(profile, "my browser", "open chrome");
            VoicePersonalizer.RecordRule(profile, "kilo meters", "km");

            var macroEval = CommandBarEvaluator.Evaluate("study mode", profile);
            Assert.Equal(CommandBarResultKind.Command, macroEval.Kind);
            Assert.Equal("CMD", macroEval.CategoryBadge);
            Assert.Equal("Enter to run", macroEval.ActionHint);
            Assert.Contains("Study Mode", macroEval.DisplayText, StringComparison.OrdinalIgnoreCase);

            var aliasEval = CommandBarEvaluator.Evaluate("my browser", profile);
            Assert.Equal(CommandBarResultKind.Command, aliasEval.Kind);
            Assert.Equal("CMD", aliasEval.CategoryBadge);
            Assert.True(aliasEval.CanExecute);
            Assert.Equal(VoiceIntentKind.OpenApp, aliasEval.MatchedIntent.Kind);

            var correctedEval = CommandBarEvaluator.Evaluate("10 kilo meters to miles", profile);
            Assert.Equal(CommandBarResultKind.UnitConversion, correctedEval.Kind);
            Assert.True(correctedEval.CanCopy);
        }
    }
}
