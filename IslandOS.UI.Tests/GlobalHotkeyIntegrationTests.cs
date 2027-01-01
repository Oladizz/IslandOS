using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace IslandOS.UI.Tests
{
    public class GlobalHotkeyIntegrationTests
    {
        private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";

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

        [Fact]
        public void GlobalHotkeyManager_UsesSetLastErrorAndSystem32SearchPath()
        {
            string repoRoot = Path.GetDirectoryName(Path.GetDirectoryName(LocateUiFile("MainWindow.xaml")));
            string source = File.ReadAllText(Path.Combine(repoRoot, "IslandOS.AppCore", "GlobalHotkeyManager.cs"));

            Assert.Contains("EntryPoint = \"RegisterHotKey\", SetLastError = true", source, StringComparison.Ordinal);
            Assert.Contains("EntryPoint = \"UnregisterHotKey\", SetLastError = true", source, StringComparison.Ordinal);
            Assert.Contains("Marshal.GetLastWin32Error()", source, StringComparison.Ordinal);

            int searchPathCount = Regex.Matches(source, @"DefaultDllImportSearchPaths\(DllImportSearchPath\.System32\)").Count;
            Assert.Equal(2, searchPathCount);
        }

        [Fact]
        public void MainWindowCodeBehind_DelegatesAllHotkeyRegistrationToGlobalHotkeyManager()
        {
            string source = File.ReadAllText(LocateUiFile("MainWindow.xaml.cs"));

            Assert.DoesNotContain("extern bool RegisterHotKey", source, StringComparison.Ordinal);
            Assert.DoesNotContain("extern bool UnregisterHotKey", source, StringComparison.Ordinal);
            Assert.DoesNotContain("RegisterHotKey(_hwnd", source, StringComparison.Ordinal);
            Assert.DoesNotContain("UnregisterHotKey(_hwnd", source, StringComparison.Ordinal);

            Assert.Contains("_hotkeyManager.AttachWindow(_hwnd);", source, StringComparison.Ordinal);
            Assert.Contains("_hotkeyManager.ApplySettings(doc?.Hotkeys);", source, StringComparison.Ordinal);
            Assert.Contains("_hotkeyManager.SetRecordingSessionActive(true);", source, StringComparison.Ordinal);
            Assert.Contains("_hotkeyManager.SetRecordingSessionActive(false);", source, StringComparison.Ordinal);
            Assert.Contains("_hotkeyManager.UnregisterAll();", source, StringComparison.Ordinal);
        }

        [Fact]
        public void MainWindowXaml_DefinesShortcutsSettingsSectionAndDynamicVoiceItem()
        {
            var doc = XDocument.Load(LocateUiFile("MainWindow.xaml"));

            XElement FindByName(string xName) => doc.Descendants()
                .FirstOrDefault(e => e.Attribute(XamlNs + "Name")?.Value == xName);

            Assert.NotNull(FindByName("GlobalHotkeysToggle"));
            Assert.NotNull(FindByName("HotkeyStatusBanner"));
            Assert.NotNull(FindByName("HotkeyStatusText"));
            Assert.NotNull(FindByName("HotkeyRowsPanel"));
            Assert.NotNull(FindByName("ResetHotkeysBtn"));
            Assert.NotNull(FindByName("VoiceTriggerHotkeyOnlyItem"));
        }
    }
}
