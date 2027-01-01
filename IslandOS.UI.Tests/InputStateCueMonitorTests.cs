using System;
using System.IO;
using System.Reflection;
using IslandOS.UI;
using Xunit;

namespace IslandOS.UI.Tests
{
    public sealed class InputStateCueMonitorTests
    {
        private sealed class FakeCueTimer : IEphemeralCueTimer
        {
            public event EventHandler Tick;
            public bool IsRunning { get; private set; }
            public void Start(TimeSpan interval) => IsRunning = true;
            public void Stop() => IsRunning = false;
            public void Fire() => Tick?.Invoke(this, EventArgs.Empty);
        }

        [Fact]
        public void ClassifyRawKeyboardInput_DetectsCapsLockAndNumLockToggles()
        {
            Assert.Equal(
                RawKeyboardCueAction.CapsLockToggle,
                InputStateCuePolicy.ClassifyRawKeyboardInput(
                    InputStateCuePolicy.RIM_TYPEKEYBOARD,
                    InputStateCuePolicy.VK_CAPITAL,
                    flags: 0,
                    isCapsLockOn: false));

            Assert.Equal(
                RawKeyboardCueAction.NumLockToggle,
                InputStateCuePolicy.ClassifyRawKeyboardInput(
                    InputStateCuePolicy.RIM_TYPEKEYBOARD,
                    InputStateCuePolicy.VK_NUMLOCK,
                    flags: 0,
                    isCapsLockOn: false));

            Assert.True(InputStateCueMonitor.ShouldDispatchNumLock(
                InputStateCueMonitor.RIM_TYPEKEYBOARD,
                InputStateCueMonitor.VK_NUMLOCK));
            Assert.False(InputStateCueMonitor.ShouldDispatchNumLock(
                InputStateCueMonitor.RIM_TYPEKEYBOARD,
                InputStateCueMonitor.VK_CAPITAL));
        }

        [Theory]
        [InlineData((ushort)0x41)] // 'A'
        [InlineData((ushort)0x5A)] // 'Z'
        [InlineData((ushort)0x30)] // '0'
        [InlineData((ushort)0x39)] // '9'
        public void ClassifyRawKeyboardInput_EmitsTypingBurstTickOnlyOnAlphanumericKeyDownWhileCapsLockOn(ushort vKey)
        {
            // Key-down with Caps Lock ON -> TypingBurstTick
            Assert.Equal(
                RawKeyboardCueAction.TypingBurstTick,
                InputStateCuePolicy.ClassifyRawKeyboardInput(
                    InputStateCuePolicy.RIM_TYPEKEYBOARD,
                    vKey,
                    flags: 0,
                    isCapsLockOn: true));

            // Key-up (RI_KEY_BREAK) with Caps Lock ON -> None
            Assert.Equal(
                RawKeyboardCueAction.None,
                InputStateCuePolicy.ClassifyRawKeyboardInput(
                    InputStateCuePolicy.RIM_TYPEKEYBOARD,
                    vKey,
                    flags: InputStateCuePolicy.RI_KEY_BREAK,
                    isCapsLockOn: true));

            // Key-down with Caps Lock OFF -> None
            Assert.Equal(
                RawKeyboardCueAction.None,
                InputStateCuePolicy.ClassifyRawKeyboardInput(
                    InputStateCuePolicy.RIM_TYPEKEYBOARD,
                    vKey,
                    flags: 0,
                    isCapsLockOn: false));

            // Non-keyboard raw input -> None
            Assert.Equal(
                RawKeyboardCueAction.None,
                InputStateCuePolicy.ClassifyRawKeyboardInput(
                    rawInputType: 0,
                    vKey,
                    flags: 0,
                    isCapsLockOn: true));
        }

        [Theory]
        [InlineData((ushort)0x0D)] // Enter
        [InlineData((ushort)0x09)] // Tab
        [InlineData((ushort)0x1B)] // Escape
        [InlineData((ushort)0x20)] // Space (without Win)
        [InlineData((ushort)0x08)] // Backspace
        [InlineData((ushort)0x25)] // Left Arrow
        public void ClassifyRawKeyboardInput_IgnoresNonAlphanumericKeysEvenWhenCapsLockOn(ushort vKey)
        {
            Assert.Equal(
                RawKeyboardCueAction.None,
                InputStateCuePolicy.ClassifyRawKeyboardInput(
                    InputStateCuePolicy.RIM_TYPEKEYBOARD,
                    vKey,
                    flags: 0,
                    isCapsLockOn: true,
                    isLayoutModifierHeld: false));
        }

