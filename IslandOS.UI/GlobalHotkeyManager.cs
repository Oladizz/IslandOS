using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

namespace IslandOS.UI
{
    public enum HotkeyAction
    {
        ToggleIsland = 1,
        ToggleRecording = 2,
        PauseResumeRecording = 3,
        ToggleRecordingMic = 4,
        ToggleNoiseCancellation = 5,
        ToggleRecordingCamera = 6,
        ToggleSystemAudio = 7,
        VoiceTyping = 8,
        VoiceAssistant = 9
    }

    public enum HotkeyScope
    {
        AlwaysOn,
        WhileRecording
    }

    public enum HotkeyRegistrationStatus
    {
        Active,
        WhileRecording,
        Conflict
    }

    public sealed class HotkeyDefinition
    {
        public HotkeyDefinition(
            HotkeyAction action,
            string actionName,
            string keyGesture,
            uint modifiers,
            uint virtualKey,
            HotkeyScope scope)
        {
            Action = action;
            ActionName = actionName;
            KeyGesture = keyGesture;
            Modifiers = modifiers;
            VirtualKey = virtualKey;
            Scope = scope;
        }

        public int Id => (int)Action;
        public HotkeyAction Action { get; }
        public string ActionName { get; }
        public string KeyGesture { get; }
        public uint Modifiers { get; }
        public uint VirtualKey { get; }
        public HotkeyScope Scope { get; }
        public string ScopeLabel => Scope == HotkeyScope.AlwaysOn ? "Global" : "While recording";
    }

    public sealed class HotkeyStatusEntry
    {
        public HotkeyStatusEntry(HotkeyDefinition definition, HotkeyRegistrationStatus status, bool isRegistered)
        {
            Definition = definition ?? throw new ArgumentNullException(nameof(definition));
            Status = status;
            IsRegistered = isRegistered;
        }

        public HotkeyDefinition Definition { get; }
        public int Id => Definition.Id;
        public HotkeyAction Action => Definition.Action;
        public string ActionName => Definition.ActionName;
        public string KeyGesture => Definition.KeyGesture;
        public HotkeyScope Scope => Definition.Scope;
        public string ScopeLabel => Definition.ScopeLabel;
        public HotkeyRegistrationStatus Status { get; }
        public bool IsRegistered { get; }

        public string StatusLabel => Status switch
        {
            HotkeyRegistrationStatus.Active => "Active",
            HotkeyRegistrationStatus.WhileRecording => "While recording",
            HotkeyRegistrationStatus.Conflict => "Conflict",
            _ => "Conflict"
        };
    }

    public interface IGlobalHotkeyBackend
    {
        bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
        bool UnregisterHotKey(IntPtr hWnd, int id);
    }

    public sealed class Win32GlobalHotkeyBackend : IGlobalHotkeyBackend
    {
        [DllImport("user32.dll", EntryPoint = "RegisterHotKey", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool NativeRegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll", EntryPoint = "UnregisterHotKey", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool NativeUnregisterHotKey(IntPtr hWnd, int id);

        public bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk)
        {
            return NativeRegisterHotKey(hWnd, id, fsModifiers, vk);
        }

        public bool UnregisterHotKey(IntPtr hWnd, int id)
        {
            return NativeUnregisterHotKey(hWnd, id);
        }
    }

    /// <summary>
    /// Centralizes Win32 global hotkey registration, recording-scoped activation,
    /// conflict tracking, and idempotent cleanup on the window thread.
    /// </summary>
    public sealed class GlobalHotkeyManager
    {
        public const uint ModControl = 0x0002;
        public const uint ModShift = 0x0004;
        public const uint ModWin = 0x0008;
        public const uint ModControlShift = ModControl | ModShift; // 0x0006
        public const uint ModWinShift = ModWin | ModShift;         // 0x000C

