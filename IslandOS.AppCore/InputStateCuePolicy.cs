using System;
using System.Collections.Generic;
using System.Globalization;

namespace IslandOS.UI
{
    /// <summary>
    /// Privacy-safe classification of a Raw Input keyboard event.
    /// Carries zero virtual key codes, scan codes, or character data.
    /// </summary>
    public enum RawKeyboardCueAction
    {
        None = 0,
        CapsLockToggle = 1,
        NumLockToggle = 2,
        TypingBurstTick = 3,
        LayoutHotkeyCheck = 4
    }

    /// <summary>
    /// Pure, WinRT-free policy for privacy-safe Raw Input classification,
    /// HKL-to-ISO keyboard layout formatting, and per-window cooldown / password cache tracking.
    /// </summary>
    public static class InputStateCuePolicy
    {
        public const uint RIM_TYPEKEYBOARD = 1;
        public const ushort RI_KEY_BREAK = 0x0001;

        public const ushort VK_SHIFT = 0x10;
        public const ushort VK_CONTROL = 0x11;
        public const ushort VK_MENU = 0x12; // Alt
        public const ushort VK_CAPITAL = 0x14;
        public const ushort VK_SPACE = 0x20;
        public const ushort VK_LWIN = 0x5B;
        public const ushort VK_RWIN = 0x5C;
        public const ushort VK_NUMLOCK = 0x90;
        public const ushort VK_LSHIFT = 0xA0;
        public const ushort VK_RSHIFT = 0xA1;
        public const ushort VK_LCONTROL = 0xA2;
        public const ushort VK_RCONTROL = 0xA3;
        public const ushort VK_LMENU = 0xA4;
        public const ushort VK_RMENU = 0xA5;

        public const string CapsLockWarningTitle = "Caps Lock Warning";
        public const string CapsLockWarningCoalesceKey = "device:Caps Lock Warning";
        public const string NumLockTitle = "Num Lock";
        public const string KeyboardLayoutTitle = "Keyboard Layout";

        public const long DefaultTypingBurstDebounceMs = 1500;
        public const long DefaultPerWindowCooldownMs = 15000;
        public const int DefaultUiaTimeoutMs = 200;

        /// <summary>
        /// Returns true only for standard ASCII alphanumeric typing keys ('0'-'9', 'A'-'Z').
        /// </summary>
        public static bool IsAlphanumericTypingKey(ushort vKey)
        {
            return (vKey >= 0x30 && vKey <= 0x39) || (vKey >= 0x41 && vKey <= 0x5A);
        }

        /// <summary>
        /// Returns true when the key could complete a Windows keyboard layout switch chord
        /// (Win+Space, Alt+Shift, or Ctrl+Shift) given whether a companion layout modifier is held.
        /// </summary>
        public static bool IsLayoutHotkeyCandidate(ushort vKey, bool isLayoutModifierHeld)
        {
            if (!isLayoutModifierHeld)
            {
                return false;
            }

            return vKey == VK_SPACE
                || vKey == VK_SHIFT
                || vKey == VK_LSHIFT
                || vKey == VK_RSHIFT
                || vKey == VK_MENU
                || vKey == VK_LMENU
                || vKey == VK_RMENU
                || vKey == VK_CONTROL
                || vKey == VK_LCONTROL
                || vKey == VK_RCONTROL
                || vKey == VK_LWIN
                || vKey == VK_RWIN;
        }

        /// <summary>
        /// Classifies a Raw Input keyboard packet into a privacy-safe cue action.
        /// Never returns or retains virtual key codes, scan codes, or character values.
        /// </summary>
        public static RawKeyboardCueAction ClassifyRawKeyboardInput(
            uint rawInputType,
            ushort vKey,
            ushort flags,
            bool isCapsLockOn,
            bool isLayoutModifierHeld = false)
        {
            if (rawInputType != RIM_TYPEKEYBOARD)
            {
                return RawKeyboardCueAction.None;
            }

            if (vKey == VK_CAPITAL)
            {
                return RawKeyboardCueAction.CapsLockToggle;
            }

            if (vKey == VK_NUMLOCK)
            {
                return RawKeyboardCueAction.NumLockToggle;
            }

            if (IsLayoutHotkeyCandidate(vKey, isLayoutModifierHeld))
            {
                return RawKeyboardCueAction.LayoutHotkeyCheck;
            }

            bool isKeyDown = (flags & RI_KEY_BREAK) == 0;
            if (isCapsLockOn && isKeyDown && IsAlphanumericTypingKey(vKey))
            {
                return RawKeyboardCueAction.TypingBurstTick;
            }

            return RawKeyboardCueAction.None;
        }

