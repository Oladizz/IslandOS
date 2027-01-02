using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace IslandOS.UI.Tests
{
    public class NonTextContrastTests
    {
        private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";
        private static readonly Regex StaticResourceRegex = new(@"^\{StaticResource\s+([^\}]+)\}$", RegexOptions.Compiled);

        private static readonly ContrastColor[] DarkSurfaces =
        {
            IslandContrastTokens.ShellBackground,
            IslandContrastTokens.MetricCardLegacyBackground,
            IslandContrastTokens.InputBackground,
            IslandContrastTokens.PomodoroCardLegacyBackground,
            IslandContrastTokens.CardBackground,
            IslandContrastTokens.SecondaryButtonBackground,
            IslandContrastTokens.DefaultButtonBackground,
            IslandContrastTokens.RecordingPillButtonBackground,
            IslandContrastTokens.ActiveButtonBackground
        };

        private static string FindRepoRoot()
        {
            string dir = AppContext.BaseDirectory;
            while (!string.IsNullOrEmpty(dir))
            {
                if (File.Exists(Path.Combine(dir, "IslandOS.UI", "MainWindow.xaml")))
                {
                    return dir;
                }
                dir = Path.GetDirectoryName(dir);
            }

            throw new FileNotFoundException("Could not locate repository root containing IslandOS.UI/MainWindow.xaml.");
        }

        private static XDocument LoadUiXaml(params string[] relativePath)
        {
            string fullPath = Path.Combine(new[] { FindRepoRoot(), "IslandOS.UI" }.Concat(relativePath).ToArray());
            return XDocument.Load(fullPath, LoadOptions.SetLineInfo);
        }

        private static Dictionary<string, ContrastColor> LoadBrushTokens()
        {
            var doc = LoadUiXaml("HighContrastDarkTokens.xaml");
            var result = new Dictionary<string, ContrastColor>(StringComparer.Ordinal);
            foreach (var el in doc.Descendants())
            {
                if (el.Name.LocalName == "SolidColorBrush")
                {
                    string key = el.Attribute(XamlNs + "Key")?.Value;
                    string colorHex = el.Attribute("Color")?.Value;
                    if (!string.IsNullOrWhiteSpace(key) && !string.IsNullOrWhiteSpace(colorHex))
                    {
                        result[key] = ParseHexColor(colorHex);
                    }
                }
            }
            return result;
        }

        private static ContrastColor ParseHexColor(string hex)
        {
            string clean = hex.Trim().TrimStart('#');
            if (clean.Length == 6)
            {
                return new ContrastColor(
                    255,
                    byte.Parse(clean.Substring(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                    byte.Parse(clean.Substring(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                    byte.Parse(clean.Substring(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
            }
            if (clean.Length == 8)
            {
                return new ContrastColor(
                    byte.Parse(clean.Substring(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                    byte.Parse(clean.Substring(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                    byte.Parse(clean.Substring(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                    byte.Parse(clean.Substring(6, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
            }

            throw new FormatException($"Unsupported hex color format: '{hex}'");
        }

        private static bool TryResolveBrushColor(
            string attributeValue,
            IReadOnlyDictionary<string, ContrastColor> tokens,
            out ContrastColor color)
        {
            color = default;
            if (string.IsNullOrWhiteSpace(attributeValue) ||
                string.Equals(attributeValue, "Transparent", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var match = StaticResourceRegex.Match(attributeValue.Trim());
            if (match.Success)
            {
                if (tokens.TryGetValue(match.Groups[1].Value.Trim(), out color))
                {
                    return color.A > 0;
                }
                return false;
            }

            if (attributeValue.StartsWith("#", StringComparison.Ordinal))
            {
                color = ParseHexColor(attributeValue);
                return color.A > 0;
            }

            return false;
        }

        [Fact]
        public void AppXaml_MergesHighContrastDarkTokensDictionary()
        {
            var appDoc = LoadUiXaml("App.xaml");
            var mergedSources = appDoc.Descendants()
                .Where(e => e.Name.LocalName == "ResourceDictionary")
                .Select(e => e.Attribute("Source")?.Value)
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .ToList();

            Assert.Contains("HighContrastDarkTokens.xaml", mergedSources);
        }

        [Fact]
        public void AllSharedBoundaryTokens_MeetWcagNonTextContrastMinimum()
        {
            var tokens = LoadBrushTokens();
            string[] boundaryKeys =
            {
                "IslandFocusPrimaryBrush",
                "IslandInputBorderFocusedBrush",
                "TextControlBorderBrushFocused",
                "IslandTrackBackgroundBrush",
                "IslandPomodoroSessionRingBrush",
                "IslandAccentEmeraldBorderBrush",
                "IslandAccentTealBorderBrush",
                "IslandAccentCyanBorderBrush",
                "IslandAccentSkyBorderBrush",
                "IslandAccentAmberBorderBrush",
                "IslandAccentRedBorderBrush",
                "IslandAccentPinkBorderBrush"
            };

            foreach (string key in boundaryKeys)
            {
                Assert.True(tokens.ContainsKey(key), $"Missing shared token '{key}' in HighContrastDarkTokens.xaml.");
                ContrastColor fg = tokens[key];
                foreach (var surface in DarkSurfaces)
                {
                    double ratio = IslandContrastTokens.ComputeContrastRatio(fg, surface);
                    Assert.True(
                        ratio >= 3.0,
                        $"Token '{key}' ({fg}) achieved {ratio:F2}:1 against {surface}, below WCAG 2.2 SC 1.4.11 minimum 3.0:1.");
                }
            }
        }

        [Fact]
        public void NeutralSurfaceAndControlBorders_AreBorderlessTransparent()
        {
            var tokens = LoadBrushTokens();
            string[] transparentKeys =
            {
                "IslandInputBorderBrush",
                "IslandInputBorderPointerOverBrush",
                "TextControlBorderBrush",
                "TextControlBorderBrushPointerOver",
                "IslandControlBorderBrush",
                "IslandControlBorderActiveBrush",
                "IslandCardBorderBrush",
                "IslandUnselectedTabBorderBrush"
            };

            foreach (string key in transparentKeys)
            {
                Assert.True(tokens.ContainsKey(key), $"Missing token '{key}' in HighContrastDarkTokens.xaml.");
                Assert.Equal(0, tokens[key].A);
            }

            var settingsDoc = LoadUiXaml("Controls", "SettingsToggleCard.xaml");
            var cardBorder = settingsDoc.Descendants().First(e => e.Attribute(XamlNs + "Name")?.Value == "CardBorder");
            Assert.Equal("0", cardBorder.Attribute("BorderThickness")?.Value);

            var appDoc = LoadUiXaml("App.xaml");
            string appRaw = File.ReadAllText(Path.Combine(FindRepoRoot(), "IslandOS.UI", "App.xaml"));
            Assert.DoesNotContain("#CCFFFFFF", appRaw, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("#D0FFFFFF", appRaw, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("#E6FFFFFF", appRaw, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ActiveIndicatorBar", appRaw, StringComparison.Ordinal);
            Assert.DoesNotContain("SelectedIndicatorBar", appRaw, StringComparison.Ordinal);

            foreach (string styleKey in new[] { "IslandToggleChipStyle", "IslandSegmentedRadioStyle" })
            {
                var style = appDoc.Descendants().First(e => e.Name.LocalName == "Style" && e.Attribute(XamlNs + "Key")?.Value == styleKey);
                var setters = style.Elements()
                    .Where(e => e.Name.LocalName == "Setter")
                    .ToDictionary(e => e.Attribute("Property")?.Value ?? string.Empty, e => e.Attribute("Value")?.Value ?? string.Empty, StringComparer.Ordinal);
                Assert.Equal("0", setters.GetValueOrDefault("BorderThickness"));
            }

            var mainWindowDoc = LoadUiXaml("MainWindow.xaml");
            foreach (string controlName in new[]
            {
                "RecordOptMicGroup",
                "RecordOptNcBtn",
                "RecordOptSysAudioBtn",
                "RecordOptCamBtn",
                "RecordOptCcBtn",
                "VoiceNoiseCancelBtn",
                "HotkeyStatusBanner"
            })
            {
                var el = mainWindowDoc.Descendants().First(e => e.Attribute(XamlNs + "Name")?.Value == controlName);
                Assert.Equal("0", el.Attribute("BorderThickness")?.Value);
                Assert.Equal("Transparent", el.Attribute("BorderBrush")?.Value);
            }

            string mainWindowCs = File.ReadAllText(Path.Combine(FindRepoRoot(), "IslandOS.UI", "MainWindow.xaml.cs"));
            Assert.Contains("btn.BorderThickness = new Thickness(0);", mainWindowCs);
        }

        [Fact]
        public void ComputeBevelRimStops_NeutralAndAllAccents_MeetMinimumContrastWithoutBlackBottom()
        {
            ContrastColor?[] tints =
            {
                null,
                new ContrastColor(255, 29, 185, 84),   // Media
                new ContrastColor(255, 34, 211, 238),  // System / Voice
                new ContrastColor(255, 20, 184, 166),  // DataGuard
                new ContrastColor(255, 239, 68, 68),   // Record
                new ContrastColor(255, 56, 189, 248),  // Calendar
                new ContrastColor(255, 168, 85, 247),  // Tasks
                new ContrastColor(255, 6, 182, 212),   // Clipboard
                new ContrastColor(255, 236, 72, 153),  // Shelf
                new ContrastColor(255, 245, 158, 11),  // Pomodoro
                new ContrastColor(255, 129, 140, 248), // Settings
                new ContrastColor(255, 220, 38, 38),   // RecordStartBtn red
                new ContrastColor(255, 2, 132, 199),   // Calendar add blue
                new ContrastColor(255, 147, 51, 234)   // Task add purple
            };

            foreach (var tint in tints)
            {
                var (top, mid, bot) = IslandContrastTokens.ComputeBevelRimStops(tint);
                ContrastColor[] stops = { top, mid, bot };
                foreach (var stop in stops)
                {
                    Assert.Equal(255, stop.A);
                    foreach (var surface in DarkSurfaces)
                    {
                        double ratio = IslandContrastTokens.ComputeContrastRatio(stop, surface);
                        Assert.True(
                            ratio >= 3.0,
                            $"Bevel stop {stop} for tint {tint?.ToString() ?? "neutral"} achieved {ratio:F2}:1 vs {surface} (< 3.0:1).");
                    }
                }
            }
        }

        [Fact]
        public void AllTextBoxes_UseSharedHighContrastTextBoxStyle()
        {
            var doc = LoadUiXaml("MainWindow.xaml");
            var textBoxes = doc.Descendants().Where(e => e.Name.LocalName == "TextBox").ToList();
            Assert.True(textBoxes.Count >= 5, "Expected at least 5 TextBox controls in MainWindow.xaml.");

            string[] requiredNames =
            {
                "CalendarEventTitleBox",
                "CalendarEventTimeBox",
                "TaskInputBox",
                "ClipboardSearchBox",
                "CustomFocusMinutesBox",
                "DataGuardSearchBox",
                "VoiceAssistantCommandBox",
                "VoiceLearnFromBox",
                "VoiceLearnToBox"
            };

            foreach (string name in requiredNames)
            {
                var tb = textBoxes.FirstOrDefault(e => e.Attribute(XamlNs + "Name")?.Value == name);
                Assert.NotNull(tb);
                Assert.Equal("{StaticResource IslandHighContrastTextBoxStyle}", tb.Attribute("Style")?.Value);
                Assert.Null(tb.Attribute("BorderBrush"));
            }
        }

        [Fact]
        public void AllProgressTracksAndPomodoroRings_UseSharedContrastTokens()
        {
            var doc = LoadUiXaml("MainWindow.xaml");

            var osdSlider = doc.Descendants().First(e => e.Attribute(XamlNs + "Name")?.Value == "OsdHudSlider");
            Assert.Equal("{StaticResource IslandOsdSliderStyle}", osdSlider.Attribute("Style")?.Value);
            Assert.Equal("{StaticResource IslandTrackBackgroundBrush}", osdSlider.Attribute("Background")?.Value);

            var mediaBar = doc.Descendants().First(e => e.Attribute(XamlNs + "Name")?.Value == "MediaProgressBar");
            Assert.Equal("{StaticResource IslandProgressBarTrackStyle}", mediaBar.Attribute("Style")?.Value);

            foreach (string ringName in new[] { "FocusProgressRing", "SysCpuBar", "SysRamBar" })
            {
                var ring = doc.Descendants().First(e => e.Attribute(XamlNs + "Name")?.Value == ringName);
                Assert.Equal("{StaticResource IslandProgressRingTrackStyle}", ring.Attribute("Style")?.Value);
            }

            foreach (string dotName in new[] { "PomoDot0", "PomoDot1", "PomoDot2", "PomoDot3" })
            {
                var dot = doc.Descendants().First(e => e.Attribute(XamlNs + "Name")?.Value == dotName);
                Assert.Equal("{StaticResource IslandPomodoroSessionRingStyle}", dot.Attribute("Style")?.Value);
            }
        }

        [Fact]
        public void AllStyledInteractiveControls_PreserveHighContrastKeyboardFocusVisuals()
        {
            var tokens = LoadBrushTokens();
            var appDoc = LoadUiXaml("App.xaml");
            var tokenDoc = LoadUiXaml("HighContrastDarkTokens.xaml");

            var allStyles = appDoc.Descendants().Concat(tokenDoc.Descendants())
                .Where(e => e.Name.LocalName == "Style")
                .ToList();

            string[] requiredStyleKeys =
            {
                "IslandTabButtonStyle",
                "IslandInteractiveSurfaceButtonStyle",
                "IslandCardButtonStyle",
                "IslandOsdSliderStyle",
                "IslandHighContrastTextBoxStyle"
            };

            foreach (string styleKey in requiredStyleKeys)
            {
                var style = allStyles.FirstOrDefault(s => s.Attribute(XamlNs + "Key")?.Value == styleKey);
                Assert.NotNull(style);

                var setters = style.Elements()
                    .Where(e => e.Name.LocalName == "Setter")
                    .ToDictionary(
                        e => e.Attribute("Property")?.Value ?? string.Empty,
                        e => e.Attribute("Value")?.Value ?? string.Empty,
                        StringComparer.Ordinal);

                Assert.Equal("True", setters.GetValueOrDefault("UseSystemFocusVisuals"));
                Assert.True(
                    TryResolveBrushColor(setters.GetValueOrDefault("FocusVisualPrimaryBrush"), tokens, out var focusColor),
                    $"Style '{styleKey}' must define a resolvable FocusVisualPrimaryBrush.");
                Assert.True(
                    IslandContrastTokens.ComputeContrastRatio(focusColor, IslandContrastTokens.ShellBackground) >= 3.0,
                    $"Style '{styleKey}' FocusVisualPrimaryBrush must achieve >= 3.0:1 contrast.");
            }
        }

        [Fact]
        public void MainWindowAndSettingsCard_HaveZeroLowContrastBordersOrTracks()
        {
            var tokens = LoadBrushTokens();
            var docs = new[]
            {
                ("MainWindow.xaml", LoadUiXaml("MainWindow.xaml")),
                ("SettingsToggleCard.xaml", LoadUiXaml("Controls", "SettingsToggleCard.xaml"))
            };

            var failures = new List<string>();
            foreach (var (fileName, doc) in docs)
            {
                foreach (var el in doc.Descendants())
                {
                    string tag = el.Name.LocalName;
                    string name = el.Attribute(XamlNs + "Name")?.Value ?? "<unnamed>";
                    int line = (el as System.Xml.IXmlLineInfo)?.LineNumber ?? -1;

                    string borderBrush = el.Attribute("BorderBrush")?.Value;
                    if (TryResolveBrushColor(borderBrush, tokens, out var borderColor))
                    {
                        double vsBlack = IslandContrastTokens.ComputeContrastRatio(borderColor, IslandContrastTokens.ShellBackground);
                        double vsCard = IslandContrastTokens.ComputeContrastRatio(borderColor, IslandContrastTokens.CardBackground);
                        if (vsBlack < 3.0 || vsCard < 3.0)
                        {
                            failures.Add($"{fileName}:{line} {tag} '{name}' BorderBrush='{borderBrush}' (vsBlack={vsBlack:F2}:1, vsCard={vsCard:F2}:1)");
                        }
                    }

                    if (tag is "ProgressBar" or "ProgressRing" or "Slider")
                    {
                        string bg = el.Attribute("Background")?.Value;
                        if (TryResolveBrushColor(bg, tokens, out var trackColor))
                        {
                            double vsCard = IslandContrastTokens.ComputeContrastRatio(trackColor, IslandContrastTokens.CardBackground);
                            if (vsCard < 3.0)
                            {
                                failures.Add($"{fileName}:{line} {tag} '{name}' Track Background='{bg}' (vsCard={vsCard:F2}:1)");
                            }
                        }
                    }
                }
            }

            Assert.True(failures.Count == 0, "Found non-text contrast failures:\n" + string.Join("\n", failures));
        }
    }
}
