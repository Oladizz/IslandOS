using System;
using System.Collections.Generic;
using IslandOS.UI;
using Xunit;

namespace IslandOS.Tests
{
    public class HotkeyCaptureHookTests
    {
        private sealed class FakeHookBackend : IHotkeyCaptureHookBackend
        {
            public IntPtr NextHandle { get; set; } = new IntPtr(0xCAFE);
            public int InstallCalls { get; private set; }
            public int UninstallCalls { get; private set; }
            public int CallNextHookCalls { get; private set; }
            public LowLevelKeyboardProc InstalledCallback { get; private set; }
            public HashSet<int> DownKeys { get; } = new HashSet<int>();

            public IntPtr InstallKeyboardHook(LowLevelKeyboardProc callback, out int win32Error)
            {
                InstallCalls++;
                if (NextHandle == IntPtr.Zero)
                {
                    win32Error = 5;
                    return IntPtr.Zero;
                }

                InstalledCallback = callback;
                win32Error = 0;
                return NextHandle;
            }

            public bool UninstallKeyboardHook(IntPtr hookHandle, out int win32Error)
            {
                UninstallCalls++;
                InstalledCallback = null;
                win32Error = 0;
                return true;
            }

            public IntPtr CallNextHook(IntPtr hookHandle, int nCode, IntPtr wParam, IntPtr lParam)
            {
                CallNextHookCalls++;
                return IntPtr.Zero;
            }

            public bool IsKeyDown(int virtualKey) => DownKeys.Contains(virtualKey);
        }

        [Fact]
        public void StartStopDispose_AreScopedAndIdempotent()
        {
            var backend = new FakeHookBackend();
            var events = new List<CapturedHotkeyEvent>();
            using var hook = new HotkeyCaptureHook(events.Add, backend);

            Assert.False(hook.IsActive);

            Assert.True(hook.Start());
            Assert.True(hook.IsActive);
            Assert.Equal(1, backend.InstallCalls);

            // Second Start is a no-op.
            Assert.True(hook.Start());
            Assert.Equal(1, backend.InstallCalls);

            hook.Stop();
            Assert.False(hook.IsActive);
            Assert.Equal(1, backend.UninstallCalls);

            // Second Stop is a no-op.
            hook.Stop();
            Assert.Equal(1, backend.UninstallCalls);

            // Can restart and Dispose cleans up active hook.
            Assert.True(hook.Start());
            Assert.True(hook.IsActive);
            hook.Dispose();
            Assert.False(hook.IsActive);
            Assert.Equal(2, backend.UninstallCalls);

            // Start after Dispose fails cleanly.
            Assert.False(hook.Start());
            Assert.False(hook.IsActive);
        }

        [Fact]
        public void Start_WhenInstallFails_LogsWarningAndStaysInactive()
        {
            var backend = new FakeHookBackend { NextHandle = IntPtr.Zero };
            var logs = new List<string>();
            using var hook = new HotkeyCaptureHook(_ => { }, backend, logs.Add);

            Assert.False(hook.Start());
            Assert.False(hook.IsActive);
            Assert.Single(logs);
            Assert.Contains("WH_KEYBOARD_LL", logs[0]);
        }

        [Fact]
        public void WinShiftP_CapturesWinChordAndSwallowsWinKeyToSuppressStartMenu()
        {
            var backend = new FakeHookBackend();
            var events = new List<CapturedHotkeyEvent>();
            using var hook = new HotkeyCaptureHook(events.Add, backend);
            Assert.True(hook.Start());

            // LWin down -> swallowed so Windows Shell never sees Win key pressed.
            IntPtr winDownResult = hook.ProcessKeyboardMessage(0, new IntPtr(HotkeyCaptureHook.WmKeyDown), IntPtr.Zero, 0x5B);
            Assert.Equal(new IntPtr(1), winDownResult);
            Assert.Equal(0, backend.CallNextHookCalls);
            Assert.Empty(events);

            // LShift down -> tracked and forwarded so Shift state stays consistent.
            IntPtr shiftDownResult = hook.ProcessKeyboardMessage(0, new IntPtr(HotkeyCaptureHook.WmKeyDown), IntPtr.Zero, 0xA0);
            Assert.Equal(IntPtr.Zero, shiftDownResult);
            Assert.Equal(1, backend.CallNextHookCalls);
            Assert.Empty(events);

            // P down -> emits Win+Shift+P and swallows keydown.
            IntPtr pDownResult = hook.ProcessKeyboardMessage(0, new IntPtr(HotkeyCaptureHook.WmKeyDown), IntPtr.Zero, 0x50);
            Assert.Equal(new IntPtr(1), pDownResult);
            Assert.Single(events);
            Assert.False(events[0].IsEscape);
            Assert.Equal(HotkeyModifiers.Win | HotkeyModifiers.Shift, events[0].Modifiers);
            Assert.Equal(0x50u, events[0].VirtualKey);

            // LWin up -> swallowed so Start Menu does not activate.
            IntPtr winUpResult = hook.ProcessKeyboardMessage(0, new IntPtr(HotkeyCaptureHook.WmKeyUp), IntPtr.Zero, 0x5B);
            Assert.Equal(new IntPtr(1), winUpResult);
            Assert.Equal(1, backend.CallNextHookCalls);
        }

