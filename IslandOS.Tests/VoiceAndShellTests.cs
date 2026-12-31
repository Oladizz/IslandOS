using System;
using System.IO;
using IslandOS.UI;
using Xunit;

namespace IslandOS.Tests
{
    public sealed class VoiceAndShellTests
    {
        private static string GetRepoRoot()
        {
            string dir = AppContext.BaseDirectory;
            while (!string.IsNullOrEmpty(dir))
            {
                if (Directory.Exists(Path.Combine(dir, "IslandOS.UI")))
                {
                    return dir;
                }
                dir = Directory.GetParent(dir)?.FullName;
            }
            throw new DirectoryNotFoundException("Could not locate repository root containing IslandOS.UI.");
        }

        [Theory]
        [InlineData("open chrome", VoiceIntentKind.OpenApp, "chrome")]
        [InlineData("Hey Island, launch notepad", VoiceIntentKind.OpenApp, "notepad")]
        [InlineData("open wifi settings", VoiceIntentKind.OpenWindowsSetting, "ms-settings:network-wifi")]
        [InlineData("open bluetooth", VoiceIntentKind.OpenWindowsSetting, "ms-settings:bluetooth")]
        [InlineData("open windows update", VoiceIntentKind.OpenWindowsSetting, "ms-settings:windowsupdate")]
        [InlineData("open youtube", VoiceIntentKind.OpenUrl, "https://www.youtube.com")]
        [InlineData("go to github.com", VoiceIntentKind.OpenUrl, "https://github.com/")]
        [InlineData("search rust tinyasr", VoiceIntentKind.WebSearch, "rust tinyasr")]
        [InlineData("start recording", VoiceIntentKind.RecorderCommand, "start")]
        [InlineData("turn captions on", VoiceIntentKind.RecorderCommand, "captions on")]
        [InlineData("captions off", VoiceIntentKind.RecorderCommand, "captions off")]
        [InlineData("add task buy milk", VoiceIntentKind.AddTask, "buy milk")]
        [InlineData("switch to top line", VoiceIntentKind.SetShellStyle, "TopEdgeLine")]
        [InlineData("floating pill mode", VoiceIntentKind.SetShellStyle, "FloatingPill")]
        [InlineData("lock screen", VoiceIntentKind.LockScreen, "")]
        [InlineData("check for updates", VoiceIntentKind.CheckForUpdates, "")]
        public void VoiceIntentParser_ParsesCommonAssistantCommands(
            string input,
            VoiceIntentKind expectedKind,
            string expectedTarget)
        {
            var intent = VoiceIntentParser.Parse(input);
            Assert.True(intent.IsMatched);
            Assert.Equal(expectedKind, intent.Kind);
            if (!string.IsNullOrEmpty(expectedTarget))
            {
                Assert.Equal(expectedTarget, intent.Target, ignoreCase: true);
            }
        }

        [Fact]
        public void VoiceIntentParser_ParsesNumericAndBooleanControls()
        {
            var vol = VoiceIntentParser.Parse("set volume to 65");
            Assert.Equal(VoiceIntentKind.SetVolume, vol.Kind);
            Assert.Equal(65, vol.NumericValue);

            var bright = VoiceIntentParser.Parse("brightness 40");
            Assert.Equal(VoiceIntentKind.SetBrightness, bright.Kind);
            Assert.Equal(40, bright.NumericValue);

            var dgOn = VoiceIntentParser.Parse("turn on data guard");
            Assert.Equal(VoiceIntentKind.DataGuardToggle, dgOn.Kind);
            Assert.True(dgOn.BoolValue);

            var focusOn = VoiceIntentParser.Parse("enable focus mode");
            Assert.Equal(VoiceIntentKind.SetFocusUiMode, focusOn.Kind);
            Assert.True(focusOn.BoolValue);

            var timer = VoiceIntentParser.Parse("start focus 45 minutes");
            Assert.Equal(VoiceIntentKind.StartFocusTimer, timer.Kind);
            Assert.Equal(45, timer.NumericValue);
        }

        [Fact]
        public void VoiceIntentParser_RejectsUnsafeSchemes()
        {
            Assert.False(VoiceIntentParser.TryNormalizeSafeHttpUrl("javascript:alert(1)", out _));
            Assert.False(VoiceIntentParser.TryNormalizeSafeHttpUrl("file:///C:/Windows/System32/cmd.exe", out _));
            Assert.False(VoiceIntentParser.TryNormalizeSafeHttpUrl("calc.exe", out _));
            Assert.True(VoiceIntentParser.TryNormalizeSafeHttpUrl("https://github.com/Oladizz/IslandOS", out string ok));
            Assert.Equal("https://github.com/Oladizz/IslandOS", ok);
        }

