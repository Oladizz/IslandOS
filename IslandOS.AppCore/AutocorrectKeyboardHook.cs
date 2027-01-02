using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace IslandOS.UI
{
    public enum AutocorrectSuggestionShortcutKind
    {
        None = 0,
        IgnoreBareModifier = 1,
        NavigatePrev = 2,
        NavigateNext = 3,
        AcceptSelected = 4,
        PickChip0 = 5,
        PickChip1 = 6,
        PickChip2 = 7,
        Dismiss = 8
    }

    /// <summary>
    /// Lightweight low-level keyboard hook for Android-style desktop autocorrect.
    /// Installed only while Autocorrect is enabled, skips injected keys, password fields,
    /// IslandOS's own window, and configured code/terminal apps. Never logs keystrokes.
    /// </summary>
    public sealed class AutocorrectKeyboardHook : IDisposable
    {
        private const int WhKeyboardLl = 13;
        private const int WmKeyDown = 0x0100;
        private const int WmSysKeyDown = 0x0104;
        private const uint LlkhfInjected = 0x00000010;

        private const int VkBack = 0x08;
        private const int VkTab = 0x09;
        private const int VkReturn = 0x0D;
        private const int VkEscape = 0x1B;
        private const int VkLeft = 0x25;
        private const int VkUp = 0x26;
        private const int VkRight = 0x27;
        private const int VkDown = 0x28;
        private const int VkDelete = 0x2E;
        private const int Vk1 = 0x31;
        private const int Vk2 = 0x32;
        private const int Vk3 = 0x33;
        private const int VkNumPad1 = 0x61;
        private const int VkNumPad2 = 0x62;
        private const int VkNumPad3 = 0x63;
        private const int VkShift = 0x10;
        private const int VkControl = 0x11;
        private const int VkMenu = 0x12;
        private const int VkCapital = 0x14;
        private const int VkLWin = 0x5B;
        private const int VkRWin = 0x5C;
        private const int VkLShift = 0xA0;
        private const int VkRShift = 0xA1;
        private const int VkLControl = 0xA2;
        private const int VkRControl = 0xA3;
        private const int VkLMenu = 0xA4;
        private const int VkRMenu = 0xA5;
        private const ushort VkMenuMask = 0xE8;

        private const uint InputKeyboard = 1;
        private const uint KeyEventFKeyUp = 0x0002;
        private const uint KeyEventFUnicode = 0x0004;
        private const int GwlStyle = -16;
        private const int EsPassword = 0x0020;

        // "ISLA" tag stamped on all SendInput events so our hook never recurses on its own replacements.
        public static readonly IntPtr AutocorrectExtraInfoTag = new IntPtr(0x49534C41);

        [StructLayout(LayoutKind.Sequential)]
        private struct KbdLlHookStruct
        {
            public uint vkCode;
            public uint scanCode;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Input
        {
            public uint type;
            public InputUnion U;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct InputUnion
        {
            [FieldOffset(0)] public MouseInput mi;
            [FieldOffset(0)] public KeybdInput ki;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MouseInput
        {
            public int dx, dy;
            public uint mouseData, dwFlags, time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KeybdInput
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct GuiThreadInfo
        {
            public int cbSize;
            public uint flags;
            public IntPtr hwndActive;
            public IntPtr hwndFocus;
            public IntPtr hwndCapture;
            public IntPtr hwndMenuOwner;
            public IntPtr hwndMoveSize;
            public IntPtr hwndCaret;
            public Rect rcCaret;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Rect
        {
            public int Left, Top, Right, Bottom;
        }

        private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", EntryPoint = "SetWindowsHookExW", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", EntryPoint = "UnhookWindowsHookEx", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll", EntryPoint = "CallNextHookEx")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr GetModuleHandle(string lpModuleName);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern short GetKeyState(int nVirtKey);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern short GetAsyncKeyState(int vKey);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool GetGUIThreadInfo(uint idThread, ref GuiThreadInfo lpgui);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr GetKeyboardLayout(uint idThread);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int ToUnicodeEx(
            uint wVirtKey,
            uint wScanCode,
            byte[] lpKeyState,
            [Out] char[] pwszBuff,
            int cchBuff,
            uint wFlags,
            IntPtr dwhkl);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint SendInput(uint nInputs, Input[] pInputs, int cbSize);

        private readonly AndroidAutocorrectEngine _engine;
        private readonly IntPtr _ownHwnd;
        private readonly Action<Action> _dispatchPost;
        private readonly Action<AutocorrectReplacement> _applyReplacementCallback;
        private readonly LowLevelKeyboardProc _hookProc;
        private IntPtr _hookHandle;
        private IntPtr _lastForegroundHwnd;
        private uint _cachedPid;
        private string _cachedProcessName = string.Empty;
        private bool _disposed;

        public AutocorrectKeyboardHook(
            AndroidAutocorrectEngine engine,
            IntPtr ownHwnd,
            Action<Action> dispatchPost,
            Action<AutocorrectReplacement> applyReplacementOverride = null)
        {
            _engine = engine ?? throw new ArgumentNullException(nameof(engine));
            _ownHwnd = ownHwnd;
            _dispatchPost = dispatchPost;
            _applyReplacementCallback = applyReplacementOverride ?? ApplyReplacement;
            _hookProc = HookCallback;
        }

        public bool IsInstalled => _hookHandle != IntPtr.Zero;

        public bool Start()
        {
            if (_disposed || _hookHandle != IntPtr.Zero) return _hookHandle != IntPtr.Zero;
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return false;

            try
            {
                IntPtr moduleHandle = GetModuleHandle(null);
                _hookHandle = SetWindowsHookEx(WhKeyboardLl, _hookProc, moduleHandle, 0);
                return _hookHandle != IntPtr.Zero;
            }
            catch
            {
                _hookHandle = IntPtr.Zero;
                return false;
            }
        }

        public void Stop()
        {
            if (_hookHandle == IntPtr.Zero) return;
            try
            {
                UnhookWindowsHookEx(_hookHandle);
            }
            catch { }
            finally
            {
                _hookHandle = IntPtr.Zero;
                _engine.ClearBuffer();
            }
        }

        public static AutocorrectSuggestionShortcutKind EvaluateSuggestionShortcut(
            uint vkCode,
            bool shift,
            bool ctrl,
            bool alt,
            bool win,
            int visibleSuggestionCount)
        {
            if (visibleSuggestionCount < 2)
            {
                return AutocorrectSuggestionShortcutKind.None;
            }

            if (vkCode == VkShift || vkCode == VkLShift || vkCode == VkRShift ||
                vkCode == VkControl || vkCode == VkLControl || vkCode == VkRControl ||
                vkCode == VkMenu || vkCode == VkLMenu || vkCode == VkRMenu ||
                vkCode == VkLWin || vkCode == VkRWin)
            {
                return AutocorrectSuggestionShortcutKind.IgnoreBareModifier;
            }

            if (alt && !ctrl && !win)
            {
                return vkCode switch
                {
                    VkLeft => AutocorrectSuggestionShortcutKind.NavigatePrev,
                    VkRight => AutocorrectSuggestionShortcutKind.NavigateNext,
                    Vk1 or VkNumPad1 => AutocorrectSuggestionShortcutKind.PickChip0,
                    Vk2 or VkNumPad2 => AutocorrectSuggestionShortcutKind.PickChip1,
                    Vk3 or VkNumPad3 => visibleSuggestionCount >= 3
                        ? AutocorrectSuggestionShortcutKind.PickChip2
                        : AutocorrectSuggestionShortcutKind.None,
                    VkReturn => AutocorrectSuggestionShortcutKind.AcceptSelected,
                    _ => AutocorrectSuggestionShortcutKind.None
                };
            }

            if (!ctrl && !alt && !win)
            {
                return vkCode switch
                {
                    VkTab => shift
                        ? AutocorrectSuggestionShortcutKind.NavigateNext
                        : AutocorrectSuggestionShortcutKind.AcceptSelected,
                    VkEscape => AutocorrectSuggestionShortcutKind.Dismiss,
                    _ => AutocorrectSuggestionShortcutKind.None
                };
            }

            return AutocorrectSuggestionShortcutKind.None;
        }

        private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                if (nCode >= 0 && lParam != IntPtr.Zero && _engine.Enabled)
                {
                    int msg = wParam.ToInt32();
                    if (msg == WmKeyDown || msg == WmSysKeyDown)
                    {
                        var kb = Marshal.PtrToStructure<KbdLlHookStruct>(lParam);
                        if ((kb.flags & LlkhfInjected) == 0 && kb.dwExtraInfo != AutocorrectExtraInfoTag)
                        {
                            if (ProcessKeyDown(kb.vkCode, kb.scanCode))
                            {
                                return new IntPtr(1);
                            }
                        }
                    }
                }
            }
            catch
            {
                // Never throw out of a WH_KEYBOARD_LL hook callback.
            }
            return CallNextHookEx(_hookHandle, nCode, wParam, lParam);
        }

        private bool ProcessKeyDown(uint vkCode, uint scanCode)
        {
            IntPtr fg = GetForegroundWindow();
            if (fg == IntPtr.Zero || fg == _ownHwnd)
            {
                _engine.ClearBuffer();
                _lastForegroundHwnd = fg;
                return false;
            }

            if (fg != _lastForegroundHwnd)
            {
                _lastForegroundHwnd = fg;
                _engine.ClearBuffer(resetSentenceStart: true, clearSessionIgnored: true);
            }

            uint threadId = GetWindowThreadProcessId(fg, out uint pid);
            if (_engine.SkipCodeApps && IsProcessSkipped(pid))
            {
                _engine.ClearBuffer();
                return false;
            }

            if (IsFocusedFieldPassword(threadId))
            {
                _engine.ClearBuffer();
                return false;
            }

            bool shift = (GetKeyState(VkShift) & 0x8000) != 0;
            bool ctrl = (GetKeyState(VkControl) & 0x8000) != 0;
            bool alt = (GetKeyState(VkMenu) & 0x8000) != 0;
            bool win = (GetKeyState(VkLWin) & 0x8000) != 0 || (GetKeyState(VkRWin) & 0x8000) != 0;

            int visibleCount = _engine.VisibleSuggestionCount;
            AutocorrectSuggestionShortcutKind shortcut = EvaluateSuggestionShortcut(vkCode, shift, ctrl, alt, win, visibleCount);
            if (shortcut != AutocorrectSuggestionShortcutKind.None)
            {
                switch (shortcut)
                {
                    case AutocorrectSuggestionShortcutKind.IgnoreBareModifier:
                        return false;
                    case AutocorrectSuggestionShortcutKind.NavigatePrev:
                        Dispatch(() =>
                        {
                            if (alt) SendMenuMaskKey();
                            _engine.NavigateSuggestions(-1);
                        });
                        return true;
                    case AutocorrectSuggestionShortcutKind.NavigateNext:
                        Dispatch(() =>
                        {
                            if (alt) SendMenuMaskKey();
                            _engine.NavigateSuggestions(1);
                        });
                        return true;
                    case AutocorrectSuggestionShortcutKind.AcceptSelected:
                        Dispatch(() =>
                        {
                            if (alt) SendMenuMaskKey();
                            var rep = _engine.ApplySelectedSuggestion();
                            if (rep != null) _applyReplacementCallback(rep);
                        });
                        return true;
                    case AutocorrectSuggestionShortcutKind.PickChip0:
                        Dispatch(() =>
                        {
                            SendMenuMaskKey();
                            var rep = _engine.ApplySuggestionChip(0);
                            if (rep != null) _applyReplacementCallback(rep);
                        });
                        return true;
                    case AutocorrectSuggestionShortcutKind.PickChip1:
                        Dispatch(() =>
                        {
                            SendMenuMaskKey();
                            var rep = _engine.ApplySuggestionChip(1);
                            if (rep != null) _applyReplacementCallback(rep);
                        });
                        return true;
                    case AutocorrectSuggestionShortcutKind.PickChip2:
                        Dispatch(() =>
                        {
                            SendMenuMaskKey();
                            var rep = _engine.ApplySuggestionChip(2);
                            if (rep != null) _applyReplacementCallback(rep);
                        });
                        return true;
                    case AutocorrectSuggestionShortcutKind.Dismiss:
                        Dispatch(() => _engine.ClearBuffer(resetSentenceStart: false));
                        return true;
                }
            }

            // Skip Ctrl/Alt/Win chords cleanly and reset word buffer.
            if (ctrl || alt || win)
            {
                _engine.ClearBuffer(resetSentenceStart: false);
                return false;
            }

            if (vkCode == VkBack)
            {
                Dispatch(() =>
                {
                    var undo = _engine.OnBackspace(triggerBackspaceAlreadyPassedThrough: true);
                    if (undo != null) _applyReplacementCallback(undo);
                });
                return false;
            }

            if (vkCode == VkReturn)
            {
                Dispatch(() => _engine.OnEnterPressed());
                return false;
            }

            if (vkCode == VkTab || vkCode == VkEscape || vkCode == VkDelete ||
                vkCode == VkLeft || vkCode == VkRight || vkCode == VkUp || vkCode == VkDown)
            {
                Dispatch(() => _engine.ClearBuffer(resetSentenceStart: false));
                return false;
            }

            char? translated = TryTranslateKey(vkCode, scanCode, threadId);
            if (translated.HasValue)
            {
                char ch = translated.Value;
                Dispatch(() =>
                {
                    var replacement = _engine.OnCharacterTyped(ch, triggerCharAlreadyPassedThrough: true);
                    if (replacement != null) _applyReplacementCallback(replacement);
                });
            }
            return false;
        }

        private bool IsProcessSkipped(uint pid)
        {
            if (pid == 0) return false;
            if (pid != _cachedPid)
            {
                _cachedPid = pid;
                try
                {
                    using var proc = Process.GetProcessById((int)pid);
                    _cachedProcessName = proc.ProcessName ?? string.Empty;
                }
                catch
                {
                    _cachedProcessName = string.Empty;
                }
            }
            return AndroidAutocorrectEngine.IsSkippedProcessName(_cachedProcessName);
        }

        private static bool IsFocusedFieldPassword(uint threadId)
        {
            if (threadId == 0) return false;
            try
            {
                var info = new GuiThreadInfo { cbSize = Marshal.SizeOf<GuiThreadInfo>() };
                if (GetGUIThreadInfo(threadId, ref info) && info.hwndFocus != IntPtr.Zero)
                {
                    int style = GetWindowLong(info.hwndFocus, GwlStyle);
                    return (style & EsPassword) != 0;
                }
            }
            catch { }
            return false;
        }

        private static char? TryTranslateKey(uint vkCode, uint scanCode, uint threadId)
        {
            var keyState = new byte[256];
            if ((GetKeyState(VkShift) & 0x8000) != 0) keyState[VkShift] = 0x80;
            if ((GetKeyState(VkCapital) & 0x0001) != 0) keyState[VkCapital] = 0x01;

            var buf = new char[4];
            IntPtr hkl = GetKeyboardLayout(threadId);
            // Flag 0x0004 (Win10 1607+): do not change keyboard state / dead keys.
            int rc = ToUnicodeEx(vkCode, scanCode, keyState, buf, buf.Length, 0x0004, hkl);
            if (rc == 1 && !char.IsControl(buf[0]))
            {
                return buf[0];
            }
            return null;
        }

        private void Dispatch(Action action)
        {
            if (_dispatchPost != null)
            {
                _dispatchPost(action);
            }
            else
            {
                action();
            }
        }

        private static void SendMenuMaskKey()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return;
            try
            {
                var inputs = new Input[]
                {
                    new Input
                    {
                        type = InputKeyboard,
                        U = new InputUnion
                        {
                            ki = new KeybdInput { wVk = VkMenuMask, wScan = 0, dwFlags = 0, dwExtraInfo = AutocorrectExtraInfoTag }
                        }
                    },
                    new Input
                    {
                        type = InputKeyboard,
                        U = new InputUnion
                        {
                            ki = new KeybdInput { wVk = VkMenuMask, wScan = 0, dwFlags = KeyEventFKeyUp, dwExtraInfo = AutocorrectExtraInfoTag }
                        }
                    }
                };
                SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>());
            }
            catch { }
        }

        public static void ApplyReplacement(AutocorrectReplacement replacement)
        {
            if (replacement == null) return;
            if (replacement.BackspacesToSend <= 0 && string.IsNullOrEmpty(replacement.TextToType)) return;
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return;

            try
            {
                string text = replacement.TextToType ?? string.Empty;
                int bs = Math.Max(0, replacement.BackspacesToSend);
                var inputs = new List<Input>((bs + text.Length) * 2 + 4);

                bool leftAltDown = (GetAsyncKeyState(VkLMenu) & 0x8000) != 0;
                bool rightAltDown = (GetAsyncKeyState(VkRMenu) & 0x8000) != 0;
                if (leftAltDown || rightAltDown)
                {
                    inputs.Add(new Input
                    {
                        type = InputKeyboard,
                        U = new InputUnion
                        {
                            ki = new KeybdInput { wVk = VkMenuMask, wScan = 0, dwFlags = 0, dwExtraInfo = AutocorrectExtraInfoTag }
                        }
                    });
                    inputs.Add(new Input
                    {
                        type = InputKeyboard,
                        U = new InputUnion
                        {
                            ki = new KeybdInput { wVk = VkMenuMask, wScan = 0, dwFlags = KeyEventFKeyUp, dwExtraInfo = AutocorrectExtraInfoTag }
                        }
                    });
                    if (leftAltDown)
                    {
                        inputs.Add(new Input
                        {
                            type = InputKeyboard,
                            U = new InputUnion
                            {
                                ki = new KeybdInput { wVk = VkLMenu, wScan = 0, dwFlags = KeyEventFKeyUp, dwExtraInfo = AutocorrectExtraInfoTag }
                            }
                        });
                    }
                    if (rightAltDown)
                    {
                        inputs.Add(new Input
                        {
                            type = InputKeyboard,
                            U = new InputUnion
                            {
                                ki = new KeybdInput { wVk = VkRMenu, wScan = 0, dwFlags = KeyEventFKeyUp, dwExtraInfo = AutocorrectExtraInfoTag }
                            }
                        });
                    }
                }

                for (int i = 0; i < bs; i++)
                {
                    inputs.Add(new Input
                    {
                        type = InputKeyboard,
                        U = new InputUnion
                        {
                            ki = new KeybdInput { wVk = VkBack, wScan = 0, dwFlags = 0, dwExtraInfo = AutocorrectExtraInfoTag }
                        }
                    });
                    inputs.Add(new Input
                    {
                        type = InputKeyboard,
                        U = new InputUnion
                        {
                            ki = new KeybdInput { wVk = VkBack, wScan = 0, dwFlags = KeyEventFKeyUp, dwExtraInfo = AutocorrectExtraInfoTag }
                        }
                    });
                }

                foreach (char ch in text)
                {
                    inputs.Add(new Input
                    {
                        type = InputKeyboard,
                        U = new InputUnion
                        {
                            ki = new KeybdInput { wVk = 0, wScan = ch, dwFlags = KeyEventFUnicode, dwExtraInfo = AutocorrectExtraInfoTag }
                        }
                    });
                    inputs.Add(new Input
                    {
                        type = InputKeyboard,
                        U = new InputUnion
                        {
                            ki = new KeybdInput { wVk = 0, wScan = ch, dwFlags = KeyEventFUnicode | KeyEventFKeyUp, dwExtraInfo = AutocorrectExtraInfoTag }
                        }
                    });
                }

                if (inputs.Count > 0)
                {
                    SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<Input>());
                }
            }
            catch { }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Stop();
        }
    }
}