        [Fact]
        public void CtrlAltShiftR_ViaSysKeyDown_CapturesAllThreeModifiers()
        {
            var backend = new FakeHookBackend();
            var events = new List<CapturedHotkeyEvent>();
            using var hook = new HotkeyCaptureHook(events.Add, backend);
            Assert.True(hook.Start());

            hook.ProcessKeyboardMessage(0, new IntPtr(HotkeyCaptureHook.WmKeyDown), IntPtr.Zero, 0xA2);    // LCtrl
            hook.ProcessKeyboardMessage(0, new IntPtr(HotkeyCaptureHook.WmSysKeyDown), IntPtr.Zero, 0xA4); // LAlt
            hook.ProcessKeyboardMessage(0, new IntPtr(HotkeyCaptureHook.WmSysKeyDown), IntPtr.Zero, 0xA0); // LShift

            IntPtr rDownResult = hook.ProcessKeyboardMessage(0, new IntPtr(HotkeyCaptureHook.WmSysKeyDown), IntPtr.Zero, 0x52);
            Assert.Equal(new IntPtr(1), rDownResult);
            Assert.Single(events);
            Assert.False(events[0].IsEscape);
            Assert.Equal(HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.Shift, events[0].Modifiers);
            Assert.Equal(0x52u, events[0].VirtualKey);
        }

        [Fact]
        public void EscapeAndBareKey_AreCapturedAndSwallowed()
        {
            var backend = new FakeHookBackend();
            var events = new List<CapturedHotkeyEvent>();
            using var hook = new HotkeyCaptureHook(events.Add, backend);
            Assert.True(hook.Start());

            // Bare 'A' key (no modifiers) is emitted so UI can show validation error and stay in capture mode.
            IntPtr bareResult = hook.ProcessKeyboardMessage(0, new IntPtr(HotkeyCaptureHook.WmKeyDown), IntPtr.Zero, 0x41);
            Assert.Equal(new IntPtr(1), bareResult);
            Assert.Single(events);
            Assert.False(events[0].IsEscape);
            Assert.Equal(HotkeyModifiers.None, events[0].Modifiers);
            Assert.Equal(0x41u, events[0].VirtualKey);

            // Escape emits cancel event and is swallowed.
            IntPtr escResult = hook.ProcessKeyboardMessage(0, new IntPtr(HotkeyCaptureHook.WmKeyDown), IntPtr.Zero, 0x1B);
            Assert.Equal(new IntPtr(1), escResult);
            Assert.Equal(2, events.Count);
            Assert.True(events[1].IsEscape);
            Assert.Equal(0x1Bu, events[1].VirtualKey);
        }

        [Fact]
        public void NegativeNCode_AlwaysForwardsToCallNextHook()
        {
            var backend = new FakeHookBackend();
            var events = new List<CapturedHotkeyEvent>();
            using var hook = new HotkeyCaptureHook(events.Add, backend);
            Assert.True(hook.Start());

            IntPtr result = hook.ProcessKeyboardMessage(-1, new IntPtr(HotkeyCaptureHook.WmKeyDown), IntPtr.Zero, 0x50);
            Assert.Equal(IntPtr.Zero, result);
            Assert.Equal(1, backend.CallNextHookCalls);
            Assert.Empty(events);
        }

        [Fact]
        public void CallbackException_IsSwallowedAndDoesNotEscapeHookProc()
        {
            var backend = new FakeHookBackend();
            using var hook = new HotkeyCaptureHook(_ => throw new InvalidOperationException("boom"), backend);
            Assert.True(hook.Start());

            IntPtr result = hook.ProcessKeyboardMessage(0, new IntPtr(HotkeyCaptureHook.WmKeyDown), IntPtr.Zero, 0x50);
            Assert.Equal(new IntPtr(1), result);
        }
    }
}
