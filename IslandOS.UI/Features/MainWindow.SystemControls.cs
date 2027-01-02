using System;
using System.IO;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using IslandOS.UI.Accessibility;
using IslandOS.UI.Controls;
using WinRT.Interop;
using Windows.ApplicationModel.DataTransfer;
using Windows.Media.Control;
using Windows.Storage;
using Windows.Storage.FileProperties;
using Windows.Storage.Pickers;
using Windows.System;

namespace IslandOS.UI
{
    public sealed partial class MainWindow
    {
        // ====================================================================
        // 5. EVENT-DRIVEN HARDWARE CALLBACKS & ACTIVE-ONLY UI TIMERS
        // ====================================================================
        private bool IsSystemPanelVisible => IdleTimerPolicy.IsSystemPanelVisible(_isHidden, _isExpanded, _activeTab);

        private SolidColorBrush GetCachedBrush(ContrastColor color) =>
            GetCachedBrush(color.A, color.R, color.G, color.B);

        private SolidColorBrush GetCachedBrush(byte a, byte r, byte g, byte b)
        {
            uint key = ((uint)a << 24) | ((uint)r << 16) | ((uint)g << 8) | b;
            if (!_brushCache.TryGetValue(key, out var brush))
            {
                brush = new SolidColorBrush(Windows.UI.Color.FromArgb(a, r, g, b));
                _brushCache[key] = brush;
            }
            return brush;
        }

        private Task InitializeHardwareBaselinesAsync()
        {
            try
            {
                SubscribeInputStateCueEvents();
                InitializeInputStateBaselines();
                SyncCapsLockMonitoring();
                var initialRam = _metricsCollector.CollectRamOnly();
                ApplyRamOnlySnapshot(initialRam, allowAlerts: false);
            }
            catch { }

            return Task.Run(() =>
            {
                if (_hardwareMonitorsDisposed) return;
                try
                {
                    AudioVolumeController.VolumeChanged += OnCoreAudioVolumeChanged;
                    AudioVolumeController.MicMuteChanged += OnCoreAudioMicMuteChanged;
                    AudioVolumeController.DefaultOutputDeviceChanged += OnCoreAudioOutputDeviceChanged;
                    AudioVolumeController.AudioEndpointChanged += OnCoreAudioEndpointChanged;
                    AudioVolumeController.StartMonitoring();

                    _cachedAudioDeviceName = AudioVolumeController.GetDefaultOutputDeviceName();
                    if (AudioVolumeController.TryGetVolume(out int vol, out bool muted))
                    {
                        _lastVolumePercent = vol;
                        _lastVolumeMuted = muted;
                    }
                    if (AudioVolumeController.TryGetMicMute(out bool micMuted))
                    {
                        _lastMicMuted = micMuted;
                    }

                    BluetoothMonitor.ConnectedDevicesChanged += OnBluetoothDevicesChanged;
                    BluetoothMonitor.StartWatching();

                    var privacyMonitor = new PrivacyIndicatorMonitor();
                    privacyMonitor.PrivacyUsageChanged += OnPrivacyUsageChanged;
                    _privacyMonitor = privacyMonitor;
                    privacyMonitor.Start();
                }
                catch { }
            });
        }

        private void OnCoreAudioVolumeChanged(int vol, bool muted)
        {
            if (_hardwareMonitorsDisposed) return;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_hardwareMonitorsDisposed) return;
                bool changed = _lastVolumePercent >= 0 && (vol != _lastVolumePercent || muted != _lastVolumeMuted);
                _lastVolumePercent = vol;
                _lastVolumeMuted = muted;

                if (IsSystemPanelVisible)
                {
                    SyncVolumeSliderUI(vol, muted);
                }

