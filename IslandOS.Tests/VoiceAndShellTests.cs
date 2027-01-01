using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Linq;
using System.Xml.Linq;
using IslandOS.UI;
using Xunit;

namespace IslandOS.Tests
{
    public sealed class VoiceAndShellTests
    {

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
        [InlineData("switch to bezel notch", VoiceIntentKind.SetShellStyle, "TopBezelNotch")]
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

        [Fact]
        public void TopLineContrastHelper_TryComputeRowAverageLuminanceBgra_ExtractsBgraOffsetsAndClampedSinglePixel()
        {
            // 5-pixel 1-row BGRA32 buffer (layout: B, G, R, A per pixel)
            byte[] row =
            {
                10,  20,  30, 255, // px 0: R=30, G=20, B=10 (dark)
                128, 128, 128, 255, // px 1: ignored
                50,  100, 200, 255, // px 2: R=200, G=100, B=50 (mid)
                0,   0,   0,   255, // px 3: ignored
                240, 245, 250, 255  // px 4: R=250, G=245, B=240 (light)
            };

            Assert.True(TopLineContrastHelper.TryComputeRowAverageLuminanceBgra(row, 0, 2, 4, out double actualLum));
            double expectedLum = TopLineContrastHelper.ComputeAverageLuminance((30, 20, 10), (200, 100, 50), (250, 245, 240));
            Assert.Equal(expectedLum, actualLum, precision: 6);

            // Edge-clamped single-pixel span (minX == maxX -> 1-pixel-wide DIB row, all offsets == 0)
            byte[] darkSinglePixel = { 12, 18, 24, 255 }; // R=24, G=18, B=12
            Assert.True(TopLineContrastHelper.TryComputeRowAverageLuminanceBgra(darkSinglePixel, 0, 0, 0, out double darkLum));
            Assert.Equal(TopLineContrastHelper.ComputeLuminance(24, 18, 12), darkLum, precision: 6);
            Assert.True(TopLineContrastHelper.ShouldUseWhiteLine(darkLum, currentlyWhite: false));
            Assert.True(TopLineContrastHelper.ShouldUseWhiteLine(darkLum, currentlyWhite: true));

            byte[] lightSinglePixel = { 230, 240, 250, 255 }; // R=250, G=240, B=230
            Assert.True(TopLineContrastHelper.TryComputeRowAverageLuminanceBgra(lightSinglePixel, 0, 0, 0, out double lightLum));
            Assert.Equal(TopLineContrastHelper.ComputeLuminance(250, 240, 230), lightLum, precision: 6);
            Assert.False(TopLineContrastHelper.ShouldUseWhiteLine(lightLum, currentlyWhite: true));
            Assert.False(TopLineContrastHelper.ShouldUseWhiteLine(lightLum, currentlyWhite: false));

            // Mid-gray single-pixel span stays inside hysteresis band (118..138)
            byte[] midGrayPixel = { 128, 128, 128, 255 };
            Assert.True(TopLineContrastHelper.TryComputeRowAverageLuminanceBgra(midGrayPixel, 0, 0, 0, out double midLum));
            Assert.True(TopLineContrastHelper.ShouldUseWhiteLine(midLum, currentlyWhite: true));
            Assert.False(TopLineContrastHelper.ShouldUseWhiteLine(midLum, currentlyWhite: false));

            // Empty / truncated / out-of-range rows fail gracefully
            Assert.False(TopLineContrastHelper.TryComputeRowAverageLuminanceBgra(ReadOnlySpan<byte>.Empty, 0, 0, 0, out _));
            Assert.False(TopLineContrastHelper.TryComputeRowAverageLuminanceBgra(new byte[] { 1, 2, 3 }, 0, 0, 0, out _));
            Assert.False(TopLineContrastHelper.TryComputeRowAverageLuminanceBgra(darkSinglePixel, -1, 1, 2, out _));
        }

        [Fact]
        public void TopLineContrastSampleGate_EnforcesSingleFlightAndDiscardsStaleGenerations()
        {
            var gate = new TopLineContrastSampleGate();

            // Single-flight coalescing: overlapping requests are skipped while a sample is in flight
            Assert.False(gate.IsInFlight);
            Assert.True(gate.TryBeginSample(out long gen1));
            Assert.True(gate.IsInFlight);
            Assert.False(gate.TryBeginSample(out _));

            // Valid generation applies only while active, visible, and not disposed
            Assert.True(gate.ShouldApplyResult(gen1, isDisposed: false, isHidden: false, isCollapsedTopLineActive: true));
            Assert.False(gate.ShouldApplyResult(gen1, isDisposed: true, isHidden: false, isCollapsedTopLineActive: true));
            Assert.False(gate.ShouldApplyResult(gen1, isDisposed: false, isHidden: true, isCollapsedTopLineActive: true));
            Assert.False(gate.ShouldApplyResult(gen1, isDisposed: false, isHidden: false, isCollapsedTopLineActive: false));

            // Invalidation (expand, hide, style switch, or dispose) rejects in-flight worker result
            long invalidatedGen = gate.Invalidate();
            Assert.True(invalidatedGen > gen1);
            Assert.False(gate.ShouldApplyResult(gen1, isDisposed: false, isHidden: false, isCollapsedTopLineActive: true));

            // Completing the worker releases the single-flight slot and subsequent samples capture the new generation
            gate.CompleteSample();
            Assert.False(gate.IsInFlight);
            Assert.True(gate.TryBeginSample(out long gen2));
            Assert.Equal(invalidatedGen, gen2);
            Assert.True(gate.ShouldApplyResult(gen2, isDisposed: false, isHidden: false, isCollapsedTopLineActive: true));
            gate.CompleteSample();
            Assert.False(gate.IsInFlight);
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
            XDocument doc = RepoTestHelper.LoadXml("IslandOS.UI", "MainWindow.xaml");

            // Guard collapsed pill indicator is icon-only (no text label inside CollapsedDataGuardIndicator)
            RepoTestHelper.RequireByXName(doc, "CollapsedDataGuardIndicator");
            RepoTestHelper.AssertXNameAbsent(doc, "CollapsedDataGuardText");

            // 3-option Voice trigger dropdown
            XElement triggerCombo = RepoTestHelper.RequireByXName(doc, "VoiceTriggerModeCombo", "ComboBox");
            var tags = triggerCombo.Descendants()
                .Select(e => RepoTestHelper.GetAttributeValue(e, "Tag"))
                .Where(v => !string.IsNullOrEmpty(v))
                .ToList();
            Assert.Contains("HotkeyOnly", tags);
            Assert.Contains("SmartPillPrompt", tags);
            Assert.Contains("AutoListenOnFocus", tags);

            // Video captions CC buttons on both recording pill and panel
            RepoTestHelper.RequireByXName(doc, "RecPillCcBtn");
            RepoTestHelper.RequireByXName(doc, "RecordOptCcBtn");

            // Adaptive Top Edge Line, Top Bezel Notch & Focus Mode minimal icons
            RepoTestHelper.RequireByXName(doc, "CollapsedTopLine");
            RepoTestHelper.RequireByXName(doc, "ShellStyleNotchBtn");
            RepoTestHelper.RequireByXName(doc, "ShellStyleLineBtn");
            RepoTestHelper.RequireByXName(doc, "FocusUiModeToggle");
            RepoTestHelper.RequireByXName(doc, "MoreTabsButton");
        }

