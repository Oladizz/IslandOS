using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using IslandOS.UI;
using Xunit;

namespace IslandOS.Tests
{
    public class GlobalHotkeyManagerTests
    {
        private sealed class FakeHotkeyBackend : IGlobalHotkeyNativeBackend
        {
            public sealed record RegisterCall(IntPtr Hwnd, int Id, uint Modifiers, uint VirtualKey, bool Succeeded, int Win32Error);

            public List<RegisterCall> RegisterCalls { get; } = new List<RegisterCall>();
            public List<int> UnregisterCalls { get; } = new List<int>();
            public Dictionary<int, (uint Modifiers, uint VirtualKey)> ActiveRegistrations { get; } = new Dictionary<int, (uint, uint)>();
            public HashSet<(uint Modifiers, uint VirtualKey)> ConflictingCombos { get; } = new HashSet<(uint, uint)>();
            public int ConflictErrorCode { get; set; } = HotkeyModifiers.ErrorHotKeyAlreadyRegistered;

            public bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk, out int win32Error)
            {
                uint baseModifiers = fsModifiers & HotkeyModifiers.ValidModifierMask;
                if (ConflictingCombos.Contains((baseModifiers, vk)))
                {
                    win32Error = ConflictErrorCode;
                    RegisterCalls.Add(new RegisterCall(hWnd, id, fsModifiers, vk, false, win32Error));
                    return false;
                }

                ActiveRegistrations[id] = (fsModifiers, vk);
                win32Error = 0;
                RegisterCalls.Add(new RegisterCall(hWnd, id, fsModifiers, vk, true, 0));
                return true;
            }

            public bool UnregisterHotKey(IntPtr hWnd, int id, out int win32Error)
            {
                UnregisterCalls.Add(id);
                ActiveRegistrations.Remove(id);
                win32Error = 0;
                return true;
            }
        }

        [Fact]
        public void ApplySettings_AtStartup_RegistersOnlyAlwaysActiveHotkeysWithNoRepeat()
        {
            var backend = new FakeHotkeyBackend();
            var logs = new List<string>();
            var manager = new GlobalHotkeyManager(backend, logs.Add);
            manager.AttachWindow(new IntPtr(0x1234));

            manager.ApplySettings(PersistedHotkeySettings.CreateDefault());

            // Only the 9 always-active actions should be registered at startup.
            Assert.Equal(9, backend.ActiveRegistrations.Count);
            Assert.True(backend.ActiveRegistrations.ContainsKey((int)HotkeyAction.ToggleIsland));
            Assert.True(backend.ActiveRegistrations.ContainsKey((int)HotkeyAction.QuickCommand));
            Assert.True(backend.ActiveRegistrations.ContainsKey((int)HotkeyAction.RecordStartStop));
            Assert.True(backend.ActiveRegistrations.ContainsKey((int)HotkeyAction.VoiceDictate));
            Assert.True(backend.ActiveRegistrations.ContainsKey((int)HotkeyAction.VoiceAssistant));
            Assert.True(backend.ActiveRegistrations.ContainsKey((int)HotkeyAction.PinActiveWindow));
            Assert.True(backend.ActiveRegistrations.ContainsKey((int)HotkeyAction.ToggleKeepAwake));
            Assert.True(backend.ActiveRegistrations.ContainsKey((int)HotkeyAction.PickColor));
            Assert.True(backend.ActiveRegistrations.ContainsKey((int)HotkeyAction.LiveTextCopy));

            // Session-scoped recorder shortcuts (P, M, N, C, A) must NOT be registered when idle.
            Assert.False(backend.ActiveRegistrations.ContainsKey((int)HotkeyAction.RecordPauseResume));
            Assert.False(backend.ActiveRegistrations.ContainsKey((int)HotkeyAction.RecordToggleMic));
            Assert.False(backend.ActiveRegistrations.ContainsKey((int)HotkeyAction.RecordToggleNoiseCancellation));
            Assert.False(backend.ActiveRegistrations.ContainsKey((int)HotkeyAction.RecordToggleCamera));
            Assert.False(backend.ActiveRegistrations.ContainsKey((int)HotkeyAction.RecordToggleSystemAudio));

            // Every RegisterHotKey call must include MOD_NOREPEAT (0x4000).
            Assert.NotEmpty(backend.RegisterCalls);
            Assert.All(backend.RegisterCalls, call =>
                Assert.True((call.Modifiers & HotkeyModifiers.NoRepeat) == HotkeyModifiers.NoRepeat,
                    $"Expected MOD_NOREPEAT on hotkey ID {call.Id}, got 0x{call.Modifiers:X}"));
            Assert.Empty(logs);
        }

