using System.IO;
using System.Linq;
using System.Xml.Linq;
using IslandOS.UI;
using Xunit;

namespace IslandOS.Tests
{
    public sealed class TabHoverSwitchCoordinatorTests
    {
        [Fact]
        public void TryScheduleHoverSwitch_RequiresDwellDelayAndReturnsTargetOnTick()
        {
            var coordinator = new TabHoverSwitchCoordinator();

            bool scheduled = coordinator.TryScheduleHoverSwitch(
                tabTag: "System",
                activeTab: "Media",
                switchTabsOnHover: true,
                isExpanded: true,
                isKeyboardNavigatingTopNav: false,
                nowMs: 1000,
                out int delayMs);

            Assert.True(scheduled);
            Assert.Equal(TabHoverSwitchCoordinator.DefaultDwellDelayMs, delayMs);
            Assert.True(delayMs >= 200 && delayMs <= 300);
            Assert.True(coordinator.HasPendingSwitch);
            Assert.Equal("System", coordinator.PendingTabTag);

            bool shouldSwitch = coordinator.TryConsumeElapsedSwitch(
                activeTab: "Media",
                switchTabsOnHover: true,
                isExpanded: true,
                isKeyboardNavigatingTopNav: false,
                nowMs: 1260,
                out string targetTab);

            Assert.True(shouldSwitch);
            Assert.Equal("System", targetTab);
            Assert.False(coordinator.HasPendingSwitch);
        }

        [Fact]
        public void Cancel_AbortsPendingSwitchWhenPointerLeavesTabOrTopNav()
        {
            var coordinator = new TabHoverSwitchCoordinator();

            Assert.True(coordinator.TryScheduleHoverSwitch("Tasks", "Media", true, true, false, 1000, out _));

            // Leaving a different tab should not cancel the pending switch for Tasks
            Assert.False(coordinator.Cancel("System"));
            Assert.Equal("Tasks", coordinator.PendingTabTag);

            // Leaving Tasks cancels the pending switch
            Assert.True(coordinator.Cancel("Tasks"));
            Assert.False(coordinator.HasPendingSwitch);

            Assert.False(coordinator.TryConsumeElapsedSwitch("Media", true, true, false, 1260, out string target));
            Assert.Null(target);

            // Leaving TopNav (null filter) cancels any pending switch
            Assert.True(coordinator.TryScheduleHoverSwitch("Calendar", "Media", true, true, false, 2000, out _));
            Assert.True(coordinator.Cancel());
            Assert.False(coordinator.HasPendingSwitch);
        }

        [Fact]
        public void TryScheduleHoverSwitch_ReplacesPendingTargetWhenSweepingAcrossTabs()
        {
            var coordinator = new TabHoverSwitchCoordinator();

            Assert.True(coordinator.TryScheduleHoverSwitch("System", "Media", true, true, false, 1000, out _));
            Assert.True(coordinator.TryScheduleHoverSwitch("DataGuard", "Media", true, true, false, 1080, out _));
            Assert.Equal("DataGuard", coordinator.PendingTabTag);

            Assert.True(coordinator.TryConsumeElapsedSwitch("Media", true, true, false, 1340, out string target));
            Assert.Equal("DataGuard", target);
        }

        [Fact]
        public void RecordExplicitSwitch_CancelsPendingHoverAndAppliesPostSwitchCooldown()
        {
            var coordinator = new TabHoverSwitchCoordinator(dwellDelayMs: 260, postSwitchCooldownMs: 180);

            Assert.True(coordinator.TryScheduleHoverSwitch("System", "Media", true, true, false, 1000, out _));

            // Explicit click immediately cancels pending hover and starts cooldown
            coordinator.RecordExplicitSwitch(nowMs: 1050);
            Assert.False(coordinator.HasPendingSwitch);

            // Pointer entering a neighboring tab 30ms after switch (e.g., due to selected label shift)
            // gets the remaining cooldown added to the dwell delay
            Assert.True(coordinator.TryScheduleHoverSwitch("DataGuard", "Tasks", true, true, false, 1080, out int effectiveDelay));
            Assert.Equal(260 + 150, effectiveDelay);

            // After cooldown elapses, normal dwell delay resumes
            Assert.True(coordinator.TryScheduleHoverSwitch("Record", "Tasks", true, true, false, 1300, out int normalDelay));
            Assert.Equal(260, normalDelay);
        }

        [Theory]
        [InlineData(false, true, false, "System", "Media")]
        [InlineData(true, false, false, "System", "Media")]
        [InlineData(true, true, true, "System", "Media")]
        [InlineData(true, true, false, "Media", "Media")]
        [InlineData(true, true, false, "", "Media")]
        public void TryScheduleHoverSwitch_IgnoresInvalidOrDisabledStates(
            bool switchTabsOnHover,
            bool isExpanded,
            bool isKeyboardNavigatingTopNav,
            string tabTag,
            string activeTab)
        {
            var coordinator = new TabHoverSwitchCoordinator();

            bool scheduled = coordinator.TryScheduleHoverSwitch(
                tabTag,
                activeTab,
                switchTabsOnHover,
                isExpanded,
                isKeyboardNavigatingTopNav,
                nowMs: 5000,
                out int delayMs);

            Assert.False(scheduled);
            Assert.Equal(0, delayMs);
            Assert.False(coordinator.HasPendingSwitch);
        }

        [Fact]
        public void MainWindowXamlAndCodeBehind_WireHoverTabSwitchCoordinatorAndTopNavExitCancellation()
        {
            string repoRoot = RepoTestHelper.GetRepoRoot();
            XDocument doc = XDocument.Load(Path.Combine(repoRoot, "IslandOS.UI", "MainWindow.xaml"));
            XElement topNav = RepoTestHelper.RequireByXName(doc, "TopNav");
            RepoTestHelper.AssertAttributeEquals(topNav, "PointerExited", "TopNav_PointerExited");

            string codeBehind = File.ReadAllText(Path.Combine(repoRoot, "IslandOS.UI", "MainWindow.xaml.cs"));
            Assert.Contains("private readonly TabHoverSwitchCoordinator _tabHoverCoordinator = new TabHoverSwitchCoordinator();", codeBehind);
            Assert.Contains("_tabHoverCoordinator.TryScheduleHoverSwitch(", codeBehind);
            Assert.Contains("_tabHoverCoordinator.TryConsumeElapsedSwitch(", codeBehind);
            Assert.Contains("_tabHoverCoordinator.RecordExplicitSwitch(", codeBehind);
            Assert.Contains("private void TopNav_PointerExited(", codeBehind);
        }
    }
}
