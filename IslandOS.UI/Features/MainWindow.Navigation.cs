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
        // 4. COLORFUL TOP NAVIGATION TABS, KEYBOARD NAV & HOVER-INTENT SWITCH
        // ====================================================================
        private void TopNav_GotFocus(object sender, RoutedEventArgs e)
        {
            if (e.OriginalSource is Control ctrl &&
                (ctrl.FocusState == FocusState.Keyboard || ctrl.FocusState == FocusState.Programmatic))
            {
                _isKeyboardNavigatingTopNav = true;
                CancelPendingHoverTabSwitch();
                CancelPendingMoreTabsHoverOpen();
            }
        }

        private void TopNav_LostFocus(object sender, RoutedEventArgs e)
        {
            var focused = RootLayout?.XamlRoot != null
                ? FocusManager.GetFocusedElement(RootLayout.XamlRoot) as DependencyObject
                : null;
            if (!IsDescendantOf(focused, TopNav))
            {
                _isKeyboardNavigatingTopNav = false;
            }
        }

        private void TopNavItem_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key != VirtualKey.Left && e.Key != VirtualKey.Right &&
                e.Key != VirtualKey.Home && e.Key != VirtualKey.End)
            {
                return;
            }

            var navItems = new List<Control>
            {
                SpotifyTab, SystemTab, DataGuardTab, RecordTab, VoiceTab, CalendarTab, TasksTab, ClipboardTab, ShelfTab, PomodoroTab
            }.Where(c => c != null && c.Visibility == Visibility.Visible).ToList();
            if (MoreTabsButton != null && MoreTabsButton.Visibility == Visibility.Visible)
            {
                navItems.Add(MoreTabsButton);
            }
            if (DragUnlockBadge != null && DragUnlockBadge.Visibility == Visibility.Visible)
            {
                navItems.Add(DragUnlockBadge);
            }
            if (TopCommandToggleBtn != null && TopCommandToggleBtn.Visibility == Visibility.Visible)
            {
                navItems.Add(TopCommandToggleBtn);
            }
            navItems.Add(SettingsButton);
            navItems.Add(CloseButton);

            int currentIndex = navItems.IndexOf(sender as Control);
            if (currentIndex < 0 || navItems.Count == 0) return;

            int nextIndex = e.Key switch
            {
                VirtualKey.Right => (currentIndex + 1) % navItems.Count,
                VirtualKey.Left => (currentIndex - 1 + navItems.Count) % navItems.Count,
                VirtualKey.Home => 0,
                VirtualKey.End => navItems.Count - 1,
                _ => currentIndex
            };

            _isKeyboardNavigatingTopNav = true;
            CancelPendingHoverTabSwitch();
            CancelPendingMoreTabsHoverOpen();
            navItems[nextIndex].Focus(FocusState.Keyboard);
            e.Handled = true;
        }

        private void ScheduleHoverTabSwitch(string tag)
        {
            if (_focusCoordinator.ShouldIgnoreHoverTabSwitch(_switchTabsOnHover, _isExpanded, _isKeyboardNavigatingTopNav))
            {
                return;
            }

            if (!_tabHoverCoordinator.TryScheduleHoverSwitch(
                tag,
                _activeTab,
                _switchTabsOnHover,
                _isExpanded,
                _isKeyboardNavigatingTopNav,
                Environment.TickCount64,
                out int effectiveDelayMs))
            {
                CancelPendingHoverTabSwitch();
                return;
            }

            _pendingHoverTabTag = tag;
            if (_hoverTabSwitchTimer != null)
            {
                _hoverTabSwitchTimer.Stop();
                _hoverTabSwitchTimer.Interval = TimeSpan.FromMilliseconds(effectiveDelayMs);
                _hoverTabSwitchTimer.Start();
            }
        }

        private void CancelPendingHoverTabSwitch(string tagFilter = null)
        {
            _tabHoverCoordinator.Cancel(tagFilter);
            if (tagFilter == null || string.Equals(_pendingHoverTabTag, tagFilter, StringComparison.Ordinal))
            {
                _pendingHoverTabTag = null;
                _hoverTabSwitchTimer?.Stop();
            }
        }

        private void TopNav_PointerExited(object sender, PointerRoutedEventArgs e)
        {
            CancelPendingHoverTabSwitch();
        }

        private void SwitchExpandedTab(string tag)
        {
            if (string.IsNullOrWhiteSpace(tag) || _hardwareMonitorsDisposed || _isExiting || _isSwitchingTab)
            {
                return;
            }

            _isSwitchingTab = true;
            try
            {
                CancelPendingHoverTabSwitch();
                _tabHoverCoordinator.RecordExplicitSwitch(Environment.TickCount64);
                _activeTab = tag;
                SelectTabUI(tag);
                RecalculateTargetSize();
            }
            finally
            {
                _isSwitchingTab = false;
            }
        }

        private void HoverTabSwitchTimer_Tick(object sender, object e)
        {
            try
            {
                _hoverTabSwitchTimer?.Stop();
                _pendingHoverTabTag = null;

                if (_hardwareMonitorsDisposed || _isExiting || _isSwitchingTab)
                {
                    return;
                }

                if (!_tabHoverCoordinator.TryConsumeElapsedSwitch(
                    _activeTab,
                    _switchTabsOnHover,
                    _isExpanded,
                    _isKeyboardNavigatingTopNav,
                    Environment.TickCount64,
                    out string targetTag))
                {
                    return;
                }

                if (_focusCoordinator.ShouldIgnoreHoverTabSwitch(_switchTabsOnHover, _isExpanded, _isKeyboardNavigatingTopNav))
                {
                    return;
                }

                SwitchExpandedTab(targetTag);
            }
            catch (Exception ex)
            {
                UiExceptionGuard.LogException("MainWindow.HoverTabSwitchTimer_Tick failed", ex);
            }
        }

        private void Tab_Click(object sender, RoutedEventArgs e)
        {
            if (sender is RadioButton tab && tab.Tag is string tag)
            {
                bool wasKeyboardFocus = tab.FocusState == FocusState.Keyboard;
                if (tab.FocusState == FocusState.Pointer)
                {
                    _isKeyboardNavigatingTopNav = false;
                }
                SwitchExpandedTab(tag);
                if (wasKeyboardFocus && tab.Visibility != Visibility.Visible)
                {
                    FocusActiveTabButton();
                }
                PlayTactileButtonClick();
            }
        }

        private void Tab_PointerEntered(object sender, PointerRoutedEventArgs e)
        {
            if (sender is RadioButton tab && tab.Tag is string tag)
            {
                ScheduleHoverTabSwitch(tag);
            }
        }

        private void Tab_PointerExited(object sender, PointerRoutedEventArgs e)
        {
            if (sender is RadioButton tab && tab.Tag is string tag)
            {
                CancelPendingHoverTabSwitch(tag);
            }
        }

        private void SettingsButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Control ctrl && ctrl.FocusState == FocusState.Pointer)
            {
                _isKeyboardNavigatingTopNav = false;
            }
            SwitchExpandedTab("Settings");
        }

        private void SettingsButton_PointerEntered(object sender, PointerRoutedEventArgs e)
        {
            ScheduleHoverTabSwitch("Settings");
        }

        private void SettingsButton_PointerExited(object sender, PointerRoutedEventArgs e)
        {
            CancelPendingHoverTabSwitch("Settings");
        }

        // ====================================================================
        // 4B. 3D BUTTON DEPTH + FILM-GRAIN NOISE TEXTURE + TACTILE CLICK
        // ====================================================================
        private void EnsureTactileClickWav()
        {
            if (_tactileClickWav != null) return;
            try
            {
                // Synthesize a crisp 8ms soft mechanical button tick WAV lazily on first click
                int sampleRate = 44100;
                int numSamples = 360;
                int dataBytes = numSamples * 2;
                using var ms = new MemoryStream(44 + dataBytes);
                using var bw = new BinaryWriter(ms);
                bw.Write(Encoding.ASCII.GetBytes("RIFF"));
                bw.Write(36 + dataBytes);
                bw.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
                bw.Write(16);
                bw.Write((short)1);
                bw.Write((short)1);
                bw.Write(sampleRate);
                bw.Write(sampleRate * 2);
                bw.Write((short)2);
                bw.Write((short)16);
                bw.Write(Encoding.ASCII.GetBytes("data"));
                bw.Write(dataBytes);
                var clickRng = new Random(42);
                for (int i = 0; i < numSamples; i++)
                {
                    double env = Math.Exp(-i / 48.0);
                    double tone = Math.Sin(2.0 * Math.PI * 1350.0 * i / sampleRate) * 0.65
                                + (clickRng.NextDouble() * 2.0 - 1.0) * 0.35;
                    short sample = (short)(tone * env * 5200);
                    bw.Write(sample);
                }
                _tactileClickWav = ms.ToArray();
            }
            catch { }
        }

        private void PlayTactileButtonClick()
        {
            try
            {
                EnsureTactileClickWav();
                if (_tactileClickWav != null)
                {
                    // SND_MEMORY (0x0004) | SND_ASYNC (0x0001) | SND_NODEFAULT (0x0002)
                    PlaySound(_tactileClickWav, IntPtr.Zero, 0x0007);
                }
            }
            catch { }
        }

        private LinearGradientBrush Create3DGradientBrush(Windows.UI.Color baseColor)
        {
            // Master UI Obsidian raised face: subtle 2-tone surface (cached to avoid duplicate DirectComposition brushes)
            bool isNeutralFallback = baseColor.A < 35;
            byte a = isNeutralFallback ? (byte)255 : baseColor.A;
            byte r = isNeutralFallback ? (byte)32 : baseColor.R;
            byte g = isNeutralFallback ? (byte)34 : baseColor.G;
            byte b = isNeutralFallback ? (byte)39 : baseColor.B;
            uint key = ((uint)a << 24) | ((uint)r << 16) | ((uint)g << 8) | b;
            if (_gradientBrushCache.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var topColor = Windows.UI.Color.FromArgb(
                a,
                (byte)Math.Min(255, r + (255 - r) * 4 / 100),
                (byte)Math.Min(255, g + (255 - g) * 4 / 100),
                (byte)Math.Min(255, b + (255 - b) * 4 / 100));

            var botColor = Windows.UI.Color.FromArgb(
                a,
                (byte)(r * 95 / 100),
                (byte)(g * 95 / 100),
                (byte)(b * 95 / 100));

            var brush = new LinearGradientBrush
            {
                StartPoint = new Windows.Foundation.Point(0, 0),
                EndPoint = new Windows.Foundation.Point(0, 1)
            };
            brush.GradientStops.Add(new GradientStop { Color = topColor, Offset = 0.0 });
            brush.GradientStops.Add(new GradientStop { Color = botColor, Offset = 1.0 });
            _gradientBrushCache[key] = brush;
            return brush;
        }

        private LinearGradientBrush Create3DBevelBorderBrush(Windows.UI.Color? accentTint = null)
        {
            uint key = accentTint.HasValue
                ? (0x80000000u | ((uint)accentTint.Value.R << 16) | ((uint)accentTint.Value.G << 8) | accentTint.Value.B)
                : 0u;
            if (_bevelBorderBrushCache.TryGetValue(key, out var cached))
            {
                return cached;
            }

            // High-contrast top-lit bevel rims (>= 3.0:1 against dark surfaces; no low-alpha or black bottom stops)
            var (topRim, midRim, botRim) = IslandContrastTokens.ComputeBevelRimStops(
                accentTint.HasValue ? ContrastColor.FromWinUiColor(accentTint.Value) : (ContrastColor?)null);

            var brush = new LinearGradientBrush
            {
                StartPoint = new Windows.Foundation.Point(0, 0),
                EndPoint = new Windows.Foundation.Point(0, 1)
            };
            brush.GradientStops.Add(new GradientStop { Color = topRim.ToWinUiColor(), Offset = 0.0 });
            brush.GradientStops.Add(new GradientStop { Color = midRim.ToWinUiColor(), Offset = 0.45 });
            brush.GradientStops.Add(new GradientStop { Color = botRim.ToWinUiColor(), Offset = 1.0 });
            _bevelBorderBrushCache[key] = brush;
            return brush;
        }

        private void ApplyDepthAndNoiseToTree(DependencyObject parent)
        {
            if (parent == null) return;
            if (parent is Button btn && !IslandStyling.GetSkipDepthStyling(btn))
            {
                StyleButtonWithDepthAndNoise(btn);
            }

            if (parent is Panel panel)
            {
                foreach (var child in panel.Children)
                {
                    ApplyDepthAndNoiseToTree(child);
                }
            }
            else if (parent is Border border && border.Child != null)
            {
                ApplyDepthAndNoiseToTree(border.Child);
            }
            else if (parent is ScrollViewer sv && sv.Content is DependencyObject svContent)
            {
                ApplyDepthAndNoiseToTree(svContent);
            }
            else if (parent is UserControl uc && uc.Content is DependencyObject ucContent)
            {
                ApplyDepthAndNoiseToTree(ucContent);
            }
            else if (parent is ContentControl cc && cc.Content is DependencyObject ccContent)
            {
                ApplyDepthAndNoiseToTree(ccContent);
            }
            else if (parent is ContentPresenter cp && cp.Content is DependencyObject cpContent)
            {
                ApplyDepthAndNoiseToTree(cpContent);
            }
        }

        private void DynamicButton_Loaded(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn)
            {
                StyleButtonWithDepthAndNoise(btn);
            }
        }

        private void StyleButtonWithDepthAndNoise(Button btn)
        {
            if (btn == null || IslandStyling.GetSkipDepthStyling(btn) || btn == NotificationBannerActionButton) return;
            if (!_styledButtons.TryMark(btn)) return;

            try
            {
                // Enforce crisp square/rectangular geometry (Master UI concentric control radii: 7-8px)
                btn.CornerRadius = new CornerRadius(6);

                Windows.UI.Color baseColor = Windows.UI.Color.FromArgb(255, 29, 31, 36);
                bool hasExplicitFill = false;
                if (btn.Background is SolidColorBrush scb)
                {
                    baseColor = scb.Color;
                    hasExplicitFill = scb.Color.A > 20;
                }

                // Subtle two-tone Obsidian face without outer stroke/outline
                if (hasExplicitFill)
                {
                    btn.Background = Create3DGradientBrush(baseColor);
                }
                btn.BorderBrush = GetCachedBrush(0, 0, 0, 0);
                btn.BorderThickness = new Thickness(0);

                // Crisp physical micro-press (0.5px) + tactile click feedback
                btn.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((s, args) =>
                {
                    btn.Translation = new System.Numerics.Vector3(0, 0.5f, 0);
                    PlayTactileButtonClick();
                }), true);

                btn.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((s, args) =>
                {
                    btn.Translation = new System.Numerics.Vector3(0, 0, 0);
                }), true);

                btn.PointerExited += (s, args) =>
                {
                    btn.Translation = new System.Numerics.Vector3(0, 0, 0);
                };
            }
            catch (Exception ex)
            {
                UiExceptionGuard.LogException("MainWindow.StyleButtonWithDepthAndNoise failed", ex);
            }
        }

        private Windows.UI.Color GetModuleAccentColor(string tag)
        {
            return tag switch
            {
                "Media" => Windows.UI.Color.FromArgb(255, 29, 185, 84),     // Emerald Green
                "System" => Windows.UI.Color.FromArgb(255, 34, 211, 238),   // Bright Cyan
                "DataGuard" => Windows.UI.Color.FromArgb(255, 20, 184, 166), // Teal
                "Record" => Windows.UI.Color.FromArgb(255, 239, 68, 68),     // Coral Red
                "Voice" => Windows.UI.Color.FromArgb(255, 34, 211, 238),     // Electric Cyan
                "Calendar" => Windows.UI.Color.FromArgb(255, 56, 189, 248), // Sky Blue
                "Tasks" => Windows.UI.Color.FromArgb(255, 168, 85, 247),    // Vivid Purple
                "Clipboard" => Windows.UI.Color.FromArgb(255, 6, 182, 212), // Cyan
                "Shelf" => Windows.UI.Color.FromArgb(255, 236, 72, 153),    // Rose Pink
                "Pomodoro" => Windows.UI.Color.FromArgb(255, 245, 158, 11), // Warm Amber
                "Settings" => Windows.UI.Color.FromArgb(255, 129, 140, 248),// Indigo
                _ => Windows.UI.Color.FromArgb(255, 255, 255, 255)
            };
        }

        private FrameworkElement GetRealizedTabPanel(string tag)
        {
            return tag switch
            {
                "Media" => MediaPanel,
                "Calendar" => CalendarPanel,
                "Tasks" => TasksPanel,
                "Clipboard" => ClipboardPanel,
                "Shelf" => ShelfPanel,
                "Pomodoro" => PomodoroPanel,
                "System" => SystemPanel,
                "DataGuard" => DataGuardPanel,
                "Record" => RecordPanel,
                "Voice" => VoicePanel,
                "Settings" => SettingsPanel,
                _ => null
            };
        }

        private void EnsureTabPanelRealized(string tag)
        {
            _tabPanelCoordinator.EnsureTabRealizedAndStyled(
                tag,
                realizePanel: panelName =>
                {
                    if (ContentArea == null) return false;
                    bool prevLoadingSettings = _isLoadingSettings;
                    bool prevUpdatingDataGuard = _isUpdatingDataGuardToggle;
                    bool prevSuppressVolume = _suppressVolumeSlider;
                    bool prevSuppressBrightness = _suppressBrightnessSlider;
                    _isLoadingSettings = true;
                    _isUpdatingDataGuardToggle = true;
                    _suppressVolumeSlider = true;
                    _suppressBrightnessSlider = true;
                    try
                    {
                        FrameworkElement realized = GetRealizedTabPanel(tag)
                            ?? (ContentArea.FindName(panelName) as FrameworkElement)
                            ?? (RootLayout?.FindName(panelName) as FrameworkElement);
                        return realized != null;
                    }
                    finally
                    {
                        _isLoadingSettings = prevLoadingSettings;
                        _isUpdatingDataGuardToggle = prevUpdatingDataGuard;
                        _suppressVolumeSlider = prevSuppressVolume;
                        _suppressBrightnessSlider = prevSuppressBrightness;
                    }
                },
                stylePanel: realizedTag =>
                {
                    var panel = GetRealizedTabPanel(realizedTag);
                    if (panel != null)
                    {
                        ApplyDepthAndNoiseToTree(panel);
                    }
                },
                hydratePanel: HydrateTabPanelOnFirstRealization);
        }

        private void HydrateTabPanelOnFirstRealization(string tag)
        {
            switch (tag)
            {
                case "Media":
                    if (PreferredMusicAppText != null) PreferredMusicAppText.Text = _preferredMusicApp;
                    _mediaHistoryUiDirty = true;
                    if (_currentSession != null)
                    {
                        UpdateMedia(_currentSession);
                    }
                    else
                    {
                        if (MediaPlayPauseBtn != null)
                        {
                            MediaPlayPauseBtn.Glyph = "\uF5B0";
                            AutomationHelper.UpdateMediaPlayPauseButton(MediaPlayPauseBtn, false);
                        }
                        if (MediaShuffleBtn != null)
                        {
                            MediaShuffleBtn.IsChecked = false;
                            MediaShuffleBtn.GlyphForeground = GetCachedBrush(255, 148, 163, 184);
                            AutomationHelper.UpdateMediaShuffleButton(MediaShuffleBtn, false);
                        }
                        if (MediaRepeatBtn != null)
                        {
                            MediaRepeatBtn.IsChecked = false;
                            MediaRepeatBtn.GlyphForeground = GetCachedBrush(255, 148, 163, 184);
                            AutomationHelper.UpdateMediaRepeatButton(MediaRepeatBtn, Windows.Media.MediaPlaybackAutoRepeatMode.None);
                        }
                        ApplyIdleMediaFallback();
                    }
                    UpdatePreferredMusicAppButtonVisibility();
                    EnsureWaveBarAnimatorsInitialized();
                    _ = EnsureMediaHistoryStoreHydratedAsync();
                    break;

                case "Calendar":
                    if (CalendarListView != null) CalendarListView.ItemsSource = _calendarList;
                    _ = EnsureCalendarStoreHydratedAsync();
                    break;

                case "Tasks":
                    if (TasksListView != null) TasksListView.ItemsSource = _tasksList;
                    RefreshTasksEmptyState(announce: false);
                    _ = EnsureTasksStoreHydratedAsync();
                    break;

                case "Clipboard":
                    if (ClipboardListView != null) ClipboardListView.ItemsSource = _filteredClipboardHistory;
                    RefreshClipboardFilter(announce: false);
                    _ = EnsureClipboardStoreHydratedAsync();
                    break;

                case "Shelf":
                    if (ShelfItemsRepeater != null) ShelfItemsRepeater.ItemsSource = _shelfController.Items;
                    UpdateShelfHeaderAndSize(recalculateSize: false, announce: false);
                    _ = EnsureShelfStoreHydratedAsync();
                    break;

                case "Pomodoro":
                    UpdatePomodoroDotsUI();
                    SyncFocusCountdownVisuals(announce: false);
                    break;

                case "System":
                    SyncDesktopUtilityUi();
                    RefreshHotkeyLabelsAndTooltips();
                    break;

                case "DataGuard":
                    if (DataGuardAppsListView != null) DataGuardAppsListView.ItemsSource = _dataGuardVisibleApps;
                    if (DataGuardBlockedListView != null) DataGuardBlockedListView.ItemsSource = _dataGuardBlockedApps;
                    if (WifiSessionAppsListView != null) WifiSessionAppsListView.ItemsSource = _wifiSessionApps;
                    if (_dataGuardController != null) UpdateDataGuardStatusUI(_dataGuardController.CurrentStatus, announce: false);
                    ApplyDataGuardFilter(announce: false);
                    UpdateDataGuardMeteredBannerUI();
                    UpdateDataGuardBlockedSectionVisibility();
                    SetDataGuardSubView(_isDataGuardWifiView);
                    _ = EnsureWifiSessionStoreHydratedAsync();
                    break;

                case "Record":
                    SyncRecorderToggleVisuals();
                    RefreshHotkeyLabelsAndTooltips();
                    if (_recorderController != null)
                    {
                        SetRecorderCaptureMode(_recorderController.State.CaptureMode);
                        string lastPath = _recorderController.State.LastOutputPath;
                        if (!string.IsNullOrWhiteSpace(lastPath))
                        {
                            _ = Task.Run(() =>
                            {
                                bool exists = false;
                                try
                                {
                                    exists = !_hardwareMonitorsDisposed && File.Exists(lastPath);
                                }
                                catch { }

                                if (!exists || _hardwareMonitorsDisposed) return;

                                DispatcherQueue?.TryEnqueue(() =>
                                {
                                    if (_hardwareMonitorsDisposed || _isRecordingActive) return;
                                    if (!string.Equals(_recorderController?.State.LastOutputPath, lastPath, StringComparison.Ordinal))
                                    {
                                        return;
                                    }

                                    if (RecordLastFileNameText != null) RecordLastFileNameText.Text = Path.GetFileName(lastPath);
                                    if (RecordLastFileCard != null) RecordLastFileCard.Visibility = Visibility.Visible;
                                });
                            });
                        }
                    }
                    break;

                case "Voice":
                    bool prevLoadingVoice = _isLoadingSettings;
                    _isLoadingSettings = true;
                    try
                    {
                        if (VoiceTriggerModeCombo != null) VoiceTriggerModeCombo.SelectedIndex = (int)_voiceTriggerMode;
                    }
                    finally
                    {
                        _isLoadingSettings = prevLoadingVoice;
                    }
                    SyncVoiceNoiseCancelUi();
                    RefreshHotkeyLabelsAndTooltips();
                    RefreshVoicePersonalizeUI();
                    if (_tinyAsrService != null) UpdateVoiceUi(_tinyAsrService.GetSnapshot());
                    if (!string.IsNullOrWhiteSpace(_lastVoiceTranscript))
                    {
                        SetVoiceTranscript(_lastVoiceTranscript);
                    }
                    break;

                case "Settings":
                    bool prevLoadingSettings = _isLoadingSettings;
                    _isLoadingSettings = true;
                    try
                    {
                        if (ExpandOnClickToggle != null) ExpandOnClickToggle.IsOn = _expandOnClick;
                        if (SwitchTabsOnHoverToggle != null) SwitchTabsOnHoverToggle.IsOn = _switchTabsOnHover;
                        if (AlwaysShowInAltTabToggle != null) AlwaysShowInAltTabToggle.IsOn = _alwaysShowInAltTab;
                        if (AutoNotificationToggle != null) AutoNotificationToggle.IsOn = _autoNotificationExpand;
                        if (MuteStatusAnnouncementsToggle != null) MuteStatusAnnouncementsToggle.IsOn = _muteStatusAnnouncements;
                        if (LockPositionToggle != null) LockPositionToggle.IsOn = _isPositionLocked;
                        if (RamAlertToggle != null) RamAlertToggle.IsOn = _ramAlertEnabled;
                        if (SystemHudsToggle != null) SystemHudsToggle.IsOn = _showSystemHuds;
                        if (IdleMetricsToggle != null) IdleMetricsToggle.IsOn = _showIdleMetrics;
                        if (FocusUiModeToggle != null) FocusUiModeToggle.IsOn = _focusUiMode;
                        if (WatchDownloadsToggle != null) WatchDownloadsToggle.IsOn = _watchDownloadsFolder;
                        if (AutoUpdateToggle != null) AutoUpdateToggle.IsOn = _autoUpdateEnabled;
                    }
                    finally
                    {
                        _isLoadingSettings = prevLoadingSettings;
                    }
                    UpdatePositionLockUI();
                    UpdateRamThresholdButtonsUI();
                    ApplyShellStyleButtonsUI();
                    EnsureHotkeySettingsRowsBuilt();
                    RefreshHotkeySettingsUi();
                    if (_appUpdateService != null) ApplyUpdateStatusToUI(_appUpdateService.CurrentStatus, announce: false);
                    break;
            }
        }

        private static void ResetTabPanelVisualImmediate(FrameworkElement panel)
        {
            if (panel == null) return;
            try
            {
                if (panel.Opacity != 1.0)
                {
                    panel.Opacity = 1.0;
                }
                ElementCompositionPreview.SetIsTranslationEnabled(panel, true);
                Visual visual = ElementCompositionPreview.GetElementVisual(panel);
                if (visual != null)
                {
                    visual.StopAnimation("Opacity");
                    visual.StopAnimation("Translation.X");
                    visual.StopAnimation("Translation.Y");
                    visual.Opacity = 1.0f;
                    visual.Properties.InsertVector3("Translation", Vector3.Zero);
                }
            }
            catch (Exception ex)
            {
                ReportUiCompositionFailure("MainWindow.ResetTabPanelVisualImmediate failed", ex);
            }
        }

        private void FinalizeOutgoingTabPanelTransition()
        {
            if (_hardwareMonitorsDisposed || _isExiting)
            {
                return;
            }

            _tabPanelTransitionVersion++;
            bool hadPendingResize = _pendingExpandedResizeAfterTabFade;
            _pendingExpandedResizeAfterTabFade = false;
            if (_outgoingFadingPanel != null)
            {
                FrameworkElement outgoing = _outgoingFadingPanel;
                _outgoingFadingPanel = null;
                ResetTabPanelVisualImmediate(outgoing);
                outgoing.IsHitTestVisible = true;
                if (outgoing != _activeVisiblePanel)
                {
                    outgoing.Visibility = Visibility.Collapsed;
                }
            }

            if (hadPendingResize && _isExpanded)
            {
                SchedulePostLayoutExpandedHeightSync();
            }
        }

        private void TransitionModulePanels(string previousTab, string incomingTab)
        {
            int transitionVersion = ++_tabPanelTransitionVersion;
            FrameworkElement incomingPanel = GetRealizedTabPanel(incomingTab);
            EnsureTabPanelSizeTracking(incomingPanel);
            FrameworkElement outgoingPanel = _activeVisiblePanel;

            // Cancel any previously fading panel from a rapid earlier switch immediately
            if (_outgoingFadingPanel != null && _outgoingFadingPanel != incomingPanel && _outgoingFadingPanel != outgoingPanel)
            {
                ResetTabPanelVisualImmediate(_outgoingFadingPanel);
                _outgoingFadingPanel.IsHitTestVisible = true;
                _outgoingFadingPanel.Visibility = Visibility.Collapsed;
                _outgoingFadingPanel = null;
            }

            bool isExpandedVisible = _isExpanded && ExpandedContent?.Visibility == Visibility.Visible;
            TabCrossfadeSpec crossfade = IslandLayoutMath.ResolveTabCrossfade(
                previousTab,
                incomingTab,
                isExpandedVisible,
                IsSystemAnimationsEnabled());

            bool canAnimateCrossfade = crossfade.Animate
                && outgoingPanel != null
                && incomingPanel != null
                && outgoingPanel != incomingPanel
                && outgoingPanel.Visibility == Visibility.Visible;

            FrameworkElement[] realizedPanels =
            {
                MediaPanel, SystemPanel, DataGuardPanel, RecordPanel, VoicePanel,
                CalendarPanel, TasksPanel, ClipboardPanel, ShelfPanel, PomodoroPanel, SettingsPanel
            };

            foreach (var panel in realizedPanels)
            {
                if (panel == null) continue;
                if (panel == incomingPanel) continue;
                if (canAnimateCrossfade && panel == outgoingPanel) continue;

                ResetTabPanelVisualImmediate(panel);
                panel.IsHitTestVisible = true;
                panel.Visibility = Visibility.Collapsed;
            }

            if (incomingPanel != null)
            {
                incomingPanel.IsHitTestVisible = true;
                incomingPanel.Visibility = Visibility.Visible;
            }

            if (incomingTab == "System" && SystemPanel != null)
            {
                SyncDesktopUtilityUi();
            }

            _activeVisiblePanel = incomingPanel;

            if (!canAnimateCrossfade)
            {
                _outgoingFadingPanel = null;
                ResetTabPanelVisualImmediate(incomingPanel);
                if (outgoingPanel != null && outgoingPanel != incomingPanel)
                {
                    ResetTabPanelVisualImmediate(outgoingPanel);
                    outgoingPanel.IsHitTestVisible = true;
                    outgoingPanel.Visibility = Visibility.Collapsed;
                }
                return;
            }

            _outgoingFadingPanel = outgoingPanel;
            outgoingPanel.IsHitTestVisible = false;

            try
            {
                ElementCompositionPreview.SetIsTranslationEnabled(incomingPanel, true);
                ElementCompositionPreview.SetIsTranslationEnabled(outgoingPanel, true);

                Visual incomingVisual = ElementCompositionPreview.GetElementVisual(incomingPanel);
                Visual outgoingVisual = ElementCompositionPreview.GetElementVisual(outgoingPanel);
                Compositor compositor = incomingVisual?.Compositor ?? outgoingVisual?.Compositor;

                if (incomingVisual == null || outgoingVisual == null || compositor == null)
                {
                    FinalizeOutgoingTabPanelTransition();
                    ResetTabPanelVisualImmediate(incomingPanel);
                    return;
                }

                TimeSpan duration = TimeSpan.FromMilliseconds(crossfade.DurationMs);
                CubicBezierEasingFunction easeOut = compositor.CreateCubicBezierEasingFunction(
                    new Vector2(0.22f, 1.0f),
                    new Vector2(0.36f, 1.0f));

                incomingVisual.StopAnimation("Opacity");
                incomingVisual.StopAnimation("Translation.X");
                incomingVisual.StopAnimation("Translation.Y");
                incomingVisual.Opacity = 0.0f;
                incomingVisual.Properties.InsertVector3("Translation", new Vector3(crossfade.IncomingStartOffsetXDip, 0.0f, 0.0f));

                ScalarKeyFrameAnimation inOpacity = compositor.CreateScalarKeyFrameAnimation();
                inOpacity.InsertKeyFrame(0.0f, 0.0f);
                inOpacity.InsertKeyFrame(1.0f, 1.0f, easeOut);
                inOpacity.Duration = duration;

                ScalarKeyFrameAnimation inSlide = compositor.CreateScalarKeyFrameAnimation();
                inSlide.InsertKeyFrame(0.0f, crossfade.IncomingStartOffsetXDip);
                inSlide.InsertKeyFrame(1.0f, 0.0f, easeOut);
                inSlide.Duration = duration;

                outgoingVisual.StopAnimation("Opacity");
                outgoingVisual.StopAnimation("Translation.X");
                outgoingVisual.StopAnimation("Translation.Y");
                if (outgoingVisual.Properties.TryGetVector3("Translation", out _) == CompositionGetValueStatus.NotFound)
                {
                    outgoingVisual.Properties.InsertVector3("Translation", Vector3.Zero);
                }

                ScalarKeyFrameAnimation outOpacity = compositor.CreateScalarKeyFrameAnimation();
                outOpacity.InsertKeyFrame(1.0f, 0.0f, easeOut);
                outOpacity.Duration = duration;

                ScalarKeyFrameAnimation outSlide = compositor.CreateScalarKeyFrameAnimation();
                outSlide.InsertKeyFrame(1.0f, crossfade.OutgoingEndOffsetXDip, easeOut);
                outSlide.Duration = duration;

                CompositionScopedBatch batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
                incomingVisual.StartAnimation("Opacity", inOpacity);
                incomingVisual.StartAnimation("Translation.X", inSlide);
                outgoingVisual.StartAnimation("Opacity", outOpacity);
                outgoingVisual.StartAnimation("Translation.X", outSlide);

                FrameworkElement capturedIncoming = incomingPanel;
                FrameworkElement capturedOutgoing = outgoingPanel;
                int capturedVersion = transitionVersion;
                batch.Completed += (_, _) =>
                {
                    try { batch.Dispose(); }
                    catch (Exception ex) { ReportUiCompositionFailure("MainWindow.TransitionModulePanels batch.Dispose failed", ex); }

                    if (_hardwareMonitorsDisposed || _isExiting)
                    {
                        return;
                    }

                    if (capturedIncoming == _activeVisiblePanel)
                    {
                        ResetTabPanelVisualImmediate(capturedIncoming);
                    }

                    if (capturedOutgoing != _activeVisiblePanel)
                    {
                        ResetTabPanelVisualImmediate(capturedOutgoing);
                        capturedOutgoing.IsHitTestVisible = true;
                        capturedOutgoing.Visibility = Visibility.Collapsed;
                    }

                    if (_tabPanelTransitionVersion == capturedVersion && _outgoingFadingPanel == capturedOutgoing)
                    {
                        _outgoingFadingPanel = null;
                        _pendingExpandedResizeAfterTabFade = false;
                        if (_isExpanded)
                        {
                            SchedulePostLayoutExpandedHeightSync();
                        }
                    }
                };
                batch.End();
            }
            catch (Exception ex)
            {
                ReportUiCompositionFailure("MainWindow.TransitionModulePanels failed", ex);
                FinalizeOutgoingTabPanelTransition();
                ResetTabPanelVisualImmediate(incomingPanel);
            }
        }

        private FrameworkElement ResolveNavIndicatorTarget(string activeTab, bool foldOverflowTabs, out int visibleIndex)
        {
            visibleIndex = -1;
            if (string.Equals(activeTab, "Settings", StringComparison.Ordinal))
            {
                return null;
            }

            if (foldOverflowTabs && MoreTabsStateHelper.IsOverflowTabTag(activeTab))
            {
                visibleIndex = IslandLayoutMath.TopNavPrimaryTabCount;
                return MoreTabsButton != null && MoreTabsButton.Visibility == Visibility.Visible ? MoreTabsButton : null;
            }

            RadioButton[] tabs = { SpotifyTab, SystemTab, DataGuardTab, RecordTab, VoiceTab, CalendarTab, TasksTab, ClipboardTab, ShelfTab, PomodoroTab };
            int idx = 0;
            foreach (var tab in tabs)
            {
                if (tab == null || tab.Visibility != Visibility.Visible) continue;
                if (string.Equals(tab.Tag as string, activeTab, StringComparison.Ordinal))
                {
                    visibleIndex = idx;
                    return tab;
                }
                idx++;
            }

            return null;
        }

        private void OnNavStackSizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (_isExpanded && ExpandedContent?.Visibility == Visibility.Visible)
            {
                ScheduleNavIndicatorResync();
            }
        }

        private void OnNavTabSizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (!_isExpanded || ExpandedContent?.Visibility != Visibility.Visible || _hardwareMonitorsDisposed || _isExiting)
            {
                return;
            }

            FrameworkElement activeTarget = ResolveNavIndicatorTarget(_activeTab, _effectiveFoldOverflowTabs, out _);
            if (ReferenceEquals(sender, activeTarget) &&
                e.NewSize.Width > 0 &&
                Math.Abs(Math.Round(e.NewSize.Width) - _lastNavIndicatorWidth) > 0.5)
            {
                ScheduleNavIndicatorResync();
            }
        }

        private void UnhookNavIndicatorLayoutUpdated()
        {
            if (_navIndicatorLayoutHooked && NavStack != null)
            {
                NavStack.LayoutUpdated -= OnNavStackLayoutUpdated;
            }
            _navIndicatorLayoutHooked = false;
        }

        private void OnNavStackLayoutUpdated(object sender, object e)
        {
            UnhookNavIndicatorLayoutUpdated();
            if (!_navIndicatorResyncQueued)
            {
                return;
            }
            _navIndicatorResyncQueued = false;
            _navIndicatorFallbackQueued = false;
            if (_isExpanded &&
                ExpandedContent?.Visibility == Visibility.Visible &&
                !_hardwareMonitorsDisposed &&
                !_isExiting)
            {
                bool animate = _navIndicatorPendingAnimate;
                _navIndicatorPendingAnimate = false;
                UpdateNavSelectionIndicator(_activeTab, _effectiveFoldOverflowTabs, animate: animate, allowDeferredResync: false);
            }
        }

        private void ScheduleNavIndicatorResync()
        {
            if (_navIndicatorResyncQueued || _hardwareMonitorsDisposed || _isExiting)
            {
                return;
            }

            _navIndicatorResyncQueued = true;

            if (!_navIndicatorLayoutHooked && NavStack != null)
            {
                NavStack.LayoutUpdated += OnNavStackLayoutUpdated;
                _navIndicatorLayoutHooked = true;
            }

            if (!_navIndicatorFallbackQueued && DispatcherQueue != null)
            {
                _navIndicatorFallbackQueued = true;
                DispatcherQueue.TryEnqueue(
                    Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                    () =>
                    {
                        _navIndicatorFallbackQueued = false;
                        UnhookNavIndicatorLayoutUpdated();
                        if (!_navIndicatorResyncQueued)
                        {
                            return;
                        }
                        _navIndicatorResyncQueued = false;
                        if (_isExpanded &&
                            ExpandedContent?.Visibility == Visibility.Visible &&
                            !_hardwareMonitorsDisposed &&
                            !_isExiting)
                        {
                            bool animate = _navIndicatorPendingAnimate;
                            _navIndicatorPendingAnimate = false;
                            UpdateNavSelectionIndicator(_activeTab, _effectiveFoldOverflowTabs, animate: animate, allowDeferredResync: false);
                        }
                    });
            }
        }

        private void UpdateNavSelectionIndicator(string activeTab, bool foldOverflowTabs, bool animate, bool allowDeferredResync = true)
        {
            if (NavSelectionIndicator == null || NavHost == null) return;

            FrameworkElement target = ResolveNavIndicatorTarget(activeTab, foldOverflowTabs, out int visibleIndex);
            bool effectiveAnimate = animate && _hasPositionedNavIndicator && IsSystemAnimationsEnabled();

            try
            {
                ElementCompositionPreview.SetIsTranslationEnabled(NavSelectionIndicator, true);
                Visual visual = ElementCompositionPreview.GetElementVisual(NavSelectionIndicator);
                Compositor compositor = visual?.Compositor;

                if (target == null)
                {
                    ++_navIndicatorAnimVersion;
                    if (visual == null || compositor == null || !effectiveAnimate)
                    {
                        if (visual != null)
                        {
                            visual.StopAnimation("Translation.X");
                            visual.StopAnimation("Scale");
                            visual.StopAnimation("Scale.X");
                            visual.StopAnimation("Opacity");
                            visual.Scale = Vector3.One;
                            visual.Opacity = 0.0f;
                        }
                        NavSelectionIndicator.Opacity = 0.0;
                    }
                    else
                    {
                        NavSelectionIndicator.Opacity = 1.0;
                        visual.StopAnimation("Scale");
                        visual.StopAnimation("Scale.X");
                        visual.StopAnimation("Opacity");
                        visual.Scale = Vector3.One;
                        ScalarKeyFrameAnimation fadeOut = compositor.CreateScalarKeyFrameAnimation();
                        fadeOut.InsertKeyFrame(1.0f, 0.0f);
                        fadeOut.Duration = TimeSpan.FromMilliseconds(IslandLayoutMath.TabCrossfadeDurationMs);
                        visual.StartAnimation("Opacity", fadeOut);
                    }
                    return;
                }

                var tabColor = GetModuleAccentColor(activeTab);
                byte sr = (byte)(24 + (tabColor.R * 22 / 100));
                byte sg = (byte)(26 + (tabColor.G * 22 / 100));
                byte sb = (byte)(31 + (tabColor.B * 22 / 100));
                NavSelectionIndicator.Background = Create3DGradientBrush(Windows.UI.Color.FromArgb(255, sr, sg, sb));
                NavSelectionIndicator.BorderBrush = GetCachedBrush(0, 0, 0, 0);
                NavSelectionIndicator.BorderThickness = new Thickness(0);
                NavSelectionIndicator.Opacity = 1.0;

                // Always defer placement & sizing until post-layout so NavSelectionIndicator never reads
                // stale pre-expansion tab offsets or widths that stretch across neighboring tabs.
                if (allowDeferredResync)
                {
                    _navIndicatorPendingAnimate |= effectiveAnimate;
                    ScheduleNavIndicatorResync();
                    return;
                }

                double targetX;
                double targetWidth;

                if (target.IsLoaded && NavHost.IsLoaded &&
                    target.Visibility == Visibility.Visible && NavHost.Visibility == Visibility.Visible)
                {
                    try
                    {
                        // Never force synchronous layout or Measure here; ScheduleNavIndicatorResync() aligns post-layout geometry.
                        if (target.ActualWidth > 0)
                        {
                            var pt = target.TransformToVisual(NavHost).TransformPoint(new Windows.Foundation.Point(0, 0));
                            targetX = Math.Round(pt.X);
                            targetWidth = Math.Round(target.ActualWidth);
                        }
                        else
                        {
                            targetX = IslandLayoutMath.ComputeFallbackNavIndicatorOffsetX(visibleIndex);
                            targetWidth = IslandLayoutMath.TopNavTabButtonWidthDip;
                        }
                    }
                    catch (ArgumentException)
                    {
                        // Element is not yet connected to NavHost's visual tree; defer until layout settles.
                        targetX = IslandLayoutMath.ComputeFallbackNavIndicatorOffsetX(visibleIndex);
                        targetWidth = IslandLayoutMath.TopNavTabButtonWidthDip;
                    }
                }
                else
                {
                    targetX = IslandLayoutMath.ComputeFallbackNavIndicatorOffsetX(visibleIndex);
                    targetWidth = IslandLayoutMath.TopNavTabButtonWidthDip;
                }

                double prevWidth = _lastNavIndicatorWidth > 0 ? _lastNavIndicatorWidth : IslandLayoutMath.TopNavTabButtonWidthDip;
                double newWidth = Math.Max(IslandLayoutMath.TopNavTabButtonWidthDip, targetWidth);
                NavSelectionIndicator.Width = newWidth;
                _lastNavIndicatorWidth = newWidth;

                if (visual == null || compositor == null || !effectiveAnimate)
                {
                    ++_navIndicatorAnimVersion;
                    if (visual != null)
                    {
                        visual.StopAnimation("Translation.X");
                        visual.StopAnimation("Scale");
                        visual.StopAnimation("Scale.X");
                        visual.StopAnimation("Opacity");
                        visual.Scale = Vector3.One;
                        visual.Properties.InsertVector3("Translation", new Vector3((float)targetX, 0.0f, 0.0f));
                        visual.Opacity = 1.0f;
                    }
                    _hasPositionedNavIndicator = true;
                }
                else
                {
                    int animVersion = ++_navIndicatorAnimVersion;
                    visual.StopAnimation("Translation.X");
                    visual.StopAnimation("Scale");
                    visual.StopAnimation("Scale.X");
                    visual.StopAnimation("Opacity");
                    visual.CenterPoint = new Vector3(0.0f, 15.0f, 0.0f);
                    if (visual.Properties.TryGetVector3("Translation", out _) == CompositionGetValueStatus.NotFound)
                    {
                        visual.Properties.InsertVector3("Translation", new Vector3((float)targetX, 0.0f, 0.0f));
                    }

                    float startScaleX = (float)Math.Clamp(prevWidth / Math.Max(1.0, newWidth), 0.45, 1.5);
                    CubicBezierEasingFunction easeOut = compositor.CreateCubicBezierEasingFunction(
                        new Vector2(0.22f, 1.0f),
                        new Vector2(0.36f, 1.0f));
                    TimeSpan duration = TimeSpan.FromMilliseconds(175);

                    ScalarKeyFrameAnimation slideAnim = compositor.CreateScalarKeyFrameAnimation();
                    slideAnim.InsertKeyFrame(1.0f, (float)targetX, easeOut);
                    slideAnim.Duration = duration;

                    Vector3KeyFrameAnimation scaleAnim = compositor.CreateVector3KeyFrameAnimation();
                    scaleAnim.InsertKeyFrame(0.0f, new Vector3(startScaleX, 1.0f, 1.0f));
                    scaleAnim.InsertKeyFrame(1.0f, Vector3.One, easeOut);
                    scaleAnim.Duration = duration;

                    ScalarKeyFrameAnimation fadeIn = compositor.CreateScalarKeyFrameAnimation();
                    fadeIn.InsertKeyFrame(1.0f, 1.0f, easeOut);
                    fadeIn.Duration = TimeSpan.FromMilliseconds(IslandLayoutMath.TabCrossfadeDurationMs);

                    float finalX = (float)targetX;
                    CompositionScopedBatch batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
                    visual.StartAnimation("Translation.X", slideAnim);
                    visual.StartAnimation("Scale", scaleAnim);
                    visual.StartAnimation("Opacity", fadeIn);
                    batch.Completed += (_, _) =>
                    {
                        try { batch.Dispose(); } catch { }
                        if (_hardwareMonitorsDisposed || _isExiting || _navIndicatorAnimVersion != animVersion) return;
                        try
                        {
                            visual.StopAnimation("Translation.X");
                            visual.StopAnimation("Scale");
                            visual.StopAnimation("Opacity");
                            visual.Scale = Vector3.One;
                            visual.Properties.InsertVector3("Translation", new Vector3(finalX, 0.0f, 0.0f));
                            visual.Opacity = 1.0f;
                        }
                        catch { }
                    };
                    batch.End();
                }
            }
            catch (Exception ex)
            {
                ReportUiCompositionFailure("MainWindow.UpdateNavSelectionIndicator failed", ex);
                try
                {
                    Visual fallbackVisual = ElementCompositionPreview.GetElementVisual(NavSelectionIndicator);
                    if (fallbackVisual != null)
                    {
                        fallbackVisual.StopAnimation("Translation.X");
                        fallbackVisual.StopAnimation("Scale");
                        fallbackVisual.StopAnimation("Scale.X");
                        fallbackVisual.StopAnimation("Opacity");
                        fallbackVisual.Scale = Vector3.One;
                        fallbackVisual.Opacity = target == null ? 0.0f : 1.0f;
                    }
                }
                catch { }
            }
        }

        private void AnimateNavTabLabelReveal(TextBlock label, bool isSelected, bool shouldAnimate)
        {
            if (label == null) return;
            try
            {
                ElementCompositionPreview.SetIsTranslationEnabled(label, true);
                Visual visual = ElementCompositionPreview.GetElementVisual(label);
                Compositor compositor = visual?.Compositor;
                if (visual == null || compositor == null || !isSelected || !shouldAnimate)
                {
                    if (visual != null)
                    {
                        visual.StopAnimation("Opacity");
                        visual.StopAnimation("Translation.X");
                        visual.Opacity = 1.0f;
                        visual.Properties.InsertVector3("Translation", Vector3.Zero);
                    }
                    return;
                }

                visual.StopAnimation("Opacity");
                visual.StopAnimation("Translation.X");
                visual.Opacity = 0.0f;
                visual.Properties.InsertVector3("Translation", new Vector3(-6.0f, 0.0f, 0.0f));

                CubicBezierEasingFunction easeOut = compositor.CreateCubicBezierEasingFunction(
                    new Vector2(0.22f, 1.0f),
                    new Vector2(0.36f, 1.0f));
                TimeSpan duration = TimeSpan.FromMilliseconds(180);

                ScalarKeyFrameAnimation opacityAnim = compositor.CreateScalarKeyFrameAnimation();
                opacityAnim.InsertKeyFrame(0.0f, 0.0f);
                opacityAnim.InsertKeyFrame(1.0f, 1.0f, easeOut);
                opacityAnim.Duration = duration;

                ScalarKeyFrameAnimation slideAnim = compositor.CreateScalarKeyFrameAnimation();
                slideAnim.InsertKeyFrame(0.0f, -6.0f);
                slideAnim.InsertKeyFrame(1.0f, 0.0f, easeOut);
                slideAnim.Duration = duration;

                visual.StartAnimation("Opacity", opacityAnim);
                visual.StartAnimation("Translation.X", slideAnim);
            }
            catch { }
        }

        private void SelectTabUI(string tag)
        {
            if (_capturingHotkeyAction != null && !string.Equals(tag, "Settings", StringComparison.Ordinal))
            {
                EndHotkeyCapture(demoteFocus: true);
            }

            _formValidationPresenter?.ClearAll();

            EnsureTabPanelRealized(tag);

            string previousTab = _lastSelectedTabTag;
            bool tabChanged = !string.IsNullOrEmpty(previousTab) && !string.Equals(previousTab, tag, StringComparison.Ordinal);
            ExpandedTabLayoutSpec expandedLayout = IslandLayoutMath.ResolveExpandedTabLayout(
                tag,
                _focusUiMode,
                isPositionUnlocked: !_isPositionLocked);

            ApplyEffectiveTopNavOverflowVisibility(expandedLayout.FoldOverflowTabs, tag);
            UpdateTopCommandBarVisibility(tag, resetManualWhenMedia: tabChanged);
            TransitionModulePanels(previousTab, tag);

            RadioButton[] tabs = { SpotifyTab, SystemTab, DataGuardTab, RecordTab, VoiceTab, CalendarTab, TasksTab, ClipboardTab, ShelfTab, PomodoroTab };
            var transparentBrush = GetCachedBrush(0, 0, 0, 0);
            bool animateLabel = _isExpanded && _startupConfigurationComplete && tabChanged && IsSystemAnimationsEnabled();

            foreach (var tab in tabs)
            {
                if (tab == null) continue;
                string tabTag = tab.Tag as string ?? "";
                bool isSelected = tabTag == tag;
                var tabColor = GetModuleAccentColor(tabTag);

                tab.IsChecked = isSelected;
                tab.CornerRadius = new CornerRadius(6);
                tab.Height = 30;
                tab.MinWidth = 30;
                tab.Padding = isSelected ? new Thickness(8, 0, 8, 0) : new Thickness(0);
                tab.BorderThickness = new Thickness(0);
                tab.BorderBrush = transparentBrush;
                // Keep every tab resting background transparent so no opaque boxes stack over/under NavSelectionIndicator.
                tab.Background = transparentBrush;

                if (tab.Content is StackPanel sp && sp.Children.Count >= 2)
                {
                    if (sp.Children[0] is FontIcon icon)
                    {
                        icon.Foreground = GetCachedBrush(tabColor.A, tabColor.R, tabColor.G, tabColor.B);
                        if (isSelected &&
                            _startupConfigurationComplete &&
                            tabChanged &&
                            icon.IsLoaded)
                        {
                            KineticIconAnimator.PlayScaleSpringPop(icon);
                        }
                    }
                    if (sp.Children[1] is TextBlock tb)
                    {
                        tb.Visibility = isSelected ? Visibility.Visible : Visibility.Collapsed;
                        AnimateNavTabLabelReveal(tb, isSelected, animateLabel && tb.IsLoaded);
                    }
                }
            }

            _lastSelectedTabTag = tag;
            UpdateMoreTabsButtonVisualState(tag, expandedLayout.FoldOverflowTabs);

            bool shouldAnimateIndicator = _isExpanded
                && ExpandedContent?.Visibility == Visibility.Visible
                && tabChanged;
            UpdateNavSelectionIndicator(tag, expandedLayout.FoldOverflowTabs, animate: shouldAnimateIndicator);

            if (tag == "Media")
            {
                if (_isExpanded && _mediaHistoryUiDirty)
                {
                    RefreshMediaHistoryUI(recalculateSize: false);
                }
                if (_isExpanded && _currentSession != null)
                {
                    UpdateTimeline(_currentSession);
                }
            }
            else if (tag == "Calendar")
            {
                RefreshCalendarUI();
            }
            else if (tag == "Tasks")
            {
                if (_isExpanded)
                {
                    foreach (var task in _tasksList)
                    {
                        task.RefreshRelativeTime();
                    }
                }
            }
            else if (tag == "System" && _isExpanded)
            {
                _systemMetricsRefreshGate.AdvanceGeneration();
                _metricsCollector.ResetSamples();
                RefreshSystemMetricsUI();
                SyncHardwareSlidersFromSystem();
                RefreshAudioDeviceAndMicUI();
                UpdateBluetoothStatusUI(_cachedBluetoothDevices);
            }
            else if ((tag == "Voice" || tag == "Record") && _isExpanded)
            {
                _ = RefreshMicDevicePickersAsync();
                if (tag == "Voice")
                {
                    EnsureAutocorrectInitialized();
                    SyncAutocorrectUi();
                }
            }
            else if (tag == "Clipboard" && _isExpanded)
            {
                EnsureClipboardThumbnailsLoaded();
            }
            else if (tag == "DataGuard" && _isExpanded)
            {
                _ = RefreshDataGuardAppsAsync();
                SampleAndRenderWifiSession(refreshApps: _isDataGuardWifiView);
                if (_dataGuardController?.CurrentStatus.IsEnabled == true)
                {
                    _ = RefreshDataGuardBlockedEventsAsync();
                }
            }
            else if (tag == "Shelf")
            {
                EnsureShelfHydrated();
                if (_isExpanded)
                {
                    EnsureShelfThumbnailsLoaded();
                }
            }

            SyncAudioWaveformState();
            SyncActiveTimers();
        }

    }
}
