using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using IslandOS.UI;
using Xunit;

namespace IslandOS.UI.Tests
{
    public class MoreTabsOverflowTests
    {
        private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";

        private static string FindRepoFile(params string[] relativeSegments)
        {
            string dir = AppContext.BaseDirectory;
            while (!string.IsNullOrEmpty(dir))
            {
                string candidate = Path.Combine(new[] { dir }.Concat(relativeSegments).ToArray());
                if (File.Exists(candidate))
                {
                    return candidate;
                }

                dir = Path.GetDirectoryName(dir);
            }

            throw new FileNotFoundException("Could not locate " + Path.Combine(relativeSegments));
        }

        [Theory]
        [InlineData("Calendar", "Calendar", "Calendar", "\uE787")]
        [InlineData("Tasks", "Tasks", "Tasks", "\uE73A")]
        [InlineData("Clipboard", "Clipboard", "Clipboard", "\uE8C8")]
        [InlineData("Shelf", "Shelf", "Shelf", "\uE8F1")]
        [InlineData("Pomodoro", "Focus", "Focus Timer", "\uE916")]
        public void TryGetOverflowModuleMetadata_ReturnsExpectedMetadataForOverflowTabs(
            string tag,
            string expectedShortLabel,
            string expectedAccessibleLabel,
            string expectedGlyph)
        {
            Assert.True(MoreTabsStateHelper.IsOverflowTabTag(tag));
            Assert.True(MoreTabsStateHelper.TryGetOverflowModuleMetadata(tag, out var meta));
            Assert.Equal(tag, meta.Tag);
            Assert.Equal(expectedShortLabel, meta.ShortLabel);
            Assert.Equal(expectedAccessibleLabel, meta.AccessibleLabel);
            Assert.Equal(expectedGlyph, meta.Glyph);
        }

        [Theory]
        [InlineData("Media")]
        [InlineData("System")]
        [InlineData("DataGuard")]
        [InlineData("Record")]
        [InlineData("Voice")]
        [InlineData("Settings")]
        [InlineData("")]
        [InlineData(null)]
        public void TryGetOverflowModuleMetadata_ReturnsFalseForNonOverflowTabs(string tag)
        {
            Assert.False(MoreTabsStateHelper.IsOverflowTabTag(tag));
            Assert.False(MoreTabsStateHelper.TryGetOverflowModuleMetadata(tag, out _));
        }

        [Theory]
        [InlineData(true, true, "Media", true)]
        [InlineData(true, true, "Calendar", true)]
        [InlineData(true, true, "Pomodoro", false)]
        [InlineData(true, false, "Media", false)]
        [InlineData(false, true, "Media", false)]
        public void ShouldShowBackgroundActivityDot_MatchesFocusModeTimerAndActiveTab(
            bool focusUiMode,
            bool isTimerRunning,
            string activeTab,
            bool expected)
        {
            Assert.Equal(expected, MoreTabsStateHelper.ShouldShowBackgroundActivityDot(focusUiMode, isTimerRunning, activeTab));
        }

        [Fact]
        public void AccessibleNameAndToolTip_ReflectActiveModuleAndTimerState()
        {
            Assert.Equal("More modules", MoreTabsStateHelper.GetAccessibleName(false, null, false));
            Assert.Equal("More modules", MoreTabsStateHelper.GetToolTip(false, null, false));

            Assert.Contains("Focus Timer", MoreTabsStateHelper.GetAccessibleName(true, "Focus Timer", false));
            Assert.Contains("Focus Timer", MoreTabsStateHelper.GetToolTip(true, "Focus Timer", false));

            Assert.Contains("Focus Timer running", MoreTabsStateHelper.GetAccessibleName(false, null, true));
            Assert.Contains("Focus Timer running", MoreTabsStateHelper.GetToolTip(false, null, true));

            string calRunningName = MoreTabsStateHelper.GetAccessibleName(true, "Calendar", true);
            Assert.Contains("Calendar", calRunningName);
            Assert.Contains("Focus Timer running", calRunningName);
        }

        [Fact]
        public void IsPointOverMoreTabsOrFlyout_UsesButtonPopupAndNarrowBridge_WithoutStickyFallbackZone()
        {
            var button = new ScreenRect(300, 12, 330, 42);
            var popup = new ScreenRect(210, 48, 330, 200);
            var popups = new List<ScreenRect> { popup };

            // Inside MoreTabsButton
            Assert.True(MoreTabsStateHelper.IsPointOverMoreTabsOrFlyout(315, 25, button, popups, 1.0));

            // Inside narrow bridge directly between button bottom (42) and popup top (48)
            Assert.True(MoreTabsStateHelper.IsPointOverMoreTabsOrFlyout(315, 45, button, popups, 1.0));

            // Inside open popup
            Assert.True(MoreTabsStateHelper.IsPointOverMoreTabsOrFlyout(250, 120, button, popups, 1.0));

            // Over adjacent primary tab (VoiceTab to the left of MoreTabsButton)
            Assert.False(MoreTabsStateHelper.IsPointOverMoreTabsOrFlyout(280, 25, button, popups, 1.0));

            // Below MoreTabsButton when NO popup is open (verifies no 185x210 hardcoded fallback)
            Assert.False(MoreTabsStateHelper.IsPointOverMoreTabsOrFlyout(260, 120, button, Array.Empty<ScreenRect>(), 1.0));
        }

