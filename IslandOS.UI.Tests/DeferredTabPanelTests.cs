using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace IslandOS.UI.Tests
{
    public sealed class DeferredTabPanelTests
    {
        private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";

        private static string GetRepoRoot()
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

        private static int CountEagerElements(XElement element)
        {
            if (string.Equals(element.Attribute(XamlNs + "Load")?.Value, "False", StringComparison.OrdinalIgnoreCase))
            {
                return 0;
            }

            int count = element.Name.LocalName.Contains('.') ? 0 : 1;
            foreach (var child in element.Elements())
            {
                count += CountEagerElements(child);
            }

            return count;
        }

        [Fact]
        public void MainWindowXaml_MountsAllElevenTabPanelsDirectlyInContentAreaWithoutXLoadFalse()
        {
            string xamlPath = Path.Combine(GetRepoRoot(), "IslandOS.UI", "MainWindow.xaml");
            var doc = XDocument.Load(xamlPath);

            var expandedContent = doc.Descendants()
                .FirstOrDefault(e => e.Attribute(XamlNs + "Name")?.Value == "ExpandedContent");
            Assert.NotNull(expandedContent);

            var contentArea = expandedContent.Descendants()
                .FirstOrDefault(e => e.Attribute(XamlNs + "Name")?.Value == "ContentArea");
            Assert.NotNull(contentArea);

            var expectedPanels = DeferredTabPanelCoordinator.PanelMap.Values.ToHashSet(StringComparer.Ordinal);
            Assert.Equal(11, expectedPanels.Count);

            // In WinUI 3, MainWindow is a <Window> (not a FrameworkElement); x:Load="False" on ContentArea panels
            // prevented reliable realization via FindName, leaving tabs blank. All 11 panels must be mounted directly
            // with Visibility="Collapsed" and lazily styled/hydrated on first visit via DeferredTabPanelCoordinator.
            var mountedPanels = contentArea.Elements()
                .Select(e => e.Attribute(XamlNs + "Name")?.Value)
                .Where(name => !string.IsNullOrWhiteSpace(name) && expectedPanels.Contains(name))
                .ToHashSet(StringComparer.Ordinal);

            Assert.Equal(11, mountedPanels.Count);
            Assert.True(expectedPanels.SetEquals(mountedPanels),
                "Expected all 11 ContentArea tab panels to be mounted directly under ContentArea.");

            var deferredPanels = contentArea.Elements()
                .Where(e => string.Equals(e.Attribute(XamlNs + "Load")?.Value, "False", StringComparison.OrdinalIgnoreCase))
                .Select(e => e.Attribute(XamlNs + "Name")?.Value)
                .ToList();
            Assert.Empty(deferredPanels);

            var commandResultRow = expandedContent.Descendants()
                .FirstOrDefault(e => e.Attribute(XamlNs + "Name")?.Value == "TopCommandResultRow");
            Assert.NotNull(commandResultRow);
            Assert.Null(commandResultRow.Attribute(XamlNs + "Load"));
        }

        [Fact]
        public void MainWindowCodeBehind_StylesTopNavAndPerPanelInsteadOfWholeExpandedContent()
        {
            string csPath = Path.Combine(GetRepoRoot(), "IslandOS.UI", "MainWindow.xaml.cs");
            string code = File.ReadAllText(csPath);

            Assert.DoesNotContain("ApplyDepthAndNoiseToTree(ExpandedContent)", code);
            Assert.Contains("ApplyDepthAndNoiseToTree(TopNav)", code);
            Assert.Contains("ContentArea.FindName(panelName)", code);
            Assert.Contains("EnsureTabPanelRealized(tag)", code);

            // Verify constructor does not eagerly bind deferred list views or call UpdatePomodoroDotsUI()
            var ctorMatch = Regex.Match(code, @"public MainWindow\(\)[\s\S]*?private async Task StartDeferredStartupAsync\(\)");
            Assert.True(ctorMatch.Success, "Could not locate MainWindow constructor.");
            string ctorBody = ctorMatch.Value;

            Assert.DoesNotContain("TasksListView.ItemsSource", ctorBody);
            Assert.DoesNotContain("ClipboardListView.ItemsSource", ctorBody);
            Assert.DoesNotContain("CalendarListView.ItemsSource", ctorBody);
            Assert.DoesNotContain("ShelfItemsRepeater.ItemsSource", ctorBody);
            Assert.DoesNotContain("DataGuardAppsListView.ItemsSource", ctorBody);
            Assert.DoesNotContain("WifiSessionAppsListView.ItemsSource", ctorBody);
            Assert.DoesNotContain("UpdatePomodoroDotsUI()", ctorBody);
            Assert.DoesNotContain("FindName(", ctorBody);
        }

        [Fact]
        public void Coordinator_StylesTopNavOnceAndRealizesStylesHydratesEachTabOnce()
        {
            var coordinator = new DeferredTabPanelCoordinator();
            int topNavStyleCalls = 0;
            var realizedPanels = new List<string>();
            var styledTabs = new List<string>();
            var hydratedTabs = new List<string>();

            Assert.False(coordinator.IsTopNavStyled);
            Assert.Equal(0, coordinator.RealizedCount);

            // First expand styles TopNav once
            Assert.True(coordinator.EnsureTopNavStyled(() => topNavStyleCalls++));
            Assert.False(coordinator.EnsureTopNavStyled(() => topNavStyleCalls++));
            Assert.Equal(1, topNavStyleCalls);
            Assert.True(coordinator.IsTopNavStyled);

            // First visit to Media realizes, styles, and hydrates MediaPanel once
            Assert.False(coordinator.IsRealized("Media"));
            bool firstMedia = coordinator.EnsureTabRealizedAndStyled(
                "Media",
                panelName => { realizedPanels.Add(panelName); return true; },
                tab => styledTabs.Add(tab),
                tab => hydratedTabs.Add(tab));

            Assert.True(firstMedia);
            Assert.True(coordinator.IsRealized("Media"));
            Assert.True(coordinator.IsPanelStyled("Media"));
            Assert.False(coordinator.IsRealized("Settings"));
            Assert.Equal(1, coordinator.RealizedCount);
            Assert.Equal(1, coordinator.StyledPanelCount);

            // Switching to Settings realizes SettingsPanel once
            bool firstSettings = coordinator.EnsureTabRealizedAndStyled(
                "Settings",
                panelName => { realizedPanels.Add(panelName); return true; },
                tab => styledTabs.Add(tab),
                tab => hydratedTabs.Add(tab));

            Assert.True(firstSettings);
            Assert.True(coordinator.IsRealized("Settings"));
            Assert.Equal(2, coordinator.RealizedCount);

            // Switching back and forth between Media and Settings does not re-realize, re-style, or re-hydrate
            Assert.False(coordinator.EnsureTabRealizedAndStyled(
                "Media",
                panelName => { realizedPanels.Add(panelName); return true; },
                tab => styledTabs.Add(tab),
                tab => hydratedTabs.Add(tab)));

            Assert.False(coordinator.EnsureTabRealizedAndStyled(
                "Settings",
                panelName => { realizedPanels.Add(panelName); return true; },
                tab => styledTabs.Add(tab),
                tab => hydratedTabs.Add(tab)));

            Assert.Equal(new[] { "MediaPanel", "SettingsPanel" }, realizedPanels);
            Assert.Equal(new[] { "Media", "Settings" }, styledTabs);
            Assert.Equal(new[] { "Media", "Settings" }, hydratedTabs);
        }

        [Fact]
        public void Coordinator_HandlesUnknownTagsAndFailedRealizationSafely()
        {
            var coordinator = new DeferredTabPanelCoordinator();
            int styleCalls = 0;
            int hydrateCalls = 0;

            Assert.False(DeferredTabPanelCoordinator.TryGetPanelName(null, out _));
            Assert.False(DeferredTabPanelCoordinator.TryGetPanelName("", out _));
            Assert.False(DeferredTabPanelCoordinator.TryGetPanelName("UnknownTab", out _));

            // Unknown tag does nothing
            Assert.False(coordinator.EnsureTabRealizedAndStyled(
                "UnknownTab",
                _ => true,
                _ => styleCalls++,
                _ => hydrateCalls++));
            Assert.Equal(0, styleCalls);
            Assert.Equal(0, hydrateCalls);

            // If FindName returns false (e.g. panel could not be realized yet), do not mark realized or style/hydrate
            Assert.False(coordinator.EnsureTabRealizedAndStyled(
                "System",
                _ => false,
                _ => styleCalls++,
                _ => hydrateCalls++));
            Assert.False(coordinator.IsRealized("System"));
            Assert.Equal(0, styleCalls);
            Assert.Equal(0, hydrateCalls);

            // Subsequent successful realization succeeds cleanly
            Assert.True(coordinator.EnsureTabRealizedAndStyled(
                "System",
                _ => true,
                _ => styleCalls++,
                _ => hydrateCalls++));
            Assert.True(coordinator.IsRealized("System"));
            Assert.Equal(1, styleCalls);
            Assert.Equal(1, hydrateCalls);
        }

        [Fact]
        public void NullGuardedStateSync_BeforeRealization_PreservesStateUntilFirstVisitHydration()
        {
            var coordinator = new DeferredTabPanelCoordinator();

            // Simulate background startup updating in-memory state before SettingsPanel is realized
            bool inMemoryExpandOnClick = false;
            bool? renderedToggleState = null;

            void ApplySettingsStateToUiIfRealized()
            {
                if (coordinator.IsRealized("Settings"))
                {
                    renderedToggleState = inMemoryExpandOnClick;
                }
            }

            // Background load completes while collapsed: in-memory state updates, UI control stays untouched (null-guarded)
            inMemoryExpandOnClick = true;
            ApplySettingsStateToUiIfRealized();
            Assert.Null(renderedToggleState);
            Assert.False(coordinator.IsRealized("Settings"));

            // First visit to Settings realizes panel and hydrates renderedToggleState from in-memory state
            coordinator.EnsureTabRealizedAndStyled(
                "Settings",
                _ => true,
                _ => { },
                _ => renderedToggleState = inMemoryExpandOnClick);

            Assert.True(coordinator.IsRealized("Settings"));
            Assert.Equal(true, renderedToggleState);
        }
    }
}
