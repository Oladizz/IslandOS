using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Xunit;

namespace IslandOS.UI.Tests
{
    public class GlobalHotkeyManagerTests
    {
        private sealed class FakeHotkeyBackend : IGlobalHotkeyBackend
        {
            public List<(IntPtr Hwnd, int Id, uint Modifiers, uint Vk)> RegisterCalls { get; } = new();
            public List<(IntPtr Hwnd, int Id)> UnregisterCalls { get; } = new();
            public HashSet<int> FailingIds { get; } = new();
            public HashSet<int> ThrowingIds { get; } = new();

            public bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk)
            {
                RegisterCalls.Add((hWnd, id, fsModifiers, vk));
                if (ThrowingIds.Contains(id))
                {
                    throw new InvalidOperationException($"Simulated backend error for hotkey {id}");
                }
                return !FailingIds.Contains(id);
            }

            public bool UnregisterHotKey(IntPtr hWnd, int id)
            {
                UnregisterCalls.Add((hWnd, id));
                if (ThrowingIds.Contains(id))
                {
                    throw new InvalidOperationException($"Simulated unregister error for hotkey {id}");
                }
                return true;
            }
        }

        private static string LocateUiFile(string fileName)
        {
            string dir = AppContext.BaseDirectory;
            while (!string.IsNullOrEmpty(dir))
            {
                string candidate = Path.Combine(dir, "IslandOS.UI", fileName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
                dir = Path.GetDirectoryName(dir);
            }

            throw new FileNotFoundException($"Could not locate IslandOS.UI/{fileName}");
        }

        [Fact]
        public void RegisterStartupHotkeys_RegistersOnlyFourAlwaysOnShortcuts_AndLeavesCtrlShiftVAndRecordingKeysUnbound()
        {
            var backend = new FakeHotkeyBackend();
            var manager = new GlobalHotkeyManager(backend);
            var hwnd = new IntPtr(0x1234);

            var conflicts = manager.RegisterStartupHotkeys(hwnd);

            Assert.Empty(conflicts);
            Assert.Equal(4, backend.RegisterCalls.Count);

            // Exactly Win+Shift+I (1), Ctrl+Shift+R (2), Ctrl+Shift+Space (8), Win+Shift+L (9)
            Assert.Contains(backend.RegisterCalls, c => c.Id == 1 && c.Modifiers == 0x000C && c.Vk == 0x49);
            Assert.Contains(backend.RegisterCalls, c => c.Id == 2 && c.Modifiers == 0x0006 && c.Vk == 0x52);
            Assert.Contains(backend.RegisterCalls, c => c.Id == 8 && c.Modifiers == 0x0006 && c.Vk == 0x20);
            Assert.Contains(backend.RegisterCalls, c => c.Id == 9 && c.Modifiers == 0x000C && c.Vk == 0x4C);

            // Ctrl+Shift+V (0x0006, 0x56) is never registered
            Assert.DoesNotContain(backend.RegisterCalls, c => c.Modifiers == 0x0006 && c.Vk == 0x56);

            // Recording-only IDs 3..7 are NOT registered while idle
            for (int recordingId = 3; recordingId <= 7; recordingId++)
            {
                Assert.DoesNotContain(backend.RegisterCalls, c => c.Id == recordingId);
            }

            var snapshot = manager.GetSnapshot();
            Assert.Equal(9, snapshot.Count);
            Assert.Equal(4, snapshot.Count(s => s.Status == HotkeyRegistrationStatus.Active));
            Assert.Equal(5, snapshot.Count(s => s.Status == HotkeyRegistrationStatus.WhileRecording));
            Assert.Contains(snapshot, s => s.KeyGesture == "Win+Shift+I" && s.StatusLabel == "Active" && s.ScopeLabel == "Global");
            Assert.Contains(snapshot, s => s.KeyGesture == "Win+Shift+L" && s.StatusLabel == "Active" && s.ScopeLabel == "Global");
            Assert.DoesNotContain(snapshot, s => s.KeyGesture == "Ctrl+Shift+V");
        }

        [Fact]
        public void RecordingLifecycle_RegistersFiveShortcutsOnStart_AndUnregistersCleanlyOnStop()
        {
            var backend = new FakeHotkeyBackend();
            var manager = new GlobalHotkeyManager(backend);
            var hwnd = new IntPtr(0x5678);

            manager.RegisterStartupHotkeys(hwnd);
            backend.RegisterCalls.Clear();

            var recordingConflicts = manager.RegisterRecordingHotkeys(hwnd);

            Assert.Empty(recordingConflicts);
            Assert.True(manager.IsRecordingScopeActive);
            Assert.Equal(5, backend.RegisterCalls.Count);
            Assert.Contains(backend.RegisterCalls, c => c.Id == 3 && c.Modifiers == 0x0006 && c.Vk == 0x50); // Ctrl+Shift+P
            Assert.Contains(backend.RegisterCalls, c => c.Id == 4 && c.Modifiers == 0x0006 && c.Vk == 0x4D); // Ctrl+Shift+M
            Assert.Contains(backend.RegisterCalls, c => c.Id == 5 && c.Modifiers == 0x0006 && c.Vk == 0x4E); // Ctrl+Shift+N
            Assert.Contains(backend.RegisterCalls, c => c.Id == 6 && c.Modifiers == 0x0006 && c.Vk == 0x43); // Ctrl+Shift+C
            Assert.Contains(backend.RegisterCalls, c => c.Id == 7 && c.Modifiers == 0x0006 && c.Vk == 0x41); // Ctrl+Shift+A

            var activeSnapshot = manager.GetSnapshot();
            Assert.All(activeSnapshot, s => Assert.Equal(HotkeyRegistrationStatus.Active, s.Status));
            Assert.Equal(9, manager.RegisteredIds.Count);

            // Stopping recording releases only the 5 recording-only hotkeys
            manager.UnregisterRecordingHotkeys(hwnd);

            Assert.False(manager.IsRecordingScopeActive);
            Assert.Equal(5, backend.UnregisterCalls.Count);
            for (int recordingId = 3; recordingId <= 7; recordingId++)
            {
                Assert.Contains(backend.UnregisterCalls, c => c.Id == recordingId);
            }
            Assert.Equal(4, manager.RegisteredIds.Count);
            Assert.True(manager.IsRegistered(HotkeyAction.ToggleIsland));
            Assert.True(manager.IsRegistered(HotkeyAction.ToggleRecording));
            Assert.True(manager.IsRegistered(HotkeyAction.VoiceTyping));
            Assert.True(manager.IsRegistered(HotkeyAction.VoiceAssistant));

            var idleSnapshot = manager.GetSnapshot();
            Assert.Equal(4, idleSnapshot.Count(s => s.Status == HotkeyRegistrationStatus.Active));
            Assert.Equal(5, idleSnapshot.Count(s => s.Status == HotkeyRegistrationStatus.WhileRecording));
        }

        [Fact]
        public void ConflictRecording_MarksConflictingActionAsConflict_AndFormatsConciseWarning()
        {
            var backend = new FakeHotkeyBackend();
            backend.FailingIds.Add((int)HotkeyAction.VoiceAssistant); // Win+Shift+L held by another app
            var manager = new GlobalHotkeyManager(backend);
            var hwnd = new IntPtr(0x9999);

            var startupConflicts = manager.RegisterStartupHotkeys(hwnd);

            var conflict = Assert.Single(startupConflicts);
            Assert.Equal(HotkeyAction.VoiceAssistant, conflict.Action);
            Assert.Equal("Win+Shift+L", conflict.KeyGesture);
            Assert.Equal(HotkeyRegistrationStatus.Conflict, conflict.Status);
            Assert.Equal("Conflict", conflict.StatusLabel);
            Assert.False(manager.IsRegistered(HotkeyAction.VoiceAssistant));

            // Other 3 startup shortcuts remain active
            Assert.True(manager.IsRegistered(HotkeyAction.ToggleIsland));
            Assert.True(manager.IsRegistered(HotkeyAction.ToggleRecording));
            Assert.True(manager.IsRegistered(HotkeyAction.VoiceTyping));

            string warningBody = GlobalHotkeyManager.FormatConflictWarningBody(startupConflicts);
            Assert.Contains("Win+Shift+L", warningBody);
            Assert.Contains("Lola Assistant", warningBody);
            Assert.DoesNotContain("failed", warningBody, StringComparison.OrdinalIgnoreCase);

            // Recording hotkey conflict also marks Conflict without blocking other recording keys
            backend.FailingIds.Add((int)HotkeyAction.PauseResumeRecording);
            var recConflicts = manager.RegisterRecordingHotkeys(hwnd);
            var recConflict = Assert.Single(recConflicts);
            Assert.Equal(HotkeyAction.PauseResumeRecording, recConflict.Action);
            Assert.Equal(HotkeyRegistrationStatus.Conflict, recConflict.Status);
            Assert.True(manager.IsRegistered(HotkeyAction.ToggleRecordingMic));

            // Stopping recording clears transient recording conflict back to WhileRecording
            manager.UnregisterRecordingHotkeys(hwnd);
            var pauseEntry = manager.GetSnapshot().Single(s => s.Action == HotkeyAction.PauseResumeRecording);
            Assert.Equal(HotkeyRegistrationStatus.WhileRecording, pauseEntry.Status);
        }

        [Fact]
        public void UnregisterAll_ReleasesAllActiveHotkeysIdempotently()
        {
            var backend = new FakeHotkeyBackend();
            var manager = new GlobalHotkeyManager(backend);
            var hwnd = new IntPtr(0x2222);

            manager.RegisterStartupHotkeys(hwnd);
            manager.RegisterRecordingHotkeys(hwnd);
            Assert.Equal(9, manager.RegisteredIds.Count);

            manager.UnregisterAll(hwnd);
            Assert.Empty(manager.RegisteredIds);
            Assert.Equal(9, backend.UnregisterCalls.Count);

            // Second call is an idempotent no-op
            manager.UnregisterAll(hwnd);
            Assert.Equal(9, backend.UnregisterCalls.Count);
        }

        [Fact]
        public void BackendExceptions_DoNotCrashStartupRecordingOrCleanup()
        {
            var backend = new FakeHotkeyBackend();
            backend.ThrowingIds.Add((int)HotkeyAction.ToggleRecording);
            var manager = new GlobalHotkeyManager(backend);
            var hwnd = new IntPtr(0x3333);

            var conflicts = manager.RegisterStartupHotkeys(hwnd);
            Assert.Single(conflicts);
            Assert.Equal(HotkeyAction.ToggleRecording, conflicts[0].Action);
            Assert.Equal(HotkeyRegistrationStatus.Conflict, conflicts[0].Status);

            var ex = Record.Exception(() => manager.UnregisterAll(hwnd));
            Assert.Null(ex);
        }

        [Fact]
        public void ZeroWindowHandle_DoesNotCallBackendOrThrow()
        {
            var backend = new FakeHotkeyBackend();
            var manager = new GlobalHotkeyManager(backend);

            Assert.Empty(manager.RegisterStartupHotkeys(IntPtr.Zero));
            Assert.Empty(manager.RegisterRecordingHotkeys(IntPtr.Zero));
            manager.UnregisterRecordingHotkeys(IntPtr.Zero);
            manager.UnregisterAll(IntPtr.Zero);

            Assert.Empty(backend.RegisterCalls);
            Assert.Empty(backend.UnregisterCalls);
        }

        [Fact]
        public void MainWindowXamlAndCodeBehind_ExposeShortcutsCardAndUpdatedLolaTooltip()
        {
            string xamlPath = LocateUiFile("MainWindow.xaml");
            string csPath = LocateUiFile("MainWindow.xaml.cs");
            string xamlText = File.ReadAllText(xamlPath);
            string csText = File.ReadAllText(csPath);

            var doc = XDocument.Parse(xamlText);
            XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";

            var settingsPanel = doc.Descendants().FirstOrDefault(e => e.Attribute(x + "Name")?.Value == "SettingsPanel");
            Assert.NotNull(settingsPanel);
            Assert.NotNull(settingsPanel.Descendants().FirstOrDefault(e => e.Attribute(x + "Name")?.Value == "KeyboardShortcutsCard"));
            Assert.NotNull(settingsPanel.Descendants().FirstOrDefault(e => e.Attribute(x + "Name")?.Value == "HotkeysSummaryText"));
            Assert.NotNull(settingsPanel.Descendants().FirstOrDefault(e => e.Attribute(x + "Name")?.Value == "KeyboardShortcutsList"));

            var askLolaBtn = doc.Descendants().FirstOrDefault(e => e.Attribute(x + "Name")?.Value == "VoiceAskAssistantBtn");
            Assert.NotNull(askLolaBtn);
            var tooltipAttr = askLolaBtn.Attributes().FirstOrDefault(a => a.Name.LocalName == "ToolTipService.ToolTip");
            Assert.NotNull(tooltipAttr);
            Assert.Equal("Win+Shift+L", tooltipAttr.Value);

            Assert.DoesNotContain("Ctrl+Shift+V", xamlText, StringComparison.Ordinal);
            Assert.DoesNotContain("Ctrl+Shift+V", csText, StringComparison.Ordinal);
            Assert.Contains("_hotkeyManager.RegisterStartupHotkeys(_hwnd)", csText, StringComparison.Ordinal);
            Assert.Contains("_hotkeyManager.RegisterRecordingHotkeys(_hwnd)", csText, StringComparison.Ordinal);
            Assert.Contains("_hotkeyManager.UnregisterRecordingHotkeys(_hwnd)", csText, StringComparison.Ordinal);
            Assert.Contains("_hotkeyManager.UnregisterAll(_hwnd)", csText, StringComparison.Ordinal);
        }
    }
}
