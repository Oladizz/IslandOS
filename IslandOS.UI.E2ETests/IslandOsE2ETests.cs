using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using FlaUI.UIA3;
using Xunit;
using Xunit.Abstractions;

namespace IslandOS.UI.E2ETests
{
    public sealed class IslandOsE2ETests
    {
        private static readonly Regex ErrorLogPattern = new Regex(
            @"FATAL ERROR|UnhandledException|Exception|failed",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private readonly ITestOutputHelper _output;

        public IslandOsE2ETests(ITestOutputHelper output)
        {
            _output = output;
        }

        [Fact]
        public void FullHumanLikeUiJourney_ExpandCycleAllTabsInteractCollapseAndVerifyCleanLogs()
        {
            string exePath = ResolveIslandOsExecutablePath();
            string logDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "IslandOS");
            string islandLogPath = Path.Combine(logDir, "islandos.log");
            string launchLogPath = Path.Combine(logDir, "launch.log");
            string crashLogPath = Path.Combine(logDir, "crash.log");

            TerminateExistingIslandOsProcesses();
            DeleteLogFileIfExists(islandLogPath);
            DeleteLogFileIfExists(launchLogPath);
            DeleteLogFileIfExists(crashLogPath);

            _output.WriteLine($"Launching IslandOS from: {exePath}");

            Application app = null;
            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = exePath,
                    WorkingDirectory = Path.GetDirectoryName(exePath) ?? Environment.CurrentDirectory,
                    UseShellExecute = false
                };

                app = Application.Launch(startInfo);
                Process process = Process.GetProcessById(app.ProcessId);

                using var automation = new UIA3Automation();
                Window mainWindow = WaitForMainWindow(app, automation, TimeSpan.FromSeconds(20));
                Assert.NotNull(mainWindow);
                HumanInputHelper.AssertProcessResponsive(process, "initial launch");

                // -----------------------------------------------------------------
                // 1. Verify collapsed startup state and expand like a human user
                // -----------------------------------------------------------------
                _output.WriteLine("Step 1: Verifying collapsed startup state...");
                AutomationElement collapsedExpandBtn = HumanInputHelper.WaitForAutomationId(
                    automation, mainWindow, app.ProcessId, "CollapsedExpandButton", TimeSpan.FromSeconds(15));
                Assert.True(HumanInputHelper.IsVisibleOnScreen(collapsedExpandBtn), "CollapsedExpandButton should be visible on startup.");

                AutomationElement initialCloseBtn = HumanInputHelper.FindByAutomationId(
                    automation, mainWindow, app.ProcessId, "CloseButton", requireVisible: true);
                Assert.Null(initialCloseBtn);

                Rectangle collapsedRect = collapsedExpandBtn.BoundingRectangle;
                _output.WriteLine($"Collapsed button rect: {collapsedRect}");
                Assert.True(collapsedRect.Width > 20 && collapsedRect.Height > 16,
                    $"Expected valid collapsed pill bounds, got {collapsedRect}.");

                // Pause briefly so the initial collapsed state is clearly visible in the recording
                Thread.Sleep(500);

                _output.WriteLine("Expanding IslandOS via real mouse click...");
                HumanInputHelper.HumanClick(collapsedExpandBtn, settleAfterMs: 650);
                HumanInputHelper.AssertProcessResponsive(process, "expand island");

                AutomationElement closeButton = HumanInputHelper.WaitForAutomationId(
                    automation, mainWindow, app.ProcessId, "CloseButton", TimeSpan.FromSeconds(10));
                AutomationElement commandBox = HumanInputHelper.WaitForAutomationId(
                    automation, mainWindow, app.ProcessId, "VoiceAssistantCommandBox", TimeSpan.FromSeconds(10));
                AutomationElement topNav = HumanInputHelper.WaitForAutomationId(
                    automation, mainWindow, app.ProcessId, "TopNav", TimeSpan.FromSeconds(10));

                Rectangle expandedNavRect = topNav.BoundingRectangle;
                _output.WriteLine($"Expanded TopNav rect: {expandedNavRect}");
                Assert.True(expandedNavRect.Width > collapsedRect.Width,
                    $"Expected expanded TopNav width ({expandedNavRect.Width}) to exceed collapsed width ({collapsedRect.Width}).");
                Assert.True(HumanInputHelper.IsVisibleOnScreen(closeButton), "CloseButton should be visible when expanded.");
                Assert.True(HumanInputHelper.IsVisibleOnScreen(commandBox), "VoiceAssistantCommandBox should be visible when expanded.");