                if (changed && _showSystemHuds && !_isExpanded && !_isHidden)
                {
                    ShowOsdHud("Volume", vol, muted);
                }
            });
        }

        private void OnCoreAudioMicMuteChanged(bool micMuted)
        {
            if (_hardwareMonitorsDisposed) return;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_hardwareMonitorsDisposed) return;
                bool initialized = _micMuteInitialized;
                bool changed = initialized && micMuted != _lastMicMuted;
                _micMuteInitialized = true;
                _lastMicMuted = micMuted;

                if (IsSystemPanelVisible)
                {
                    UpdateMicMuteVisuals(micMuted);
                }

                UpdateCollapsedState();

                if (changed && _showSystemHuds && !_isExpanded && !_isHidden)
                {
                    ShowDeviceAlert(
                        "Microphone",
                        micMuted ? "Muted" : "Unmuted",
                        micMuted ? "\uF781" : "\uE720",
                        micMuted
                            ? Windows.UI.Color.FromArgb(255, 248, 113, 113)
                            : Windows.UI.Color.FromArgb(255, 52, 211, 153),
                        "System",
                        1800);
                }
            });
        }

        private void OnCoreAudioOutputDeviceChanged(string deviceName)
        {
            if (_hardwareMonitorsDisposed) return;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_hardwareMonitorsDisposed) return;
                if (string.IsNullOrWhiteSpace(deviceName)) return;

                bool initialized = _audioOutputDeviceInitialized;
                bool changed = initialized && !string.Equals(deviceName, _cachedAudioDeviceName, StringComparison.OrdinalIgnoreCase);
                _audioOutputDeviceInitialized = true;
                _cachedAudioDeviceName = deviceName;

                if (IsSystemPanelVisible && SysAudioDeviceText != null)
                {
                    SysAudioDeviceText.Text = deviceName;
                }

                if (changed && _showSystemHuds && !_isExpanded && !_isHidden)
                {
                    SubmitDeduplicatedDeviceAlert(new DeviceAlertCandidate(
                        DeviceAlertSource.DefaultAudioOutput,
                        deviceName,
                        IsConnected: true,
                        TimestampMs: Environment.TickCount64));
                }
            });
        }

        private void OnCoreAudioEndpointChanged(AudioEndpointChangeEvent evt)
        {
            if (_hardwareMonitorsDisposed) return;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_hardwareMonitorsDisposed || !_showSystemHuds || _isExpanded || _isHidden) return;
                SubmitDeduplicatedDeviceAlert(new DeviceAlertCandidate(
                    DeviceAlertSource.AudioEndpoint,
                    evt.DeviceName,
                    evt.IsConnected,
                    Environment.TickCount64));
            });
        }

        private void OnUsbDeviceChanged(UsbDeviceChangeEvent evt)
        {
            if (_hardwareMonitorsDisposed) return;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_hardwareMonitorsDisposed || !_showSystemHuds || _isExpanded || _isHidden) return;
                SubmitDeduplicatedDeviceAlert(new DeviceAlertCandidate(
                    DeviceAlertSource.UsbDevice,
                    evt.DeviceName,
                    evt.IsConnected,
                    Environment.TickCount64));
            });
        }

        private void OnPrivacyUsageChanged(PrivacyUsageState state)
        {
            if (_hardwareMonitorsDisposed) return;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_hardwareMonitorsDisposed) return;
                _privacyUsageState = state;
                UpdateCollapsedState();
            });
        }

        private void SubmitDeduplicatedDeviceAlert(DeviceAlertCandidate candidate)
        {
            DeviceAlertSubmitResult result = _deviceAlertDeduplicator.Submit(candidate);
            if (result.EmitImmediately && result.ImmediateAlert.HasValue)
            {
                DisplayDeduplicatedDeviceAlert(result.ImmediateAlert.Value);
            }

            if (result.ScheduleCoalesceFlush)
            {
                int version = ++_deviceAlertCoalesceVersion;
                int delayMs = (int)_deviceAlertDeduplicator.CoalesceWindowMs;
                Task.Delay(delayMs).ContinueWith(_ =>
                {
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (_hardwareMonitorsDisposed || _deviceAlertCoalesceVersion != version) return;
                        DeviceAlertCandidate? flushed = _deviceAlertDeduplicator.FlushPending(Environment.TickCount64);
                        if (flushed.HasValue && _showSystemHuds && !_isExpanded && !_isHidden)
                        {
                            DisplayDeduplicatedDeviceAlert(flushed.Value);
                        }
                    });
                });
            }
        }

        private void DisplayDeduplicatedDeviceAlert(DeviceAlertCandidate alert)
        {
            switch (alert.Source)
            {
                case DeviceAlertSource.DefaultAudioOutput:
                    ShowDeviceAlert(
                        "Audio Output",
                        alert.DeviceName,
                        "\uE7F5",
                        Windows.UI.Color.FromArgb(255, 56, 189, 248),
                        "System",
                        3400);
                    break;
                case DeviceAlertSource.AudioEndpoint:
                    ShowDeviceAlert(
                        alert.IsConnected ? "Audio Connected" : "Audio Disconnected",
                        alert.DeviceName,
                        "\uE7F5",
                        alert.IsConnected
                            ? Windows.UI.Color.FromArgb(255, 56, 189, 248)
                            : Windows.UI.Color.FromArgb(255, 148, 163, 184),
                        "System",
                        3400);
                    break;
                case DeviceAlertSource.UsbDevice:
                    ShowDeviceAlert(
                        alert.IsConnected ? "USB Connected" : "USB Disconnected",
                        alert.DeviceName,
                        "\uE88E",
                        alert.IsConnected
                            ? Windows.UI.Color.FromArgb(255, 52, 211, 153)
                            : Windows.UI.Color.FromArgb(255, 148, 163, 184),
                        "System",
                        3400);
                    break;
            }
        }

        private void OnBrightnessPowerSettingChanged(int brightnessPercent)
        {
            if (_hardwareMonitorsDisposed) return;
            System.Threading.Volatile.Write(ref _lastConfirmedBrightnessPercent, brightnessPercent);
            if (IsBrightnessWriteInFlight()) return;
            bool changed = _lastBrightnessPercent >= 0 && brightnessPercent != _lastBrightnessPercent;
            _lastBrightnessPercent = brightnessPercent;

            if (IsSystemPanelVisible)
            {
                SyncBrightnessSliderUI(brightnessPercent);
            }

            if (changed && _showSystemHuds && !_isExpanded && !_isHidden)
            {
                ShowOsdHud("Brightness", brightnessPercent, false);
            }
        }

        private void SubscribeInputStateCueEvents()
        {
            if (_capsLockEventSubscribed) return;
            InputStateCueMonitor.CapsLockKeyEvent += OnCapsLockKeyEvent;
            InputStateCueMonitor.NumLockKeyEvent += OnNumLockKeyEvent;
            InputStateCueMonitor.TypingBurstTick += OnInputTypingBurstTick;
            InputStateCueMonitor.ForegroundChanged += OnInputForegroundChanged;
            InputStateCueMonitor.KeyboardLayoutDetected += OnKeyboardLayoutDetected;
            _capsLockEventSubscribed = true;
        }

        private void UnsubscribeInputStateCueEvents()
        {
            if (!_capsLockEventSubscribed) return;
            InputStateCueMonitor.CapsLockKeyEvent -= OnCapsLockKeyEvent;
            InputStateCueMonitor.NumLockKeyEvent -= OnNumLockKeyEvent;
            InputStateCueMonitor.TypingBurstTick -= OnInputTypingBurstTick;
            InputStateCueMonitor.ForegroundChanged -= OnInputForegroundChanged;
            InputStateCueMonitor.KeyboardLayoutDetected -= OnKeyboardLayoutDetected;
            _capsLockEventSubscribed = false;
        }

        private void InitializeInputStateBaselines()
        {
            try
            {
                _lastCapsLockState = (GetKeyState(VK_CAPITAL) & 0x0001) != 0;
                _capsLockInitialized = true;
                _lastNumLockState = (GetKeyState(VK_NUMLOCK) & 0x0001) != 0;
                _numLockInitialized = true;
                _inputCueTracker.Reset();
                if (InputStateCueMonitor.TryGetCurrentKeyboardLayoutCode(out string initialLayout))
                {
                    _inputCueTracker.UpdateKeyboardLayout(initialLayout, out _);
                }
            }
            catch { }
        }

        private void OnCapsLockKeyEvent()
        {
            if (_hardwareMonitorsDisposed) return;
            DispatcherQueue.TryEnqueue(HandleCapsLockRawInput);
        }

        private void HandleCapsLockRawInput()
        {
            if (_hardwareMonitorsDisposed || !_showSystemHuds) return;
            try
            {
                bool caps = (GetKeyState(VK_CAPITAL) & 0x0001) != 0;
                if (_capsLockInitialized && caps != _lastCapsLockState)
                {
                    _lastCapsLockState = caps;
                    if (!caps)
                    {
                        _inputCueTracker.OnCapsLockTurnedOff();
                        Interlocked.Increment(ref _passwordCheckGeneration);
                        _cueCoordinator?.DismissByCoalesceKey(InputStateCuePolicy.CapsLockWarningCoalesceKey, promoteNext: false);
                    }

                    if (!_isExpanded && !_isHidden)
                    {
                        ShowDeviceAlert(
                            "Caps Lock",
                            caps ? "ON" : "OFF",
                            "\uE751",
                            caps ? Windows.UI.Color.FromArgb(255, 251, 191, 36) : Windows.UI.Color.FromArgb(255, 148, 163, 184),
                            "System",
                            1800);
                        KineticIconAnimator.PlayRotationNudge(DeviceAlertIcon, caps ? 12.0f : -12.0f);
                    }
                }
                else if (!_capsLockInitialized)
                {
                    _lastCapsLockState = caps;
                    _capsLockInitialized = true;
                }
            }
            catch { }
        }

        private void OnNumLockKeyEvent()
        {
            if (_hardwareMonitorsDisposed) return;
            DispatcherQueue.TryEnqueue(HandleNumLockRawInput);
        }

        private void HandleNumLockRawInput()
        {
            if (_hardwareMonitorsDisposed || !_showSystemHuds) return;
            try
            {
                bool num = (GetKeyState(VK_NUMLOCK) & 0x0001) != 0;
                if (_numLockInitialized && num != _lastNumLockState)
                {
                    _lastNumLockState = num;
                    if (!_isExpanded && !_isHidden)
                    {
                        ShowDeviceAlert(
                            InputStateCuePolicy.NumLockTitle,
                            num ? "ON" : "OFF",
                            "\uE75F",
                            num ? Windows.UI.Color.FromArgb(255, 56, 189, 248) : Windows.UI.Color.FromArgb(255, 148, 163, 184),
                            "System",
                            1800);
                        KineticIconAnimator.PlayRotationNudge(DeviceAlertIcon, num ? 12.0f : -12.0f);
                    }
                }
                else if (!_numLockInitialized)
                {
                    _lastNumLockState = num;
                    _numLockInitialized = true;
                }
            }
            catch { }
        }

        private void OnInputForegroundChanged(IntPtr hwnd)
        {
            if (_hardwareMonitorsDisposed) return;
            DispatcherQueue.TryEnqueue(() => HandleInputForegroundChanged(hwnd));
        }

        private void HandleInputForegroundChanged(IntPtr hwnd)
        {
            if (_hardwareMonitorsDisposed) return;

            bool changed = _inputCueTracker.OnForegroundChanged(hwnd);
            if (!changed || !_showSystemHuds || _isExpanded || _isHidden || hwnd == IntPtr.Zero || hwnd == _hwnd)
            {
                return;
            }

            try
            {
                bool isCapsLockOn = (GetKeyState(VK_CAPITAL) & 0x0001) != 0;
                if (!_inputCueTracker.ShouldCheckPasswordOnFocus(hwnd, isCapsLockOn))
                {
                    return;
                }

                TriggerLazyPasswordFieldCheck(hwnd, warnOnNonPassword: false);
            }
            catch { }
        }

        private void OnInputTypingBurstTick()
        {
            if (_hardwareMonitorsDisposed) return;
            DispatcherQueue.TryEnqueue(HandleInputTypingBurstTick);
        }

        private void HandleInputTypingBurstTick()
        {
            if (_hardwareMonitorsDisposed || !_showSystemHuds || _isExpanded || _isHidden) return;
            try
            {
                bool isCapsLockOn = (GetKeyState(VK_CAPITAL) & 0x0001) != 0;
                if (!isCapsLockOn) return;

                IntPtr fg = InputStateCueMonitor.GetCurrentForegroundWindow();
                if (fg == IntPtr.Zero || fg == _hwnd) return;

                long nowMs = Environment.TickCount64;
                if (!_inputCueTracker.ShouldProcessTypingBurst(fg, isCapsLockOn, nowMs))
                {
                    return;
                }

                if (_inputCueTracker.TryGetCachedPasswordState(fg, out bool cachedIsPassword))
                {
                    EmitCapsLockTypingWarningIfAllowed(fg, cachedIsPassword, nowMs);
                }
                else
                {
                    TriggerLazyPasswordFieldCheck(fg, warnOnNonPassword: true);
                }
            }
            catch { }
        }

        private void TriggerLazyPasswordFieldCheck(IntPtr targetHwnd, bool warnOnNonPassword)
        {
            int generation = Interlocked.Increment(ref _passwordCheckGeneration);
            IntPtr islandHwnd = _hwnd;

            _ = Task.Run(() =>
            {
                bool isPassword = false;
                try
                {
                    isPassword = InputStateCueMonitor.IsFocusedElementPasswordField(
                        isCapsLockOn: true,
                        foregroundHwnd: targetHwnd,
                        islandHwnd: islandHwnd);
                }
                catch
                {
                    isPassword = false;
                }

                try
                {
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (_hardwareMonitorsDisposed || !_showSystemHuds || _isExpanded || _isHidden) return;
                        if (generation != Volatile.Read(ref _passwordCheckGeneration)) return;

                        bool isCapsLockOn = (GetKeyState(VK_CAPITAL) & 0x0001) != 0;
                        if (!isCapsLockOn) return;

                        _inputCueTracker.CachePasswordState(targetHwnd, isPassword);
                        if (isPassword || warnOnNonPassword)
                        {
                            EmitCapsLockTypingWarningIfAllowed(targetHwnd, isPassword, Environment.TickCount64);
                        }
                    });
                }
                catch { }
            });
        }

        private void EmitCapsLockTypingWarningIfAllowed(IntPtr targetHwnd, bool isPasswordField, long nowMs)
        {
            if (!_inputCueTracker.TryConsumeCapsLockWarning(targetHwnd, nowMs))
            {
                return;
            }

            ShowDeviceAlert(
                InputStateCuePolicy.CapsLockWarningTitle,
                isPasswordField ? "Password" : "CAPS ON",
                SemanticCuePolicy.WarningGlyph,
                Windows.UI.Color.FromArgb(255, 251, 191, 36),
                "System",
                isPasswordField ? 3200 : 2200);
        }

        private void OnKeyboardLayoutDetected(string isoCode)
        {
            if (_hardwareMonitorsDisposed || string.IsNullOrWhiteSpace(isoCode)) return;
            DispatcherQueue.TryEnqueue(() => HandleKeyboardLayoutDetected(isoCode));
        }

        private void HandleKeyboardLayoutDetected(string isoCode)
        {
            if (_hardwareMonitorsDisposed || !_showSystemHuds || _isExpanded || _isHidden) return;
            try
            {
                if (_inputCueTracker.UpdateKeyboardLayout(isoCode, out string previousCode))
                {
                    string subtitle = InputStateCuePolicy.FormatLayoutTransitionSubtitle(previousCode, isoCode);
                    if (!string.IsNullOrWhiteSpace(subtitle))
                    {
                        ShowDeviceAlert(
                            InputStateCuePolicy.KeyboardLayoutTitle,
                            subtitle,
                            "\uE774",
                            Windows.UI.Color.FromArgb(255, 56, 189, 248),
                            "System",
                            1800);
                    }
                }
            }
            catch { }
        }

        private void OnBluetoothDevicesChanged(IReadOnlyList<string> connectedDevices, string addedDevice, string removedDevice)
        {
            if (_hardwareMonitorsDisposed) return;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_hardwareMonitorsDisposed) return;
                _cachedBluetoothDevices = connectedDevices ?? Array.Empty<string>();

                if (IsSystemPanelVisible)
                {
                    UpdateBluetoothStatusUI(_cachedBluetoothDevices);
                    if ((!string.IsNullOrWhiteSpace(addedDevice) || !string.IsNullOrWhiteSpace(removedDevice)) &&
                        SysBtIcon != null &&
                        SysBtIcon.IsLoaded)
                    {
                        KineticIconAnimator.PlayScaleSpringPop(SysBtIcon);
                        if (!string.IsNullOrWhiteSpace(addedDevice))
                        {
                            KineticIconAnimator.PlayRotationNudge(SysBtIcon, 10.0f);
                        }
                    }
                }

                if (_showSystemHuds && !_isExpanded && !_isHidden)
                {
                    if (!string.IsNullOrWhiteSpace(addedDevice))
                    {
                        ShowDeviceAlert("Bluetooth", addedDevice, "\uE702", Windows.UI.Color.FromArgb(255, 129, 140, 248), "System", 2200);
                    }
                    else if (!string.IsNullOrWhiteSpace(removedDevice))
                    {
                        ShowDeviceAlert("BT Disconnected", removedDevice, "\uE702", Windows.UI.Color.FromArgb(255, 148, 163, 184), "System", 2000);
                    }
                }
            });
        }

        private void UpdateBluetoothStatusUI(IReadOnlyList<string> connectedDevices)
        {
            if (!IsSystemPanelVisible || SysBluetoothStatusText == null) return;
            int count = connectedDevices?.Count ?? 0;
            SysBluetoothStatusText.Text = count == 0
                ? "BT Idle"
                : (count == 1 ? connectedDevices[0] : $"{count} BT Devices");
            SysBtIcon.Foreground = count > 0
                ? GetCachedBrush(255, 129, 140, 248)
                : GetCachedBrush(255, 100, 116, 139);
        }

        private void SyncHardwareSlidersFromSystem()
        {
            if (AudioVolumeController.TryGetVolume(out int vol, out bool muted))
            {
                _lastVolumePercent = vol;
                _lastVolumeMuted = muted;
                if (IsSystemPanelVisible)
                {
                    SyncVolumeSliderUI(vol, muted);
                }
            }

            if (_lastBrightnessPercent >= 0)
            {
                if (IsSystemPanelVisible)
                {
                    SyncBrightnessSliderUI(_lastBrightnessPercent);
                }
                return;
            }

            if (IsBrightnessWriteInFlight() || _hardwareMonitorsDisposed || _hwnd == IntPtr.Zero)
            {
                return;
            }

            if (System.Threading.Interlocked.CompareExchange(ref _brightnessProbeInFlight, 1, 0) != 0)
            {
                return;
            }

            IntPtr hwnd = _hwnd;
            _ = Task.Run(() =>
            {
                try
                {
                    if (_hardwareMonitorsDisposed) return;
                    if (!BrightnessController.TryGetBrightness(hwnd, out int br, allowDdcFallback: false)) return;

                    DispatcherQueue?.TryEnqueue(() =>
                    {
                        if (_hardwareMonitorsDisposed || _lastBrightnessPercent >= 0 || IsBrightnessWriteInFlight())
                        {
                            return;
                        }

                        _lastBrightnessPercent = br;
                        System.Threading.Volatile.Write(ref _lastConfirmedBrightnessPercent, br);
                        if (IsSystemPanelVisible)
                        {
                            SyncBrightnessSliderUI(br);
                        }
                    });
                }
                catch { }
                finally
                {
                    System.Threading.Interlocked.Exchange(ref _brightnessProbeInFlight, 0);
                }
            });
        }

        private void SyncVolumeSliderUI(int percent, bool muted)
        {
            if (!IsSystemPanelVisible || SysVolumeSlider == null) return;
            _suppressVolumeSlider = true;
            SysVolumeSlider.Value = Math.Clamp(percent, 0, 100);
            SysVolumeText.Text = muted ? "Mute" : $"{percent}%";
            if (SysMuteBtn != null)
            {
                bool muteChanged = _lastRenderedVolumeMuted.HasValue && _lastRenderedVolumeMuted.Value != muted;
                SysMuteBtn.Glyph = muted || percent == 0 ? "\uE74F" : (percent < 35 ? "\uE993" : (percent < 70 ? "\uE994" : "\uE767"));
                SysMuteBtn.GlyphForeground = muted
                    ? GetCachedBrush(255, 248, 113, 113)
                    : GetCachedBrush(255, 56, 189, 248);
                AutomationHelper.UpdateMuteButton(SysMuteBtn, percent, muted);
                if (muteChanged && SysMuteBtn.IsLoaded)
                {
                    KineticIconAnimator.PlayRotationNudge(SysMuteBtn, muted ? -10.0f : 10.0f);
                }
                _lastRenderedVolumeMuted = muted;
            }
            _suppressVolumeSlider = false;
        }

        private void SyncBrightnessSliderUI(int percent)
        {
            if (!IsSystemPanelVisible || SysBrightnessSlider == null) return;
            _suppressBrightnessSlider = true;
            SysBrightnessSlider.Value = Math.Clamp(percent, 0, 100);
            SysBrightnessText.Text = $"{percent}%";
            _suppressBrightnessSlider = false;
        }

        private void ShowOsdHud(string mode, int percent, bool isMuted)
        {
            if (_cueCoordinator == null) return;
            int clamped = Math.Clamp(percent, 0, 100);
            _cueCoordinator.Submit(new EphemeralCueRequest(
                Kind: EphemeralCueKind.OsdHud,
                Priority: EphemeralCuePriority.OsdHud,
                CoalesceKey: $"osd:{mode}",
                DurationMs: 1400,
                Payload: new OsdCuePayload(mode, clamped, isMuted),
                IsPassive: false,
                IsCritical: false,
                RequeueOnPreempt: false));
        }

        private void ShowDeviceAlert(string title, string subtitle, string glyph, Windows.UI.Color accent, string targetTab = "System", int durationMs = 2000)
        {
            if (_cueCoordinator == null) return;
            _cueCoordinator.Submit(new EphemeralCueRequest(
                Kind: EphemeralCueKind.DeviceAlert,
                Priority: EphemeralCuePriority.DeviceAlert,
                CoalesceKey: $"device:{title}",
                DurationMs: durationMs,
                Payload: new DeviceAlertCuePayload(title, subtitle ?? "", glyph, accent, targetTab),
                IsPassive: true,
                IsCritical: false,
                RequeueOnPreempt: true));
        }

        private void RefreshSystemMetricsUI()
        {
            if (_hardwareMonitorsDisposed || !IsSystemPanelVisible) return;
            if (!_systemMetricsRefreshGate.TryBegin(out int generation)) return;

            _ = Task.Run(() =>
            {
                SystemMetricsSnapshot snap = null;
                try
                {
                    if (!_hardwareMonitorsDisposed)
                    {
                        snap = _metricsCollector.Collect();
                    }
                }
                catch
                {
                    snap = null;
                }

                bool enqueued = false;
                try
                {
                    enqueued = DispatcherQueue.TryEnqueue(() =>
                    {
                        _systemMetricsRefreshGate.Complete();
                        if (_hardwareMonitorsDisposed || !IsSystemPanelVisible)
                        {
                            return;
                        }

                        if (!_systemMetricsRefreshGate.ShouldApply(generation, _hardwareMonitorsDisposed, IsSystemPanelVisible))
                        {
                            // A ResetSamples() generation bump occurred while this collection was in-flight;
                            // discard the stale snapshot and trigger a fresh single-flight sample.
                            RefreshSystemMetricsUI();
                            return;
                        }

                        if (snap == null) return;
                        ApplySystemMetricsSnapshot(snap, allowAlerts: true);
                        SampleAndRenderWifiSession(refreshApps: false);
                    });
                }
                catch
                {
                    enqueued = false;
                }

                if (!enqueued)
                {
                    _systemMetricsRefreshGate.Complete();
                }
            });
        }

        private void ApplyRamOnlySnapshot(RamMetricsSnapshot ram, bool allowAlerts)
        {
            int previousRamPercent = _latestRamPercent;
            _latestRamPercent = ram.RamPercent;
            RamSeverityInfo ramSeverity = RamSeverityPresentation.Resolve(ram.RamPercent, _ramAlertThreshold);

            // Update Idle Carousel Metrics Slide (only when RAM % or severity band changes)
            if (MetricsSlideText != null)
            {
                int ramBand = (int)ramSeverity.Tier;
                if (ram.RamPercent != _lastMetricsSlideRamPercent || ramBand != _lastMetricsSlideRamBand)
                {
                    _lastMetricsSlideRamPercent = ram.RamPercent;
                    _lastMetricsSlideRamBand = ramBand;
                    MetricsSlideText.Text = ramSeverity.MetricsSlideText;
                    MetricsSlideIcon.Glyph = ramSeverity.MetricsSlideIconGlyph;
                    MetricsSlideIcon.Foreground = ramSeverity.Tier == RamSeverityTier.Critical
                        ? _brushRamCritical
                        : (ramSeverity.Tier == RamSeverityTier.Warning ? _brushRamWarning : _brushMetricsNormal);
                }
            }

            // High RAM Detection & Collapsed Alert (Hysteresis + Critical Escalation + Session Snooze)
            bool wasRamHigh = _isRamHigh;
            bool wasRamCritical = _isRamCritical;
            _isRamHigh = ramSeverity.Tier != RamSeverityTier.Normal;
            _isRamCritical = ramSeverity.Tier == RamSeverityTier.Critical;
            bool announcedViaDeviceAlert = false;
            RamAlertDecision ramAlertDecision = _ramAlertHysteresisPolicy.Evaluate(
                ram.RamPercent,
                _ramAlertThreshold,
                _ramAlertEnabled,
                allowAlerts);

            if (ramAlertDecision != RamAlertDecision.None && !_isExpanded && !_isHidden)
            {
                bool critical = ramAlertDecision == RamAlertDecision.Critical;
                ShowDeviceAlert(
                    critical ? "RAM Critical" : "High RAM",
                    $"{ram.RamPercent}% ({ram.RamUsedGb:F1} GB)",
                    critical ? RamSeverityPresentation.CriticalGlyph : RamSeverityPresentation.WarningGlyph,
                    critical ? Windows.UI.Color.FromArgb(255, 248, 113, 113) : Windows.UI.Color.FromArgb(255, 251, 191, 36),
                    "System",
                    2400);
                announcedViaDeviceAlert = true;
            }
            if (!_ramAlertHysteresisPolicy.IsSnoozedForSession
                && AccessibilityAnnouncementPolicy.ShouldAnnounceRamTransition(
                    _ramAlertEnabled,
                    allowAlerts,
                    wasRamHigh,
                    _isRamHigh,
                    wasRamCritical,
                    _isRamCritical,
                    announcedViaDeviceAlert))
            {
                _accessibilityAnnouncer?.AnnounceAlert(
                    AccessibilityAnnouncementPolicy.FormatRamAlert(ram.RamPercent, ram.RamUsedGb, _isRamCritical),
                    AccessibilityAnnouncementPolicy.RamAlertActivityId);
            }
            if (wasRamHigh != _isRamHigh || wasRamCritical != _isRamCritical)
            {
                UpdateCollapsedState();
            }
            else if (_ramAlertEnabled && _isRamHigh && previousRamPercent != ram.RamPercent)
            {
                UpdateCollapsedState(recalculateSize: false);
            }
        }

        private void UpdateSystemBatteryChip()
        {
            if (SysBatteryChip == null || SysBatteryCol == null || SysBatteryText == null || SysBatteryIcon == null) return;
            try
            {
                var status = Windows.System.Power.PowerManager.BatteryStatus;
                if (status == Windows.System.Power.BatteryStatus.NotPresent)
                {
                    SysBatteryChip.Visibility = Visibility.Collapsed;
                    SysBatteryCol.Width = new GridLength(0);
                    return;
                }

                int pct = Math.Clamp(Windows.System.Power.PowerManager.RemainingChargePercent, 0, 100);
                bool charging = status == Windows.System.Power.BatteryStatus.Charging;
                SysBatteryChip.Visibility = Visibility.Visible;
                SysBatteryCol.Width = new GridLength(1, GridUnitType.Star);
                SysBatteryText.Text = charging ? $"{pct}%+" : $"{pct}%";
                SysBatteryIcon.Glyph = charging ? "\uE83E" : (pct <= 20 ? "\uE850" : "\uE85A");
                SysBatteryIcon.Foreground = charging
                    ? _brushBatteryCharging
                    : (pct <= 20 ? _brushRamCritical : _brushStatusConnectedGreen);
            }
            catch
            {
                SysBatteryChip.Visibility = Visibility.Collapsed;
                SysBatteryCol.Width = new GridLength(0);
            }
        }

        private void ApplySystemMetricsSnapshot(SystemMetricsSnapshot snap, bool allowAlerts)
        {
            _latestCpuPercent = snap.CpuPercent;
            ApplyRamOnlySnapshot(new RamMetricsSnapshot
            {
                RamPercent = snap.RamPercent,
                RamUsedGb = snap.RamUsedGb,
                RamTotalGb = snap.RamTotalGb
            }, allowAlerts);

            // Skip hidden SystemPanel UI updates and brush allocations when SystemPanel is collapsed
            if (IsSystemPanelVisible && SysCpuText != null)
            {
                SysCpuText.Text = $"{snap.CpuPercent}%";
                SysCpuBar.Value = snap.CpuPercent;
                AutomationHelper.SetProgressAccessibility(SysCpuBar, "CPU usage");
                SysUptimeText.Text = snap.Uptime.TotalDays >= 1
                    ? $"Up {(int)snap.Uptime.TotalDays}d {snap.Uptime.Hours}h"
                    : $"Up {snap.Uptime.Hours}h {snap.Uptime.Minutes}m";

                SysRamPercentText.Text = $"{snap.RamPercent}%";
                SysRamBar.Value = snap.RamPercent;
                SysRamDetailText.Text = $"{snap.RamUsedGb:F1} / {snap.RamTotalGb:F1} GB";

                RamSeverityInfo ramSeverity = RamSeverityPresentation.Resolve(snap.RamPercent, _ramAlertThreshold);
                bool ramCrit = ramSeverity.Tier == RamSeverityTier.Critical;
                bool ramWarn = ramSeverity.Tier == RamSeverityTier.Warning;
                SolidColorBrush ramBrush = ramCrit
                    ? _brushRamCritical
                    : (ramWarn ? _brushRamWarning : _brushRamNormal);
                SysRamBar.Foreground = ramBrush;
                AutomationHelper.SetProgressAccessibility(SysRamBar, ramSeverity.GaugeAccessibleName);
                SysRamIcon.Glyph = ramSeverity.CardIconGlyph;
                SysRamIcon.Foreground = ramBrush;
                SysRamCard.BorderBrush = GetCachedBrush(0, 0, 0, 0);
                if (SysRamSeverityBadge != null && SysRamSeverityBadgeText != null)
                {
                    if (ramSeverity.ShowCardBadge)
                    {
                        SysRamSeverityBadge.Visibility = Visibility.Visible;
                        SysRamSeverityBadge.Background = ramCrit ? _brushCollapsedRamBgCritical : _brushCollapsedRamBgWarning;
                        SysRamSeverityBadge.BorderBrush = GetCachedBrush(0, 0, 0, 0);
                        SysRamSeverityBadgeText.Text = ramSeverity.CardBadgeText;
                        SysRamSeverityBadgeText.Foreground = ramCrit ? _brushCollapsedRamTextCritical : _brushCollapsedRamTextWarning;
                    }
                    else
                    {
                        SysRamSeverityBadge.Visibility = Visibility.Collapsed;
                        SysRamSeverityBadgeText.Text = string.Empty;
                    }
                }

                // Only show the Network throughput card when connected to Wi-Fi or Ethernet.
                bool isNetworkConnected = snap.IsWifiConnected || snap.IsEthernetConnected;
                if (SysNetworkCard != null && SysNetCol != null)
                {
                    SysNetworkCard.Visibility = isNetworkConnected ? Visibility.Visible : Visibility.Collapsed;
                    SysNetCol.Width = isNetworkConnected ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
                }
                if (isNetworkConnected)
                {
                    SysNetDownText.Text = $"↓ {SystemMetricsCollector.FormatSpeed(snap.NetDownBytesPerSec)}";
                    SysNetUpText.Text = $"↑ {SystemMetricsCollector.FormatSpeed(snap.NetUpBytesPerSec)}";
                }

                // Wi-Fi chip
                SysWifiStatusText.Text = snap.IsWifiConnected
                    ? (string.IsNullOrWhiteSpace(_lastWifiSsid) ? "Wi-Fi On" : _lastWifiSsid)
                    : "Wi-Fi Off";
                SysWifiIcon.Foreground = snap.IsWifiConnected ? _brushStatusConnectedGreen : _brushStatusInactive;

                // Ethernet chip — only shown when actually connected.
                if (SysEthernetChip != null && SysEthCol != null)
                {
                    SysEthernetChip.Visibility = snap.IsEthernetConnected ? Visibility.Visible : Visibility.Collapsed;
                    SysEthCol.Width = snap.IsEthernetConnected ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
                }
                if (snap.IsEthernetConnected)
                {
                    SysEthernetStatusText.Text = snap.EthernetSpeedMbps > 0 ? $"Eth {snap.EthernetSpeedMbps}M" : "Ethernet";
                    SysEthIcon.Foreground = _brushSkyBlue;
                }

                // Battery chip (laptops / UPS)
                UpdateSystemBatteryChip();

                // System drive free space chip
                if (SysDiskChip != null && SysDiskText != null && SysDiskIcon != null)
                {
                    if (snap.HasDiskMetrics)
                    {
                        SysDiskChip.Visibility = Visibility.Visible;
                        if (SysDiskCol != null) SysDiskCol.Width = new GridLength(1, GridUnitType.Star);
                        SysDiskText.Text = $"{snap.DiskLabel} {SystemMetricsCollector.FormatStorageGb(snap.DiskFreeGb)}";
                        SysDiskIcon.Foreground = snap.DiskUsedPercent >= 93
                            ? _brushRamCritical
                            : (snap.DiskUsedPercent >= 85 ? _brushRamWarning : GetCachedBrush(255, 148, 163, 184));
                    }
                    else
                    {
                        SysDiskChip.Visibility = Visibility.Collapsed;
                        if (SysDiskCol != null) SysDiskCol.Width = new GridLength(0);
                    }
                }
            }

            _wasEthernetConnected = snap.IsEthernetConnected;
            _lastEthernetName = snap.EthernetName;
            _lastEthernetSpeedMbps = snap.EthernetSpeedMbps;
        }

        // --- Interactive System Panel Controls ---
        private void SysVolumeSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
        {
            if (!_isUiInitialized || _suppressVolumeSlider) return;
            try
            {
                int val = (int)Math.Round(e.NewValue);
                if (AudioVolumeController.TrySetVolume(val))
                {
                    _lastVolumePercent = val;
                    _lastVolumeMuted = false;
                    if (SysVolumeText != null) SysVolumeText.Text = $"{val}%";
                    if (SysMuteBtn != null)
                    {
                        SysMuteBtn.Glyph = val == 0 ? "\uE74F" : (val < 35 ? "\uE993" : (val < 70 ? "\uE994" : "\uE767"));
                        SysMuteBtn.GlyphForeground = GetCachedBrush(255, 56, 189, 248);
                        AutomationHelper.UpdateMuteButton(SysMuteBtn, val, isMuted: false);
                    }
                }
            }
            catch (Exception ex)
            {
                App.WriteCrashLog("SysVolumeSlider_ValueChanged failed", ex);
            }
        }

        private void SysMuteBtn_Click(object sender, RoutedEventArgs e)
        {
            bool nextMute = !_lastVolumeMuted;
            if (AudioVolumeController.TrySetMute(nextMute))
            {
                _lastVolumeMuted = nextMute;
                SyncVolumeSliderUI(_lastVolumePercent < 0 ? 50 : _lastVolumePercent, nextMute);
            }
        }

        private void SysMicMuteBtn_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                bool nextMute = !_lastMicMuted;
                if (AudioVolumeController.TrySetMicMute(nextMute))
                {
                    _micMuteInitialized = true;
                    _lastMicMuted = nextMute;
                    UpdateMicMuteVisuals(nextMute);
                    UpdateCollapsedState();
                }
            }
            catch { }
        }

        private void UpdateMicMuteVisuals(bool isMuted)
        {
            if (!IsSystemPanelVisible) return;
            if (SysMicMuteIcon != null)
            {
                string nextGlyph = isMuted ? "\uF781" : "\uE720";
                if (KineticIconPolicy.ShouldAnimateStateChange(
                    _lastRenderedMicMuted.HasValue,
                    _lastRenderedMicMuted ?? isMuted,
                    isMuted,
                    SysMicMuteIcon.IsLoaded,
                    animationsEnabled: true))
                {
                    KineticIconAnimator.PlayGlyphCrossfadeSwap(SysMicMuteIcon, nextGlyph);
                    KineticIconAnimator.PlayRotationNudge(SysMicMuteIcon, isMuted ? -12.0f : 12.0f);
                }
                else
                {
                    SysMicMuteIcon.Glyph = nextGlyph;
                }
                SysMicMuteIcon.Foreground = isMuted ? _brushRamCritical : _brushStatusConnectedGreen;
                _lastRenderedMicMuted = isMuted;
            }
            if (SysMicMuteBtn != null)
            {
                SysMicMuteBtn.Background = isMuted ? GetCachedBrush(0x26, 0xEF, 0x44, 0x44) : GetCachedBrush(0xFF, 0x1E, 0x20, 0x26);
                SysMicMuteBtn.BorderBrush = GetCachedBrush(0, 0, 0, 0);
                AutomationProperties.SetName(SysMicMuteBtn, isMuted ? "Unmute microphone" : "Mute microphone");
            }
        }

        private void RefreshAudioDeviceAndMicUI()
        {
            if (!IsSystemPanelVisible) return;
            try
            {
                string devName = AudioVolumeController.GetDefaultOutputDeviceName();
                if (!string.IsNullOrWhiteSpace(devName))
                {
                    _cachedAudioDeviceName = devName;
                    if (SysAudioDeviceText != null)
                    {
                        SysAudioDeviceText.Text = devName;
                    }
                }
                else if (!string.IsNullOrWhiteSpace(_cachedAudioDeviceName) && SysAudioDeviceText != null)
                {
                    SysAudioDeviceText.Text = _cachedAudioDeviceName;
                }

                if (AudioVolumeController.TryGetMicMute(out bool micMuted))
                {
                    _lastMicMuted = micMuted;
                    UpdateMicMuteVisuals(micMuted);
                }
            }
            catch { }
        }

        private bool IsBrightnessWriteInFlight()
        {
            return _brightnessCoalescer != null && _brightnessCoalescer.IsWriteInFlight;
        }

        private void QueueBrightnessWrite(int percent)
        {
            if (_brightnessCoalescer == null)
            {
                _brightnessCoalescer = new BrightnessWriteCoalescer(
                    target => BrightnessController.TrySetBrightness(_hwnd, target),
                    onWriteSucceeded: confirmed =>
                    {
                        System.Threading.Volatile.Write(ref _lastConfirmedBrightnessPercent, confirmed);
                    },
                    onWriteFailedNoPending: (_, version) =>
                    {
                        DispatcherQueue?.TryEnqueue(() =>
                        {
                            if (_brightnessCoalescer == null || _brightnessCoalescer.IsWriteInFlight || _brightnessCoalescer.LatestVersion != version)
                            {
                                return;
                            }

                            int confirmed = System.Threading.Volatile.Read(ref _lastConfirmedBrightnessPercent);
                            _lastBrightnessPercent = confirmed;
                            if (confirmed >= 0)
                            {
                                SyncBrightnessSliderUI(confirmed);
                                if (_isOsdHudActive && _activeOsdMode == "Brightness")
                                {
                                    ShowOsdHud("Brightness", confirmed, false);
                                }
                            }
                        });
                    });
            }

            _brightnessCoalescer.Enqueue(percent);
        }

        private void SysBrightnessSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
        {
            if (!_isUiInitialized || _suppressBrightnessSlider) return;
            try
            {
                int val = Math.Clamp((int)Math.Round(e.NewValue), 0, 100);
                _lastBrightnessPercent = val;
                if (SysBrightnessText != null) SysBrightnessText.Text = $"{val}%";
                QueueBrightnessWrite(val);
            }
            catch (Exception ex)
            {
                App.WriteCrashLog("SysBrightnessSlider_ValueChanged failed", ex);
            }
        }

        private void QuickAction_TaskMgr_Click(object sender, RoutedEventArgs e)
        {
            if (ExecutablePathResolver.TryResolveTaskManagerPath(out string taskMgrPath))
            {
                ProcessLauncher.TryStartShell(taskMgrPath);
            }
        }

        private void QuickAction_Sound_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(QuickAction_Sound_Click), async () =>
            {
                await Launcher.LaunchUriAsync(new Uri("ms-settings:sound"));
            });
        }

        private void QuickAction_Bluetooth_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(QuickAction_Bluetooth_Click), async () =>
            {
                await Launcher.LaunchUriAsync(new Uri("ms-settings:bluetooth"));
            });
        }

        private void QuickAction_Network_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(QuickAction_Network_Click), async () =>
            {
                await Launcher.LaunchUriAsync(new Uri("ms-settings:network"));
            });
        }

        private void QuickAction_Display_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(QuickAction_Display_Click), async () =>
            {
                await Launcher.LaunchUriAsync(new Uri("ms-settings:display"));
            });
        }

        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool LockWorkStation();

        private void QuickAction_Lock_Click(object sender, RoutedEventArgs e)
        {
            try { LockWorkStation(); } catch { }
        }

        private void OnDesktopUtilityStateChanged()
        {
            DispatcherQueue?.TryEnqueue(() =>
            {
                if (_hardwareMonitorsDisposed) return;
                SyncDesktopUtilityUi();
                UpdateCollapsedState();
            });
        }

        private void OnDesktopUtilityKeepAwakeExpired()
        {
            DispatcherQueue?.TryEnqueue(() =>
            {
                if (_hardwareMonitorsDisposed) return;
                _lastDesktopUtilityStatusMessage = "Keep Awake timer ended — normal sleep restored.";
                SyncDesktopUtilityUi();
                UpdateCollapsedState();
                ShowNotificationBanner("KEEP AWAKE", "Timer finished", "Normal Windows sleep restored.", "\uE706", "System");
            });
        }

        private void SysPinWindowBtn_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(SysPinWindowBtn_Click), () =>
            {
                var result = _desktopUtilityController.TogglePinWindow(_focusCoordinator.PreviousForegroundHwnd, _hwnd);
                _lastDesktopUtilityStatusMessage = result.Message;
                SyncDesktopUtilityUi();
                if (!result.Success && !_isExpanded)
                {
                    ShowNotificationBanner("PIN WINDOW", "Could not pin window", result.Message, "\uE718", "System");
                }
                return Task.CompletedTask;
            });
        }

        private void SysKeepAwakeBtn_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(SysKeepAwakeBtn_Click), () =>
            {
                var result = _desktopUtilityController.ToggleKeepAwake();
                _lastDesktopUtilityStatusMessage = result.Message;
                SyncDesktopUtilityUi();
                UpdateCollapsedState();
                return Task.CompletedTask;
            });
        }

        private void SysAwakePreset_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(SysAwakePreset_Click), () =>
            {
                string tag = (sender as FrameworkElement)?.Tag as string ?? "";
                KeepAwakePreset preset = tag switch
                {
                    "30m" => KeepAwakePreset.Minutes30,
                    "1h" => KeepAwakePreset.Hours1,
                    "2h" => KeepAwakePreset.Hours2,
                    _ => KeepAwakePreset.Indefinite
                };

                var result = _desktopUtilityController.EnableKeepAwakePreset(preset);
                _lastDesktopUtilityStatusMessage = result.Message;
                SyncDesktopUtilityUi();
                UpdateCollapsedState();
                return Task.CompletedTask;
            });
        }

        private void HandlePinActiveWindowHotkey()
        {
            var result = _desktopUtilityController.TogglePinWindow(_focusCoordinator.PreviousForegroundHwnd, _hwnd);
            _lastDesktopUtilityStatusMessage = result.Message;
            SyncDesktopUtilityUi();
            if (!_isExpanded)
            {
                ShowDeviceAlert(
                    result.Success ? (result.IsPinned ? "Pinned" : "Unpinned") : "Pin Failed",
                    result.Success && !string.IsNullOrWhiteSpace(result.WindowTitle) ? result.WindowTitle : result.Message,
                    "\uE718",
                    result.Success
                        ? Windows.UI.Color.FromArgb(255, 56, 189, 248)
                        : Windows.UI.Color.FromArgb(255, 248, 113, 113),
                    "System",
                    2800);
            }
        }

        private void HandleToggleKeepAwakeHotkey()
        {
            var result = _desktopUtilityController.ToggleKeepAwake();
            _lastDesktopUtilityStatusMessage = result.Message;
            SyncDesktopUtilityUi();
            UpdateCollapsedState();
            if (!_isExpanded)
            {
                bool active = _desktopUtilityController.IsKeepAwakeActive;
                ShowDeviceAlert(
                    "Keep Awake",
                    active ? "On (Indefinite)" : "Off",
                    "\uE706",
                    active
                        ? Windows.UI.Color.FromArgb(255, 251, 191, 36)
                        : Windows.UI.Color.FromArgb(255, 148, 163, 184),
                    "System",
                    2600);
            }
        }

        private void SyncDesktopUtilityUi()
        {
            if (SysPinWindowBtn == null || SysKeepAwakeBtn == null)
            {
                return;
            }

            _desktopUtilityController.PruneClosedWindows();
            IntPtr targetHwnd = _focusCoordinator.PreviousForegroundHwnd;
            bool isTargetPinned = targetHwnd != IntPtr.Zero && _desktopUtilityController.IsWindowPinned(targetHwnd);
            int pinnedCount = _desktopUtilityController.PinnedWindowCount;

            SysPinWindowBtn.IsChecked = isTargetPinned;
            SysPinWindowBtn.Background = isTargetPinned ? GetCachedBrush(0x22, 0x38, 0xBD, 0xF8) : GetCachedBrush(0xFF, 0x18, 0x1A, 0x1F);
            if (SysPinWindowText != null)
            {
                SysPinWindowText.Text = isTargetPinned
                    ? "Unpin Window"
                    : (pinnedCount > 0 ? $"Pin ({pinnedCount})" : "Pin Window");
            }
            if (SysPinWindowIcon != null)
            {
                SysPinWindowIcon.Foreground = isTargetPinned
                    ? GetCachedBrush(255, 56, 189, 248)
                    : GetCachedBrush(255, 148, 163, 184);
            }
            AutomationProperties.SetName(SysPinWindowBtn, isTargetPinned ? "Unpin active window" : "Pin active window on top");

            var awakeSnap = _desktopUtilityController.GetKeepAwakeSnapshot();
            SysKeepAwakeBtn.IsChecked = awakeSnap.IsActive;
            SysKeepAwakeBtn.Background = awakeSnap.IsActive ? GetCachedBrush(0x22, 0xF5, 0x9E, 0x0B) : GetCachedBrush(0xFF, 0x18, 0x1A, 0x1F);
            if (SysKeepAwakeText != null)
            {
                SysKeepAwakeText.Text = awakeSnap.IsActive
                    ? (string.IsNullOrWhiteSpace(awakeSnap.BadgeText) ? "Awake On" : $"Awake · {awakeSnap.BadgeText}")
                    : "Keep Awake";
            }
            if (SysKeepAwakeIcon != null)
            {
                SysKeepAwakeIcon.Foreground = awakeSnap.IsActive
                    ? GetCachedBrush(255, 251, 191, 36)
                    : GetCachedBrush(255, 148, 163, 184);
            }
            AutomationProperties.SetName(SysKeepAwakeBtn, awakeSnap.IsActive ? $"Keep Awake {awakeSnap.StatusText}. Click to turn off" : "Enable Keep Awake");

            HighlightKeepAwakePresetButton(SysAwakePresetIndefBtn, awakeSnap.IsActive && awakeSnap.Preset == KeepAwakePreset.Indefinite);
            HighlightKeepAwakePresetButton(SysAwakePreset30mBtn, awakeSnap.IsActive && awakeSnap.Preset == KeepAwakePreset.Minutes30);
            HighlightKeepAwakePresetButton(SysAwakePreset1hBtn, awakeSnap.IsActive && awakeSnap.Preset == KeepAwakePreset.Hours1);
            HighlightKeepAwakePresetButton(SysAwakePreset2hBtn, awakeSnap.IsActive && awakeSnap.Preset == KeepAwakePreset.Hours2);

            if (SysUtilityStatusText != null)
            {
                if (!string.IsNullOrWhiteSpace(_lastDesktopUtilityStatusMessage))
                {
                    SysUtilityStatusText.Text = _lastDesktopUtilityStatusMessage;
                }
                else if (awakeSnap.IsActive)
                {
                    SysUtilityStatusText.Text = $"Keep Awake {awakeSnap.StatusText}";
                }
                else if (pinnedCount > 0)
                {
                    SysUtilityStatusText.Text = pinnedCount == 1
                        ? "1 window pinned on top"
                        : $"{pinnedCount} windows pinned on top";
                }
                else
                {
                    SysUtilityStatusText.Text = "Pin keeps a window on top; Awake prevents sleep";
                }
            }
        }

        private void HighlightKeepAwakePresetButton(Button btn, bool active)
        {
            if (btn == null) return;
            btn.Background = active
                ? GetCachedBrush(0x33, 0xF5, 0x9E, 0x0B)
                : GetCachedBrush(0xFF, 0x18, 0x1A, 0x1F);
            btn.Foreground = active
                ? GetCachedBrush(0xFF, 0xFD, 0xE6, 0x8A)
                : GetCachedBrush(0xFF, 0xCB, 0xD5, 0xE1);
        }

        private void SyncActiveTimers()
        {
            if (_hardwareMonitorsDisposed) return;

            if (_systemMetricsTimer != null)
            {
                bool runMetrics = IdleTimerPolicy.ShouldRunSystemMetricsTimer(_isHidden, _isExpanded, _activeTab);
                if (runMetrics && !_systemMetricsTimer.IsEnabled) _systemMetricsTimer.Start();
                else if (!runMetrics && _systemMetricsTimer.IsEnabled) _systemMetricsTimer.Stop();
            }

            if (_mediaTimelineTimer != null)
            {
                bool runTimeline = IdleTimerPolicy.ShouldRunMediaTimelineTimer(_isHidden, _isExpanded, _activeTab, _currentSession != null, _isMediaPlaying);
                if (runTimeline && !_mediaTimelineTimer.IsEnabled) _mediaTimelineTimer.Start();
                else if (!runTimeline && _mediaTimelineTimer.IsEnabled) _mediaTimelineTimer.Stop();
            }

            if (_minuteClockTimer != null)
            {
                bool runClock = IdleTimerPolicy.ShouldRunMinuteClockTimer(_isHidden);
                if (runClock && !_minuteClockTimer.IsEnabled) ScheduleNextMinuteClockTick();
                else if (!runClock && _minuteClockTimer.IsEnabled) _minuteClockTimer.Stop();
            }

            SyncMemoryPressureMonitoring();
            SyncVoiceAndTopLineTimers();
            SyncCapsLockMonitoring();
            SyncBackgroundTrayMonitoring();
        }

        private void SyncMemoryPressureMonitoring()
        {
            if (_hardwareMonitorsDisposed || _memoryPressureMonitor == null) return;

            bool shouldMonitor = IdleTimerPolicy.ShouldMonitorLowMemory(_isHidden, _isExpanded, _activeTab, _ramAlertEnabled);
            if (shouldMonitor && !_isMemoryPressureMonitoringActive)
            {
                _isMemoryPressureMonitoringActive = true;
                _memoryPressureMonitor.Start();
            }
            else if (!shouldMonitor && _isMemoryPressureMonitoringActive)
            {
                _isMemoryPressureMonitoringActive = false;
                _memoryPressureMonitor.Stop();
            }
        }

        private void SyncCapsLockMonitoring()
        {
            if (_hardwareMonitorsDisposed) return;

            bool shouldMonitor = IdleTimerPolicy.ShouldMonitorInputStateCues(_showSystemHuds, _isHidden, _isExpanded);
            if (shouldMonitor)
            {
                if (!_isCapsLockMonitoringActive)
                {
                    SubscribeInputStateCueEvents();
                    InitializeInputStateBaselines();
                    _isCapsLockMonitoringActive = true;
                    InputStateCueMonitor.StartMonitoring();
                }
            }
            else if (_isCapsLockMonitoringActive)
            {
                _isCapsLockMonitoringActive = false;
                Interlocked.Increment(ref _passwordCheckGeneration);
                _inputCueTracker.Reset();
                InputStateCueMonitor.StopMonitoring();
            }
        }

        private void ScheduleNextMinuteClockTick()
        {
            if (_minuteClockTimer == null || _hardwareMonitorsDisposed || _isHidden) return;
            _minuteClockTimer.Stop();
            _minuteClockTimer.Interval = IdleTimerPolicy.ComputeNextMinuteDelay(DateTime.Now);
            _minuteClockTimer.Start();
        }

        private void SystemMetricsTimer_Tick(object sender, object e)
        {
            if (!IsSystemPanelVisible)
            {
                _systemMetricsTimer?.Stop();
                return;
            }

            RefreshSystemMetricsUI();
        }

        private void MediaTimelineTimer_Tick(object sender, object e)
        {
            if (!IdleTimerPolicy.ShouldRunMediaTimelineTimer(_isHidden, _isExpanded, _activeTab, _currentSession != null, _isMediaPlaying))
            {
                _mediaTimelineTimer?.Stop();
                return;
            }

            UpdateTimeline(_currentSession);
        }

        private void MinuteClockTimer_Tick(object sender, object e)
        {
            if (_isHidden)
            {
                _minuteClockTimer?.Stop();
                return;
            }

            UpdateCollapsedTimeText();

            bool refreshTaskTimes = IsTasksPanelVisible;
            string nowTimeStr = DateTime.Now.ToString("h:mm tt");
            foreach (var task in _tasksList)
            {
                if (!task.IsCompleted && !task.Notified && !string.IsNullOrEmpty(task.DueTimeText))
                {
                    if (string.Equals(task.DueTimeText, nowTimeStr, StringComparison.OrdinalIgnoreCase))
                    {
                        task.Notified = true;
                        SaveTasks();
                        ShowNotificationBanner("TASKS", "Task Reminder", task.Title, "\uE73A", "Tasks");
                    }
                }
                if (refreshTaskTimes)
                {
                    task.RefreshRelativeTime();
                }
            }

            DateTime now = DateTime.Now;
            CheckUpcomingMeetings(now);
            MaybeRefreshWindowsAppointmentsCacheAsync(now);

            if (_desktopUtilityController.IsKeepAwakeActive)
            {
                _desktopUtilityController.CheckKeepAwakeExpiration();
                if (IsSystemPanelVisible)
                {
                    SyncDesktopUtilityUi();
                }
                UpdateCollapsedState(recalculateSize: false);
            }

            ScheduleNextMinuteClockTick();
        }

        private void TryShowClipboardConfirmationChip(bool isImage)
        {
            if (!_internalAlertsEnabled || _isExpanded || _isRecordingActive || _isVoiceListeningActive || _cueCoordinator == null)
            {
                return;
            }

            if (isImage && _isScreenshotCueActive)
            {
                return;
            }

            int batchCount = _isClipboardChipActive ? _clipboardChipBatchCount + 1 : 1;

            _cueCoordinator.Submit(new EphemeralCueRequest(
                Kind: EphemeralCueKind.ClipboardChip,
                Priority: EphemeralCuePriority.ClipboardChip,
                CoalesceKey: "clipboard",
                DurationMs: 1300,
                Payload: new ClipboardChipCuePayload(isImage, batchCount),
                IsPassive: true,
                IsCritical: false,
                RequeueOnPreempt: false,
                MaxQueueAgeMs: 3000));
        }

        private void CheckUpcomingMeetings(DateTime now)
        {
            var entries = new List<ScheduledMeetingEntry>(_allCalendarEvents.Count + _cachedWindowsAppointments.Count);
            for (int i = 0; i < _allCalendarEvents.Count; i++)
            {
                var ev = _allCalendarEvents[i];
                if (ev == null || ev.Date.Date != now.Date) continue;
                entries.Add(new ScheduledMeetingEntry(
                    Id: ev.Id,
                    Date: ev.Date,
                    Title: ev.Title,
                    TimeText: ev.TimeText,
                    MeetingUrl: ev.MeetingUrl,
                    IsAllDay: string.IsNullOrWhiteSpace(ev.TimeText) ||
                              ev.TimeText.Trim().Equals("All day", StringComparison.OrdinalIgnoreCase)));
            }

            if (_cachedWindowsAppointmentsDate.Date == now.Date)
            {
                for (int i = 0; i < _cachedWindowsAppointments.Count; i++)
                {
                    entries.Add(_cachedWindowsAppointments[i]);
                }
            }

            MeetingCheckResult result = _upcomingMeetingScheduler.Evaluate(entries, now);

            bool indicatorChanged = !Equals(_activeUpcomingMeeting, result.ActiveIndicator);
            _activeUpcomingMeeting = result.ActiveIndicator;
            if (indicatorChanged)
            {
                UpdateCollapsedState();
            }

            for (int i = 0; i < result.AlertsToEmit.Count; i++)
            {
                UpcomingMeetingAlert alert = result.AlertsToEmit[i];
                string timing = alert.MinutesRemaining <= 0
                    ? "Starting now"
                    : $"Starts in {alert.MinutesRemaining} min ({alert.StartTime:HH:mm})";
                string body = alert.HasValidMeetingUrl
                    ? $"{timing} · Click to join"
                    : timing;
                string appHeader = string.IsNullOrWhiteSpace(alert.PlatformTag)
                    ? "MEETING"
                    : $"MEETING · {alert.PlatformTag.ToUpperInvariant()}";

                ShowNotificationBanner(
                    appHeader,
                    alert.Title,
                    body,
                    "\uE787",
                    targetTab: "Calendar",
                    source: NotificationSource.Internal,
                    action: NotificationBannerAction.ForMeeting(alert.MeetingUrl, alert.PlatformTag),
                    isPassive: true);
            }
        }

        private void MaybeRefreshWindowsAppointmentsCacheAsync(DateTime now)
        {
            long nowTick = Environment.TickCount64;
            bool dateChanged = _cachedWindowsAppointmentsDate.Date != now.Date;
            bool stale = (nowTick - _lastWindowsAppointmentsFetchTick) >= 300_000;
            if (_isFetchingWindowsAppointments || (!dateChanged && !stale))
            {
                return;
            }

            _isFetchingWindowsAppointments = true;
            DateTime targetDate = now.Date;

            RunUiAction(nameof(MaybeRefreshWindowsAppointmentsCacheAsync), async () =>
            {
                try
                {
                    var cached = new List<ScheduledMeetingEntry>();
                    var store = await Windows.ApplicationModel.Appointments.AppointmentManager.RequestStoreAsync(
                        Windows.ApplicationModel.Appointments.AppointmentStoreAccessType.AllCalendarsReadOnly);
                    if (store != null)
                    {
                        var appts = await store.FindAppointmentsAsync(targetDate, TimeSpan.FromDays(1));
                        foreach (var a in appts)
                        {
                            string combined = $"{a.Subject} {a.Location} {a.Details}";
                            string url = ExtractUrl(combined);
                            cached.Add(new ScheduledMeetingEntry(
                                Id: a.LocalId ?? "",
                                Date: targetDate,
                                Title: a.Subject ?? "",
                                TimeText: a.AllDay ? "All day" : a.StartTime.LocalDateTime.ToString("HH:mm"),
                                MeetingUrl: url,
                                IsAllDay: a.AllDay,
                                ExplicitStartTime: a.AllDay ? null : a.StartTime.LocalDateTime));
                        }
                    }

                    _cachedWindowsAppointments = cached;
                    _cachedWindowsAppointmentsDate = targetDate;
                    _lastWindowsAppointmentsFetchTick = Environment.TickCount64;
                    CheckUpcomingMeetings(DateTime.Now);
                }
                catch { }
                finally
                {
                    _isFetchingWindowsAppointments = false;
                }
            });
        }

        private void OnLowMemoryPressureDetected()
        {
            if (_hardwareMonitorsDisposed || _isHidden) return;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_hardwareMonitorsDisposed || _isHidden) return;
                if (IdleTimerPolicy.ShouldMonitorLowMemory(_isHidden, _isExpanded, _activeTab, _ramAlertEnabled))
                {
                    var ram = _metricsCollector.CollectRamOnly();
                    ApplyRamOnlySnapshot(ram, allowAlerts: true);
                }
            });
        }

        private void PostCollapseHygieneTimer_Tick(object sender, object e)
        {
            _postCollapseHygieneTimer?.Stop();
            if (_isHidden || _isExpanded || _isRecordingActive || _isVoiceListeningActive || _isMicTestRecording)
            {
                return;
            }

            if (_lastCollapsedTick > 0)
            {
                ReleaseHiddenClipboardThumbnails();
                ReleaseHiddenShelfThumbnails();
                ScheduleMediaArtPrune();
                MemoryOptimizer.TrimWorkingSet(triggerOptimizedGc: true, allowWorkingSetEviction: false);
                _lastCollapsedTick = 0;
            }
        }

        private void VoiceIdleUnloadTimer_Tick(object sender, object e)
        {
            _voiceIdleUnloadTimer?.Stop();
            if (_isHidden || _isExpanded || _isRecordingActive || _isVoiceListeningActive || _isMicTestRecording)
            {
                return;
            }

            long nowTick = Environment.TickCount64;
            if (_tinyAsrService != null &&
                _tinyAsrService.IsIdlePastThreshold(nowTick, TinyAsrService.DefaultIdleUnloadMs, _lastVoiceActiveTick))
            {
                if (_tinyAsrService.TryUnloadModelsIfIdle())
                {
                    MemoryOptimizer.TrimWorkingSet(triggerOptimizedGc: true, allowWorkingSetEviction: false);
                    _lastVoiceActiveTick = 0;
                }
            }
        }

        internal void StopActiveRecordingForShutdown(TimeSpan timeout)
        {
            try
            {
                _recorderTimer?.Stop();
            }
            catch
            {
                // Best-effort shutdown cleanup must never throw.
            }

            try
            {
                _recorderController?.TryStopRecordingWithTimeout(timeout);
            }
            catch
            {
                // Best-effort shutdown cleanup must never throw.
            }

            _isRecordingActive = false;
        }

        internal void RunBestEffortCrashCleanup()
        {
            try
            {
                _desktopUtilityController.Shutdown(unpinTrackedWindows: true);
                CleanupHardwareMonitors();
                _dataGuardController?.Dispose();
            }
            catch
            {
                // Best-effort crash cleanup must never throw.
            }
        }

        private void CleanupHardwareMonitors()
        {
            var (dataGuard, recorder) = CleanupHardwareMonitorsUiOnly();
            if (dataGuard == null && recorder == null) return;

            _ = Task.Run(async () =>
            {
                if (dataGuard != null)
                {
                    try { await dataGuard.DisposeAsync().ConfigureAwait(false); } catch { }
                }
                if (recorder != null)
                {
                    try { await recorder.DisposeAsync().ConfigureAwait(false); } catch { }
                }
            });
        }

        private async Task CleanupHardwareMonitorsAsync()
        {
            var (dataGuard, recorder) = CleanupHardwareMonitorsUiOnly();
            if (dataGuard != null)
            {
                try { await dataGuard.DisposeAsync(); } catch { }
            }
            if (recorder != null)
            {
                try { await recorder.DisposeAsync(); } catch { }
            }
        }

        private (DataGuardController DataGuard, ScreenRecorderController Recorder) CleanupHardwareMonitorsUiOnly()
        {
            if (!_hardwareMonitorLifecycle.TryBeginDispose()) return (null, null);

            DataGuardController dataGuardToDispose = null;
            ScreenRecorderController recorderToDispose = null;

            try { _systemMetricsTimer?.Stop(); } catch { }
            try { _mediaTimelineTimer?.Stop(); } catch { }
            try { _minuteClockTimer?.Stop(); } catch { }
            try { _postCollapseHygieneTimer?.Stop(); } catch { }
            try { _voiceIdleUnloadTimer?.Stop(); } catch { }
            try { _hoverExpandDwellTimer?.Stop(); } catch { }
            try { CancelPendingDragDwell(); } catch { }
            try { _hoverCollapseDelayTimer?.Stop(); } catch { }
            try { _moreTabsHoverCloseTimer?.Stop(); } catch { }
            try { _pomodoroTimer?.Stop(); } catch { }
            try { _appUpdateService?.Dispose(); } catch { }
            try
            {
                if (_downloadsWatcherService != null)
                {
                    _downloadsWatcherService.SnapshotChanged -= OnBrowserDownloadsSnapshotChanged;
                    _downloadsWatcherService.Dispose();
                    _downloadsWatcherService = null;
                }
            }
            catch { }
            try
            {
                if (_screenshotCueMonitor != null)
                {
                    _screenshotCueMonitor.ScreenshotDetected -= OnScreenshotFolderFileDetected;
                    _screenshotCueMonitor.Dispose();
                    _screenshotCueMonitor = null;
                }
                ClearScreenshotCueThumbnail();
            }
            catch { }
            try
            {
                if (_unifiedDownloadFeed != null)
                {
                    _unifiedDownloadFeed.StateChanged -= OnUnifiedDownloadStateChanged;
                    _unifiedDownloadFeed.Dispose();
                    _unifiedDownloadFeed = null;
                }
            }
            catch { }
            try { _micMeterTimer?.Stop(); } catch { }
            try { _voicePollTimer?.Stop(); } catch { }
            try { _topLineContrastTimer?.Stop(); } catch { }
            try { _displayChangeDebounceTimer?.Stop(); } catch { }
            try { _autocorrectSuggestionHideTimer?.Stop(); } catch { }
            UnhookNavIndicatorLayoutUpdated();
            try
            {
                if (_autocorrectHook != null)
                {
                    _autocorrectHook.Dispose();
                    _autocorrectHook = null;
                }
                if (_autocorrectEngine != null)
                {
                    _autocorrectEngine.SuggestionsChanged -= OnAutocorrectSuggestionsChanged;
                    _autocorrectEngine.LearnedDictionaryChanged -= OnAutocorrectLearnedDictionaryChanged;
                }
                if (_activeLiveTextSession != null)
                {
                    _activeLiveTextSession.Dispose();
                    _activeLiveTextSession = null;
                }
                if (_spellCheckProvider != null)
                {
                    _spellCheckProvider.Dispose();
                    _spellCheckProvider = null;
                }
            }
            catch { }
            StopDisplayAreaWatcher();
            UnregisterExpandedForegroundHook();
            UnregisterTopMostForegroundHook();
            UnregisterExpandedEscapeRawInput();
            _isTopLineContrastMonitoringActive = false;
            _topLineContrastSampleGate.Invalidate();
            UnregisterTopLineWinEventHooks();
            DisposeBackgroundTrayMonitor();
            DisposeGlobalFileDragMonitor();
            try
            {
                if (_systemNotificationListenerSubscribed)
                {
                    _systemNotificationListenerSubscribed = false;
                    Windows.UI.Notifications.Management.UserNotificationListener.Current.NotificationChanged -= OnSystemNotificationChanged;
                }
            }
            catch { }
            try
            {
                _isMemoryPressureMonitoringActive = false;
                if (_memoryPressureMonitor != null)
                {
                    _memoryPressureMonitor.LowMemoryDetected -= OnLowMemoryPressureDetected;
                    _memoryPressureMonitor.Dispose();
                    _memoryPressureMonitor = null;
                }
            }
            catch { }
            try
            {
                if (_externalTextFocusMonitor != null)
                {
                    _externalTextFocusMonitor.FocusChanged -= OnExternalTextFocusChanged;
                    _externalTextFocusMonitor.Dispose();
                    _externalTextFocusMonitor = null;
                }
            }
            catch { }
            try { _tinyAsrService?.Dispose(); } catch { }
            try
            {
                _desktopUtilityController.StateChanged -= OnDesktopUtilityStateChanged;
                _desktopUtilityController.KeepAwakeExpired -= OnDesktopUtilityKeepAwakeExpired;
                _desktopUtilityController.Shutdown(unpinTrackedWindows: true);
            }
            catch { }
            EndHotkeyCapture(demoteFocus: false);
            try { _hotkeyCaptureHook?.Dispose(); } catch { }
            _hotkeyManager.SetRecordingSessionActive(false);
            _hotkeyManager.UnregisterAll();

            try
            {
                AudioVolumeController.VolumeChanged -= OnCoreAudioVolumeChanged;
                AudioVolumeController.MicMuteChanged -= OnCoreAudioMicMuteChanged;
                AudioVolumeController.DefaultOutputDeviceChanged -= OnCoreAudioOutputDeviceChanged;
                AudioVolumeController.AudioEndpointChanged -= OnCoreAudioEndpointChanged;
                AudioVolumeController.StopMonitoring();
            }
            catch { }

            try
            {
                _deviceAlertCoalesceVersion++;
                _deviceAlertDeduplicator.Clear();
            }
            catch { }

            try
            {
                if (_privacyMonitor != null)
                {
                    _privacyMonitor.PrivacyUsageChanged -= OnPrivacyUsageChanged;
                    _privacyMonitor.Dispose();
                    _privacyMonitor = null;
                }
            }
            catch { }

            try
            {
                BluetoothMonitor.ConnectedDevicesChanged -= OnBluetoothDevicesChanged;
                BluetoothMonitor.StopWatching();
            }
            catch { }

            try
            {
                if (_batteryStatusChangedHandler != null)
                {
                    Windows.System.Power.PowerManager.BatteryStatusChanged -= _batteryStatusChangedHandler;
                    _batteryStatusChangedHandler = null;
                }
                if (_batteryChargeChangedHandler != null)
                {
                    Windows.System.Power.PowerManager.RemainingChargePercentChanged -= _batteryChargeChangedHandler;
                    _batteryChargeChangedHandler = null;
                }
                if (_powerSupplyStatusChangedHandler != null)
                {
                    Windows.System.Power.PowerManager.PowerSupplyStatusChanged -= _powerSupplyStatusChangedHandler;
                    _powerSupplyStatusChangedHandler = null;
                }
                if (_energySaverStatusChangedHandler != null)
                {
                    Windows.System.Power.PowerManager.EnergySaverStatusChanged -= _energySaverStatusChangedHandler;
                    _energySaverStatusChangedHandler = null;
                }
            }
            catch { }

            UnregisterClipboardFormatListener();

            try
            {
                if (_clipboardContentChangedSubscribed)
                {
                    Windows.ApplicationModel.DataTransfer.Clipboard.ContentChanged -= OnClipboardContentChanged;
                    _clipboardContentChangedSubscribed = false;
                }
            }
            catch { }

            try
            {
                _wifiStatusDebouncer.Dispose();
                if (_networkStatusChangedHandler != null)
                {
                    Windows.Networking.Connectivity.NetworkInformation.NetworkStatusChanged -= _networkStatusChangedHandler;
                    _networkStatusChangedHandler = null;
                }
            }
            catch { }

            try
            {
                if (_brightnessNotifyHandle != IntPtr.Zero)
                {
                    BrightnessController.UnregisterBrightnessNotification(_brightnessNotifyHandle);
                    _brightnessNotifyHandle = IntPtr.Zero;
                }
            }
            catch { }

            try
            {
                if (_usbNotifyHandle != IntPtr.Zero)
                {
                    UsbDeviceMonitor.UnregisterUsbDeviceNotification(_usbNotifyHandle);
                    _usbNotifyHandle = IntPtr.Zero;
                }
            }
            catch { }

            try
            {
                UnsubscribeInputStateCueEvents();
                _isCapsLockMonitoringActive = false;
                Interlocked.Increment(ref _passwordCheckGeneration);
                _inputCueTracker.Reset();
                InputStateCueMonitor.StopMonitoring();
            }
            catch { }

            _nonClientInputSource = null;

            try
            {
                _cueCoordinator?.ClearAll();
                _ephemeralCueTimer?.Stop();
                CancelDataGuardRefresh();
                if (_dataGuardController != null)
                {
                    _dataGuardController.StatusChanged -= OnDataGuardStatusChanged;
                    _dataGuardController.BlockedAppDetected -= OnDataGuardBlockedAppDetected;
                    _dataGuardController.BlockedEventReceived -= OnDataGuardBlockedEventReceived;
                    dataGuardToDispose = _dataGuardController;
                    _dataGuardController = null;
                }
            }
            catch { }

            try
            {
                CancelCapturableWindowsRefresh();
                _recorderTimer?.Stop();
                _cameraOverlayCoordinator.InvalidateAndDispose();
                try { _activeColorPickerSession?.Dispose(); } catch { }
                _activeColorPickerSession = null;
                if (_recorderController != null)
                {
                    recorderToDispose = _recorderController;
                    _recorderController = null;
                }
                _isRecordingActive = false;
                _isStoppingRecording = false;
                if (_hwnd != IntPtr.Zero)
                {
                    ScreenRecorderController.SetExcludeFromCapture(_hwnd, false);
                }
            }
            catch { }

            try
            {
                _voicePollTimer?.Stop();
                _topLineContrastTimer?.Stop();
                _micMeterTimer?.Stop();
                PlaySoundFile(null, IntPtr.Zero, 0);
                _voiceSessionGeneration++;
                _pendingVoiceStopTask = null;
                _tinyAsrService?.Dispose();
                _tinyAsrService = null;
                _isVoiceListeningActive = false;
                _isMicTestRecording = false;
            }
            catch { }

            if (_hwnd != IntPtr.Zero)
            {
                _hotkeyManager.UnregisterAll();
                try
                {
                    if (_subclassProc != null)
                    {
                        RemoveWindowSubclass(_hwnd, _subclassProc, 1);
                    }
                }
                catch { }
            }

            return (dataGuardToDispose, recorderToDispose);
        }

    }
}