        [Theory]
        [InlineData(InputStateCuePolicy.VK_SPACE)]
        [InlineData(InputStateCuePolicy.VK_SHIFT)]
        [InlineData(InputStateCuePolicy.VK_MENU)]
        [InlineData(InputStateCuePolicy.VK_CONTROL)]
        public void ClassifyRawKeyboardInput_DetectsLayoutHotkeyChordsOnlyWhenModifierHeld(ushort vKey)
        {
            Assert.Equal(
                RawKeyboardCueAction.LayoutHotkeyCheck,
                InputStateCuePolicy.ClassifyRawKeyboardInput(
                    InputStateCuePolicy.RIM_TYPEKEYBOARD,
                    vKey,
                    flags: 0,
                    isCapsLockOn: false,
                    isLayoutModifierHeld: true));

            Assert.Equal(
                RawKeyboardCueAction.None,
                InputStateCuePolicy.ClassifyRawKeyboardInput(
                    InputStateCuePolicy.RIM_TYPEKEYBOARD,
                    vKey,
                    flags: 0,
                    isCapsLockOn: false,
                    isLayoutModifierHeld: false));
        }

        [Theory]
        [InlineData(0x04090409L, "EN")]
        [InlineData(0x040C040CL, "FR")]
        [InlineData(0x04070407L, "DE")]
        [InlineData(0x00000C0AL, "ES")]
        [InlineData(0x04110411L, "JA")]
        [InlineData(0x08040804L, "ZH")]
        [InlineData(0x04190419L, "RU")]
        public void TryFormatKeyboardLayoutCode_MapsHklsToUppercaseIsoCodes(long rawHkl, string expectedCode)
        {
            Assert.True(InputStateCuePolicy.TryFormatKeyboardLayoutCode(new IntPtr(rawHkl), out string code));
            Assert.Equal(expectedCode, code);
        }

        [Fact]
        public void TryFormatKeyboardLayoutCode_RejectsZeroHkl()
        {
            Assert.False(InputStateCuePolicy.TryFormatKeyboardLayoutCode(IntPtr.Zero, out string code));
            Assert.Equal(string.Empty, code);
        }

        [Fact]
        public void FormatLayoutTransitionSubtitle_FormatsTransitionsCleanly()
        {
            Assert.Equal("EN \u2192 FR", InputStateCuePolicy.FormatLayoutTransitionSubtitle("en", "fr"));
            Assert.Equal("FR", InputStateCuePolicy.FormatLayoutTransitionSubtitle("", "fr"));
            Assert.Equal("EN", InputStateCuePolicy.FormatLayoutTransitionSubtitle("EN", "EN"));
            Assert.Equal(string.Empty, InputStateCuePolicy.FormatLayoutTransitionSubtitle("EN", ""));
        }

        [Fact]
        public void InputStateCueTracker_CachesPasswordStatePerHwndUntilFocusChanges()
        {
            var tracker = new InputStateCueTracker();
            IntPtr hwndA = new IntPtr(0x1001);
            IntPtr hwndB = new IntPtr(0x2002);

            Assert.True(tracker.OnForegroundChanged(hwndA));
            Assert.True(tracker.ShouldCheckPasswordOnFocus(hwndA, isCapsLockOn: true));
            Assert.False(tracker.TryGetCachedPasswordState(hwndA, out _));

            tracker.CachePasswordState(hwndA, isPassword: true);
            Assert.True(tracker.TryGetCachedPasswordState(hwndA, out bool cachedA));
            Assert.True(cachedA);
            Assert.False(tracker.ShouldCheckPasswordOnFocus(hwndA, isCapsLockOn: true));

            // Focus change invalidates per-HWND cache.
            Assert.True(tracker.OnForegroundChanged(hwndB));
            Assert.False(tracker.TryGetCachedPasswordState(hwndA, out _));
            Assert.False(tracker.TryGetCachedPasswordState(hwndB, out _));
            Assert.True(tracker.ShouldCheckPasswordOnFocus(hwndB, isCapsLockOn: true));
        }