                // -----------------------------------------------------------------
                // 2. Cycle through all 11 tabs (primary 5 + overflow 5 + Settings)
                // -----------------------------------------------------------------
                _output.WriteLine("Step 2: Cycling through all 11 tabs...");

                // 2a. Primary 5 tabs
                var primaryTabs = new (string TabId, string LabelId, string ExpectedLabel, string PanelId, string ProbeControlId)[]
                {
                    ("SpotifyTab", "SpotifyTabText", "Media", "MediaPanel", "MediaTitleText"),
                    ("SystemTab", "SystemTabText", "System", "SystemPanel", "SysCpuText"),
                    ("DataGuardTab", "DataGuardTabText", "Guard", "DataGuardPanel", "DataGuardMasterToggle"),
                    ("RecordTab", "RecordTabText", "Record", "RecordPanel", "RecordStartBtn"),
                    ("VoiceTab", "VoiceTabText", "Lola", "VoicePanel", "VoiceDictateBtn")
                };

                foreach (var tab in primaryTabs)
                {
                    _output.WriteLine($"Selecting primary tab: {tab.TabId} ({tab.ExpectedLabel})");
                    AutomationElement tabButton = HumanInputHelper.WaitForAutomationId(
                        automation, mainWindow, app.ProcessId, tab.TabId);
                    HumanInputHelper.HumanClick(tabButton, settleAfterMs: 420);
                    HumanInputHelper.AssertProcessResponsive(process, $"tab {tab.TabId}");

                    VerifyPanelAndActiveLabel(
                        automation, mainWindow, app.ProcessId,
                        tab.PanelId, tab.ProbeControlId,
                        tab.LabelId, tab.ExpectedLabel, isOverflowTab: false);
                }

                // 2b. Overflow 5 tabs (via MoreTabsButton -> MoreTabsFlyout, or direct if unfolded)
                var overflowTabs = new (string DirectTabId, string DirectLabelId, string OverflowMenuItemId, string ExpectedLabel, string PanelId, string ProbeControlId)[]
                {
                    ("CalendarTab", "CalendarTabText", "MoreTabCalendarItem", "Calendar", "CalendarPanel", "CalendarDateText"),
                    ("TasksTab", "TasksTabText", "MoreTabTasksItem", "Tasks", "TasksPanel", "TaskInputBox"),
                    ("ClipboardTab", "ClipboardTabText", "MoreTabClipboardItem", "Clipboard", "ClipboardPanel", "ClipboardHeaderTitle"),
                    ("ShelfTab", "ShelfTabText", "MoreTabShelfItem", "Shelf", "ShelfPanel", "ShelfStatusText"),
                    ("PomodoroTab", "PomodoroTabText", "MoreTabPomodoroItem", "Focus", "PomodoroPanel", "TimerText")
                };

                foreach (var tab in overflowTabs)
                {
                    _output.WriteLine($"Selecting overflow tab: {tab.ExpectedLabel} ({tab.OverflowMenuItemId})");
                    SelectOverflowOrDirectTab(
                        automation, mainWindow, app.ProcessId,
                        tab.DirectTabId, tab.OverflowMenuItemId,
                        tab.ExpectedLabel, tab.ProbeControlId, tab.DirectLabelId);
                    HumanInputHelper.AssertProcessResponsive(process, $"overflow tab {tab.ExpectedLabel}");

                    VerifyPanelAndActiveLabel(
                        automation, mainWindow, app.ProcessId,
                        tab.PanelId, tab.ProbeControlId,
                        tab.DirectLabelId, tab.ExpectedLabel, isOverflowTab: true);
                }

                // 2c. 11th tab: Settings
                _output.WriteLine("Selecting 11th tab: SettingsButton");
                AutomationElement settingsButton = HumanInputHelper.WaitForAutomationId(
                    automation, mainWindow, app.ProcessId, "SettingsButton");
                HumanInputHelper.HumanClick(settingsButton, settleAfterMs: 450);
                HumanInputHelper.AssertProcessResponsive(process, "Settings tab");

                AutomationElement settingsPanel = HumanInputHelper.WaitForAutomationId(
                    automation, mainWindow, app.ProcessId, "SettingsPanel", requireVisible: false);
                Assert.NotNull(settingsPanel);
                AutomationElement pillBtn = HumanInputHelper.WaitForAutomationId(
                    automation, mainWindow, app.ProcessId, "ShellStylePillBtn");
                Assert.True(HumanInputHelper.IsVisibleOnScreen(pillBtn), "SettingsPanel controls should render cleanly.");

