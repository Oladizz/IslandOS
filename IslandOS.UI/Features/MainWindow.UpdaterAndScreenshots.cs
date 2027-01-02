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
        // 11. AUTO-UPDATER UI INTEGRATION
        // ====================================================================
        private void InitializeAppUpdater()
        {
            try
            {
                _appUpdateService = AppUpdateService.CreateDeferredInstallCheck();
                _appUpdateService.AutoUpdateEnabled = _autoUpdateEnabled;
                _appUpdateService.IsDataGuardActive = () => _dataGuardController?.CurrentStatus.IsEnabled == true;
                _appUpdateService.StatusChanged += OnAppUpdateStatusChanged;
                ApplyUpdateStatusToUI(_appUpdateService.CurrentStatus, announce: false);
                _appUpdateService.StartBackgroundChecks();
            }
            catch { }
        }

        private void OnAppUpdateStatusChanged(UpdateStatusSnapshot snapshot)
        {
            if (snapshot == null) return;
            DispatcherQueue.TryEnqueue(() => ApplyUpdateStatusToUI(snapshot));
        }

        private void ApplyUpdateStatusToUI(UpdateStatusSnapshot snapshot, bool announce = true)
        {
            if (snapshot == null) return;

            _unifiedDownloadFeed?.ReportAppUpdateStatus(snapshot);

            bool ready = snapshot.Stage == UpdateStage.ReadyToInstall;
            bool portableNotice = snapshot.Stage == UpdateStage.PortableNotifyOnly;
            bool failed = snapshot.Stage == UpdateStage.Failed;
            bool wasReady = _updateReadyToInstall;
            _updateReadyToInstall = ready;

            string updateStatusMessage = string.IsNullOrWhiteSpace(snapshot.Message)
                ? $"v{snapshot.CurrentVersion}"
                : snapshot.Message;
            if (UpdateStatusText != null)
            {
                UpdateStatusText.Text = updateStatusMessage;
            }

            if (CheckUpdateBtn != null)
            {
                CheckUpdateBtn.IsEnabled = snapshot.Stage != UpdateStage.Checking &&
                                           snapshot.Stage != UpdateStage.Downloading &&
                                           snapshot.Stage != UpdateStage.Installing;
            }

            if (InstallUpdateBtn != null)
            {
                if (ready)
                {
                    InstallUpdateBtn.Content = "Restart & Update";
                    InstallUpdateBtn.Visibility = Visibility.Visible;
                }
                else if (portableNotice || failed)
                {
                    InstallUpdateBtn.Content = "Open Releases";
                    InstallUpdateBtn.Visibility = Visibility.Visible;
                }
                else
                {
                    InstallUpdateBtn.Visibility = Visibility.Collapsed;
                }
            }

            if (ready != wasReady)
            {
                UpdateCollapsedState();
            }

            bool bannerTriggered = false;
            if (ready && !_updateBannerShown && !_isRecordingActive)
            {
                _updateBannerShown = true;
                bannerTriggered = true;
                ShowNotificationBanner(
                    "UPDATE READY",
                    $"IslandOS v{snapshot.AvailableVersion} downloaded",
                    "Click Update in pill or Settings to restart & install",
                    "\uE896",
                    "Settings");
            }

            if (!string.Equals(updateStatusMessage, _lastAnnouncedUpdateStatus, StringComparison.Ordinal))
            {
                bool hadPrevious = _lastAnnouncedUpdateStatus != null;
                _lastAnnouncedUpdateStatus = updateStatusMessage;
                if (announce && hadPrevious && !bannerTriggered)
                {
                    if (failed)
                    {
                        _accessibilityAnnouncer?.AnnounceAlert(updateStatusMessage, "islandos-update-status");
                    }
                    else
                    {
                        _accessibilityAnnouncer?.AnnounceStatus(updateStatusMessage, "islandos-update-status");
                    }
                }
            }
        }

        private void InitializeDownloadsWatcher()
        {
            try
            {
                if (_unifiedDownloadFeed == null)
                {
                    _unifiedDownloadFeed = new UnifiedDownloadFeed();
                    _unifiedDownloadFeed.StateChanged += OnUnifiedDownloadStateChanged;
                }

                if (_downloadsWatcherService == null)
                {
                    _downloadsWatcherService = new DownloadsWatcherService();
                    _downloadsWatcherService.SnapshotChanged += OnBrowserDownloadsSnapshotChanged;
                }

                if (_watchDownloadsFolder)
                {
                    _downloadsWatcherService.Start();
                }

                if (_appUpdateService != null)
                {
                    _unifiedDownloadFeed.ReportAppUpdateStatus(_appUpdateService.CurrentStatus);
                }

                if (_tinyAsrService != null)
                {
                    _unifiedDownloadFeed.ReportTinyAsrStatus(_tinyAsrService.GetSnapshot());
                }
            }
            catch { }
        }

        private void InitializeScreenshotCueMonitor()
        {
            try
            {
                if (_screenshotCueMonitor == null)
                {
                    _screenshotCueMonitor = new ScreenshotCueMonitor();
                    _screenshotCueMonitor.ScreenshotDetected += OnScreenshotFolderFileDetected;
                }

                _screenshotCueMonitor.Start();
            }
            catch { }
        }

        private void OnScreenshotFolderFileDetected(object sender, ScreenshotDetectedEventArgs e)
        {
            if (e == null || string.IsNullOrWhiteSpace(e.FilePath) || _hardwareMonitorsDisposed)
            {
                return;
            }

            _ = ShowScreenshotCueFromFileAsync(e.FilePath, e.Source);
        }

        private async Task ShowScreenshotCueFromFileAsync(string filePath, ScreenshotCueSource source)
        {
            if (string.IsNullOrWhiteSpace(filePath) || _hardwareMonitorsDisposed)
            {
                return;
            }

            var outcome = _screenshotCueDeduplicator.Evaluate(source, filePath);
            if (outcome == ScreenshotCueDeduplicationOutcome.Suppress)
            {
                return;
            }

            if (outcome == ScreenshotCueDeduplicationOutcome.UpgradeExistingFile)
            {
                DispatcherQueue?.TryEnqueue(() =>
                {
                    if (_isScreenshotCueActive && !_hardwareMonitorsDisposed)
                    {
                        _activeScreenshotFilePath = filePath;
                        _pendingScreenshotPersistTask = null;
                    }
                });
                return;
            }

            long cueGeneration = Interlocked.Increment(ref _screenshotCueGeneration);
            Windows.Graphics.Imaging.SoftwareBitmap thumbBitmap = await Task.Run(
                () => DecodeDownscaledThumbnailFromFileAsync(filePath)).ConfigureAwait(false);

            DispatcherQueue?.TryEnqueue(() =>
            {
                if (_hardwareMonitorsDisposed)
                {
                    try { thumbBitmap?.Dispose(); } catch { }
                    return;
                }

                SubmitScreenshotCueOnUi(
                    filePath: filePath,
                    source: source,
                    thumbnailBitmap: thumbBitmap,
                    pendingFilePathTask: null,
                    generation: cueGeneration);
            });
        }

        private void PresentScreenshotCue(
            string filePath,
            ScreenshotCueSource source,
            Windows.Graphics.Imaging.SoftwareBitmap thumbnailBitmap,
            Task<string> pendingFilePathTask,
            long generation)
        {
            if (_hardwareMonitorsDisposed)
            {
                try { thumbnailBitmap?.Dispose(); } catch { }
                return;
            }

            var outcome = _screenshotCueDeduplicator.Evaluate(source, filePath);
            if (outcome == ScreenshotCueDeduplicationOutcome.Suppress)
            {
                try { thumbnailBitmap?.Dispose(); } catch { }
                return;
            }

            SubmitScreenshotCueOnUi(filePath, source, thumbnailBitmap, pendingFilePathTask, generation);
        }

        private void SubmitScreenshotCueOnUi(
            string filePath,
            ScreenshotCueSource source,
            Windows.Graphics.Imaging.SoftwareBitmap thumbnailBitmap,
            Task<string> pendingFilePathTask,
            long generation)
        {
            if (!_internalAlertsEnabled || _isExpanded || _isRecordingActive || _isVoiceListeningActive || _cueCoordinator == null)
            {
                try { thumbnailBitmap?.Dispose(); } catch { }
                return;
            }

            var result = _cueCoordinator.Submit(new EphemeralCueRequest(
                Kind: EphemeralCueKind.ScreenshotCue,
                Priority: EphemeralCuePriority.ScreenshotCue,
                CoalesceKey: "screenshot-cue",
                DurationMs: 2500,
                Payload: new ScreenshotCuePayload(filePath, source, thumbnailBitmap, pendingFilePathTask, generation),
                IsPassive: true,
                IsCritical: false,
                RequeueOnPreempt: false,
                MaxQueueAgeMs: 5000));

            if (result != EphemeralCueSubmissionResult.Presented && result != EphemeralCueSubmissionResult.CoalescedActive)
            {
                try { thumbnailBitmap?.Dispose(); } catch { }
            }
        }

        private static async Task<Windows.Graphics.Imaging.SoftwareBitmap> DecodeDownscaledThumbnailFromFileAsync(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath)) return null;
            try
            {
                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var ras = fs.AsRandomAccessStream();
                var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(ras).AsTask().ConfigureAwait(false);
                return await DecodeDownscaledThumbnailFromDecoderAsync(decoder).ConfigureAwait(false);
            }
            catch
            {
                return null;
            }
        }

        private static async Task<Windows.Graphics.Imaging.SoftwareBitmap> DecodeDownscaledThumbnailFromDecoderAsync(
            Windows.Graphics.Imaging.BitmapDecoder decoder)
        {
            if (decoder == null || decoder.PixelWidth == 0 || decoder.PixelHeight == 0)
            {
                return null;
            }

            try
            {
                var (targetW, targetH) = ScreenshotCueAttribution.ComputeThumbnailDimensions(
                    decoder.PixelWidth,
                    decoder.PixelHeight);

                var transform = new Windows.Graphics.Imaging.BitmapTransform
                {
                    ScaledWidth = targetW,
                    ScaledHeight = targetH,
                    InterpolationMode = Windows.Graphics.Imaging.BitmapInterpolationMode.Fant
                };

                return await decoder.GetSoftwareBitmapAsync(
                    Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
                    Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied,
                    transform,
                    Windows.Graphics.Imaging.ExifOrientationMode.RespectExifOrientation,
                    Windows.Graphics.Imaging.ColorManagementMode.DoNotColorManage).AsTask().ConfigureAwait(false);
            }
            catch
            {
                return null;
            }
        }

        private async Task<string> ResolveActiveScreenshotFilePathAsync()
        {
            string path = _activeScreenshotFilePath;
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                return path;
            }

            Task<string> pending = _pendingScreenshotPersistTask;
            if (pending != null)
            {
                try
                {
                    Task completed = await Task.WhenAny(pending, Task.Delay(5000));
                    if (completed == pending)
                    {
                        string persisted = await pending;
                        if (!string.IsNullOrWhiteSpace(persisted) && File.Exists(persisted))
                        {
                            return persisted;
                        }
                    }
                }
                catch { }
            }

            path = _activeScreenshotFilePath;
            return !string.IsNullOrWhiteSpace(path) && File.Exists(path) ? path : null;
        }

        private void ScreenshotCueOpen_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(ScreenshotCueOpen_Click), async () =>
            {
                PlayTactileButtonClick();
                string filePath = await ResolveActiveScreenshotFilePathAsync();
                if (string.IsNullOrWhiteSpace(filePath))
                {
                    return;
                }

                ProcessLauncher.TryStartShell(filePath);
                if (_cueCoordinator?.ActiveCueKind == EphemeralCueKind.ScreenshotCue)
                {
                    _cueCoordinator.DismissActive(promoteNext: true);
                }
            });
        }

        private void ScreenshotCueReveal_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(ScreenshotCueReveal_Click), async () =>
            {
                PlayTactileButtonClick();
                string filePath = await ResolveActiveScreenshotFilePathAsync();
                if (string.IsNullOrWhiteSpace(filePath))
                {
                    return;
                }

                string args = ShelfFileActionService.BuildExplorerSelectArguments(filePath);
                if (!string.IsNullOrWhiteSpace(args))
                {
                    ProcessLauncher.TryStartShell("explorer.exe", args);
                }

                if (_cueCoordinator?.ActiveCueKind == EphemeralCueKind.ScreenshotCue)
                {
                    _cueCoordinator.DismissActive(promoteNext: true);
                }
            });
        }

        private void ScreenshotCueCopy_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(ScreenshotCueCopy_Click), async () =>
            {
                PlayTactileButtonClick();
                string filePath = await ResolveActiveScreenshotFilePathAsync();
                if (string.IsNullOrWhiteSpace(filePath))
                {
                    return;
                }

                try
                {
                    var storageFile = await StorageFile.GetFileFromPathAsync(filePath);
                    var package = new DataPackage();
                    package.SetBitmap(Windows.Storage.Streams.RandomAccessStreamReference.CreateFromFile(storageFile));
                    package.SetStorageItems(new IStorageItem[] { storageFile });

                    _isSettingClipboardInternally = true;
                    Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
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

                _accessibilityAnnouncer?.AnnounceStatus("Screenshot copied to clipboard", actionCompleted: true);
                if (_cueCoordinator?.ActiveCueKind == EphemeralCueKind.ScreenshotCue)
                {
                    _cueCoordinator.DismissActive(promoteNext: true);
                }
            });
        }

        private void ScreenshotCueOcr_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(ScreenshotCueOcr_Click), async () =>
            {
                PlayTactileButtonClick();
                string filePath = await ResolveActiveScreenshotFilePathAsync();
                if (string.IsNullOrWhiteSpace(filePath))
                {
                    return;
                }

                var (ok, text, wordCount, error) = await LiveTextOcrService.RecognizeImageFileAsync(filePath);
                if (!ok)
                {
                    ShowNotificationBanner(
                        "LIVE TEXT",
                        "Could not read text",
                        string.IsNullOrWhiteSpace(error) ? "OCR failed." : error,
                        "\uE8C1",
                        "Clipboard",
                        isPassive: false);
                    return;
                }

                if (string.IsNullOrWhiteSpace(text))
                {
                    ShowNotificationBanner(
                        "LIVE TEXT",
                        "No text found",
                        "No readable text was detected in this screenshot.",
                        "\uE8C1",
                        "Clipboard",
                        isPassive: false);
                    return;
                }

                try
                {
                    var dp = new DataPackage();
                    dp.SetText(text);
                    Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
                    Windows.ApplicationModel.DataTransfer.Clipboard.Flush();
                }
                catch
                {
                    LiveTextOcrService.TrySetWin32ClipboardText(text);
                }

                _accessibilityAnnouncer?.AnnounceStatus($"Copied {wordCount} words from screenshot", actionCompleted: true);
                if (_cueCoordinator?.ActiveCueKind == EphemeralCueKind.ScreenshotCue)
                {
                    _cueCoordinator.DismissActive(promoteNext: true);
                }
                ShowNotificationBanner(
                    "LIVE TEXT",
                    wordCount == 1 ? "Copied 1 word" : $"Copied {wordCount} words",
                    "Extracted from screenshot",
                    "\uE8C1",
                    "Clipboard",
                    isPassive: false);
            });
        }

        private void OnBrowserDownloadsSnapshotChanged(DownloadsWatcherSnapshot snapshot)
        {
            _unifiedDownloadFeed?.ReportBrowserSnapshot(snapshot);
        }

        private void OnUnifiedDownloadStateChanged(UnifiedDownloadSnapshot snapshot)
        {
            if (snapshot == null || _hardwareMonitorsDisposed) return;

            DispatcherQueue.TryEnqueue(() =>
            {
                if (_hardwareMonitorsDisposed) return;

                _latestDownloadSnapshot = snapshot;
                UpdateCollapsedState();

                if (snapshot.Announcement != null)
                {
                    if (snapshot.Announcement.IsAlert)
                    {
                        _accessibilityAnnouncer?.AnnounceAlert(
                            snapshot.Announcement.Message,
                            snapshot.Announcement.ActivityId);
                    }
                    else
                    {
                        _accessibilityAnnouncer?.AnnounceStatus(
                            snapshot.Announcement.Message,
                            snapshot.Announcement.ActivityId,
                            actionCompleted: true);
                    }
                }
            });
        }

        private void ApplyCollapsedDownloadVisuals(bool showBadge)
        {
            if (CollapsedDownloadIndicator == null) return;

            var snap = _latestDownloadSnapshot;
            var item = snap?.PrimaryDownload;
            if (!showBadge || snap == null || item == null)
            {
                CollapsedDownloadIndicator.Visibility = Visibility.Collapsed;
                if (CollapsedDownloadProgressRing != null)
                {
                    CollapsedDownloadProgressRing.IsActive = false;
                }
                return;
            }

            CollapsedDownloadIndicator.Visibility = Visibility.Visible;

            bool isActive = snap.State == DownloadVisualState.Active;
            bool isCompleted = snap.State == DownloadVisualState.Completed;
            bool isFailed = snap.State == DownloadVisualState.Failed;

            if (CollapsedDownloadProgressRing != null)
            {
                CollapsedDownloadProgressRing.Visibility = isActive ? Visibility.Visible : Visibility.Collapsed;
                CollapsedDownloadProgressRing.IsIndeterminate = item.IsIndeterminate;
                CollapsedDownloadProgressRing.IsActive = isActive;
                if (!item.IsIndeterminate)
                {
                    CollapsedDownloadProgressRing.Value = Math.Clamp(item.Percent, 0, 100);
                }
                CollapsedDownloadProgressRing.Foreground = item.Source == DownloadSource.AppUpdate
                    ? GetCachedBrush(0xFF, 0x34, 0xD3, 0x99)
                    : GetCachedBrush(0xFF, 0x38, 0xBD, 0xF8);
            }

            if (CollapsedDownloadCompleteIcon != null)
            {
                CollapsedDownloadCompleteIcon.Visibility = (isCompleted || isFailed) ? Visibility.Visible : Visibility.Collapsed;
                CollapsedDownloadCompleteIcon.Glyph = isFailed ? "\uE783" : "\uE73E";
                CollapsedDownloadCompleteIcon.Foreground = isFailed
                    ? GetCachedBrush(0xFF, 0xF8, 0x71, 0x71)
                    : GetCachedBrush(0xFF, 0x34, 0xD3, 0x99);
            }

            if (CollapsedDownloadText != null)
            {
                CollapsedDownloadText.Text = item.CompactLabel ?? string.Empty;
                CollapsedDownloadText.Foreground = isFailed
                    ? GetCachedBrush(0xFF, 0xFC, 0xA5, 0xA5)
                    : isCompleted
                        ? GetCachedBrush(0xFF, 0xA7, 0xF3, 0xD0)
                        : GetCachedBrush(0xFF, 0xE0, 0xF2, 0xFE);
            }

            if (isFailed)
            {
                CollapsedDownloadIndicator.Background = GetCachedBrush(0x33, 0xEF, 0x44, 0x44);
                CollapsedDownloadIndicator.BorderBrush = GetCachedBrush(0, 0, 0, 0);
            }
            else if (isCompleted)
            {
                CollapsedDownloadIndicator.Background = GetCachedBrush(0x33, 0x10, 0xB9, 0x81);
                CollapsedDownloadIndicator.BorderBrush = GetCachedBrush(0, 0, 0, 0);
            }
            else
            {
                CollapsedDownloadIndicator.Background = GetCachedBrush(0x33, 0x38, 0xBD, 0xF8);
                CollapsedDownloadIndicator.BorderBrush = GetCachedBrush(0, 0, 0, 0);
            }

            SyncDownloadActionFlyoutItems(item);

            if (!string.IsNullOrWhiteSpace(item.TooltipText))
            {
                ToolTipService.SetToolTip(CollapsedDownloadIndicator, item.TooltipText);
            }
            if (!string.IsNullOrWhiteSpace(item.AccessibleName))
            {
                AutomationProperties.SetName(CollapsedDownloadIndicator, item.AccessibleName);
            }
        }

        private void CheckUpdate_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(CheckUpdate_Click), async () =>
            {
                if (_isExiting || _appUpdateService == null) return;
                try
                {
                    await _appUpdateService.CheckAndDownloadAsync(manual: true);
                }
                catch (OperationCanceledException)
                {
                }
                catch (ObjectDisposedException)
                {
                }
            });
        }

        private void InstallUpdate_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(InstallUpdate_Click), async () =>
            {
                if (_appUpdateService == null) return;
                var status = _appUpdateService.CurrentStatus;

                if (status.Stage == UpdateStage.PortableNotifyOnly || status.Stage == UpdateStage.Failed)
                {
                    ProcessLauncher.TryStartShell($"https://github.com/{AppUpdatePolicy.Owner}/{AppUpdatePolicy.Repo}/releases/latest");
                    return;
                }

                if (!RecordingInteractionPolicy.CanInstallUpdateNow(_isRecordingActive))
                {
                    if (UpdateStatusText != null)
                    {
                        UpdateStatusText.Text = "Stop recording before restarting to install the update.";
                    }
                    return;
                }

                if (_isExiting || _isLaunchingUpdate) return;
                _isLaunchingUpdate = true;
                if (InstallUpdateBtn != null) InstallUpdateBtn.IsEnabled = false;

                string launchErr = "";
                bool launched = await ShellLifecycleCoordinator.ExecuteUpdateInstallSequenceAsync(
                    flushJsonStoreAsync: () => _jsonStore.FlushAllAsync(TimeSpan.FromSeconds(3)),
                    releaseSingleInstanceLock: Program.ReleaseSingleInstanceLock,
                    tryLaunchPendingUpdate: () => _appUpdateService.TryLaunchPendingUpdateNow(out launchErr),
                    shutdownAndExitAsync: async () =>
                    {
                        _isExiting = true;
                        EndHotkeyCapture(demoteFocus: false);
                        _hotkeyManager.UnregisterAll();
                        await ShellLifecycleCoordinator.ExecuteAppExitSequenceAsync(
                            shutdownDataGuardAsync: ShutdownDataGuardBeforeExitAsync,
                            cleanupHardwareMonitors: CleanupHardwareMonitors,
                            flushAndDisposeResourcesAsync: FlushAndDisposeShutdownResourcesAsync,
                            exitApplication: () => Application.Current.Exit());
                    },
                    reacquireSingleInstanceLock: () => Program.TryAcquireSingleInstanceLock());

                if (!launched)
                {
                    _isLaunchingUpdate = false;
                    ApplyUpdateStatusToUI(_appUpdateService.CurrentStatus);
                    if (InstallUpdateBtn != null) InstallUpdateBtn.IsEnabled = true;
                    if (UpdateStatusText != null && !string.IsNullOrWhiteSpace(launchErr))
                    {
                        UpdateStatusText.Text = launchErr;
                    }
                }
            });
        }

    }
}
