using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Xunit;

namespace IslandOS.UI.Tests
{
    public class MainWindowAccessibilityTests
    {
        private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";

        private static readonly HashSet<string> InputControlTypes = new(StringComparer.Ordinal)
        {
            "TextBox",
            "ComboBox",
            "Slider",
            "ToggleSwitch"
        };

        private static XDocument LoadUiXaml(string fileName)
        {
            string dir = AppContext.BaseDirectory;
            while (!string.IsNullOrEmpty(dir))
            {
                string candidate = Path.Combine(dir, "IslandOS.UI", fileName);
                if (File.Exists(candidate))
                {
                    return XDocument.Load(candidate, LoadOptions.SetLineInfo);
                }

                dir = Path.GetDirectoryName(dir);
            }

            throw new FileNotFoundException($"Could not locate IslandOS.UI/{fileName} from test base directory.");
        }

        private static XDocument LoadMainWindowXaml() => LoadUiXaml("MainWindow.xaml");

        private static XDocument LoadAppXaml() => LoadUiXaml("App.xaml");

        private static bool HasNonEmptyAttribute(XElement element, string localAttributeName)
        {
            var attr = element.Attributes().FirstOrDefault(a => a.Name.LocalName == localAttributeName);
            return attr != null && !string.IsNullOrWhiteSpace(attr.Value);
        }

        private static bool HasNonEmptyChildProperty(XElement element, string propertyName)
        {
            string expectedChildName = $"{element.Name.LocalName}.{propertyName}";
            var child = element.Elements().FirstOrDefault(e => e.Name.LocalName == expectedChildName);
            return child != null && (!string.IsNullOrWhiteSpace(child.Value) || child.HasElements);
        }

        [Fact]
        public void AllInputControls_HaveAccessibleNameHeaderOrLabeledBy()
        {
            var doc = LoadMainWindowXaml();
            var offendingControls = new List<string>();

            foreach (var element in doc.Descendants())
            {
                if (!InputControlTypes.Contains(element.Name.LocalName))
                {
                    continue;
                }

                bool hasName = HasNonEmptyAttribute(element, "AutomationProperties.Name");
                bool hasHeader = HasNonEmptyAttribute(element, "Header") || HasNonEmptyChildProperty(element, "Header");
                bool hasLabeledBy = HasNonEmptyAttribute(element, "AutomationProperties.LabeledBy");

                if (!hasName && !hasHeader && !hasLabeledBy)
                {
                    string controlName = element.Attribute(XamlNs + "Name")?.Value ?? "<unnamed>";
                    int lineNumber = (element as System.Xml.IXmlLineInfo)?.LineNumber ?? -1;
                    offendingControls.Add($"{element.Name.LocalName} '{controlName}' (line {lineNumber})");
                }
            }

            Assert.True(
                offendingControls.Count == 0,
                "Input controls missing AutomationProperties.Name, Header, or AutomationProperties.LabeledBy: " +
                string.Join(", ", offendingControls));
        }

        [Theory]
        [InlineData("RecordWindowCombo")]
        [InlineData("VoiceTriggerModeCombo")]
        [InlineData("VoiceAssistantCommandBox")]
        public void RecorderAndVoiceInputs_HaveAccessibleNameAndHelpText(string xName)
        {
            var doc = LoadMainWindowXaml();
            var element = doc.Descendants()
                .FirstOrDefault(e => e.Attribute(XamlNs + "Name")?.Value == xName);

            Assert.NotNull(element);
            Assert.True(HasNonEmptyAttribute(element, "AutomationProperties.Name"), $"{xName} must define AutomationProperties.Name");
            Assert.True(HasNonEmptyAttribute(element, "AutomationProperties.HelpText"), $"{xName} must define AutomationProperties.HelpText");
        }