                // -----------------------------------------------------------------
                // 3. Test Top Command Bar / calculator interaction
                // -----------------------------------------------------------------
                _output.WriteLine("Step 3: Testing Top Command Bar calculator interaction...");
                commandBox = HumanInputHelper.WaitForAutomationId(
                    automation, mainWindow, app.ProcessId, "VoiceAssistantCommandBox");
                HumanInputHelper.HumanTypeInto(commandBox, "25 * 4", clearExisting: true);

                AutomationElement resultTextEl = HumanInputHelper.WaitForAutomationId(
                    automation, mainWindow, app.ProcessId, "TopCommandResultText", TimeSpan.FromSeconds(5));
                bool gotCalcResult = HumanInputHelper.WaitUntil(
                    () => HumanInputHelper.GetElementText(resultTextEl).Contains("100", StringComparison.Ordinal),
                    TimeSpan.FromSeconds(5));
                Assert.True(gotCalcResult,
                    $"Expected TopCommandResultText to contain '100', actual: '{HumanInputHelper.GetElementText(resultTextEl)}'.");

                // Press Enter to trigger copy/primary action, pause to show feedback, then clear safely via Ctrl+A + Backspace
                // (avoid Escape here because MainWindow's global Escape accelerator can collapse the island once text is empty)
                HumanInputHelper.PressKey(VirtualKeyShort.RETURN, settleAfterMs: 450);
                HumanInputHelper.ClearTextBox(commandBox, settleAfterMs: 250);
                HumanInputHelper.AssertProcessResponsive(process, "top command bar");

                closeButton = HumanInputHelper.WaitForAutomationId(
                    automation, mainWindow, app.ProcessId, "CloseButton", TimeSpan.FromSeconds(5));
                Assert.True(HumanInputHelper.IsVisibleOnScreen(closeButton),
                    "CloseButton should remain visible after Step 3 command bar interaction.");
                Assert.Null(HumanInputHelper.FindByAutomationId(
                    automation, mainWindow, app.ProcessId, "CollapsedExpandButton", requireVisible: true));

                // -----------------------------------------------------------------
                // 4. Test interactive controls in Tasks, Calendar, and Settings
                // -----------------------------------------------------------------
                _output.WriteLine("Step 4a: Testing interactive controls in Tasks...");
                SelectOverflowOrDirectTab(
                    automation, mainWindow, app.ProcessId,
                    "TasksTab", "MoreTabTasksItem",
                    "Tasks", "TaskInputBox", "TasksTabText");
                AutomationElement taskInputBox = HumanInputHelper.WaitForAutomationId(
                    automation, mainWindow, app.ProcessId, "TaskInputBox");
                const string sampleTaskTitle = "UIA E2E Verify Task";
                HumanInputHelper.HumanTypeInto(taskInputBox, sampleTaskTitle, clearExisting: true);
                HumanInputHelper.PressKey(VirtualKeyShort.RETURN, settleAfterMs: 450);

                AutomationElement addedTaskText = HumanInputHelper.WaitForName(
                    automation, mainWindow, app.ProcessId, sampleTaskTitle, timeout: TimeSpan.FromSeconds(5));
                Assert.True(HumanInputHelper.IsVisibleOnScreen(addedTaskText),
                    "Newly added task should appear in TasksListView.");

                // Toggle task completion if its toggle button is discoverable, then delete it cleanly
                AutomationElement toggleTaskBtn = HumanInputHelper.FindByName(
                    automation, mainWindow, app.ProcessId, $"Mark task complete: {sampleTaskTitle}", requireVisible: true);
                if (toggleTaskBtn != null)
                {
                    HumanInputHelper.HumanClick(toggleTaskBtn, settleAfterMs: 350);
                    bool toggled = HumanInputHelper.WaitUntil(
                        () => HumanInputHelper.FindByName(automation, mainWindow, app.ProcessId, $"Mark task incomplete: {sampleTaskTitle}", requireVisible: true) != null,
                        TimeSpan.FromSeconds(2));
                    if (!toggled && HumanInputHelper.TryActivateElementViaUia(toggleTaskBtn))
                    {
                        Thread.Sleep(250);
                    }
                }

