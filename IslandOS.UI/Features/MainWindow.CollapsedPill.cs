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
        // 1. CENTRALIZED COLLAPSED PILL STATE MACHINE (PITCH BLACK, BORDERLESS)
        // ====================================================================
        private CollapsedStatusBadgesState GetCollapsedStatusBadgesState()
        {
            int pendingTasks = _focusUiMode ? 0 : _tasksList.Count(t => !t.IsCompleted);
            bool showRam = _ramAlertEnabled && _isRamHigh;
            bool showDataGuard = _dataGuardController?.CurrentStatus.IsEnabled == true;
            bool showVoicePrompt = _voiceTriggerMode == VoiceTriggerMode.SmartPillPrompt
                && _isExternalTextFocused
                && !_isVoiceListeningActive
                && !_isRecordingActive;
            bool showUpdate = _updateReadyToInstall && !_isRecordingActive;
            bool showPomodoro = _isTimerRunning;
            bool showTasks = pendingTasks > 0;
            bool showMeeting = _activeUpcomingMeeting != null && !_isRecordingActive && !_isVoiceListeningActive;
            bool showKeepAwake = _desktopUtilityController.IsKeepAwakeActive && !_isRecordingActive && !_isVoiceListeningActive;
            bool showMicMuted = _lastMicMuted && !_isRecordingActive && !_isVoiceListeningActive;
            bool showMicPrivacy = _privacyUsageState.IsMicInUse && !_isRecordingActive && !_isVoiceListeningActive;
            bool showCameraPrivacy = _privacyUsageState.IsCameraInUse && !_isRecordingActive && !_isVoiceListeningActive;
            bool showLowBattery = _isLowBatteryBadgeVisible;
            bool showDownload = _latestDownloadSnapshot != null
                && _latestDownloadSnapshot.ShouldShowBadge
                && !_isRecordingActive
                && !_isVoiceListeningActive;

            return new CollapsedStatusBadgesState(
                ShowRamBadge: showRam,
                ShowDataGuardBadge: showDataGuard,
                ShowVoicePromptBadge: showVoicePrompt,
                ShowUpdateBadge: showUpdate,
                ShowPomodoroBadge: showPomodoro,
                ShowTaskBadge: showTasks,
                ShowMeetingBadge: showMeeting,
                ShowKeepAwakeBadge: showKeepAwake,
                ShowMicMutedBadge: showMicMuted,
                ShowMicPrivacyBadge: showMicPrivacy,
                ShowCameraPrivacyBadge: showCameraPrivacy,
                ShowLowBatteryBadge: showLowBattery,
                ShowDownloadBadge: showDownload);
        }

        private void UpdateCollapsedState(bool recalculateSize = true)
        {
            UpdateCollapsedTimeText();

            int pendingTasks = _tasksList.Count(t => !t.IsCompleted);
            CollapsedStatusBadgesState badges = GetCollapsedStatusBadgesState();

            CollapsedTaskIndicator.Visibility = badges.ShowTaskBadge ? Visibility.Visible : Visibility.Collapsed;
            CollapsedTaskCount.Text = pendingTasks.ToString();

            if (badges.ShowPomodoroBadge)
            {
                CollapsedPomodoroIndicator.Visibility = Visibility.Visible;
                int m = _timeRemaining / 60;
                int s = _timeRemaining % 60;
                string timerDisplay = $"{m:D2}:{s:D2}";
                var (pomoGlyph, pomoState) = SemanticCuePolicy.ResolvePomodoroCue(_isBreakPhase);
                var pomoForeground = _isBreakPhase
                    ? GetCachedBrush(0xFF, 0x6E, 0xE7, 0xB7)
                    : GetCachedBrush(0xFF, 0xFB, 0xBF, 0x24);
                CollapsedPomodoroIndicator.Background = _isBreakPhase
                    ? GetCachedBrush(0x33, 0x10, 0xB9, 0x81)
                    : GetCachedBrush(0x33, 0xF5, 0x9E, 0x0B);
                if (CollapsedPomodoroCue != null)
                {
                    CollapsedPomodoroCue.Glyph = pomoGlyph;
                    CollapsedPomodoroCue.ValueText = timerDisplay;
                    CollapsedPomodoroCue.StateIndicator = pomoState;
                    CollapsedPomodoroCue.GlyphForeground = pomoForeground;
                    CollapsedPomodoroCue.ValueForeground = pomoForeground;
                }
                string phaseLabel = _isBreakPhase ? "Break timer" : "Focus timer";
                AutomationProperties.SetName(CollapsedPomodoroIndicator, $"{phaseLabel}: {timerDisplay} remaining. Open Pomodoro module");
            }
            else
            {
                CollapsedPomodoroIndicator.Visibility = Visibility.Collapsed;
            }

            if (badges.ShowRamBadge)
            {
                CollapsedRamIndicator.Visibility = Visibility.Visible;
                RamSeverityInfo ramSeverity = RamSeverityPresentation.Resolve(
                    _latestRamPercent,
                    _ramAlertThreshold,
                    _ramAlertHysteresisPolicy.IsSnoozedForSession);
                AutomationHelper.SetAccessibleName(CollapsedRamIndicator, ramSeverity.CollapsedPillAccessibleName);
                ToolTipService.SetToolTip(CollapsedRamIndicator, ramSeverity.CollapsedPillToolTip);
                bool critical = ramSeverity.Tier == RamSeverityTier.Critical;
                var (_, ramState) = SemanticCuePolicy.ResolveRamCue(_latestRamPercent);
                CollapsedRamIndicator.Background = critical ? _brushCollapsedRamBgCritical : _brushCollapsedRamBgWarning;
                CollapsedRamIndicator.BorderBrush = GetCachedBrush(0, 0, 0, 0);
                if (CollapsedRamCue != null)
                {
                    CollapsedRamCue.Glyph = ramSeverity.CollapsedPillIconGlyph;
                    CollapsedRamCue.ValueText = SemanticCuePolicy.FormatRamBadgeValue(_latestRamPercent);
                    CollapsedRamCue.StateIndicator = ramState;
                    CollapsedRamCue.GlyphForeground = critical ? _brushRamCritical : _brushRamWarning;
                    CollapsedRamCue.ValueForeground = critical ? _brushCollapsedRamTextCritical : _brushCollapsedRamTextWarning;
                }
            }
            else
            {
                CollapsedRamIndicator.Visibility = Visibility.Collapsed;
            }

            if (CollapsedLowBatteryIndicator != null)
            {
                if (badges.ShowLowBatteryBadge)
                {
                    CollapsedLowBatteryIndicator.Visibility = Visibility.Visible;
                    if (CollapsedLowBatteryText != null)
                    {
                        CollapsedLowBatteryText.Text = $"{_latestBatteryPercent}%";
                    }
                    bool criticalBattery = _latestBatteryPercent <= BatteryCuePolicy.CriticalLowBatteryThresholdPercent;
                    CollapsedLowBatteryIndicator.Background = criticalBattery ? _brushCollapsedRamBgCritical : _brushCollapsedRamBgWarning;
                    CollapsedLowBatteryIndicator.BorderBrush = GetCachedBrush(0, 0, 0, 0);
                    if (CollapsedLowBatteryIcon != null)
                    {
                        CollapsedLowBatteryIcon.Foreground = criticalBattery ? _brushRamCritical : _brushRamWarning;
                    }
                    if (CollapsedLowBatteryText != null)
                    {
                        CollapsedLowBatteryText.Foreground = criticalBattery ? _brushCollapsedRamTextCritical : _brushCollapsedRamTextWarning;
                    }
                    string batteryLabel = $"Low battery: {_latestBatteryPercent}% remaining — click to open System";
                    ToolTipService.SetToolTip(CollapsedLowBatteryIndicator, batteryLabel);
                    AutomationProperties.SetName(CollapsedLowBatteryIndicator, batteryLabel);
                }
                else
                {
                    CollapsedLowBatteryIndicator.Visibility = Visibility.Collapsed;
                }
            }

            if (CollapsedDataGuardIndicator != null)
            {
                CollapsedDataGuardIndicator.Visibility = badges.ShowDataGuardBadge
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }

            if (CollapsedVoicePromptBtn != null)
            {
                CollapsedVoicePromptBtn.Visibility = badges.ShowVoicePromptBadge
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }

            if (CollapsedUpdateIndicator != null)
            {
                CollapsedUpdateIndicator.Visibility = badges.ShowUpdateBadge
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }

            ApplyCollapsedDownloadVisuals(badges.ShowDownloadBadge);

            if (CollapsedKeepAwakeIndicator != null)
            {
                if (badges.ShowKeepAwakeBadge)
                {
                    var awakeSnap = _desktopUtilityController.GetKeepAwakeSnapshot();
                    CollapsedKeepAwakeIndicator.Visibility = Visibility.Visible;
                    if (CollapsedKeepAwakeText != null)
                    {
                        CollapsedKeepAwakeText.Text = string.IsNullOrWhiteSpace(awakeSnap.BadgeText)
                            ? "Awake"
                            : awakeSnap.BadgeText;
                    }
                    string awakeLabel = $"Keep Awake {awakeSnap.StatusText} — click to open System";
                    ToolTipService.SetToolTip(CollapsedKeepAwakeIndicator, awakeLabel);
                    AutomationProperties.SetName(CollapsedKeepAwakeIndicator, awakeLabel);
                }
                else
                {
                    CollapsedKeepAwakeIndicator.Visibility = Visibility.Collapsed;
                }
            }

            if (CollapsedMeetingIndicator != null)
            {
                if (badges.ShowMeetingBadge && _activeUpcomingMeeting != null)
                {
                    CollapsedMeetingIndicator.Visibility = Visibility.Visible;
                    int mins = _activeUpcomingMeeting.MinutesRemaining;
                    if (CollapsedMeetingText != null)
                    {
                        CollapsedMeetingText.Text = mins <= 0 ? "Now" : $"{mins}m";
                    }
                    string platformSuffix = string.IsNullOrWhiteSpace(_activeUpcomingMeeting.PlatformTag)
                        ? ""
                        : $" ({_activeUpcomingMeeting.PlatformTag})";
                    string label = mins <= 0
                        ? $"Meeting starting now: {_activeUpcomingMeeting.Title}{platformSuffix}"
                        : $"Meeting in {mins}m: {_activeUpcomingMeeting.Title}{platformSuffix}";
                    ToolTipService.SetToolTip(CollapsedMeetingIndicator, label);
                    AutomationProperties.SetName(CollapsedMeetingIndicator, label);
                }
                else
                {
                    CollapsedMeetingIndicator.Visibility = Visibility.Collapsed;
                }
            }

            if (CollapsedMicMuteIndicator != null)
            {
                CollapsedMicMuteIndicator.Visibility = badges.ShowMicMutedBadge
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }

            if (CollapsedMicPrivacyIndicator != null)
            {
                if (badges.ShowMicPrivacyBadge)
                {
                    CollapsedMicPrivacyIndicator.Visibility = Visibility.Visible;
                    string micLabel = string.IsNullOrWhiteSpace(_privacyUsageState.MicAppName)
                        ? "Microphone in use"
                        : $"Microphone in use by {_privacyUsageState.MicAppName}";
                    ToolTipService.SetToolTip(CollapsedMicPrivacyIndicator, micLabel);
                    AutomationProperties.SetName(CollapsedMicPrivacyIndicator, micLabel);
                }
                else
                {
                    CollapsedMicPrivacyIndicator.Visibility = Visibility.Collapsed;
                }
            }

            if (CollapsedCameraPrivacyIndicator != null)
            {
                if (badges.ShowCameraPrivacyBadge)
                {
                    CollapsedCameraPrivacyIndicator.Visibility = Visibility.Visible;
                    string camLabel = string.IsNullOrWhiteSpace(_privacyUsageState.CameraAppName)
                        ? "Camera in use"
                        : $"Camera in use by {_privacyUsageState.CameraAppName}";
                    ToolTipService.SetToolTip(CollapsedCameraPrivacyIndicator, camLabel);
                    AutomationProperties.SetName(CollapsedCameraPrivacyIndicator, camLabel);
                }
                else
                {
                    CollapsedCameraPrivacyIndicator.Visibility = Visibility.Collapsed;
                }
            }

            if (CollapsedExpandButton != null)
            {
                CollapsedExpandButton.Visibility = _isRecordingActive
                    ? Visibility.Collapsed
                    : Visibility.Visible;
            }

            CollapsedLayerDescriptor descriptor = ResolveCollapsedLayerDescriptor(badges);

            if (!_isExpanded && !descriptor.IsNotificationBanner &&
                NotificationBanner != null && NotificationBanner.Visibility == Visibility.Visible)
            {
                NotificationBanner.Visibility = Visibility.Collapsed;
                ResetContentVisualImmediate(CollapsedContent, 1.0f, 0.0f);
                CollapsedContent.Visibility = Visibility.Visible;
            }

            FrameworkElement activeLayer = GetCollapsedLayerElement(descriptor.Layer);

            if (activeLayer != CollapsedDefaultState && _isIdlePeekActive)
            {
                ExitIdlePeek();
            }

            if (_collapsedLayers != null)
            {
                for (int i = 0; i < _collapsedLayers.Length; i++)
                {
                    FrameworkElement layer = _collapsedLayers[i];
                    if (layer != null)
                    {
                        AnimateLayer(layer, layer == activeLayer, 8);
                    }
                }
            }

            if (CollapsedStatusBadgeRail != null)
            {
                AnimateLayer(CollapsedStatusBadgeRail, descriptor.ShowStatusBadgeRail, 8);
            }

            ApplyShellSurfaceForCurrentMode();

            if (recalculateSize && !_isExpanded && !descriptor.IsNotificationBanner)
            {
                RecalculateTargetSize();
            }

            SyncAudioWaveformState();
            SyncActiveTimers();
        }

        private CollapsedLayerDescriptor ResolveCollapsedLayerDescriptor(CollapsedStatusBadgesState badges)
        {
            return CollapsedLayerResolver.Resolve(
                isRecordingActive: _isRecordingActive && CollapsedRecording != null,
                isVoiceListeningActive: _isVoiceListeningActive && CollapsedVoiceListening != null,
                activeCueKind: _cueCoordinator?.ActiveCueKind,
                isCollapsedTopLineActive: IsCollapsedTopLineActive() && CollapsedTopLine != null,
                isMediaActive: _isMediaActive,
                hasAnyVisibleStatusBadges: badges.HasAnyVisible,
                isAutocorrectBarActive: _autocorrectBarVisible && !_isExpanded && !_isHidden && CollapsedAutocorrectBar != null);
        }

        private FrameworkElement GetCollapsedLayerElement(CollapsedLayerKind layerKind)
        {
            FrameworkElement element = layerKind switch
            {
                CollapsedLayerKind.Recording => CollapsedRecording,
                CollapsedLayerKind.VoiceListening => CollapsedVoiceListening,
                CollapsedLayerKind.OsdHud => CollapsedOsdHud,
                CollapsedLayerKind.DeviceAlert => CollapsedDeviceAlert,
                CollapsedLayerKind.BatteryAlert => CollapsedBattery,
                CollapsedLayerKind.ClipboardChip => CollapsedClipboardChip,
                CollapsedLayerKind.ScreenshotCue => CollapsedScreenshotCue,
                CollapsedLayerKind.AutocorrectBar => CollapsedAutocorrectBar,
                CollapsedLayerKind.TopLine => CollapsedTopLine,
                CollapsedLayerKind.Media => CollapsedMedia,
                _ => CollapsedDefaultState
            };

            return element ?? CollapsedDefaultState;
        }

        private void PreallocateLayerAnimation(FrameworkElement el)
        {
            if (el == null) return;
            _layerShown[el] = el.Visibility == Visibility.Visible;
            if (IsSystemAnimationsEnabled() && !_layerAnimations.ContainsKey(el))
            {
                _layerAnimations[el] = new CachedLayerAnimation(el, _layerShown);
            }
        }

        /// <summary>
        /// GPU-composited fade + vertical slide for collapsed layers / idle peek slides.
        /// Reuses pre-allocated Storyboard, DoubleAnimation, easing, and completion handlers
        /// per element so layer switches allocate zero objects on the UI thread hot path,
        /// and swaps visibility/opacity directly without Storyboard allocation when Windows
        /// reduced motion (UISettings.AnimationsEnabled == false) is active.
        /// </summary>
        private void AnimateLayer(FrameworkElement el, bool show, double offsetY)
        {
            if (el == null) return;
            if (!_layerShown.TryGetValue(el, out bool currentlyShown))
            {
                currentlyShown = el.Visibility == Visibility.Visible;
            }
            if (currentlyShown == show) return;
            _layerShown[el] = show;

            try
            {
                if (!IsSystemAnimationsEnabled())
                {
                    if (_layerAnimations.TryGetValue(el, out CachedLayerAnimation existing))
                    {
                        existing.Storyboard.Stop();
                    }
                    if (el.RenderTransform is TranslateTransform transform)
                    {
                        transform.Y = 0;
                    }
                    el.Opacity = show ? 1 : 0;
                    el.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
                    return;
                }

                if (!_layerAnimations.TryGetValue(el, out CachedLayerAnimation cached))
                {
                    cached = new CachedLayerAnimation(el, _layerShown);
                    _layerAnimations[el] = cached;
                }

                double currentOpacity = el.Opacity;
                cached.Storyboard.Stop();

                var duration = new Duration(TimeSpan.FromMilliseconds(show ? 240 : 160));
                cached.FadeAnimation.From = show ? 0 : currentOpacity;
                cached.FadeAnimation.To = show ? 1 : 0;
                cached.FadeAnimation.Duration = duration;

                cached.SlideAnimation.From = show ? offsetY : 0;
                cached.SlideAnimation.To = show ? 0 : -offsetY;
                cached.SlideAnimation.Duration = duration;
                cached.SlideAnimation.EasingFunction = show ? cached.ShowSlideEase : cached.EaseOut;

                if (show)
                {
                    el.Visibility = Visibility.Visible;
                }

                cached.Storyboard.Begin();
            }
            catch (Exception ex)
            {
                ReportUiCompositionFailure("MainWindow.AnimateLayer failed", ex);
                el.Opacity = show ? 1 : 0;
                el.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        private bool CanPeekIdleMetrics()
        {
            return IdleTimerPolicy.CanPeekIdleMetrics(
                expandOnClick: _expandOnClick,
                showIdleMetrics: _showIdleMetrics,
                isHidden: _isHidden,
                isExpanded: _isExpanded,
                isDraggingWindow: _isDraggingWindow,
                isNotificationShowing: _isNotificationShowing,
                isOsdHudActive: _isOsdHudActive,
                isDeviceAlertActive: _isDeviceAlertActive,
                isBatteryAlertActive: _isBatteryAlertActive,
                isMediaActive: _isMediaActive,
                isRecordingActive: _isRecordingActive,
                isVoiceListeningActive: _isVoiceListeningActive,
                isClipboardChipActive: _cueCoordinator?.ActiveCueKind == EphemeralCueKind.ClipboardChip ||
                                       _cueCoordinator?.ActiveCueKind == EphemeralCueKind.ScreenshotCue,
                isTopLineActive: IsCollapsedTopLineActive());
        }

        private void RefreshIdlePeekMetricsOnDemand()
        {
            if (!_showIdleMetrics || _hardwareMonitorsDisposed) return;

            if (IdleTimerPolicy.ShouldRunIdleRamSampling(
                _isHidden,
                _isExpanded,
                _activeTab,
                _showIdleMetrics,
                _ramAlertEnabled,
                isPeekActive: _isIdlePeekActive))
            {
                try
                {
                    if (_metricsCollector != null)
                    {
                        var ram = _metricsCollector.CollectRamOnly();
                        ApplyRamOnlySnapshot(ram, allowAlerts: false);
                    }
                }
                catch { }
            }

            UpdateBatteryVisuals();
        }

        private void ShowIdleSlide(FrameworkElement target)
        {
            if (target == null || target == _currentIdleSlide) return;

            AnimateLayer(_currentIdleSlide, false, 9);
            AnimateLayer(target, true, 9);
            _currentIdleSlide = target;
        }

        private void EnterIdlePeek(FrameworkElement initialSlide = null)
        {
            if (!CanPeekIdleMetrics()) return;

            if (!_isIdlePeekActive)
            {
                _isIdlePeekActive = true;
                RefreshIdlePeekMetricsOnDemand();
            }

            ShowIdleSlide(initialSlide ?? MetricsSlide);
        }

        private void ExitIdlePeek()
        {
            if (!_isIdlePeekActive && _currentIdleSlide == TimeSlide) return;

            _isIdlePeekActive = false;
            ShowIdleSlide(TimeSlide);
        }

        private void AdvanceIdleCarousel()
        {
            if (!CanPeekIdleMetrics()) return;

            if (!_isIdlePeekActive)
            {
                EnterIdlePeek(MetricsSlide);
                return;
            }

            FrameworkElement next = _currentIdleSlide == MetricsSlide
                ? BatterySlide
                : (_currentIdleSlide == BatterySlide ? BrandSlide : MetricsSlide);
            ShowIdleSlide(next);
        }

    }
}