        [Fact]
        public void InputStateCueTracker_CapsLockOffSkipsChecksAndClearsCacheAndCooldown()
        {
            var tracker = new InputStateCueTracker(burstDebounceMs: 1500, perWindowCooldownMs: 15000);
            IntPtr hwnd = new IntPtr(0x3003);

            tracker.OnForegroundChanged(hwnd);
            Assert.False(tracker.ShouldCheckPasswordOnFocus(hwnd, isCapsLockOn: false));
            Assert.False(tracker.ShouldProcessTypingBurst(hwnd, isCapsLockOn: false, nowMs: 1000));

            tracker.CachePasswordState(hwnd, isPassword: true);
            Assert.True(tracker.TryConsumeCapsLockWarning(hwnd, nowMs: 1000));
            Assert.False(tracker.TryConsumeCapsLockWarning(hwnd, nowMs: 2000));

            // Turning Caps Lock OFF clears cache and cooldown.
            tracker.OnCapsLockTurnedOff();
            Assert.False(tracker.TryGetCachedPasswordState(hwnd, out _));
            Assert.True(tracker.TryConsumeCapsLockWarning(hwnd, nowMs: 2500));
        }

        [Fact]
        public void InputStateCueTracker_EnforcesBurstDebounceAndPerWindowCooldown()
        {
            var tracker = new InputStateCueTracker(burstDebounceMs: 1500, perWindowCooldownMs: 10000);
            IntPtr hwndA = new IntPtr(0x4004);
            IntPtr hwndB = new IntPtr(0x5005);

            // First keystroke in burst triggers processing and warning.
            Assert.True(tracker.ShouldProcessTypingBurst(hwndA, isCapsLockOn: true, nowMs: 1000));
            Assert.True(tracker.TryConsumeCapsLockWarning(hwndA, nowMs: 1000));

            // Rapid subsequent keystrokes within burst debounce and cooldown are suppressed.
            for (long t = 1050; t < 10900; t += 100)
            {
                Assert.False(tracker.ShouldProcessTypingBurst(hwndA, isCapsLockOn: true, nowMs: t));
            }

            // Switching to a different window allows immediate warning.
            Assert.True(tracker.OnForegroundChanged(hwndB));
            Assert.True(tracker.ShouldProcessTypingBurst(hwndB, isCapsLockOn: true, nowMs: 2000));
            Assert.True(tracker.TryConsumeCapsLockWarning(hwndB, nowMs: 2000));

            // Returning to hwndA after cooldown expires allows warning again.
            Assert.True(tracker.OnForegroundChanged(hwndA));
            Assert.True(tracker.ShouldProcessTypingBurst(hwndA, isCapsLockOn: true, nowMs: 12000));
            Assert.True(tracker.TryConsumeCapsLockWarning(hwndA, nowMs: 12000));
        }

        [Fact]
        public void InputStateCueTracker_TracksKeyboardLayoutBaselineAndChanges()
        {
            var tracker = new InputStateCueTracker();

            // Initial baseline does not fire a transition alert.
            Assert.False(tracker.UpdateKeyboardLayout("EN", out string prev1));
            Assert.Equal(string.Empty, prev1);

            // Duplicate layout does not fire.
            Assert.False(tracker.UpdateKeyboardLayout("en", out _));

            // Switching to FR fires with previous = EN.
            Assert.True(tracker.UpdateKeyboardLayout("FR", out string prev2));
            Assert.Equal("EN", prev2);
            Assert.Equal("FR", tracker.CurrentKeyboardLayoutCode);
        }

        [Fact]
        public void ResolvePasswordFieldWithFallback_SkipsAllProbesWhenCapsLockOff()
        {
            int uiaCalls = 0;
            int win32Calls = 0;

            bool result = InputStateCueMonitor.ResolvePasswordFieldWithFallback(
                isCapsLockOn: false,
                uiaProbe: () => { uiaCalls++; return (true, true); },
                win32Fallback: () => { win32Calls++; return true; });

            Assert.False(result);
            Assert.Equal(0, uiaCalls);
            Assert.Equal(0, win32Calls);
        }