        [Fact]
        public void TopLineContrastHelper_FlipsWhiteOnDarkAndBlackOnLightWithHysteresis()
        {
            // Pure black background -> White line
            double blackLum = TopLineContrastHelper.ComputeAverageLuminance((0, 0, 0), (10, 10, 10));
            Assert.True(TopLineContrastHelper.ShouldUseWhiteLine(blackLum, currentlyWhite: false));
            Assert.True(TopLineContrastHelper.ShouldUseWhiteLine(blackLum, currentlyWhite: true));

            // Pure white background -> Black line
            double whiteLum = TopLineContrastHelper.ComputeAverageLuminance((255, 255, 255), (245, 245, 245));
            Assert.False(TopLineContrastHelper.ShouldUseWhiteLine(whiteLum, currentlyWhite: true));
            Assert.False(TopLineContrastHelper.ShouldUseWhiteLine(whiteLum, currentlyWhite: false));

            // Mid-gray inside hysteresis band (118..138) preserves current polarity without flicker
            Assert.True(TopLineContrastHelper.ShouldUseWhiteLine(128.0, currentlyWhite: true));
            Assert.False(TopLineContrastHelper.ShouldUseWhiteLine(128.0, currentlyWhite: false));
        }

        [Theory]
        [InlineData("cc", RecorderCommandAction.ToggleCaptions, null)]
        [InlineData("cc on", RecorderCommandAction.SetCaptions, true)]
        [InlineData("captions off", RecorderCommandAction.SetCaptions, false)]
        [InlineData("subtitles on", RecorderCommandAction.SetCaptions, true)]
        public void ScreenRecorderCommandParser_ParsesCaptionCommands(
            string input,
            RecorderCommandAction expectedAction,
            bool? expectedBool)
        {
            var cmd = ScreenRecorderCommandParser.Parse(input);
            Assert.True(cmd.IsValid);
            Assert.Equal(expectedAction, cmd.Action);
            Assert.Equal(expectedBool, cmd.BoolValue);
        }

        [Fact]
        public void MainWindowXaml_MatchesIconOnlyGuardTopLineVoiceDropdownAndCaptionsContract()
        {
            string xamlPath = Path.Combine(GetRepoRoot(), "IslandOS.UI", "MainWindow.xaml");
            string xaml = File.ReadAllText(xamlPath);

            // Guard collapsed pill indicator is icon-only (no text label inside CollapsedDataGuardIndicator)
            Assert.Contains("x:Name=\"CollapsedDataGuardIndicator\"", xaml);
            Assert.DoesNotContain("x:Name=\"CollapsedDataGuardText\"", xaml);

            // 3-option Voice trigger dropdown
            Assert.Contains("x:Name=\"VoiceTriggerModeCombo\"", xaml);
            Assert.Contains("Tag=\"HotkeyOnly\"", xaml);
            Assert.Contains("Tag=\"SmartPillPrompt\"", xaml);
            Assert.Contains("Tag=\"AutoListenOnFocus\"", xaml);

            // Video captions CC buttons on both recording pill and panel
            Assert.Contains("x:Name=\"RecPillCcBtn\"", xaml);
            Assert.Contains("x:Name=\"RecordOptCcBtn\"", xaml);

            // Adaptive Top Edge Line & Focus Mode minimal icons
            Assert.Contains("x:Name=\"CollapsedTopLine\"", xaml);
            Assert.Contains("x:Name=\"ShellStyleLineBtn\"", xaml);
            Assert.Contains("x:Name=\"FocusUiModeToggle\"", xaml);
            Assert.Contains("x:Name=\"MoreTabsButton\"", xaml);
        }

        [Fact]
        public void MainWindowUi_EnforcesUnifiedWidthIconFirstControlsAndCleanCopy()
        {
            string root = GetRepoRoot();
            string xaml = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "MainWindow.xaml"));
            string codeBehind = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "MainWindow.xaml.cs"));

            // Unified expanded tab width across all 11 tabs
            Assert.Contains("double logicalW = 516;", codeBehind);

            // Manual recorder command bar removed; search & voice command bars collapsed behind icon triggers
            Assert.DoesNotContain("x:Name=\"RecordCommandBox\"", xaml);
            Assert.Contains("x:Name=\"ClipboardSearchContainer\" Grid.Column=\"0\" Visibility=\"Collapsed\"", xaml);
            Assert.Contains("x:Name=\"DataGuardSearchContainer\" Visibility=\"Collapsed\"", xaml);
            Assert.Contains("x:Name=\"VoiceCommandContainer\" Visibility=\"Collapsed\"", xaml);

            // Circular CPU/RAM gauges preserved
            Assert.Contains("<ProgressRing x:Name=\"SysCpuBar\"", xaml);
            Assert.Contains("<ProgressRing x:Name=\"SysRamBar\"", xaml);

            // Obvious redundant copy removed
            Assert.DoesNotContain("\"Mic On\"", xaml);
            Assert.DoesNotContain("\"Cam Off\"", xaml);
            Assert.DoesNotContain("Click Play to launch", xaml);
            Assert.DoesNotContain("RECENTLY PLAYED", xaml);
            Assert.DoesNotContain("Drop / Add", xaml);
        }
    }
}