        [Fact]
        public void RecordingSession_RegistersAndUnregistersSessionScopedRecorderHotkeys()
        {
            var backend = new FakeHotkeyBackend();
            var manager = new GlobalHotkeyManager(backend);
            manager.AttachWindow(new IntPtr(0x1234));
            manager.ApplySettings(PersistedHotkeySettings.CreateDefault());

            // Disable one session-scoped shortcut before recording starts.
            manager.SetActionEnabled(HotkeyAction.RecordToggleCamera, false);

            manager.SetRecordingSessionActive(true);

            // 9 always-active + 4 enabled session-scoped (Camera disabled) = 13 active registrations.
            Assert.Equal(13, backend.ActiveRegistrations.Count);
            Assert.True(backend.ActiveRegistrations.ContainsKey((int)HotkeyAction.RecordPauseResume));
            Assert.True(backend.ActiveRegistrations.ContainsKey((int)HotkeyAction.RecordToggleMic));
            Assert.True(backend.ActiveRegistrations.ContainsKey((int)HotkeyAction.RecordToggleNoiseCancellation));
            Assert.True(backend.ActiveRegistrations.ContainsKey((int)HotkeyAction.RecordToggleSystemAudio));
            Assert.False(backend.ActiveRegistrations.ContainsKey((int)HotkeyAction.RecordToggleCamera));

            // Every session-scoped registration must also carry MOD_NOREPEAT.
            Assert.All(backend.RegisterCalls, call =>
                Assert.True((call.Modifiers & HotkeyModifiers.NoRepeat) == HotkeyModifiers.NoRepeat));

            // Stopping recording must immediately unregister all session-scoped bindings.
            manager.SetRecordingSessionActive(false);

            Assert.Equal(9, backend.ActiveRegistrations.Count);
            Assert.False(backend.ActiveRegistrations.ContainsKey((int)HotkeyAction.RecordPauseResume));
            Assert.False(backend.ActiveRegistrations.ContainsKey((int)HotkeyAction.RecordToggleMic));
            Assert.False(backend.ActiveRegistrations.ContainsKey((int)HotkeyAction.RecordToggleNoiseCancellation));
            Assert.False(backend.ActiveRegistrations.ContainsKey((int)HotkeyAction.RecordToggleSystemAudio));
        }

        [Fact]
        public void UnregisterAll_CleansUpEveryActiveHotkeyId()
        {
            var backend = new FakeHotkeyBackend();
            var manager = new GlobalHotkeyManager(backend);
            manager.AttachWindow(new IntPtr(0x1234));
            manager.ApplySettings(PersistedHotkeySettings.CreateDefault());
            manager.SetRecordingSessionActive(true);

            Assert.Equal(14, backend.ActiveRegistrations.Count);

            manager.UnregisterAll();

            Assert.Empty(backend.ActiveRegistrations);
            Assert.Empty(manager.RegisteredActions);
        }

        [Fact]
        public void TryUpdateBinding_RemapsToggleIslandToAltSpace()
        {
            var backend = new FakeHotkeyBackend();
            var manager = new GlobalHotkeyManager(backend);
            manager.AttachWindow(new IntPtr(0x1234));
            manager.ApplySettings(PersistedHotkeySettings.CreateDefault());

            var result = manager.TryUpdateBinding(HotkeyAction.ToggleIsland, HotkeyModifiers.Alt, 0x20);

            Assert.True(result.Success);
            Assert.Equal("Alt+Space", manager.GetActiveShortcutDisplay(HotkeyAction.ToggleIsland));
            Assert.True(backend.ActiveRegistrations.TryGetValue((int)HotkeyAction.ToggleIsland, out var active));
            Assert.Equal(HotkeyModifiers.Alt | HotkeyModifiers.NoRepeat, active.Modifiers);
            Assert.Equal(0x20u, active.VirtualKey);
        }

