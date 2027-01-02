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
        private void SwitchTabsOnHoverToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_isUiInitialized || _isLoadingSettings) return;
            _switchTabsOnHover = SwitchTabsOnHoverToggle.IsOn;
            SaveSettings();
        }

        private void ExpandOnClickToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_isUiInitialized || _isLoadingSettings) return;
            _expandOnClick = ExpandOnClickToggle.IsOn;
            if (_expandOnClick)
            {
                CancelPendingHoverExpand(recalculateSize: !_isExpanded);
            }
            else
            {
                ExitIdlePeek();
            }
            SaveSettings();
        }

        private void AlwaysShowInAltTabToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_isUiInitialized || _isLoadingSettings) return;
            _alwaysShowInAltTab = AlwaysShowInAltTabToggle.IsOn;
            UpdateWindowSwitcherVisibility(_isExpanded);
            SaveSettings();
        }

        private void AutoNotificationToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_isUiInitialized || _isLoadingSettings) return;
            _autoNotificationExpand = AutoNotificationToggle.IsOn;
            SaveSettings();
        }

        private void MuteStatusAnnouncementsToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_isUiInitialized || _isLoadingSettings) return;
            _muteStatusAnnouncements = MuteStatusAnnouncementsToggle.IsOn;
            if (_accessibilityAnnouncer != null)
            {
                _accessibilityAnnouncer.MuteNonCriticalAnnouncements = _muteStatusAnnouncements;
            }
            SaveSettings();
        }

        private void InternalAlertsToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_isUiInitialized || _isLoadingSettings) return;
            _internalAlertsEnabled = InternalAlertsToggle.IsOn;
            SyncBackgroundTrayMonitoring();
            SaveSettings();
        }

        private void LockPositionToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_isUiInitialized || _isLoadingSettings) return;
            _isPositionLocked = LockPositionToggle.IsOn;
            UpdatePositionLockUI();
            SaveSettings();
        }

        private void QuickLockPosition_Click(object sender, RoutedEventArgs e)
        {
            _isPositionLocked = true;
            _isLoadingSettings = true;
            if (LockPositionToggle != null) LockPositionToggle.IsOn = true;
            _isLoadingSettings = false;
            UpdatePositionLockUI();
            SaveSettings();
        }

        private void ResetPosition_Click(object sender, RoutedEventArgs e)
        {
            _customOffsetX = 0;
            _customOffsetY = 8;
            PlaceCanvasWindow();
            SaveSettings();
        }

        private void RamAlertToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_isUiInitialized || _isLoadingSettings) return;
            _ramAlertEnabled = RamAlertToggle.IsOn;
            UpdateRamSnoozeUi();
            SaveSettings();
            UpdateCollapsedState();
            SyncActiveTimers();
        }

        private void RamThreshold_Click(object sender, RoutedEventArgs e)
        {
            if (sender is RadioButton b && b.Tag is string s && int.TryParse(s, out int val))
            {
                _ramAlertThreshold = Math.Clamp(val, 50, 95);
                UpdateRamThresholdButtonsUI();
                _isRamHigh = _latestRamPercent >= _ramAlertThreshold;
                _isRamCritical = _latestRamPercent >= RamAlertHysteresisPolicy.CriticalThresholdPercent;
                UpdateRamSnoozeUi();
                SaveSettings();
                UpdateCollapsedState();
            }
        }

        private void UpdateRamThresholdButtonsUI()
        {
            RadioButton[] btns = { RamThresh75Btn, RamThresh80Btn, RamThresh85Btn, RamThresh90Btn };
            foreach (var btn in btns)
            {
                if (btn == null) continue;
                bool active = btn.Tag is string s && int.TryParse(s, out int v) && v == _ramAlertThreshold;
                btn.IsChecked = active;
            }
        }

        private void SystemHudsToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_isUiInitialized || _isLoadingSettings) return;
            _showSystemHuds = SystemHudsToggle.IsOn;
            SaveSettings();
            SyncActiveTimers();
        }

        private void IdleMetricsToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_isUiInitialized || _isLoadingSettings) return;
            _showIdleMetrics = IdleMetricsToggle.IsOn;
            if (!_showIdleMetrics)
            {
                ExitIdlePeek();
            }
            SaveSettings();
            SyncActiveTimers();
        }

        private void WatchDownloadsToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_isUiInitialized || _isLoadingSettings || WatchDownloadsToggle == null) return;
            _watchDownloadsFolder = WatchDownloadsToggle.IsOn;
            if (_downloadsWatcherService != null)
            {
                _downloadsWatcherService.SetEnabled(_watchDownloadsFolder);
            }
            if (!_watchDownloadsFolder)
            {
                _unifiedDownloadFeed?.ClearBrowserDownloads();
            }
            SaveSettings();
        }

        private void AutoUpdateToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_isUiInitialized || _isLoadingSettings) return;
            _autoUpdateEnabled = AutoUpdateToggle.IsOn;
            if (_appUpdateService != null)
            {
                _appUpdateService.AutoUpdateEnabled = _autoUpdateEnabled;
            }
            SaveSettings();
        }

        private void GlobalHotkeysToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_isUiInitialized || _isLoadingSettings || GlobalHotkeysToggle == null) return;
            EndHotkeyCapture(demoteFocus: true);
            _hotkeyStatusBannerMessage = null;
            _hotkeyManager.SetMasterEnabled(GlobalHotkeysToggle.IsOn);
            SaveSettings();
            RefreshHotkeySettingsUi();
            RefreshHotkeyLabelsAndTooltips();
        }

        private void ResetHotkeys_Click(object sender, RoutedEventArgs e)
        {
            if (!_isUiInitialized) return;
            EndHotkeyCapture(demoteFocus: true);
            _hotkeyStatusBannerMessage = null;
            _hotkeyManager.ResetToDefaults();
            SaveSettings();
            RefreshHotkeySettingsUi();
            RefreshHotkeyLabelsAndTooltips();
        }

        private void EnsureHotkeySettingsRowsBuilt()
        {
            if (HotkeyRowsPanel == null || _hotkeyRowControls.Count > 0)
            {
                return;
            }

            foreach (var meta in GlobalHotkeyManager.AllActionMetadata)
            {
                var action = meta.Action;

                var rowBorder = new Border
                {
                    Background = GetCachedBrush(0xFF, 0x1A, 0x1C, 0x22),
                    BorderBrush = GetCachedBrush(0, 0, 0, 0),
                    BorderThickness = new Thickness(0),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(10, 7, 10, 7)
                };

                var rowGrid = new Grid { ColumnSpacing = 8 };
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var labelStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
                var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                var nameText = new TextBlock
                {
                    Text = meta.DisplayName,
                    Foreground = GetCachedBrush(255, 244, 244, 246),
                    FontSize = 12,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center
                };
                titleRow.Children.Add(nameText);

                if (meta.Scope == HotkeyScope.RecordingSession)
                {
                    var scopePill = new Border
                    {
                        Background = GetCachedBrush(0x22, 0x38, 0xBD, 0xF8),
                        BorderBrush = GetCachedBrush(0, 0, 0, 0),
                        BorderThickness = new Thickness(0),
                        CornerRadius = new CornerRadius(4),
                        Padding = new Thickness(5, 1, 5, 1),
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    scopePill.Child = new TextBlock
                    {
                        Text = "Recording",
                        Foreground = GetCachedBrush(255, 125, 211, 252),
                        FontSize = 9.5,
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
                    };
                    titleRow.Children.Add(scopePill);
                }

                labelStack.Children.Add(titleRow);

                var conflictBadgeText = new TextBlock
                {
                    Text = string.Empty,
                    Foreground = GetCachedBrush(255, 252, 165, 165),
                    FontSize = 10.5,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
                };
                var conflictBadge = new Border
                {
                    Visibility = Visibility.Collapsed,
                    Background = GetCachedBrush(0x26, 0xEF, 0x44, 0x44),
                    BorderBrush = GetCachedBrush(0, 0, 0, 0),
                    BorderThickness = new Thickness(0),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(6, 1, 6, 1),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Child = conflictBadgeText
                };
                labelStack.Children.Add(conflictBadge);
                Grid.SetColumn(labelStack, 0);
                rowGrid.Children.Add(labelStack);

                var captureButton = new Button
                {
                    Content = _hotkeyManager.GetConfiguredShortcutDisplay(action),
                    Background = GetCachedBrush(0xFF, 0x22, 0x25, 0x2D),
                    BorderBrush = GetCachedBrush(0, 0, 0, 0),
                    BorderThickness = new Thickness(0),
                    Foreground = GetCachedBrush(255, 244, 244, 246),
                    CornerRadius = new CornerRadius(6),
                    Height = 28,
                    MinWidth = 108,
                    Padding = new Thickness(8, 0, 8, 0),
                    FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Center
                };
                AutomationProperties.SetName(captureButton, $"Remap {meta.DisplayName} shortcut");
                AutomationProperties.SetHelpText(captureButton, "Click and press a modifier plus key combination, or press Escape to cancel");
                captureButton.Click += (_, _) => BeginHotkeyCapture(action, captureButton);
                captureButton.PreviewKeyDown += (s, args) => HotkeyCaptureButton_PreviewKeyDown(action, captureButton, args);
                captureButton.LostFocus += (_, _) =>
                {
                    if (_capturingHotkeyAction != action)
                    {
                        return;
                    }

                    if (_hotkeyCaptureHook.IsActive)
                    {
                        var focused = captureButton.XamlRoot != null
                            ? FocusManager.GetFocusedElement(captureButton.XamlRoot)
                            : null;
                        if (focused == null || ReferenceEquals(focused, captureButton))
                        {
                            // Ignore transient shell focus changes while the low-level capture hook is active.
                            return;
                        }

                        EndHotkeyCapture(demoteFocus: false);
                        return;
                    }

                    EndHotkeyCapture(demoteFocus: true);
                };
                Grid.SetColumn(captureButton, 1);
                rowGrid.Children.Add(captureButton);

                var enabledToggle = new ToggleSwitch
                {
                    OnContent = "",
                    OffContent = "",
                    MinWidth = 0,
                    VerticalAlignment = VerticalAlignment.Center,
                    IsOn = _hotkeyManager.GetBinding(action).Enabled
                };
                AutomationProperties.SetName(enabledToggle, $"Enable {meta.DisplayName} shortcut");
                enabledToggle.Toggled += (_, _) =>
                {
                    if (!_isUiInitialized || _isLoadingSettings) return;
                    if (_capturingHotkeyAction == action)
                    {
                        EndHotkeyCapture(demoteFocus: true);
                    }
                    _hotkeyStatusBannerMessage = null;
                    _hotkeyManager.SetActionEnabled(action, enabledToggle.IsOn);
                    SaveSettings();
                    RefreshHotkeySettingsUi();
                    RefreshHotkeyLabelsAndTooltips();
                };
                Grid.SetColumn(enabledToggle, 2);
                rowGrid.Children.Add(enabledToggle);

                rowBorder.Child = rowGrid;
                HotkeyRowsPanel.Children.Add(rowBorder);

                _hotkeyRowControls[action] = new HotkeyRowControls
                {
                    EnabledToggle = enabledToggle,
                    CaptureButton = captureButton,
                    ConflictBadge = conflictBadge,
                    ConflictBadgeText = conflictBadgeText
                };
            }
        }

        private void BeginHotkeyCapture(HotkeyAction action, Button captureButton)
        {
            if (!_isUiInitialized || captureButton == null) return;

            if (_capturingHotkeyAction == action)
            {
                EndHotkeyCapture(demoteFocus: true);
                return;
            }

            if (_capturingHotkeyAction != null)
            {
                EndHotkeyCapture(demoteFocus: false);
            }

            try
            {
                _capturingHotkeyAction = action;
                _hotkeyStatusBannerMessage = null;
                _hotkeyManager.SuspendForCapture();
                _hotkeyCaptureHook.Start();
                RefreshHotkeySettingsUi();
                PromoteInputFocusForTextInput(captureButton);
            }
            catch
            {
                EndHotkeyCapture(demoteFocus: false);
                throw;
            }
        }

        private void EndHotkeyCapture(bool demoteFocus)
        {
            bool wasCapturing = _capturingHotkeyAction != null;
            try
            {
                _capturingHotkeyAction = null;
                _hotkeyCaptureHook?.Stop();
            }
            finally
            {
                _hotkeyCaptureHook?.Stop();
            }

            if (!wasCapturing)
            {
                return;
            }

            _hotkeyManager.ResumeAfterCapture();
            RefreshHotkeySettingsUi();
            RefreshHotkeyLabelsAndTooltips();

            if (demoteFocus && _focusCoordinator.IsInputFocusPromoted && _hwnd != IntPtr.Zero)
            {
                bool stillForeground = _focusCoordinator.IsIslandForeground(_hwnd);
                _focusCoordinator.DemoteInputFocus(_hwnd, restorePreviousFocus: stillForeground);
                UpdateWindowSwitcherVisibility(_isExpanded);
            }
        }

        private void OnHotkeyCaptureHookEvent(CapturedHotkeyEvent captured)
        {
            var queue = DispatcherQueue;
            if (queue == null)
            {
                return;
            }

            queue.TryEnqueue(() =>
            {
                var activeAction = _capturingHotkeyAction;
                if (activeAction == null)
                {
                    return;
                }

                ProcessCapturedHotkey(activeAction.Value, captured.Modifiers, captured.VirtualKey, captured.IsEscape);
            });
        }

        private void ProcessCapturedHotkey(HotkeyAction action, uint modifiers, uint virtualKey, bool isEscape)
        {
            if (_capturingHotkeyAction != action)
            {
                return;
            }

            if (isEscape)
            {
                _hotkeyStatusBannerMessage = null;
                EndHotkeyCapture(demoteFocus: true);
                return;
            }

            if (GlobalHotkeyManager.IsModifierOnlyVirtualKey(virtualKey))
            {
                return;
            }

            var result = _hotkeyManager.TryUpdateBinding(action, modifiers, virtualKey);
            if (result.Success)
            {
                _hotkeyStatusBannerMessage = null;
                SaveSettings();
                EndHotkeyCapture(demoteFocus: true);
            }
            else
            {
                _hotkeyStatusBannerMessage = result.ValidationError;
                RefreshHotkeySettingsUi();
            }
        }

        private static uint GetCurrentHotkeyModifiers()
        {
            uint modifiers = HotkeyModifiers.None;

            if (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
            {
                modifiers |= HotkeyModifiers.Control;
            }
            if (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
            {
                modifiers |= HotkeyModifiers.Shift;
            }
            if (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
            {
                modifiers |= HotkeyModifiers.Alt;
            }
            if (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.LeftWindows).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down) ||
                InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.RightWindows).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
            {
                modifiers |= HotkeyModifiers.Win;
            }

            return modifiers;
        }

        private void HotkeyCaptureButton_PreviewKeyDown(HotkeyAction action, Button captureButton, KeyRoutedEventArgs e)
        {
            if (_capturingHotkeyAction != action)
            {
                return;
            }

            e.Handled = true;

            if (_hotkeyCaptureHook.IsActive)
            {
                return;
            }

            if (e.Key == VirtualKey.Escape)
            {
                ProcessCapturedHotkey(action, HotkeyModifiers.None, 0x1B, isEscape: true);
                return;
            }

            uint vk = (uint)e.Key;
            if (GlobalHotkeyManager.IsModifierOnlyVirtualKey(vk))
            {
                return;
            }

            uint modifiers = GetCurrentHotkeyModifiers();
            ProcessCapturedHotkey(action, modifiers, vk, isEscape: false);
        }

        private void RefreshHotkeySettingsUi()
        {
            bool prevLoading = _isLoadingSettings;
            _isLoadingSettings = true;
            try
            {
                if (GlobalHotkeysToggle != null)
                {
                    GlobalHotkeysToggle.IsOn = _hotkeyManager.MasterEnabled;
                }

                if (HotkeyRowsPanel != null)
                {
                    EnsureHotkeySettingsRowsBuilt();
                }

                bool masterEnabled = _hotkeyManager.MasterEnabled;
                foreach (var kvp in _hotkeyRowControls)
                {
                    var action = kvp.Key;
                    var controls = kvp.Value;
                    var binding = _hotkeyManager.GetBinding(action);
                    bool isCapturing = _capturingHotkeyAction == action;

                    if (controls.EnabledToggle != null)
                    {
                        controls.EnabledToggle.IsOn = binding.Enabled;
                        controls.EnabledToggle.IsEnabled = masterEnabled;
                    }

                    if (controls.CaptureButton != null)
                    {
                        controls.CaptureButton.IsEnabled = masterEnabled;
                        controls.CaptureButton.Content = isCapturing
                            ? "Press keys..."
                            : binding.FormatDisplayString();
                        controls.CaptureButton.BorderBrush = GetCachedBrush(0, 0, 0, 0);
                        controls.CaptureButton.Opacity = masterEnabled && binding.Enabled ? 1.0 : 0.6;
                    }

                    if (controls.ConflictBadge != null && controls.ConflictBadgeText != null)
                    {
                        if (_hotkeyManager.TryGetConflict(action, out var conflict))
                        {
                            controls.ConflictBadgeText.Text = conflict.BadgeText;
                            controls.ConflictBadge.Visibility = Visibility.Visible;
                            ToolTipService.SetToolTip(controls.ConflictBadge, conflict.Message);
                        }
                        else
                        {
                            controls.ConflictBadgeText.Text = string.Empty;
                            controls.ConflictBadge.Visibility = Visibility.Collapsed;
                            ToolTipService.SetToolTip(controls.ConflictBadge, null);
                        }
                    }
                }

                if (HotkeyStatusBanner != null && HotkeyStatusText != null)
                {
                    string bannerMessage = _hotkeyStatusBannerMessage;
                    if (string.IsNullOrWhiteSpace(bannerMessage) && _hotkeyManager.Conflicts.Count > 0)
                    {
                        bannerMessage = _hotkeyManager.Conflicts.Values.First().Message;
                    }

                    if (!string.IsNullOrWhiteSpace(bannerMessage))
                    {
                        HotkeyStatusText.Text = bannerMessage;
                        HotkeyStatusBanner.Visibility = Visibility.Visible;
                    }
                    else
                    {
                        HotkeyStatusText.Text = string.Empty;
                        HotkeyStatusBanner.Visibility = Visibility.Collapsed;
                    }
                }
            }
            finally
            {
                _isLoadingSettings = prevLoading;
            }
        }

        private void RefreshHotkeyLabelsAndTooltips()
        {
            string dictateShortcut = _hotkeyManager.GetActiveShortcutDisplay(HotkeyAction.VoiceDictate);
            string assistantShortcut = _hotkeyManager.GetActiveShortcutDisplay(HotkeyAction.VoiceAssistant);
            string recordShortcut = _hotkeyManager.GetActiveShortcutDisplay(HotkeyAction.RecordStartStop);
            string pinShortcut = _hotkeyManager.GetActiveShortcutDisplay(HotkeyAction.PinActiveWindow);
            string awakeShortcut = _hotkeyManager.GetActiveShortcutDisplay(HotkeyAction.ToggleKeepAwake);
            string pickColorShortcut = _hotkeyManager.GetActiveShortcutDisplay(HotkeyAction.PickColor);
            string liveTextShortcut = _hotkeyManager.GetActiveShortcutDisplay(HotkeyAction.LiveTextCopy);
            string quickCommandShortcut = _hotkeyManager.GetActiveShortcutDisplay(HotkeyAction.QuickCommand);

            if (VoiceAssistantCommandBox != null)
            {
                VoiceAssistantCommandBox.PlaceholderText = string.IsNullOrWhiteSpace(quickCommandShortcut)
                    ? "Calculate, convert, or run a command..."
                    : $"Calculate, convert, or run a command... ({quickCommandShortcut})";
                ToolTipService.SetToolTip(
                    VoiceAssistantCommandBox,
                    string.IsNullOrWhiteSpace(quickCommandShortcut)
                        ? "Calculate math, convert units or timezones, or run IslandOS commands"
                        : $"Command & calculator bar ({quickCommandShortcut})");
            }

            if (ClipboardLiveTextBtn != null)
            {
                string liveTextTip = string.IsNullOrWhiteSpace(liveTextShortcut)
                    ? "Copy text from screen (Live Text)"
                    : $"Copy text from screen ({liveTextShortcut})";
                ToolTipService.SetToolTip(ClipboardLiveTextBtn, liveTextTip);
            }

            if (ClipboardColorPickerBtn != null)
            {
                string pickTip = string.IsNullOrWhiteSpace(pickColorShortcut)
                    ? "Pick screen color"
                    : $"Pick screen color ({pickColorShortcut})";
                ToolTipService.SetToolTip(ClipboardColorPickerBtn, pickTip);
            }

            if (SysPinWindowBtn != null)
            {
                string pinTip = string.IsNullOrWhiteSpace(pinShortcut)
                    ? "Pin or unpin the previous active window on top"
                    : $"Pin or unpin the previous active window on top ({pinShortcut})";
                ToolTipService.SetToolTip(SysPinWindowBtn, pinTip);
            }

            if (SysKeepAwakeBtn != null)
            {
                string awakeTip = string.IsNullOrWhiteSpace(awakeShortcut)
                    ? "Prevent display and system sleep"
                    : $"Prevent display and system sleep ({awakeShortcut})";
                ToolTipService.SetToolTip(SysKeepAwakeBtn, awakeTip);
            }

            if (VoiceTriggerHotkeyOnlyItem != null)
            {
                VoiceTriggerHotkeyOnlyItem.Content = AccessibleStateFormatter.GetVoiceTriggerHotkeyOnlyLabel(dictateShortcut);
            }

            if (VoiceDictateBtn != null)
            {
                ToolTipService.SetToolTip(VoiceDictateBtn, string.IsNullOrWhiteSpace(dictateShortcut) ? null : dictateShortcut);
            }

            if (VoiceAskAssistantBtn != null)
            {
                ToolTipService.SetToolTip(VoiceAskAssistantBtn, string.IsNullOrWhiteSpace(assistantShortcut) ? null : assistantShortcut);
            }

            if (RecordStartBtn != null)
            {
                ToolTipService.SetToolTip(RecordStartBtn, AccessibleStateFormatter.GetRecordStartTooltip(recordShortcut));
            }

            if (RecPillStopBtn != null)
            {
                ToolTipService.SetToolTip(RecPillStopBtn, AccessibleStateFormatter.GetRecordStopTooltip(recordShortcut));
            }

            SyncRecorderToggleVisuals();
        }

        private async Task LoadSettingsAsync()
        {
            PersistedSettings doc = null;
            try
            {
                if (!StartupSettingsCache.TryConsumeCached(_settingsDataPath, out doc))
                {
                    doc = await _jsonStore.ReadAsync(_settingsDataPath, IslandOSJsonContext.Default.PersistedSettings);
                }
            }
            catch { }

            DispatcherQueue.TryEnqueue(() =>
            {
                if (_settingsModifiedByUser)
                {
                    if (!_hotkeySettingsLoaded)
                    {
                        _hotkeySettingsLoaded = true;
                        _hotkeyManager.ApplySettings(_hotkeyManager.GetSettingsSnapshot());
                        RefreshHotkeySettingsUi();
                        RefreshHotkeyLabelsAndTooltips();
                    }
                    return;
                }

                string prevTargetMonitorId = _targetMonitorId;
                double prevCustomOffsetX = _customOffsetX;
                double prevCustomOffsetY = _customOffsetY;
                CollapsedShellStyle prevCollapsedShellStyle = _collapsedShellStyle;
                bool prevAlwaysShowInAltTab = _alwaysShowInAltTab;
                bool prevShowIdleMetrics = _showIdleMetrics;
                bool prevFocusUiMode = _focusUiMode;

                _isLoadingSettings = true;
                try
                {
                    if (doc != null)
                    {
                        _expandOnClick = doc.ExpandOnClick;
                        _switchTabsOnHover = doc.SwitchTabsOnHover;
                        _alwaysShowInAltTab = doc.AlwaysShowInAltTab;
                        _autoNotificationExpand = doc.AutoNotification;
                        _muteStatusAnnouncements = doc.MuteStatusAnnouncements;
                        _internalAlertsEnabled = doc.InternalAlertsEnabled;
                        _mutedBackgroundTrayApps.Clear();
                        if (doc.MutedBackgroundTrayApps != null)
                        {
                            foreach (string mutedExe in doc.MutedBackgroundTrayApps)
                            {
                                string normalizedExe = BackgroundTrayTransitionMonitor.NormalizeExecutableKey(mutedExe);
                                if (!string.IsNullOrEmpty(normalizedExe))
                                {
                                    _mutedBackgroundTrayApps.Add(normalizedExe);
                                }
                            }
                        }
                        _backgroundTrayMonitor?.SetMutedApps(_mutedBackgroundTrayApps);
                        _isPositionLocked = doc.IsPositionLocked;
                        _customOffsetX = doc.CustomOffsetX;
                        _customOffsetY = Math.Max(0, doc.CustomOffsetY);
                        _targetMonitorId = doc.TargetMonitorId ?? string.Empty;
                        _ramAlertEnabled = doc.RamAlertEnabled;
                        _ramAlertThreshold = Math.Clamp(doc.RamAlertThreshold, 50, 95);
                        _showSystemHuds = doc.ShowSystemHuds;
                        _showIdleMetrics = doc.ShowIdleMetrics;
                        _autoUpdateEnabled = doc.AutoUpdateEnabled;
                        _watchDownloadsFolder = doc.WatchDownloadsFolder;
                        _focusUiMode = doc.FocusUiMode;
                        if (Enum.TryParse<CollapsedShellStyle>(doc.CollapsedShellStyle, ignoreCase: true, out var parsedShell))
                        {
                            _collapsedShellStyle = parsedShell;
                        }
                        if (Enum.TryParse<VoiceTriggerMode>(doc.VoiceTriggerMode, ignoreCase: true, out var parsedVoiceMode))
                        {
                            _voiceTriggerMode = parsedVoiceMode;
                        }
                        _voiceNoiseCancellationEnabled = doc.VoiceNoiseCancellationEnabled;
                        _selectedMicDeviceId = doc.SelectedMicDeviceId ?? string.Empty;
                        _autocorrectEnabled = doc.AutocorrectEnabled;
                        _autocorrectShowSuggestions = doc.AutocorrectShowSuggestions;
                        _autocorrectAutoCapitalize = doc.AutocorrectAutoCapitalize;
                        _autocorrectDoubleSpacePeriod = doc.AutocorrectDoubleSpacePeriod;
                        _autocorrectSkipCodeApps = doc.AutocorrectSkipCodeApps;
                        _autocorrectIgnoredWords = doc.AutocorrectIgnoredWords != null
                            ? doc.AutocorrectIgnoredWords.Where(static w => !string.IsNullOrWhiteSpace(w)).Distinct(StringComparer.OrdinalIgnoreCase).Take(AndroidAutocorrectEngine.MaxLearnedWords).ToList()
                            : new List<string>();
                        _autocorrectLearnedPairs = doc.AutocorrectLearnedPairs != null
                            ? new Dictionary<string, string>(
                                doc.AutocorrectLearnedPairs.Where(static kv => !string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value)).Take(AndroidAutocorrectEngine.MaxLearnedPairs),
                                StringComparer.OrdinalIgnoreCase)
                            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        if (!string.IsNullOrWhiteSpace(doc.PreferredMusicApp))
                        {
                            _preferredMusicApp = doc.PreferredMusicApp;
                        }

                        if (doc.CustomFocusMinutes >= 1 && doc.CustomFocusMinutes <= 240)
                        {
                            _customFocusMinutes = doc.CustomFocusMinutes;
                        }
                        if (doc.CustomBreakMinutes >= 1 && doc.CustomBreakMinutes <= 60)
                        {
                            _customBreakMinutes = doc.CustomBreakMinutes;
                        }
                    }

                    NativeInterop.SetPreferredMicDevice(_selectedMicDeviceId);
                    if (ExpandOnClickToggle != null) ExpandOnClickToggle.IsOn = _expandOnClick;
                    if (SwitchTabsOnHoverToggle != null) SwitchTabsOnHoverToggle.IsOn = _switchTabsOnHover;
                    if (AlwaysShowInAltTabToggle != null) AlwaysShowInAltTabToggle.IsOn = _alwaysShowInAltTab;
                    if (AutoNotificationToggle != null) AutoNotificationToggle.IsOn = _autoNotificationExpand;
                    if (MuteStatusAnnouncementsToggle != null) MuteStatusAnnouncementsToggle.IsOn = _muteStatusAnnouncements;
                    if (_accessibilityAnnouncer != null) _accessibilityAnnouncer.MuteNonCriticalAnnouncements = _muteStatusAnnouncements;
                    if (InternalAlertsToggle != null) InternalAlertsToggle.IsOn = _internalAlertsEnabled;
                    if (LockPositionToggle != null) LockPositionToggle.IsOn = _isPositionLocked;
                    if (RamAlertToggle != null) RamAlertToggle.IsOn = _ramAlertEnabled;
                    UpdateRamSnoozeUi();
                    if (SystemHudsToggle != null) SystemHudsToggle.IsOn = _showSystemHuds;
                    if (IdleMetricsToggle != null) IdleMetricsToggle.IsOn = _showIdleMetrics;
                    if (FocusUiModeToggle != null) FocusUiModeToggle.IsOn = _focusUiMode;
                    if (VoiceTriggerModeCombo != null) VoiceTriggerModeCombo.SelectedIndex = (int)_voiceTriggerMode;
                    if (_tinyAsrService != null) _tinyAsrService.NoiseCancellationEnabled = _voiceNoiseCancellationEnabled;
                    SyncVoiceNoiseCancelUi();
                    SyncAutocorrectSettingsToEngine();
                    SyncAutocorrectUi();
                    if (WatchDownloadsToggle != null) WatchDownloadsToggle.IsOn = _watchDownloadsFolder;
                    if (_downloadsWatcherService != null)
                    {
                        _downloadsWatcherService.SetEnabled(_watchDownloadsFolder);
                        if (!_watchDownloadsFolder)
                        {
                            _unifiedDownloadFeed?.ClearBrowserDownloads();
                        }
                    }
                    if (AutoUpdateToggle != null) AutoUpdateToggle.IsOn = _autoUpdateEnabled;
                    if (_appUpdateService != null) _appUpdateService.AutoUpdateEnabled = _autoUpdateEnabled;
                    if (PreferredMusicAppText != null) PreferredMusicAppText.Text = _preferredMusicApp;
                }
                finally
                {
                    _isLoadingSettings = false;
                }

                UpdatePositionLockUI();
                UpdateRamThresholdButtonsUI();
                ApplyShellStyleButtonsUI();
                ApplyFocusUiMode();
                SyncVoiceAndTopLineTimers();
                SyncBackgroundTrayMonitoring();

                _hotkeySettingsLoaded = true;
                _hotkeyManager.ApplySettings(doc?.Hotkeys);
                RefreshHotkeySettingsUi();
                RefreshHotkeyLabelsAndTooltips();

                if (!_isTimerRunning)
                {
                    int activeMins = _isBreakPhase ? _customBreakMinutes : _customFocusMinutes;
                    _timeRemaining = activeMins * 60;
                    _currentPhaseTotalSeconds = _timeRemaining;
                }
                SyncFocusCountdownVisuals(announce: false);

                if (_startupConfigurationComplete)
                {
                    bool monitorChanged = !string.Equals(prevTargetMonitorId, _targetMonitorId, StringComparison.OrdinalIgnoreCase);
                    bool offsetChanged = prevCustomOffsetX != _customOffsetX || prevCustomOffsetY != _customOffsetY;
                    bool shellStyleChanged = prevCollapsedShellStyle != _collapsedShellStyle;
                    bool altTabChanged = prevAlwaysShowInAltTab != _alwaysShowInAltTab;
                    bool idleMetricsChanged = prevShowIdleMetrics != _showIdleMetrics;
                    bool focusUiModeChanged = prevFocusUiMode != _focusUiMode;

                    if (monitorChanged)
                    {
                        RefreshActiveMonitorBounds(updateMonitorSelector: true);
                    }
                    if (altTabChanged)
                    {
                        UpdateWindowSwitcherVisibility(_isExpanded);
                    }
                    if (monitorChanged || offsetChanged || shellStyleChanged)
                    {
                        PlaceCanvasWindow();
                    }
                    if (shellStyleChanged || idleMetricsChanged || focusUiModeChanged)
                    {
                        UpdateCollapsedState();
                    }
                }
            });
        }

        private void SaveSettings()
        {
            try
            {
                _settingsModifiedByUser = true;
                var doc = new PersistedSettings
                {
                    ExpandOnClick = _expandOnClick,
                    SwitchTabsOnHover = _switchTabsOnHover,
                    AlwaysShowInAltTab = _alwaysShowInAltTab,
                    AutoNotification = _autoNotificationExpand,
                    MuteStatusAnnouncements = _muteStatusAnnouncements,
                    InternalAlertsEnabled = _internalAlertsEnabled,
                    CustomFocusMinutes = _customFocusMinutes,
                    CustomBreakMinutes = _customBreakMinutes,
                    IsPositionLocked = _isPositionLocked,
                    CustomOffsetX = _customOffsetX,
                    CustomOffsetY = _customOffsetY,
                    TargetMonitorId = _targetMonitorId,
                    RamAlertEnabled = _ramAlertEnabled,
                    RamAlertThreshold = _ramAlertThreshold,
                    ShowSystemHuds = _showSystemHuds,
                    ShowIdleMetrics = _showIdleMetrics,
                    AutoUpdateEnabled = _autoUpdateEnabled,
                    WatchDownloadsFolder = _watchDownloadsFolder,
                    CollapsedShellStyle = _collapsedShellStyle.ToString(),
                    FocusUiMode = _focusUiMode,
                    VoiceTriggerMode = _voiceTriggerMode.ToString(),
                    VoiceNoiseCancellationEnabled = _voiceNoiseCancellationEnabled,
                    SelectedMicDeviceId = _selectedMicDeviceId ?? string.Empty,
                    AutocorrectEnabled = _autocorrectEnabled,
                    AutocorrectShowSuggestions = _autocorrectShowSuggestions,
                    AutocorrectAutoCapitalize = _autocorrectAutoCapitalize,
                    AutocorrectDoubleSpacePeriod = _autocorrectDoubleSpacePeriod,
                    AutocorrectSkipCodeApps = _autocorrectSkipCodeApps,
                    AutocorrectIgnoredWords = (_autocorrectEngine != null
                        ? _autocorrectEngine.GetPersonalIgnoredWords().ToList()
                        : _autocorrectIgnoredWords) ?? new List<string>(),
                    AutocorrectLearnedPairs = (_autocorrectEngine != null
                        ? new Dictionary<string, string>(_autocorrectEngine.GetLearnedPairs(), StringComparer.OrdinalIgnoreCase)
                        : _autocorrectLearnedPairs) ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                    PreferredMusicApp = _preferredMusicApp,
                    Hotkeys = _hotkeyManager.GetSettingsSnapshot(),
                    MutedBackgroundTrayApps = _mutedBackgroundTrayApps.OrderBy(static x => x, StringComparer.OrdinalIgnoreCase).ToList()
                };
                _jsonStore.ScheduleSave(_settingsDataPath, doc, IslandOSJsonContext.Default.PersistedSettings);
            }
            catch { }
        }

    }
}
