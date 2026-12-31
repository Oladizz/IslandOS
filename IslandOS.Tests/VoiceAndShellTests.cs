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

        [Fact]
        public void TopLineContrastHelper_SpanOverloadMatchesArrayAndPreservesHysteresis()
        {
            Assert.Equal(0.0, TopLineContrastHelper.ComputeAverageLuminance(ReadOnlySpan<(byte R, byte G, byte B)>.Empty));

            Span<(byte R, byte G, byte B)> darkSamples = stackalloc (byte R, byte G, byte B)[3];
            darkSamples[0] = (0, 0, 0);
            darkSamples[1] = (15, 20, 25);
            darkSamples[2] = (255, 255, 255); // excluded by slice

            double darkSpanLum = TopLineContrastHelper.ComputeAverageLuminance(darkSamples.Slice(0, 2));
            double darkArrayLum = TopLineContrastHelper.ComputeAverageLuminance((0, 0, 0), (15, 20, 25));
            Assert.Equal(darkArrayLum, darkSpanLum, precision: 6);
            Assert.True(TopLineContrastHelper.ShouldUseWhiteLine(darkSpanLum, currentlyWhite: false));
            Assert.True(TopLineContrastHelper.ShouldUseWhiteLine(darkSpanLum, currentlyWhite: true));

            Span<(byte R, byte G, byte B)> lightSamples = stackalloc (byte R, byte G, byte B)[3];
            lightSamples[0] = (240, 240, 240);
            lightSamples[1] = (250, 250, 250);
            lightSamples[2] = (255, 255, 255);

            double lightSpanLum = TopLineContrastHelper.ComputeAverageLuminance(lightSamples);
            double lightArrayLum = TopLineContrastHelper.ComputeAverageLuminance((240, 240, 240), (250, 250, 250), (255, 255, 255));
            Assert.Equal(lightArrayLum, lightSpanLum, precision: 6);
            Assert.False(TopLineContrastHelper.ShouldUseWhiteLine(lightSpanLum, currentlyWhite: true));
            Assert.False(TopLineContrastHelper.ShouldUseWhiteLine(lightSpanLum, currentlyWhite: false));

            // Exact threshold boundaries (118.0 and 138.0)
            Assert.Equal(118.0, TopLineContrastHelper.DarkThreshold);
            Assert.Equal(138.0, TopLineContrastHelper.LightThreshold);
            Assert.True(TopLineContrastHelper.ShouldUseWhiteLine(118.0, currentlyWhite: false));
            Assert.False(TopLineContrastHelper.ShouldUseWhiteLine(118.1, currentlyWhite: false));
            Assert.True(TopLineContrastHelper.ShouldUseWhiteLine(137.9, currentlyWhite: true));
            Assert.False(TopLineContrastHelper.ShouldUseWhiteLine(138.0, currentlyWhite: true));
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

        [Theory]
        [InlineData("Hey Lola, take a screenshot", VoiceIntentKind.TakeScreenshot, "")]
        [InlineData("screenshot", VoiceIntentKind.TakeScreenshot, "")]
        [InlineData("open screenshots folder", VoiceIntentKind.OpenScreenshotsFolder, "")]
        [InlineData("take a screen record", VoiceIntentKind.RecorderCommand, "start")]
        [InlineData("stop screen record", VoiceIntentKind.RecorderCommand, "stop")]
        [InlineData("system audio only", VoiceIntentKind.RecorderCommand, "system only")]
        [InlineData("voice noise cancellation off", VoiceIntentKind.IslandSettingToggle, "voice_nc")]
        [InlineData("Lola, open tasks", VoiceIntentKind.OpenIslandTab, "Tasks")]
        [InlineData("open guard", VoiceIntentKind.OpenIslandTab, "DataGuard")]
        [InlineData("open lola", VoiceIntentKind.OpenIslandTab, "Voice")]
        [InlineData("collapse island", VoiceIntentKind.IslandWindowControl, "collapse")]
        [InlineData("lock position", VoiceIntentKind.IslandWindowControl, "lock_position")]
        [InlineData("optimize ram", VoiceIntentKind.OptimizeMemory, "")]
        [InlineData("allow chrome in guard", VoiceIntentKind.DataGuardAppRule, "chrome")]
        [InlineData("block spotify", VoiceIntentKind.DataGuardAppRule, "spotify")]
        [InlineData("pause timer", VoiceIntentKind.FocusTimerControl, "pause")]
        [InlineData("resume focus", VoiceIntentKind.FocusTimerControl, "resume")]
        [InlineData("start break 10", VoiceIntentKind.FocusTimerControl, "break")]
        [InlineData("add 5 minutes", VoiceIntentKind.FocusTimerControl, "extend")]
        [InlineData("complete task buy milk", VoiceIntentKind.TaskControl, "complete")]
        [InlineData("clear completed tasks", VoiceIntentKind.TaskControl, "clear_completed")]
        [InlineData("clear clipboard", VoiceIntentKind.ClipboardControl, "clear")]
        [InlineData("clear shelf", VoiceIntentKind.ShelfControl, "clear")]
        [InlineData("help", VoiceIntentKind.Help, "")]
        public void VoiceIntentParser_ParsesLolaScreenshotsAndIslandControls(
            string input,
            VoiceIntentKind expectedKind,
            string expectedTarget)
        {
            var intent = VoiceIntentParser.Parse(input);
            Assert.True(intent.IsMatched, $"Expected '{input}' to match.");
            Assert.Equal(expectedKind, intent.Kind);
            if (!string.IsNullOrEmpty(expectedTarget))
            {
                Assert.Equal(expectedTarget, intent.Target, ignoreCase: true);
            }
        }

        [Fact]
        public void VoiceIntentParser_ParsesLolaRuleDetailsAndValues()
        {
            var allowChrome = VoiceIntentParser.Parse("allow chrome in data guard");
            Assert.True(allowChrome.BoolValue);
            Assert.Equal("chrome", allowChrome.Target, ignoreCase: true);

            var blockSpotify = VoiceIntentParser.Parse("block spotify");
            Assert.False(blockSpotify.BoolValue);
            Assert.Equal("spotify", blockSpotify.Target, ignoreCase: true);

            var voiceNcOff = VoiceIntentParser.Parse("voice noise cancel off");
            Assert.Equal(VoiceIntentKind.IslandSettingToggle, voiceNcOff.Kind);
            Assert.Equal("voice_nc", voiceNcOff.Target);
            Assert.False(voiceNcOff.BoolValue);

            var extend = VoiceIntentParser.Parse("add 5 minutes");
            Assert.Equal(5, extend.NumericValue);

            var brk = VoiceIntentParser.Parse("start break 10");
            Assert.Equal(10, brk.NumericValue);

            var complete = VoiceIntentParser.Parse("complete task buy milk");
            Assert.Equal("buy milk", complete.Detail, ignoreCase: true);

            Assert.False(VoiceIntentParser.Parse("Hey Lola").IsMatched);
            Assert.True(VoiceIntentParser.HasWakePrefix("Hey Lola, open chrome"));
        }

        [Fact]
        public void ScreenshotPathHelper_BuildsTimestampedPngPath()
        {
            string path = ScreenshotPathHelper.BuildScreenshotFilePath("/tmp/shots", new DateTime(2026, 12, 31, 9, 5, 42));
            Assert.EndsWith("Screenshot_2026-12-31_09-05-42.png", path);
        }

        [Fact]
        public void MainWindowXaml_AppliesLolaUnwrappedLayoutFocusRingTaskPlaceholderHoverMoreAndRectPill()
        {
            string root = GetRepoRoot();
            string xaml = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "MainWindow.xaml")).Replace("\r\n", "\n");
            string codeBehind = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "MainWindow.xaml.cs"));

            // Collapsed rectangular pill (8px radius) & GPU-composited transparent canvas
            Assert.Contains("x:Name=\"RootLayout\"\n          Background=\"Transparent\"", xaml);
            Assert.Contains("x:Name=\"RootBorder\"\n                Width=\"138\"\n                Height=\"42\"\n                Background=\"#000000\"\n                BorderBrush=\"Transparent\"\n                BorderThickness=\"0\"\n                CornerRadius=\"8\"", xaml);
            Assert.Contains("CornerRadius=\"8\" HorizontalAlignment=\"Center\" VerticalAlignment=\"Top\">", xaml);
            Assert.Contains("TransparentDirectCompositionBackdrop", codeBehind);
            Assert.Contains("CreateRoundedRectangleGeometry()", codeBehind);
            Assert.Contains("CreateGeometricClip(", codeBehind);
            Assert.DoesNotContain("CreateRoundRectRgn", codeBehind);
            Assert.DoesNotContain("SetWindowRgn", codeBehind);

            // More modules opens on hover
            Assert.Contains("PointerEntered=\"MoreTabsButton_PointerEntered\"", xaml);
            Assert.Contains("x:Name=\"MoreTabsFlyout\"", xaml);

            // Task input placeholder
            Assert.Contains("PlaceholderText=\"Add a task here\"", xaml);

            // Upgraded Focus countdown ring & mode switch
            Assert.Contains("x:Name=\"FocusProgressRing\"", xaml);
            Assert.Contains("x:Name=\"FocusModeBtn\"", xaml);
            Assert.Contains("x:Name=\"BreakModeBtn\"", xaml);
            Assert.Contains("x:Name=\"TimerEtaText\"", xaml);

            // Lola panel: renamed, NC button, friendly trigger copy, live meter directly under Lola header
            Assert.Contains("Text=\"Lola\"", xaml);
            Assert.DoesNotContain("Voice &amp; Assistant", xaml);
            Assert.DoesNotContain("Typing Trigger", xaml);
            Assert.Contains("Text=\"Voice typing\"", xaml);
            Assert.Contains("Content=\"Show mic when typing\"", xaml);
            Assert.Contains("Content=\"Listen automatically when typing\"", xaml);
            Assert.Contains("x:Name=\"VoiceNoiseCancelBtn\"", xaml);
            Assert.Contains("Content=\"Ask Lola\"", xaml);

            int lolaTitleIdx = xaml.IndexOf("Text=\"Lola\" Foreground=\"#F4F4F6\"", StringComparison.Ordinal);
            int meterIdx = xaml.IndexOf("x:Name=\"VoiceLiveMeterBar\"", StringComparison.Ordinal);
            int triggerIdx = xaml.IndexOf("x:Name=\"VoiceTriggerModeCombo\"", StringComparison.Ordinal);
            Assert.True(lolaTitleIdx > 0 && meterIdx > lolaTitleIdx && triggerIdx > meterIdx,
                "VoiceLiveMeterBar must appear directly underneath the Lola header and above the trigger dropdown.");
        }
    }
}