                AutomationElement deleteTaskBtn = HumanInputHelper.FindByName(
                    automation, mainWindow, app.ProcessId, $"Delete task: {sampleTaskTitle}", requireVisible: true);
                if (deleteTaskBtn != null)
                {
                    HumanInputHelper.HumanClick(deleteTaskBtn, settleAfterMs: 350);
                    bool deleted = HumanInputHelper.WaitUntil(
                        () => HumanInputHelper.FindByName(automation, mainWindow, app.ProcessId, sampleTaskTitle, requireVisible: true) == null,
                        TimeSpan.FromSeconds(2));
                    if (!deleted && HumanInputHelper.TryActivateElementViaUia(deleteTaskBtn))
                    {
                        Thread.Sleep(250);
                    }
                }
                HumanInputHelper.AssertProcessResponsive(process, "Tasks interactive controls");

                _output.WriteLine("Step 4b: Testing interactive controls in Calendar...");
                SelectOverflowOrDirectTab(
                    automation, mainWindow, app.ProcessId,
                    "CalendarTab", "MoreTabCalendarItem",
                    "Calendar", "CalendarDateText", "CalendarTabText");

                // Switch to Month Grid view and back to Agenda List view
                AutomationElement gridViewBtn = HumanInputHelper.WaitForAutomationId(
                    automation, mainWindow, app.ProcessId, "CalendarGridViewBtn");
                HumanInputHelper.HumanClick(gridViewBtn, settleAfterMs: 400);
                AutomationElement monthHeading = HumanInputHelper.WaitForAutomationId(
                    automation, mainWindow, app.ProcessId, "SingleMonthText", TimeSpan.FromSeconds(5));
                Assert.True(HumanInputHelper.IsVisibleOnScreen(monthHeading), "Month grid heading should be visible.");

                AutomationElement listViewBtn = HumanInputHelper.WaitForAutomationId(
                    automation, mainWindow, app.ProcessId, "CalendarListViewBtn");
                HumanInputHelper.HumanClick(listViewBtn, settleAfterMs: 400);

                // Navigate to next day and back to Today
                AutomationElement dateTextEl = HumanInputHelper.WaitForAutomationId(
                    automation, mainWindow, app.ProcessId, "CalendarDateText");
                string initialDateLabel = HumanInputHelper.GetElementText(dateTextEl);

                AutomationElement nextDayBtn = HumanInputHelper.WaitForName(
                    automation, mainWindow, app.ProcessId, "Next day", ControlType.Button);
                HumanInputHelper.HumanClick(nextDayBtn, settleAfterMs: 350);
                bool dateChanged = HumanInputHelper.WaitUntil(
                    () =>
                    {
                        AutomationElement currentDateEl = HumanInputHelper.FindByAutomationId(
                            automation, mainWindow, app.ProcessId, "CalendarDateText", requireVisible: true) ?? dateTextEl;
                        return !string.Equals(HumanInputHelper.GetElementText(currentDateEl), initialDateLabel, StringComparison.Ordinal);
                    },
                    TimeSpan.FromSeconds(4));
                Assert.True(dateChanged, $"Expected CalendarDateText to change after clicking 'Next day' (remained '{initialDateLabel}').");

                AutomationElement todayBtn = HumanInputHelper.WaitForName(
                    automation, mainWindow, app.ProcessId, "Today", ControlType.Button);
                HumanInputHelper.HumanClick(todayBtn, settleAfterMs: 350);

                // Add a calendar event and verify it renders
                AutomationElement eventTitleBox = HumanInputHelper.WaitForAutomationId(
                    automation, mainWindow, app.ProcessId, "CalendarEventTitleBox");
                AutomationElement eventTimeBox = HumanInputHelper.WaitForAutomationId(
                    automation, mainWindow, app.ProcessId, "CalendarEventTimeBox");
                const string sampleEventTitle = "UIA E2E Standup";
                HumanInputHelper.HumanTypeInto(eventTitleBox, sampleEventTitle, clearExisting: true);
                HumanInputHelper.HumanTypeInto(eventTimeBox, "15:30", clearExisting: true);
                HumanInputHelper.PressKey(VirtualKeyShort.RETURN, settleAfterMs: 450);

                AutomationElement addedEventText = HumanInputHelper.WaitForName(
                    automation, mainWindow, app.ProcessId, sampleEventTitle, timeout: TimeSpan.FromSeconds(5));
                Assert.True(HumanInputHelper.IsVisibleOnScreen(addedEventText),
                    "Newly added calendar event should appear in CalendarListView.");

