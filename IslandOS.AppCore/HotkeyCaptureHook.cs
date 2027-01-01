using System;
using System.Runtime.InteropServices;

namespace IslandOS.UI
{
    public readonly struct CapturedHotkeyEvent
    {
        public uint Modifiers { get; }
        public uint VirtualKey { get; }
        public bool IsEscape { get; }

        public CapturedHotkeyEvent(uint modifiers, uint virtualKey, bool isEscape = false)
        {
            Modifiers = modifiers & HotkeyModifiers.ValidModifierMask;
            VirtualKey = virtualKey;
            IsEscape = isEscape;
        }
    }

    public delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    public interface IHotkeyCaptureHookBackend
    {
        IntPtr InstallKeyboardHook(LowLevelKeyboardProc callback, out int win32Error);
        bool UninstallKeyboardHook(IntPtr hookHandle, out int win32Error);
        IntPtr CallNextHook(IntPtr hookHandle, int nCode, IntPtr wParam, IntPtr lParam);
        bool IsKeyDown(int virtualKey);
    }

    public sealed class Win32HotkeyCaptureHookBackend : IHotkeyCaptureHookBackend
    {
        private const int WhKeyboardLl = 13;

        [DllImport("user32.dll", EntryPoint = "SetWindowsHookExW", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr SetWindowsHookExWin32(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", EntryPoint = "UnhookWindowsHookEx", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnhookWindowsHookExWin32(IntPtr hhk);

        [DllImport("user32.dll", EntryPoint = "CallNextHookEx")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr CallNextHookExWin32(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", EntryPoint = "GetAsyncKeyState")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern short GetAsyncKeyStateWin32(int vKey);

        [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr GetModuleHandleWin32(string lpModuleName);

        public IntPtr InstallKeyboardHook(LowLevelKeyboardProc callback, out int win32Error)
        {
            IntPtr moduleHandle = GetModuleHandleWin32(null);
            IntPtr hook = SetWindowsHookExWin32(WhKeyboardLl, callback, moduleHandle, 0);
            win32Error = hook != IntPtr.Zero ? 0 : Marshal.GetLastWin32Error();
            return hook;
        }

        public bool UninstallKeyboardHook(IntPtr hookHandle, out int win32Error)
        {
            bool ok = UnhookWindowsHookExWin32(hookHandle);
            win32Error = ok ? 0 : Marshal.GetLastWin32Error();
            return ok;
        }

        public IntPtr CallNextHook(IntPtr hookHandle, int nCode, IntPtr wParam, IntPtr lParam)
        {
            return CallNextHookExWin32(hookHandle, nCode, wParam, lParam);
        }

        public bool IsKeyDown(int virtualKey)
        {
            return (GetAsyncKeyStateWin32(virtualKey) & 0x8000) != 0;
        }
    }

    /// <summary>
    /// Scoped Win32 WH_KEYBOARD_LL capture hook used only while remapping a shortcut in Settings.
    /// Intercepts Win, Ctrl, Alt, and Shift chords (including suppressing Start Menu activation
    /// for Win chords) and dispatches captured events asynchronously without blocking the hook thread.
    /// </summary>
    public sealed class HotkeyCaptureHook : IDisposable
    {
        internal const int WmKeyDown = 0x0100;
        internal const int WmKeyUp = 0x0101;
        internal const int WmSysKeyDown = 0x0104;
        internal const int WmSysKeyUp = 0x0105;

        private const uint VkShift = 0x10;
        private const uint VkControl = 0x11;
        private const uint VkMenu = 0x12;
        private const uint VkEscape = 0x1B;
        private const uint VkLWin = 0x5B;
        private const uint VkRWin = 0x5C;
        private const uint VkLShift = 0xA0;
        private const uint VkRShift = 0xA1;
        private const uint VkLControl = 0xA2;
        private const uint VkRControl = 0xA3;
        private const uint VkLMenu = 0xA4;
        private const uint VkRMenu = 0xA5;

        private static readonly IntPtr SwallowedResult = new IntPtr(1);

        private readonly object _sync = new object();
        private readonly IHotkeyCaptureHookBackend _backend;
        private readonly Action<CapturedHotkeyEvent> _onCaptured;
        private readonly Action<string> _logger;
        // Rooted in an instance field so GC cannot collect the callback while hooked.
        private readonly LowLevelKeyboardProc _hookProc;

        private IntPtr _hookHandle;
        private bool _disposed;

        private bool _leftWinDown;
        private bool _rightWinDown;
        private bool _swallowedLeftWin;
        private bool _swallowedRightWin;
        private bool _leftCtrlDown;
        private bool _rightCtrlDown;
        private bool _leftAltDown;
        private bool _rightAltDown;
        private bool _leftShiftDown;
        private bool _rightShiftDown;

        public HotkeyCaptureHook(
            Action<CapturedHotkeyEvent> onCaptured,
            IHotkeyCaptureHookBackend backend = null,
            Action<string> logger = null)
        {
            _onCaptured = onCaptured ?? throw new ArgumentNullException(nameof(onCaptured));
            _backend = backend ?? new Win32HotkeyCaptureHookBackend();
            _logger = logger;
            _hookProc = OnLowLevelKeyboardProc;
        }

        public bool IsActive
        {
            get
            {
                lock (_sync)
                {
                    return _hookHandle != IntPtr.Zero;
                }
            }
        }

        public bool Start()
        {
            lock (_sync)
            {
                if (_disposed)
                {
                    return false;
                }

                if (_hookHandle != IntPtr.Zero)
                {
                    return true;
                }

                ResetTrackedModifiers();
                IntPtr handle = _backend.InstallKeyboardHook(_hookProc, out int win32Error);
                if (handle == IntPtr.Zero)
                {
                    _logger?.Invoke($"[WARN] HotkeyCaptureHook failed to install WH_KEYBOARD_LL (Win32 error {win32Error}).");
                    return false;
                }

                _hookHandle = handle;
                return true;
            }
        }

        public void Stop()
        {
            IntPtr handleToRemove;
            lock (_sync)
            {
                handleToRemove = _hookHandle;
                _hookHandle = IntPtr.Zero;
                ResetTrackedModifiers();
            }

            if (handleToRemove != IntPtr.Zero)
            {
                try
                {
                    if (!_backend.UninstallKeyboardHook(handleToRemove, out int win32Error) && win32Error != 0)
                    {
                        _logger?.Invoke($"[WARN] HotkeyCaptureHook failed to uninstall WH_KEYBOARD_LL (Win32 error {win32Error}).");
                    }
                }
                catch
                {
                    // Best-effort cleanup so Stop/Dispose never throws during shutdown.
                }
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                _disposed = true;
            }

            Stop();
        }

        private IntPtr OnLowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam)
        {
            IntPtr currentHandle = _hookHandle;
            if (nCode < 0 || currentHandle == IntPtr.Zero || lParam == IntPtr.Zero)
            {
                return _backend.CallNextHook(currentHandle, nCode, wParam, lParam);
            }

            uint vkCode = (uint)Marshal.ReadInt32(lParam);
            return ProcessKeyboardMessage(currentHandle, nCode, wParam, lParam, vkCode);
        }

        internal IntPtr ProcessKeyboardMessage(int nCode, IntPtr wParam, IntPtr lParam, uint vkCode)
        {
            return ProcessKeyboardMessage(_hookHandle, nCode, wParam, lParam, vkCode);
        }

        private IntPtr ProcessKeyboardMessage(IntPtr currentHandle, int nCode, IntPtr wParam, IntPtr lParam, uint vkCode)
        {
            if (nCode < 0 || currentHandle == IntPtr.Zero)
            {
                return _backend.CallNextHook(currentHandle, nCode, wParam, lParam);
            }

            int msg = unchecked((int)wParam.ToInt64());
            bool isKeyDown = msg == WmKeyDown || msg == WmSysKeyDown;
            bool isKeyUp = msg == WmKeyUp || msg == WmSysKeyUp;

            if (!isKeyDown && !isKeyUp)
            {
                return _backend.CallNextHook(currentHandle, nCode, wParam, lParam);
            }

            try
            {
                if (HandleModifierKey(vkCode, isKeyDown, out bool swallowModifier))
                {
                    return swallowModifier
                        ? SwallowedResult
                        : _backend.CallNextHook(currentHandle, nCode, wParam, lParam);
                }

                if (isKeyUp)
                {
                    return _backend.CallNextHook(currentHandle, nCode, wParam, lParam);
                }

                if (vkCode == VkEscape)
                {
                    DispatchSafe(new CapturedHotkeyEvent(HotkeyModifiers.None, VkEscape, isEscape: true));
                    return SwallowedResult;
                }

                uint modifiers = GetActiveModifiers();
                DispatchSafe(new CapturedHotkeyEvent(modifiers, vkCode, isEscape: false));
                return SwallowedResult;
            }
            catch
            {
                // Never allow managed exceptions to cross the native Win32 hook boundary.
                return _backend.CallNextHook(currentHandle, nCode, wParam, lParam);
            }
        }

        private bool HandleModifierKey(uint vkCode, bool isKeyDown, out bool swallow)
        {
            swallow = false;
            switch (vkCode)
            {
                case VkLWin:
                    _leftWinDown = isKeyDown;
                    if (isKeyDown)
                    {
                        _swallowedLeftWin = true;
                        swallow = true;
                    }
                    else if (_swallowedLeftWin)
                    {
                        _swallowedLeftWin = false;
                        swallow = true;
                    }
                    return true;

                case VkRWin:
                    _rightWinDown = isKeyDown;
                    if (isKeyDown)
                    {
                        _swallowedRightWin = true;
                        swallow = true;
                    }
                    else if (_swallowedRightWin)
                    {
                        _swallowedRightWin = false;
                        swallow = true;
                    }
                    return true;

                case VkLControl:
                    _leftCtrlDown = isKeyDown;
                    return true;

                case VkRControl:
                    _rightCtrlDown = isKeyDown;
                    return true;

                case VkControl:
                    _leftCtrlDown = isKeyDown;
                    if (!isKeyDown) _rightCtrlDown = false;
                    return true;

                case VkLMenu:
                    _leftAltDown = isKeyDown;
                    return true;

                case VkRMenu:
                    _rightAltDown = isKeyDown;
                    return true;

                case VkMenu:
                    _leftAltDown = isKeyDown;
                    if (!isKeyDown) _rightAltDown = false;
                    return true;

                case VkLShift:
                    _leftShiftDown = isKeyDown;
                    return true;

                case VkRShift:
                    _rightShiftDown = isKeyDown;
                    return true;

                case VkShift:
                    _leftShiftDown = isKeyDown;
                    if (!isKeyDown) _rightShiftDown = false;
                    return true;

                default:
                    return false;
            }
        }

        private uint GetActiveModifiers()
        {
            uint modifiers = HotkeyModifiers.None;

            if (_leftWinDown || _rightWinDown || _backend.IsKeyDown((int)VkLWin) || _backend.IsKeyDown((int)VkRWin))
            {
                modifiers |= HotkeyModifiers.Win;
            }

            if (_leftCtrlDown || _rightCtrlDown || _backend.IsKeyDown((int)VkControl))
            {
                modifiers |= HotkeyModifiers.Control;
            }

            if (_leftAltDown || _rightAltDown || _backend.IsKeyDown((int)VkMenu))
            {
                modifiers |= HotkeyModifiers.Alt;
            }

            if (_leftShiftDown || _rightShiftDown || _backend.IsKeyDown((int)VkShift))
            {
                modifiers |= HotkeyModifiers.Shift;
            }

            return modifiers;
        }

        private void ResetTrackedModifiers()
        {
            _leftWinDown = false;
            _rightWinDown = false;
            _swallowedLeftWin = false;
            _swallowedRightWin = false;
            _leftCtrlDown = false;
            _rightCtrlDown = false;
            _leftAltDown = false;
            _rightAltDown = false;
            _leftShiftDown = false;
            _rightShiftDown = false;
        }

        private void DispatchSafe(CapturedHotkeyEvent captured)
        {
            try
            {
                _onCaptured(captured);
            }
            catch
            {
                // Callback exceptions must never escape the low-level hook proc.
            }
        }
    }
}