        [Fact]
        public void MainWindowUi_EnforcesUnifiedWidthIconFirstControlsAndCleanCopy()
        {
            XDocument doc = RepoTestHelper.LoadXml("IslandOS.UI", "MainWindow.xaml");

            // Explicit per-module expanded tab width tiers across all 11 tabs (compiled production math)
            Assert.Equal(392, IslandLayoutMath.ExpandedCompactTabLogicalWidthDip);
            Assert.Equal(456, IslandLayoutMath.ExpandedMediumTabLogicalWidthDip);
            Assert.Equal(516, IslandLayoutMath.ExpandedWideTabLogicalWidthDip);
            Assert.Equal(516, IslandLayoutMath.ExpandedTabLogicalWidthDip);
            foreach (string tab in new[] { "Media", "Pomodoro", "Voice" })
            {
                Assert.Equal(392, IslandLayoutMath.GetExpandedTabLogicalWidth(tab));
            }
            foreach (string tab in new[] { "Clipboard", "Tasks", "Record" })
            {
                Assert.Equal(456, IslandLayoutMath.GetExpandedTabLogicalWidth(tab));
            }
            foreach (string tab in new[] { "System", "Calendar", "DataGuard", "Shelf", "Settings" })
            {
                Assert.Equal(516, IslandLayoutMath.GetExpandedTabLogicalWidth(tab));
            }

            // Manual recorder command bar removed; search & voice command bars collapsed behind icon triggers
            RepoTestHelper.AssertXNameAbsent(doc, "RecordCommandBox");

            XElement clipboardSearch = RepoTestHelper.RequireByXName(doc, "ClipboardSearchContainer", "Grid");
            RepoTestHelper.AssertAttributeEquals(clipboardSearch, "Grid.Column", "0");
            RepoTestHelper.AssertAttributeEquals(clipboardSearch, "Visibility", "Collapsed");

            XElement dataGuardSearch = RepoTestHelper.RequireByXName(doc, "DataGuardSearchContainer", "Grid");
            RepoTestHelper.AssertAttributeEquals(dataGuardSearch, "Visibility", "Collapsed");

            RepoTestHelper.AssertXNameAbsent(doc, "VoiceCommandContainer");
            RepoTestHelper.RequireByXName(doc, "TopCommandBarContainer", "StackPanel");
            RepoTestHelper.RequireByXName(doc, "VoiceAssistantCommandBox", "TextBox");

            // Circular CPU/RAM gauges preserved
            RepoTestHelper.RequireByXName(doc, "SysCpuBar", "ProgressRing");
            RepoTestHelper.RequireByXName(doc, "SysRamBar", "ProgressRing");

            // Obvious redundant copy removed from XAML element attributes/text
            var allCopyValues = doc.Descendants()
                .SelectMany(e => e.Attributes().Select(a => a.Value).Append(e.Value))
                .ToList();
            Assert.DoesNotContain(allCopyValues, v => string.Equals(v, "Mic On", StringComparison.Ordinal));
            Assert.DoesNotContain(allCopyValues, v => string.Equals(v, "Cam Off", StringComparison.Ordinal));
            Assert.DoesNotContain(allCopyValues, v => v.Contains("Click Play to launch", StringComparison.Ordinal));
            Assert.DoesNotContain(allCopyValues, v => v.Contains("RECENTLY PLAYED", StringComparison.Ordinal));
            Assert.DoesNotContain(allCopyValues, v => v.Contains("Drop / Add", StringComparison.Ordinal));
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
            string path = ScreenshotPathHelper.BuildScreenshotFilePath("/tmp/shots", new DateTime(2026, 12, 31, 9, 5, 42, 123));
            Assert.EndsWith("Screenshot_2026-12-31_09-05-42-123.png", path);

            string collisionPath = ScreenshotPathHelper.BuildScreenshotFilePath("/tmp/shots", new DateTime(2026, 12, 31, 9, 5, 42, 123), collisionIndex: 2);
            Assert.EndsWith("Screenshot_2026-12-31_09-05-42-123_2.png", collisionPath);
        }