                AutomationElement deleteEventBtn = HumanInputHelper.FindByName(
                    automation, mainWindow, app.ProcessId, $"Delete event: {sampleEventTitle}", requireVisible: true);
                if (deleteEventBtn != null)
                {
                    HumanInputHelper.HumanClick(deleteEventBtn, settleAfterMs: 350);
                    bool deleted = HumanInputHelper.WaitUntil(
                        () => HumanInputHelper.FindByName(automation, mainWindow, app.ProcessId, sampleEventTitle, requireVisible: true) == null,
                        TimeSpan.FromSeconds(2));
                    if (!deleted && HumanInputHelper.TryActivateElementViaUia(deleteEventBtn))
                    {
                        Thread.Sleep(250);
                    }
                }
                HumanInputHelper.AssertProcessResponsive(process, "Calendar interactive controls");

                _output.WriteLine("Step 4c: Testing interactive controls in Settings...");
                settingsButton = HumanInputHelper.WaitForAutomationId(
                    automation, mainWindow, app.ProcessId, "SettingsButton");
                HumanInputHelper.HumanClick(settingsButton, settleAfterMs: 420);

                AutomationElement notchBtn = HumanInputHelper.WaitForAutomationId(
                    automation, mainWindow, app.ProcessId, "ShellStyleNotchBtn");
                HumanInputHelper.HumanClick(notchBtn, settleAfterMs: 350);
                bool notchSelected = HumanInputHelper.WaitUntil(
                    () => notchBtn.Patterns.SelectionItem.IsSupported && notchBtn.Patterns.SelectionItem.Pattern.IsSelected.Value,
                    TimeSpan.FromSeconds(3));
                Assert.True(notchSelected, "ShellStyleNotchBtn should become selected when clicked.");

                pillBtn = HumanInputHelper.WaitForAutomationId(
                    automation, mainWindow, app.ProcessId, "ShellStylePillBtn");
                HumanInputHelper.HumanClick(pillBtn, settleAfterMs: 350);
                bool pillSelected = HumanInputHelper.WaitUntil(
                    () => pillBtn.Patterns.SelectionItem.IsSupported && pillBtn.Patterns.SelectionItem.Pattern.IsSelected.Value,
                    TimeSpan.FromSeconds(3));
                Assert.True(pillSelected, "ShellStylePillBtn should become selected when restored.");

                // Toggle Global Shortcuts off and back on (match ToggleSwitch button specifically, not its TextBlock label)
                AutomationElement shortcutsToggle = HumanInputHelper.FindByName(
                    automation, mainWindow, app.ProcessId, "Global Shortcuts", ControlType.Button, requireVisible: true);
                if (shortcutsToggle != null && shortcutsToggle.Patterns.Toggle.IsSupported)
                {
                    HumanInputHelper.HumanClick(shortcutsToggle, settleAfterMs: 350);
                    HumanInputHelper.HumanClick(shortcutsToggle, settleAfterMs: 350);
                }
                HumanInputHelper.AssertProcessResponsive(process, "Settings interactive controls");

                // -----------------------------------------------------------------
                // 5. Collapse and re-expand cleanly
                // -----------------------------------------------------------------
                _output.WriteLine("Step 5: Collapsing and re-expanding IslandOS...");
                closeButton = HumanInputHelper.WaitForAutomationId(
                    automation, mainWindow, app.ProcessId, "CloseButton");
                HumanInputHelper.HumanClick(closeButton, settleAfterMs: 650);
                HumanInputHelper.AssertProcessResponsive(process, "collapse island");

                bool collapsedCleanly = HumanInputHelper.WaitUntil(() =>
                    HumanInputHelper.FindByAutomationId(automation, mainWindow, app.ProcessId, "CollapsedExpandButton", requireVisible: true) != null &&
                    HumanInputHelper.FindByAutomationId(automation, mainWindow, app.ProcessId, "CloseButton", requireVisible: true) == null,
                    TimeSpan.FromSeconds(8));
                Assert.True(collapsedCleanly, "Expected IslandOS to transition cleanly back to collapsed state.");

                Thread.Sleep(500);

