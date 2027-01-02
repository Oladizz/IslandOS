using System;
using System.IO;
using IslandOS.UI;
using Xunit;

namespace IslandOS.Tests
{
    public sealed class GlobalFileDragTests
    {
        [Theory]
        [InlineData("SysDragImage", true)]
        [InlineData("sysdragimage", false)]
        [InlineData("Chrome_WidgetWin_1", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        public void IsDragImageClassName_MatchesExactShellDragClass(string className, bool expected)
        {
            Assert.Equal(expected, GlobalFileDragPolicy.IsDragImageClassName(className));
        }

        [Fact]
        public void Policy_WhenCollapsed_ExpandsToShelfAndCollapsesIfNotDropped()
        {
            var policy = new GlobalFileDragPolicy();

            var start = policy.OnExternalDragStarted(
                isExpanded: false,
                activeTab: "Media",
                isHidden: false,
                isDraggingFromShelf: false,
                isDraggingWindow: false,
                isRecordingActive: false,
                isVoiceListeningActive: false,
                hasOpenPopups: false);

            Assert.Equal(ExternalDragAction.ExpandToShelf, start);
            Assert.True(policy.IsDragActive);
            Assert.True(policy.DidAutoExpand);

            var end = policy.OnExternalDragEnded(
                isExpanded: true,
                activeTab: "Shelf",
                isPointerInsideIsland: false);

            Assert.Equal(ExternalDragEndAction.CollapseIsland, end);
            Assert.False(policy.IsDragActive);
        }

        [Fact]
        public void Policy_WhenCollapsedAndDroppedOnShelf_KeepsIslandOpen()
        {
            var policy = new GlobalFileDragPolicy();

            Assert.Equal(
                ExternalDragAction.ExpandToShelf,
                policy.OnExternalDragStarted(
                    isExpanded: false,
                    activeTab: "Media",
                    isHidden: false,
                    isDraggingFromShelf: false,
                    isDraggingWindow: false,
                    isRecordingActive: false,
                    isVoiceListeningActive: false,
                    hasOpenPopups: false));

            policy.NotifyDroppedOnShelf();

            var end = policy.OnExternalDragEnded(
                isExpanded: true,
                activeTab: "Shelf",
                isPointerInsideIsland: false);

            Assert.Equal(ExternalDragEndAction.None, end);
            Assert.False(policy.IsDragActive);
        }

        [Fact]
        public void Policy_WhenPointerStillInsideIsland_DoesNotCollapseOnDragEnd()
        {
            var policy = new GlobalFileDragPolicy();

            Assert.Equal(
                ExternalDragAction.ExpandToShelf,
                policy.OnExternalDragStarted(
                    isExpanded: false,
                    activeTab: "Media",
                    isHidden: false,
                    isDraggingFromShelf: false,
                    isDraggingWindow: false,
                    isRecordingActive: false,
                    isVoiceListeningActive: false,
                    hasOpenPopups: false));

            var end = policy.OnExternalDragEnded(
                isExpanded: true,
                activeTab: "Shelf",
                isPointerInsideIsland: true);

            Assert.Equal(ExternalDragEndAction.None, end);
        }

        [Fact]
        public void Policy_WhenExpandedOnOtherTab_SwitchesAndRestoresPreviousTab()
        {
            var policy = new GlobalFileDragPolicy();

            var start = policy.OnExternalDragStarted(
                isExpanded: true,
                activeTab: "Media",
                isHidden: false,
                isDraggingFromShelf: false,
                isDraggingWindow: false,
                isRecordingActive: false,
                isVoiceListeningActive: false,
                hasOpenPopups: false);

            Assert.Equal(ExternalDragAction.SwitchToShelf, start);
            Assert.Equal("Media", policy.PreviousTab);

            var end = policy.OnExternalDragEnded(
                isExpanded: true,
                activeTab: "Shelf",
                isPointerInsideIsland: false);

            Assert.Equal(ExternalDragEndAction.RestorePreviousTab, end);
            Assert.False(policy.IsDragActive);
        }

        [Fact]
        public void Policy_WhenAlreadyExpandedOnShelf_TakesNoAction()
        {
            var policy = new GlobalFileDragPolicy();

            var start = policy.OnExternalDragStarted(
                isExpanded: true,
                activeTab: "Shelf",
                isHidden: false,
                isDraggingFromShelf: false,
                isDraggingWindow: false,
                isRecordingActive: false,
                isVoiceListeningActive: false,
                hasOpenPopups: false);

            Assert.Equal(ExternalDragAction.None, start);
            Assert.True(policy.IsDragActive);
            Assert.False(policy.DidAutoExpand);
            Assert.False(policy.DidAutoSwitchTab);

            var end = policy.OnExternalDragEnded(
                isExpanded: true,
                activeTab: "Shelf",
                isPointerInsideIsland: false);

            Assert.Equal(ExternalDragEndAction.None, end);
        }

        [Theory]
        [InlineData(true, false, false, false, false, false)]
        [InlineData(false, true, false, false, false, false)]
        [InlineData(false, false, true, false, false, false)]
        [InlineData(false, false, false, true, false, false)]
        [InlineData(false, false, false, false, true, false)]
        [InlineData(false, false, false, false, false, true)]
        public void Policy_WhenBlockedByCurrentState_SkipsAutoReveal(
            bool isHidden,
            bool isDraggingFromShelf,
            bool isDraggingWindow,
            bool isRecordingActive,
            bool isVoiceListeningActive,
            bool hasOpenPopups)
        {
            var policy = new GlobalFileDragPolicy();

            var start = policy.OnExternalDragStarted(
                isExpanded: false,
                activeTab: "Media",
                isHidden: isHidden,
                isDraggingFromShelf: isDraggingFromShelf,
                isDraggingWindow: isDraggingWindow,
                isRecordingActive: isRecordingActive,
                isVoiceListeningActive: isVoiceListeningActive,
                hasOpenPopups: hasOpenPopups);

            Assert.Equal(ExternalDragAction.None, start);
            Assert.False(policy.IsDragActive);
        }

        [Fact]
        public void Policy_WhenUserSwitchedAwayFromShelfDuringDrag_DoesNotOverrideUserChoice()
        {
            var policy = new GlobalFileDragPolicy();

            Assert.Equal(
                ExternalDragAction.ExpandToShelf,
                policy.OnExternalDragStarted(
                    isExpanded: false,
                    activeTab: "Media",
                    isHidden: false,
                    isDraggingFromShelf: false,
                    isDraggingWindow: false,
                    isRecordingActive: false,
                    isVoiceListeningActive: false,
                    hasOpenPopups: false));

            var end = policy.OnExternalDragEnded(
                isExpanded: true,
                activeTab: "Tasks",
                isPointerInsideIsland: false);

            Assert.Equal(ExternalDragEndAction.None, end);
        }

        [Fact]
        public void GlobalFileDragMonitor_UsesSystem32DllImportSearchPathsAndSkipsOwnProcess()
        {
            string monitorPath = Path.Combine(RepoTestHelper.GetRepoRoot(), "IslandOS.UI", "GlobalFileDragMonitor.cs");
            string content = File.ReadAllText(monitorPath);

            int dllImportCount = content.Split("[DllImport(", StringSplitOptions.None).Length - 1;
            int searchPathCount = content.Split("[DefaultDllImportSearchPaths(DllImportSearchPath.System32)]", StringSplitOptions.None).Length - 1;

            Assert.True(dllImportCount >= 6, $"Expected >= 6 DllImport declarations, found {dllImportCount}.");
            Assert.Equal(dllImportCount, searchPathCount);
            Assert.Contains("WINEVENT_SKIPOWNPROCESS", content);
            Assert.Contains("WINEVENT_OUTOFCONTEXT", content);
            Assert.Contains("OperatingSystem.IsWindows()", content);
            Assert.Contains("public sealed partial class GlobalFileDragMonitor : IDisposable", content);
        }

        [Fact]
        public void MainWindowXaml_WiresAnywhereDropHandlersOnRootLayout()
        {
            string xamlPath = Path.Combine(RepoTestHelper.GetRepoRoot(), "IslandOS.UI", "MainWindow.xaml");
            string xaml = File.ReadAllText(xamlPath);

            Assert.Contains("DragOver=\"RootLayout_DragOver\"", xaml);
            Assert.Contains("Drop=\"RootLayout_Drop\"", xaml);
        }
    }
}