        [Fact]
        public void CollapsedUpdateIndicator_DescribesOpeningSettings()
        {
            var doc = LoadMainWindowXaml();
            var button = doc.Descendants()
                .FirstOrDefault(e => e.Attribute(XamlNs + "Name")?.Value == "CollapsedUpdateIndicator");

            Assert.NotNull(button);

            string accessibleName = button.Attributes()
                .FirstOrDefault(a => a.Name.LocalName == "AutomationProperties.Name")?.Value ?? string.Empty;
            string toolTip = button.Attributes()
                .FirstOrDefault(a => a.Name.LocalName == "ToolTipService.ToolTip")?.Value ?? string.Empty;

            Assert.Contains("Settings", accessibleName, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("restart", accessibleName, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Settings", toolTip, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("restart", toolTip, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void AppXaml_DefinesAccessibleToggleAndSegmentedRadioStyles()
        {
            var doc = LoadAppXaml();
            var styles = doc.Descendants().Where(e => e.Name.LocalName == "Style").ToList();

            var segmentedRadio = styles.FirstOrDefault(s => s.Attribute(XamlNs + "Key")?.Value == "IslandSegmentedRadioStyle");
            Assert.NotNull(segmentedRadio);
            Assert.Equal("RadioButton", segmentedRadio.Attribute("TargetType")?.Value);
            Assert.Contains(segmentedRadio.Descendants(), d => d.Name.LocalName == "VisualState" && d.Attribute(XamlNs + "Name")?.Value == "Checked");
            Assert.Contains(segmentedRadio.Descendants(), d => d.Name.LocalName == "Setter" && d.Attribute("Property")?.Value == "UseSystemFocusVisuals" && d.Attribute("Value")?.Value == "True");

            var toggleChip = styles.FirstOrDefault(s => s.Attribute(XamlNs + "Key")?.Value == "IslandToggleChipStyle");
            Assert.NotNull(toggleChip);
            Assert.Equal("ToggleButton", toggleChip.Attribute("TargetType")?.Value);
            Assert.Contains(toggleChip.Descendants(), d => d.Name.LocalName == "VisualState" && d.Attribute(XamlNs + "Name")?.Value == "Checked");
            Assert.Contains(toggleChip.Descendants(), d => d.Name.LocalName == "Setter" && d.Attribute("Property")?.Value == "UseSystemFocusVisuals" && d.Attribute("Value")?.Value == "True");

            var iconToggle = styles.FirstOrDefault(s => s.Attribute("TargetType")?.Value == "controls:AccessibleIconToggleButton");
            Assert.NotNull(iconToggle);
            Assert.Contains(iconToggle.Descendants(), d => d.Name.LocalName == "VisualState" && d.Attribute(XamlNs + "Name")?.Value == "Checked");
            Assert.Contains(iconToggle.Descendants(), d => d.Name.LocalName == "VisualState" && d.Attribute(XamlNs + "Name")?.Value == "Indeterminate");
        }

        [Theory]
        [InlineData("MediaShuffleBtn")]
        [InlineData("MediaRepeatBtn")]
        [InlineData("TaskTimeToggleBtn")]
        [InlineData("RecPillPauseBtn")]
        [InlineData("RecPillMicBtn")]
        [InlineData("RecPillSysAudioBtn")]
        [InlineData("RecPillCamBtn")]
        public void IconToggles_UseAccessibleIconToggleButton(string xName)
        {
            var doc = LoadMainWindowXaml();
            var element = doc.Descendants().FirstOrDefault(e => e.Attribute(XamlNs + "Name")?.Value == xName);

            Assert.NotNull(element);
            Assert.Equal("AccessibleIconToggleButton", element.Name.LocalName);
            Assert.True(HasNonEmptyAttribute(element, "AccessibleName"), $"{xName} must define AccessibleName");

            if (xName == "MediaRepeatBtn")
            {
                Assert.Equal("True", element.Attribute("IsThreeState")?.Value);
            }

            if (xName.StartsWith("RecPill", StringComparison.Ordinal))
            {
                Assert.Equal("26", element.Attribute("Width")?.Value);
                Assert.Equal("26", element.Attribute("Height")?.Value);
            }
        }

        [Fact]
        public void ClipboardPinAndMaskControls_UseAccessibleIconToggleButton()
        {
            var doc = LoadMainWindowXaml();
            var maskToggle = doc.Descendants().FirstOrDefault(e => e.Attribute("Click")?.Value == "ToggleMaskClipboard_Click");
            var pinToggle = doc.Descendants().FirstOrDefault(e => e.Attribute("Click")?.Value == "TogglePinClipboard_Click");

            Assert.NotNull(maskToggle);
            Assert.NotNull(pinToggle);
            Assert.Equal("AccessibleIconToggleButton", maskToggle.Name.LocalName);
            Assert.Equal("AccessibleIconToggleButton", pinToggle.Name.LocalName);
            Assert.True(HasNonEmptyAttribute(maskToggle, "CheckedGlyph"));
            Assert.True(HasNonEmptyAttribute(maskToggle, "UncheckedGlyph"));
            Assert.True(HasNonEmptyAttribute(pinToggle, "CheckedGlyph"));
            Assert.True(HasNonEmptyAttribute(pinToggle, "UncheckedGlyph"));
        }

        [Theory]
        [InlineData("RecPillNcBtn")]
        [InlineData("RecPillCcBtn")]
        [InlineData("RecordOptMicBtn")]
        [InlineData("RecordOptNcBtn")]
        [InlineData("RecordOptCcBtn")]
        [InlineData("RecordOptSysAudioBtn")]
        [InlineData("RecordOptCamBtn")]
        [InlineData("VoiceNoiseCancelBtn")]
        public void LabeledToggleChips_UseToggleButtonWithIslandToggleChipStyle(string xName)
        {
            var doc = LoadMainWindowXaml();
            var element = doc.Descendants().FirstOrDefault(e => e.Attribute(XamlNs + "Name")?.Value == xName);

            Assert.NotNull(element);
            Assert.Equal("ToggleButton", element.Name.LocalName);
            Assert.Equal("{StaticResource IslandToggleChipStyle}", element.Attribute("Style")?.Value);
            Assert.True(HasNonEmptyAttribute(element, "AutomationProperties.Name"), $"{xName} must define AutomationProperties.Name");
        }

        [Theory]
        [InlineData("CalendarViewMode", new[] { "CalendarListViewBtn", "CalendarGridViewBtn" })]
        [InlineData("RamThresholdGroup", new[] { "RamThresh75Btn", "RamThresh80Btn", "RamThresh85Btn", "RamThresh90Btn" })]
        [InlineData("DataGuardSubViewGroup", new[] { "DataGuardAppsViewBtn", "DataGuardUsageViewBtn" })]
        [InlineData("CollapsedShellStyleGroup", new[] { "ShellStylePillBtn", "ShellStyleLineBtn" })]
        public void SegmentedSelectors_UseGroupedRadioButtonsWithIslandSegmentedRadioStyle(string expectedGroupName, string[] controlNames)
        {
            var doc = LoadMainWindowXaml();

            foreach (string xName in controlNames)
            {
                var element = doc.Descendants().FirstOrDefault(e => e.Attribute(XamlNs + "Name")?.Value == xName);
                Assert.NotNull(element);
                Assert.Equal("RadioButton", element.Name.LocalName);
                Assert.Equal(expectedGroupName, element.Attribute("GroupName")?.Value);
                Assert.Equal("{StaticResource IslandSegmentedRadioStyle}", element.Attribute("Style")?.Value);
            }
        }

        [Fact]
        public void DataGuardStatus_IncludesDecorativeErrorIcon()
        {
            var doc = LoadMainWindowXaml();
            var errorIcon = doc.Descendants().FirstOrDefault(e => e.Attribute(XamlNs + "Name")?.Value == "DataGuardErrorIcon");

            Assert.NotNull(errorIcon);
            Assert.Equal("FontIcon", errorIcon.Name.LocalName);
            Assert.Equal("Raw", errorIcon.Attributes().FirstOrDefault(a => a.Name.LocalName == "AutomationProperties.AccessibilityView")?.Value);
        }
    }
}