                // Re-expand
                collapsedExpandBtn = HumanInputHelper.WaitForAutomationId(
                    automation, mainWindow, app.ProcessId, "CollapsedExpandButton");
                HumanInputHelper.HumanClick(collapsedExpandBtn, settleAfterMs: 650);
                HumanInputHelper.AssertProcessResponsive(process, "re-expand island");

                closeButton = HumanInputHelper.WaitForAutomationId(
                    automation, mainWindow, app.ProcessId, "CloseButton", TimeSpan.FromSeconds(8));
                Assert.True(HumanInputHelper.IsVisibleOnScreen(closeButton),
                    "CloseButton should be visible after re-expanding.");

                // Final clean collapse
                HumanInputHelper.HumanClick(closeButton, settleAfterMs: 500);
                HumanInputHelper.AssertProcessResponsive(process, "final collapse");
                _output.WriteLine("All UIA E2E interactions completed cleanly!");
            }
            finally
            {
                CloseApplicationCleanly(app);
            }

            // -----------------------------------------------------------------
            // 6. Assert zero errors/exceptions in islandos.log and no crash.log
            // -----------------------------------------------------------------
            _output.WriteLine("Step 6: Verifying logs...");
            Assert.False(File.Exists(crashLogPath),
                $"crash.log was generated during the UIA E2E run: {(File.Exists(crashLogPath) ? File.ReadAllText(crashLogPath) : "")}");

            Assert.True(File.Exists(islandLogPath),
                $"Expected islandos.log to exist at '{islandLogPath}'.");

            string islandLogContent = File.ReadAllText(islandLogPath);
            _output.WriteLine($"--- islandos.log ({islandLogContent.Length} chars) ---");
            _output.WriteLine(islandLogContent);
            Assert.False(ErrorLogPattern.IsMatch(islandLogContent),
                $"islandos.log contained error/exception entries:\n{islandLogContent}");