        [Fact]
        public void TryUpdateBinding_RejectsMissingModifierAndModifierOnlyKeys()
        {
            var backend = new FakeHotkeyBackend();
            var manager = new GlobalHotkeyManager(backend);
            manager.AttachWindow(new IntPtr(0x1234));
            manager.ApplySettings(PersistedHotkeySettings.CreateDefault());
            int callsBefore = backend.RegisterCalls.Count;

            var noModResult = manager.TryUpdateBinding(HotkeyAction.ToggleIsland, HotkeyModifiers.None, 0x49);
            Assert.False(noModResult.Success);
            Assert.Contains("modifier", noModResult.ValidationError, StringComparison.OrdinalIgnoreCase);

            var modOnlyResult = manager.TryUpdateBinding(HotkeyAction.ToggleIsland, HotkeyModifiers.Control, 0x11);
            Assert.False(modOnlyResult.Success);

            // Neither invalid attempt should call RegisterHotKey.
            Assert.Equal(callsBefore, backend.RegisterCalls.Count);
        }

        [Fact]
        public void TryUpdateBinding_BlocksDuplicateAcrossActionsBeforeCallingRegisterHotKey()
        {
            var backend = new FakeHotkeyBackend();
            var manager = new GlobalHotkeyManager(backend);
            manager.AttachWindow(new IntPtr(0x1234));
            manager.ApplySettings(PersistedHotkeySettings.CreateDefault());
            int callsBefore = backend.RegisterCalls.Count;

            // VoiceDictate already uses Ctrl+Alt+Shift+Space (0x0007, 0x20).
            var result = manager.TryUpdateBinding(
                HotkeyAction.ToggleIsland,
                HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.Shift,
                0x20);

            Assert.False(result.Success);
            Assert.Contains("already assigned", result.ValidationError, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(callsBefore, backend.RegisterCalls.Count);
            Assert.Equal("Win+Shift+I", manager.GetActiveShortcutDisplay(HotkeyAction.ToggleIsland));
        }

        [Fact]
        public void TryUpdateBinding_OnWin32Error1409_LogsErrorKeepsPriorBindingAndRecordsConflict()
        {
            var backend = new FakeHotkeyBackend();
            backend.ConflictingCombos.Add((HotkeyModifiers.Alt, 0x20)); // Alt+Space owned by another app
            var logs = new List<string>();
            var manager = new GlobalHotkeyManager(backend, logs.Add);
            manager.AttachWindow(new IntPtr(0x1234));
            manager.ApplySettings(PersistedHotkeySettings.CreateDefault());

            var result = manager.TryUpdateBinding(HotkeyAction.ToggleIsland, HotkeyModifiers.Alt, 0x20);

            Assert.False(result.Success);
            Assert.True(result.KeptPriorBinding);
            Assert.NotNull(result.Conflict);
            Assert.Equal(1409, result.Conflict.Win32ErrorCode);
            Assert.Equal("Conflict (1409)", result.Conflict.BadgeText);

            // Prior binding must be preserved and still registered.
            Assert.Equal("Win+Shift+I", manager.GetActiveShortcutDisplay(HotkeyAction.ToggleIsland));
            Assert.True(backend.ActiveRegistrations.TryGetValue((int)HotkeyAction.ToggleIsland, out var active));
            Assert.Equal(HotkeyModifiers.Win | HotkeyModifiers.Shift | HotkeyModifiers.NoRepeat, active.Modifiers);
            Assert.Equal(0x49u, active.VirtualKey);

            // Conflict must be logged with error code 1409.
            Assert.Single(logs);
            Assert.Contains("1409", logs[0]);
            Assert.Contains("Alt+Space", logs[0]);

            // Conflict must be queryable for Settings UI badge.
            Assert.True(manager.TryGetConflict(HotkeyAction.ToggleIsland, out var storedConflict));
            Assert.Equal(1409, storedConflict.Win32ErrorCode);
        }

        [Fact]
        public void CaptureSuspension_UnregistersDuringCaptureAndPreservesRemapConflictOnResume()
        {
            var backend = new FakeHotkeyBackend();
            backend.ConflictingCombos.Add((HotkeyModifiers.Alt, 0x20));
            var logs = new List<string>();
            var manager = new GlobalHotkeyManager(backend, logs.Add);
            manager.AttachWindow(new IntPtr(0x1234));
            manager.ApplySettings(PersistedHotkeySettings.CreateDefault());

            manager.SuspendForCapture();
            Assert.Empty(backend.ActiveRegistrations);

            var conflictResult = manager.TryUpdateBinding(HotkeyAction.ToggleIsland, HotkeyModifiers.Alt, 0x20);
            Assert.False(conflictResult.Success);

            manager.ResumeAfterCapture();

            // All 9 always-active hotkeys restored, with prior binding Win+Shift+I for ToggleIsland.
            Assert.Equal(9, backend.ActiveRegistrations.Count);
            Assert.Equal("Win+Shift+I", manager.GetActiveShortcutDisplay(HotkeyAction.ToggleIsland));
            // Conflict badge remains visible so user sees why Alt+Space was rejected.
            Assert.True(manager.TryGetConflict(HotkeyAction.ToggleIsland, out var conflict));
            Assert.Equal(1409, conflict.Win32ErrorCode);
        }

        [Fact]
        public void DisablingMasterOrAction_UnregistersAndHidesActiveShortcutDisplay()
        {
            var backend = new FakeHotkeyBackend();
            var manager = new GlobalHotkeyManager(backend);
            manager.AttachWindow(new IntPtr(0x1234));
            manager.ApplySettings(PersistedHotkeySettings.CreateDefault());

            manager.SetActionEnabled(HotkeyAction.VoiceDictate, false);
            Assert.Null(manager.GetActiveShortcutDisplay(HotkeyAction.VoiceDictate));
            Assert.Equal("Ctrl+Alt+Shift+Space", manager.GetConfiguredShortcutDisplay(HotkeyAction.VoiceDictate));
            Assert.False(backend.ActiveRegistrations.ContainsKey((int)HotkeyAction.VoiceDictate));

            manager.SetMasterEnabled(false);
            Assert.Empty(backend.ActiveRegistrations);
            Assert.Null(manager.GetActiveShortcutDisplay(HotkeyAction.ToggleIsland));
            Assert.Null(manager.GetActiveShortcutDisplay(HotkeyAction.RecordStartStop));

            manager.SetMasterEnabled(true);
            // ToggleIsland, QuickCommand, RecordStartStop, VoiceAssistant, PinActiveWindow, ToggleKeepAwake, PickColor, LiveTextCopy re-registered; VoiceDictate still disabled.
            Assert.Equal(8, backend.ActiveRegistrations.Count);
            Assert.Equal("Win+Shift+I", manager.GetActiveShortcutDisplay(HotkeyAction.ToggleIsland));
            Assert.Null(manager.GetActiveShortcutDisplay(HotkeyAction.VoiceDictate));
        }

        [Fact]
        public async Task PersistedHotkeySettings_RoundTripsThroughAsyncJsonStore()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "IslandOS_HotkeyTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            string filePath = Path.Combine(tempDir, "settings.json");

            try
            {
                using var store = new AsyncJsonStore(defaultDebounceDelay: TimeSpan.FromMilliseconds(10));
                var backend1 = new FakeHotkeyBackend();
                var manager1 = new GlobalHotkeyManager(backend1);
                manager1.AttachWindow(new IntPtr(0x1234));
                manager1.ApplySettings(PersistedHotkeySettings.CreateDefault());

                Assert.True(manager1.TryUpdateBinding(HotkeyAction.ToggleIsland, HotkeyModifiers.Alt, 0x20).Success);
                manager1.SetActionEnabled(HotkeyAction.VoiceAssistant, false);

                store.ScheduleSave(filePath, manager1.GetSettingsSnapshot());
                await store.FlushAllAsync(TimeSpan.FromSeconds(5));

                var loaded = await store.ReadAsync<PersistedHotkeySettings>(filePath);
                Assert.NotNull(loaded);

                var backend2 = new FakeHotkeyBackend();
                var manager2 = new GlobalHotkeyManager(backend2);
                manager2.AttachWindow(new IntPtr(0x5678));
                manager2.ApplySettings(loaded);

                Assert.Equal("Alt+Space", manager2.GetActiveShortcutDisplay(HotkeyAction.ToggleIsland));
                Assert.Null(manager2.GetActiveShortcutDisplay(HotkeyAction.VoiceAssistant));
                Assert.False(backend2.ActiveRegistrations.ContainsKey((int)HotkeyAction.VoiceAssistant));
                Assert.True(backend2.ActiveRegistrations.TryGetValue((int)HotkeyAction.ToggleIsland, out var active));
                Assert.Equal(HotkeyModifiers.Alt | HotkeyModifiers.NoRepeat, active.Modifiers);
                Assert.Equal(0x20u, active.VirtualKey);
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void ResetToDefaults_RestoresBindingsAndClearsConflicts()
        {
            var backend = new FakeHotkeyBackend();
            var manager = new GlobalHotkeyManager(backend);
            manager.AttachWindow(new IntPtr(0x1234));
            manager.ApplySettings(PersistedHotkeySettings.CreateDefault());

            Assert.True(manager.TryUpdateBinding(HotkeyAction.ToggleIsland, HotkeyModifiers.Alt, 0x20).Success);
            manager.SetActionEnabled(HotkeyAction.VoiceDictate, false);
            manager.SetMasterEnabled(false);

            manager.ResetToDefaults();

            Assert.True(manager.MasterEnabled);
            Assert.Equal("Win+Shift+I", manager.GetActiveShortcutDisplay(HotkeyAction.ToggleIsland));
            Assert.Equal("Ctrl+Alt+Shift+Space", manager.GetActiveShortcutDisplay(HotkeyAction.VoiceDictate));
            Assert.Equal("Ctrl+Alt+Shift+C", manager.GetActiveShortcutDisplay(HotkeyAction.PickColor));
            Assert.Equal("Win+Shift+T", manager.GetActiveShortcutDisplay(HotkeyAction.LiveTextCopy));
            Assert.Equal("Win+Shift+Space", manager.GetActiveShortcutDisplay(HotkeyAction.QuickCommand));
            Assert.Equal(9, backend.ActiveRegistrations.Count);
            Assert.Empty(manager.Conflicts);
        }

        [Fact]
        public void DefaultAlwaysScopeHotkeys_UseLowCollisionChordsAndAvoidDesktopCollisions()
        {
            var backend = new FakeHotkeyBackend();
            var manager = new GlobalHotkeyManager(backend);
            manager.AttachWindow(new IntPtr(0x1234));

            manager.ApplySettings(PersistedHotkeySettings.CreateDefault());

            Assert.Equal("Win+Shift+I", manager.GetActiveShortcutDisplay(HotkeyAction.ToggleIsland));
            Assert.Equal("Win+Shift+Space", manager.GetActiveShortcutDisplay(HotkeyAction.QuickCommand));
            Assert.Equal("Ctrl+Alt+Shift+R", manager.GetActiveShortcutDisplay(HotkeyAction.RecordStartStop));
            Assert.Equal("Ctrl+Alt+Shift+Space", manager.GetActiveShortcutDisplay(HotkeyAction.VoiceDictate));
            Assert.Equal("Ctrl+Alt+Shift+V", manager.GetActiveShortcutDisplay(HotkeyAction.VoiceAssistant));
            Assert.Equal("Ctrl+Alt+Shift+T", manager.GetActiveShortcutDisplay(HotkeyAction.PinActiveWindow));
            Assert.Equal("Ctrl+Alt+Shift+K", manager.GetActiveShortcutDisplay(HotkeyAction.ToggleKeepAwake));
            Assert.Equal("Ctrl+Alt+Shift+C", manager.GetActiveShortcutDisplay(HotkeyAction.PickColor));
            Assert.Equal("Win+Shift+T", manager.GetActiveShortcutDisplay(HotkeyAction.LiveTextCopy));

            var collidingSet = new HashSet<(uint Modifiers, uint VirtualKey)>
            {
                (HotkeyModifiers.Control | HotkeyModifiers.Shift, 0x54), // Ctrl+Shift+T
                (HotkeyModifiers.Control | HotkeyModifiers.Shift, 0x56), // Ctrl+Shift+V
                (HotkeyModifiers.Control | HotkeyModifiers.Shift, 0x52), // Ctrl+Shift+R
                (HotkeyModifiers.Control | HotkeyModifiers.Shift, 0x4B), // Ctrl+Shift+K
                (HotkeyModifiers.Control | HotkeyModifiers.Shift, 0x20), // Ctrl+Shift+Space
                (HotkeyModifiers.Win | HotkeyModifiers.Shift, 0x43),     // Win+Shift+C
            };

            Assert.Equal(9, backend.ActiveRegistrations.Count);
            foreach (var reg in backend.ActiveRegistrations.Values)
            {
                Assert.True((reg.Modifiers & HotkeyModifiers.NoRepeat) == HotkeyModifiers.NoRepeat);
                uint baseMods = reg.Modifiers & HotkeyModifiers.ValidModifierMask;
                Assert.DoesNotContain((baseMods, reg.VirtualKey), collidingSet);
            }
        }

        [Fact]
        public void ApplySettings_PreservesCustomPersistedBindingsWhileFillingMissingWithNewDefaults()
        {
            var customSettings = new PersistedHotkeySettings
            {
                Enabled = true,
                Bindings = new Dictionary<string, HotkeyBinding>(StringComparer.OrdinalIgnoreCase)
                {
                    [HotkeyAction.RecordStartStop.ToString()] = new HotkeyBinding(true, HotkeyModifiers.Control | HotkeyModifiers.Shift, 0x52),
                    [HotkeyAction.PickColor.ToString()] = new HotkeyBinding(true, HotkeyModifiers.Alt | HotkeyModifiers.Shift, 0x43),
                    [HotkeyAction.VoiceDictate.ToString()] = new HotkeyBinding(false, HotkeyModifiers.Control | HotkeyModifiers.Alt, 0x44),
                }
            };

            var backend = new FakeHotkeyBackend();
            var manager = new GlobalHotkeyManager(backend);
            manager.AttachWindow(new IntPtr(0x1234));
            manager.ApplySettings(customSettings);

            // Existing user-customized bindings are preserved.
            Assert.Equal("Ctrl+Shift+R", manager.GetActiveShortcutDisplay(HotkeyAction.RecordStartStop));
            Assert.Equal("Alt+Shift+C", manager.GetActiveShortcutDisplay(HotkeyAction.PickColor));
            Assert.Equal("Ctrl+Alt+D", manager.GetConfiguredShortcutDisplay(HotkeyAction.VoiceDictate));
            Assert.Null(manager.GetActiveShortcutDisplay(HotkeyAction.VoiceDictate));

            // Missing bindings fall back to the new low-collision defaults.
            Assert.Equal("Ctrl+Alt+Shift+V", manager.GetActiveShortcutDisplay(HotkeyAction.VoiceAssistant));
            Assert.Equal("Ctrl+Alt+Shift+T", manager.GetActiveShortcutDisplay(HotkeyAction.PinActiveWindow));
            Assert.Equal("Ctrl+Alt+Shift+K", manager.GetActiveShortcutDisplay(HotkeyAction.ToggleKeepAwake));
            Assert.Equal("Win+Shift+I", manager.GetActiveShortcutDisplay(HotkeyAction.ToggleIsland));
            Assert.Equal("Win+Shift+Space", manager.GetActiveShortcutDisplay(HotkeyAction.QuickCommand));
            Assert.Equal("Win+Shift+T", manager.GetActiveShortcutDisplay(HotkeyAction.LiveTextCopy));

            // ResetToDefaults restores the new low-collision defaults.
            manager.ResetToDefaults();
            Assert.Equal("Ctrl+Alt+Shift+R", manager.GetActiveShortcutDisplay(HotkeyAction.RecordStartStop));
            Assert.Equal("Ctrl+Alt+Shift+C", manager.GetActiveShortcutDisplay(HotkeyAction.PickColor));
            Assert.Equal("Ctrl+Alt+Shift+Space", manager.GetActiveShortcutDisplay(HotkeyAction.VoiceDictate));
            Assert.Equal("Win+Shift+T", manager.GetActiveShortcutDisplay(HotkeyAction.LiveTextCopy));
        }
    }
}