        [Fact]
        public void ScreenshotPathHelper_CreateUniqueScreenshotFile_NeverOverwritesSameTimestamp()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"islandos_shots_{Guid.NewGuid():N}");
            try
            {
                var timestamp = new DateTime(2026, 12, 31, 9, 5, 42, 500);
                string path1;
                string path2;

                using (var fs1 = ScreenshotPathHelper.CreateUniqueScreenshotFile(tempDir, timestamp, out path1))
                {
                    fs1.WriteByte(0x11);
                }

                using (var fs2 = ScreenshotPathHelper.CreateUniqueScreenshotFile(tempDir, timestamp, out path2))
                {
                    fs2.WriteByte(0x22);
                }

                Assert.NotEqual(path1, path2);
                Assert.EndsWith("Screenshot_2026-12-31_09-05-42-500.png", path1);
                Assert.EndsWith("Screenshot_2026-12-31_09-05-42-500_1.png", path2);
                Assert.Equal(new byte[] { 0x11 }, File.ReadAllBytes(path1));
                Assert.Equal(new byte[] { 0x22 }, File.ReadAllBytes(path2));
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void MainWindowXaml_AppliesLolaUnwrappedLayoutFocusRingTaskPlaceholderHoverMoreAndRectPill()
        {
            XDocument doc = RepoTestHelper.LoadXml("IslandOS.UI", "MainWindow.xaml");

            // Collapsed square-cornered shell (8px radius, 138x42 original aspect ratio — NOT a 21px capsule pill)
            XElement rootLayout = RepoTestHelper.RequireByXName(doc, "RootLayout", "Grid");
            RepoTestHelper.AssertAttributeEquals(rootLayout, "Background", "Transparent");
            RepoTestHelper.AssertAttributeEquals(rootLayout, "UseLayoutRounding", "True");

            RepoTestHelper.RequireByXName(doc, "ShellShadowHost", "Grid");
            XElement shellClipContainer = RepoTestHelper.RequireByXName(doc, "ShellClipContainer", "Grid");
            RepoTestHelper.AssertAttributeEquals(shellClipContainer, "Background", "Transparent");

            XElement rootBorder = RepoTestHelper.RequireByXName(doc, "RootBorder", "Border");
            RepoTestHelper.AssertAttributeEquals(rootBorder, "Width", "138");
            RepoTestHelper.AssertAttributeEquals(rootBorder, "Height", "42");
            RepoTestHelper.AssertAttributeEquals(rootBorder, "BorderThickness", "0");
            RepoTestHelper.AssertAttributeEquals(rootBorder, "BorderBrush", "Transparent");
            RepoTestHelper.AssertAttributeEquals(rootBorder, "CornerRadius", "8");
            Assert.Contains(rootBorder.Elements(), e => e.Name.LocalName == "Border.Background");
            Assert.DoesNotContain(rootBorder.Elements(), e => e.Name.LocalName == "Border.BorderBrush");

            XElement rootGrid = RepoTestHelper.RequireByXName(doc, "RootGrid", "Grid");
            RepoTestHelper.AssertAttributeEquals(rootGrid, "Width", "138");
            RepoTestHelper.AssertAttributeEquals(rootGrid, "Height", "42");
            RepoTestHelper.AssertAttributeEquals(rootGrid, "CornerRadius", "8");
            RepoTestHelper.AssertAttributeEquals(rootGrid, "HorizontalAlignment", "Center");
            RepoTestHelper.AssertAttributeEquals(rootGrid, "VerticalAlignment", "Top");

            // GPU clip math matches the crisp 8px collapsed square-cornered geometry (strictly < half-height, not a pill)
            Assert.Equal(8, IslandLayoutMath.CollapsedPillCornerRadiusDip);
            Assert.True(IslandLayoutMath.CollapsedPillCornerRadiusDip < IslandLayoutMath.CollapsedDefaultHeightDip / 2.0);
            Assert.Equal(14, IslandLayoutMath.NotificationCornerRadiusDip);
            Assert.Equal(16, IslandLayoutMath.ExpandedCardCornerRadiusDip);
            Assert.Equal(4, IslandLayoutMath.TopEdgeLineCornerRadiusDip);
            var clip = IslandLayoutMath.ComputePillClipBounds(138, 42, IslandLayoutMath.CollapsedPillCornerRadiusDip);
            Assert.Equal(138f, clip.WidthDip);
            Assert.Equal(42f, clip.HeightDip);
            Assert.Equal(8f, clip.CornerRadiusDip);
            Assert.Equal(138f / 42f, clip.WidthDip / clip.HeightDip, precision: 5);

            // More modules opens on hover
            XElement moreTabsBtn = RepoTestHelper.RequireByXName(doc, "MoreTabsButton");
            RepoTestHelper.AssertAttributeEquals(moreTabsBtn, "PointerEntered", "MoreTabsButton_PointerEntered");
            RepoTestHelper.RequireByXName(doc, "MoreTabsFlyout");

            // Task input placeholder
            Assert.Contains(doc.Descendants(), e =>
                string.Equals(RepoTestHelper.GetAttributeValue(e, "PlaceholderText"), "Add a task here", StringComparison.Ordinal));

            // Upgraded Focus countdown ring & mode switch
            RepoTestHelper.RequireByXName(doc, "FocusProgressRing");
            RepoTestHelper.RequireByXName(doc, "FocusModeBtn");
            RepoTestHelper.RequireByXName(doc, "BreakModeBtn");
            RepoTestHelper.RequireByXName(doc, "TimerEtaText");

            // Lola panel: renamed, NC button, friendly trigger copy, live meter directly under Lola header
            XElement lolaTitle = doc.Descendants().FirstOrDefault(e =>
                string.Equals(RepoTestHelper.GetAttributeValue(e, "Text"), "Lola", StringComparison.Ordinal) &&
                string.Equals(RepoTestHelper.GetAttributeValue(e, "Foreground"), "#F4F4F6", StringComparison.Ordinal));
            Assert.True(lolaTitle != null, "Expected Lola header TextBlock with Text=\"Lola\" and Foreground=\"#F4F4F6\".");

            XElement meter = RepoTestHelper.RequireByXName(doc, "VoiceLiveMeterBar");
            XElement trigger = RepoTestHelper.RequireByXName(doc, "VoiceTriggerModeCombo");
            RepoTestHelper.RequireByXName(doc, "VoiceNoiseCancelBtn");

            Assert.True(
                RepoTestHelper.IsBeforeInDocumentOrder(doc, lolaTitle, meter) &&
                RepoTestHelper.IsBeforeInDocumentOrder(doc, meter, trigger),
                "VoiceLiveMeterBar must appear directly underneath the Lola header and above the trigger dropdown.");

            var attrValues = doc.Descendants().SelectMany(e => e.Attributes().Select(a => a.Value)).ToList();
            Assert.DoesNotContain(attrValues, v => v.Contains("Voice & Assistant", StringComparison.Ordinal));
            Assert.DoesNotContain(attrValues, v => v.Contains("Typing Trigger", StringComparison.Ordinal));
            Assert.Contains(attrValues, v => string.Equals(v, "Voice typing", StringComparison.Ordinal));
            Assert.Contains(attrValues, v => string.Equals(v, "Show mic when typing", StringComparison.Ordinal));
            Assert.Contains(attrValues, v => string.Equals(v, "Listen automatically when typing", StringComparison.Ordinal));
            Assert.Contains(attrValues, v => string.Equals(v, "Ask Lola", StringComparison.Ordinal));
        }

        [Fact]
        public void XDocumentQueries_SurviveCrlfLineEndingsAndReorderedAttributes()
        {
            string crlfReorderedXaml =
                "<Window xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\"\r\n" +
                "        xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\">\r\n" +
                "  <Grid Background=\"Transparent\" x:Name=\"RootLayout\">\r\n" +
                "    <Border CornerRadius=\"8\" BorderThickness=\"0\" BorderBrush=\"Transparent\"\r\n" +
                "            Background=\"#000000\" Height=\"42\" Width=\"138\" x:Name=\"RootBorder\" />\r\n" +
                "  </Grid>\r\n" +
                "</Window>\r\n";

            XDocument doc = RepoTestHelper.ParseXml(crlfReorderedXaml);
            XElement rootBorder = RepoTestHelper.RequireByXName(doc, "RootBorder", "Border");
            RepoTestHelper.AssertAttributeEquals(rootBorder, "Width", "138");
            RepoTestHelper.AssertAttributeEquals(rootBorder, "Height", "42");
            RepoTestHelper.AssertAttributeEquals(rootBorder, "Background", "#000000");
            RepoTestHelper.AssertAttributeEquals(rootBorder, "CornerRadius", "8");
        }

        private sealed class FakeTinyAsrNativeBridge : ITinyAsrNativeBridge
        {
            public int LoadCalls;
            public int UnloadCalls;
            public int DictationStartCalls;
            public int DictationStopCalls;
            public int TranscribeCalls;
            public int ClearCaptionAudioCalls;
            public int LoadResult;
            public int DictationStartResult;
            public int UnloadResult = 1;
            public bool ThrowOnUnload;
            public string LastError = "";
            public Func<string, int, int> OnDictationStart;
            public Func<byte[], UIntPtr, int> OnDictationStop;
            public Func<string, string, int> OnTranscribe;

            public static void WriteUtf8(byte[] buf, string text)
            {
                if (buf == null || buf.Length == 0) return;
                Array.Clear(buf, 0, buf.Length);
                if (string.IsNullOrEmpty(text)) return;
                byte[] bytes = Encoding.UTF8.GetBytes(text);
                int count = Math.Min(bytes.Length, buf.Length - 1);
                Array.Copy(bytes, 0, buf, 0, count);
                buf[count] = 0;
            }

            public int LoadModels(string asrPath, string vadPath, uint threads)
            {
                Interlocked.Increment(ref LoadCalls);
                return LoadResult;
            }

            public int UnloadModels()
            {
                Interlocked.Increment(ref UnloadCalls);
                if (ThrowOnUnload)
                {
                    throw new DllNotFoundException("islandos_core.dll unavailable");
                }
                return UnloadResult;
            }

            public int SetNoiseCancellation(int enabled) => 0;

            public int DictationStart(string lang, int autoStopOnSilence)
            {
                Interlocked.Increment(ref DictationStartCalls);
                return OnDictationStart != null ? OnDictationStart(lang, autoStopOnSilence) : DictationStartResult;
            }

            public int DictationPoll(byte[] committedBuf, UIntPtr committedMax, byte[] partialBuf, UIntPtr partialMax, out int isActive, out int eouTriggered)
            {
                isActive = 0;
                eouTriggered = 0;
                return 0;
            }

            public int DictationStop(byte[] finalBuf, UIntPtr finalMax)
            {
                Interlocked.Increment(ref DictationStopCalls);
                return OnDictationStop != null ? OnDictationStop(finalBuf, finalMax) : 0;
            }

            public int TranscribeRecordingToSrt(string srtPath, string lang)
            {
                Interlocked.Increment(ref TranscribeCalls);
                return OnTranscribe != null ? OnTranscribe(srtPath, lang) : 0;
            }

            public int ClearRecordingCaptionAudio()
            {
                Interlocked.Increment(ref ClearCaptionAudioCalls);
                return 0;
            }

            public string GetLastError() => LastError;
        }

        [Fact]
        public async Task TinyAsrService_GenerateRecordingCaptions_ClearsBufferOnBlankPathAndModelSetupFailure()
        {
            long clock = 1_000;
            var bridge = new FakeTinyAsrNativeBridge
            {
                LoadResult = -4,
                LastError = "Simulated model load failure"
            };

            string tempDir = Path.Combine(Path.GetTempPath(), "IslandOS_TinyAsr_ClearBufTest_" + Guid.NewGuid().ToString("N"));
            using var service = new TinyAsrService(
                bridge,
                tickProvider: () => Interlocked.Read(ref clock),
                areModelsDownloaded: () => true,
                modelsDirProvider: () => tempDir);

            // Blank path returns early and releases buffered caption PCM.
            var blankResult = await service.GenerateRecordingCaptionsAsync("   ");
            Assert.False(blankResult.Ok);
            Assert.Equal(0, bridge.TranscribeCalls);
            Assert.Equal(1, bridge.ClearCaptionAudioCalls);

            // Failed EnsureModelsReadyAsync returns early and releases buffered caption PCM.
            var loadFailResult = await service.GenerateRecordingCaptionsAsync(Path.Combine(tempDir, "clip.mp4"));
            Assert.False(loadFailResult.Ok);
            Assert.Equal(0, bridge.TranscribeCalls);
            Assert.Equal(2, bridge.ClearCaptionAudioCalls);

            // Once models load and native transcribe runs, ClearRecordingCaptionAudio is not redundantly called.
            bridge.LoadResult = 0;
            var okResult = await service.GenerateRecordingCaptionsAsync(Path.Combine(tempDir, "clip.mp4"));
            Assert.True(okResult.Ok);
            Assert.Equal(1, bridge.TranscribeCalls);
            Assert.Equal(2, bridge.ClearCaptionAudioCalls);
        }

        [Fact]
        public async Task TinyAsrService_CaptionGeneration_BlocksUnloadWhileRunningAndUnloadsAfter180Seconds()
        {
            long clock = 10_000;
            var transcribeStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseTranscribe = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var bridge = new FakeTinyAsrNativeBridge
            {
                OnTranscribe = (_, _) =>
                {
                    transcribeStarted.TrySetResult(true);
                    releaseTranscribe.Task.GetAwaiter().GetResult();
                    return 0;
                }
            };

            string tempDir = Path.Combine(Path.GetTempPath(), "IslandOS_TinyAsr_CaptionTest_" + Guid.NewGuid().ToString("N"));
            using var service = new TinyAsrService(
                bridge,
                tickProvider: () => Interlocked.Read(ref clock),
                areModelsDownloaded: () => true,
                modelsDirProvider: () => tempDir);

            var captionTask = service.GenerateRecordingCaptionsAsync(Path.Combine(tempDir, "clip.mp4"));
            await transcribeStarted.Task;

            Assert.True(service.IsLoaded);
            Assert.True(service.IsGeneratingCaptions);
            Assert.False(service.IsIdlePastThreshold(clock + TinyAsrService.DefaultIdleUnloadMs));
            Assert.False(service.TryUnloadModelsIfIdle());
            Assert.Equal(0, bridge.UnloadCalls);

            Interlocked.Exchange(ref clock, 50_000);
            releaseTranscribe.TrySetResult(true);
            var result = await captionTask;

            Assert.True(result.Ok);
            Assert.False(service.IsGeneratingCaptions);
            Assert.Equal(50_000, service.LastActivityTick);
            Assert.False(service.IsIdlePastThreshold(50_000 + TinyAsrService.DefaultIdleUnloadMs - 1));
            Assert.True(service.IsIdlePastThreshold(50_000 + TinyAsrService.DefaultIdleUnloadMs));

            Assert.True(service.TryUnloadModelsIfIdle());
            Assert.False(service.IsLoaded);
            Assert.Equal(0, service.LastActivityTick);
            Assert.Equal(1, bridge.UnloadCalls);
        }

        [Fact]
        public async Task TinyAsrService_DownloadViaEnsureModelsReady_LoadsOnceBlocksUnloadAndUnloadsAfter180Seconds()
        {
            long clock = 25_000;
            bool downloaded = false;
            var downloadStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseDownload = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var bridge = new FakeTinyAsrNativeBridge();
            string tempDir = Path.Combine(Path.GetTempPath(), "IslandOS_TinyAsr_DownloadTest_" + Guid.NewGuid().ToString("N"));

            try
            {
                using var service = new TinyAsrService(
                    bridge,
                    tickProvider: () => Interlocked.Read(ref clock),
                    areModelsDownloaded: () => downloaded,
                    modelsDirProvider: () => tempDir,
                    downloadFileAsync: async (_, _, _, _, _, _) =>
                    {
                        downloadStarted.TrySetResult(true);
                        await releaseDownload.Task;
                        downloaded = true;
                    });

                var ensureTask = service.EnsureModelsReadyAsync();
                await downloadStarted.Task;

                Assert.False(service.TryUnloadModelsIfIdle());
                Assert.False(service.IsIdlePastThreshold(clock + TinyAsrService.DefaultIdleUnloadMs));

                Interlocked.Exchange(ref clock, 40_000);
                releaseDownload.TrySetResult(true);
                var result = await ensureTask;

                Assert.True(result.Ok);
                Assert.True(service.IsLoaded);
                Assert.Equal(1, bridge.LoadCalls);
                Assert.Equal(40_000, service.LastActivityTick);

                Assert.False(service.IsIdlePastThreshold(40_000 + TinyAsrService.DefaultIdleUnloadMs - 1));
                Assert.True(service.IsIdlePastThreshold(40_000 + TinyAsrService.DefaultIdleUnloadMs));
                Assert.True(service.TryUnloadModelsIfIdle());
                Assert.False(service.IsLoaded);
                Assert.Equal(1, bridge.UnloadCalls);
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public async Task TinyAsrService_FailedDictationStart_RecordsActivityAndUnloadsAfter180Seconds()
        {
            long clock = 60_000;
            var bridge = new FakeTinyAsrNativeBridge
            {
                DictationStartResult = -5,
                LastError = "Microphone busy"
            };
            string tempDir = Path.Combine(Path.GetTempPath(), "IslandOS_TinyAsr_FailStartTest_" + Guid.NewGuid().ToString("N"));

            using var service = new TinyAsrService(
                bridge,
                tickProvider: () => Interlocked.Read(ref clock),
                areModelsDownloaded: () => true,
                modelsDirProvider: () => tempDir);

            var result = await service.StartListeningAsync(assistantMode: false, autoStopOnSilence: false);

            Assert.False(result.Ok);
            Assert.Equal("Microphone busy", result.Message);
            Assert.False(service.IsListening);
            Assert.True(service.IsLoaded);
            Assert.Equal(60_000, service.LastActivityTick);

            Assert.False(service.IsIdlePastThreshold(60_000 + TinyAsrService.DefaultIdleUnloadMs - 1));
            Assert.True(service.IsIdlePastThreshold(60_000 + TinyAsrService.DefaultIdleUnloadMs));
            Assert.True(service.TryUnloadModelsIfIdle());
            Assert.False(service.IsLoaded);
            Assert.Equal(1, bridge.UnloadCalls);
        }

        [Fact]
        public async Task TinyAsrService_Dispose_UnloadsLoadedModelsSafelyAndIdempotently()
        {
            long clock = 100_000;
            string tempDir = Path.Combine(Path.GetTempPath(), "IslandOS_TinyAsr_DisposeTest_" + Guid.NewGuid().ToString("N"));

            // 1. Loaded models are unloaded once on Dispose and state is reset
            var bridge = new FakeTinyAsrNativeBridge();
            var service = new TinyAsrService(
                bridge,
                tickProvider: () => Interlocked.Read(ref clock),
                areModelsDownloaded: () => true,
                modelsDirProvider: () => tempDir);

            var ready = await service.EnsureModelsReadyAsync();
            Assert.True(ready.Ok);
            Assert.True(service.IsLoaded);

            service.Dispose();
            Assert.False(service.IsLoaded);
            Assert.Equal(0, service.LastActivityTick);
            Assert.Equal(1, bridge.UnloadCalls);

            // Second Dispose is a no-op
            service.Dispose();
            Assert.Equal(1, bridge.UnloadCalls);

            // 2. Dispose stays exception-safe when native DLL is unavailable
            var throwingBridge = new FakeTinyAsrNativeBridge { ThrowOnUnload = true };
            var throwingService = new TinyAsrService(
                throwingBridge,
                tickProvider: () => Interlocked.Read(ref clock),
                areModelsDownloaded: () => true,
                modelsDirProvider: () => tempDir);

            Assert.True((await throwingService.EnsureModelsReadyAsync()).Ok);
            var ex = Record.Exception(() => throwingService.Dispose());
            Assert.Null(ex);
            Assert.False(throwingService.IsLoaded);
            Assert.Equal(0, throwingService.LastActivityTick);
            Assert.Equal(1, throwingBridge.UnloadCalls);

            // 3. Unloaded service does not invoke native unload on Dispose
            var idleBridge = new FakeTinyAsrNativeBridge();
            var idleService = new TinyAsrService(
                idleBridge,
                tickProvider: () => Interlocked.Read(ref clock),
                areModelsDownloaded: () => true,
                modelsDirProvider: () => tempDir);
            idleService.Dispose();
            Assert.Equal(0, idleBridge.UnloadCalls);
        }

        [Fact]
        public void MainWindowCodeBehind_ChecksTinyAsrServiceActivityAndTouchesAllLoadPaths()
        {
            string codeBehind = File.ReadAllText(Path.Combine(RepoTestHelper.GetRepoRoot(), "IslandOS.UI", "MainWindow.xaml.cs"));

            Assert.Contains("_tinyAsrService.IsIdlePastThreshold(nowTick, TinyAsrService.DefaultIdleUnloadMs, _lastVoiceActiveTick)", codeBehind);
            Assert.Contains("private void TouchVoiceModelActivity()", codeBehind);
            Assert.Contains("_tinyAsrService?.TouchActivity();", codeBehind);
            Assert.DoesNotContain("_lastVoiceActiveTick > 0 && (nowTick - _lastVoiceActiveTick) >= 180_000", codeBehind);
        }

        [Fact]
        public async Task TinyAsrService_StopListeningAsync_ReturnsImmediatelyClearsStateAndDeliversFinalTranscript()
        {
            long clock = 10_000;
            var stopEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseStop = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var bridge = new FakeTinyAsrNativeBridge
            {
                OnDictationStop = (buf, _) =>
                {
                    stopEntered.TrySetResult(true);
                    releaseStop.Task.GetAwaiter().GetResult();
                    FakeTinyAsrNativeBridge.WriteUtf8(buf, "hello island");
                    return 0;
                }
            };

            string tempDir = Path.Combine(Path.GetTempPath(), "IslandOS_TinyAsr_StopAsyncTest_" + Guid.NewGuid().ToString("N"));
            using var service = new TinyAsrService(
                bridge,
                tickProvider: () => Interlocked.Read(ref clock),
                areModelsDownloaded: () => true,
                modelsDirProvider: () => tempDir);

            Assert.True((await service.StartListeningAsync(assistantMode: false, autoStopOnSilence: false)).Ok);
            Assert.True(service.IsListening);

            Task<string> stopTask = service.StopListeningAsync();

            Assert.False(stopTask.IsCompleted);
            Assert.False(service.IsListening);
            Assert.True(service.IsStopping);
            Assert.Equal("", service.GetSnapshot().LivePartialText);

            await stopEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Interlocked.Exchange(ref clock, 22_000);
            releaseStop.TrySetResult(true);

            string finalText = await stopTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("hello island", finalText);
            Assert.False(service.IsStopping);
            Assert.False(service.IsListening);
            Assert.Equal(22_000, service.LastActivityTick);
            Assert.Equal(1, bridge.DictationStopCalls);
        }

        [Fact]
        public async Task TinyAsrService_StopListeningAsync_DoubleCallReusesInFlightTaskAndInvokesNativeOnce()
        {
            long clock = 15_000;
            var stopEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseStop = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var bridge = new FakeTinyAsrNativeBridge
            {
                OnDictationStop = (buf, _) =>
                {
                    stopEntered.TrySetResult(true);
                    releaseStop.Task.GetAwaiter().GetResult();
                    FakeTinyAsrNativeBridge.WriteUtf8(buf, "deduped tail");
                    return 0;
                }
            };

            string tempDir = Path.Combine(Path.GetTempPath(), "IslandOS_TinyAsr_DoubleStopTest_" + Guid.NewGuid().ToString("N"));
            using var service = new TinyAsrService(
                bridge,
                tickProvider: () => Interlocked.Read(ref clock),
                areModelsDownloaded: () => true,
                modelsDirProvider: () => tempDir);

            Assert.True((await service.StartListeningAsync(assistantMode: true, autoStopOnSilence: true)).Ok);

            Task<string> firstStop = service.StopListeningAsync();
            await stopEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Task<string> secondStop = service.StopListeningAsync();

            Assert.Same(firstStop, secondStop);

            releaseStop.TrySetResult(true);
            string[] results = await Task.WhenAll(firstStop, secondStop).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal("deduped tail", results[0]);
            Assert.Equal("deduped tail", results[1]);
            Assert.Equal(1, bridge.DictationStopCalls);
        }

        [Fact]
        public async Task TinyAsrService_StopListeningAsync_BlocksIdleUnloadWhileStopping()
        {
            long clock = 20_000;
            var stopEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseStop = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var bridge = new FakeTinyAsrNativeBridge
            {
                OnDictationStop = (_, _) =>
                {
                    stopEntered.TrySetResult(true);
                    releaseStop.Task.GetAwaiter().GetResult();
                    return 0;
                }
            };

            string tempDir = Path.Combine(Path.GetTempPath(), "IslandOS_TinyAsr_StopUnloadTest_" + Guid.NewGuid().ToString("N"));
            using var service = new TinyAsrService(
                bridge,
                tickProvider: () => Interlocked.Read(ref clock),
                areModelsDownloaded: () => true,
                modelsDirProvider: () => tempDir);

            Assert.True((await service.StartListeningAsync(assistantMode: false, autoStopOnSilence: false)).Ok);

            Task<string> stopTask = service.StopListeningAsync();
            await stopEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(service.IsStopping);
            Assert.False(service.IsIdlePastThreshold(clock + TinyAsrService.DefaultIdleUnloadMs));
            Assert.False(service.TryUnloadModelsIfIdle());
            Assert.Equal(0, bridge.UnloadCalls);

            Interlocked.Exchange(ref clock, 35_000);
            releaseStop.TrySetResult(true);
            await stopTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.False(service.IsStopping);
            Assert.False(service.IsIdlePastThreshold(35_000 + TinyAsrService.DefaultIdleUnloadMs - 1));
            Assert.True(service.IsIdlePastThreshold(35_000 + TinyAsrService.DefaultIdleUnloadMs));
            Assert.True(service.TryUnloadModelsIfIdle());
            Assert.False(service.IsLoaded);
            Assert.Equal(1, bridge.UnloadCalls);
        }

        [Fact]
        public async Task TinyAsrService_StartListeningAsync_SerializesBehindInFlightStop()
        {
            long clock = 30_000;
            int stopCompleted = 0;
            int startObservedStopCompleted = -1;
            var stopEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseStop = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var bridge = new FakeTinyAsrNativeBridge
            {
                OnDictationStop = (_, _) =>
                {
                    stopEntered.TrySetResult(true);
                    releaseStop.Task.GetAwaiter().GetResult();
                    Volatile.Write(ref stopCompleted, 1);
                    return 0;
                },
                OnDictationStart = (_, _) =>
                {
                    if (Volatile.Read(ref stopCompleted) == 1)
                    {
                        startObservedStopCompleted = 1;
                    }
                    else if (startObservedStopCompleted < 0)
                    {
                        startObservedStopCompleted = 0;
                    }
                    return 0;
                }
            };

            string tempDir = Path.Combine(Path.GetTempPath(), "IslandOS_TinyAsr_SerializeRestartTest_" + Guid.NewGuid().ToString("N"));
            using var service = new TinyAsrService(
                bridge,
                tickProvider: () => Interlocked.Read(ref clock),
                areModelsDownloaded: () => true,
                modelsDirProvider: () => tempDir);

            Assert.True((await service.StartListeningAsync(assistantMode: false, autoStopOnSilence: false)).Ok);
            Assert.Equal(1, bridge.DictationStartCalls);

            Task<string> stopTask = service.StopListeningAsync();
            await stopEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var restartTask = service.StartListeningAsync(assistantMode: true, autoStopOnSilence: true);
            await Task.Delay(40);
            Assert.False(restartTask.IsCompleted);
            Assert.Equal(1, bridge.DictationStartCalls);

            releaseStop.TrySetResult(true);
            await stopTask.WaitAsync(TimeSpan.FromSeconds(5));
            var restartResult = await restartTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(restartResult.Ok);
            Assert.Equal(2, bridge.DictationStartCalls);
            Assert.Equal(1, startObservedStopCompleted);
            Assert.True(service.IsListening);
            Assert.True(service.IsAssistantMode);
        }

        [Fact]
        public async Task TinyAsrService_Dispose_WaitsForActiveStopBeforeUnloadingAndBoundsStuckStop()
        {
            long clock = 40_000;
            string tempDir = Path.Combine(Path.GetTempPath(), "IslandOS_TinyAsr_DisposeActiveStopTest_" + Guid.NewGuid().ToString("N"));

            // 1. Dispose waits for in-flight stop to finish before unloading models
            var stopEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseStop = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int stopFinished = 0;
            var bridge = new FakeTinyAsrNativeBridge
            {
                OnDictationStop = (_, _) =>
                {
                    stopEntered.TrySetResult(true);
                    releaseStop.Task.GetAwaiter().GetResult();
                    Volatile.Write(ref stopFinished, 1);
                    return 0;
                }
            };

            var service = new TinyAsrService(
                bridge,
                tickProvider: () => Interlocked.Read(ref clock),
                areModelsDownloaded: () => true,
                modelsDirProvider: () => tempDir,
                disposeStopTimeoutMs: 2000);

            Assert.True((await service.StartListeningAsync(assistantMode: false, autoStopOnSilence: false)).Ok);
            Task<string> stopTask = service.StopListeningAsync();
            await stopEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Task disposeTask = Task.Run(() => service.Dispose());
            await Task.Delay(40);
            Assert.Equal(0, bridge.UnloadCalls);

            releaseStop.TrySetResult(true);
            await Task.WhenAll(stopTask, disposeTask).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(1, Volatile.Read(ref stopFinished));
            Assert.Equal(1, bridge.DictationStopCalls);
            Assert.Equal(1, bridge.UnloadCalls);
            Assert.False(service.IsLoaded);
            Assert.Equal(0, service.LastActivityTick);

            // 2. Dispose bounds wait if native stop hangs so window close cannot deadlock
            var hungStopEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseHungStop = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var hungBridge = new FakeTinyAsrNativeBridge
            {
                OnDictationStop = (_, _) =>
                {
                    hungStopEntered.TrySetResult(true);
                    releaseHungStop.Task.GetAwaiter().GetResult();
                    return 0;
                }
            };

            var hungService = new TinyAsrService(
                hungBridge,
                tickProvider: () => Interlocked.Read(ref clock),
                areModelsDownloaded: () => true,
                modelsDirProvider: () => tempDir,
                disposeStopTimeoutMs: 80);

            Assert.True((await hungService.StartListeningAsync(assistantMode: false, autoStopOnSilence: false)).Ok);
            Task<string> hungStopTask = hungService.StopListeningAsync();
            await hungStopEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var sw = Stopwatch.StartNew();
            hungService.Dispose();
            sw.Stop();

            Assert.True(sw.ElapsedMilliseconds < 1500, $"Dispose should stay bounded; took {sw.ElapsedMilliseconds}ms.");
            Assert.Equal(1, hungBridge.UnloadCalls);
            Assert.False(hungService.IsLoaded);

            releaseHungStop.TrySetResult(true);
            await hungStopTask.WaitAsync(TimeSpan.FromSeconds(5));
        }

        [Fact]
        public async Task TinyAsrService_StopListeningAsync_CallerReturnLatencyIsUnblockedFor200msNativeStop()
        {
            long clock = 50_000;
            const int mockStopDelayMs = 200;
            var bridge = new FakeTinyAsrNativeBridge
            {
                OnDictationStop = (buf, _) =>
                {
                    Thread.Sleep(mockStopDelayMs);
                    FakeTinyAsrNativeBridge.WriteUtf8(buf, "final transcript");
                    return 0;
                }
            };

            string tempDir = Path.Combine(Path.GetTempPath(), "IslandOS_TinyAsr_LatencyTest_" + Guid.NewGuid().ToString("N"));
            using var service = new TinyAsrService(
                bridge,
                tickProvider: () => Interlocked.Read(ref clock),
                areModelsDownloaded: () => true,
                modelsDirProvider: () => tempDir);

            // Baseline: synchronous StopListening blocks caller thread for ~200 ms
            Assert.True((await service.StartListeningAsync(assistantMode: false, autoStopOnSilence: false)).Ok);
            var syncSw = Stopwatch.StartNew();
            string syncText = service.StopListening();
            syncSw.Stop();

            Assert.Equal("final transcript", syncText);
            Assert.True(syncSw.ElapsedMilliseconds >= 150, $"Expected sync stop to block caller >= 150ms, got {syncSw.ElapsedMilliseconds}ms.");

            // After: async StopListeningAsync returns to caller immediately while native stop runs off-thread
            Assert.True((await service.StartListeningAsync(assistantMode: false, autoStopOnSilence: false)).Ok);
            var asyncCallSw = Stopwatch.StartNew();
            Task<string> asyncStopTask = service.StopListeningAsync();
            asyncCallSw.Stop();

            Assert.True(asyncCallSw.ElapsedMilliseconds < 100, $"Expected StopListeningAsync caller return < 100ms, got {asyncCallSw.ElapsedMilliseconds}ms.");
            Assert.True(asyncCallSw.ElapsedMilliseconds < syncSw.ElapsedMilliseconds);

            string asyncText = await asyncStopTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("final transcript", asyncText);
        }

        [Fact]
        public void MainWindowCodeBehind_UsesStopListeningAsyncInsteadOfSynchronousStopListening()
        {
            string codeBehind = File.ReadAllText(Path.Combine(RepoTestHelper.GetRepoRoot(), "IslandOS.UI", "MainWindow.xaml.cs"));

            Assert.Contains("_tinyAsrService.StopListeningAsync()", codeBehind);
            Assert.DoesNotContain("_tinyAsrService.StopListening()", codeBehind);
            Assert.Contains("private Task StopVoiceListeningAndFinalizeAsync()", codeBehind);
            Assert.DoesNotContain("StopVoiceListeningAndFinalize();", codeBehind);
            Assert.Contains("RunUiAction(nameof(VoicePillStop_Click), StopVoiceListeningAndFinalizeAsync);", codeBehind);
            Assert.Contains("RunUiAction(nameof(VoicePollTimer_Tick), async () =>", codeBehind);
        }

        [Fact]
        public void CollapsedShellAndIcons_HaveZeroOutlineStrokesAndIntegerPixelAlignedGeometry()
        {
            XDocument doc = RepoTestHelper.LoadXml("IslandOS.UI", "MainWindow.xaml");
            string codeBehind = File.ReadAllText(Path.Combine(RepoTestHelper.GetRepoRoot(), "IslandOS.UI", "MainWindow.xaml.cs"));
            string semanticCueSource = File.ReadAllText(Path.Combine(RepoTestHelper.GetRepoRoot(), "IslandOS.UI", "Controls", "SemanticCueView.cs"));

            // Zero 1px rim stroke on collapsed shell and no dead rim brush helper in code-behind
            XElement rootBorder = RepoTestHelper.RequireByXName(doc, "RootBorder", "Border");
            RepoTestHelper.AssertAttributeEquals(rootBorder, "BorderThickness", "0");
            RepoTestHelper.AssertAttributeEquals(rootBorder, "BorderBrush", "Transparent");
            Assert.DoesNotContain("_obsidianShellRimBrush", codeBehind, StringComparison.Ordinal);
            Assert.DoesNotContain("GetObsidianShellRimBrush", codeBehind, StringComparison.Ordinal);

            // CollapsedExpandButton skips depth styling so ApplyDepthAndNoiseToTree cannot re-add a 1px stroke
            XElement collapsedExpandBtn = RepoTestHelper.RequireByXName(doc, "CollapsedExpandButton", "Button");
            Assert.True(
                collapsedExpandBtn.Attributes().Any(a => a.Name.LocalName == "IslandStyling.SkipDepthStyling" && a.Value == "True"),
                "CollapsedExpandButton must set IslandStyling.SkipDepthStyling=\"True\" to prevent 1px outline strokes.");

            // Explicit layout rounding on RootLayout
            XElement rootLayout = RepoTestHelper.RequireByXName(doc, "RootLayout", "Grid");
            RepoTestHelper.AssertAttributeEquals(rootLayout, "UseLayoutRounding", "True");

            // CollapsedContent and TopNav must not contain fractional DIP geometry/icon/font attributes
            string[] integerGeometryAttrs =
            {
                "Width", "Height", "FontSize", "GlyphSize", "RadiusX", "RadiusY", "CenterX", "CenterY", "Spacing", "CornerRadius"
            };

            foreach (string sectionName in new[] { "CollapsedContent", "TopNav" })
            {
                XElement section = RepoTestHelper.RequireByXName(doc, sectionName);
                foreach (XElement element in section.DescendantsAndSelf())
                {
                    foreach (string attrName in integerGeometryAttrs)
                    {
                        string val = RepoTestHelper.GetAttributeValue(element, attrName);
                        if (string.IsNullOrWhiteSpace(val)) continue;
                        if (double.TryParse(val, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double numeric))
                        {
                            Assert.True(
                                numeric == Math.Truncate(numeric),
                                $"Fractional DIP value {attrName}=\"{val}\" found on <{element.Name.LocalName}> inside {sectionName}.");
                        }
                    }
                }
            }

            // SemanticCueView uses integer DIP meter/font defaults
            Assert.DoesNotContain("new PropertyMetadata(11.5,", semanticCueSource, StringComparison.Ordinal);
            Assert.DoesNotContain("CornerRadius(1.5)", semanticCueSource, StringComparison.Ordinal);
        }

        [Fact]
        public async Task TinyAsrService_StopListeningAsync_PreservesCompletionStatusOverride()
        {
            var bridge = new FakeTinyAsrNativeBridge();
            string tempDir = Path.Combine(Path.GetTempPath(), "IslandOS_TinyAsr_ErrStatus_" + Guid.NewGuid().ToString("N"));
            using var service = new TinyAsrService(
                bridge,
                tickProvider: () => 10_000,
                areModelsDownloaded: () => true,
                modelsDirProvider: () => tempDir);

            string lastPublishedStatus = null;
            service.StatusChanged += snap => lastPublishedStatus = snap.StatusMessage;

            Assert.True((await service.StartListeningAsync(assistantMode: true, autoStopOnSilence: true)).Ok);

            const string micErr = "Mic error: Microphone capture error: device invalidated";
            await service.StopListeningAsync(micErr);

            Assert.Equal(micErr, service.GetSnapshot().StatusMessage);
            Assert.Equal(micErr, lastPublishedStatus);
        }

        [Fact]
        public void MainWindow_WiresVoiceInitializationHotkeyCaptureAndCommandBarPreviewKeyDown()
        {
            XDocument doc = RepoTestHelper.LoadXml("IslandOS.UI", "MainWindow.xaml");
            XElement commandBox = RepoTestHelper.RequireByXName(doc, "VoiceAssistantCommandBox", "TextBox");
            RepoTestHelper.AssertAttributeEquals(commandBox, "PreviewKeyDown", "VoiceAssistantCommandBox_PreviewKeyDown");

            string codeBehind = File.ReadAllText(Path.Combine(RepoTestHelper.GetRepoRoot(), "IslandOS.UI", "MainWindow.xaml.cs"));
            Assert.Contains("EnsureVoiceServiceInitialized()", codeBehind, StringComparison.Ordinal);
            Assert.Contains("FindEditableTextInputAtScreenPoint(", codeBehind, StringComparison.Ordinal);
            Assert.Contains("VoiceAssistantCommandBox_PreviewKeyDown(", codeBehind, StringComparison.Ordinal);
            Assert.Contains("CommandBarEvaluator.Evaluate(trimmed)", codeBehind, StringComparison.Ordinal);
        }
    }
}
