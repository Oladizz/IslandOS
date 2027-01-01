using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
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

        private static readonly HashSet<string> ValidHeadingLevels = new(StringComparer.Ordinal)
        {
            "Level1",
            "Level2",
            "Level3",
            "Level4",
            "Level5",
            "Level6",
            "Level7",
            "Level8",
            "Level9"
        };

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

        private static XDocument LoadMainWindowXaml()
        {
            return XDocument.Load(LocateUiFile("MainWindow.xaml"), LoadOptions.SetLineInfo);
        }

        private static XDocument LoadAppXaml()
        {
            return XDocument.Load(LocateUiFile("App.xaml"), LoadOptions.SetLineInfo);
        }

        private static XDocument LoadSettingsToggleCardXaml()
        {
            return XDocument.Load(LocateUiFile("Controls", "SettingsToggleCard.xaml"), LoadOptions.SetLineInfo);
        }

        private static string GetAttributeValue(XElement element, string localAttributeName)
        {
            return element.Attributes()
                .FirstOrDefault(a => a.Name.LocalName == localAttributeName)?.Value ?? string.Empty;
        }

        private static XElement FindByName(XContainer root, string xName)
        {
            return root.Descendants()
                .FirstOrDefault(e => e.Attribute(XamlNs + "Name")?.Value == xName);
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
        [InlineData("CollapsedShellStyleGroup", new[] { "ShellStylePillBtn", "ShellStyleNotchBtn", "ShellStyleLineBtn" })]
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

        [Fact]
        public void TopNavAndContentArea_DefineNavigationAndMainLandmarks()
        {
            var doc = LoadMainWindowXaml();

            var topNav = FindByName(doc, "TopNav");
            Assert.NotNull(topNav);
            Assert.Equal("Navigation", GetAttributeValue(topNav, "AutomationProperties.LandmarkType"));
            Assert.True(
                HasNonEmptyAttribute(topNav, "AutomationProperties.Name"),
                "TopNav must define a descriptive AutomationProperties.Name.");

            var contentArea = FindByName(doc, "ContentArea");
            Assert.NotNull(contentArea);
            Assert.Equal("Main", GetAttributeValue(contentArea, "AutomationProperties.LandmarkType"));
        }

        [Theory]
        [InlineData("ClipboardSearchContainer", "ClipboardSearchBox")]
        [InlineData("DataGuardSearchContainer", "DataGuardSearchBox")]
        public void SearchContainers_DefineSearchLandmarks(string containerName, string searchBoxName)
        {
            var doc = LoadMainWindowXaml();

            var container = FindByName(doc, containerName);
            Assert.NotNull(container);
            Assert.Equal("Search", GetAttributeValue(container, "AutomationProperties.LandmarkType"));
            Assert.True(
                HasNonEmptyAttribute(container, "AutomationProperties.Name"),
                $"{containerName} must define a descriptive AutomationProperties.Name.");
            Assert.NotNull(FindByName(container, searchBoxName));
        }

        [Fact]
        public void CollapsedRecording_DefinesCustomLandmarkWithLocalizedTypeAndName()
        {
            var doc = LoadMainWindowXaml();

            var collapsedRecording = FindByName(doc, "CollapsedRecording");
            Assert.NotNull(collapsedRecording);
            Assert.Equal("Custom", GetAttributeValue(collapsedRecording, "AutomationProperties.LandmarkType"));
            Assert.True(
                HasNonEmptyAttribute(collapsedRecording, "AutomationProperties.LocalizedLandmarkType"),
                "CollapsedRecording must define AutomationProperties.LocalizedLandmarkType for Custom landmark semantics.");
            Assert.True(
                HasNonEmptyAttribute(collapsedRecording, "AutomationProperties.Name"),
                "CollapsedRecording must define AutomationProperties.Name.");
        }

        [Fact]
        public void AllDashboardPanels_DefineCustomLandmarkWithLocalizedTypeAndName()
        {
            var doc = LoadMainWindowXaml();
            var contentArea = FindByName(doc, "ContentArea");
            Assert.NotNull(contentArea);

            var expectedPanels = new[]
            {
                "MediaPanel",
                "CalendarPanel",
                "TasksPanel",
                "ClipboardPanel",
                "ShelfPanel",
                "PomodoroPanel",
                "SystemPanel",
                "DataGuardPanel",
                "RecordPanel",
                "VoicePanel",
                "SettingsPanel"
            };

            var childPanels = contentArea.Elements().ToList();
            Assert.NotEmpty(childPanels);

            var discoveredNames = new HashSet<string>(StringComparer.Ordinal);
            var offendingPanels = new List<string>();

            foreach (var panel in childPanels)
            {
                string panelName = panel.Attribute(XamlNs + "Name")?.Value ?? "<unnamed>";
                discoveredNames.Add(panelName);

                string landmarkType = GetAttributeValue(panel, "AutomationProperties.LandmarkType");
                bool hasLocalized = HasNonEmptyAttribute(panel, "AutomationProperties.LocalizedLandmarkType");
                bool hasName = HasNonEmptyAttribute(panel, "AutomationProperties.Name");

                if (!string.Equals(landmarkType, "Custom", StringComparison.Ordinal) || !hasLocalized || !hasName)
                {
                    offendingPanels.Add(
                        $"{panelName} (LandmarkType='{landmarkType}', HasLocalized={hasLocalized}, HasName={hasName})");
                }
            }

            foreach (string expected in expectedPanels)
            {
                Assert.Contains(expected, discoveredNames);
            }

            Assert.True(
                offendingPanels.Count == 0,
                "Dashboard panels missing Custom landmark semantics (LandmarkType, LocalizedLandmarkType, or Name): " +
                string.Join(", ", offendingPanels));
        }

        [Fact]
        public void PrimaryAndSubsectionHeadings_DefineValidHeadingHierarchy()
        {
            var doc = LoadMainWindowXaml();

            // Named Level2 module headings
            foreach (string headingName in new[]
            {
                "MediaTitleText",
                "CalendarDateText",
                "ClipboardHeaderTitle",
                "ShelfStatusText",
                "TimerStatus"
            })
            {
                var heading = FindByName(doc, headingName);
                Assert.NotNull(heading);
                Assert.Equal("Level2", GetAttributeValue(heading, "AutomationProperties.HeadingLevel"));
            }

            // Text-identified Level2 module headings within their panels
            var expectedTextLevel2 = new (string PanelName, string Text)[]
            {
                ("DataGuardPanel", "Data Guard"),
                ("RecordPanel", "Screen Recorder"),
                ("VoicePanel", "Lola"),
                ("SettingsPanel", "Settings")
            };

            foreach (var (panelName, headingText) in expectedTextLevel2)
            {
                var panel = FindByName(doc, panelName);
                Assert.NotNull(panel);
                var heading = panel.Descendants()
                    .FirstOrDefault(e => e.Name.LocalName == "TextBlock" &&
                                         string.Equals(GetAttributeValue(e, "Text"), headingText, StringComparison.Ordinal));
                Assert.NotNull(heading);
                Assert.Equal("Level2", GetAttributeValue(heading, "AutomationProperties.HeadingLevel"));
            }

            // Named Level3 subsection headings
            foreach (string subHeadingName in new[] { "SingleMonthText", "SysAudioDeviceText" })
            {
                var subHeading = FindByName(doc, subHeadingName);
                Assert.NotNull(subHeading);
                Assert.Equal("Level3", GetAttributeValue(subHeading, "AutomationProperties.HeadingLevel"));
            }

            // Text-identified Level3 subsection headings within their panels
            var expectedTextLevel3 = new (string PanelName, string Text)[]
            {
                ("MediaPanel", "Recent"),
                ("SystemPanel", "CPU"),
                ("SystemPanel", "RAM"),
                ("SystemPanel", "Network"),
                ("RecordPanel", "Last Recording"),
                ("SettingsPanel", "Collapsed Style")
            };

            foreach (var (panelName, headingText) in expectedTextLevel3)
            {
                var panel = FindByName(doc, panelName);
                Assert.NotNull(panel);
                var heading = panel.Descendants()
                    .FirstOrDefault(e => e.Name.LocalName == "TextBlock" &&
                                         string.Equals(GetAttributeValue(e, "Text"), headingText, StringComparison.Ordinal));
                Assert.NotNull(heading);
                Assert.Equal("Level3", GetAttributeValue(heading, "AutomationProperties.HeadingLevel"));
            }

            // Verify every HeadingLevel in MainWindow.xaml is valid and no panel skips levels
            var allHeadingElements = doc.Descendants()
                .Where(e => HasNonEmptyAttribute(e, "AutomationProperties.HeadingLevel"))
                .ToList();
            Assert.NotEmpty(allHeadingElements);

            foreach (var el in allHeadingElements)
            {
                string level = GetAttributeValue(el, "AutomationProperties.HeadingLevel");
                Assert.Contains(level, ValidHeadingLevels);
            }

            var contentArea = FindByName(doc, "ContentArea");
            Assert.NotNull(contentArea);
            foreach (var panel in contentArea.Elements())
            {
                var levels = panel.Descendants()
                    .Select(e => GetAttributeValue(e, "AutomationProperties.HeadingLevel"))
                    .Where(v => !string.IsNullOrEmpty(v))
                    .Select(v => int.Parse(v.Substring("Level".Length)))
                    .Distinct()
                    .OrderBy(n => n)
                    .ToList();

                for (int i = 1; i < levels.Count; i++)
                {
                    Assert.True(
                        levels[i] - levels[i - 1] <= 1,
                        $"Panel '{panel.Attribute(XamlNs + "Name")?.Value}' skips heading levels: {string.Join(" -> ", levels)}");
                }
            }
        }

        [Fact]
        public void SettingsToggleCard_ExposesHeadingLevelDefaultingToLevel3()
        {
            var cardDoc = LoadSettingsToggleCardXaml();
            var titleTextBlock = FindByName(cardDoc, "TitleTextBlock");
            Assert.NotNull(titleTextBlock);

            string headingBinding = GetAttributeValue(titleTextBlock, "AutomationProperties.HeadingLevel");
            Assert.Contains("HeadingLevel", headingBinding, StringComparison.Ordinal);

            string cardCs = File.ReadAllText(LocateUiFile("Controls", "SettingsToggleCard.xaml.cs"));
            Assert.Contains("HeadingLevelProperty", cardCs, StringComparison.Ordinal);
            Assert.Contains("typeof(AutomationHeadingLevel)", cardCs, StringComparison.Ordinal);
            Assert.Contains("AutomationHeadingLevel.Level3", cardCs, StringComparison.Ordinal);

            var mainDoc = LoadMainWindowXaml();
            var settingsPanel = FindByName(mainDoc, "SettingsPanel");
            Assert.NotNull(settingsPanel);

            var toggleCards = settingsPanel.Descendants()
                .Where(e => e.Name.LocalName == "SettingsToggleCard")
                .ToList();
            Assert.True(toggleCards.Count >= 9, $"Expected at least 9 SettingsToggleCard instances, found {toggleCards.Count}.");
            Assert.Contains(toggleCards, c => c.Attribute(XamlNs + "Name")?.Value == "AutoUpdateToggle");

            foreach (var card in toggleCards)
            {
                string explicitLevel = GetAttributeValue(card, "HeadingLevel");
                Assert.NotEqual("None", explicitLevel);
            }
        }

        [Fact]
        public void AutomationHelper_DefinesSetHeadingAndSetLandmarkHelpers()
        {
            string helperCs = File.ReadAllText(LocateUiFile("Accessibility", "AutomationHelper.cs"));
            Assert.Contains("public static void SetHeading(", helperCs, StringComparison.Ordinal);
            Assert.Contains("AutomationProperties.SetHeadingLevel(", helperCs, StringComparison.Ordinal);
            Assert.Contains("public static void SetLandmark(", helperCs, StringComparison.Ordinal);
            Assert.Contains("AutomationProperties.SetLandmarkType(", helperCs, StringComparison.Ordinal);
            Assert.Contains("AutomationProperties.SetLocalizedLandmarkType(", helperCs, StringComparison.Ordinal);
        }

        [Fact]
        public void MainWindowCodeBehind_HidesAllDynamicDecorativeIconsAndImages()
        {
            string[] lines = File.ReadAllLines(LocateUiFile("MainWindow.xaml.cs"));
            var instantiationRegex = new Regex(@"\bnew\s+(FontIcon|Image)\b", RegexOptions.Compiled);
            var localVarRegex = new Regex(@"\b(?:var|FontIcon|Image)\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*=\s*new\s+(?:FontIcon|Image)\b", RegexOptions.Compiled);

            var offendingLines = new List<string>();
            int totalInstantiations = 0;

            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                int commentIdx = line.IndexOf("//", StringComparison.Ordinal);
                string codeOnly = commentIdx >= 0 ? line.Substring(0, commentIdx) : line;

                if (!instantiationRegex.IsMatch(codeOnly))
                {
                    continue;
                }

                totalInstantiations++;
                var varMatch = localVarRegex.Match(codeOnly);
                if (!varMatch.Success)
                {
                    offendingLines.Add($"Line {i + 1}: uncaptured dynamic icon/image instantiation ('{codeOnly.Trim()}') must be passed to AutomationHelper.SetDecorative");
                    continue;
                }

                string varName = varMatch.Groups["name"].Value;
                string expectedCall = $"AutomationHelper.SetDecorative({varName})";
                int windowEnd = Math.Min(lines.Length - 1, i + 20);
                bool hasSetDecorative = false;

                for (int j = i; j <= windowEnd; j++)
                {
                    if (lines[j].Contains(expectedCall, StringComparison.Ordinal))
                    {
                        hasSetDecorative = true;
                        break;
                    }
                }

                if (!hasSetDecorative)
                {
                    offendingLines.Add($"Line {i + 1}: '{varName}' is missing '{expectedCall}'");
                }
            }

            Assert.True(totalInstantiations >= 4, $"Expected at least 4 dynamic FontIcon/Image instantiations in MainWindow.xaml.cs, found {totalInstantiations}.");
            Assert.True(
                offendingLines.Count == 0,
                "Dynamic FontIcon/Image elements in MainWindow.xaml.cs missing AutomationHelper.SetDecorative: " +
                string.Join("; ", offendingLines));
        }

        [Fact]
        public void AppXaml_SetsDarkTheme_GlobalFocusThemeDictionaries_AndImplicitFocusStyles()
        {
            var doc = LoadAppXaml();
            Assert.Equal("Dark", doc.Root?.Attribute("RequestedTheme")?.Value);

            var themeDicts = doc.Descendants()
                .Where(e => e.Name.LocalName == "ResourceDictionary" && e.Attribute(XamlNs + "Key") != null)
                .ToDictionary(e => e.Attribute(XamlNs + "Key")!.Value, e => e, StringComparer.Ordinal);

            foreach (string themeKey in new[] { "Default", "Dark" })
            {
                Assert.True(themeDicts.ContainsKey(themeKey), $"App.xaml must define '{themeKey}' ThemeDictionary.");
                var brushes = themeDicts[themeKey].Elements()
                    .Where(e => e.Name.LocalName == "SolidColorBrush")
                    .ToDictionary(e => e.Attribute(XamlNs + "Key")?.Value ?? string.Empty, e => e.Attribute("Color")?.Value ?? string.Empty);

                Assert.Equal("#FFFFFFFF", brushes.GetValueOrDefault("SystemControlFocusVisualPrimaryBrush"));
                Assert.Equal("#FF000000", brushes.GetValueOrDefault("SystemControlFocusVisualSecondaryBrush"));
            }

            Assert.True(themeDicts.ContainsKey("HighContrast"), "App.xaml must define 'HighContrast' ThemeDictionary to preserve Forced Colors.");
            var hcBrushes = themeDicts["HighContrast"].Elements()
                .Where(e => e.Name.LocalName == "SolidColorBrush")
                .ToDictionary(e => e.Attribute(XamlNs + "Key")?.Value ?? string.Empty, e => e.Attribute("Color")?.Value ?? string.Empty);
            Assert.Contains("SystemColorWindowTextColor", hcBrushes.GetValueOrDefault("SystemControlFocusVisualPrimaryBrush") ?? string.Empty, StringComparison.Ordinal);
            Assert.Contains("SystemColorWindowColor", hcBrushes.GetValueOrDefault("SystemControlFocusVisualSecondaryBrush") ?? string.Empty, StringComparison.Ordinal);

            var implicitStyles = doc.Descendants()
                .Where(e => e.Name.LocalName == "Style" && e.Attribute(XamlNs + "Key") == null)
                .ToDictionary(e => e.Attribute("TargetType")?.Value ?? string.Empty, e => e, StringComparer.Ordinal);

            foreach (string targetType in new[] { "Button", "CheckBox", "ComboBox", "TextBox", "ToggleSwitch", "controls:AccessibleIconButton" })
            {
                Assert.True(implicitStyles.ContainsKey(targetType), $"App.xaml must define an implicit Style for '{targetType}'.");
                var setters = implicitStyles[targetType].Elements()
                    .Where(e => e.Name.LocalName == "Setter")
                    .ToDictionary(e => e.Attribute("Property")?.Value ?? string.Empty, e => e.Attribute("Value")?.Value ?? string.Empty);

                Assert.Equal("True", setters.GetValueOrDefault("UseSystemFocusVisuals"));
                Assert.Equal("{ThemeResource SystemControlFocusVisualPrimaryBrush}", setters.GetValueOrDefault("FocusVisualPrimaryBrush"));
                Assert.Equal("{ThemeResource SystemControlFocusVisualSecondaryBrush}", setters.GetValueOrDefault("FocusVisualSecondaryBrush"));
            }
        }

        [Fact]
        public void SettingsToggleCard_CardToggleSwitch_DefinesHighContrastFocusVisuals()
        {
            var cardDoc = LoadSettingsToggleCardXaml();
            var toggle = FindByName(cardDoc, "CardToggleSwitch");
            Assert.NotNull(toggle);

            Assert.Equal("True", GetAttributeValue(toggle, "UseSystemFocusVisuals"));
            Assert.Equal("{ThemeResource SystemControlFocusVisualPrimaryBrush}", GetAttributeValue(toggle, "FocusVisualPrimaryBrush"));
            Assert.Equal("{ThemeResource SystemControlFocusVisualSecondaryBrush}", GetAttributeValue(toggle, "FocusVisualSecondaryBrush"));
        }

        [Fact]
        public void DragUnlockBadge_DocumentsCtrlArrow_AndDisabledFocusControlsAllowFocusWhenDisabled()
        {
            var mainDoc = LoadMainWindowXaml();

            var badge = FindByName(mainDoc, "DragUnlockBadge");
            Assert.NotNull(badge);
            Assert.Contains("Ctrl+Arrow", GetAttributeValue(badge, "AutomationProperties.Name"), StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Ctrl+Arrow", GetAttributeValue(badge, "ToolTipService.ToolTip"), StringComparison.OrdinalIgnoreCase);

            var testNcBtn = FindByName(mainDoc, "RecordTestNcBtn");
            Assert.NotNull(testNcBtn);
            Assert.Equal("True", GetAttributeValue(testNcBtn, "AllowFocusWhenDisabled"));

            var dataGuardToggle = FindByName(mainDoc, "DataGuardMasterToggle");
            Assert.NotNull(dataGuardToggle);
            Assert.Equal("True", GetAttributeValue(dataGuardToggle, "AllowFocusWhenDisabled"));
        }

        [Fact]
        public void CameraOverlayWindow_UsesNonActivatingShowAndNoActivateStyles()
        {
            string cameraCs = File.ReadAllText(LocateUiFile("CameraOverlayWindow.cs"));
            Assert.Contains("WS_EX_NOACTIVATE", cameraCs, StringComparison.Ordinal);
            Assert.Contains("MA_NOACTIVATE", cameraCs, StringComparison.Ordinal);
            Assert.Contains("_appWindow.Show(false)", cameraCs, StringComparison.Ordinal);
            Assert.DoesNotContain("_window.Activate()", cameraCs, StringComparison.Ordinal);
        }

        [Fact]
        public void AllProgressControls_HaveAccessibleNameLabeledByOrRawView()
        {
            var doc = LoadMainWindowXaml();
            var progressTypes = new HashSet<string>(StringComparer.Ordinal) { "ProgressBar", "ProgressRing" };
            var progressControls = doc.Descendants()
                .Where(e => progressTypes.Contains(e.Name.LocalName))
                .ToList();

            Assert.NotEmpty(progressControls);

            var offendingControls = new List<string>();
            foreach (var element in progressControls)
            {
                bool hasName = HasNonEmptyAttribute(element, "AutomationProperties.Name");
                bool hasLabeledBy = HasNonEmptyAttribute(element, "AutomationProperties.LabeledBy");
                bool isRaw = string.Equals(
                    GetAttributeValue(element, "AutomationProperties.AccessibilityView"),
                    "Raw",
                    StringComparison.Ordinal);

                if (!hasName && !hasLabeledBy && !isRaw)
                {
                    string controlName = element.Attribute(XamlNs + "Name")?.Value ?? "<unnamed>";
                    int lineNumber = (element as System.Xml.IXmlLineInfo)?.LineNumber ?? -1;
                    offendingControls.Add($"{element.Name.LocalName} '{controlName}' (line {lineNumber})");
                }
            }

            Assert.True(
                offendingControls.Count == 0,
                "ProgressBar/ProgressRing elements missing AutomationProperties.Name, AutomationProperties.LabeledBy, or AccessibilityView='Raw': " +
                string.Join(", ", offendingControls));
        }

        [Theory]
        [InlineData("MediaProgressBar")]
        [InlineData("FocusProgressRing")]
        [InlineData("SysCpuBar")]
        [InlineData("SysRamBar")]
        public void MonitoringAndMediaProgressControls_ExposeExplicitUiaName(string xName)
        {
            var doc = LoadMainWindowXaml();
            var element = FindByName(doc, xName);

            Assert.NotNull(element);
            Assert.True(HasNonEmptyAttribute(element, "AutomationProperties.Name"), $"{xName} must define AutomationProperties.Name.");
            Assert.NotEqual("Raw", GetAttributeValue(element, "AutomationProperties.AccessibilityView"));
        }

        [Fact]
        public void SysRamCard_DefinesSeverityBadge_AndAutomationHelperDefinesSetProgressAccessibility()
        {
            var doc = LoadMainWindowXaml();
            var ramCard = FindByName(doc, "SysRamCard");
            Assert.NotNull(ramCard);

            var badge = FindByName(ramCard, "SysRamSeverityBadge");
            var badgeText = FindByName(ramCard, "SysRamSeverityBadgeText");
            Assert.NotNull(badge);
            Assert.NotNull(badgeText);

            string helperCs = File.ReadAllText(LocateUiFile("Accessibility", "AutomationHelper.cs"));
            Assert.Contains("public static void SetProgressAccessibility(", helperCs, StringComparison.Ordinal);

            string mainCs = File.ReadAllText(LocateUiFile("MainWindow.xaml.cs"));
            Assert.Contains("RamSeverityPresentation.Resolve(", mainCs, StringComparison.Ordinal);
            Assert.Contains("AutomationHelper.SetProgressAccessibility(", mainCs, StringComparison.Ordinal);
            Assert.Contains("Break timer progress", mainCs, StringComparison.Ordinal);
            Assert.Contains("Focus timer progress", mainCs, StringComparison.Ordinal);
        }
    }
}
