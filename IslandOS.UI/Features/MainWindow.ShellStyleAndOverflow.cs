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
        // 12. VOICE TYPING (TINYASR), SIRI-LIKE ASSISTANT, ADAPTIVE TOP LINE & FOCUS UI
        // ====================================================================

        private void InitializeVoiceAndShellTimers()
        {
            if (_tinyAsrService != null || _hardwareMonitorsDisposed) return;

            _tinyAsrService = TinyAsrService.CreateDeferred();
            _tinyAsrService.NoiseCancellationEnabled = _voiceNoiseCancellationEnabled;
            _tinyAsrService.StatusChanged += snap =>
            {
                DispatcherQueue.TryEnqueue(() => UpdateVoiceUi(snap));
            };
            _ = _tinyAsrService.RefreshModelsDownloadedAsync();

            _voicePollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            _voicePollTimer.Tick += VoicePollTimer_Tick;

            _externalTextFocusMonitor = new ExternalTextFocusMonitor();
            _externalTextFocusMonitor.FocusChanged += OnExternalTextFocusChanged;

            _backgroundTrayMonitor = new BackgroundTrayTransitionMonitor();
            _backgroundTrayMonitor.SetMutedApps(_mutedBackgroundTrayApps);
            _backgroundTrayMonitor.BackgroundTrayTransitionDetected += OnBackgroundTrayTransitionDetected;

            _topLineContrastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
            _topLineContrastTimer.Tick += TopLineContrastTimer_Tick;

            _micMeterTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
            _micMeterTimer.Tick += MicMeterTimer_Tick;

            _voiceProfileStore = new VoiceProfileStore(VoiceProfileStore.GetDefaultPath());
            _ = Task.Run(() => _voiceProfileStore.Load()).ContinueWith(t =>
            {
                if (t.IsCompletedSuccessfully && t.Result != null)
                {
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        _voiceProfile = t.Result;
                        RefreshVoicePersonalizeUI();
                    });
                }
            });

            UpdateVoiceUi(_tinyAsrService.GetSnapshot());
            SyncVoiceNoiseCancelUi();
            ApplyShellStyleButtonsUI();
            ApplyFocusUiMode();
            SyncVoiceAndTopLineTimers();
            SyncBackgroundTrayMonitoring();
        }

        private void SyncBackgroundTrayMonitoring()
        {
            if (_hardwareMonitorsDisposed || _backgroundTrayMonitor == null) return;

            bool shouldMonitor = !_isHidden && _internalAlertsEnabled;
            if (shouldMonitor && !_backgroundTrayMonitor.IsRunning)
            {
                _backgroundTrayMonitor.SetMutedApps(_mutedBackgroundTrayApps);
                _backgroundTrayMonitor.Start();
            }
            else if (!shouldMonitor && _backgroundTrayMonitor.IsRunning)
            {
                _backgroundTrayMonitor.Stop();
            }
        }

        private void DisposeBackgroundTrayMonitor()
        {
            try
            {
                if (_backgroundTrayMonitor != null)
                {
                    _backgroundTrayMonitor.BackgroundTrayTransitionDetected -= OnBackgroundTrayTransitionDetected;
                    _backgroundTrayMonitor.Dispose();
                    _backgroundTrayMonitor = null;
                }
            }
            catch { }
        }

        private void OnBackgroundTrayTransitionDetected(object sender, BackgroundTrayTransitionEventArgs e)
        {
            if (e == null || _hardwareMonitorsDisposed) return;

            DispatcherQueue.TryEnqueue(() =>
            {
                if (_hardwareMonitorsDisposed || _cueCoordinator == null) return;

                string exeKey = BackgroundTrayTransitionMonitor.NormalizeExecutableKey(e.ExecutableName);
                bool isMuted = !string.IsNullOrEmpty(exeKey) && _mutedBackgroundTrayApps.Contains(exeKey);

                if (!InternalAlertPolicy.ShouldShowBackgroundTrayCue(
                    internalAlertsEnabled: _internalAlertsEnabled,
                    isExpanded: _isExpanded,
                    isRecordingActive: _isRecordingActive,
                    isVoiceListeningActive: _isVoiceListeningActive,
                    isAppMuted: isMuted))
                {
                    return;
                }

                NotificationBannerAction action = NotificationBannerAction.ForBackgroundTrayApp(
                    e.ProcessId,
                    exeKey,
                    e.DisplayName);

                var payload = new NotificationCuePayload(
                    AppName: "BACKGROUND APP",
                    Title: e.CueText,
                    Body: "Still running after closing its window",
                    Glyph: "\uE7F4",
                    TargetTab: "System",
                    Action: action,
                    SwatchColor: null);

                _cueCoordinator.Submit(new EphemeralCueRequest(
                    Kind: EphemeralCueKind.NotificationBanner,
                    Priority: EphemeralCuePriority.BackgroundTrayCue,
                    CoalesceKey: $"bgtray:{exeKey}",
                    DurationMs: 2600,
                    Payload: payload,
                    IsPassive: true,
                    IsCritical: false,
                    RequeueOnPreempt: true));
            });
        }

        private bool IsCollapsedTopLineActive()
        {
            return IslandLayoutMath.ShouldUseCollapsedTopLine(
                isTopEdgeLineStyle: _collapsedShellStyle == CollapsedShellStyle.TopEdgeLine,
                isExpanded: _isExpanded,
                isNotificationShowing: _isNotificationShowing,
                isRecordingActive: _isRecordingActive,
                isVoiceListeningActive: _isVoiceListeningActive,
                isOsdHudActive: _isOsdHudActive,
                isDeviceAlertActive: _isDeviceAlertActive,
                isBatteryAlertActive: _isBatteryAlertActive,
                isTimerRunning: _isTimerRunning,
                isHighRamWarningActive: _ramAlertEnabled && _isRamHigh,
                isDataGuardActive: _dataGuardController?.CurrentStatus.IsEnabled == true,
                isUpdateReadyToInstall: _updateReadyToInstall,
                isMediaPlaying: _isMediaPlaying,
                isClipboardChipActive: _isClipboardChipActive);
        }

        private LinearGradientBrush GetObsidianShellFillBrush()
        {
            if (_obsidianShellFillBrush != null) return _obsidianShellFillBrush;

            var brush = new LinearGradientBrush
            {
                StartPoint = new Windows.Foundation.Point(0, 0),
                EndPoint = new Windows.Foundation.Point(0, 1)
            };
            brush.GradientStops.Add(new GradientStop { Color = Windows.UI.Color.FromArgb(0xFF, 0x14, 0x16, 0x1B), Offset = 0.0 });
            brush.GradientStops.Add(new GradientStop { Color = Windows.UI.Color.FromArgb(0xFF, 0x0A, 0x0B, 0x0E), Offset = 0.45 });
            brush.GradientStops.Add(new GradientStop { Color = Windows.UI.Color.FromArgb(0xFF, 0x05, 0x06, 0x08), Offset = 1.0 });
            _obsidianShellFillBrush = brush;
            return brush;
        }

        private void ApplyShellSurfaceForCurrentMode()
        {
            if (RootLayout == null || RootBorder == null) return;

            // Keep the fixed transparent canvas root uncolored so only the GPU-clipped shell and ambient shadow render
            RootLayout.Background = GetCachedBrush(0, 0, 0, 0);

            if (IsCollapsedTopLineActive())
            {
                var lineBrush = _topLineIsWhite
                    ? GetCachedBrush(0xF2, 0xFF, 0xFF, 0xFF)
                    : GetCachedBrush(0xEB, 0x09, 0x09, 0x0B);

                RootBorder.Background = lineBrush;
                RootBorder.BorderBrush = GetCachedBrush(0, 0, 0, 0);
                RootBorder.BorderThickness = new Thickness(0);
                if (_shellDropShadow != null)
                {
                    _shellDropShadow.Opacity = 0f;
                }
                if (CollapsedTopLine != null)
                {
                    CollapsedTopLine.Background = lineBrush;
                }
            }
            else
            {
                RootBorder.Background = GetObsidianShellFillBrush();
                RootBorder.BorderBrush = GetCachedBrush(0, 0, 0, 0);
                RootBorder.BorderThickness = new Thickness(0);
                if (_shellDropShadow != null)
                {
                    _shellDropShadow.Opacity = _isHidden ? 0f : 1f;
                }
            }
        }

        private void RequestTopLineBackdropContrastSample()
        {
            if (_hardwareMonitorsDisposed || _isHidden || _hwnd == IntPtr.Zero || !IsCollapsedTopLineActive()) return;

            var monitor = GetActiveMonitorBounds();
            int centerX = _canvasX + (_canvasW / 2);
            int spread = (int)Math.Round(36 * _dpiScale);
            // Sample a few pixels below the 9px top line so we never self-sample our own pixels
            int sampleY = Math.Clamp(_canvasY + (int)Math.Round(15 * _dpiScale), monitor.Y, monitor.Y + Math.Max(1, monitor.Height) - 1);

            Span<int> xs = stackalloc int[3];
            TopLineContrastDebouncePolicy.ComputeSampleXPositions(centerX, spread, monitor.X, monitor.Width, xs);
            int minX = Math.Min(xs[0], Math.Min(xs[1], xs[2]));
            int maxX = Math.Max(xs[0], Math.Max(xs[1], xs[2]));
            int rowWidth = Math.Max(1, (maxX - minX) + 1);
            int offset0 = xs[0] - minX;
            int offset1 = xs[1] - minX;
            int offset2 = xs[2] - minX;

            if (!_topLineContrastSampleGate.TryBeginSample(out long sampleGeneration))
            {
                return;
            }

            _ = Task.Run(() =>
            {
                double avgLum = 0.0;
                bool hasSample = false;
                try
                {
                    byte[] bgraRow = ScreenshotService.CaptureBgraPixels(minX, sampleY, rowWidth, 1);
                    if (bgraRow != null)
                    {
                        hasSample = TopLineContrastHelper.TryComputeRowAverageLuminanceBgra(
                            bgraRow,
                            offset0,
                            offset1,
                            offset2,
                            out avgLum);
                    }
                }
                catch
                {
                    hasSample = false;
                }
                finally
                {
                    _topLineContrastSampleGate.CompleteSample();
                }

                if (!hasSample) return;

                var dispatcher = DispatcherQueue;
                if (dispatcher == null) return;

                dispatcher.TryEnqueue(() =>
                {
                    if (!_topLineContrastSampleGate.ShouldApplyResult(
                        sampleGeneration,
                        _hardwareMonitorsDisposed,
                        _isHidden,
                        IsCollapsedTopLineActive()))
                    {
                        return;
                    }

                    bool nextWhite = TopLineContrastHelper.ShouldUseWhiteLine(avgLum, _topLineIsWhite);
                    if (nextWhite != _topLineIsWhite)
                    {
                        _topLineIsWhite = nextWhite;
                        ApplyShellSurfaceForCurrentMode();
                    }
                });
            });
        }

        private void TopLineContrastTimer_Tick(object sender, object e)
        {
            TopLineContrastDebouncePolicy.ExecuteOneShotTick(
                () => _topLineContrastTimer?.Stop(),
                RequestTopLineBackdropContrastSample);
        }

        private void ScheduleTopLineContrastRefresh()
        {
            if (_topLineContrastTimer == null)
            {
                return;
            }

            TopLineContrastDebouncePolicy.ScheduleOneShotRefresh(
                _hardwareMonitorsDisposed,
                _isHidden,
                IsCollapsedTopLineActive(),
                () => _topLineContrastTimer.Stop(),
                () => _topLineContrastTimer.Start());
        }

        private void OnTopLineWinEvent(
            IntPtr hWinEventHook,
            uint eventType,
            IntPtr hwnd,
            int idObject,
            int idChild,
            uint dwEventThread,
            uint dwmsEventTime)
        {
            try
            {
                if (_hardwareMonitorsDisposed || _isHidden || !IsCollapsedTopLineActive()) return;
                if (eventType != EVENT_SYSTEM_FOREGROUND && eventType != EVENT_SYSTEM_MOVESIZEEND) return;
                if (hwnd == _hwnd) return;
                ScheduleTopLineContrastRefresh();
            }
            catch (Exception ex)
            {
                UiExceptionGuard.LogException("MainWindow.OnTopLineWinEvent failed", ex);
            }
        }

        private void RegisterTopLineWinEventHooks()
        {
            if (_hardwareMonitorsDisposed) return;
            try
            {
                _topLineWinEventProc ??= OnTopLineWinEvent;
                const uint flags = WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS;

                if (_topLineForegroundHook == IntPtr.Zero)
                {
                    _topLineForegroundHook = SetWinEventHook(
                        EVENT_SYSTEM_FOREGROUND,
                        EVENT_SYSTEM_FOREGROUND,
                        IntPtr.Zero,
                        _topLineWinEventProc,
                        0,
                        0,
                        flags);
                }

                if (_topLineMoveSizeHook == IntPtr.Zero)
                {
                    _topLineMoveSizeHook = SetWinEventHook(
                        EVENT_SYSTEM_MOVESIZEEND,
                        EVENT_SYSTEM_MOVESIZEEND,
                        IntPtr.Zero,
                        _topLineWinEventProc,
                        0,
                        0,
                        flags);
                }
            }
            catch
            {
                // Fall back to sampling on shell transitions without throwing if hooks cannot be registered.
            }
        }

        private void UnregisterTopLineWinEventHooks()
        {
            try
            {
                if (_topLineForegroundHook != IntPtr.Zero)
                {
                    UnhookWinEvent(_topLineForegroundHook);
                    _topLineForegroundHook = IntPtr.Zero;
                }
            }
            catch
            {
                _topLineForegroundHook = IntPtr.Zero;
            }

            try
            {
                if (_topLineMoveSizeHook != IntPtr.Zero)
                {
                    UnhookWinEvent(_topLineMoveSizeHook);
                    _topLineMoveSizeHook = IntPtr.Zero;
                }
            }
            catch
            {
                _topLineMoveSizeHook = IntPtr.Zero;
            }
        }

        private void ApplyShellStyleButtonsUI()
        {
            if (ShellStylePillBtn != null) ShellStylePillBtn.IsChecked = _collapsedShellStyle == CollapsedShellStyle.FloatingPill;
            if (ShellStyleNotchBtn != null) ShellStyleNotchBtn.IsChecked = _collapsedShellStyle == CollapsedShellStyle.TopBezelNotch;
            if (ShellStyleLineBtn != null) ShellStyleLineBtn.IsChecked = _collapsedShellStyle == CollapsedShellStyle.TopEdgeLine;
        }

        private void SetCollapsedShellStyle(CollapsedShellStyle style, bool persist = true)
        {
            _collapsedShellStyle = style;
            if (style == CollapsedShellStyle.TopEdgeLine || style == CollapsedShellStyle.TopBezelNotch)
            {
                if (_customOffsetY <= 12) _customOffsetY = 0;
            }
            else
            {
                if (_customOffsetY < 2) _customOffsetY = 8;
            }

            _topLineContrastSampleGate.Invalidate();
            ApplyShellStyleButtonsUI();
            PlaceCanvasWindow();
            UpdateCollapsedState();
            RecalculateTargetSize();
            SyncVoiceAndTopLineTimers();
            if (!_hardwareMonitorsDisposed && !_isHidden && IsCollapsedTopLineActive())
            {
                _topLineContrastTimer?.Stop();
                RequestTopLineBackdropContrastSample();
            }
            if (persist) SaveSettings();
        }

        private void ShellStyle_Click(object sender, RoutedEventArgs e)
        {
            if (sender is RadioButton btn && btn.Tag is string tag &&
                Enum.TryParse<CollapsedShellStyle>(tag, ignoreCase: true, out var style))
            {
                SetCollapsedShellStyle(style, persist: true);
            }
        }

        private void ApplyEffectiveTopNavOverflowVisibility(bool foldOverflowTabs, string activeTab)
        {
            _effectiveFoldOverflowTabs = foldOverflowTabs;
            Visibility secondaryVis = foldOverflowTabs ? Visibility.Collapsed : Visibility.Visible;
            if (CalendarTab != null) CalendarTab.Visibility = secondaryVis;
            if (TasksTab != null) TasksTab.Visibility = secondaryVis;
            if (ClipboardTab != null) ClipboardTab.Visibility = secondaryVis;
            if (ShelfTab != null) ShelfTab.Visibility = secondaryVis;
            if (PomodoroTab != null) PomodoroTab.Visibility = secondaryVis;
            if (TopNavGroupDivider != null) TopNavGroupDivider.Visibility = secondaryVis;
            if (MoreTabsButton != null) MoreTabsButton.Visibility = foldOverflowTabs ? Visibility.Visible : Visibility.Collapsed;

            UpdateMoreTabsButtonVisualState(activeTab, foldOverflowTabs);
        }

        private void ApplyFocusUiMode()
        {
            ExpandedTabLayoutSpec layout = IslandLayoutMath.ResolveExpandedTabLayout(
                _activeTab,
                _focusUiMode,
                isPositionUnlocked: !_isPositionLocked);

            ApplyEffectiveTopNavOverflowVisibility(layout.FoldOverflowTabs, _activeTab);
            UpdateNavSelectionIndicator(_activeTab, layout.FoldOverflowTabs, animate: _isExpanded);
            UpdateCollapsedState();
            RecalculateTargetSize();
        }

        private void UpdateMoreTabsButtonVisualState(string activeTab, bool? foldOverflowTabsOverride = null)
        {
            if (MoreTabCalendarItem != null) MoreTabCalendarItem.IsChecked = string.Equals(activeTab, "Calendar", StringComparison.Ordinal);
            if (MoreTabTasksItem != null) MoreTabTasksItem.IsChecked = string.Equals(activeTab, "Tasks", StringComparison.Ordinal);
            if (MoreTabClipboardItem != null) MoreTabClipboardItem.IsChecked = string.Equals(activeTab, "Clipboard", StringComparison.Ordinal);
            if (MoreTabShelfItem != null) MoreTabShelfItem.IsChecked = string.Equals(activeTab, "Shelf", StringComparison.Ordinal);
            if (MoreTabPomodoroItem != null) MoreTabPomodoroItem.IsChecked = string.Equals(activeTab, "Pomodoro", StringComparison.Ordinal);

            if (MoreTabsButton == null) return;

            bool foldOverflowTabs = foldOverflowTabsOverride ?? _effectiveFoldOverflowTabs;
            OverflowModuleMetadata meta = default;
            bool isOverflowActive = foldOverflowTabs && MoreTabsStateHelper.TryGetOverflowModuleMetadata(activeTab, out meta);
            bool showActivityDot = MoreTabsStateHelper.ShouldShowBackgroundActivityDot(foldOverflowTabs, _isTimerRunning, activeTab);

            if (isOverflowActive)
            {
                var accentColor = GetModuleAccentColor(activeTab);
                var transparentBrush = GetCachedBrush(0, 0, 0, 0);
                MoreTabsButton.Background = transparentBrush;
                MoreTabsButton.BorderBrush = transparentBrush;
                MoreTabsButton.BorderThickness = new Thickness(0);

                if (MoreTabsContentPanel != null) MoreTabsContentPanel.Margin = new Thickness(8, 0, 8, 0);
                if (MoreTabsModuleIcon != null)
                {
                    MoreTabsModuleIcon.Glyph = meta.Glyph;
                    MoreTabsModuleIcon.Foreground = GetCachedBrush(accentColor.A, accentColor.R, accentColor.G, accentColor.B);
                    MoreTabsModuleIcon.Visibility = Visibility.Visible;
                }
                if (MoreTabsActiveLabel != null)
                {
                    MoreTabsActiveLabel.Text = meta.ShortLabel;
                    MoreTabsActiveLabel.Foreground = GetCachedBrush(255, 244, 244, 246);
                    MoreTabsActiveLabel.Visibility = Visibility.Visible;
                }
                if (MoreTabsOverflowIcon != null)
                {
                    MoreTabsOverflowIcon.Glyph = MoreTabsStateHelper.ActiveOverflowChevronGlyph;
                    MoreTabsOverflowIcon.FontSize = 9;
                    MoreTabsOverflowIcon.Foreground = GetCachedBrush(255, 203, 213, 225);
                }
            }
            else
            {
                MoreTabsButton.Background = GetCachedBrush(0, 0, 0, 0);
                MoreTabsButton.BorderBrush = GetCachedBrush(0, 0, 0, 0);
                MoreTabsButton.BorderThickness = new Thickness(0);

                if (MoreTabsContentPanel != null) MoreTabsContentPanel.Margin = new Thickness(0);
                if (MoreTabsModuleIcon != null) MoreTabsModuleIcon.Visibility = Visibility.Collapsed;
                if (MoreTabsActiveLabel != null) MoreTabsActiveLabel.Visibility = Visibility.Collapsed;
                if (MoreTabsOverflowIcon != null)
                {
                    MoreTabsOverflowIcon.Glyph = MoreTabsStateHelper.DefaultMoreGlyph;
                    MoreTabsOverflowIcon.FontSize = 13;
                    MoreTabsOverflowIcon.Foreground = GetCachedBrush(255, 148, 163, 184);
                }
            }

            if (MoreTabsActivityDot != null)
            {
                MoreTabsActivityDot.Visibility = showActivityDot ? Visibility.Visible : Visibility.Collapsed;
            }

            string accessibleName = MoreTabsStateHelper.GetAccessibleName(isOverflowActive, meta.AccessibleLabel, showActivityDot);
            string toolTip = MoreTabsStateHelper.GetToolTip(isOverflowActive, meta.AccessibleLabel, showActivityDot);
            AutomationProperties.SetName(MoreTabsButton, accessibleName);
            ToolTipService.SetToolTip(MoreTabsButton, toolTip);
        }

        private void FocusUiModeToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (_isLoadingSettings || !_isUiInitialized || FocusUiModeToggle == null) return;
            _focusUiMode = FocusUiModeToggle.IsOn;
            ApplyFocusUiMode();
            SaveSettings();
        }

        private void CancelPendingMoreTabsHoverOpen()
        {
            _moreTabsHoverOpenTimer?.Stop();
        }

        private void MoreTabsButton_PointerEntered(object sender, PointerRoutedEventArgs e)
        {
            CancelPendingHoverTabSwitch();
            if (!_isExpanded || _isKeyboardNavigatingTopNav || MoreTabsButton == null || MoreTabsFlyout == null || MoreTabsFlyout.IsOpen) return;
            if ((Environment.TickCount64 - _moreTabsFlyoutClosedTick) <= 250) return;

            _moreTabsHoverOpenTimer?.Stop();
            _moreTabsHoverOpenTimer?.Start();
        }

        private void MoreTabsButton_PointerExited(object sender, PointerRoutedEventArgs e)
        {
            CancelPendingMoreTabsHoverOpen();
            if (MoreTabsFlyout != null && MoreTabsFlyout.IsOpen && _moreTabsOpenedByHover &&
                _moreTabsHoverCloseTimer != null && !_moreTabsHoverCloseTimer.IsEnabled)
            {
                _moreTabsHoverCloseTimer.Start();
            }
        }

        private void MoreTabsButton_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            CancelPendingMoreTabsHoverOpen();
        }

        private void MoreTabsHoverOpenTimer_Tick(object sender, object e)
        {
            try
            {
                _moreTabsHoverOpenTimer?.Stop();
                if (!_isExpanded || _isKeyboardNavigatingTopNav || MoreTabsButton == null || MoreTabsButton.Visibility != Visibility.Visible || MoreTabsFlyout == null || MoreTabsFlyout.IsOpen)
                {
                    return;
                }
                if ((Environment.TickCount64 - _moreTabsFlyoutClosedTick) <= 250) return;

                _moreTabsOpenedByHover = true;
                _moreTabsHoverCloseTimer?.Stop();
                MoreTabsFlyout.ShowAt(MoreTabsButton, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions
                {
                    Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight
                });
            }
            catch (Exception ex)
            {
                UiExceptionGuard.LogException("MainWindow.MoreTabsHoverOpenTimer_Tick failed", ex);
            }
        }

        private void MoreTabsFlyout_Opening(object sender, object e)
        {
            CancelPendingMoreTabsHoverOpen();
            WindowPopup_Opened(sender, e);
            if (_moreTabsOpenedByHover && _moreTabsHoverCloseTimer != null && !_moreTabsHoverCloseTimer.IsEnabled)
            {
                _moreTabsHoverCloseTimer.Start();
            }
        }

        private void MoreTabsFlyout_Closed(object sender, object e)
        {
            CancelPendingMoreTabsHoverOpen();
            _moreTabsHoverCloseTimer?.Stop();
            _moreTabsOpenedByHover = false;
            _moreTabsFlyoutClosedTick = Environment.TickCount64;
            WindowPopup_Closed(sender, e);
        }

        private void MoreTabMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (sender is MenuFlyoutItem item && item.Tag is string tab && !string.IsNullOrWhiteSpace(tab))
            {
                CancelPendingHoverTabSwitch();
                CancelPendingMoreTabsHoverOpen();
                _tabHoverCoordinator.RecordExplicitSwitch(Environment.TickCount64);
                _activeTab = tab;
                SelectTabUI(tab);
                RecalculateTargetSize();
            }
        }

    }
}