        [Fact]
        public void MainWindowXaml_MoreTabsButton_MeetsOverflowPillAndKeyboardRequirements()
        {
            var doc = XDocument.Load(FindRepoFile("IslandOS.UI", "MainWindow.xaml"));
            var moreButton = doc.Descendants()
                .FirstOrDefault(e => e.Attribute(XamlNs + "Name")?.Value == "MoreTabsButton");

            Assert.NotNull(moreButton);
            Assert.Equal("30", moreButton.Attribute("MinWidth")?.Value);
            Assert.Null(moreButton.Attribute("Width"));
            Assert.Equal("TopNavItem_KeyDown", moreButton.Attribute("KeyDown")?.Value);
            Assert.Equal("MoreTabsButton_PointerExited", moreButton.Attribute("PointerExited")?.Value);

            // Active pill children: module icon, active label, overflow icon, background activity dot
            Assert.NotNull(moreButton.Descendants().FirstOrDefault(e => e.Attribute(XamlNs + "Name")?.Value == "MoreTabsModuleIcon"));
            Assert.NotNull(moreButton.Descendants().FirstOrDefault(e => e.Attribute(XamlNs + "Name")?.Value == "MoreTabsActiveLabel"));
            Assert.NotNull(moreButton.Descendants().FirstOrDefault(e => e.Attribute(XamlNs + "Name")?.Value == "MoreTabsOverflowIcon"));
            Assert.NotNull(moreButton.Descendants().FirstOrDefault(e => e.Attribute(XamlNs + "Name")?.Value == "MoreTabsActivityDot"));

            // MoreTabsFlyout uses compact presenter style and ToggleMenuFlyoutItem for all 5 overflow modules
            var flyout = moreButton.Descendants()
                .FirstOrDefault(e => e.Attribute(XamlNs + "Name")?.Value == "MoreTabsFlyout");
            Assert.NotNull(flyout);
            Assert.Equal(
                "{StaticResource IslandCompactMenuFlyoutPresenterStyle}",
                flyout.Attribute("MenuFlyoutPresenterStyle")?.Value);

            var toggleItems = flyout.Elements().Where(e => e.Name.LocalName == "ToggleMenuFlyoutItem").ToList();
            Assert.Equal(5, toggleItems.Count);
            var tags = toggleItems.Select(e => e.Attribute("Tag")?.Value).ToHashSet(StringComparer.Ordinal);
            Assert.Contains("Calendar", tags);
            Assert.Contains("Tasks", tags);
            Assert.Contains("Clipboard", tags);
            Assert.Contains("Shelf", tags);
            Assert.Contains("Pomodoro", tags);
        }

        private static string ExtractMethodBody(string code, string signature)
        {
            int start = code.IndexOf(signature, StringComparison.Ordinal);
            Assert.True(start >= 0, $"Could not find method signature: {signature}");
            int nextPrivate = code.IndexOf("\n        private ", start + signature.Length, StringComparison.Ordinal);
            return nextPrivate > start ? code.Substring(start, nextPrivate - start) : code.Substring(start);
        }

        [Fact]
        public void MainWindowCodeBehind_FixesFocusActiveTabAndRemovesZeroMsHoverRaceAndStickyFallback()
        {
            string code = File.ReadAllText(FindRepoFile("IslandOS.UI", "MainWindow.xaml.cs"));

            // FocusActiveTabButton checks visibility before focusing and falls back to MoreTabsButton / SpotifyTab
            string focusMethod = ExtractMethodBody(code, "private void FocusActiveTabButton()");
            Assert.Contains("Visibility != Visibility.Visible", focusMethod);
            Assert.Contains("MoreTabsButton", focusMethod);
            Assert.Contains("SpotifyTab", focusMethod);

            // MoreTabsButton_PointerEntered uses intent timer instead of synchronous ShowAt
            string enterMethod = ExtractMethodBody(code, "private void MoreTabsButton_PointerEntered(");
            Assert.Contains("_moreTabsHoverOpenTimer", enterMethod);
            Assert.DoesNotContain("MoreTabsFlyout.ShowAt", enterMethod);

            // IsCursorOverMoreTabsOrFlyout delegates to MoreTabsStateHelper and has no 185x210 fallback
            string hitMethod = ExtractMethodBody(code, "private bool IsCursorOverMoreTabsOrFlyout(");
            Assert.Contains("MoreTabsStateHelper.IsPointOverMoreTabsOrFlyout", hitMethod);
            Assert.DoesNotContain("185 * scale", hitMethod);
            Assert.DoesNotContain("210 * scale", hitMethod);
        }
    }
}
