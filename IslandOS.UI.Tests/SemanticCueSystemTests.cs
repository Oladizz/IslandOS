using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Xunit;

namespace IslandOS.UI.Tests
{
    public class SemanticCueSystemTests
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

        private static XElement FindByName(XContainer root, string xName)
        {
            return root.Descendants()
                .FirstOrDefault(e => e.Attribute(XamlNs + "Name")?.Value == xName);
        }

        private static string GetAttr(XElement element, string localName)
        {
            return element.Attributes()
                .FirstOrDefault(a => a.Name.LocalName == localName)?.Value ?? string.Empty;
        }

        [Fact]
        public void SemanticCuePolicy_FormatRamBadgeValue_OmitsRedundantRamWord()
        {
            Assert.Equal("85%", SemanticCuePolicy.FormatRamBadgeValue(85));
            Assert.Equal("0%", SemanticCuePolicy.FormatRamBadgeValue(-5));
            Assert.Equal("100%", SemanticCuePolicy.FormatRamBadgeValue(120));

            var (warnGlyph, warnState) = SemanticCuePolicy.ResolveRamCue(85);
            var (critGlyph, critState) = SemanticCuePolicy.ResolveRamCue(92);
            Assert.NotEqual(warnGlyph, critGlyph);
            Assert.Equal(SemanticCueState.Warning, warnState);
            Assert.Equal(SemanticCueState.Critical, critState);
        }

