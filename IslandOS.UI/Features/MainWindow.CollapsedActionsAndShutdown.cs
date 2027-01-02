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
        // --- Drag-to-Move (when unlocked in Settings) & Interactive Collapsed Click ---
        private void BeginWindowDrag(UIElement captureElement, PointerRoutedEventArgs e)
        {
            if (_isPositionLocked) return;
            var props = e.GetCurrentPoint(captureElement).Properties;
            if (!props.IsLeftButtonPressed) return;

            CancelPendingHoverExpand(recalculateSize: !_isExpanded);
            ExitIdlePeek();

            if (GetCursorPos(out POINT pt))
            {
                _isDraggingWindow = true;
                UpdateCompositorPassthroughRegions();
                _dragStartCursor = pt;
                _dragStartCanvasX = _canvasX;
                _dragStartCanvasY = _canvasY;
                _dragMovedDistance = 0;
                _dragMonitors = GetConnectedMonitors();
                captureElement.CapturePointer(e.Pointer);
            }
        }

        private void TopNav_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            BeginWindowDrag(TopNav, e);
        }

        private void CollapsedExpandButton_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (!_isPositionLocked)
            {
                BeginWindowDrag(CollapsedContent, e);
            }
        }

        private void CollapsedExpandButton_Click(object sender, RoutedEventArgs e)
        {
            CancelPendingHoverExpand(recalculateSize: false);

            if (_isRecordingActive)
            {
                return;
            }

            if (_suppressNextCollapsedClick)
            {
                _suppressNextCollapsedClick = false;
                return;
            }

            if (!_isExpanded)
            {
                var source = sender is Control ctrl && ctrl.FocusState == FocusState.Keyboard
                    ? IslandActivationSource.KeyboardHotkey
                    : IslandActivationSource.PointerClick;

                ExpandIsland(ResolveCollapsedTargetTab(), source);
            }
        }

        private void IslandDrag_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (!_isDraggingWindow || _appWindow == null) return;
            if (GetCursorPos(out POINT pt))
            {
                int dx = pt.X - _dragStartCursor.X;
                int dy = pt.Y - _dragStartCursor.Y;
                _dragMovedDistance = Math.Max(_dragMovedDistance, Math.Sqrt(dx * dx + dy * dy));

                if (_dragMovedDistance > IslandLayoutMath.GetScaledDragThresholdPx(_dpiScale))
                {
                    var monitors = _dragMonitors != null && _dragMonitors.Count > 0
                        ? _dragMonitors
                        : GetConnectedMonitors();

                    CrossMonitorDragResult drag = IslandLayoutMath.ComputeCrossMonitorDrag(
                        monitors,
                        GetCachedMonitorInfo(),
                        pt.X,
                        pt.Y,
                        _dragStartCanvasX + dx,
                        _dragStartCanvasY + dy,
                        _canvasW,
                        _canvasH,
                        _dpiScale);

                    bool monitorChanged = !string.Equals(drag.ActiveMonitor.Id, _activeMonitorId, StringComparison.OrdinalIgnoreCase);
                    if (monitorChanged)
                    {
                        ApplyActiveMonitorInfo(drag.ActiveMonitor);
                    }

                    if (drag.CanvasX != _canvasX || drag.CanvasY != _canvasY || monitorChanged)
                    {
                        _canvasX = drag.CanvasX;
                        _canvasY = drag.CanvasY;
                        int leftInCanvas = (_canvasW - _windowW) / 2;
                        int topInCanvas = Math.Max(0, (int)Math.Round(_shellTopInsetDip * _dpiScale));
                        _windowX = _canvasX + leftInCanvas;
                        _windowY = _canvasY + topInCanvas;

                        _customOffsetX = drag.OffsetX;
                        _customOffsetY = drag.OffsetY + _shellTopInsetDip;

                        _appWindow.Move(new Windows.Graphics.PointInt32(_canvasX, _canvasY));
                        UpdatePositionCoordsLabel();
                    }
                }
            }
        }

        private void IslandDrag_PointerReleased(object sender, PointerRoutedEventArgs e)
        {
            if (!_isDraggingWindow) return;
            bool wasClick = _dragMovedDistance <= IslandLayoutMath.GetScaledClickThresholdPx(_dpiScale);
            _isDraggingWindow = false;
            _dragMonitors = null;
            try { (sender as UIElement)?.ReleasePointerCapture(e.Pointer); } catch { }

            if (!wasClick)
            {
                if (ReferenceEquals(sender, CollapsedContent)) _suppressNextCollapsedClick = true;
                if (!string.IsNullOrWhiteSpace(_activeMonitorId))
                {
                    _targetMonitorId = _activeMonitorId;
                }
                var monitors = GetConnectedMonitors();
                SyncDisplayMonitorSelector(monitors);
                double currentScale = GetDpiScale();
                if (Math.Abs(currentScale - _dpiScale) > 0.001)
                {
                    PlaceCanvasWindow(dpiScaleOverride: currentScale);
                }
                else
                {
                    UpdateCompositorPassthroughRegions();
                }
                SaveSettings();
            }
            else if (ReferenceEquals(sender, CollapsedContent) && !_isExpanded)
            {
                UpdateCompositorPassthroughRegions();
                _suppressNextCollapsedClick = true;
                ExpandIsland(ResolveCollapsedTargetTab());
            }
            else
            {
                UpdateCompositorPassthroughRegions();
            }
        }

        private void CollapsedRamIndicator_Click(object sender, RoutedEventArgs e)
        {
            ExpandIsland("System");
        }

        private void CollapsedLowBatteryIndicator_Click(object sender, RoutedEventArgs e)
        {
            ExpandIsland("System");
        }

        private void ToggleRamAlertSnooze_Click(object sender, RoutedEventArgs e)
        {
            if (_ramAlertHysteresisPolicy.IsSnoozedForSession)
            {
                _ramAlertHysteresisPolicy.ResetSnooze();
            }
            else
            {
                _ramAlertHysteresisPolicy.SnoozeForSession();
            }

            UpdateRamSnoozeUi();
            UpdateCollapsedState(recalculateSize: false);
        }

        private void UpdateRamSnoozeUi()
        {
            bool snoozed = _ramAlertHysteresisPolicy.IsSnoozedForSession;
            if (CollapsedRamSnoozeMenuItem != null)
            {
                CollapsedRamSnoozeMenuItem.Text = snoozed
                    ? "Resume RAM popups"
                    : "Snooze RAM popups this session";
            }

            if (CollapsedRamIndicator != null)
            {
                RamSeverityInfo ramSeverity = RamSeverityPresentation.Resolve(
                    _latestRamPercent,
                    _ramAlertThreshold,
                    snoozed);
                ToolTipService.SetToolTip(CollapsedRamIndicator, ramSeverity.CollapsedPillToolTip);
            }

            if (SysRamSnoozeBtn != null)
            {
                SysRamSnoozeBtn.Visibility = _ramAlertEnabled ? Visibility.Visible : Visibility.Collapsed;
                SysRamSnoozeBtn.Background = snoozed ? _brushCollapsedRamBgWarning : GetCachedBrush(0xFF, 0x1E, 0x20, 0x26);
                SysRamSnoozeBtn.BorderBrush = GetCachedBrush(0, 0, 0, 0);
                string tooltip = snoozed
                    ? "RAM alert popups snoozed for this session — click to resume"
                    : "Snooze RAM alert popups for this session";
                ToolTipService.SetToolTip(SysRamSnoozeBtn, tooltip);
                AutomationProperties.SetName(SysRamSnoozeBtn, tooltip);
            }

            if (SysRamSnoozeIcon != null)
            {
                SysRamSnoozeIcon.Glyph = snoozed ? "\uE7ED" : "\uEA8F";
                SysRamSnoozeIcon.Foreground = snoozed ? _brushRamWarning : GetCachedBrush(0xFF, 0x94, 0xA3, 0xB8);
            }
        }

        private void CollapsedMicMuteIndicator_Click(object sender, RoutedEventArgs e)
        {
            ExpandIsland("System");
        }

        private void CollapsedDataGuardIndicator_Click(object sender, RoutedEventArgs e)
        {
            ExpandIsland("DataGuard");
        }

        private void CollapsedUpdateIndicator_Click(object sender, RoutedEventArgs e)
        {
            if (_isRecordingActive) return;
            ExpandIsland("Settings");
        }

        private void CollapsedDownloadIndicator_Click(object sender, RoutedEventArgs e)
        {
            if (_isRecordingActive) return;
            var snap = _latestDownloadSnapshot;
            var item = snap?.PrimaryDownload;
            if (item == null)
            {
                return;
            }

            if (item.Source == DownloadSource.Browser)
            {
                if (snap.State == DownloadVisualState.Completed && !string.IsNullOrWhiteSpace(item.FinalFilePath))
                {
                    SyncDownloadActionFlyoutItems(item);
                    if (CollapsedDownloadActionFlyout != null)
                    {
                        _pendingDownloadFlyoutItem = item;
                        CollapsedDownloadActionFlyout.ShowAt(CollapsedDownloadIndicator);
                    }
                    return;
                }

                string downloadsDir = _downloadsWatcherService?.WatchedDirectory
                    ?? KnownFolderResolver.TryGetDownloadsFolderPath();
                if (!string.IsNullOrWhiteSpace(downloadsDir) && Directory.Exists(downloadsDir))
                {
                    ProcessLauncher.TryStartShell(downloadsDir);
                }
                return;
            }

            if (snap.State == DownloadVisualState.Completed || snap.State == DownloadVisualState.Failed)
            {
                _unifiedDownloadFeed?.DismissCompletionCue();
            }

            if (!string.IsNullOrWhiteSpace(item.TargetTab))
            {
                ExpandIsland(item.TargetTab);
            }
        }

        private void SyncDownloadActionFlyoutItems(UnifiedDownloadItem item)
        {
            bool hasFile = item != null
                && item.Source == DownloadSource.Browser
                && !string.IsNullOrWhiteSpace(item.FinalFilePath)
                && File.Exists(item.FinalFilePath);

            if (CollapsedDownloadOpenFileMenuItem != null)
            {
                CollapsedDownloadOpenFileMenuItem.IsEnabled = hasFile;
            }
            if (CollapsedDownloadAddToShelfMenuItem != null)
            {
                CollapsedDownloadAddToShelfMenuItem.IsEnabled = hasFile;
            }
            if (CollapsedDownloadRevealMenuItem != null)
            {
                CollapsedDownloadRevealMenuItem.IsEnabled = hasFile;
            }
        }

        private void CollapsedDownloadActionFlyout_Opening(object sender, object e)
        {
            _downloadFlyoutGeneration++;
            _capturedDownloadFlyoutItem = _pendingDownloadFlyoutItem ?? _latestDownloadSnapshot?.PrimaryDownload;
            _pendingDownloadFlyoutItem = null;
            SyncDownloadActionFlyoutItems(_capturedDownloadFlyoutItem);
            _unifiedDownloadFeed?.PauseCompletionExpiry();
            WindowPopup_Opened(sender, e);
        }

        private void CollapsedDownloadActionFlyout_Closed(object sender, object e)
        {
            long closedGeneration = _downloadFlyoutGeneration;
            _unifiedDownloadFeed?.ResumeCompletionExpiry();
            WindowPopup_Closed(sender, e);
            DispatcherQueue?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (_downloadFlyoutGeneration == closedGeneration)
                {
                    _capturedDownloadFlyoutItem = null;
                }
            });
        }

        private UnifiedDownloadItem ConsumeCapturedDownloadFlyoutItem()
        {
            UnifiedDownloadItem item = _capturedDownloadFlyoutItem ?? _latestDownloadSnapshot?.PrimaryDownload;
            _capturedDownloadFlyoutItem = null;
            return item;
        }

        private void CollapsedDownloadOpenFile_Click(object sender, RoutedEventArgs e)
        {
            var item = ConsumeCapturedDownloadFlyoutItem();
            if (item == null || string.IsNullOrWhiteSpace(item.FinalFilePath) || !File.Exists(item.FinalFilePath))
            {
                return;
            }

            ProcessLauncher.TryStartShell(item.FinalFilePath);
            _unifiedDownloadFeed?.DismissCompletionCue();
        }

        private void CollapsedDownloadAddToShelf_Click(object sender, RoutedEventArgs e)
        {
            var item = ConsumeCapturedDownloadFlyoutItem();
            if (item == null || string.IsNullOrWhiteSpace(item.FinalFilePath) || !File.Exists(item.FinalFilePath))
            {
                return;
            }

            string displayTitle = string.IsNullOrWhiteSpace(item.Title)
                ? Path.GetFileName(item.FinalFilePath)
                : item.Title;

            if (!_storeHydration.IsHydrated(SecondaryStoreKind.Shelf))
            {
                _ = AddDownloadedFileToShelfAfterHydrationAsync(item.FinalFilePath, displayTitle);
                return;
            }

            EnsureShelfHydrated();
            var added = _shelfController.AddFiles(new[] { item.FinalFilePath });
            if (added.Count > 0)
            {
                SaveShelf();
                UpdateShelfHeaderAndSize();
                _accessibilityAnnouncer?.AnnounceStatus(
                    $"Added {displayTitle} to Shelf",
                    UnifiedDownloadFeed.DownloadAnnouncementActivityId,
                    actionCompleted: true);
                _unifiedDownloadFeed?.DismissCompletionCue();
                ShowNotificationBanner(
                    "SHELF",
                    "Added to Shelf",
                    $"{displayTitle} — click to open Shelf",
                    "\uE8F1",
                    targetTab: "Shelf",
                    isPassive: false);
            }
            else
            {
                _accessibilityAnnouncer?.AnnounceStatus(
                    $"{displayTitle} is already on Shelf",
                    UnifiedDownloadFeed.DownloadAnnouncementActivityId,
                    actionCompleted: true);
                _unifiedDownloadFeed?.DismissCompletionCue();
                ShowNotificationBanner(
                    "SHELF",
                    "Already on Shelf",
                    $"{displayTitle} — click to open Shelf",
                    "\uE8F1",
                    targetTab: "Shelf",
                    isPassive: false);
            }
        }

        private async Task AddDownloadedFileToShelfAfterHydrationAsync(string finalFilePath, string displayTitle)
        {
            try
            {
                await EnsureShelfStoreHydratedAsync();
                await EnqueueOnUiThreadAsync(() =>
                {
                    if (_shutdownResourcesDisposed || string.IsNullOrWhiteSpace(finalFilePath) || !File.Exists(finalFilePath))
                    {
                        return;
                    }

                    EnsureShelfHydrated();
                    var added = _shelfController.AddFiles(new[] { finalFilePath });
                    if (added.Count > 0)
                    {
                        SaveShelf();
                        UpdateShelfHeaderAndSize();
                        _accessibilityAnnouncer?.AnnounceStatus(
                            $"Added {displayTitle} to Shelf",
                            UnifiedDownloadFeed.DownloadAnnouncementActivityId,
                            actionCompleted: true);
                        _unifiedDownloadFeed?.DismissCompletionCue();
                        ShowNotificationBanner(
                            "SHELF",
                            "Added to Shelf",
                            $"{displayTitle} — click to open Shelf",
                            "\uE8F1",
                            targetTab: "Shelf",
                            isPassive: false);
                    }
                    else
                    {
                        _accessibilityAnnouncer?.AnnounceStatus(
                            $"{displayTitle} is already on Shelf",
                            UnifiedDownloadFeed.DownloadAnnouncementActivityId,
                            actionCompleted: true);
                        _unifiedDownloadFeed?.DismissCompletionCue();
                        ShowNotificationBanner(
                            "SHELF",
                            "Already on Shelf",
                            $"{displayTitle} — click to open Shelf",
                            "\uE8F1",
                            targetTab: "Shelf",
                            isPassive: false);
                    }
                });
            }
            catch { }
        }

        private void CollapsedDownloadReveal_Click(object sender, RoutedEventArgs e)
        {
            var item = ConsumeCapturedDownloadFlyoutItem();
            if (item == null || string.IsNullOrWhiteSpace(item.FinalFilePath) || !File.Exists(item.FinalFilePath))
            {
                return;
            }

            string args = ShelfFileActionService.BuildExplorerSelectArguments(item.FinalFilePath);
            if (!string.IsNullOrWhiteSpace(args))
            {
                ProcessLauncher.TryStartShell("explorer.exe", args);
            }
            _unifiedDownloadFeed?.DismissCompletionCue();
        }

        private void CollapsedDownloadDismiss_Click(object sender, RoutedEventArgs e)
        {
            _capturedDownloadFlyoutItem = null;
            _unifiedDownloadFeed?.DismissCompletionCue();
        }

        private void CollapsedKeepAwakeIndicator_Click(object sender, RoutedEventArgs e)
        {
            ExpandIsland("System");
        }

        private void CollapsedPomodoroIndicator_Click(object sender, RoutedEventArgs e)
        {
            ExpandIsland("Pomodoro");
        }

        private void CollapsedTaskIndicator_Click(object sender, RoutedEventArgs e)
        {
            ExpandIsland("Tasks");
        }

        private void CollapsedMeetingIndicator_Click(object sender, RoutedEventArgs e)
        {
            var meeting = _activeUpcomingMeeting;
            if (meeting != null && CalendarMeetingHelper.TryParseAllowedMeetingUri(meeting.MeetingUrl, out Uri uri))
            {
                RunUiAction(nameof(CollapsedMeetingIndicator_Click), async () =>
                {
                    try
                    {
                        await Launcher.LaunchUriAsync(uri);
                    }
                    catch
                    {
                        ExpandIsland("Calendar");
                    }
                });
                return;
            }

            ExpandIsland("Calendar");
        }

        private void CollapsedContent_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
        {
            if (_isExpanded) return;
            int delta = e.GetCurrentPoint(CollapsedContent).Properties.MouseWheelDelta;
            int step = delta > 0 ? 4 : -4;

            if (_isOsdHudActive && _activeOsdMode == "Brightness")
            {
                int next = Math.Clamp((_lastBrightnessPercent < 0 ? 50 : _lastBrightnessPercent) + step, 0, 100);
                _lastBrightnessPercent = next;
                ShowOsdHud("Brightness", next, false);
                SyncBrightnessSliderUI(next);
                QueueBrightnessWrite(next);
                e.Handled = true;
            }
            else if (!_isOsdHudActive && CanPeekIdleMetrics())
            {
                AdvanceIdleCarousel();
                e.Handled = true;
            }
            else if (_isOsdHudActive || _expandOnClick)
            {
                int cur = _lastVolumePercent < 0 ? 50 : _lastVolumePercent;
                int next = Math.Clamp(cur + step, 0, 100);
                if (AudioVolumeController.TrySetVolume(next))
                {
                    _lastVolumePercent = next;
                    _lastVolumeMuted = false;
                    ShowOsdHud("Volume", next, false);
                    SyncVolumeSliderUI(next, false);
                }
                e.Handled = true;
            }
        }

        private void OsdHudSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
        {
            if (_suppressOsdSlider || !_isOsdHudActive) return;
            int pct = (int)Math.Clamp(Math.Round(e.NewValue), 0, 100);

            if (_activeOsdMode == "Volume")
            {
                if (AudioVolumeController.TrySetVolume(pct))
                {
                    _lastVolumePercent = pct;
                    _lastVolumeMuted = false;
                    ShowOsdHud("Volume", pct, false);
                    SyncVolumeSliderUI(pct, false);
                }
            }
            else if (_activeOsdMode == "Brightness")
            {
                _lastBrightnessPercent = pct;
                ShowOsdHud("Brightness", pct, false);
                SyncBrightnessSliderUI(pct);
                QueueBrightnessWrite(pct);
            }
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            bool isKeyboard = sender is Control ctrl && ctrl.FocusState == FocusState.Keyboard;
            CollapseIsland(restorePreviousFocus: isKeyboard);
        }

        private static void ToggleIslandVisibility(object parameter)
        {
            if (_instance == null) return;
            _instance.CancelPendingHoverExpand(recalculateSize: false);
            var activationSource = parameter is IslandActivationSource src
                ? src
                : IslandActivationSource.PointerClick;

            if (_instance._isHidden)
            {
                _instance._isHidden = false;
                _instance._appWindow.Show(false);
                _instance.ExpandIsland(_instance.ResolveCollapsedTargetTab(), activationSource);
                _instance.SyncAudioWaveformState();
            }
            else
            {
                if (!_instance._isExpanded)
                {
                    _instance.ExpandIsland(_instance.ResolveCollapsedTargetTab(), activationSource);
                }
                else
                {
                    _instance.CollapseIsland(restorePreviousFocus: activationSource == IslandActivationSource.KeyboardHotkey);
                }
            }
        }

        private void ShowIsland_Click(object sender, RoutedEventArgs e)
        {
            ToggleIslandVisibility(IslandActivationSource.PointerClick);
        }

        private async Task ShutdownDataGuardBeforeExitAsync()
        {
            var controller = _dataGuardController;
            if (controller == null) return;

            try
            {
                controller.StatusChanged -= OnDataGuardStatusChanged;
                Task disableTask = controller.DisableAsync();
                Task completed = await Task.WhenAny(disableTask, Task.Delay(TimeSpan.FromSeconds(2)));
                if (completed == disableTask)
                {
                    await disableTask;
                }
                else
                {
                    _ = disableTask.ContinueWith(
                        static t => _ = t.Exception,
                        TaskContinuationOptions.OnlyOnFaulted);
                }
            }
            catch { }
        }

        private void ExitApp_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(ExitApp_Click), async () =>
            {
                if (_isExiting) return;
                _isExiting = true;
                EndHotkeyCapture(demoteFocus: false);
                _hotkeyManager.UnregisterAll();
                await ShellLifecycleCoordinator.ExecuteAppExitSequenceAsync(
                    shutdownDataGuardAsync: ShutdownDataGuardBeforeExitAsync,
                    cleanupHardwareMonitors: CleanupHardwareMonitors,
                    flushAndDisposeResourcesAsync: FlushAndDisposeShutdownResourcesAsync,
                    exitApplication: () => Application.Current.Exit());
            });
        }

        private void MainWindow_Closed(object sender, WindowEventArgs args)
        {
            try
            {
                EndHotkeyCapture(demoteFocus: false);
            }
            finally
            {
                _hotkeyCaptureHook?.Dispose();
            }
            _accessibilityAnnouncer?.Dispose();
            CleanupHardwareMonitors();
            FlushAndDisposeShutdownResources();
        }

        private async Task FlushAndDisposeShutdownResourcesAsync()
        {
            if (_shutdownResourcesDisposed) return;
            _shutdownResourcesDisposed = true;

            try
            {
                await _jsonStore.FlushAllAsync(TimeSpan.FromSeconds(3));
            }
            catch { }

            DisposeShutdownResources();
        }

        private void FlushAndDisposeShutdownResources()
        {
            if (_shutdownResourcesDisposed) return;
            _shutdownResourcesDisposed = true;

            try
            {
                if (_shellVisual != null)
                {
                    _shellVisual.Clip = null;
                    _shellVisual = null;
                }
                if (ShellShadowHost != null)
                {
                    ElementCompositionPreview.SetElementChildVisual(ShellShadowHost, null);
                }
                _shellShadowVisual?.Dispose();
                _shellShadowVisual = null;
                _shellDropShadow?.Dispose();
                _shellDropShadow = null;
                _shellShadowMaskBrush?.Dispose();
                _shellShadowMaskBrush = null;
                _shellShadowMaskSurface?.Dispose();
                _shellShadowMaskSurface = null;
                _shellShadowMaskVisual?.Dispose();
                _shellShadowMaskVisual = null;
                _shellShadowMaskShape?.Dispose();
                _shellShadowMaskShape = null;
                _shellShadowMaskFillBrush?.Dispose();
                _shellShadowMaskFillBrush = null;
                _shellClip?.Dispose();
                _shellClip = null;
                _shellPathClipGeometry?.Dispose();
                _shellPathClipGeometry = null;
                _shellClipGeometry?.Dispose();
                _shellClipGeometry = null;
                _bezelNotchPathBuilder?.Dispose();
                _bezelNotchPathBuilder = null;
            }
            catch { }
            try
            {
                _jsonStore.FlushAll(TimeSpan.FromSeconds(3));
            }
            catch { }

            DisposeShutdownResources();
        }

        private void DisposeShutdownResources()
        {
            try { _shelfThumbnailLoader?.Dispose(); } catch { }
            try { TrayIcon?.Dispose(); } catch { }
            try { _jsonStore?.Dispose(); } catch { }
        }

    }
}
