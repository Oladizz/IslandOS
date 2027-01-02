using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

namespace IslandOS.UI
{
    public enum HotkeyAction
    {
        ToggleIsland = 1,
        RecordStartStop = 2,
        RecordPauseResume = 3,
        RecordToggleMic = 4,
        RecordToggleNoiseCancellation = 5,
        RecordToggleCamera = 6,
        RecordToggleSystemAudio = 7,
        VoiceDictate = 8,
        VoiceAssistant = 9,
        PinActiveWindow = 10,
        ToggleKeepAwake = 11,
        PickColor = 12,
        QuickCommand = 13,
        LiveTextCopy = 14
    }

    public enum HotkeyScope
    {
        Always = 0,
        RecordingSession = 1
    }

    public static class HotkeyModifiers
    {
        public const uint None = 0x0000;
        public const uint Alt = 0x0001;
        public const uint Control = 0x0002;
        public const uint Shift = 0x0004;
        public const uint Win = 0x0008;
        public const uint NoRepeat = 0x4000;
        public const uint ValidModifierMask = Alt | Control | Shift | Win;
        public const int ErrorHotKeyAlreadyRegistered = 1409;
    }

    public sealed class HotkeyActionMetadata
    {
        public HotkeyAction Action { get; }
        public string DisplayName { get; }
        public HotkeyScope Scope { get; }
        public uint DefaultModifiers { get; }
        public uint DefaultVirtualKey { get; }

        public HotkeyActionMetadata(
            HotkeyAction action,
            string displayName,
            HotkeyScope scope,
            uint defaultModifiers,
            uint defaultVirtualKey)
        {
            Action = action;
            DisplayName = displayName;
            Scope = scope;
            DefaultModifiers = defaultModifiers & HotkeyModifiers.ValidModifierMask;
            DefaultVirtualKey = defaultVirtualKey;
        }
    }

    public sealed class HotkeyBinding
    {
        public bool Enabled { get; set; } = true;
        public uint Modifiers { get; set; }
        public uint VirtualKey { get; set; }

        public HotkeyBinding()
        {
        }

        public HotkeyBinding(bool enabled, uint modifiers, uint virtualKey)
        {
            Enabled = enabled;
            Modifiers = modifiers & HotkeyModifiers.ValidModifierMask;
            VirtualKey = virtualKey;
        }

        public HotkeyBinding Clone() => new HotkeyBinding(Enabled, Modifiers, VirtualKey);

        public bool MatchesCombo(uint modifiers, uint virtualKey)
        {
            return (Modifiers & HotkeyModifiers.ValidModifierMask) == (modifiers & HotkeyModifiers.ValidModifierMask)
                && VirtualKey == virtualKey;
        }

        public string FormatDisplayString() => GlobalHotkeyManager.FormatShortcut(Modifiers, VirtualKey);
    }

    public sealed class PersistedHotkeySettings
    {
        public bool Enabled { get; set; } = true;
        public Dictionary<string, HotkeyBinding> Bindings { get; set; } = new Dictionary<string, HotkeyBinding>(StringComparer.OrdinalIgnoreCase);

        public static PersistedHotkeySettings CreateDefault()
        {
            var settings = new PersistedHotkeySettings
            {
                Enabled = true,
                Bindings = new Dictionary<string, HotkeyBinding>(StringComparer.OrdinalIgnoreCase)
            };

            foreach (var meta in GlobalHotkeyManager.AllActionMetadata)
            {
                settings.Bindings[meta.Action.ToString()] = new HotkeyBinding(
                    enabled: true,
                    modifiers: meta.DefaultModifiers,
                    virtualKey: meta.DefaultVirtualKey);
            }

            return settings;
        }