        [Fact]
        public void SemanticCuePolicy_ResolveRecordingCue_PreservesElapsedTimeWhenPaused()
        {
            var elapsed = TimeSpan.FromSeconds(83);

            var active = SemanticCuePolicy.ResolveRecordingCue(elapsed, isPaused: false);
            Assert.Equal("01:23", active.TimerText);
            Assert.Equal(SemanticCuePolicy.RecordGlyph, active.Glyph);
            Assert.Equal(SemanticCueState.Active, active.State);
            Assert.Contains("01:23", active.AccessibleTimerName);

            var paused = SemanticCuePolicy.ResolveRecordingCue(elapsed, isPaused: true);
            Assert.Equal("01:23", paused.TimerText);
            Assert.DoesNotContain("PAUSED", paused.TimerText, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(SemanticCuePolicy.PauseGlyph, paused.Glyph);
            Assert.Equal(SemanticCueState.Paused, paused.State);
            Assert.Contains("paused", paused.AccessibleTimerName, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("01:23", paused.AccessibleTimerName);
        }

        [Fact]
        public void SemanticCuePolicy_ResolveVoicePillTranscript_CollapsesWhenEmpty()
        {
            Assert.Equal(string.Empty, SemanticCuePolicy.ResolveVoicePillTranscript(null, null));
            Assert.Equal(string.Empty, SemanticCuePolicy.ResolveVoicePillTranscript("   ", ""));
            Assert.Equal("open calendar", SemanticCuePolicy.ResolveVoicePillTranscript("  open calendar ", "prev"));
            Assert.Equal("hello world", SemanticCuePolicy.ResolveVoicePillTranscript("", " hello world "));

            Assert.NotEqual(
                SemanticCuePolicy.ResolveVoiceModeGlyph(assistantMode: true),
                SemanticCuePolicy.ResolveVoiceModeGlyph(assistantMode: false));
        }

        [Fact]
        public void SemanticCuePolicy_ResolveDeviceAlertVisual_SuppressesRedundantWordsAndKeepsEntityData()
        {
            var capsOn = SemanticCuePolicy.ResolveDeviceAlertVisual("Caps Lock", "ON", "\uE751");
            var capsOff = SemanticCuePolicy.ResolveDeviceAlertVisual("Caps Lock", "OFF", "\uE751");
            Assert.Equal(string.Empty, capsOn.ValueText);
            Assert.Equal(string.Empty, capsOff.ValueText);
            Assert.NotEqual(capsOn.Glyph, capsOff.Glyph);
            Assert.Equal(SemanticCueState.Active, capsOn.State);
            Assert.Equal(SemanticCueState.Inactive, capsOff.State);

            var ramCrit = SemanticCuePolicy.ResolveDeviceAlertVisual("RAM Critical", "92% (14.7 GB)", "\uE7BA");
            Assert.Equal("92% (14.7 GB)", ramCrit.ValueText);
            Assert.Equal(SemanticCuePolicy.CriticalGlyph, ramCrit.Glyph);
            Assert.Equal(SemanticCueState.Critical, ramCrit.State);

            var micMuted = SemanticCuePolicy.ResolveDeviceAlertVisual("Microphone", "Muted", "\uF781");
            Assert.Equal(string.Empty, micMuted.ValueText);
            Assert.Equal(SemanticCuePolicy.MicMutedGlyph, micMuted.Glyph);

            var btDevice = SemanticCuePolicy.ResolveDeviceAlertVisual("Bluetooth", "AirPods Pro", "\uE702");
            Assert.Equal("AirPods Pro", btDevice.ValueText);
            Assert.Equal(SemanticCueState.Active, btDevice.State);

            var wifiDisconnected = SemanticCuePolicy.ResolveDeviceAlertVisual("Wi-Fi", "Disconnected", "\uE701");
            Assert.Equal(string.Empty, wifiDisconnected.ValueText);
            Assert.Equal(SemanticCueState.Inactive, wifiDisconnected.State);
        }

        [Fact]
        public void MainWindowXaml_ReplacesAllEightStaticStatusEllipsesAndKeepsSixStructuralEllipses()
        {
            var doc = XDocument.Load(LocateUiFile("MainWindow.xaml"), LoadOptions.SetLineInfo);
            var ellipses = doc.Descendants().Where(e => e.Name.LocalName == "Ellipse").ToList();

            // Exactly 6 structural Ellipses remain:
            // 2 album art backdrop/mask, 1 DeviceAlertIconBg, 1 ClipboardChip backdrop, 2 task checkboxes.
            Assert.Equal(6, ellipses.Count);

            // None of the 8 status indicator names are Ellipse elements anymore.
            foreach (string replacedName in new[]
            {
                "RecPillDot",
                "VoicePillDot",
                "MoreTabsActivityDot",
                "MediaSourceDot",
                "RecordMicTestDot"
            })
            {
                var el = FindByName(doc, replacedName);
                if (el != null)
                {
                    Assert.NotEqual("Ellipse", el.Name.LocalName);
                    Assert.Equal("FontIcon", el.Name.LocalName);
                    Assert.Equal("Raw", GetAttr(el, "AutomationProperties.AccessibilityView"));
                }
            }

            // Verify new semantic status FontIcons exist and are marked decorative (Raw).
            foreach (string iconName in new[] { "RecPillStatusIcon", "VoicePillModeIcon", "MoreTabsActivityDot", "MediaSourceDot", "RecordMicTestDot" })
            {
                var icon = FindByName(doc, iconName);
                Assert.NotNull(icon);
                Assert.Equal("FontIcon", icon.Name.LocalName);
                Assert.Equal("Raw", GetAttr(icon, "AutomationProperties.AccessibilityView"));
            }

            // Idle TimeSlide uses semantic clock FontIcon instead of Ellipse.
            var timeSlide = FindByName(doc, "TimeSlide");
            Assert.NotNull(timeSlide);
            Assert.DoesNotContain(timeSlide.Descendants(), e => e.Name.LocalName == "Ellipse");
            Assert.Contains(timeSlide.Descendants(), e => e.Name.LocalName == "FontIcon" && GetAttr(e, "Glyph") == "\uE823");
        }

        [Fact]
        public void MainWindowXaml_CollapsedPillSurfacesUseSemanticIconsWithoutRedundantWords()
        {
            var doc = XDocument.Load(LocateUiFile("MainWindow.xaml"), LoadOptions.SetLineInfo);

            // 1-3: CollapsedStatusBadgeRail (RAM, Update, Pomodoro) use SemanticCueView without redundant words
            var ramCue = FindByName(doc, "CollapsedRamCue");
            Assert.NotNull(ramCue);
            Assert.Equal("SemanticCueView", ramCue.Name.LocalName);
            Assert.DoesNotContain("RAM", GetAttr(ramCue, "ValueText"), StringComparison.OrdinalIgnoreCase);

            var updateCue = FindByName(doc, "CollapsedUpdateCue");
            Assert.NotNull(updateCue);
            Assert.Equal("SemanticCueView", updateCue.Name.LocalName);
            Assert.Null(FindByName(doc, "CollapsedUpdateText"));

            var pomoCue = FindByName(doc, "CollapsedPomodoroCue");
            Assert.NotNull(pomoCue);
            Assert.Equal("SemanticCueView", pomoCue.Name.LocalName);
            Assert.False(string.IsNullOrWhiteSpace(GetAttr(pomoCue, "Glyph")));

            // 4: CollapsedOsdHud has no OsdHudLabel
            Assert.Null(FindByName(doc, "OsdHudLabel"));

            // 5: CollapsedDeviceAlert has no DeviceAlertTitle and collapses subtitle by default
            Assert.Null(FindByName(doc, "DeviceAlertTitle"));
            var subtitle = FindByName(doc, "DeviceAlertSubtitle");
            Assert.NotNull(subtitle);
            Assert.Equal("Collapsed", GetAttr(subtitle, "Visibility"));

            // 6: CollapsedBattery uses SemanticCueView without BatteryStateLabel
            Assert.Null(FindByName(doc, "BatteryStateLabel"));
            var batteryCue = FindByName(doc, "CollapsedBatteryCue");
            Assert.NotNull(batteryCue);
            Assert.Equal("SemanticCueView", batteryCue.Name.LocalName);

            // 7: CollapsedClipboardChip has no ClipboardChipText and includes checkmark FontIcon
            Assert.Null(FindByName(doc, "ClipboardChipText"));
            var checkIcon = FindByName(doc, "ClipboardChipCheckIcon");
            Assert.NotNull(checkIcon);
            Assert.Equal("FontIcon", checkIcon.Name.LocalName);
            Assert.Equal("Raw", GetAttr(checkIcon, "AutomationProperties.AccessibilityView"));

            // 8: CollapsedRecording uses AccessibleIconToggleButton for NC (&#xE9D2;) and CC (&#xED1E;)
            var ncBtn = FindByName(doc, "RecPillNcBtn");
            Assert.NotNull(ncBtn);
            Assert.Equal("AccessibleIconToggleButton", ncBtn.Name.LocalName);
            Assert.Equal("\uE9D2", GetAttr(ncBtn, "CheckedGlyph"));
            Assert.Null(FindByName(doc, "RecPillNcText"));

            var ccBtn = FindByName(doc, "RecPillCcBtn");
            Assert.NotNull(ccBtn);
            Assert.Equal("AccessibleIconToggleButton", ccBtn.Name.LocalName);
            Assert.Equal("\uED1E", GetAttr(ccBtn, "CheckedGlyph"));
            Assert.Null(FindByName(doc, "RecPillCcText"));

            // 9: CollapsedVoiceListening collapses VoicePillLiveText by default with no "Listening..." text
            var voiceText = FindByName(doc, "VoicePillLiveText");
            Assert.NotNull(voiceText);
            Assert.Equal(string.Empty, GetAttr(voiceText, "Text"));
            Assert.Equal("Collapsed", GetAttr(voiceText, "Visibility"));
        }

        [Fact]
        public void SemanticCueViewControl_ExistsAndHidesDecorativeElementsFromUia()
        {
            string controlCs = File.ReadAllText(LocateUiFile("Controls", "SemanticCueView.cs"));
            Assert.Contains("public sealed partial class SemanticCueView", controlCs, StringComparison.Ordinal);
            Assert.Contains("AccessibilityView.Raw", controlCs, StringComparison.Ordinal);
            Assert.Contains("StateIndicatorProperty", controlCs, StringComparison.Ordinal);
            Assert.Contains("MeterValueProperty", controlCs, StringComparison.Ordinal);
            Assert.Contains("ValueTextProperty", controlCs, StringComparison.Ordinal);
        }

        [Fact]
        public void IslandLayoutMath_CompactBadgeWidthsReduceCollapsedPillWidth()
        {
            Assert.Equal(54, IslandLayoutMath.RamBadgeWidthDip);
            Assert.Equal(22, IslandLayoutMath.UpdateBadgeWidthDip);
            Assert.Equal(64, IslandLayoutMath.PomodoroBadgeWidthDip);

            var badges = new CollapsedStatusBadgesState(
                ShowRamBadge: true,
                ShowDataGuardBadge: false,
                ShowVoicePromptBadge: false,
                ShowUpdateBadge: true,
                ShowPomodoroBadge: true,
                ShowTaskBadge: false);

            Assert.Equal(54 + 22 + 64 + 12, IslandLayoutMath.ComputeBadgeRailWidth(badges));
        }
    }
}
