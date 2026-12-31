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

        private static XDocument LoadMainWindowXaml()
        {
            string dir = AppContext.BaseDirectory;
            while (!string.IsNullOrEmpty(dir))
            {
                string candidate = Path.Combine(dir, "IslandOS.UI", "MainWindow.xaml");
                if (File.Exists(candidate))
                {
                    return XDocument.Load(candidate, LoadOptions.SetLineInfo);
                }

                dir = Path.GetDirectoryName(dir);
            }

            throw new FileNotFoundException("Could not locate IslandOS.UI/MainWindow.xaml from test base directory.");
        }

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
    }
}