        public PersistedHotkeySettings CloneAndNormalize()
        {
            var normalized = new PersistedHotkeySettings
            {
                Enabled = Enabled,
                Bindings = new Dictionary<string, HotkeyBinding>(StringComparer.OrdinalIgnoreCase)
            };

            var source = Bindings ?? new Dictionary<string, HotkeyBinding>(StringComparer.OrdinalIgnoreCase);
            foreach (var meta in GlobalHotkeyManager.AllActionMetadata)
            {
                string key = meta.Action.ToString();
                if (source.TryGetValue(key, out var existing) && existing != null)
                {
                    uint cleanMods = existing.Modifiers & HotkeyModifiers.ValidModifierMask;
                    if (GlobalHotkeyManager.IsValidKeyCombination(cleanMods, existing.VirtualKey))
                    {
                        normalized.Bindings[key] = new HotkeyBinding(existing.Enabled, cleanMods, existing.VirtualKey);
                        continue;
                    }
                }

                normalized.Bindings[key] = new HotkeyBinding(
                    enabled: true,
                    modifiers: meta.DefaultModifiers,
                    virtualKey: meta.DefaultVirtualKey);
            }

            return normalized;
        }
    }

    public sealed class HotkeyConflictInfo
    {
        public HotkeyAction Action { get; }
        public uint Modifiers { get; }
        public uint VirtualKey { get; }
        public int Win32ErrorCode { get; }
        public string AttemptedDisplayText { get; }
        public string Message { get; }
        public bool KeptPriorBinding { get; }

        public HotkeyConflictInfo(
            HotkeyAction action,
            uint modifiers,
            uint virtualKey,
            int win32ErrorCode,
            string message,
            bool keptPriorBinding)
        {
            Action = action;
            Modifiers = modifiers & HotkeyModifiers.ValidModifierMask;
            VirtualKey = virtualKey;
            Win32ErrorCode = win32ErrorCode;
            AttemptedDisplayText = GlobalHotkeyManager.FormatShortcut(Modifiers, VirtualKey);
            Message = message ?? string.Empty;
            KeptPriorBinding = keptPriorBinding;
        }

        public string BadgeText => Win32ErrorCode > 0
            ? $"Conflict ({Win32ErrorCode})"
            : "Conflict";
    }

    public sealed class HotkeyUpdateResult
    {
        public bool Success { get; }
        public string ValidationError { get; }
        public HotkeyConflictInfo Conflict { get; }
        public bool KeptPriorBinding { get; }

        private HotkeyUpdateResult(bool success, string validationError, HotkeyConflictInfo conflict, bool keptPriorBinding)
        {
            Success = success;
            ValidationError = validationError;
            Conflict = conflict;
            KeptPriorBinding = keptPriorBinding;
        }

        public static HotkeyUpdateResult Succeeded() => new HotkeyUpdateResult(true, null, null, false);

        public static HotkeyUpdateResult Invalid(string message) =>
            new HotkeyUpdateResult(false, message ?? "Invalid shortcut.", null, true);

        public static HotkeyUpdateResult RegistrationConflict(HotkeyConflictInfo conflict) =>
            new HotkeyUpdateResult(false, conflict?.Message, conflict, conflict?.KeptPriorBinding ?? true);
    }

