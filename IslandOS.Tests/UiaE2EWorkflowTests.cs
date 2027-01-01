using System;
using System.IO;
using System.Text.RegularExpressions;
using Xunit;

namespace IslandOS.Tests
{
    public class UiaE2EWorkflowTests
    {
        private static string FindRepoRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                if (Directory.Exists(Path.Combine(dir.FullName, "IslandOS.UI")) &&
                    Directory.Exists(Path.Combine(dir.FullName, ".github")))
                {
                    return dir.FullName;
                }
                dir = dir.Parent;
            }

            throw new DirectoryNotFoundException("Could not locate repository root.");
        }

        [Fact]
        public void MainWindowXaml_DefinesAllAutomationIdsReferencedByUiaE2ETests()
        {
            string repoRoot = FindRepoRoot();
            string xamlPath = Path.Combine(repoRoot, "IslandOS.UI", "MainWindow.xaml");
            string xaml = File.ReadAllText(xamlPath);

            string[] requiredIds =
            {
                "CollapsedExpandButton",
                "CloseButton",
                "TopNav",
                "VoiceAssistantCommandBox",
                "TopCommandResultText",
                "SpotifyTab", "SpotifyTabText", "MediaPanel", "MediaTitleText",
                "SystemTab", "SystemTabText", "SystemPanel", "SysCpuText",
                "DataGuardTab", "DataGuardTabText", "DataGuardPanel", "DataGuardMasterToggle",
                "RecordTab", "RecordTabText", "RecordPanel", "RecordStartBtn",
                "VoiceTab", "VoiceTabText", "VoicePanel", "VoiceDictateBtn",
                "MoreTabsButton", "MoreTabsActiveLabel",
                "CalendarTab", "CalendarTabText", "MoreTabCalendarItem", "CalendarPanel", "CalendarDateText",
                "CalendarGridViewBtn", "CalendarListViewBtn", "SingleMonthText", "CalendarEventTitleBox", "CalendarEventTimeBox",
                "TasksTab", "TasksTabText", "MoreTabTasksItem", "TasksPanel", "TaskInputBox",
                "ClipboardTab", "ClipboardTabText", "MoreTabClipboardItem", "ClipboardPanel", "ClipboardHeaderTitle",
                "ShelfTab", "ShelfTabText", "MoreTabShelfItem", "ShelfPanel", "ShelfStatusText",
                "PomodoroTab", "PomodoroTabText", "MoreTabPomodoroItem", "PomodoroPanel", "TimerText",
                "SettingsButton", "SettingsPanel", "ShellStylePillBtn", "ShellStyleNotchBtn"
            };

            foreach (string id in requiredIds)
            {
                bool exists = Regex.IsMatch(
                    xaml,
                    $@"x:Name=""{Regex.Escape(id)}""|AutomationProperties\.AutomationId=""{Regex.Escape(id)}""");
                Assert.True(exists, $"Expected MainWindow.xaml to define x:Name or AutomationId '{id}' for UIA E2E tests.");
            }
        }

        [Fact]
        public void BuildWorkflow_IncludesUiaE2EVideoRecordingArtifactUploadAndOptionalTelegramDelivery()
        {
            string repoRoot = FindRepoRoot();
            string workflowPath = Path.Combine(repoRoot, ".github", "workflows", "build.yml");
            string yaml = File.ReadAllText(workflowPath);

            Assert.Contains("Run UIA E2E Tests with Video Recording", yaml, StringComparison.Ordinal);
            Assert.Contains("IslandOS.UI.E2ETests/IslandOS.UI.E2ETests.csproj", yaml, StringComparison.Ordinal);
            Assert.Contains("-f gdigrab -framerate 15 -i desktop", yaml, StringComparison.Ordinal);
            Assert.Contains("StandardInput.WriteLine(\"q\")", yaml, StringComparison.Ordinal);
            Assert.Contains("Upload UIA E2E Video and Logs", yaml, StringComparison.Ordinal);
            Assert.Contains("if: always()", yaml, StringComparison.Ordinal);
            Assert.Contains("Send UIA E2E Video to Telegram (Optional)", yaml, StringComparison.Ordinal);
            Assert.Contains("secrets.TELEGRAM_BOT_TOKEN", yaml, StringComparison.Ordinal);
            Assert.Contains("secrets.TELEGRAM_CHAT_ID", yaml, StringComparison.Ordinal);
            Assert.Contains("https://api.telegram.org/bot", yaml, StringComparison.Ordinal);
            Assert.Contains("/sendVideo", yaml, StringComparison.Ordinal);
        }

        [Fact]
        public void BuildWorkflow_TelegramDeliveryStepParsesJsonOutcomeNonBlockinglyWithoutLoggingSecrets()
        {
            string repoRoot = FindRepoRoot();
            string workflowPath = Path.Combine(repoRoot, ".github", "workflows", "build.yml");
            string yaml = File.ReadAllText(workflowPath);

            const string stepHeader = "- name: Send UIA E2E Video to Telegram (Optional)";
            int startIndex = yaml.IndexOf(stepHeader, StringComparison.Ordinal);
            Assert.True(startIndex >= 0, $"Expected '{stepHeader}' in build.yml.");

            int nextStepIndex = yaml.IndexOf("\n    - name:", startIndex + stepHeader.Length, StringComparison.Ordinal);
            string telegramStep = nextStepIndex >= 0
                ? yaml.Substring(startIndex, nextStepIndex - startIndex)
                : yaml.Substring(startIndex);

            Assert.Contains("curl.exe -sS", telegramStep, StringComparison.Ordinal);
            Assert.DoesNotContain("curl.exe -v", telegramStep, StringComparison.Ordinal);
            Assert.DoesNotContain("--verbose", telegramStep, StringComparison.Ordinal);

            Assert.Contains("try {", telegramStep, StringComparison.Ordinal);
            Assert.Contains("ConvertFrom-Json", telegramStep, StringComparison.Ordinal);
            Assert.Contains("} catch {", telegramStep, StringComparison.Ordinal);
            Assert.Contains("$parsed.ok -eq $true", telegramStep, StringComparison.Ordinal);
            Assert.Contains("$parsed.result.message_id", telegramStep, StringComparison.Ordinal);
            Assert.Contains("$parsed.error_code", telegramStep, StringComparison.Ordinal);
            Assert.Contains("$parsed.description", telegramStep, StringComparison.Ordinal);

            int okBranchIndex = telegramStep.IndexOf("$parsed.ok -eq $true", StringComparison.Ordinal);
            string errorBranch = telegramStep.Substring(okBranchIndex);
            Assert.Contains("exit 0", errorBranch, StringComparison.Ordinal);
            Assert.DoesNotContain("exit 1", telegramStep, StringComparison.Ordinal);

            foreach (string rawLine in telegramStep.Split('\n'))
            {
                string line = rawLine.Trim();
                if (line.StartsWith("Write-Host", StringComparison.Ordinal))
                {
                    Assert.DoesNotContain("$env:TELEGRAM_BOT_TOKEN", line, StringComparison.Ordinal);
                    Assert.DoesNotContain("$env:TELEGRAM_CHAT_ID", line, StringComparison.Ordinal);
                    Assert.DoesNotContain("https://api.telegram.org/bot", line, StringComparison.Ordinal);
                }
            }
        }
    }
}
