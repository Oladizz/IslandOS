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
        private void SyncVoiceAndTopLineTimers()
        {
            if (_hardwareMonitorsDisposed) return;

            if (_topLineContrastTimer != null)
            {
                bool runTopLine = !_isHidden && IsCollapsedTopLineActive();
                if (runTopLine)
                {
                    if (!_isTopLineContrastMonitoringActive)
                    {
                        _isTopLineContrastMonitoringActive = true;
                        RegisterTopLineWinEventHooks();
                        ScheduleTopLineContrastRefresh();
                    }
                }
                else
                {
                    _topLineContrastSampleGate.Invalidate();
                    if (_isTopLineContrastMonitoringActive || _topLineForegroundHook != IntPtr.Zero || _topLineMoveSizeHook != IntPtr.Zero)
                    {
                        _isTopLineContrastMonitoringActive = false;
                        UnregisterTopLineWinEventHooks();
                    }
                    if (_topLineContrastTimer.IsEnabled)
                    {
                        _topLineContrastTimer.Stop();
                    }
                }
            }

            if (_externalTextFocusMonitor != null)
            {
                bool runFocusWatch = IdleTimerPolicy.ShouldMonitorTextFocus(
                    _isHidden,
                    _isExpanded,
                    _isRecordingActive,
                    _isVoiceListeningActive,
                    _voiceTriggerMode);
                if (runFocusWatch && !_externalTextFocusMonitor.IsRunning)
                {
                    _externalTextFocusMonitor.Start(_hwnd);
                }
                else if (!runFocusWatch && _externalTextFocusMonitor.IsRunning)
                {
                    _externalTextFocusMonitor.Stop();
                }

                if (_isHidden || _voiceTriggerMode == VoiceTriggerMode.HotkeyOnly)
                {
                    _isExternalTextFocused = false;
                    _lastAutoTriggeredHwnd = IntPtr.Zero;
                }
            }

            if (_voicePollTimer != null)
            {
                if (_isVoiceListeningActive && !_voicePollTimer.IsEnabled) _voicePollTimer.Start();
                else if (!_isVoiceListeningActive && _voicePollTimer.IsEnabled) _voicePollTimer.Stop();
            }

            if (_micMeterTimer != null)
            {
                bool runMeter = !_isHidden && (_isVoiceListeningActive || _isMicTestRecording || (_isRecordingActive && (_recorderController?.State.MicEnabled ?? false)));
                if (runMeter && !_micMeterTimer.IsEnabled) _micMeterTimer.Start();
                else if (!runMeter && _micMeterTimer.IsEnabled) _micMeterTimer.Stop();
            }
        }

        private void MicMeterTimer_Tick(object sender, object e)
        {
            float rawLevel = 0f;
            try { rawLevel = NativeInterop.islandos_get_live_mic_level(); } catch { }
            double lvl = Math.Clamp(rawLevel, 0f, 1f);
            _micWavePhase += 0.55;

            // Compute 5 lively wave scales that stay calm at 0.16 when quiet and bounce up to 1.0 when speaking
            double b1 = Math.Clamp(0.16 + lvl * (0.55 + 0.25 * Math.Sin(_micWavePhase)), 0.14, 1.0);
            double b2 = Math.Clamp(0.20 + lvl * (0.72 + 0.22 * Math.Sin(_micWavePhase + 1.1)), 0.16, 1.0);
            double b3 = Math.Clamp(0.24 + lvl * (0.88 + 0.18 * Math.Sin(_micWavePhase + 2.2)), 0.18, 1.0);
            double b4 = Math.Clamp(0.20 + lvl * (0.72 + 0.22 * Math.Sin(_micWavePhase + 3.3)), 0.16, 1.0);
            double b5 = Math.Clamp(0.16 + lvl * (0.55 + 0.25 * Math.Sin(_micWavePhase + 4.4)), 0.14, 1.0);

            if (_isVoiceListeningActive)
            {
                if (VoicePillBar1 != null) VoicePillBar1.ScaleY = b1;
                if (VoicePillBar2 != null) VoicePillBar2.ScaleY = b2;
                if (VoicePillBar3 != null) VoicePillBar3.ScaleY = b3;
                if (VoicePillBar4 != null) VoicePillBar4.ScaleY = b4;
                if (VoicePillBar5 != null) VoicePillBar5.ScaleY = b5;

                if (VoicePanelBar1 != null) VoicePanelBar1.ScaleY = b1;
                if (VoicePanelBar2 != null) VoicePanelBar2.ScaleY = b2;
                if (VoicePanelBar3 != null) VoicePanelBar3.ScaleY = b3;
                if (VoicePanelBar4 != null) VoicePanelBar4.ScaleY = b4;
                if (VoicePanelBar5 != null) VoicePanelBar5.ScaleY = b5;
            }

            if (_isRecordingActive)
            {
                if (RecPillMicBar1 != null) RecPillMicBar1.ScaleY = b2;
                if (RecPillMicBar2 != null) RecPillMicBar2.ScaleY = b3;
                if (RecPillMicBar3 != null) RecPillMicBar3.ScaleY = b4;
            }

            if (_isMicTestRecording)
            {
                if (RecordMicBar1 != null) RecordMicBar1.ScaleY = b1;
                if (RecordMicBar2 != null) RecordMicBar2.ScaleY = b2;
                if (RecordMicBar3 != null) RecordMicBar3.ScaleY = b3;
                if (RecordMicBar4 != null) RecordMicBar4.ScaleY = b4;
                if (RecordMicBar5 != null) RecordMicBar5.ScaleY = b5;

                if (RecordMicTestStageText != null)
                {
                    double rem = Math.Max(0.0, (_micTestDeadlineUtc - DateTime.UtcNow).TotalSeconds);
                    string modeLabel = (_recorderController?.State.NoiseCancellationEnabled ?? true) ? "NC ON" : "NC OFF";
                    RecordMicTestStageText.Text = $"Recording ({modeLabel}) — {rem:0.0}s left, speak now...";
                }
            }
        }

        private bool EnsureVoiceServiceInitialized()
        {
            if (_hardwareMonitorsDisposed) return false;
            if (_tinyAsrService == null)
            {
                InitializeVoiceAndShellTimers();
            }
            return _tinyAsrService != null;
        }

        private void HandleVoiceHotkey(int hotkeyId)
        {
            RunUiAction(nameof(HandleVoiceHotkey), async () =>
            {
                if (!EnsureVoiceServiceInitialized()) return;

                if (_isRecordingActive)
                {
                    ShowNotificationBanner("VOICE PAUSED", "Recording active", "Stop screen recording to use live dictation", "\uE720", "Voice");
                    return;
                }

                if (hotkeyId == 8)
                {
                    // Ctrl+Shift+Space: Toggle Voice Typing (Dictation)
                    if (_isVoiceListeningActive && _tinyAsrService?.IsAssistantMode == false)
                    {
                        await StopVoiceListeningAndFinalizeAsync();
                    }
                    else
                    {
                        await StartVoiceListeningAsync(assistantMode: false, autoStopOnSilence: false);
                    }
                }
                else if (hotkeyId == 9)
                {
                    // Ctrl+Shift+V: Toggle Siri-like Voice Assistant
                    if (_isVoiceListeningActive && _tinyAsrService?.IsAssistantMode == true)
                    {
                        await StopVoiceListeningAndFinalizeAsync();
                    }
                    else
                    {
                        await StartVoiceListeningAsync(assistantMode: true, autoStopOnSilence: true);
                    }
                }
            });
        }

        private void TouchVoiceModelActivity()
        {
            _lastVoiceActiveTick = Environment.TickCount64;
            _tinyAsrService?.TouchActivity();
            if (!_hardwareMonitorsDisposed && _voiceIdleUnloadTimer != null)
            {
                _voiceIdleUnloadTimer.Stop();
                _voiceIdleUnloadTimer.Start();
            }
        }

        private void VoiceDownloadModel_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(VoiceDownloadModel_Click), async () =>
            {
                if (!EnsureVoiceServiceInitialized()) return;
                var result = await _tinyAsrService.EnsureModelsReadyAsync();
                if (_tinyAsrService.IsLoaded)
                {
                    TouchVoiceModelActivity();
                }
                DispatcherQueue.TryEnqueue(() =>
                {
                    UpdateVoiceUi(_tinyAsrService.GetSnapshot());
                    SetVoiceTranscript(result.Message);
                });
            });
        }

        private void SyncVoiceNoiseCancelUi()
        {
            if (VoiceNoiseCancelBtn == null) return;
            bool on = _voiceNoiseCancellationEnabled;
            VoiceNoiseCancelBtn.IsChecked = on;
            VoiceNoiseCancelBtn.Background = on ? GetCachedBrush(0x26, 0x38, 0xBD, 0xF8) : GetCachedBrush(0xFF, 0x18, 0x1A, 0x1F);
            VoiceNoiseCancelBtn.BorderBrush = GetCachedBrush(0, 0, 0, 0);
            if (VoiceNoiseCancelIcon != null) VoiceNoiseCancelIcon.Foreground = on ? GetCachedBrush(255, 56, 189, 248) : GetCachedBrush(255, 142, 149, 162);
            if (VoiceNoiseCancelText != null) VoiceNoiseCancelText.Foreground = on ? GetCachedBrush(255, 224, 242, 254) : GetCachedBrush(255, 142, 149, 162);
            AutomationHelper.UpdateVoiceNoiseCancellationButton(VoiceNoiseCancelBtn, on);
        }

        private void VoiceNoiseCancel_Click(object sender, RoutedEventArgs e)
        {
            _voiceNoiseCancellationEnabled = !_voiceNoiseCancellationEnabled;
            if (_tinyAsrService != null)
            {
                _tinyAsrService.NoiseCancellationEnabled = _voiceNoiseCancellationEnabled;
            }
            SyncVoiceNoiseCancelUi();
            SaveSettings();
        }

        private async Task RefreshMicDevicePickersAsync()
        {
            if (_hardwareMonitorsDisposed || _isExiting) return;
            List<AudioVolumeController.AudioCaptureDeviceInfo> devices;
            try
            {
                devices = await Task.Run(AudioVolumeController.GetActiveCaptureDevices);
            }
            catch
            {
                return;
            }

            if (_hardwareMonitorsDisposed || _isExiting) return;
            _cachedMicDevices = devices ?? new List<AudioVolumeController.AudioCaptureDeviceInfo>();
            PopulateMicDeviceCombo(VoiceMicDeviceCombo, _cachedMicDevices);
            PopulateMicDeviceCombo(RecordMicDeviceCombo, _cachedMicDevices);
        }

        private void PopulateMicDeviceCombo(ComboBox combo, List<AudioVolumeController.AudioCaptureDeviceInfo> devices)
        {
            if (combo == null) return;
            _isUpdatingMicDeviceCombos = true;
            try
            {
                combo.Items.Clear();
                var defaultItem = new ComboBoxItem
                {
                    Content = "System Default",
                    Tag = string.Empty
                };
                combo.Items.Add(defaultItem);

                int selectedIdx = 0;
                for (int i = 0; i < devices.Count; i++)
                {
                    var dev = devices[i];
                    string label = dev.FriendlyName;
                    if (dev.IsDefault) label += " (Default)";
                    if (dev.IsMuted) label += " (Muted)";
                    combo.Items.Add(new ComboBoxItem
                    {
                        Content = label,
                        Tag = dev.Id
                    });

                    if (!string.IsNullOrEmpty(_selectedMicDeviceId) &&
                        string.Equals(dev.Id, _selectedMicDeviceId, StringComparison.OrdinalIgnoreCase))
                    {
                        selectedIdx = i + 1;
                    }
                }
                combo.SelectedIndex = selectedIdx;
            }
            finally
            {
                _isUpdatingMicDeviceCombos = false;
            }
        }

        private void MicDeviceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isUpdatingMicDeviceCombos || _isLoadingSettings || !_isUiInitialized) return;
            if (sender is not ComboBox combo || combo.SelectedItem is not ComboBoxItem item) return;
            string nextId = item.Tag as string ?? string.Empty;
            if (string.Equals(nextId, _selectedMicDeviceId, StringComparison.OrdinalIgnoreCase)) return;

            _selectedMicDeviceId = nextId;
            NativeInterop.SetPreferredMicDevice(_selectedMicDeviceId);

            // Sync sibling ComboBox selection cleanly without re-entering.
            ComboBox sibling = ReferenceEquals(combo, VoiceMicDeviceCombo) ? RecordMicDeviceCombo : VoiceMicDeviceCombo;
            if (sibling != null)
            {
                _isUpdatingMicDeviceCombos = true;
                try
                {
                    for (int i = 0; i < sibling.Items.Count; i++)
                    {
                        if (sibling.Items[i] is ComboBoxItem sItem &&
                            string.Equals(sItem.Tag as string ?? string.Empty, _selectedMicDeviceId, StringComparison.OrdinalIgnoreCase))
                        {
                            sibling.SelectedIndex = i;
                            break;
                        }
                    }
                }
                finally
                {
                    _isUpdatingMicDeviceCombos = false;
                }
            }

            SaveSettings();
        }


        private void VoiceTriggerModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isLoadingSettings || !_isUiInitialized || VoiceTriggerModeCombo == null) return;
            int idx = VoiceTriggerModeCombo.SelectedIndex;
            if (idx >= 0 && idx <= 2)
            {
                _voiceTriggerMode = (VoiceTriggerMode)idx;
                _isExternalTextFocused = false;
                _lastAutoTriggeredHwnd = IntPtr.Zero;
                SaveSettings();
                SyncVoiceAndTopLineTimers();
                UpdateCollapsedState();
            }
        }

        private void VoiceDictate_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(VoiceDictate_Click), async () =>
            {
                if (_isVoiceListeningActive && _tinyAsrService?.IsAssistantMode == false)
                {
                    await StopVoiceListeningAndFinalizeAsync();
                    return;
                }
                await StartVoiceListeningAsync(assistantMode: false, autoStopOnSilence: false);
            });
        }

        private void VoiceAskAssistant_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(VoiceAskAssistant_Click), async () =>
            {
                if (_isVoiceListeningActive && _tinyAsrService?.IsAssistantMode == true)
                {
                    await StopVoiceListeningAndFinalizeAsync();
                    return;
                }
                await StartVoiceListeningAsync(assistantMode: true, autoStopOnSilence: true);
            });
        }

        private void CollapsedVoicePrompt_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(CollapsedVoicePrompt_Click), () => StartVoiceListeningAsync(assistantMode: false, autoStopOnSilence: true));
        }

        private void VoicePillStop_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(VoicePillStop_Click), StopVoiceListeningAndFinalizeAsync);
        }

        private void OpenQuickCommandBarFromHotkey()
        {
            if (_isHidden)
            {
                _isHidden = false;
                _appWindow?.Show(false);
            }

            ExpandIsland(activationSource: IslandActivationSource.KeyboardHotkey, focusCommandBar: true);
        }

        private void UpdateTopCommandBarVisibility(string activeTab, bool resetManualWhenMedia = false)
        {
            if (TopCommandBarContainer == null) return;
            if (resetManualWhenMedia && string.Equals(activeTab, "Media", StringComparison.Ordinal))
            {
                _isTopCommandBarManualOpen = false;
            }
            bool showBar = string.Equals(activeTab, "Voice", StringComparison.Ordinal) || _isTopCommandBarManualOpen;
            Visibility targetVis = showBar ? Visibility.Visible : Visibility.Collapsed;
            if (TopCommandBarContainer.Visibility != targetVis)
            {
                TopCommandBarContainer.Visibility = targetVis;
                if (!showBar)
                {
                    HideTopCommandResultRow();
                }
            }
            if (TopCommandToggleBtn != null)
            {
                TopCommandToggleBtn.GlyphForeground = _isTopCommandBarManualOpen || string.Equals(activeTab, "Voice", StringComparison.Ordinal)
                    ? GetCachedBrush(255, 56, 189, 248)
                    : GetCachedBrush(255, 148, 163, 184);
            }
        }

        private void TopCommandToggleBtn_Click(object sender, RoutedEventArgs e)
        {
            if (string.Equals(_activeTab, "Voice", StringComparison.Ordinal))
            {
                FocusTopCommandBar(selectAll: true);
                return;
            }

            _isTopCommandBarManualOpen = !_isTopCommandBarManualOpen;
            UpdateTopCommandBarVisibility(_activeTab);
            if (_isTopCommandBarManualOpen)
            {
                FocusTopCommandBar(selectAll: true);
            }
            if (_isExpanded)
            {
                RecalculateTargetSize();
            }
        }

        private void FocusTopCommandBar(bool selectAll = true)
        {
            if (VoiceAssistantCommandBox == null) return;
            _isTopCommandBarManualOpen = true;
            UpdateTopCommandBarVisibility(_activeTab);
            PromoteInputFocusForTextInput(VoiceAssistantCommandBox);
            if (selectAll)
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    try
                    {
                        if (VoiceAssistantCommandBox != null && !string.IsNullOrEmpty(VoiceAssistantCommandBox.Text))
                        {
                            VoiceAssistantCommandBox.SelectAll();
                        }
                    }
                    catch { }
                });
            }
        }

        private void VoiceCommandToggle_Click(object sender, RoutedEventArgs e)
        {
            FocusTopCommandBar(selectAll: true);
        }

        private void VoicePersonalizeToggle_Click(object sender, RoutedEventArgs e)
        {
            if (VoicePersonalizeContainer == null) return;
            bool open = VoicePersonalizeContainer.Visibility != Visibility.Visible;
            VoicePersonalizeContainer.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            if (VoicePersonalizeToggleBtn != null)
            {
                VoicePersonalizeToggleBtn.Background = open ? GetCachedBrush(0xFF, 0x24, 0x26, 0x2C) : GetCachedBrush(0xFF, 0x18, 0x1A, 0x1F);
                VoicePersonalizeToggleBtn.BorderBrush = GetCachedBrush(0, 0, 0, 0);
            }
            if (open)
            {
                RefreshVoicePersonalizeUI();
                PromoteInputFocusForTextInput(VoiceLearnFromBox);
            }
            if (_isExpanded && _activeTab == "Voice")
            {
                RecalculateTargetSize();
            }
        }

        private void SaveVoiceProfileAsync()
        {
            var store = _voiceProfileStore;
            var snapshot = _voiceProfile;
            if (store == null || snapshot == null) return;
            _ = Task.Run(() => { try { store.Save(snapshot); } catch { } });
        }

        private void VoiceLearnAdd_Click(object sender, RoutedEventArgs e)
        {
            string from = VoiceLearnFromBox?.Text?.Trim() ?? "";
            string to = VoiceLearnToBox?.Text?.Trim() ?? "";
            if (from.Length == 0 || to.Length == 0) return;

            VoicePersonalizer.RecordRule(_voiceProfile, from, to);
            if (VoiceLearnFromBox != null) VoiceLearnFromBox.Text = "";
            if (VoiceLearnToBox != null) VoiceLearnToBox.Text = "";
            SaveVoiceProfileAsync();
            RefreshVoicePersonalizeUI();
            SetVoiceTranscript($"Saved: \"{from}\" → \"{to}\"");
            if (_isExpanded && _activeTab == "Voice") RecalculateTargetSize();
        }

        private void VoiceLearnBox_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Enter)
            {
                e.Handled = true;
                VoiceLearnAdd_Click(null, null);
            }
        }

        private void RefreshVoicePersonalizeUI()
        {
            if (VoicePersonalizeMetaText != null)
            {
                int macros = _voiceProfile?.Macros?.Count ?? 0;
                int rules = (_voiceProfile?.Aliases?.Count ?? 0) + (_voiceProfile?.Corrections?.Count ?? 0);
                VoicePersonalizeMetaText.Text = $"{macros} macros · {rules} rules";
            }

            if (VoiceLearnedItemsList == null) return;
            VoiceLearnedItemsList.Children.Clear();

            var entries = VoicePersonalizer.GetLearnedEntries(_voiceProfile);
            foreach (var entry in entries.Take(6))
            {
                var row = new Grid { ColumnSpacing = 6 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var label = new TextBlock
                {
                    Text = $"{entry.Heard}  →  {entry.Intended}",
                    Foreground = GetCachedBrush(255, 203, 213, 225),
                    FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                Grid.SetColumn(label, 0);

                var removeIcon = new FontIcon { Glyph = "\uE711", FontSize = 9, Foreground = GetCachedBrush(255, 142, 149, 162) };
                AutomationHelper.SetDecorative(removeIcon);
                var removeBtn = new Button
                {
                    Content = removeIcon,
                    Background = GetCachedBrush(0xFF, 0x1E, 0x20, 0x26),
                    BorderBrush = GetCachedBrush(0, 0, 0, 0),
                    BorderThickness = new Thickness(0),
                    CornerRadius = new CornerRadius(6),
                    Width = 22,
                    Height = 22,
                    Padding = new Thickness(0),
                    Tag = entry
                };
                removeBtn.Click += (s, _) =>
                {
                    if (s is Button b && b.Tag is VoiceLearnedEntry target)
                    {
                        VoicePersonalizer.RemoveRule(_voiceProfile, target.Heard, target.IsAlias);
                        SaveVoiceProfileAsync();
                        RefreshVoicePersonalizeUI();
                        if (_isExpanded && _activeTab == "Voice") RecalculateTargetSize();
                    }
                };
                Grid.SetColumn(removeBtn, 1);

                row.Children.Add(label);
                row.Children.Add(removeBtn);
                VoiceLearnedItemsList.Children.Add(row);
            }
        }

        private void SetVoiceTranscript(string text)
        {
            _lastVoiceTranscript = text ?? "";
            if (VoiceTranscriptText == null) return;
            VoiceTranscriptText.Text = _lastVoiceTranscript;
            VoiceTranscriptText.Visibility = string.IsNullOrWhiteSpace(_lastVoiceTranscript) ? Visibility.Collapsed : Visibility.Visible;
        }

        private bool EnsureTopCommandResultRowRealized()
        {
            if (_isTopCommandResultRowRealized && TopCommandResultRow != null)
            {
                return true;
            }

            try
            {
                if (TopCommandBarContainer?.FindName("TopCommandResultRow") is Border)
                {
                    _isTopCommandResultRowRealized = true;
                    return TopCommandResultRow != null;
                }
            }
            catch { }

            return TopCommandResultRow != null;
        }

        private void HideTopCommandResultRow()
        {
            _commandFeedbackTimer?.Stop();
            _isCommandFeedbackShowing = false;
            _lastCommandEvaluation = CommandBarEvaluation.Empty;

            if (TopCommandResultRow != null && TopCommandResultRow.Visibility != Visibility.Collapsed)
            {
                TopCommandResultRow.Visibility = Visibility.Collapsed;
                if (_isExpanded) RecalculateTargetSize();
            }
        }

        private void ApplyTopCommandEvaluation(CommandBarEvaluation eval)
        {
            _lastCommandEvaluation = eval ?? CommandBarEvaluation.Empty;

            if (!_lastCommandEvaluation.HasResult)
            {
                HideTopCommandResultRow();
                return;
            }

            if (!EnsureTopCommandResultRowRealized()) return;

            (byte r, byte g, byte b) = _lastCommandEvaluation.Kind switch
            {
                CommandBarResultKind.Calculation => ((byte)0x38, (byte)0xBD, (byte)0xF8),
                CommandBarResultKind.UnitConversion => ((byte)0x2D, (byte)0xD4, (byte)0xBF),
                CommandBarResultKind.TimezoneConversion => ((byte)0xA7, (byte)0x8B, (byte)0xFA),
                CommandBarResultKind.Command => ((byte)0x34, (byte)0xD3, (byte)0x99),
                CommandBarResultKind.Unsupported => ((byte)0xFB, (byte)0xBF, (byte)0x24),
                _ => ((byte)0x94, (byte)0xA3, (byte)0xB8)
            };

            if (TopCommandResultBadge != null)
            {
                TopCommandResultBadge.Background = GetCachedBrush(0x26, r, g, b);
            }
            if (TopCommandResultBadgeText != null)
            {
                TopCommandResultBadgeText.Text = _lastCommandEvaluation.CategoryBadge;
                TopCommandResultBadgeText.Foreground = GetCachedBrush(0xFF, r, g, b);
            }
            if (TopCommandResultText != null)
            {
                TopCommandResultText.Text = _lastCommandEvaluation.DisplayText;
            }
            if (TopCommandResultHint != null)
            {
                TopCommandResultHint.Text = _lastCommandEvaluation.ActionHint;
            }

            AutomationProperties.SetName(
                TopCommandResultRow,
                string.IsNullOrWhiteSpace(_lastCommandEvaluation.ActionHint)
                    ? _lastCommandEvaluation.DisplayText
                    : $"{_lastCommandEvaluation.DisplayText}. {_lastCommandEvaluation.ActionHint}");

            bool visibilityChanged = TopCommandResultRow.Visibility != Visibility.Visible;
            ResetContentVisualImmediate(TopCommandResultRow, 1.0f, 0.0f);
            TopCommandResultRow.Visibility = Visibility.Visible;
            if (visibilityChanged && _isExpanded)
            {
                RecalculateTargetSize();
            }
        }

        private void ShowTopCommandFeedback(string badge, string message, byte r, byte g, byte b)
        {
            if (!EnsureTopCommandResultRowRealized()) return;

            _isCommandFeedbackShowing = true;
            if (TopCommandResultBadge != null)
            {
                TopCommandResultBadge.Background = GetCachedBrush(0x26, r, g, b);
            }
            if (TopCommandResultBadgeText != null)
            {
                TopCommandResultBadgeText.Text = badge;
                TopCommandResultBadgeText.Foreground = GetCachedBrush(0xFF, r, g, b);
            }
            if (TopCommandResultText != null)
            {
                TopCommandResultText.Text = message;
            }
            if (TopCommandResultHint != null)
            {
                TopCommandResultHint.Text = "";
            }
            AutomationProperties.SetName(TopCommandResultRow, message);

            bool visibilityChanged = TopCommandResultRow.Visibility != Visibility.Visible;
            ResetContentVisualImmediate(TopCommandResultRow, 1.0f, 0.0f);
            TopCommandResultRow.Visibility = Visibility.Visible;
            if (visibilityChanged && _isExpanded)
            {
                RecalculateTargetSize();
            }

            _accessibilityAnnouncer?.AnnounceStatus(message, "islandos-command-bar");

            if (_commandFeedbackTimer == null)
            {
                _commandFeedbackTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1400) };
                _commandFeedbackTimer.Tick += (_, _) =>
                {
                    _commandFeedbackTimer.Stop();
                    if (!_isCommandFeedbackShowing) return;
                    _isCommandFeedbackShowing = false;
                    string currentText = VoiceAssistantCommandBox?.Text ?? "";
                    if (string.IsNullOrWhiteSpace(currentText))
                    {
                        if (TopCommandResultRow != null && TopCommandResultRow.Visibility == Visibility.Visible)
                        {
                            int fadeVer = _contentTransitionVersion;
                            AnimateContentFade(
                                TopCommandResultRow,
                                show: false,
                                wasVisible: true,
                                durationMs: 140,
                                delayMs: 0,
                                coldStartOffsetY: 0,
                                transitionVersion: fadeVer,
                                onCompleted: () =>
                                {
                                    if (!_isCommandFeedbackShowing && string.IsNullOrWhiteSpace(VoiceAssistantCommandBox?.Text))
                                    {
                                        HideTopCommandResultRow();
                                    }
                                });
                        }
                        else
                        {
                            HideTopCommandResultRow();
                        }
                    }
                    else
                    {
                        ApplyTopCommandEvaluation(CommandBarEvaluator.Evaluate(currentText, _voiceProfile));
                    }
                };
            }

            _commandFeedbackTimer.Stop();
            _commandFeedbackTimer.Start();
        }

        private void VoiceAssistantCommandBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            _commandFeedbackTimer?.Stop();
            _isCommandFeedbackShowing = false;
            string text = VoiceAssistantCommandBox?.Text ?? "";
            ApplyTopCommandEvaluation(CommandBarEvaluator.Evaluate(text, _voiceProfile));
        }

        private async Task ExecuteTopCommandPrimaryActionAsync()
        {
            if (VoiceAssistantCommandBox == null) return;

            string raw = VoiceAssistantCommandBox.Text ?? "";
            if (string.IsNullOrWhiteSpace(raw)) return;

            var eval = CommandBarEvaluator.Evaluate(raw, _voiceProfile);
            _lastCommandEvaluation = eval;

            if (eval.CanCopy)
            {
                try
                {
                    var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
                    dp.SetText(eval.CopyText);
                    Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
                    ShowTopCommandFeedback("COPIED", $"Copied {eval.CopyText}", 0x34, 0xD3, 0x99);
                }
                catch
                {
                    ShowTopCommandFeedback("ERROR", "Could not copy to clipboard", 0xEF, 0x44, 0x44);
                }
                return;
            }

            if (eval.Kind == CommandBarResultKind.Unsupported)
            {
                ApplyTopCommandEvaluation(eval);
                return;
            }

            VoiceAssistantCommandBox.Text = "";
            HideTopCommandResultRow();
            string reply = await ExecuteVoiceAssistantCommandAsync(raw);
            if (_isExpanded && !string.IsNullOrWhiteSpace(reply))
            {
                ShowTopCommandReplyFeedback(reply);
            }
        }

        private void ShowTopCommandReplyFeedback(string reply)
        {
            if (string.IsNullOrWhiteSpace(reply)) return;

            if (reply.StartsWith("Command failed:", StringComparison.OrdinalIgnoreCase) ||
                reply.StartsWith("Couldn't find", StringComparison.OrdinalIgnoreCase) ||
                reply.StartsWith("Could not ", StringComparison.OrdinalIgnoreCase) ||
                reply.StartsWith("Failed to ", StringComparison.OrdinalIgnoreCase) ||
                reply.StartsWith("Screenshot failed:", StringComparison.OrdinalIgnoreCase) ||
                reply.StartsWith("Blocked unsafe", StringComparison.OrdinalIgnoreCase))
            {
                ShowTopCommandFeedback("ERROR", reply, 0xEF, 0x44, 0x44);
            }
            else if (reply.StartsWith("Heard \"", StringComparison.OrdinalIgnoreCase) ||
                     reply.StartsWith("Did you mean", StringComparison.OrdinalIgnoreCase) ||
                     reply.StartsWith("No speech", StringComparison.OrdinalIgnoreCase))
            {
                ShowTopCommandFeedback("INFO", reply, 0xFB, 0xBF, 0x24);
            }
            else
            {
                ShowTopCommandFeedback("DONE", reply, 0x34, 0xD3, 0x99);
            }
        }

        private void VoiceAssistantCommandBox_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Enter && VoiceAssistantCommandBox != null)
            {
                e.Handled = true;
                RunUiAction(nameof(VoiceAssistantCommandBox_PreviewKeyDown), ExecuteTopCommandPrimaryActionAsync);
            }
        }

        private void VoiceAssistantCommandBox_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Escape)
            {
                if (VoiceAssistantCommandBox != null && !string.IsNullOrEmpty(VoiceAssistantCommandBox.Text))
                {
                    e.Handled = true;
                    VoiceAssistantCommandBox.Text = "";
                    HideTopCommandResultRow();
                }
                return;
            }

            if (e.Key == VirtualKey.Enter && !e.Handled && VoiceAssistantCommandBox != null)
            {
                e.Handled = true;
                RunUiAction(nameof(VoiceAssistantCommandBox_KeyDown), ExecuteTopCommandPrimaryActionAsync);
            }
        }

        private void TopCommandResultRow_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            e.Handled = true;
            _suppressTextInputBlurDemote = true;
            RunUiAction(nameof(TopCommandResultRow_PointerPressed), async () =>
            {
                try
                {
                    await ExecuteTopCommandPrimaryActionAsync();
                }
                finally
                {
                    _suppressTextInputBlurDemote = false;
                }
            });
        }

        private async Task StartVoiceListeningAsync(bool assistantMode, bool autoStopOnSilence)
        {
            if (!EnsureVoiceServiceInitialized()) return;

            if (_pendingVoiceStopTask != null)
            {
                await _pendingVoiceStopTask;
            }
            else if (_isVoiceListeningActive)
            {
                await StopVoiceListeningAndFinalizeAsync();
            }

            if (_hardwareMonitorsDisposed || _tinyAsrService == null) return;

            long startGeneration = ++_voiceSessionGeneration;
            _assistantTranscriptBuffer = "";

            if (VoicePillLiveText != null)
            {
                VoicePillLiveText.Text = string.Empty;
                VoicePillLiveText.Visibility = Visibility.Collapsed;
            }

            if (VoiceLiveMeterLabel != null)
            {
                VoiceLiveMeterLabel.Text = assistantMode ? "Listening for command..." : "Listening...";
            }

            if (VoicePillModeIcon != null)
            {
                VoicePillModeIcon.Glyph = SemanticCuePolicy.ResolveVoiceModeGlyph(assistantMode);
                VoicePillModeIcon.Foreground = assistantMode
                    ? GetCachedBrush(255, 129, 140, 248) // Indigo for Assistant
                    : GetCachedBrush(255, 34, 211, 238); // Cyan for Dictation
            }

            _accessibilityAnnouncer?.AnnounceStatus(
                (_tinyAsrService?.ModelsDownloadedCached == true)
                    ? (assistantMode ? "Listening for command" : "Voice dictation listening")
                    : "Downloading voice model");

            // Ensure dictation always targets the external foreground window, whether starting from
            // the expanded Voice panel or while collapsed with IslandOS holding foreground focus.
            if (!assistantMode)
            {
                if (_isExpanded)
                {
                    CollapseIsland(restorePreviousFocus: true);
                }
                else if (_focusCoordinator.IsInputFocusPromoted || _focusCoordinator.IsIslandForeground(_hwnd))
                {
                    _focusCoordinator.DemoteInputFocus(_hwnd, restorePreviousFocus: true);
                    UpdateWindowSwitcherVisibility(isExpanded: false);
                }
            }

            var (ok, message) = await _tinyAsrService.StartListeningAsync(assistantMode, autoStopOnSilence);
            if (_hardwareMonitorsDisposed || _tinyAsrService == null || startGeneration != _voiceSessionGeneration)
            {
                return;
            }

            if (!ok)
            {
                if (_tinyAsrService.IsLoaded)
                {
                    TouchVoiceModelActivity();
                }
                SetVoiceTranscript(message);
                ShowNotificationBanner("LOLA", "Could not start mic", message, "\uE720", "Voice");
                UpdateVoiceUi(_tinyAsrService.GetSnapshot());
                return;
            }

            TouchVoiceModelActivity();
            _isVoiceListeningActive = true;
            UpdateVoiceUi(_tinyAsrService.GetSnapshot());
            UpdateCollapsedState();
            RecalculateTargetSize();
            SyncVoiceAndTopLineTimers();
        }

        private Task StopVoiceListeningAndFinalizeAsync()
            => StopVoiceListeningAndFinalizeAsync(completionStatusOverride: null);

        private Task StopVoiceListeningAndFinalizeAsync(string completionStatusOverride)
        {
            if (_pendingVoiceStopTask != null)
            {
                return _pendingVoiceStopTask;
            }

            if (_tinyAsrService == null || !_isVoiceListeningActive)
            {
                return Task.CompletedTask;
            }

            var service = _tinyAsrService;
            long stopGeneration = _voiceSessionGeneration;
            bool wasAssistant = service.IsAssistantMode;
            string capturedAssistantBuffer = _assistantTranscriptBuffer;
            _assistantTranscriptBuffer = "";

            _isVoiceListeningActive = false;
            TouchVoiceModelActivity();
            _voicePollTimer?.Stop();

            Task<string> stopTask = string.IsNullOrWhiteSpace(completionStatusOverride)
                ? _tinyAsrService.StopListeningAsync()
                : _tinyAsrService.StopListeningAsync(completionStatusOverride);
            UpdateVoiceUi(service.GetSnapshot());
            UpdateCollapsedState();
            RecalculateTargetSize();
            SyncVoiceAndTopLineTimers();

            Task finalizeTask = FinalizeVoiceListeningAfterStopAsync(
                service,
                stopTask,
                stopGeneration,
                wasAssistant,
                capturedAssistantBuffer,
                hasNativeError: !string.IsNullOrWhiteSpace(completionStatusOverride));

            if (!finalizeTask.IsCompleted)
            {
                _pendingVoiceStopTask = finalizeTask;
            }

            return finalizeTask;
        }

        private async Task FinalizeVoiceListeningAfterStopAsync(
            TinyAsrService service,
            Task<string> stopTask,
            long stopGeneration,
            bool wasAssistant,
            string capturedAssistantBuffer,
            bool hasNativeError = false)
        {
            try
            {
                string tail = await stopTask;
                if (_hardwareMonitorsDisposed || _tinyAsrService != service || stopGeneration != _voiceSessionGeneration)
                {
                    return;
                }

                TouchVoiceModelActivity();
                UpdateVoiceUi(service.GetSnapshot());
                UpdateCollapsedState();
                RecalculateTargetSize();
                SyncVoiceAndTopLineTimers();

                if (wasAssistant)
                {
                    string fullCmd = $"{capturedAssistantBuffer} {tail}".Trim();
                    if (!string.IsNullOrWhiteSpace(fullCmd))
                    {
                        RunUiAction(nameof(ExecuteVoiceAssistantCommandAsync), async () =>
                        {
                            string reply = await ExecuteVoiceAssistantCommandAsync(fullCmd);
                            if (_isExpanded && !string.IsNullOrWhiteSpace(reply) &&
                                !string.Equals(_activeTab, "Voice", StringComparison.OrdinalIgnoreCase))
                            {
                                ShowTopCommandReplyFeedback(reply);
                            }
                        });
                    }
                    else if (!hasNativeError)
                    {
                        const string noSpeechMsg = "No speech detected. Check your microphone and try again.";
                        SetVoiceTranscript(noSpeechMsg);
                        if (_isExpanded && !string.Equals(_activeTab, "Voice", StringComparison.OrdinalIgnoreCase))
                        {
                            ShowTopCommandFeedback("INFO", noSpeechMsg, 0xFB, 0xBF, 0x24);
                        }
                        else if (!_isExpanded)
                        {
                            ShowNotificationBanner("LOLA", "No speech detected", "Check your microphone and try again", "\uE720", "Voice");
                        }
                    }
                }
                else if (!string.IsNullOrWhiteSpace(tail))
                {
                    if (VoiceIntentParser.HasWakePrefix(tail))
                    {
                        RunUiAction(nameof(ExecuteVoiceAssistantCommandAsync), () => ExecuteVoiceAssistantCommandAsync(tail));
                    }
                    else
                    {
                        string correctedTail = VoicePersonalizer.ApplyCorrections(tail, _voiceProfile);
                        TinyAsrService.TypeTextIntoFocusedWindow(correctedTail);
                        SetVoiceTranscript($"Typed: \"{correctedTail}\"");
                    }
                }
            }
            finally
            {
                _pendingVoiceStopTask = null;
            }
        }

        private void VoicePollTimer_Tick(object sender, object e)
        {
            if (_tinyAsrService == null || !_isVoiceListeningActive)
            {
                _voicePollTimer?.Stop();
                return;
            }

            var (committed, partial, isActive, eouTriggered) = _tinyAsrService.PollListening();

            if (!string.IsNullOrWhiteSpace(committed))
            {
                if (_tinyAsrService.IsAssistantMode)
                {
                    _assistantTranscriptBuffer = string.IsNullOrWhiteSpace(_assistantTranscriptBuffer)
                        ? committed
                        : $"{_assistantTranscriptBuffer} {committed}";
                }
                else if (VoiceIntentParser.HasWakePrefix(committed))
                {
                    RunUiAction(nameof(ExecuteVoiceAssistantCommandAsync), () => ExecuteVoiceAssistantCommandAsync(committed));
                }
                else
                {
                    string correctedCommitted = VoicePersonalizer.ApplyCorrections(committed, _voiceProfile);
                    TinyAsrService.TypeTextIntoFocusedWindow(correctedCommitted + " ");
                    SetVoiceTranscript($"Typed: \"{correctedCommitted}\"");
                }
            }

            string transcript = SemanticCuePolicy.ResolveVoicePillTranscript(partial, committed);
            bool hasTranscript = !string.IsNullOrWhiteSpace(transcript);

            if (VoicePillLiveText != null)
            {
                Visibility nextVisibility = hasTranscript ? Visibility.Visible : Visibility.Collapsed;
                bool visibilityChanged = VoicePillLiveText.Visibility != nextVisibility;
                VoicePillLiveText.Text = transcript;
                VoicePillLiveText.Visibility = nextVisibility;
                if (visibilityChanged && !_isExpanded)
                {
                    RecalculateTargetSize();
                }
            }

            if (VoiceLiveMeterLabel != null)
            {
                VoiceLiveMeterLabel.Text = hasTranscript
                    ? transcript
                    : (_tinyAsrService.IsAssistantMode ? "Listening for command..." : "Listening...");
            }

            if (eouTriggered || !isActive)
            {
                string nativeErr = !isActive && !eouTriggered ? NativeInterop.GetAsrLastError() : "";
                string statusOverride = !string.IsNullOrWhiteSpace(nativeErr) ? $"Mic error: {nativeErr}" : null;
                _voicePollTimer?.Stop();
                RunUiAction(nameof(VoicePollTimer_Tick), async () =>
                {
                    await StopVoiceListeningAndFinalizeAsync(statusOverride);
                    if (_hardwareMonitorsDisposed) return;
                    if (!string.IsNullOrWhiteSpace(nativeErr))
                    {
                        SetVoiceTranscript($"Mic error: {nativeErr}");
                        if (VoiceStatusText != null) VoiceStatusText.Text = $"Mic error: {nativeErr}";
                        ShowNotificationBanner("MIC ERROR", "Voice listening stopped", nativeErr, "\uE720", "Voice");
                    }
                });
            }
        }

        private void OnExternalTextFocusChanged(bool isFocused, IntPtr focusedHwnd)
        {
            if (_hardwareMonitorsDisposed) return;

            DispatcherQueue.TryEnqueue(() =>
            {
                RunUiAction(nameof(OnExternalTextFocusChanged), async () =>
                {
                    if (!IdleTimerPolicy.ShouldMonitorTextFocus(
                            _isHidden,
                            _isExpanded,
                            _isRecordingActive,
                            _isVoiceListeningActive,
                            _voiceTriggerMode))
                    {
                        _externalTextFocusMonitor?.Stop();
                        return;
                    }

                    if (isFocused != _isExternalTextFocused)
                    {
                        _isExternalTextFocused = isFocused;
                        if (!isFocused)
                        {
                            _lastAutoTriggeredHwnd = IntPtr.Zero;
                        }
                        UpdateCollapsedState();
                    }

                    if (isFocused &&
                        _voiceTriggerMode == VoiceTriggerMode.AutoListenOnFocus &&
                        focusedHwnd != IntPtr.Zero &&
                        focusedHwnd != _lastAutoTriggeredHwnd &&
                        _tinyAsrService?.ModelsDownloadedCached == true)
                    {
                        _lastAutoTriggeredHwnd = focusedHwnd;
                        await StartVoiceListeningAsync(assistantMode: false, autoStopOnSilence: true);
                    }
                });
            });
        }

        private void UpdateVoiceUi(TinyAsrStatusSnapshot snap)
        {
            if (snap == null) return;

            _unifiedDownloadFeed?.ReportTinyAsrStatus(snap);

            if (VoiceStatusText != null)
            {
                VoiceStatusText.Text = snap.StatusMessage;
            }

            if (VoiceDownloadModelBtn != null)
            {
                if (snap.ModelsLoaded)
                {
                    VoiceDownloadModelBtn.Visibility = Visibility.Collapsed;
                }
                else if (snap.IsDownloading)
                {
                    VoiceDownloadModelBtn.Visibility = Visibility.Visible;
                    VoiceDownloadModelBtn.IsEnabled = false;
                    VoiceDownloadModelBtn.Content = $"{snap.DownloadPercent}%";
                }
                else if (snap.ModelsDownloaded)
                {
                    VoiceDownloadModelBtn.Visibility = Visibility.Visible;
                    VoiceDownloadModelBtn.IsEnabled = true;
                    VoiceDownloadModelBtn.Content = "Load";
                }
                else
                {
                    VoiceDownloadModelBtn.Visibility = Visibility.Visible;
                    VoiceDownloadModelBtn.IsEnabled = true;
                    VoiceDownloadModelBtn.Content = "Download";
                }
            }

            if (VoiceDictateBtn != null)
            {
                bool dictating = snap.IsListening && !snap.IsAssistantMode;
                VoiceDictateBtn.Content = dictating ? "Stop" : "Dictate";
            }

            if (VoiceAskAssistantBtn != null)
            {
                bool assisting = snap.IsListening && snap.IsAssistantMode;
                VoiceAskAssistantBtn.Content = assisting ? "Stop" : "Ask Lola";
            }

            if (VoiceLiveMeterBar != null)
            {
                VoiceLiveMeterBar.Visibility = snap.IsListening ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        private async Task<string> ExecuteVoiceAssistantCommandAsync(string text)
        {
            return await ExecuteVoiceAssistantCommandInternalAsync(text, depth: 0);
        }

        private async Task<string> ExecuteVoiceAssistantCommandInternalAsync(string text, int depth)
        {
            string rawTrimmed = (text ?? "").Trim();
            if (rawTrimmed.Length == 0 || depth > 2) return "";

            // Step 1: Post-transcription personal corrections
            string trimmed = depth == 0 ? VoicePersonalizer.ApplyCorrections(rawTrimmed, _voiceProfile) : rawTrimmed;

            // Step 2: Multi-step user/built-in macros (e.g. "study mode", "recording mode")
            if (depth == 0 && VoicePersonalizer.TryResolveMacro(trimmed, _voiceProfile, out var macro) && macro.Commands?.Count > 0)
            {
                var stepReplies = new List<string>();
                foreach (string stepCmd in macro.Commands)
                {
                    stepReplies.Add(await ExecuteVoiceAssistantCommandInternalAsync(stepCmd, depth + 1));
                }
                string macroReply = $"{macro.Name}: {string.Join(" · ", stepReplies)}";
                SetVoiceTranscript(macroReply);
                if (!_isExpanded) ShowNotificationBanner("LOLA", macro.Name, string.Join(" · ", stepReplies), "\uE720", "Voice");
                return macroReply;
            }

            // Step 3: Custom voice aliases (e.g. "my browser" -> "open chrome")
            if (depth == 0 && VoicePersonalizer.TryResolveAlias(trimmed, _voiceProfile, out string aliasTarget))
            {
                return await ExecuteVoiceAssistantCommandInternalAsync(aliasTarget, depth + 1);
            }

            // Step 4: Exact parser + safe fuzzy/phonetic fallback with confidence guardrails
            var intent = VoiceIntentParser.Parse(trimmed);
            string fuzzyNote = "";
            if (!intent.IsMatched && depth == 0)
            {
                var fuzzy = VoicePersonalizer.MatchFuzzyCommand(trimmed);
                if (fuzzy != null)
                {
                    if (!fuzzy.NeedsConfirmation)
                    {
                        intent = fuzzy.Intent;
                        fuzzyNote = $" (matched \"{fuzzy.CanonicalCommand}\")";
                    }
                    else
                    {
                        string suggestReply = $"Did you mean \"{fuzzy.CanonicalCommand}\"? Click the person icon to save it as an alias.";
                        SetVoiceTranscript(suggestReply);
                        if (!_isExpanded) ShowNotificationBanner("LOLA", "Did you mean?", fuzzy.CanonicalCommand, "\uE720", "Voice");
                        return suggestReply;
                    }
                }
            }

            string reply;

            if (!intent.IsMatched)
            {
                if (depth == 0)
                {
                    var eval = CommandBarEvaluator.Evaluate(trimmed);
                    if (eval.CanCopy)
                    {
                        try
                        {
                            var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
                            dp.SetText(eval.CopyText);
                            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
                        }
                        catch { }

                        reply = $"{eval.DisplayText} (copied)";
                        SetVoiceTranscript(reply);
                        if (!_isExpanded) ShowNotificationBanner("LOLA", rawTrimmed, eval.DisplayText, "\uE720", "Voice");
                        return reply;
                    }
                    if (eval.Kind == CommandBarResultKind.Unsupported)
                    {
                        reply = eval.DisplayText;
                        SetVoiceTranscript(reply);
                        if (!_isExpanded) ShowNotificationBanner("LOLA", rawTrimmed, eval.DisplayText, "\uE720", "Voice");
                        return reply;
                    }
                }

                reply = $"Heard \"{rawTrimmed}\" — try: record this, allow this, study mode, take a screenshot, or \"help\".";
                SetVoiceTranscript(reply);
                if (!_isExpanded) ShowNotificationBanner("LOLA", "Command not matched", rawTrimmed, "\uE720", "Voice");
                return reply;
            }

            try
            {
                switch (intent.Kind)
                {
                    case VoiceIntentKind.Help:
                        reply = "Lola can: pin/unpin this window, keep awake (30m/1h/2h/off), record this, allow/block this, study mode, take a screenshot, screen record, manage Guard/tasks/Focus, clear clipboard/shelf, open any tab, or open apps & sites.";
                        break;

                    case VoiceIntentKind.KeepAwakeControl:
                    {
                        bool turnOn = intent.BoolValue ?? !string.Equals(intent.Target, "off", StringComparison.OrdinalIgnoreCase);
                        DesktopUtilityOperationResult awakeResult;
                        if (turnOn)
                        {
                            TimeSpan? duration = intent.NumericValue.HasValue && intent.NumericValue.Value > 0
                                ? TimeSpan.FromMinutes(intent.NumericValue.Value)
                                : null;
                            awakeResult = _desktopUtilityController.EnableKeepAwake(duration);
                        }
                        else
                        {
                            awakeResult = _desktopUtilityController.DisableKeepAwake();
                        }
                        _lastDesktopUtilityStatusMessage = awakeResult.Message;
                        SyncDesktopUtilityUi();
                        UpdateCollapsedState();
                        reply = awakeResult.Message;
                        break;
                    }

                    case VoiceIntentKind.ActiveWindowAction:
                    {
                        if (intent.Target == "unpin_all")
                        {
                            int unpinned = _desktopUtilityController.UnpinAll(_hwnd);
                            reply = unpinned == 0
                                ? "No pinned windows to unpin."
                                : (unpinned == 1 ? "Unpinned 1 window." : $"Unpinned {unpinned} windows.");
                            _lastDesktopUtilityStatusMessage = reply;
                            SyncDesktopUtilityUi();
                            break;
                        }

                        var appInfo = TinyAsrService.GetActiveExternalAppInfo(_hwnd, _focusCoordinator.PreviousForegroundHwnd);
                        if (intent.Target == "pin" || intent.Target == "unpin")
                        {
                            IntPtr targetHwnd = appInfo.Hwnd != IntPtr.Zero
                                ? appInfo.Hwnd
                                : _focusCoordinator.PreviousForegroundHwnd;
                            bool pin = intent.Target == "pin";
                            var pinResult = _desktopUtilityController.SetWindowPinned(targetHwnd, pin, _hwnd);
                            _lastDesktopUtilityStatusMessage = pinResult.Message;
                            SyncDesktopUtilityUi();
                            reply = pinResult.Message;
                        }
                        else if (intent.Target == "record")
                        {
                            if (appInfo.Hwnd == IntPtr.Zero)
                            {
                                reply = "No active window found to record.";
                            }
                            else
                            {
                                _selectedCaptureHwnd = appInfo.Hwnd;
                                SetRecorderCaptureMode(RecorderCaptureMode.Window);
                                await StartScreenRecordingAsync();
                                string winLabel = string.IsNullOrWhiteSpace(appInfo.WindowTitle) ? "active window" : appInfo.WindowTitle;
                                reply = $"Recording {winLabel}.";
                            }
                        }
                        else if (intent.Target == "allow" || intent.Target == "block")
                        {
                            if (string.IsNullOrWhiteSpace(appInfo.ExePath))
                            {
                                reply = "Could not detect the active app.";
                            }
                            else
                            {
                                bool allow = intent.Target == "allow";
                                if (_dataGuardController == null)
                                {
                                    reply = "Data Guard unavailable.";
                                    break;
                                }
                                if (_dataGuardAllApps.Count == 0) await RefreshDataGuardAppsAsync();
                                string key = DataGuardAppResolver.NormalizePathKey(appInfo.ExePath);
                                string friendly = DataGuardAppResolver.GetFriendlyAppName(appInfo.ExePath);
                                var match = _dataGuardAllApps.FirstOrDefault(a =>
                                    string.Equals(DataGuardAppResolver.NormalizePathKey(a.ExecutablePath), key, StringComparison.Ordinal));
                                var prevSaved = CloneSavedApps(_dataGuardSettings.AllowedApps);
                                var prevAllowed = SnapshotAllowedStates(_dataGuardAllApps);
                                if (match != null)
                                {
                                    match.IsAllowed = allow;
                                }
                                _dataGuardSettings.AllowedApps ??= new List<DataGuardSavedApp>();
                                var saved = _dataGuardSettings.AllowedApps.FirstOrDefault(s =>
                                    string.Equals(DataGuardAppResolver.NormalizePathKey(s.ExecutablePath), key, StringComparison.Ordinal));
                                if (saved != null)
                                {
                                    saved.IsAllowed = allow;
                                    saved.DisplayName = friendly;
                                }
                                else if (allow)
                                {
                                    _dataGuardSettings.AllowedApps.Add(new DataGuardSavedApp
                                    {
                                        DisplayName = friendly,
                                        ExecutablePath = appInfo.ExePath,
                                        IsAllowed = true,
                                        IsUserAdded = true
                                    });
                                }
                                SaveDataGuardSettings();
                                SyncWifiSessionAppsDataGuardState();
                                UpdateDataGuardStatusUI(_dataGuardController.CurrentStatus);
                                if (_dataGuardController.CurrentStatus.IsEnabled)
                                {
                                    bool synced = await _dataGuardController.SyncAllowedAppsAsync(SnapshotDataGuardApps(), _dataGuardSettings.AutoAllowEssentials);
                                    if (!synced)
                                    {
                                        RestoreDataGuardState(prevSaved, prevAllowed);
                                        reply = $"Failed to update {friendly} in Guard.";
                                        break;
                                    }
                                    UpdateDataGuardStatusUI(_dataGuardController.CurrentStatus);
                                }
                                reply = allow ? $"Allowed {friendly} in Guard." : $"Blocked {friendly} in Guard.";
                            }
                        }
                        else
                        {
                            reply = "Done.";
                        }
                        break;
                    }

                    case VoiceIntentKind.TakeScreenshot:
                    {
                        var monitor = GetActiveMonitorBounds();
                        var shot = await ScreenshotService.CaptureScreenToPngAsync(
                            monitor.X, monitor.Y, monitor.Width, monitor.Height, _hwnd, _isRecordingActive, DispatcherQueue);
                        if (!shot.Ok)
                        {
                            reply = $"Screenshot failed: {shot.Error}";
                        }
                        else
                        {
                            try
                            {
                                var sf = await Windows.Storage.StorageFile.GetFileFromPathAsync(shot.FilePath);
                                var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
                                dp.SetBitmap(Windows.Storage.Streams.RandomAccessStreamReference.CreateFromFile(sf));
                                dp.SetStorageItems(new IStorageItem[] { sf });
                                _isSettingClipboardInternally = true;
                                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
                                Windows.ApplicationModel.DataTransfer.Clipboard.Flush();
                                try
                                {
                                    _clipboardSequenceTracker.MarkSuppressed(GetClipboardSequenceNumber());
                                }
                                catch { }
                            }
                            catch { }
                            finally
                            {
                                _isSettingClipboardInternally = false;
                            }
                            string fileName = Path.GetFileName(shot.FilePath);
                            reply = $"Saved {fileName} & copied to clipboard.";
                            _ = ShowScreenshotCueFromFileAsync(shot.FilePath, ScreenshotCueSource.VoiceCapture);
                        }
                        break;
                    }

                    case VoiceIntentKind.PickColor:
                    {
                        _ = LaunchColorPickerAsync();
                        reply = "Opened color picker.";
                        break;
                    }

                    case VoiceIntentKind.LiveTextCopy:
                    {
                        _ = LaunchLiveTextAsync();
                        reply = "Opened Live Text OCR.";
                        break;
                    }

                    case VoiceIntentKind.OpenScreenshotsFolder:
                    {
                        string dir = ScreenshotPathHelper.GetDefaultScreenshotsDirectory();
                        Directory.CreateDirectory(dir);
                        ProcessLauncher.StartAndDispose(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"\"{dir}\"", UseShellExecute = true });
                        reply = "Opened screenshots folder.";
                        break;
                    }

                    case VoiceIntentKind.IslandWindowControl:
                        switch (intent.Target)
                        {
                            case "expand":
                                ExpandIsland(ResolveCollapsedTargetTab(), IslandActivationSource.KeyboardHotkey);
                                reply = "Expanded Island.";
                                break;
                            case "collapse":
                                CollapseIsland(restorePreviousFocus: true);
                                reply = "Collapsed Island.";
                                break;
                            case "lock_position":
                                _isPositionLocked = true;
                                if (LockPositionToggle != null) LockPositionToggle.IsOn = true;
                                UpdatePositionLockUI();
                                SaveSettings();
                                reply = "Island position locked.";
                                break;
                            case "unlock_position":
                                _isPositionLocked = false;
                                if (LockPositionToggle != null) LockPositionToggle.IsOn = false;
                                UpdatePositionLockUI();
                                SaveSettings();
                                reply = "Island position unlocked.";
                                break;
                            case "reset_position":
                                ResetPosition_Click(null, null);
                                reply = "Reset Island position.";
                                break;
                            default:
                                reply = "Done.";
                                break;
                        }
                        break;

                    case VoiceIntentKind.IslandSettingToggle:
                    {
                        bool on = intent.BoolValue ?? true;
                        switch (intent.Target)
                        {
                            case "voice_nc":
                                _voiceNoiseCancellationEnabled = on;
                                if (_tinyAsrService != null) _tinyAsrService.NoiseCancellationEnabled = on;
                                SyncVoiceNoiseCancelUi();
                                SaveSettings();
                                reply = on ? "Voice noise cancellation ON." : "Voice noise cancellation OFF.";
                                break;
                            case "hover_tabs":
                                _switchTabsOnHover = on;
                                if (SwitchTabsOnHoverToggle != null) SwitchTabsOnHoverToggle.IsOn = on;
                                SaveSettings();
                                reply = on ? "Hover to switch tabs ON." : "Hover to switch tabs OFF.";
                                break;
                            case "click_expand":
                                _expandOnClick = on;
                                if (ExpandOnClickToggle != null) ExpandOnClickToggle.IsOn = on;
                                SaveSettings();
                                reply = on ? "Click to expand ON." : "Click to expand OFF.";
                                break;
                            case "notifications":
                                _autoNotificationExpand = on;
                                if (AutoNotificationToggle != null) AutoNotificationToggle.IsOn = on;
                                SaveSettings();
                                reply = on ? "Notification popups ON." : "Notification popups OFF.";
                                break;
                            case "system_huds":
                                _showSystemHuds = on;
                                if (SystemHudsToggle != null) SystemHudsToggle.IsOn = on;
                                SaveSettings();
                                SyncActiveTimers();
                                reply = on ? "System HUDs ON." : "System HUDs OFF.";
                                break;
                            case "idle_metrics":
                                _showIdleMetrics = on;
                                if (IdleMetricsToggle != null) IdleMetricsToggle.IsOn = on;
                                SaveSettings();
                                reply = on ? "Idle metrics ON." : "Idle metrics OFF.";
                                break;
                            case "auto_updates":
                                _autoUpdateEnabled = on;
                                if (AutoUpdateToggle != null) AutoUpdateToggle.IsOn = on;
                                if (_appUpdateService != null) _appUpdateService.AutoUpdateEnabled = on;
                                SaveSettings();
                                reply = on ? "Auto updates ON." : "Auto updates OFF.";
                                break;
                            case "alt_tab":
                                _alwaysShowInAltTab = on;
                                if (AlwaysShowInAltTabToggle != null) AlwaysShowInAltTabToggle.IsOn = on;
                                UpdateWindowSwitcherVisibility(_isExpanded);
                                SaveSettings();
                                reply = on ? "Show in Alt+Tab ON." : "Show in Alt+Tab OFF.";
                                break;
                            default:
                                reply = "Setting updated.";
                                break;
                        }
                        break;
                    }

                    case VoiceIntentKind.OptimizeMemory:
                        MemoryOptimizer.TrimWorkingSet(triggerOptimizedGc: true, minIntervalMs: 0, allowWorkingSetEviction: true);
                        reply = "Memory optimized.";
                        break;

                    case VoiceIntentKind.OpenApp:
                    {
                        var (ok, msg) = TinyAsrService.TryLaunchAppByName(intent.Target);
                        reply = msg;
                        _ = ok;
                        break;
                    }

                    case VoiceIntentKind.OpenUrl:
                        if (VoiceIntentParser.TryNormalizeSafeHttpUrl(intent.Target, out string safeUrl))
                        {
                            ProcessLauncher.StartAndDispose(new ProcessStartInfo { FileName = safeUrl, UseShellExecute = true });
                            reply = $"Opened {safeUrl}";
                        }
                        else
                        {
                            reply = "Blocked unsafe URL.";
                        }
                        break;

                    case VoiceIntentKind.WebSearch:
                    {
                        string searchUrl = "https://www.google.com/search?q=" + Uri.EscapeDataString(intent.Target);
                        ProcessLauncher.StartAndDispose(new ProcessStartInfo { FileName = searchUrl, UseShellExecute = true });
                        reply = $"Searching Google for \"{intent.Target}\".";
                        break;
                    }

                    case VoiceIntentKind.OpenWindowsSetting:
                        if (!string.IsNullOrWhiteSpace(intent.Target) &&
                            intent.Target.StartsWith("ms-settings:", StringComparison.OrdinalIgnoreCase))
                        {
                            ProcessLauncher.StartAndDispose(new ProcessStartInfo { FileName = intent.Target, UseShellExecute = true });
                            reply = $"Opened Windows Settings ({intent.Target}).";
                        }
                        else
                        {
                            reply = "Invalid settings URI.";
                        }
                        break;

                    case VoiceIntentKind.SetVolume:
                    {
                        int pct = Math.Clamp(intent.NumericValue ?? 50, 0, 100);
                        AudioVolumeController.TrySetVolume(pct);
                        _lastVolumePercent = pct;
                        SyncVolumeSliderUI(pct, _lastVolumeMuted);
                        ShowOsdHud("Volume", pct, _lastVolumeMuted);
                        reply = $"Volume set to {pct}%.";
                        break;
                    }

                    case VoiceIntentKind.AdjustVolume:
                    {
                        int cur = _lastVolumePercent >= 0 ? _lastVolumePercent : 50;
                        if (AudioVolumeController.TryGetVolume(out int actual, out _)) cur = actual;
                        int next = Math.Clamp(cur + (intent.NumericValue ?? 10), 0, 100);
                        AudioVolumeController.TrySetVolume(next);
                        _lastVolumePercent = next;
                        SyncVolumeSliderUI(next, _lastVolumeMuted);
                        ShowOsdHud("Volume", next, _lastVolumeMuted);
                        reply = $"Volume set to {next}%.";
                        break;
                    }

                    case VoiceIntentKind.SetMute:
                    {
                        bool mute = intent.BoolValue ?? true;
                        AudioVolumeController.TrySetMute(mute);
                        _lastVolumeMuted = mute;
                        SyncVolumeSliderUI(_lastVolumePercent < 0 ? 50 : _lastVolumePercent, mute);
                        ShowOsdHud("Volume", _lastVolumePercent < 0 ? 50 : _lastVolumePercent, mute);
                        reply = mute ? "Muted volume." : "Unmuted volume.";
                        break;
                    }

                    case VoiceIntentKind.SetMicMute:
                    {
                        bool mute = intent.BoolValue ?? true;
                        AudioVolumeController.TrySetMicMute(mute);
                        _micMuteInitialized = true;
                        _lastMicMuted = mute;
                        UpdateMicMuteVisuals(mute);
                        UpdateCollapsedState();
                        reply = mute ? "Microphone muted." : "Microphone unmuted.";
                        break;
                    }

                    case VoiceIntentKind.SetBrightness:
                    {
                        int pct = Math.Clamp(intent.NumericValue ?? 60, 5, 100);
                        QueueBrightnessWrite(pct);
                        ShowOsdHud("Brightness", pct, false);
                        reply = $"Brightness set to {pct}%.";
                        break;
                    }

                    case VoiceIntentKind.AdjustBrightness:
                    {
                        int cur = _lastBrightnessPercent >= 0 ? _lastBrightnessPercent : 60;
                        int next = Math.Clamp(cur + (intent.NumericValue ?? 15), 5, 100);
                        QueueBrightnessWrite(next);
                        ShowOsdHud("Brightness", next, false);
                        reply = $"Brightness set to {next}%.";
                        break;
                    }

                    case VoiceIntentKind.MediaCommand:
                        if (intent.Target == "next") MediaNext_Click(null, null);
                        else if (intent.Target == "prev") MediaPrev_Click(null, null);
                        else MediaPlayPause_Click(null, null);
                        reply = $"Media: {intent.Target}.";
                        break;

                    case VoiceIntentKind.RecorderCommand:
                        reply = await ExecuteRecorderCommandAsync(intent.Target);
                        break;

                    case VoiceIntentKind.DataGuardToggle:
                    {
                        bool enable = intent.BoolValue ?? true;
                        if (_dataGuardController != null)
                        {
                            if (enable)
                            {
                                if (_dataGuardAllApps.Count == 0) await RefreshDataGuardAppsAsync();
                                bool ok = await _dataGuardController.EnableAsync(SnapshotDataGuardApps(), _dataGuardSettings.AutoAllowEssentials);
                                reply = ok ? "Data Guard ON." : "Data Guard requires approval / failed to enable.";
                            }
                            else
                            {
                                await _dataGuardController.DisableAsync();
                                reply = "Data Guard OFF.";
                            }
                            UpdateDataGuardStatusUI(_dataGuardController.CurrentStatus);
                            UpdateCollapsedState();
                        }
                        else
                        {
                            reply = "Data Guard unavailable.";
                        }
                        break;
                    }

                    case VoiceIntentKind.DataGuardAppRule:
                    {
                        bool allow = intent.BoolValue ?? true;
                        if (_dataGuardController == null)
                        {
                            reply = "Data Guard unavailable.";
                            break;
                        }
                        if (_dataGuardAllApps.Count == 0) await RefreshDataGuardAppsAsync();
                        string q = intent.Target.Trim();
                        var match = _dataGuardAllApps.FirstOrDefault(a =>
                            string.Equals(a.DisplayName, q, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(Path.GetFileNameWithoutExtension(a.ExecutablePath), q, StringComparison.OrdinalIgnoreCase))
                            ?? _dataGuardAllApps.FirstOrDefault(a =>
                                (a.DisplayName?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false) ||
                                (Path.GetFileName(a.ExecutablePath)?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false));

                        if (match == null)
                        {
                            reply = $"Could not find \"{q}\" in Guard.";
                            break;
                        }

                        var prevSaved = CloneSavedApps(_dataGuardSettings.AllowedApps);
                        var prevAllowed = SnapshotAllowedStates(_dataGuardAllApps);
                        match.IsAllowed = allow;
                        _dataGuardSettings.AllowedApps ??= new List<DataGuardSavedApp>();
                        string pathKey = DataGuardAppResolver.NormalizePathKey(match.ExecutablePath);
                        var saved = _dataGuardSettings.AllowedApps.FirstOrDefault(s =>
                            string.Equals(DataGuardAppResolver.NormalizePathKey(s.ExecutablePath), pathKey, StringComparison.Ordinal));
                        if (saved != null)
                        {
                            saved.IsAllowed = allow;
                            saved.DisplayName = match.DisplayName;
                        }
                        else if (allow)
                        {
                            _dataGuardSettings.AllowedApps.Add(new DataGuardSavedApp
                            {
                                DisplayName = match.DisplayName,
                                ExecutablePath = match.ExecutablePath,
                                IsAllowed = true,
                                IsUserAdded = match.IsUserAdded
                            });
                        }
                        SaveDataGuardSettings();
                        SyncWifiSessionAppsDataGuardState();
                        UpdateDataGuardStatusUI(_dataGuardController.CurrentStatus);
                        if (_dataGuardController.CurrentStatus.IsEnabled)
                        {
                            bool synced = await _dataGuardController.SyncAllowedAppsAsync(SnapshotDataGuardApps(), _dataGuardSettings.AutoAllowEssentials);
                            if (!synced)
                            {
                                RestoreDataGuardState(prevSaved, prevAllowed);
                                reply = $"Failed to update {match.DisplayName} in Guard.";
                                break;
                            }
                            UpdateDataGuardStatusUI(_dataGuardController.CurrentStatus);
                        }
                        reply = allow ? $"Allowed {match.DisplayName} in Guard." : $"Blocked {match.DisplayName} in Guard.";
                        break;
                    }

                    case VoiceIntentKind.AddTask:
                        await EnsureTasksStoreHydratedAsync();
                        _tasksList.Insert(0, new TaskItem
                        {
                            Title = intent.Target,
                            CreatedAt = DateTime.Now,
                            IsCompleted = false
                        });
                        SaveTasks();
                        RecalculateTargetSize();
                        reply = $"Added task: \"{intent.Target}\".";
                        break;

                    case VoiceIntentKind.TaskControl:
                        await EnsureTasksStoreHydratedAsync();
                        switch (intent.Target)
                        {
                            case "clear_completed":
                            {
                                var done = _tasksList.Where(t => t.IsCompleted).ToList();
                                foreach (var t in done) _tasksList.Remove(t);
                                SaveTasks();
                                RecalculateTargetSize();
                                reply = done.Count > 0 ? $"Cleared {done.Count} completed task(s)." : "No completed tasks.";
                                break;
                            }
                            case "complete":
                            {
                                TaskItem task = string.IsNullOrWhiteSpace(intent.Detail)
                                    ? _tasksList.FirstOrDefault(t => !t.IsCompleted)
                                    : _tasksList.FirstOrDefault(t => !t.IsCompleted && (t.Title?.Contains(intent.Detail, StringComparison.OrdinalIgnoreCase) ?? false));
                                if (task != null)
                                {
                                    task.IsCompleted = true;
                                    SaveTasks();
                                    reply = $"Completed \"{task.Title}\".";
                                }
                                else
                                {
                                    reply = "No matching task found.";
                                }
                                break;
                            }
                            case "delete":
                            {
                                TaskItem task = string.IsNullOrWhiteSpace(intent.Detail)
                                    ? _tasksList.FirstOrDefault()
                                    : _tasksList.FirstOrDefault(t => t.Title?.Contains(intent.Detail, StringComparison.OrdinalIgnoreCase) ?? false);
                                if (task != null)
                                {
                                    _tasksList.Remove(task);
                                    SaveTasks();
                                    RecalculateTargetSize();
                                    reply = $"Deleted \"{task.Title}\".";
                                }
                                else
                                {
                                    reply = "No matching task found.";
                                }
                                break;
                            }
                            case "count":
                            {
                                int open = _tasksList.Count(t => !t.IsCompleted);
                                int completed = _tasksList.Count(t => t.IsCompleted);
                                reply = $"{open} open, {completed} completed task(s).";
                                break;
                            }
                            default:
                                reply = "Tasks updated.";
                                break;
                        }
                        break;

                    case VoiceIntentKind.StartFocusTimer:
                    {
                        int mins = Math.Clamp(intent.NumericValue ?? 25, 1, 240);
                        _customFocusMinutes = mins;
                        _isBreakPhase = false;
                        _timeRemaining = mins * 60;
                        _currentPhaseTotalSeconds = _timeRemaining;
                        _pomodoroTimer?.Start();
                        _isTimerRunning = true;
                        SyncFocusCountdownVisuals();
                        UpdateCollapsedState();
                        reply = $"Started {mins}-minute focus timer.";
                        break;
                    }

                    case VoiceIntentKind.FocusTimerControl:
                        switch (intent.Target)
                        {
                            case "pause":
                                _pomodoroTimer?.Stop();
                                _isTimerRunning = false;
                                SyncFocusCountdownVisuals();
                                UpdateCollapsedState();
                                reply = "Timer paused.";
                                break;
                            case "resume":
                                if (_timeRemaining <= 0)
                                {
                                    _timeRemaining = GetActivePhaseMinutes() * 60;
                                    _currentPhaseTotalSeconds = _timeRemaining;
                                }
                                _pomodoroTimer?.Start();
                                _isTimerRunning = true;
                                SyncFocusCountdownVisuals();
                                UpdateCollapsedState();
                                reply = "Timer resumed.";
                                break;
                            case "reset":
                                ResetTimer_Click(null, null);
                                reply = "Timer reset.";
                                break;
                            case "skip":
                                CompleteCurrentPomodoroPhase(notify: false);
                                reply = _isBreakPhase ? "Switched to break." : "Switched to focus.";
                                break;
                            case "break":
                            {
                                int mins = Math.Clamp(intent.NumericValue ?? _customBreakMinutes, 1, 60);
                                _customBreakMinutes = mins;
                                _isBreakPhase = true;
                                _timeRemaining = mins * 60;
                                _currentPhaseTotalSeconds = _timeRemaining;
                                _pomodoroTimer?.Start();
                                _isTimerRunning = true;
                                SyncFocusCountdownVisuals();
                                UpdateCollapsedState();
                                reply = $"Started {mins}-minute break.";
                                break;
                            }
                            case "extend":
                            {
                                int add = Math.Clamp(intent.NumericValue ?? 5, 1, 120);
                                _timeRemaining = Math.Clamp(_timeRemaining + add * 60, 60, 240 * 60);
                                _currentPhaseTotalSeconds = Math.Max(_currentPhaseTotalSeconds, _timeRemaining);
                                SyncFocusCountdownVisuals();
                                UpdateCollapsedState();
                                reply = $"Added {add} minute(s) to timer.";
                                break;
                            }
                            default:
                                reply = "Timer updated.";
                                break;
                        }
                        break;

                    case VoiceIntentKind.ClipboardControl:
                        if (intent.Target == "clear")
                        {
                            ClearClipboard_Click(null, null);
                            reply = "Clipboard history cleared.";
                        }
                        else reply = "Done.";
                        break;

                    case VoiceIntentKind.ShelfControl:
                        if (intent.Target == "clear")
                        {
                            ClearShelf_Click(null, null);
                            reply = "Shelf cleared.";
                        }
                        else reply = "Done.";
                        break;

                    case VoiceIntentKind.SetShellStyle:
                    {
                        if (!Enum.TryParse<CollapsedShellStyle>(intent.Target, ignoreCase: true, out var targetStyle))
                        {
                            targetStyle = CollapsedShellStyle.FloatingPill;
                        }
                        SetCollapsedShellStyle(targetStyle, persist: true);
                        reply = targetStyle switch
                        {
                            CollapsedShellStyle.TopEdgeLine => "Switched to Top Line.",
                            CollapsedShellStyle.TopBezelNotch => "Switched to Bezel Notch.",
                            _ => "Switched to Floating Pill."
                        };
                        break;
                    }

                    case VoiceIntentKind.SetFocusUiMode:
                        _focusUiMode = intent.BoolValue ?? true;
                        if (FocusUiModeToggle != null) FocusUiModeToggle.IsOn = _focusUiMode;
                        ApplyFocusUiMode();
                        SaveSettings();
                        reply = _focusUiMode ? "Compact Tabs ON." : "Compact Tabs OFF.";
                        break;

                    case VoiceIntentKind.OpenIslandTab:
                        if (string.Equals(intent.Target, "WifiUsage", StringComparison.OrdinalIgnoreCase))
                        {
                            ExpandIsland("DataGuard", IslandActivationSource.KeyboardHotkey);
                            SetDataGuardSubView(showWifiUsage: true);
                            reply = "Opened Wi-Fi Usage.";
                        }
                        else
                        {
                            ExpandIsland(intent.Target, IslandActivationSource.KeyboardHotkey);
                            reply = $"Opened {intent.Target}.";
                        }
                        break;

                    case VoiceIntentKind.CheckForUpdates:
                        if (_appUpdateService != null)
                        {
                            await _appUpdateService.CheckAndDownloadAsync(manual: true);
                            reply = "Checking for IslandOS updates...";
                        }
                        else
                        {
                            reply = "Updater unavailable.";
                        }
                        break;

                    case VoiceIntentKind.LockScreen:
                        TinyAsrService.TriggerLockWorkstation();
                        reply = "Locked screen.";
                        break;

                    default:
                        reply = "Done.";
                        break;
                }
            }
            catch (Exception ex)
            {
                reply = $"Command failed: {ex.Message}";
            }

            string finalReply = string.IsNullOrEmpty(fuzzyNote) ? reply : reply + fuzzyNote;
            if (depth == 0)
            {
                SetVoiceTranscript(finalReply);
                if (!_isExpanded && intent.Kind != VoiceIntentKind.TakeScreenshot && intent.Kind != VoiceIntentKind.PickColor && intent.Kind != VoiceIntentKind.LiveTextCopy)
                {
                    ShowNotificationBanner("LOLA", rawTrimmed, finalReply, "\uE720", "Voice");
                }
            }
            return finalReply;
        }
    }
}