        [Fact]
        public void ResolvePasswordFieldWithFallback_UsesUiaWhenResolvedAndFallsBackToWin32OnTimeoutOrError()
        {
            int win32Calls = 0;

            // UIA resolves true -> returns true, skips Win32 fallback
            bool fromUiaTrue = InputStateCueMonitor.ResolvePasswordFieldWithFallback(
                isCapsLockOn: true,
                uiaProbe: () => (true, true),
                win32Fallback: () => { win32Calls++; return false; });
            Assert.True(fromUiaTrue);
            Assert.Equal(0, win32Calls);

            // UIA resolves false -> returns false, skips Win32 fallback
            bool fromUiaFalse = InputStateCueMonitor.ResolvePasswordFieldWithFallback(
                isCapsLockOn: true,
                uiaProbe: () => (true, false),
                win32Fallback: () => { win32Calls++; return true; });
            Assert.False(fromUiaFalse);
            Assert.Equal(0, win32Calls);

            // UIA times out / unresolved -> falls back to Win32 ES_PASSWORD check
            bool fromFallback = InputStateCueMonitor.ResolvePasswordFieldWithFallback(
                isCapsLockOn: true,
                uiaProbe: () => (false, false),
                win32Fallback: () => { win32Calls++; return true; });
            Assert.True(fromFallback);
            Assert.Equal(1, win32Calls);

            // UIA throws -> falls back to Win32 ES_PASSWORD check
            bool fromFallbackAfterThrow = InputStateCueMonitor.ResolvePasswordFieldWithFallback(
                isCapsLockOn: true,
                uiaProbe: () => throw new TimeoutException("UIA timed out"),
                win32Fallback: () => { win32Calls++; return true; });
            Assert.True(fromFallbackAfterThrow);
            Assert.Equal(2, win32Calls);
        }

        [Fact]
        public void TinyAsrPolicy_IsWin32PasswordEditClass_DetectsEsPasswordFlag()
        {
            Assert.True(TinyAsrPolicy.IsWin32PasswordEditClass("Edit".AsSpan(), TinyAsrPolicy.EditPasswordStyleFlag));
            Assert.True(TinyAsrPolicy.IsWin32PasswordEditClass("EDIT".AsSpan(), 0x50010020));
            Assert.False(TinyAsrPolicy.IsWin32PasswordEditClass("Edit".AsSpan(), 0x50010000));
            Assert.False(TinyAsrPolicy.IsWin32PasswordEditClass("Chrome_WidgetWin_1".AsSpan(), TinyAsrPolicy.EditPasswordStyleFlag));
        }

        [Fact]
        public void IdleTimerPolicy_ShouldMonitorInputStateCues_IsDecoupledFromVoiceDictationModes()
        {
            // Default HotkeyOnly disables text-focus voice dictation timer...
            Assert.False(IdleTimerPolicy.ShouldRunTextFocusTimer(
                isHidden: false,
                isExpanded: false,
                isRecordingActive: false,
                isVoiceListeningActive: false,
                voiceTriggerMode: VoiceTriggerMode.HotkeyOnly));

            // ...while input state cue monitoring remains active for collapsed pill when HUDs are enabled.
            Assert.True(IdleTimerPolicy.ShouldMonitorInputStateCues(showSystemHuds: true, isHidden: false, isExpanded: false));

            // Stays silent when HUDs disabled, expanded, or hidden.
            Assert.False(IdleTimerPolicy.ShouldMonitorInputStateCues(showSystemHuds: false, isHidden: false, isExpanded: false));
            Assert.False(IdleTimerPolicy.ShouldMonitorInputStateCues(showSystemHuds: true, isHidden: true, isExpanded: false));
            Assert.False(IdleTimerPolicy.ShouldMonitorInputStateCues(showSystemHuds: true, isHidden: false, isExpanded: true));
        }

        [Fact]
        public void SemanticCuePolicy_ResolveDeviceAlertVisual_HandlesNumLockCapsWarningAndLayout()
        {
            var numOn = SemanticCuePolicy.ResolveDeviceAlertVisual(InputStateCuePolicy.NumLockTitle, "ON", "\uE75F");
            var numOff = SemanticCuePolicy.ResolveDeviceAlertVisual(InputStateCuePolicy.NumLockTitle, "OFF", "\uE75F");
            Assert.Equal("NUM ON", numOn.ValueText);
            Assert.Equal("NUM OFF", numOff.ValueText);
            Assert.Equal(SemanticCueState.Active, numOn.State);
            Assert.Equal(SemanticCueState.Inactive, numOff.State);
            Assert.NotEqual(numOn.Glyph, numOff.Glyph);

            var pwdWarn = SemanticCuePolicy.ResolveDeviceAlertVisual(InputStateCuePolicy.CapsLockWarningTitle, "Password", "\uE7BA");
            Assert.Equal("Password", pwdWarn.ValueText);
            Assert.Equal(SemanticCuePolicy.WarningGlyph, pwdWarn.Glyph);
            Assert.Equal(SemanticCueState.Warning, pwdWarn.State);

            var layoutCue = SemanticCuePolicy.ResolveDeviceAlertVisual(InputStateCuePolicy.KeyboardLayoutTitle, "EN \u2192 FR", "\uE774");
            Assert.Equal("EN \u2192 FR", layoutCue.ValueText);
            Assert.Equal("\uE774", layoutCue.Glyph);
            Assert.Equal(SemanticCueState.Active, layoutCue.State);
        }