            if (File.Exists(launchLogPath))
            {
                string launchLogContent = File.ReadAllText(launchLogPath);
                _output.WriteLine($"--- launch.log ({launchLogContent.Length} chars) ---");
                _output.WriteLine(launchLogContent);
                Assert.False(ErrorLogPattern.IsMatch(launchLogContent),
                    $"launch.log contained error/exception entries:\n{launchLogContent}");
            }
        }

        private void SelectOverflowOrDirectTab(
            UIA3Automation automation,
            Window mainWindow,
            int processId,
            string directTabId,
            string overflowMenuItemId,
            string expectedLabel,
            string probeControlId,
            string directLabelId)
        {
            AutomationElement directTab = HumanInputHelper.FindByAutomationId(
                automation, mainWindow, processId, directTabId, requireVisible: true);
            if (directTab != null)
            {
                HumanInputHelper.HumanClick(directTab, settleAfterMs: 420);
                return;
            }

            bool IsTargetTabActive()
            {
                if (HumanInputHelper.FindByAutomationId(automation, mainWindow, processId, probeControlId, requireVisible: true) != null)
                {
                    return true;
                }

                AutomationElement overflowLabel = HumanInputHelper.FindByAutomationId(
                    automation, mainWindow, processId, "MoreTabsActiveLabel", requireVisible: true);
                if (overflowLabel != null &&
                    string.Equals(HumanInputHelper.GetElementText(overflowLabel).Trim(), expectedLabel, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                AutomationElement directLabel = HumanInputHelper.FindByAutomationId(
                    automation, mainWindow, processId, directLabelId, requireVisible: true);
                return directLabel != null &&
                       string.Equals(HumanInputHelper.GetElementText(directLabel).Trim(), expectedLabel, StringComparison.OrdinalIgnoreCase);
            }

            // Try up to 3 attempts so hover-to-open (260ms), hover-to-close (220ms), or MenuFlyout
            // open-animation timing never leaves the previous overflow tab active.
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                AutomationElement menuItem = HumanInputHelper.FindByAutomationId(
                    automation, mainWindow, processId, overflowMenuItemId, requireVisible: true);

                if (menuItem == null)
                {
                    AutomationElement moreButton = HumanInputHelper.WaitForAutomationId(
                        automation, mainWindow, processId, "MoreTabsButton");
                    HumanInputHelper.EnsureElementInView(moreButton);
                    Point moreTarget = HumanInputHelper.GetClickableCenter(moreButton);

                    // Move briskly (< 260ms hover-open dwell) and click immediately so click opens
                    // the flyout with _moreTabsOpenedByHover = false without a slow UIA scan in between.
                    HumanInputHelper.SmoothMoveTo(moreTarget, totalDurationMs: 90);
                    HumanInputHelper.ClickAt(moreTarget, hoverBeforeClickMs: 25, holdMs: 45, settleAfterMs: 380);

                    bool appeared = HumanInputHelper.WaitUntil(
                        () => HumanInputHelper.FindByAutomationId(automation, mainWindow, processId, overflowMenuItemId, requireVisible: true) != null,
                        TimeSpan.FromSeconds(3));
                    if (appeared)
                    {
                        // Allow WinUI 3 MenuFlyout entrance animation to settle before reading final bounds.
                        Thread.Sleep(150);
                        menuItem = HumanInputHelper.FindByAutomationId(
                            automation, mainWindow, processId, overflowMenuItemId, requireVisible: true);
                    }
                }

                if (menuItem != null)
                {
                    // Re-query settled coordinates and perform a smooth human move + realistic click.
                    HumanInputHelper.HumanClick(menuItem, settleAfterMs: 450, moveDurationMs: 95);

                    if (HumanInputHelper.WaitUntil(IsTargetTabActive, TimeSpan.FromSeconds(2.0)))
                    {
                        return;
                    }

                    // If the WinUI 3 MenuFlyout popup ignored the synthetic click and stayed open,
                    // retry via UIA Invoke/Toggle pattern on the still-open menu item before dismissing.
                    AutomationElement stillOpenItem = HumanInputHelper.FindByAutomationId(
                        automation, mainWindow, processId, overflowMenuItemId, requireVisible: true);
                    if (stillOpenItem != null && HumanInputHelper.TryActivateElementViaUia(stillOpenItem))
                    {
                        Thread.Sleep(350);
                        if (HumanInputHelper.WaitUntil(IsTargetTabActive, TimeSpan.FromSeconds(2.0)))
                        {
                            _output.WriteLine(
                                $"Overflow tab '{expectedLabel}' ({overflowMenuItemId}) activated via UIA fallback on attempt {attempt}.");
                            return;
                        }
                    }

                    _output.WriteLine(
                        $"Overflow tab '{expectedLabel}' ({overflowMenuItemId}) did not activate on attempt {attempt}. " +
                        HumanInputHelper.DescribeUiState(automation, mainWindow, processId));
                }
                else
                {
                    _output.WriteLine(
                        $"Could not find '{overflowMenuItemId}' after opening MoreTabsFlyout on attempt {attempt}. " +
                        HumanInputHelper.DescribeUiState(automation, mainWindow, processId));
                }

                // Reset flyout & cursor away from MoreTabsButton before retrying without pressing Escape
                // (Escape can collapse the island if the MenuFlyout already auto-closed).
                // Clicking VoiceAssistantCommandBox safely light-dismisses any open MenuFlyout while keeping IslandOS expanded.
                AutomationElement neutralTarget = HumanInputHelper.FindByAutomationId(
                    automation, mainWindow, processId, "VoiceAssistantCommandBox", requireVisible: true);
                if (neutralTarget != null)
                {
                    if (HumanInputHelper.FindByAutomationId(automation, mainWindow, processId, overflowMenuItemId, requireVisible: true) != null)
                    {
                        HumanInputHelper.HumanClick(neutralTarget, settleAfterMs: 200, moveDurationMs: 80);
                    }
                    else
                    {
                        HumanInputHelper.SmoothMoveTo(HumanInputHelper.GetClickableCenter(neutralTarget), totalDurationMs: 80);
                    }
                }

                Thread.Sleep(300);
            }

            throw new TimeoutException(
                $"Could not open MoreTabsFlyout and activate '{expectedLabel}' ({overflowMenuItemId}) after 3 attempts. " +
                HumanInputHelper.DescribeUiState(automation, mainWindow, processId));
        }

        private void VerifyPanelAndActiveLabel(
            UIA3Automation automation,
            Window mainWindow,
            int processId,
            string panelId,
            string probeControlId,
            string directLabelId,
            string expectedLabel,
            bool isOverflowTab)
        {
            AutomationElement probe = HumanInputHelper.WaitForAutomationId(
                automation, mainWindow, processId, probeControlId, TimeSpan.FromSeconds(8));
            Assert.True(HumanInputHelper.IsVisibleOnScreen(probe),
                $"Expected panel '{panelId}' probe control '{probeControlId}' to be visible on screen.");

            bool labelVisible = HumanInputHelper.WaitUntil(() =>
            {
                if (isOverflowTab)
                {
                    AutomationElement overflowLabel = HumanInputHelper.FindByAutomationId(
                        automation, mainWindow, processId, "MoreTabsActiveLabel", requireVisible: true);
                    if (overflowLabel != null &&
                        string.Equals(HumanInputHelper.GetElementText(overflowLabel).Trim(), expectedLabel, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }

                AutomationElement directLabel = HumanInputHelper.FindByAutomationId(
                    automation, mainWindow, processId, directLabelId, requireVisible: true);
                return directLabel != null &&
                       string.Equals(HumanInputHelper.GetElementText(directLabel).Trim(), expectedLabel, StringComparison.OrdinalIgnoreCase);
            }, TimeSpan.FromSeconds(4));

            Assert.True(labelVisible,
                $"Expected active tab label '{expectedLabel}' to be visible for panel '{panelId}'.");
        }

        private static Window WaitForMainWindow(Application app, UIA3Automation automation, TimeSpan timeout)
        {
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < timeout)
            {
                try
                {
                    Window win = app.GetMainWindow(automation, TimeSpan.FromSeconds(2));
                    if (win != null)
                    {
                        return win;
                    }
                }
                catch
                {
                    // Retry while WinUI 3 initializes its window handle.
                }

                try
                {
                    AutomationElement desktop = automation.GetDesktop();
                    AutomationElement candidate = desktop.FindFirstChild(cf =>
                        cf.ByProcessId(app.ProcessId).And(cf.ByName("IslandOS")));
                    if (candidate != null)
                    {
                        return candidate.AsWindow();
                    }
                }
                catch
                {
                    // Retry while window is created.
                }

                Thread.Sleep(250);
            }

            throw new TimeoutException($"Timed out after {timeout.TotalSeconds:F0}s waiting for IslandOS main window.");
        }

        private static string ResolveIslandOsExecutablePath()
        {
            string envPath = Environment.GetEnvironmentVariable("ISLANDOS_EXE_PATH");
            if (!string.IsNullOrWhiteSpace(envPath) && File.Exists(envPath))
            {
                return Path.GetFullPath(envPath);
            }

            string repoRoot = FindRepoRoot();
            var candidates = new[]
            {
                Path.Combine(repoRoot, "IslandOS-Release", "IslandOS.exe"),
                Path.Combine(repoRoot, "IslandOS.UI", "publish", "IslandOS.exe"),
                Path.Combine(repoRoot, "IslandOS.UI", "bin", "x64", "Release", "net8.0-windows10.0.19041.0", "win-x64", "IslandOS.exe"),
                Path.Combine(repoRoot, "IslandOS.UI", "bin", "x64", "Debug", "net8.0-windows10.0.19041.0", "win-x64", "IslandOS.exe")
            };

            foreach (string candidate in candidates)
            {
                if (File.Exists(candidate))
                {
                    return Path.GetFullPath(candidate);
                }
            }

            throw new FileNotFoundException(
                "Could not locate IslandOS.exe. Set ISLANDOS_EXE_PATH or build IslandOS-Release\\IslandOS.exe first. Checked: " +
                string.Join(", ", candidates));
        }

        private static string FindRepoRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                if (Directory.Exists(Path.Combine(dir.FullName, "IslandOS.UI")))
                {
                    return dir.FullName;
                }
                dir = dir.Parent;
            }

            return Environment.CurrentDirectory;
        }

        private static void TerminateExistingIslandOsProcesses()
        {
            foreach (Process proc in Process.GetProcessesByName("IslandOS"))
            {
                try
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(3000);
                }
                catch
                {
                    // Best-effort cleanup.
                }
                finally
                {
                    proc.Dispose();
                }
            }
        }

        private static void CloseApplicationCleanly(Application app)
        {
            if (app == null)
            {
                return;
            }

            try
            {
                if (!app.HasExited)
                {
                    app.Close();
                    if (!app.WaitWhileBusy(TimeSpan.FromSeconds(3)))
                    {
                        Thread.Sleep(300);
                    }
                }
            }
            catch
            {
                // Fall back to Kill below if still running.
            }

            try
            {
                if (!app.HasExited)
                {
                    app.Kill();
                }
            }
            catch
            {
                // Process may have already exited.
            }
            finally
            {
                app.Dispose();
            }
        }

        private static void DeleteLogFileIfExists(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
                // Ignore if locked or already removed.
            }
        }
    }
}