        public static IReadOnlyList<HotkeyDefinition> DefaultDefinitions { get; } = new List<HotkeyDefinition>
        {
            // Always-on global shortcuts (4 registered at startup)
            new HotkeyDefinition(HotkeyAction.ToggleIsland, "Toggle Island", "Win+Shift+I", ModWinShift, 0x49, HotkeyScope.AlwaysOn),
            new HotkeyDefinition(HotkeyAction.ToggleRecording, "Start / Stop Recording", "Ctrl+Shift+R", ModControlShift, 0x52, HotkeyScope.AlwaysOn),
            new HotkeyDefinition(HotkeyAction.VoiceTyping, "Voice Typing", "Ctrl+Shift+Space", ModControlShift, 0x20, HotkeyScope.AlwaysOn),
            new HotkeyDefinition(HotkeyAction.VoiceAssistant, "Lola Assistant", "Win+Shift+L", ModWinShift, 0x4C, HotkeyScope.AlwaysOn),

            // Recording-only shortcuts (5 registered only while screen recording is active)
            new HotkeyDefinition(HotkeyAction.PauseResumeRecording, "Pause / Resume", "Ctrl+Shift+P", ModControlShift, 0x50, HotkeyScope.WhileRecording),
            new HotkeyDefinition(HotkeyAction.ToggleRecordingMic, "Toggle Mic", "Ctrl+Shift+M", ModControlShift, 0x4D, HotkeyScope.WhileRecording),
            new HotkeyDefinition(HotkeyAction.ToggleNoiseCancellation, "Noise Cancellation", "Ctrl+Shift+N", ModControlShift, 0x4E, HotkeyScope.WhileRecording),
            new HotkeyDefinition(HotkeyAction.ToggleRecordingCamera, "Toggle Camera", "Ctrl+Shift+C", ModControlShift, 0x43, HotkeyScope.WhileRecording),
            new HotkeyDefinition(HotkeyAction.ToggleSystemAudio, "System Audio", "Ctrl+Shift+A", ModControlShift, 0x41, HotkeyScope.WhileRecording)
        }.AsReadOnly();

        private readonly IGlobalHotkeyBackend _backend;
        private readonly HashSet<int> _registeredIds = new HashSet<int>();
        private readonly Dictionary<int, HotkeyRegistrationStatus> _statuses = new Dictionary<int, HotkeyRegistrationStatus>();
        private IntPtr _hwnd;
        private bool _isRecordingScopeActive;

        public event EventHandler StatusChanged;

        public GlobalHotkeyManager(IGlobalHotkeyBackend backend = null)
        {
            _backend = backend ?? new Win32GlobalHotkeyBackend();
            foreach (var def in DefaultDefinitions)
            {
                _statuses[def.Id] = def.Scope == HotkeyScope.WhileRecording
                    ? HotkeyRegistrationStatus.WhileRecording
                    : HotkeyRegistrationStatus.Conflict;
            }
        }

        public bool IsRecordingScopeActive => _isRecordingScopeActive;

        public bool IsRegistered(HotkeyAction action) => _registeredIds.Contains((int)action);

        public IReadOnlyCollection<int> RegisteredIds => _registeredIds.ToArray();

        public IReadOnlyList<HotkeyStatusEntry> RegisterStartupHotkeys(IntPtr hWnd)
        {
            var conflicts = new List<HotkeyStatusEntry>();
            if (hWnd == IntPtr.Zero)
            {
                return conflicts;
            }

            _hwnd = hWnd;

            foreach (var def in DefaultDefinitions)
            {
                if (def.Scope == HotkeyScope.WhileRecording)
                {
                    if (!_registeredIds.Contains(def.Id))
                    {
                        _statuses[def.Id] = HotkeyRegistrationStatus.WhileRecording;
                    }
                    continue;
                }

                TryRegisterDefinition(hWnd, def, conflicts);
            }

            StatusChanged?.Invoke(this, EventArgs.Empty);
            return conflicts;
        }

        public IReadOnlyList<HotkeyStatusEntry> RegisterRecordingHotkeys(IntPtr hWnd)
        {
            var conflicts = new List<HotkeyStatusEntry>();
            IntPtr targetHwnd = hWnd != IntPtr.Zero ? hWnd : _hwnd;
            if (targetHwnd == IntPtr.Zero)
            {
                return conflicts;
            }

            _hwnd = targetHwnd;
            _isRecordingScopeActive = true;

            foreach (var def in DefaultDefinitions)
            {
                if (def.Scope != HotkeyScope.WhileRecording)
                {
                    continue;
                }

                TryRegisterDefinition(targetHwnd, def, conflicts);
            }

            StatusChanged?.Invoke(this, EventArgs.Empty);
            return conflicts;
        }