        /// <summary>
        /// Maps a Win32 HKL (keyboard layout handle) to a short uppercase ISO 639-1 language code
        /// (such as "EN", "FR", "DE"). Returns false for invalid or unresolvable handles.
        /// </summary>
        public static bool TryFormatKeyboardLayoutCode(IntPtr hkl, out string isoCode)
        {
            isoCode = string.Empty;
            if (hkl == IntPtr.Zero)
            {
                return false;
            }

            int langId = unchecked((int)(hkl.ToInt64() & 0xFFFF));
            if (langId <= 0)
            {
                return false;
            }

            int primaryLangId = langId & 0x03FF;
            if (TryResolvePrimaryLanguageCode(primaryLangId, out string mapped))
            {
                isoCode = mapped;
                return true;
            }

            try
            {
                var culture = CultureInfo.GetCultureInfo(langId);
                string twoLetter = culture.TwoLetterISOLanguageName;
                if (!string.IsNullOrWhiteSpace(twoLetter) &&
                    !string.Equals(twoLetter, "iv", StringComparison.OrdinalIgnoreCase))
                {
                    isoCode = twoLetter.ToUpperInvariant();
                    return true;
                }
            }
            catch (CultureNotFoundException)
            {
            }
            catch (ArgumentException)
            {
            }

            return false;
        }

        /// <summary>
        /// Formats a compact collapsed pill badge for keyboard layout transitions (e.g. "EN → FR").
        /// </summary>
        public static string FormatLayoutTransitionSubtitle(string previousCode, string currentCode)
        {
            string curr = (currentCode ?? string.Empty).Trim().ToUpperInvariant();
            string prev = (previousCode ?? string.Empty).Trim().ToUpperInvariant();

            if (string.IsNullOrEmpty(curr))
            {
                return string.Empty;
            }

            if (!string.IsNullOrEmpty(prev) && !string.Equals(prev, curr, StringComparison.Ordinal))
            {
                return $"{prev} \u2192 {curr}";
            }

            return curr;
        }

        private static bool TryResolvePrimaryLanguageCode(int primaryLangId, out string isoCode)
        {
            isoCode = primaryLangId switch
            {
                0x01 => "AR",
                0x02 => "BG",
                0x03 => "CA",
                0x04 => "ZH",
                0x05 => "CS",
                0x06 => "DA",
                0x07 => "DE",
                0x08 => "EL",
                0x09 => "EN",
                0x0A => "ES",
                0x0B => "FI",
                0x0C => "FR",
                0x0D => "HE",
                0x0E => "HU",
                0x0F => "IS",
                0x10 => "IT",
                0x11 => "JA",
                0x12 => "KO",
                0x13 => "NL",
                0x14 => "NO",
                0x15 => "PL",
                0x16 => "PT",
                0x18 => "RO",
                0x19 => "RU",
                0x1A => "HR",
                0x1B => "SK",
                0x1C => "SQ",
                0x1D => "SV",
                0x1E => "TH",
                0x1F => "TR",
                0x20 => "UR",
                0x21 => "ID",
                0x22 => "UK",
                0x23 => "BE",
                0x24 => "SL",
                0x25 => "ET",
                0x26 => "LV",
                0x27 => "LT",
                0x29 => "FA",
                0x2A => "VI",
                0x2B => "HY",
                0x2D => "EU",
                0x39 => "HI",
                0x3E => "MS",
                0x49 => "TA",
                0x64 => "FIL",
                _ => string.Empty
            };

            return isoCode.Length > 0;
        }
    }

    /// <summary>
    /// Stateful, thread-safe coordinator for per-HWND password check caching,
    /// per-window Caps Lock warning cooldowns, typing-burst debouncing, and layout change tracking.
    /// Stores zero keystroke data or window text.
    /// </summary>
    public sealed class InputStateCueTracker
    {
        private readonly object _lock = new object();
        private readonly long _burstDebounceMs;
        private readonly long _perWindowCooldownMs;
        private readonly Dictionary<IntPtr, long> _lastWarningByHwnd = new Dictionary<IntPtr, long>();

        private IntPtr _currentHwnd = IntPtr.Zero;
        private bool _hasCachedPasswordState;
        private bool _cachedIsPassword;
        private long _lastBurstProcessedMs = long.MinValue;
        private string _lastKeyboardLayoutCode = string.Empty;

        public InputStateCueTracker(
            long burstDebounceMs = InputStateCuePolicy.DefaultTypingBurstDebounceMs,
            long perWindowCooldownMs = InputStateCuePolicy.DefaultPerWindowCooldownMs)
        {
            _burstDebounceMs = Math.Max(0, burstDebounceMs);
            _perWindowCooldownMs = Math.Max(0, perWindowCooldownMs);
        }

        public IntPtr CurrentForegroundHwnd
        {
            get
            {
                lock (_lock)
                {
                    return _currentHwnd;
                }
            }
        }

        public string CurrentKeyboardLayoutCode
        {
            get
            {
                lock (_lock)
                {
                    return _lastKeyboardLayoutCode;
                }
            }
        }

        /// <summary>
        /// Invalidates the per-HWND password cache when foreground focus switches to a new window.
        /// Returns true if the foreground HWND actually changed.
        /// </summary>
        public bool OnForegroundChanged(IntPtr hwnd)
        {
            lock (_lock)
            {
                if (hwnd == _currentHwnd)
                {
                    return false;
                }

                _currentHwnd = hwnd;
                _hasCachedPasswordState = false;
                _cachedIsPassword = false;
                _lastBurstProcessedMs = long.MinValue;

                if (_lastWarningByHwnd.Count > 64)
                {
                    _lastWarningByHwnd.Clear();
                }

                return true;
            }
        }

