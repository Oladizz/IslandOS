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
        // 12. REAL-LIFE SHELF MODULE (UNLIMITED ITEMS + DRAG-OUT COPY REPEATEDLY)
        // ====================================================================
        private async Task LoadShelfAsync()
        {
            List<string> data = null;
            try
            {
                data = await _jsonStore.ReadAsync(_shelfDataPath, IslandOSJsonContext.Default.ListString);
            }
            catch { }

            if (data == null)
            {
                return;
            }

            await EnqueueOnUiThreadAsync(() =>
            {
                if (!_shelfModifiedByUser && !_shelfController.IsHydrated)
                {
                    _shelfController.LoadPersistedPaths(data);
                }
                else
                {
                    _shelfController.AddFiles(data);
                    if (_shelfController.IsHydrated)
                    {
                        UpdateShelfHeaderAndSize(announce: false);
                        _ = PruneMissingShelfFilesAsync();
                        if (_isExpanded && _activeTab == "Shelf")
                        {
                            EnsureShelfThumbnailsLoaded();
                        }
                    }
                }
            });
        }

        private void SaveShelf()
        {
            try
            {
                _shelfModifiedByUser = true;
                var snapshot = new List<string>(_shelfController.Files);
                _jsonStore.ScheduleSave(_shelfDataPath, snapshot, IslandOSJsonContext.Default.ListString);
            }
            catch { }
        }

        private void EnsureShelfHydrated()
        {
            if (!_shelfController.EnsureHydrated())
            {
                return;
            }

            UpdateShelfHeaderAndSize(recalculateSize: false, announce: false);
            _ = PruneMissingShelfFilesAsync();
        }

        private async Task PruneMissingShelfFilesAsync()
        {
            if (_shelfPruneInFlight || _shelfController.FileCount == 0)
            {
                return;
            }

            _shelfPruneInFlight = true;
            try
            {
                var missingPaths = await _shelfController.FindMissingFilesAsync();
                if (missingPaths.Count == 0)
                {
                    return;
                }

                DispatcherQueue.TryEnqueue(() =>
                {
                    var removedItems = _shelfController.RemoveFiles(missingPaths);
                    foreach (var item in removedItems)
                    {
                        _shelfThumbnailLoader.CancelSlot(item);
                        item.Thumbnail = null;
                    }

                    foreach (var path in missingPaths)
                    {
                        _shelfThumbnailLoader.RemoveCached(path);
                    }

                    if (removedItems.Count > 0 || missingPaths.Count > 0)
                    {
                        SaveShelf();
                        UpdateShelfHeaderAndSize();
                    }
                });
            }
            catch { }
            finally
            {
                _shelfPruneInFlight = false;
            }
        }

        private void UpdateShelfHeaderAndSize(bool recalculateSize = true, bool announce = true)
        {
            if (ShelfStatusText != null)
            {
                string nextStatus = _shelfController.StatusText;
                ShelfStatusText.Text = nextStatus;
                if (!string.Equals(nextStatus, _lastAnnouncedShelfStatus, StringComparison.Ordinal))
                {
                    bool hadPrevious = _lastAnnouncedShelfStatus != null;
                    _lastAnnouncedShelfStatus = nextStatus;
                    if (announce && hadPrevious)
                    {
                        _accessibilityAnnouncer?.AnnounceStatus(nextStatus, "islandos-shelf-status", actionCompleted: true);
                    }
                }
            }
            if (ClearShelfBtn != null) ClearShelfBtn.Visibility = _shelfController.FileCount > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (ZipAllShelfBtn != null) ZipAllShelfBtn.IsEnabled = !_shelfActionInProgress && _shelfController.CanZipAll;

            if (recalculateSize && _isExpanded && _activeTab == "Shelf")
            {
                RecalculateTargetSize();
            }
        }

        private void ShowShelfStatusFeedback(string message, bool announce = true)
        {
            if (string.IsNullOrWhiteSpace(message))
            {
                return;
            }

            if (ShelfStatusText != null)
            {
                ShelfStatusText.Text = message;
            }

            if (announce && !string.Equals(message, _lastAnnouncedShelfStatus, StringComparison.Ordinal))
            {
                _lastAnnouncedShelfStatus = message;
                _accessibilityAnnouncer?.AnnounceStatus(message, "islandos-shelf-status", actionCompleted: true);
            }
        }

        private void StageGeneratedShelfFile(string outputPath, string statusMessage)
        {
            if (!string.IsNullOrWhiteSpace(outputPath))
            {
                EnsureShelfHydrated();
                var added = _shelfController.AddFiles(new[] { outputPath });
                if (added.Count > 0)
                {
                    SaveShelf();
                }
                UpdateShelfHeaderAndSize(recalculateSize: true, announce: false);
            }

            ShowShelfStatusFeedback(statusMessage);
        }

        private void ShelfItemsRepeater_ElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
        {
            if (args.Index < 0 || args.Index >= _shelfController.Items.Count)
            {
                return;
            }

            var item = _shelfController.Items[args.Index];
            _realizedShelfElements[args.Element] = item;

            if (item.IsAddTile)
            {
                return;
            }

            _ = LoadCardThumbnailAsync(item);
        }

        private void ShelfItemsRepeater_ElementClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
        {
            if (!_realizedShelfElements.Remove(args.Element, out var item))
            {
                item = (args.Element as FrameworkElement)?.DataContext as ShelfCardItem;
            }

            if (item != null && !item.IsAddTile)
            {
                _shelfThumbnailLoader.CancelSlot(item);
                item.Thumbnail = null;
            }
        }

        private void ReleaseHiddenShelfThumbnails()
        {
            _shelfThumbnailLoader.CancelAll();
            for (int i = 0; i < _shelfController.Items.Count; i++)
            {
                var item = _shelfController.Items[i];
                if (item != null && !item.IsAddTile && item.Thumbnail != null)
                {
                    item.Thumbnail = null;
                }
            }
            _shelfThumbnailLoader.ClearCache();
        }

        private void EnsureShelfThumbnailsLoaded()
        {
            if (_realizedShelfElements.Count == 0)
            {
                return;
            }

            foreach (var item in _realizedShelfElements.Values.ToArray())
            {
                if (item != null && !item.IsAddTile && item.Thumbnail == null)
                {
                    _ = LoadCardThumbnailAsync(item);
                }
            }
        }

        private Task LoadCardThumbnailAsync(ShelfCardItem item)
        {
            if (item == null || item.IsAddTile || string.IsNullOrWhiteSpace(item.FilePath))
            {
                return Task.CompletedTask;
            }

            return _shelfThumbnailLoader.RequestThumbnailAsync(
                slotKey: item,
                path: item.FilePath,
                fetchAsync: FetchShellThumbnailAsync,
                onThumbnailReady: bmp => item.Thumbnail = bmp,
                isStillBound: path =>
                    StringComparer.OrdinalIgnoreCase.Equals(item.FilePath, path) &&
                    _realizedShelfElements.ContainsValue(item),
                onFetchFailed: (failedPath, _ex) =>
                {
                    item.Thumbnail = null;
                    _ = HandleMissingShelfFileAsync(failedPath);
                });
        }

        private async Task<BitmapImage> FetchShellThumbnailAsync(string path, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var file = await StorageFile.GetFileFromPathAsync(path).AsTask(ct);
            ct.ThrowIfCancellationRequested();
            using var thumb = await file.GetThumbnailAsync(ThumbnailMode.SingleItem, 256, ThumbnailOptions.ResizeThumbnail).AsTask(ct);
            ct.ThrowIfCancellationRequested();
            if (thumb == null)
            {
                return null;
            }

            var bmp = new BitmapImage();
            await bmp.SetSourceAsync(thumb).AsTask(ct);
            ct.ThrowIfCancellationRequested();
            return bmp;
        }

        private async Task HandleMissingShelfFileAsync(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;

            try
            {
                bool exists = await Task.Run(() => File.Exists(path));
                if (exists) return;

                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_shelfController.RemoveFile(path, out var removed))
                    {
                        if (removed != null)
                        {
                            _shelfThumbnailLoader.CancelSlot(removed);
                            removed.Thumbnail = null;
                        }
                        _shelfThumbnailLoader.RemoveCached(path);
                        SaveShelf();
                        UpdateShelfHeaderAndSize();
                    }
                });
            }
            catch { }
        }

        private void CopyShelfItem_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(CopyShelfItem_Click), async () =>
            {
                if ((sender as FrameworkElement)?.DataContext is not ShelfCardItem item || item.IsAddTile)
                {
                    return;
                }

                if (string.IsNullOrWhiteSpace(item.FilePath))
                {
                    return;
                }

                bool exists = await Task.Run(() => File.Exists(item.FilePath));
                if (!exists)
                {
                    _ = HandleMissingShelfFileAsync(item.FilePath);
                    return;
                }

                _isSettingClipboardInternally = true;
                try
                {
                    PlayTactileButtonClick();
                    var storageFile = await StorageFile.GetFileFromPathAsync(item.FilePath);
                    var package = new DataPackage
                    {
                        RequestedOperation = DataPackageOperation.Copy
                    };
                    package.SetStorageItems(new IStorageItem[] { storageFile }, readOnly: false);
                    Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
                    Windows.ApplicationModel.DataTransfer.Clipboard.Flush();
                    try { _clipboardSequenceTracker.MarkSuppressed(GetClipboardSequenceNumber()); } catch { }
                }
                catch (FileNotFoundException)
                {
                    _ = HandleMissingShelfFileAsync(item.FilePath);
                }
                finally
                {
                    _isSettingClipboardInternally = false;
                }
            });
        }

        private void RemoveShelfItem_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.DataContext is not ShelfCardItem item || item.IsAddTile)
            {
                return;
            }

            _shelfThumbnailLoader.CancelSlot(item);
            item.Thumbnail = null;
            _shelfThumbnailLoader.RemoveCached(item.FilePath);

            if (_shelfController.RemoveFile(item.FilePath, out _))
            {
                SaveShelf();
                UpdateShelfHeaderAndSize();
            }
        }

        private void ShelfCard_DragStarting(UIElement sender, DragStartingEventArgs args)
        {
            RunUiAction(nameof(ShelfCard_DragStarting), async () =>
            {
                if ((sender as FrameworkElement)?.DataContext is not ShelfCardItem item || item.IsAddTile)
                {
                    return;
                }

                _isDraggingFromShelf = true;
                CancelPendingDragDwell();
                var deferral = args.GetDeferral();
                try
                {
                    bool exists = await Task.Run(() => File.Exists(item.FilePath));
                    if (exists)
                    {
                        var storageFile = await StorageFile.GetFileFromPathAsync(item.FilePath);
                        args.Data.SetStorageItems(new IStorageItem[] { storageFile }, readOnly: false);
                        args.Data.RequestedOperation = DataPackageOperation.Copy;
                    }
                    else
                    {
                        _ = HandleMissingShelfFileAsync(item.FilePath);
                    }
                }
                finally
                {
                    deferral.Complete();
                }
            });
        }

        private void ShelfCard_DropCompleted(UIElement sender, DropCompletedEventArgs args)
        {
            _isDraggingFromShelf = false;
            _lastExpandTick = Environment.TickCount64;
        }

        private void ShelfCard_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(ShelfCard_Click), async () =>
            {
                if ((sender as FrameworkElement)?.DataContext is not ShelfCardItem item || item.IsAddTile)
                {
                    return;
                }

                await LaunchShelfFileAsync(item.FilePath);
            });
        }

        private async Task LaunchShelfFileAsync(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;

            try
            {
                bool exists = await Task.Run(() => File.Exists(path));
                if (!exists)
                {
                    _ = HandleMissingShelfFileAsync(path);
                    return;
                }

                var file = await StorageFile.GetFileFromPathAsync(path);
                await Launcher.LaunchFileAsync(file);
            }
            catch { }
        }

        private void Shelf_DragOver(object sender, DragEventArgs e)
        {
            bool accept = ShelfDragDwellCoordinator.ShouldAcceptDragPayload(
                _isDraggingFromShelf,
                hasDataView: e.DataView != null,
                containsStorageItems: HasStorageItemsPayload(e.DataView));
            e.AcceptedOperation = accept ? DataPackageOperation.Copy : DataPackageOperation.None;
            if (accept && e.DragUIOverride != null)
            {
                e.DragUIOverride.Caption = "Add to Shelf";
                e.DragUIOverride.IsCaptionVisible = true;
                e.DragUIOverride.IsContentVisible = true;
                e.DragUIOverride.IsGlyphVisible = true;
            }
            e.Handled = true;
        }

        private void Shelf_Drop(object sender, DragEventArgs e)
        {
            e.Handled = true;
            _externalFileDragPolicy.NotifyDroppedOnShelf();
            RunUiAction(nameof(Shelf_Drop), async () =>
            {
                CancelPendingDragDwell();
                if (_isDraggingFromShelf) return;
                EnsureShelfHydrated();
                if (!HasStorageItemsPayload(e.DataView))
                {
                    ShowShelfStatusFeedback(ShelfDropClassifier.UnsupportedPayloadMessage);
                    return;
                }

                var items = await e.DataView.GetStorageItemsAsync();
                var candidatePaths = items?.Select(item => item?.Path).ToList() ?? new List<string>();
                await EnsureShelfStoreHydratedAsync();
                var existingSnapshot = _shelfController.Files.ToList();

                var classification = await Task.Run(() => ShelfDropClassifier.Classify(candidatePaths, existingSnapshot));
                var added = _shelfController.AddFiles(classification.ValidFiles);
                string feedbackMessage = ShelfDropClassifier.FormatStatusMessage(classification, added.Count);

                if (added.Count > 0)
                {
                    SaveShelf();
                    UpdateShelfHeaderAndSize(announce: string.IsNullOrEmpty(feedbackMessage));
                }

                if (!string.IsNullOrEmpty(feedbackMessage))
                {
                    ShowShelfStatusFeedback(feedbackMessage);
                }
            });
        }

        private void AddFilesToShelf_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(AddFilesToShelf_Click), async () =>
            {
                EnsureShelfHydrated();
                var picker = new FileOpenPicker();
                InitializeWithWindow.Initialize(picker, _hwnd);
                picker.FileTypeFilter.Add("*");
                var files = await picker.PickMultipleFilesAsync();
                if (files != null && files.Count > 0)
                {
                    var added = _shelfController.AddFiles(files.Select(f => f.Path));
                    if (added.Count > 0)
                    {
                        SaveShelf();
                        UpdateShelfHeaderAndSize();
                    }
                }
            });
        }

        private void ClearShelf_Click(object sender, RoutedEventArgs e)
        {
            EnsureShelfHydrated();
            _shelfThumbnailLoader.CancelAll();
            var removed = _shelfController.Clear();
            foreach (var item in removed)
            {
                item.Thumbnail = null;
            }
            _shelfThumbnailLoader.ClearCache();
            SaveShelf();
            UpdateShelfHeaderAndSize();
        }

        private static MenuFlyout FindShelfCardContextFlyout(DependencyObject startElement)
        {
            DependencyObject current = startElement;
            while (current != null)
            {
                if (current is FrameworkElement fe && fe.ContextFlyout is MenuFlyout flyout)
                {
                    return flyout;
                }
                current = VisualTreeHelper.GetParent(current);
            }
            return null;
        }

        private ShelfCardItem ResolveActiveShelfCardItem(object sender)
        {
            if ((sender as FrameworkElement)?.DataContext is ShelfCardItem direct && !direct.IsAddTile)
            {
                return direct;
            }

            return _activeShelfContextItem != null && !_activeShelfContextItem.IsAddTile
                ? _activeShelfContextItem
                : null;
        }

        private void ShelfCardOverflow_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement anchor)
            {
                return;
            }

            if (anchor.DataContext is ShelfCardItem item && !item.IsAddTile)
            {
                _activeShelfContextItem = item;
            }

            MenuFlyout flyout = FindShelfCardContextFlyout(anchor);
            if (flyout != null)
            {
                PlayTactileButtonClick();
                flyout.ShowAt(anchor, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions
                {
                    Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight
                });
            }
        }

        private void ShelfCardContextFlyout_Opening(object sender, object e)
        {
            WindowPopup_Opened(sender, e);
            if (sender is not MenuFlyout flyout)
            {
                return;
            }

            ShelfCardItem item = (flyout.Target as FrameworkElement)?.DataContext as ShelfCardItem
                ?? _activeShelfContextItem;
            _activeShelfContextItem = item != null && !item.IsAddTile ? item : null;

            bool showImageActions = _activeShelfContextItem != null && _activeShelfContextItem.IsImageFile;
            Visibility imageVisibility = showImageActions ? Visibility.Visible : Visibility.Collapsed;

            foreach (MenuFlyoutItemBase menuItem in flyout.Items)
            {
                if (menuItem.Tag is string tag && string.Equals(tag, "ImageAction", StringComparison.Ordinal))
                {
                    menuItem.Visibility = imageVisibility;
                }
            }
        }

        private void ShelfCardCopyPath_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(ShelfCardCopyPath_Click), async () =>
            {
                ShelfCardItem item = ResolveActiveShelfCardItem(sender);
                if (item == null || string.IsNullOrWhiteSpace(item.FilePath))
                {
                    return;
                }

                bool exists = await Task.Run(() => File.Exists(item.FilePath));
                if (!exists)
                {
                    ShowShelfStatusFeedback($"File not found: {item.FileName}");
                    return;
                }

                _isSettingClipboardInternally = true;
                try
                {
                    PlayTactileButtonClick();
                    var package = new DataPackage
                    {
                        RequestedOperation = DataPackageOperation.Copy
                    };
                    package.SetText(item.FilePath);
                    Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
                    Windows.ApplicationModel.DataTransfer.Clipboard.Flush();
                    try { _clipboardSequenceTracker.MarkSuppressed(GetClipboardSequenceNumber()); } catch { }
                    ShowShelfStatusFeedback($"Copied path: {item.FileName}");
                }
                catch (Exception ex)
                {
                    ShowShelfStatusFeedback($"Could not copy path: {ex.Message}");
                }
                finally
                {
                    _isSettingClipboardInternally = false;
                }
            });
        }

        private void ShelfCardRevealInExplorer_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(ShelfCardRevealInExplorer_Click), async () =>
            {
                ShelfCardItem item = ResolveActiveShelfCardItem(sender);
                if (item == null || string.IsNullOrWhiteSpace(item.FilePath))
                {
                    return;
                }

                bool exists = await Task.Run(() => File.Exists(item.FilePath));
                if (!exists)
                {
                    ShowShelfStatusFeedback($"File not found: {item.FileName}");
                    return;
                }

                PlayTactileButtonClick();
                string args = ShelfFileActionService.BuildExplorerSelectArguments(item.FilePath);
                bool started = ProcessLauncher.TryStart(
                    new ProcessStartInfo
                    {
                        FileName = "explorer.exe",
                        Arguments = args,
                        UseShellExecute = true
                    },
                    out Exception error);

                if (started)
                {
                    ShowShelfStatusFeedback($"Revealed {item.FileName} in Explorer");
                }
                else
                {
                    ShowShelfStatusFeedback($"Could not open Explorer: {error?.Message ?? "launch failed"}");
                }
            });
        }

        private void ShelfCardZipFile_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(ShelfCardZipFile_Click), async () =>
            {
                ShelfCardItem item = ResolveActiveShelfCardItem(sender);
                if (item == null || string.IsNullOrWhiteSpace(item.FilePath))
                {
                    return;
                }

                PlayTactileButtonClick();
                ShowShelfStatusFeedback($"Zipping {item.FileName}...", announce: false);

                ShelfActionResult result = await ShelfFileActionService.ZipSingleFileAsync(item.FilePath);
                if (result.Success)
                {
                    StageGeneratedShelfFile(result.OutputPath, result.StatusMessage);
                }
                else
                {
                    ShowShelfStatusFeedback(result.StatusMessage);
                }
            });
        }

        private void ShelfCardResizeImage_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(ShelfCardResizeImage_Click), async () =>
            {
                ShelfCardItem item = ResolveActiveShelfCardItem(sender);
                if (item == null || string.IsNullOrWhiteSpace(item.FilePath))
                {
                    return;
                }

                string presetTag = (sender as MenuFlyoutItem)?.Tag as string;
                if (!ShelfFileActionService.TryParseResizeTag(presetTag, out ShelfImageResizePreset preset))
                {
                    return;
                }

                PlayTactileButtonClick();
                ShowShelfStatusFeedback($"Resizing {item.FileName} ({preset.DisplayLabel})...", announce: false);

                ShelfActionResult result = await ShelfFileActionService.ResizeImageAsync(item.FilePath, preset);
                if (result.Success)
                {
                    StageGeneratedShelfFile(result.OutputPath, result.StatusMessage);
                }
                else
                {
                    ShowShelfStatusFeedback(result.StatusMessage);
                }
            });
        }

        private void ShelfCardConvertImage_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(ShelfCardConvertImage_Click), async () =>
            {
                ShelfCardItem item = ResolveActiveShelfCardItem(sender);
                if (item == null || string.IsNullOrWhiteSpace(item.FilePath))
                {
                    return;
                }

                string formatTag = (sender as MenuFlyoutItem)?.Tag as string;
                if (!ShelfFileActionService.TryParseFormatTag(formatTag, out ShelfImageFormat targetFormat))
                {
                    return;
                }

                PlayTactileButtonClick();
                string formatName = ShelfFileActionService.GetDisplayNameForFormat(targetFormat);
                ShowShelfStatusFeedback($"Converting {item.FileName} to {formatName}...", announce: false);

                ShelfActionResult result = await ShelfFileActionService.ConvertImageAsync(item.FilePath, targetFormat);
                if (result.Success)
                {
                    StageGeneratedShelfFile(result.OutputPath, result.StatusMessage);
                }
                else
                {
                    ShowShelfStatusFeedback(result.StatusMessage);
                }
            });
        }

        private void ZipAllShelf_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(ZipAllShelf_Click), async () =>
            {
                if (_shelfActionInProgress || !_shelfController.CanZipAll)
                {
                    return;
                }

                _shelfActionInProgress = true;
                if (ZipAllShelfBtn != null) ZipAllShelfBtn.IsEnabled = false;

                try
                {
                    PlayTactileButtonClick();
                    var stagedPaths = _shelfController.Files.ToList();
                    ShowShelfStatusFeedback($"Zipping {stagedPaths.Count} files...", announce: false);

                    ShelfActionResult result = await ShelfFileActionService.ZipMultipleFilesAsync(stagedPaths);
                    if (result.Success)
                    {
                        StageGeneratedShelfFile(result.OutputPath, result.StatusMessage);
                    }
                    else
                    {
                        ShowShelfStatusFeedback(result.StatusMessage);
                    }
                }
                finally
                {
                    _shelfActionInProgress = false;
                    if (ZipAllShelfBtn != null) ZipAllShelfBtn.IsEnabled = _shelfController.CanZipAll;
                }
            });
        }

    }
}
