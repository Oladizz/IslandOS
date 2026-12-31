using System;
using System.IO;
using Xunit;

namespace IslandOS.Tests
{
    public sealed class InlinePanelAndTabSyncRegressionTests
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

        private static string ExtractMethodBody(string source, string signature)
        {
            int sigIndex = source.IndexOf(signature, StringComparison.Ordinal);
            Assert.True(sigIndex >= 0, $"Method signature not found: {signature}");

            int openBrace = source.IndexOf('{', sigIndex);
            Assert.True(openBrace >= 0, $"Opening brace not found for: {signature}");

            int depth = 0;
            for (int i = openBrace; i < source.Length; i++)
            {
                if (source[i] == '{') depth++;
                else if (source[i] == '}')
                {
                    depth--;
                    if (depth == 0)
                    {
                        return source.Substring(openBrace, i - openBrace + 1);
                    }
                }
            }

            throw new InvalidOperationException($"Unclosed method body for: {signature}");
        }

        [Fact]
        public void TryHandleEscapeDismissal_DismissesActiveTabInlinePanelsBeforeCollapsingIsland()
        {
            string root = GetRepoRoot();
            string mainWindowCs = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "MainWindow.xaml.cs"));
            string body = ExtractMethodBody(mainWindowCs, "private bool TryHandleEscapeDismissal()");

            int popupCheckIdx = body.IndexOf("HasOpenPopups()", StringComparison.Ordinal);
            int notificationIdx = body.IndexOf("_isNotificationShowing", StringComparison.Ordinal);
            int clipboardIdx = body.IndexOf("_activeTab == \"Clipboard\" && ClipboardSearchContainer?.Visibility == Visibility.Visible", StringComparison.Ordinal);
            int dataGuardIdx = body.IndexOf("_activeTab == \"DataGuard\" && DataGuardSearchContainer?.Visibility == Visibility.Visible", StringComparison.Ordinal);
            int voiceIdx = body.IndexOf("_activeTab == \"Voice\" && VoiceCommandContainer?.Visibility == Visibility.Visible", StringComparison.Ordinal);
            int tasksIdx = body.IndexOf("_activeTab == \"Tasks\" && TaskTimeSelectionGrid?.Visibility == Visibility.Visible", StringComparison.Ordinal);
            int collapseIdx = body.IndexOf("CollapseIsland(", StringComparison.Ordinal);

            Assert.True(popupCheckIdx >= 0, "TryHandleEscapeDismissal must preserve open popup check.");
            Assert.True(notificationIdx > popupCheckIdx, "TryHandleEscapeDismissal must check notification banner after popups.");
            Assert.True(clipboardIdx > notificationIdx, "Clipboard inline search dismissal must run when expanded.");
            Assert.True(dataGuardIdx > notificationIdx, "DataGuard inline search dismissal must run when expanded.");
            Assert.True(voiceIdx > notificationIdx, "Voice inline command dismissal must run when expanded.");
            Assert.True(tasksIdx > notificationIdx, "Tasks time picker dismissal must run when expanded.");
            Assert.True(collapseIdx > clipboardIdx, "Clipboard inline search must be dismissed before CollapseIsland.");
            Assert.True(collapseIdx > dataGuardIdx, "DataGuard inline search must be dismissed before CollapseIsland.");
            Assert.True(collapseIdx > voiceIdx, "Voice inline command must be dismissed before CollapseIsland.");
            Assert.True(collapseIdx > tasksIdx, "Tasks time picker must be dismissed before CollapseIsland.");

            Assert.Contains("SetClipboardSearchOpen(false);", body);
            Assert.Contains("ClipboardSearchToggleBtn?.Focus(FocusState.Programmatic);", body);
            Assert.Contains("SetDataGuardSearchOpen(false);", body);
            Assert.Contains("DataGuardSearchToggleBtn?.Focus(FocusState.Programmatic);", body);
            Assert.Contains("SetVoiceCommandOpen(false);", body);
            Assert.Contains("VoiceCommandToggleBtn?.Focus(FocusState.Programmatic);", body);
            Assert.Contains("TaskTimeSelectionGrid.Visibility = Visibility.Collapsed;", body);
            Assert.Contains("TaskDefaultInputGrid.Visibility = Visibility.Visible;", body);
            Assert.Contains("TaskTimeToggleBtn?.Focus(FocusState.Programmatic);", body);
        }

        [Fact]
        public void ChildTextBoxEscapeHandlers_RemainPresentAsFallbacks()
        {
            string root = GetRepoRoot();
            string mainWindowCs = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "MainWindow.xaml.cs"));

            Assert.Contains("private void ClipboardSearchBox_KeyDown(", mainWindowCs);
            Assert.Contains("private void DataGuardSearchBox_KeyDown(", mainWindowCs);
            Assert.Contains("private void VoiceAssistantCommandBox_KeyDown(", mainWindowCs);
        }

        [Fact]
        public void SwitchExpandedTab_SynchronizesActiveTabAndIsUsedByExpandedTabSwitchers()
        {
            string root = GetRepoRoot();
            string mainWindowCs = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "MainWindow.xaml.cs"));

            string switchHelper = ExtractMethodBody(mainWindowCs, "private void SwitchExpandedTab(string tag)");
            int cancelIdx = switchHelper.IndexOf("CancelPendingHoverTabSwitch();", StringComparison.Ordinal);
            int activeTabIdx = switchHelper.IndexOf("_activeTab = tag;", StringComparison.Ordinal);
            int selectUiIdx = switchHelper.IndexOf("SelectTabUI(tag);", StringComparison.Ordinal);
            int resizeIdx = switchHelper.IndexOf("RecalculateTargetSize();", StringComparison.Ordinal);

            Assert.True(cancelIdx >= 0, "SwitchExpandedTab must cancel pending hover switches.");
            Assert.True(activeTabIdx > cancelIdx, "SwitchExpandedTab must update _activeTab.");
            Assert.True(selectUiIdx > activeTabIdx, "SwitchExpandedTab must call SelectTabUI after setting _activeTab.");
            Assert.True(resizeIdx > selectUiIdx, "SwitchExpandedTab must call RecalculateTargetSize after SelectTabUI.");

            string networkCardBody = ExtractMethodBody(mainWindowCs, "private void SystemNetworkCard_Click(object sender, RoutedEventArgs e)");
            Assert.Contains("SwitchExpandedTab(\"DataGuard\");", networkCardBody);
            Assert.DoesNotContain("SelectTabUI(\"DataGuard\");", networkCardBody);

            string hoverTickBody = ExtractMethodBody(mainWindowCs, "private void HoverTabSwitchTimer_Tick(object sender, object e)");
            Assert.Contains("SwitchExpandedTab(targetTag);", hoverTickBody);

            string tabClickBody = ExtractMethodBody(mainWindowCs, "private void Tab_Click(object sender, RoutedEventArgs e)");
            Assert.Contains("SwitchExpandedTab(tag);", tabClickBody);

            string settingsClickBody = ExtractMethodBody(mainWindowCs, "private void SettingsButton_Click(object sender, RoutedEventArgs e)");
            Assert.Contains("SwitchExpandedTab(\"Settings\");", settingsClickBody);
        }
    }
}