        [Fact]
        public void EphemeralCueCoordinator_DismissByCoalesceKey_ClearsCapsLockWarningWithoutDisturbingOtherCues()
        {
            long now = 1000;
            var timer = new FakeCueTimer();
            var coordinator = new EphemeralCueCoordinator(
                timer,
                () => now,
                () => UserNotificationState.AcceptsNotifications);

            // Present Caps Lock Warning
            coordinator.Submit(new EphemeralCueRequest(
                Kind: EphemeralCueKind.DeviceAlert,
                Priority: EphemeralCuePriority.DeviceAlert,
                CoalesceKey: InputStateCuePolicy.CapsLockWarningCoalesceKey,
                DurationMs: 3200,
                Payload: "Password"));

            Assert.Equal(InputStateCuePolicy.CapsLockWarningCoalesceKey, coordinator.ActiveCue?.CoalesceKey);

            // Turning Caps Lock OFF dismisses the warning cleanly.
            Assert.True(coordinator.DismissByCoalesceKey(InputStateCuePolicy.CapsLockWarningCoalesceKey, promoteNext: false));
            Assert.Null(coordinator.ActiveCue);

            // Unrelated cue is unaffected when dismissing Caps Lock Warning.
            coordinator.Submit(new EphemeralCueRequest(
                Kind: EphemeralCueKind.DeviceAlert,
                Priority: EphemeralCuePriority.DeviceAlert,
                CoalesceKey: "device:Bluetooth",
                DurationMs: 3200,
                Payload: "Headset"));

            Assert.False(coordinator.DismissByCoalesceKey(InputStateCuePolicy.CapsLockWarningCoalesceKey, promoteNext: false));
            Assert.Equal("device:Bluetooth", coordinator.ActiveCue?.CoalesceKey);
        }

        [Fact]
        public void InputStateCueMonitor_EventsCarryZeroKeystrokeDataAndShutdownIsClean()
        {
            // Verify Raw Input events are parameterless Action (zero vKey, scan code, or char arguments).
            EventInfo capsEvent = typeof(InputStateCueMonitor).GetEvent(nameof(InputStateCueMonitor.CapsLockKeyEvent));
            EventInfo numEvent = typeof(InputStateCueMonitor).GetEvent(nameof(InputStateCueMonitor.NumLockKeyEvent));
            EventInfo burstEvent = typeof(InputStateCueMonitor).GetEvent(nameof(InputStateCueMonitor.TypingBurstTick));

            Assert.NotNull(capsEvent);
            Assert.NotNull(numEvent);
            Assert.NotNull(burstEvent);
            Assert.Equal(typeof(Action), capsEvent.EventHandlerType);
            Assert.Equal(typeof(Action), numEvent.EventHandlerType);
            Assert.Equal(typeof(Action), burstEvent.EventHandlerType);

            // StartMonitoring / StopMonitoring are safe and idempotent across platforms.
            InputStateCueMonitor.StartMonitoring();
            InputStateCueMonitor.StopMonitoring();
            InputStateCueMonitor.StopMonitoring();
        }

        [Fact]
        public void SystemMonitorsSource_VerifiesEventDrivenHooksAndPrivacyGuardrails()
        {
            string dir = AppContext.BaseDirectory;
            string repoRoot = null;
            for (int i = 0; i < 8 && dir != null; i++)
            {
                if (Directory.Exists(Path.Combine(dir, "IslandOS.UI")))
                {
                    repoRoot = dir;
                    break;
                }
                dir = Directory.GetParent(dir)?.FullName;
            }

            Assert.NotNull(repoRoot);
            string monitorsSource = File.ReadAllText(Path.Combine(repoRoot, "IslandOS.UI", "SystemMonitors.cs"));

            Assert.Contains("public static class InputStateCueMonitor", monitorsSource);
            Assert.Contains("SetWinEventHook(", monitorsSource);
            Assert.Contains("UnhookWinEvent(", monitorsSource);
            Assert.Contains("GetKeyboardLayout(", monitorsSource);
            Assert.Contains("UIA_IsPasswordPropertyId", monitorsSource);
            Assert.Contains("TinyAsrPolicy.IsWin32PasswordEditClass", monitorsSource);
            Assert.DoesNotContain("LogException($\"", monitorsSource);
        }
    }
}