        public void UnregisterRecordingHotkeys(IntPtr hWnd)
        {
            IntPtr targetHwnd = hWnd != IntPtr.Zero ? hWnd : _hwnd;
            _isRecordingScopeActive = false;

            foreach (var def in DefaultDefinitions)
            {
                if (def.Scope != HotkeyScope.WhileRecording)
                {
                    continue;
                }

                if (_registeredIds.Remove(def.Id) && targetHwnd != IntPtr.Zero)
                {
                    try
                    {
                        _backend.UnregisterHotKey(targetHwnd, def.Id);
                    }
                    catch
                    {
                        // Cleanup must never throw.
                    }
                }

                _statuses[def.Id] = HotkeyRegistrationStatus.WhileRecording;
            }

            StatusChanged?.Invoke(this, EventArgs.Empty);
        }

        public void UnregisterAll(IntPtr hWnd)
        {
            IntPtr targetHwnd = hWnd != IntPtr.Zero ? hWnd : _hwnd;
            _isRecordingScopeActive = false;

            if (_registeredIds.Count > 0)
            {
                var idsToRelease = _registeredIds.ToArray();
                _registeredIds.Clear();

                if (targetHwnd != IntPtr.Zero)
                {
                    foreach (int id in idsToRelease)
                    {
                        try
                        {
                            _backend.UnregisterHotKey(targetHwnd, id);
                        }
                        catch
                        {
                            // Cleanup must never throw.
                        }
                    }
                }
            }

            foreach (var def in DefaultDefinitions)
            {
                if (def.Scope == HotkeyScope.WhileRecording)
                {
                    _statuses[def.Id] = HotkeyRegistrationStatus.WhileRecording;
                }
            }

            StatusChanged?.Invoke(this, EventArgs.Empty);
        }

        public IReadOnlyList<HotkeyStatusEntry> GetSnapshot()
        {
            var result = new List<HotkeyStatusEntry>(DefaultDefinitions.Count);
            foreach (var def in DefaultDefinitions)
            {
                var status = _statuses.TryGetValue(def.Id, out var tracked)
                    ? tracked
                    : (def.Scope == HotkeyScope.WhileRecording
                        ? HotkeyRegistrationStatus.WhileRecording
                        : HotkeyRegistrationStatus.Conflict);
                result.Add(new HotkeyStatusEntry(def, status, _registeredIds.Contains(def.Id)));
            }
            return result;
        }

        public static string FormatConflictWarningBody(IReadOnlyList<HotkeyStatusEntry> conflicts)
        {
            if (conflicts == null || conflicts.Count == 0)
            {
                return string.Empty;
            }

            if (conflicts.Count == 1)
            {
                var single = conflicts[0];
                return $"{single.KeyGesture} ({single.ActionName}) is in use by another app. Check Settings.";
            }

            string chords = string.Join(", ", conflicts.Take(3).Select(c => c.KeyGesture));
            if (conflicts.Count > 3)
            {
                chords += $" +{conflicts.Count - 3} more";
            }

            return $"{conflicts.Count} shortcuts unavailable ({chords}). Check Settings.";
        }

        private void TryRegisterDefinition(IntPtr hWnd, HotkeyDefinition def, List<HotkeyStatusEntry> conflicts)
        {
            if (_registeredIds.Contains(def.Id))
            {
                _statuses[def.Id] = HotkeyRegistrationStatus.Active;
                return;
            }

            bool ok = false;
            try
            {
                ok = _backend.RegisterHotKey(hWnd, def.Id, def.Modifiers, def.VirtualKey);
            }
            catch
            {
                ok = false;
            }

            if (ok)
            {
                _registeredIds.Add(def.Id);
                _statuses[def.Id] = HotkeyRegistrationStatus.Active;
            }
            else
            {
                _registeredIds.Remove(def.Id);
                _statuses[def.Id] = HotkeyRegistrationStatus.Conflict;
                conflicts.Add(new HotkeyStatusEntry(def, HotkeyRegistrationStatus.Conflict, isRegistered: false));
            }
        }
    }
}