    public interface IGlobalHotkeyNativeBackend
    {
        bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk, out int win32Error);
        bool UnregisterHotKey(IntPtr hWnd, int id, out int win32Error);
    }

    public sealed class Win32GlobalHotkeyBackend : IGlobalHotkeyNativeBackend
    {
        [DllImport("user32.dll", EntryPoint = "RegisterHotKey", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool RegisterHotKeyWin32(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll", EntryPoint = "UnregisterHotKey", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnregisterHotKeyWin32(IntPtr hWnd, int id);

        public bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk, out int win32Error)
        {
            bool ok = RegisterHotKeyWin32(hWnd, id, fsModifiers, vk);
            win32Error = ok ? 0 : Marshal.GetLastWin32Error();
            return ok;
        }

        public bool UnregisterHotKey(IntPtr hWnd, int id, out int win32Error)
        {
            bool ok = UnregisterHotKeyWin32(hWnd, id);
            win32Error = ok ? 0 : Marshal.GetLastWin32Error();
            return ok;
        }
    }

    /// <summary>
    /// Manages configurable Win32 global hotkeys with MOD_NOREPEAT enforcement,
    /// recording-session scoping, duplicate/modifier validation, and conflict tracking.
    /// </summary>
    public sealed class GlobalHotkeyManager
    {
        public static readonly IReadOnlyList<HotkeyActionMetadata> AllActionMetadata = new[]
        {
            new HotkeyActionMetadata(HotkeyAction.ToggleIsland, "Toggle Island", HotkeyScope.Always, HotkeyModifiers.Win | HotkeyModifiers.Shift, 0x49),
            new HotkeyActionMetadata(HotkeyAction.QuickCommand, "Quick Command & Calculator", HotkeyScope.Always, HotkeyModifiers.Win | HotkeyModifiers.Shift, 0x20),
            new HotkeyActionMetadata(HotkeyAction.RecordStartStop, "Start / Stop Recording", HotkeyScope.Always, HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.Shift, 0x52),
            new HotkeyActionMetadata(HotkeyAction.VoiceDictate, "Voice Dictation", HotkeyScope.Always, HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.Shift, 0x20),
            new HotkeyActionMetadata(HotkeyAction.VoiceAssistant, "Voice Assistant (Lola)", HotkeyScope.Always, HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.Shift, 0x56),
            new HotkeyActionMetadata(HotkeyAction.PinActiveWindow, "Pin / Unpin Active Window", HotkeyScope.Always, HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.Shift, 0x54),
            new HotkeyActionMetadata(HotkeyAction.ToggleKeepAwake, "Toggle Keep Awake", HotkeyScope.Always, HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.Shift, 0x4B),
            new HotkeyActionMetadata(HotkeyAction.PickColor, "Pick Screen Color", HotkeyScope.Always, HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.Shift, 0x43),
            new HotkeyActionMetadata(HotkeyAction.LiveTextCopy, "Live Text (Copy Text from Image)", HotkeyScope.Always, HotkeyModifiers.Win | HotkeyModifiers.Shift, 0x54),
            new HotkeyActionMetadata(HotkeyAction.RecordPauseResume, "Pause / Resume Recording", HotkeyScope.RecordingSession, HotkeyModifiers.Control | HotkeyModifiers.Shift, 0x50),
            new HotkeyActionMetadata(HotkeyAction.RecordToggleMic, "Toggle Microphone", HotkeyScope.RecordingSession, HotkeyModifiers.Control | HotkeyModifiers.Shift, 0x4D),
            new HotkeyActionMetadata(HotkeyAction.RecordToggleNoiseCancellation, "Toggle Noise Cancellation", HotkeyScope.RecordingSession, HotkeyModifiers.Control | HotkeyModifiers.Shift, 0x4E),
            new HotkeyActionMetadata(HotkeyAction.RecordToggleCamera, "Toggle Camera", HotkeyScope.RecordingSession, HotkeyModifiers.Control | HotkeyModifiers.Shift, 0x43),
            new HotkeyActionMetadata(HotkeyAction.RecordToggleSystemAudio, "Toggle System Audio", HotkeyScope.RecordingSession, HotkeyModifiers.Control | HotkeyModifiers.Shift, 0x41)
        };

        private static readonly Dictionary<HotkeyAction, HotkeyActionMetadata> MetadataByAction =
            AllActionMetadata.ToDictionary(m => m.Action);

        private readonly IGlobalHotkeyNativeBackend _backend;
        private readonly Action<string> _logger;
        private readonly HashSet<HotkeyAction> _registeredActions = new HashSet<HotkeyAction>();
        private readonly Dictionary<HotkeyAction, HotkeyConflictInfo> _conflicts = new Dictionary<HotkeyAction, HotkeyConflictInfo>();

        private IntPtr _hwnd;
        private PersistedHotkeySettings _settings = PersistedHotkeySettings.CreateDefault();
        private bool _isRecordingSessionActive;
        private bool _isSuspendedForCapture;

        public GlobalHotkeyManager(
            IGlobalHotkeyNativeBackend backend = null,
            Action<string> logger = null)
        {
            _backend = backend ?? new Win32GlobalHotkeyBackend();
            _logger = logger;
        }

        public bool MasterEnabled => _settings.Enabled;
        public bool IsRecordingSessionActive => _isRecordingSessionActive;
        public bool IsSuspendedForCapture => _isSuspendedForCapture;
        public IReadOnlyCollection<HotkeyAction> RegisteredActions => _registeredActions;
        public IReadOnlyDictionary<HotkeyAction, HotkeyConflictInfo> Conflicts => _conflicts;

        public static HotkeyActionMetadata GetMetadata(HotkeyAction action) => MetadataByAction[action];

        public void AttachWindow(IntPtr hwnd)
        {
            if (_hwnd == hwnd)
            {
                return;
            }

            if (_hwnd != IntPtr.Zero)
            {
                UnregisterAll();
            }

            _hwnd = hwnd;
        }

        public PersistedHotkeySettings GetSettingsSnapshot() => _settings.CloneAndNormalize();

        public HotkeyBinding GetBinding(HotkeyAction action)
        {
            if (_settings.Bindings.TryGetValue(action.ToString(), out var binding) && binding != null)
            {
                return binding.Clone();
            }

            var meta = MetadataByAction[action];
            return new HotkeyBinding(true, meta.DefaultModifiers, meta.DefaultVirtualKey);
        }

        public bool TryGetConflict(HotkeyAction action, out HotkeyConflictInfo conflict)
        {
            return _conflicts.TryGetValue(action, out conflict);
        }

        public string GetConfiguredShortcutDisplay(HotkeyAction action)
        {
            return GetBinding(action).FormatDisplayString();
        }

        /// <summary>
        /// Returns the formatted shortcut string if global shortcuts and this action are enabled,
        /// or null when disabled (so UI tooltips and labels hide disabled shortcut text).
        /// </summary>
        public string GetActiveShortcutDisplay(HotkeyAction action)
        {
            if (!_settings.Enabled)
            {
                return null;
            }

            var binding = GetBinding(action);
            if (!binding.Enabled)
            {
                return null;
            }

            return binding.FormatDisplayString();
        }

        public bool TryResolveAction(int hotkeyId, out HotkeyAction action)
        {
            if (Enum.IsDefined(typeof(HotkeyAction), hotkeyId))
            {
                action = (HotkeyAction)hotkeyId;
                return _registeredActions.Contains(action);
            }

            action = default;
            return false;
        }

        public void ApplySettings(PersistedHotkeySettings settings)
        {
            _settings = (settings ?? PersistedHotkeySettings.CreateDefault()).CloneAndNormalize();
            _conflicts.Clear();
            ReconcileAll(clearExistingConflicts: true);
        }

        public void SetMasterEnabled(bool enabled)
        {
            _settings.Enabled = enabled;
            if (!enabled)
            {
                _conflicts.Clear();
            }

            ReconcileAll(clearExistingConflicts: true);
        }

        public void SetActionEnabled(HotkeyAction action, bool enabled)
        {
            var binding = GetOrCreateBindingInternal(action);
            binding.Enabled = enabled;

            if (!enabled)
            {
                _conflicts.Remove(action);
                UnregisterActionInternal(action);
                return;
            }

            if (ShouldBeRegistered(action))
            {
                RegisterActionInternal(action, binding, clearConflictOnSuccess: true);
            }
        }

        public void SetRecordingSessionActive(bool active)
        {
            if (_isRecordingSessionActive == active)
            {
                return;
            }

            _isRecordingSessionActive = active;

            foreach (var meta in AllActionMetadata)
            {
                if (meta.Scope != HotkeyScope.RecordingSession)
                {
                    continue;
                }

                if (active)
                {
                    var binding = GetOrCreateBindingInternal(meta.Action);
                    if (ShouldBeRegistered(meta.Action))
                    {
                        RegisterActionInternal(meta.Action, binding, clearConflictOnSuccess: true);
                    }
                }
                else
                {
                    UnregisterActionInternal(meta.Action);
                    if (_conflicts.TryGetValue(meta.Action, out var conflict) && !conflict.KeptPriorBinding)
                    {
                        _conflicts.Remove(meta.Action);
                    }
                }
            }
        }

        public void SuspendForCapture()
        {
            if (_isSuspendedForCapture)
            {
                return;
            }

            _isSuspendedForCapture = true;
            UnregisterAll();
        }

        public void ResumeAfterCapture()
        {
            if (!_isSuspendedForCapture)
            {
                return;
            }

            _isSuspendedForCapture = false;
            ReconcileAll(clearExistingConflicts: false);
        }

        public HotkeyUpdateResult TryUpdateBinding(HotkeyAction action, uint modifiers, uint virtualKey)
        {
            uint cleanModifiers = modifiers & HotkeyModifiers.ValidModifierMask;

            if (cleanModifiers == HotkeyModifiers.None)
            {
                return HotkeyUpdateResult.Invalid("Shortcut must include at least one modifier key (Ctrl, Alt, Shift, or Win).");
            }

            if (virtualKey == 0 || IsModifierOnlyVirtualKey(virtualKey))
            {
                return HotkeyUpdateResult.Invalid("Press a non-modifier key together with Ctrl, Alt, Shift, or Win.");
            }

            // Block duplicate assignments across IslandOS actions before calling RegisterHotKey.
            foreach (var meta in AllActionMetadata)
            {
                if (meta.Action == action)
                {
                    continue;
                }

                var otherBinding = GetOrCreateBindingInternal(meta.Action);
                if (otherBinding.MatchesCombo(cleanModifiers, virtualKey))
                {
                    return HotkeyUpdateResult.Invalid(
                        $"{FormatShortcut(cleanModifiers, virtualKey)} is already assigned to {meta.DisplayName}.");
                }
            }

            var current = GetOrCreateBindingInternal(action);
            uint priorModifiers = current.Modifiers;
            uint priorVirtualKey = current.VirtualKey;
            bool wasRegistered = _registeredActions.Contains(action);

            if (current.MatchesCombo(cleanModifiers, virtualKey))
            {
                // Re-confirming the same shortcut: if it previously had a conflict, retry registration.
                if (ShouldBeRegisteredIgnoringSuspension(action) && !wasRegistered)
                {
                    if (!RegisterActionInternal(action, current, clearConflictOnSuccess: true, keptPriorBinding: false))
                    {
                        return HotkeyUpdateResult.RegistrationConflict(_conflicts[action]);
                    }
                }
                else
                {
                    _conflicts.Remove(action);
                }

                return HotkeyUpdateResult.Succeeded();
            }

            if (ShouldBeRegisteredIgnoringSuspension(action))
            {
                if (wasRegistered)
                {
                    UnregisterActionInternal(action);
                }

                var candidate = new HotkeyBinding(current.Enabled, cleanModifiers, virtualKey);
                if (!_backend.RegisterHotKey(_hwnd, (int)action, cleanModifiers | HotkeyModifiers.NoRepeat, virtualKey, out int win32Error))
                {
                    string display = FormatShortcut(cleanModifiers, virtualKey);
                    string message = BuildConflictMessage(action, display, win32Error, keptPriorBinding: true);
                    var conflict = new HotkeyConflictInfo(action, cleanModifiers, virtualKey, win32Error, message, keptPriorBinding: true);
                    _conflicts[action] = conflict;
                    LogWarning(action, display, win32Error);

                    // Restore prior working binding if not suspended for capture.
                    if (!_isSuspendedForCapture && wasRegistered)
                    {
                        RegisterActionInternal(action, current, clearConflictOnSuccess: false, keptPriorBinding: true);
                    }

                    return HotkeyUpdateResult.RegistrationConflict(conflict);
                }

                current.Modifiers = cleanModifiers;
                current.VirtualKey = virtualKey;
                _registeredActions.Add(action);
                _conflicts.Remove(action);
                return HotkeyUpdateResult.Succeeded();
            }

            current.Modifiers = cleanModifiers;
            current.VirtualKey = virtualKey;
            _conflicts.Remove(action);
            return HotkeyUpdateResult.Succeeded();
        }

        public void ResetToDefaults()
        {
            _settings = PersistedHotkeySettings.CreateDefault();
            _conflicts.Clear();
            ReconcileAll(clearExistingConflicts: true);
        }

        public void UnregisterAll()
        {
            if (_registeredActions.Count == 0)
            {
                return;
            }

            foreach (var action in _registeredActions.ToArray())
            {
                UnregisterActionInternal(action);
            }
        }

        private bool ShouldBeRegistered(HotkeyAction action)
        {
            if (_isSuspendedForCapture)
            {
                return false;
            }

            return ShouldBeRegisteredIgnoringSuspension(action);
        }

        private bool ShouldBeRegisteredIgnoringSuspension(HotkeyAction action)
        {
            if (_hwnd == IntPtr.Zero || !_settings.Enabled)
            {
                return false;
            }

            var binding = GetOrCreateBindingInternal(action);
            if (!binding.Enabled)
            {
                return false;
            }

            var meta = MetadataByAction[action];
            if (meta.Scope == HotkeyScope.RecordingSession && !_isRecordingSessionActive)
            {
                return false;
            }

            return IsValidKeyCombination(binding.Modifiers, binding.VirtualKey);
        }

        private void ReconcileAll(bool clearExistingConflicts)
        {
            UnregisterAll();

            if (_hwnd == IntPtr.Zero || !_settings.Enabled || _isSuspendedForCapture)
            {
                return;
            }

            foreach (var meta in AllActionMetadata)
            {
                if (!ShouldBeRegistered(meta.Action))
                {
                    continue;
                }

                var binding = GetOrCreateBindingInternal(meta.Action);
                bool preserveRemapConflict = !clearExistingConflicts
                    && _conflicts.TryGetValue(meta.Action, out var existing)
                    && existing.KeptPriorBinding;
                RegisterActionInternal(meta.Action, binding, clearConflictOnSuccess: !preserveRemapConflict);
            }
        }

        private bool RegisterActionInternal(
            HotkeyAction action,
            HotkeyBinding binding,
            bool clearConflictOnSuccess,
            bool keptPriorBinding = false)
        {
            if (_hwnd == IntPtr.Zero)
            {
                return false;
            }

            if (_registeredActions.Contains(action))
            {
                UnregisterActionInternal(action);
            }

            uint cleanMods = binding.Modifiers & HotkeyModifiers.ValidModifierMask;
            if (!IsValidKeyCombination(cleanMods, binding.VirtualKey))
            {
                return false;
            }

            if (_backend.RegisterHotKey(_hwnd, (int)action, cleanMods | HotkeyModifiers.NoRepeat, binding.VirtualKey, out int win32Error))
            {
                _registeredActions.Add(action);
                if (clearConflictOnSuccess)
                {
                    _conflicts.Remove(action);
                }

                return true;
            }

            string display = FormatShortcut(cleanMods, binding.VirtualKey);
            string message = BuildConflictMessage(action, display, win32Error, keptPriorBinding);
            _conflicts[action] = new HotkeyConflictInfo(action, cleanMods, binding.VirtualKey, win32Error, message, keptPriorBinding);
            LogWarning(action, display, win32Error);
            return false;
        }

        private void UnregisterActionInternal(HotkeyAction action)
        {
            if (!_registeredActions.Remove(action))
            {
                return;
            }

            if (_hwnd != IntPtr.Zero)
            {
                try
                {
                    _backend.UnregisterHotKey(_hwnd, (int)action, out _);
                }
                catch
                {
                    // Best-effort cleanup on shutdown/reconcile.
                }
            }
        }

        private HotkeyBinding GetOrCreateBindingInternal(HotkeyAction action)
        {
            string key = action.ToString();
            if (!_settings.Bindings.TryGetValue(key, out var binding) || binding == null)
            {
                var meta = MetadataByAction[action];
                binding = new HotkeyBinding(true, meta.DefaultModifiers, meta.DefaultVirtualKey);
                _settings.Bindings[key] = binding;
            }

            return binding;
        }

        private void LogWarning(HotkeyAction action, string shortcutDisplay, int win32Error)
        {
            if (_logger == null)
            {
                return;
            }

            string reason = win32Error == HotkeyModifiers.ErrorHotKeyAlreadyRegistered
                ? "already registered by another application"
                : "registration rejected by Windows";

            _logger($"[WARN] Global hotkey conflict for {action} ({shortcutDisplay}): Win32 error {win32Error} ({reason}).");
        }

        private static string BuildConflictMessage(HotkeyAction action, string shortcutDisplay, int win32Error, bool keptPriorBinding)
        {
            string suffix = keptPriorBinding ? " Kept prior shortcut." : string.Empty;
            if (win32Error == HotkeyModifiers.ErrorHotKeyAlreadyRegistered)
            {
                return $"{shortcutDisplay} is already in use by another app (Win32 error {win32Error}).{suffix}";
            }

            return $"Could not register {shortcutDisplay} for {MetadataByAction[action].DisplayName} (Win32 error {win32Error}).{suffix}";
        }

        public static bool IsValidKeyCombination(uint modifiers, uint virtualKey)
        {
            uint cleanMods = modifiers & HotkeyModifiers.ValidModifierMask;
            return cleanMods != HotkeyModifiers.None
                && virtualKey != 0
                && !IsModifierOnlyVirtualKey(virtualKey);
        }

        public static bool IsModifierOnlyVirtualKey(uint virtualKey)
        {
            return virtualKey switch
            {
                0x10 => true, // VK_SHIFT
                0x11 => true, // VK_CONTROL
                0x12 => true, // VK_MENU (Alt)
                0x1B => true, // VK_ESCAPE
                0x5B => true, // VK_LWIN
                0x5C => true, // VK_RWIN
                0xA0 => true, // VK_LSHIFT
                0xA1 => true, // VK_RSHIFT
                0xA2 => true, // VK_LCONTROL
                0xA3 => true, // VK_RCONTROL
                0xA4 => true, // VK_LMENU
                0xA5 => true, // VK_RMENU
                _ => false
            };
        }

        public static string FormatShortcut(uint modifiers, uint virtualKey)
        {
            var parts = new List<string>(5);
            if ((modifiers & HotkeyModifiers.Win) != 0) parts.Add("Win");
            if ((modifiers & HotkeyModifiers.Control) != 0) parts.Add("Ctrl");
            if ((modifiers & HotkeyModifiers.Alt) != 0) parts.Add("Alt");
            if ((modifiers & HotkeyModifiers.Shift) != 0) parts.Add("Shift");
            parts.Add(GetVirtualKeyDisplayName(virtualKey));
            return string.Join("+", parts);
        }

        public static string GetVirtualKeyDisplayName(uint virtualKey)
        {
            if (virtualKey >= 0x41 && virtualKey <= 0x5A) // A-Z
            {
                return ((char)virtualKey).ToString();
            }

            if (virtualKey >= 0x30 && virtualKey <= 0x39) // 0-9
            {
                return ((char)virtualKey).ToString();
            }

            if (virtualKey >= 0x70 && virtualKey <= 0x87) // F1-F24
            {
                return $"F{virtualKey - 0x6F}";
            }

            return virtualKey switch
            {
                0x08 => "Backspace",
                0x09 => "Tab",
                0x0D => "Enter",
                0x20 => "Space",
                0x21 => "PageUp",
                0x22 => "PageDown",
                0x23 => "End",
                0x24 => "Home",
                0x25 => "Left",
                0x26 => "Up",
                0x27 => "Right",
                0x28 => "Down",
                0x2D => "Insert",
                0x2E => "Delete",
                0xBA => ";",
                0xBB => "=",
                0xBC => ",",
                0xBD => "-",
                0xBE => ".",
                0xBF => "/",
                0xC0 => "`",
                0xDB => "[",
                0xDC => "\\",
                0xDD => "]",
                0xDE => "'",
                _ => $"Key 0x{virtualKey:X2}"
            };
        }
    }
}