        /// <summary>
        /// Clears password cache and per-window warning cooldowns when Caps Lock is turned OFF.
        /// </summary>
        public void OnCapsLockTurnedOff()
        {
            lock (_lock)
            {
                _hasCachedPasswordState = false;
                _cachedIsPassword = false;
                _lastBurstProcessedMs = long.MinValue;
                _lastWarningByHwnd.Clear();
            }
        }

        /// <summary>
        /// Resets all tracked state (e.g., when monitoring stops/restarts).
        /// </summary>
        public void Reset()
        {
            lock (_lock)
            {
                _currentHwnd = IntPtr.Zero;
                _hasCachedPasswordState = false;
                _cachedIsPassword = false;
                _lastBurstProcessedMs = long.MinValue;
                _lastWarningByHwnd.Clear();
                _lastKeyboardLayoutCode = string.Empty;
            }
        }

        public bool TryGetCachedPasswordState(IntPtr hwnd, out bool isPassword)
        {
            lock (_lock)
            {
                if (hwnd != IntPtr.Zero && hwnd == _currentHwnd && _hasCachedPasswordState)
                {
                    isPassword = _cachedIsPassword;
                    return true;
                }

                isPassword = false;
                return false;
            }
        }

        public void CachePasswordState(IntPtr hwnd, bool isPassword)
        {
            if (hwnd == IntPtr.Zero) return;

            lock (_lock)
            {
                if (_currentHwnd != hwnd)
                {
                    _currentHwnd = hwnd;
                    _lastBurstProcessedMs = long.MinValue;
                }

                _hasCachedPasswordState = true;
                _cachedIsPassword = isPassword;
            }
        }

        /// <summary>
        /// Determines whether a lazy UIAutomation password check should run on foreground focus change.
        /// Always returns false when Caps Lock is OFF.
        /// </summary>
        public bool ShouldCheckPasswordOnFocus(IntPtr hwnd, bool isCapsLockOn)
        {
            if (!isCapsLockOn || hwnd == IntPtr.Zero)
            {
                return false;
            }

            lock (_lock)
            {
                if (hwnd == _currentHwnd && _hasCachedPasswordState)
                {
                    return false;
                }

                return true;
            }
        }

        /// <summary>
        /// Applies burst debounce and per-window cooldown gating for typing-burst ticks.
        /// Always returns false when Caps Lock is OFF.
        /// </summary>
        public bool ShouldProcessTypingBurst(IntPtr hwnd, bool isCapsLockOn, long nowMs)
        {
            if (!isCapsLockOn || hwnd == IntPtr.Zero)
            {
                return false;
            }

            lock (_lock)
            {
                if (hwnd != _currentHwnd)
                {
                    _currentHwnd = hwnd;
                    _hasCachedPasswordState = false;
                    _cachedIsPassword = false;
                    _lastBurstProcessedMs = long.MinValue;
                }

                if (_lastBurstProcessedMs != long.MinValue && (nowMs - _lastBurstProcessedMs) < _burstDebounceMs)
                {
                    return false;
                }

                if (_lastWarningByHwnd.TryGetValue(hwnd, out long lastWarnMs) &&
                    (nowMs - lastWarnMs) < _perWindowCooldownMs)
                {
                    return false;
                }

                _lastBurstProcessedMs = nowMs;
                return true;
            }
        }

        /// <summary>
        /// Attempts to consume the per-window Caps Lock warning budget for <paramref name="hwnd"/>.
        /// Returns true at most once per focused window until focus changes or cooldown expires.
        /// </summary>
        public bool TryConsumeCapsLockWarning(IntPtr hwnd, long nowMs)
        {
            if (hwnd == IntPtr.Zero)
            {
                return false;
            }

            lock (_lock)
            {
                if (_lastWarningByHwnd.TryGetValue(hwnd, out long lastWarnMs) &&
                    (nowMs - lastWarnMs) < _perWindowCooldownMs)
                {
                    return false;
                }

                _lastWarningByHwnd[hwnd] = nowMs;
                return true;
            }
        }

        /// <summary>
        /// Updates the observed keyboard layout ISO code.
        /// Returns true only when transitioning from a previously known layout to a different layout.
        /// </summary>
        public bool UpdateKeyboardLayout(string newIsoCode, out string previousIsoCode)
        {
            previousIsoCode = string.Empty;
            string normalized = (newIsoCode ?? string.Empty).Trim().ToUpperInvariant();
            if (normalized.Length == 0)
            {
                return false;
            }

            lock (_lock)
            {
                if (_lastKeyboardLayoutCode.Length == 0)
                {
                    _lastKeyboardLayoutCode = normalized;
                    return false;
                }

                if (string.Equals(_lastKeyboardLayoutCode, normalized, StringComparison.Ordinal))
                {
                    return false;
                }

                previousIsoCode = _lastKeyboardLayoutCode;
                _lastKeyboardLayoutCode = normalized;
                return true;
            }
        }
    }
}
