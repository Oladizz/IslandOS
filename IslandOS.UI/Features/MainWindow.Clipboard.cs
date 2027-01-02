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
        // 9. SMART CLIPBOARD MODULE (SINGLE-LINE + COPIED IMAGE SUPPORT)
        // ====================================================================
        private async Task LoadClipboardHistoryAsync()
        {
            List<PersistedClipboardItem> validItems = null;
            try
            {
                validItems = await Task.Run(() =>
                {
                    var items = ClipboardSecurityHelper.LoadEncryptedHistoryWithMigration(
                        _clipboardDataPath,
                        _legacyClipboardDataPath,
                        IslandOSJsonContext.Default.ListPersistedClipboardItem);
                    return items
                        .Where(i => !i.IsImage || (!string.IsNullOrWhiteSpace(i.ImagePath) && File.Exists(i.ImagePath)))
                        .ToList();
                });
            }
            catch { }

            await EnqueueOnUiThreadAsync(() =>
            {
                if (validItems != null)
                {
                    if (!_clipboardModifiedByUser)
                    {
                        _allClipboardItems.Clear();
                        foreach (var i in validItems)
                        {
                            _allClipboardItems.Add(CreateClipboardItem(
                                i.Text,
                                i.SourceApp,
                                i.TimeString,
                                i.IsPinned,
                                i.IsMasked,
                                i.Id,
                                i.IsImage,
                                i.ImagePath,
                                i.ImageDimensions,
                                imageFileVerified: true));
                        }
                    }
                    else
                    {
                        foreach (var i in validItems)
                        {
                            bool duplicate = i.IsImage
                                ? _allClipboardItems.Any(c => c.IsImage && string.Equals(c.ImagePath, i.ImagePath, StringComparison.OrdinalIgnoreCase))
                                : _allClipboardItems.Any(c => !c.IsImage && c.Text == (i.Text ?? ""));
                            if (!duplicate)
                            {
                                _allClipboardItems.Add(CreateClipboardItem(
                                    i.Text,
                                    i.SourceApp,
                                    i.TimeString,
                                    i.IsPinned,
                                    i.IsMasked,
                                    i.Id,
                                    i.IsImage,
                                    i.ImagePath,
                                    i.ImageDimensions,
                                    imageFileVerified: true));
                            }
                        }
                    }
                }

                RefreshClipboardFilter(announce: false);
                if (_isExpanded && _activeTab == "Clipboard")
                {
                    EnsureClipboardThumbnailsLoaded();
                    RecalculateTargetSize();
                }
            });
        }

        private void SaveClipboardHistory()
        {
            try
            {
                _clipboardModifiedByUser = true;
                var list = _allClipboardItems.Select(c => new PersistedClipboardItem
                {
                    Id = c.Id,
                    Text = c.Text,
                    SourceApp = c.SourceApp,
                    TimeString = c.TimeString,
                    IsPinned = c.IsPinned,
                    IsMasked = c.IsMasked,
                    IsImage = c.IsImage,
                    ImagePath = c.ImagePath,
                    ImageDimensions = c.ImageDimensions
                }).ToList();
                _jsonStore.ScheduleSaveEncrypted(
                    _clipboardDataPath,
                    list,
                    IslandOSJsonContext.Default.ListPersistedClipboardItem);
            }
            catch { }
        }

        private void DeleteOrphanedClipboardImage(string imagePath)
        {
            ClipboardSecurityHelper.TryDeleteOrphanedClipboardImage(
                imagePath,
                _clipboardImagesDir,
                _allClipboardItems.Where(c => c.IsImage).Select(c => c.ImagePath));
        }

        private static async Task<object> ReadClipboardFormatDataAsync(DataPackageView dataPackageView, string format)
        {
            object data = await dataPackageView.GetDataAsync(format);
            if (data is Windows.Storage.Streams.IRandomAccessStream ras)
            {
                using (ras)
                {
                    return ReadUpToFourBytes(ras);
                }
            }

            if (data is Windows.Storage.Streams.IRandomAccessStreamReference rasRef)
            {
                using var opened = await rasRef.OpenReadAsync();
                return ReadUpToFourBytes(opened);
            }

            if (data is Windows.Storage.Streams.IBuffer buffer)
            {
                return buffer.ToArray();
            }

            return data;
        }

        private static byte[] ReadUpToFourBytes(Windows.Storage.Streams.IRandomAccessStream ras)
        {
            ras.Seek(0);
            using var stream = ras.AsStreamForRead();
            byte[] buf = new byte[4];
            int totalRead = 0;
            while (totalRead < 4)
            {
                int read = stream.Read(buf, totalRead, 4 - totalRead);
                if (read <= 0) break;
                totalRead += read;
            }
            if (totalRead < 4)
            {
                Array.Resize(ref buf, totalRead);
            }
            return buf;
        }

        private static async Task<bool> ShouldExcludeClipboardContentAsync(DataPackageView dataPackageView)
        {
            if (dataPackageView == null) return false;
            try
            {
                foreach (string excludedFormat in ClipboardSecurityHelper.AlwaysExcludedFormats)
                {
                    if (dataPackageView.Contains(excludedFormat))
                        return true;
                }

                var formats = dataPackageView.AvailableFormats?.ToList() ?? new List<string>();
                if (dataPackageView.Contains(ClipboardSecurityHelper.CanIncludeInClipboardHistoryFormat) &&
                    !formats.Any(f => string.Equals(f, ClipboardSecurityHelper.CanIncludeInClipboardHistoryFormat, StringComparison.OrdinalIgnoreCase)))
                {
                    formats.Add(ClipboardSecurityHelper.CanIncludeInClipboardHistoryFormat);
                }

                return await ClipboardSecurityHelper.ShouldExcludeClipboardContentAsync(
                    formats,
                    format => ReadClipboardFormatDataAsync(dataPackageView, format));
            }
            catch
            {
                return false;
            }
        }

        private uint GetActiveForegroundProcessId()
        {
            try
            {
                IntPtr fg = GetForegroundWindow();
                if (fg != IntPtr.Zero && fg != _hwnd)
                {
                    GetWindowThreadProcessId(fg, out uint pid);
                    return pid;
                }
            }
            catch { }
            return 0;
        }

        private static Task<string> ResolveProcessNameAsync(uint pid)
        {
            if (pid == 0) return Task.FromResult("");
            return Task.Run(() =>
            {
                try
                {
                    using var proc = Process.GetProcessById((int)pid);
                    if (!string.IsNullOrWhiteSpace(proc.ProcessName))
                        return proc.ProcessName;
                }
                catch { }
                return "";
            });
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                    File.Delete(path);
            }
            catch { }
        }

        private void ClipboardListView_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
        {
            if (args.InRecycleQueue) return;
            if (args.Item is ClipboardItem item)
            {
                QueueClipboardThumbnailLoad(item);
            }
        }

        private void QueueClipboardThumbnailLoad(ClipboardItem item)
        {
            if (item == null || !item.IsImage || item.IsMasked || item.ImagePreviewSource != null) return;
            if (!_isExpanded || _activeTab != "Clipboard") return;

            string itemId = item.Id;
            string imagePath = item.ImagePath;
            if (string.IsNullOrEmpty(itemId) || string.IsNullOrWhiteSpace(imagePath)) return;
            if (!_clipboardThumbnailsInFlight.Add(itemId)) return;

            _ = Task.Run(() =>
            {
                bool exists = false;
                try
                {
                    exists = File.Exists(imagePath);
                }
                catch
                {
                    exists = false;
                }

                DispatcherQueue?.TryEnqueue(() =>
                {
                    _clipboardThumbnailsInFlight.Remove(itemId);
                    if (!exists || !_isExpanded || _activeTab != "Clipboard") return;
                    if (item.IsMasked || item.ImagePreviewSource != null) return;
                    if (!string.Equals(item.ImagePath, imagePath, StringComparison.Ordinal)) return;
                    if (!_allClipboardItems.Contains(item) || !_filteredClipboardHistory.Contains(item)) return;
                    if (ClipboardListView == null || ClipboardListView.ContainerFromItem(item) == null) return;

                    item.EnsureImagePreviewLoaded(imageFileVerified: true);
                });
            });
        }

        private void EnsureClipboardThumbnailsLoaded()
        {
            if (ClipboardListView == null) return;
            for (int i = 0; i < _filteredClipboardHistory.Count; i++)
            {
                var item = _filteredClipboardHistory[i];
                if (!item.IsImage || item.IsMasked || item.ImagePreviewSource != null) continue;
                if (ClipboardListView.ContainerFromIndex(i) != null)
                {
                    QueueClipboardThumbnailLoad(item);
                }
            }
        }

        private void ReleaseHiddenClipboardThumbnails()
        {
            for (int i = 0; i < _allClipboardItems.Count; i++)
            {
                _allClipboardItems[i].ReleaseImagePreview();
            }
        }

        private ClipboardItem CreateClipboardItem(
            string text,
            string sourceApp,
            string timeStr,
            bool isPinned = false,
            bool isMasked = false,
            string id = null,
            bool isImage = false,
            string imagePath = null,
            string imageDimensions = null,
            bool imageFileVerified = false)
        {
            var item = new ClipboardItem
            {
                Id = id ?? Guid.NewGuid().ToString(),
                Text = text ?? "",
                SourceApp = sourceApp ?? "",
                TimeString = timeStr ?? DateTime.Now.ToString("HH:mm"),
                IsPinned = isPinned,
                IsMasked = isMasked,
                IsImage = isImage,
                ImagePath = imagePath ?? "",
                ImageDimensions = imageDimensions ?? ""
            };
            bool loadThumb = _isExpanded && _activeTab == "Clipboard";
            item.ComputeVisuals(imageFileVerified, loadThumbnail: loadThumb);
            return item;
        }

        private static string ComputeImageHash(byte[] pixels, uint width, uint height)
        {
            ulong hash = 14695981039346656037UL;
            hash = (hash ^ width) * 1099511628211UL;
            hash = (hash ^ height) * 1099511628211UL;
            if (pixels != null && pixels.Length > 0)
            {
                int step = Math.Max(1, pixels.Length / 4096);
                for (int i = 0; i < pixels.Length; i += step)
                {
                    hash = (hash ^ pixels[i]) * 1099511628211UL;
                }
            }
            return hash.ToString("X16");
        }

        private void SetupClipboardManager()
        {
            try { _clipboardSequenceTracker.MarkObserved(GetClipboardSequenceNumber()); } catch { }
            if (!_clipboardContentChangedSubscribed)
            {
                Windows.ApplicationModel.DataTransfer.Clipboard.ContentChanged += OnClipboardContentChanged;
                _clipboardContentChangedSubscribed = true;
            }
        }

        private void OnClipboardContentChanged(object sender, object e)
        {
            _ = CaptureCurrentClipboardAsync();
        }

        private void UpsertClipboardItemOnUI(ClipboardItem incoming, string sourceApp)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                ClipboardItem existing = incoming.IsImage
                    ? _allClipboardItems.FirstOrDefault(c => c.IsImage && string.Equals(c.ImagePath, incoming.ImagePath, StringComparison.OrdinalIgnoreCase))
                    : _allClipboardItems.FirstOrDefault(c => !c.IsImage && c.Text == incoming.Text);

                if (existing != null)
                {
                    existing.TimeString = DateTime.Now.ToString("HH:mm");
                    if (!string.IsNullOrEmpty(sourceApp)) existing.SourceApp = sourceApp;
                    _allClipboardItems.Remove(existing);
                    int insertIdx = existing.IsPinned ? 0 : _allClipboardItems.Count(x => x.IsPinned);
                    _allClipboardItems.Insert(Math.Clamp(insertIdx, 0, _allClipboardItems.Count), existing);
                }
                else
                {
                    int insertIdx = _allClipboardItems.Count(x => x.IsPinned);
                    _allClipboardItems.Insert(Math.Clamp(insertIdx, 0, _allClipboardItems.Count), incoming);
                    var evicted = ClipboardCapturePolicy.EvictExcessUnpinned(
                        _allClipboardItems,
                        x => x.IsPinned,
                        ClipboardCapturePolicy.MaxUnpinnedItems);
                    foreach (var removed in evicted)
                    {
                        DeleteOrphanedClipboardImage(removed.ImagePath);
                    }
                }

                SaveClipboardHistory();
                _clipboardSearchDebounceTimer?.Stop();
                RefreshClipboardFilter();
                if (_isExpanded && _activeTab == "Clipboard") RecalculateTargetSize();
                TryShowClipboardConfirmationChip(incoming.IsImage);
            });
        }

        private async Task CaptureCurrentClipboardAsync()
        {
            if (_isSettingClipboardInternally) return;

            uint capturedSeq = 0;
            try
            {
                capturedSeq = GetClipboardSequenceNumber();
            }
            catch { }

            if (_clipboardSequenceTracker.IsSuppressed(capturedSeq))
            {
                return;
            }

            if (_clipboardCaptureInFlight)
            {
                _clipboardCapturePending = true;
                return;
            }

            if (_clipboardSequenceTracker.ShouldSkipCapture(capturedSeq))
            {
                return;
            }

            _clipboardCaptureInFlight = true;
            _clipboardCapturePending = false;

            try
            {
                uint foregroundPid = GetActiveForegroundProcessId();
                Task<string> sourceAppTask = ResolveProcessNameAsync(foregroundPid);

                var dataPackageView = Windows.ApplicationModel.DataTransfer.Clipboard.GetContent();
                if (dataPackageView == null) return;
                if (await ShouldExcludeClipboardContentAsync(dataPackageView)) return;

                // Hydrate persisted clipboard history before matching tracked images or appending
                // and saving so background captures never overwrite existing persisted records.
                await EnsureClipboardStoreHydratedAsync();

                var trackedImagePaths = _allClipboardItems
                    .Where(c => c.IsImage && !string.IsNullOrWhiteSpace(c.ImagePath))
                    .Select(c => c.ImagePath)
                    .ToList();

                List<string> candidateStoragePaths = null;
                if (dataPackageView.Contains(StandardDataFormats.StorageItems))
                {
                    var items = await dataPackageView.GetStorageItemsAsync();
                    candidateStoragePaths = new List<string>();
                    if (items != null)
                    {
                        foreach (var storageItem in items)
                        {
                            if (storageItem is StorageFile file && !string.IsNullOrWhiteSpace(file.Path))
                            {
                                candidateStoragePaths.Add(file.Path);
                            }
                        }
                    }

                    // If incoming StorageItems already match a tracked image path, reuse that entry
                    // without entering the Bitmap branch or creating a duplicate clip_<hash>.png file.
                    if (ClipboardCapturePolicy.TryMatchTrackedImagePath(
                        candidateStoragePaths,
                        _clipboardImagesDir,
                        trackedImagePaths,
                        out string matchedTrackedPath))
                    {
                        string sourceApp = await sourceAppTask;
                        string matchedExt = Path.GetExtension(matchedTrackedPath)?.TrimStart('.').ToUpperInvariant() ?? "";
                        var matchedItem = CreateClipboardItem(
                            Path.GetFileName(matchedTrackedPath),
                            sourceApp,
                            DateTime.Now.ToString("HH:mm"),
                            isImage: true,
                            imagePath: matchedTrackedPath,
                            imageDimensions: matchedExt);
                        UpsertClipboardItemOnUI(matchedItem, sourceApp);
                        return;
                    }
                }

                // 1. Capture Copied Image / Screenshot (Bitmap)
                if (dataPackageView.Contains(StandardDataFormats.Bitmap))
                {
                    var bmpRef = await dataPackageView.GetBitmapAsync();
                    if (bmpRef != null && !string.IsNullOrEmpty(_clipboardImagesDir))
                    {
                        string imagesDir = _clipboardImagesDir;
                        string sourceApp = await sourceAppTask;
                        string packageOrApp = null;
                        try
                        {
                            packageOrApp = !string.IsNullOrWhiteSpace(dataPackageView.Properties?.PackageFamilyName)
                                ? dataPackageView.Properties.PackageFamilyName
                                : dataPackageView.Properties?.ApplicationName;
                        }
                        catch { }

                        bool isSnippingScreenshot = ScreenshotCueAttribution.IsSnippingToolProcess(sourceApp, packageOrApp);

                        if (isSnippingScreenshot)
                        {
                            var persistTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                            var thumbReadyTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                            long cueGeneration = Interlocked.Increment(ref _screenshotCueGeneration);

                            _ = Task.Run(async () =>
                            {
                                string persistedPath = null;
                                string dims = null;
                                try
                                {
                                    using var stream = await bmpRef.OpenReadAsync();
                                    var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(stream);
                                    uint w = decoder.PixelWidth;
                                    uint h = decoder.PixelHeight;
                                    if (w == 0 || h == 0)
                                    {
                                        thumbReadyTcs.TrySetResult(false);
                                        persistTcs.TrySetResult(null);
                                        return;
                                    }

                                    dims = $"{w}×{h}";

                                    // Decode a small downscaled thumbnail directly without holding full 1080p/4K BGRA buffers on the UI path.
                                    var thumbBitmap = await DecodeDownscaledThumbnailFromDecoderAsync(decoder).ConfigureAwait(false);
                                    thumbReadyTcs.TrySetResult(true);

                                    DispatcherQueue?.TryEnqueue(() =>
                                    {
                                        PresentScreenshotCue(
                                            filePath: null,
                                            source: ScreenshotCueSource.ClipboardSnip,
                                            thumbnailBitmap: thumbBitmap,
                                            pendingFilePathTask: persistTcs.Task,
                                            generation: cueGeneration);
                                    });

                                    // Persist full-resolution PNG asynchronously in the background after cue confirmation is already dispatched.
                                    var pixelProvider = await decoder.GetPixelDataAsync();
                                    byte[] pixels = pixelProvider.DetachPixelData();
                                    string hash = ComputeImageHash(pixels, w, h);
                                    string imgPath = Path.Combine(imagesDir, $"clip_{hash}.png");

                                    if (!ClipboardCapturePolicy.IsTrackedImagePath(imgPath, trackedImagePaths) && !File.Exists(imgPath))
                                    {
                                        Directory.CreateDirectory(imagesDir);
                                        string tempPath = Path.Combine(imagesDir, $"clip_{hash}_{Guid.NewGuid():N}.tmp");
                                        try
                                        {
                                            using (var fs = File.Open(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                                            using (var ras = fs.AsRandomAccessStream())
                                            {
                                                var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(
                                                    Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, ras);
                                                encoder.SetPixelData(
                                                    decoder.BitmapPixelFormat,
                                                    decoder.BitmapAlphaMode,
                                                    w,
                                                    h,
                                                    decoder.DpiX > 0 ? decoder.DpiX : 96,
                                                    decoder.DpiY > 0 ? decoder.DpiY : 96,
                                                    pixels);
                                                await encoder.FlushAsync();
                                            }

                                            if (!File.Exists(imgPath))
                                            {
                                                File.Move(tempPath, imgPath, overwrite: true);
                                            }
                                            else
                                            {
                                                TryDeleteFile(tempPath);
                                            }
                                        }
                                        catch
                                        {
                                            TryDeleteFile(tempPath);
                                            throw;
                                        }
                                    }

                                    persistedPath = imgPath;
                                    persistTcs.TrySetResult(persistedPath);

                                    if (!string.IsNullOrEmpty(persistedPath))
                                    {
                                        DispatcherQueue?.TryEnqueue(() =>
                                        {
                                            if (_screenshotCueGeneration == cueGeneration && string.IsNullOrWhiteSpace(_activeScreenshotFilePath))
                                            {
                                                _activeScreenshotFilePath = persistedPath;
                                            }
                                        });

                                        var imgItem = CreateClipboardItem(
                                            $"Copied Image ({dims})",
                                            sourceApp,
                                            DateTime.Now.ToString("HH:mm"),
                                            isImage: true,
                                            imagePath: persistedPath,
                                            imageDimensions: dims);
                                        UpsertClipboardItemOnUI(imgItem, sourceApp);
                                    }
                                }
                                catch
                                {
                                    thumbReadyTcs.TrySetResult(false);
                                    persistTcs.TrySetResult(persistedPath);
                                }
                            });

                            await thumbReadyTcs.Task;
                            return;
                        }

                        var bmpResult = await Task.Run(async () =>
                        {
                            using var stream = await bmpRef.OpenReadAsync();
                            var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(stream);
                            uint w = decoder.PixelWidth;
                            uint h = decoder.PixelHeight;
                            if (w == 0 || h == 0)
                                return (ImgPath: (string)null, Dims: (string)null);

                            var pixelProvider = await decoder.GetPixelDataAsync();
                            byte[] pixels = pixelProvider.DetachPixelData();
                            string hash = ComputeImageHash(pixels, w, h);
                            string imgPath = Path.Combine(imagesDir, $"clip_{hash}.png");

                            if (!ClipboardCapturePolicy.IsTrackedImagePath(imgPath, trackedImagePaths) && !File.Exists(imgPath))
                            {
                                Directory.CreateDirectory(imagesDir);
                                string tempPath = Path.Combine(imagesDir, $"clip_{hash}_{Guid.NewGuid():N}.tmp");
                                try
                                {
                                    using (var fs = File.Open(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                                    using (var ras = fs.AsRandomAccessStream())
                                    {
                                        var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(
                                            Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, ras);
                                        encoder.SetPixelData(
                                            decoder.BitmapPixelFormat,
                                            decoder.BitmapAlphaMode,
                                            w,
                                            h,
                                            decoder.DpiX > 0 ? decoder.DpiX : 96,
                                            decoder.DpiY > 0 ? decoder.DpiY : 96,
                                            pixels);
                                        await encoder.FlushAsync();
                                    }

                                    if (!File.Exists(imgPath))
                                    {
                                        File.Move(tempPath, imgPath, overwrite: true);
                                    }
                                    else
                                    {
                                        TryDeleteFile(tempPath);
                                    }
                                }
                                catch
                                {
                                    TryDeleteFile(tempPath);
                                    throw;
                                }
                            }

                            return (ImgPath: imgPath, Dims: $"{w}×{h}");
                        });

                        if (!string.IsNullOrEmpty(bmpResult.ImgPath))
                        {
                            var imgItem = CreateClipboardItem(
                                $"Copied Image ({bmpResult.Dims})",
                                sourceApp,
                                DateTime.Now.ToString("HH:mm"),
                                isImage: true,
                                imagePath: bmpResult.ImgPath,
                                imageDimensions: bmpResult.Dims);
                            UpsertClipboardItemOnUI(imgItem, sourceApp);
                            return;
                        }
                    }
                }

                // 2. Capture Copied Image File from Explorer (StorageItems)
                if (candidateStoragePaths != null && candidateStoragePaths.Count > 0 && !string.IsNullOrEmpty(_clipboardImagesDir))
                {
                    string imagesDir = _clipboardImagesDir;
                    var fileResult = await Task.Run(() =>
                    {
                        string[] imgExts = { ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif" };
                        foreach (string sourcePath in candidateStoragePaths)
                        {
                            try
                            {
                                string ext = Path.GetExtension(sourcePath)?.ToLowerInvariant() ?? "";
                                if (!imgExts.Contains(ext) || !File.Exists(sourcePath))
                                    continue;

                                string fileName = Path.GetFileName(sourcePath);
                                string destPath = ClipboardCapturePolicy.ComputeExplorerImageDestPath(sourcePath, imagesDir);
                                if (string.IsNullOrEmpty(destPath))
                                    continue;

                                if (!File.Exists(destPath))
                                {
                                    Directory.CreateDirectory(imagesDir);
                                    string tempPath = Path.Combine(imagesDir, $"file_{Guid.NewGuid():N}.tmp");
                                    try
                                    {
                                        File.Copy(sourcePath, tempPath, overwrite: true);
                                        if (!File.Exists(destPath))
                                        {
                                            File.Move(tempPath, destPath, overwrite: true);
                                        }
                                        else
                                        {
                                            TryDeleteFile(tempPath);
                                        }
                                    }
                                    catch
                                    {
                                        TryDeleteFile(tempPath);
                                        throw;
                                    }
                                }

                                return (FileName: fileName, DestPath: destPath, FormatLabel: ext.TrimStart('.').ToUpperInvariant());
                            }
                            catch
                            {
                                // Source file may have been deleted or locked before copy; degrade safely
                            }
                        }
                        return (FileName: (string)null, DestPath: (string)null, FormatLabel: (string)null);
                    });

                    if (!string.IsNullOrEmpty(fileResult.DestPath))
                    {
                        string sourceApp = await sourceAppTask;
                        var imgItem = CreateClipboardItem(
                            fileResult.FileName,
                            sourceApp,
                            DateTime.Now.ToString("HH:mm"),
                            isImage: true,
                            imagePath: fileResult.DestPath,
                            imageDimensions: fileResult.FormatLabel);
                        UpsertClipboardItemOnUI(imgItem, sourceApp);
                        return;
                    }
                }

                // 3. Capture Copied Text (Single-line or Multi-line)
                if (dataPackageView.Contains(StandardDataFormats.Text))
                {
                    string text = (await dataPackageView.GetTextAsync())?.Trim();
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        text = ClipboardCapturePolicy.TruncateCapturedText(text);
                        string sourceApp = await sourceAppTask;
                        var textItem = CreateClipboardItem(text, sourceApp, DateTime.Now.ToString("HH:mm"));
                        UpsertClipboardItemOnUI(textItem, sourceApp);
                    }
                }
            }
            catch { }
            finally
            {
                bool shouldRescan = false;
                try
                {
                    uint currentSeq = GetClipboardSequenceNumber();
                    if (!_clipboardSequenceTracker.IsSuppressed(currentSeq) &&
                        (currentSeq != capturedSeq || (currentSeq == 0 && _clipboardCapturePending)))
                    {
                        shouldRescan = true;
                    }
                }
                catch
                {
                    shouldRescan = _clipboardCapturePending;
                }

                _clipboardCapturePending = false;
                _clipboardCaptureInFlight = false;

                if (shouldRescan && !_isSettingClipboardInternally)
                {
                    DispatcherQueue?.TryEnqueue(() => _ = CaptureCurrentClipboardAsync());
                }
            }
        }

        private void RefreshClipboardFilter(bool announce = true)
        {
            _clipboardSearchDebounceTimer?.Stop();
            string query = ClipboardSearchBox?.Text?.Trim() ?? "";
            _clipboardFilterBuffer.Clear();
            bool hasQuery = !string.IsNullOrWhiteSpace(query);
            for (int i = 0; i < _allClipboardItems.Count; i++)
            {
                var item = _allClipboardItems[i];
                if (item.IsPinned && (!hasQuery || ClipboardSecurityHelper.MatchesSearchQuery(item.Text, item.SourceApp, item.IsImage, item.IsMasked, query)))
                {
                    _clipboardFilterBuffer.Add(item);
                }
            }
            for (int i = 0; i < _allClipboardItems.Count; i++)
            {
                var item = _allClipboardItems[i];
                if (!item.IsPinned && (!hasQuery || ClipboardSecurityHelper.MatchesSearchQuery(item.Text, item.SourceApp, item.IsImage, item.IsMasked, query)))
                {
                    _clipboardFilterBuffer.Add(item);
                }
            }
            _filteredClipboardHistory.ReplaceAll(_clipboardFilterBuffer);

            if (ClipboardEmptyStateText != null && ClipboardListView != null)
            {
                bool wasVisible = ClipboardEmptyStateText.Visibility == Visibility.Visible;
                bool isVisible = _filteredClipboardHistory.Count == 0;
                ClipboardEmptyStateText.Visibility = isVisible ? Visibility.Visible : Visibility.Collapsed;
                ClipboardListView.Visibility = isVisible ? Visibility.Collapsed : Visibility.Visible;
                if (announce && isVisible && !wasVisible)
                {
                    _accessibilityAnnouncer?.AnnounceStatus(ClipboardEmptyStateText.Text, "islandos-clipboard-status");
                }
            }
        }

        private void ClipboardSearchDebounceTimer_Tick(object sender, object e)
        {
            _clipboardSearchDebounceTimer.Stop();
            RefreshClipboardFilter();
            RecalculateTargetSize();
        }

        private void SetClipboardSearchOpen(bool open)
        {
            if (ClipboardSearchContainer != null) ClipboardSearchContainer.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            if (ClipboardHeaderTitle != null) ClipboardHeaderTitle.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
            if (ClipboardSearchToggleBtn != null)
            {
                ClipboardSearchToggleBtn.Background = open ? GetCachedBrush(0xFF, 0x24, 0x26, 0x2C) : GetCachedBrush(0xFF, 0x18, 0x1A, 0x1F);
                ClipboardSearchToggleBtn.BorderBrush = GetCachedBrush(0, 0, 0, 0);
            }
            if (open)
            {
                PromoteInputFocusForTextInput(ClipboardSearchBox);
            }
            else if (ClipboardSearchBox != null && !string.IsNullOrEmpty(ClipboardSearchBox.Text))
            {
                ClipboardSearchBox.Text = "";
                _clipboardSearchDebounceTimer?.Stop();
                RefreshClipboardFilter();
            }
        }


        private void ClipboardSearchToggle_Click(object sender, RoutedEventArgs e)
        {
            bool isOpen = ClipboardSearchContainer?.Visibility == Visibility.Visible;
            SetClipboardSearchOpen(!isOpen);
        }

        private void ClipboardSearchBox_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Escape)
            {
                e.Handled = true;
                _suppressTextInputBlurDemote = true;
                SetClipboardSearchOpen(false);
                ClipboardSearchToggleBtn?.Focus(FocusState.Programmatic);
            }
        }

        private void ClipboardSearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!_isUiInitialized) return;
            _clipboardSearchDebounceTimer?.Stop();
            _clipboardSearchDebounceTimer?.Start();
        }

        private void ClearClipboard_Click(object sender, RoutedEventArgs e)
        {
            var removed = _allClipboardItems.Where(c => !c.IsPinned).ToList();
            _allClipboardItems.RemoveAll(c => !c.IsPinned);
            foreach (var item in removed)
            {
                DeleteOrphanedClipboardImage(item.ImagePath);
            }
            SaveClipboardHistory();
            _clipboardSearchDebounceTimer?.Stop();
            RefreshClipboardFilter();
            RecalculateTargetSize();
        }

        private static void TrySendCtrlVPaste()
        {
            try
            {
                var inputs = new INPUT[]
                {
                    new INPUT
                    {
                        type = INPUT_KEYBOARD,
                        U = new InputUnion { ki = new KEYBDINPUT { wVk = VK_CONTROL } }
                    },
                    new INPUT
                    {
                        type = INPUT_KEYBOARD,
                        U = new InputUnion { ki = new KEYBDINPUT { wVk = VK_V } }
                    },
                    new INPUT
                    {
                        type = INPUT_KEYBOARD,
                        U = new InputUnion { ki = new KEYBDINPUT { wVk = VK_V, dwFlags = KEYEVENTF_KEYUP } }
                    },
                    new INPUT
                    {
                        type = INPUT_KEYBOARD,
                        U = new InputUnion { ki = new KEYBDINPUT { wVk = VK_CONTROL, dwFlags = KEYEVENTF_KEYUP } }
                    }
                };
                SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
            }
            catch
            {
                // UIPI or OS input restrictions: keep item on clipboard and island collapsed.
            }
        }

        private void ClipboardListView_ItemClick(object sender, ItemClickEventArgs e)
        {
            RunUiAction(nameof(ClipboardListView_ItemClick), async () =>
            {
                if (e.ClickedItem is ClipboardItem item)
                {
                    bool clipboardWritten = false;
                    try
                    {
                        PlayTactileButtonClick();
                        var package = new DataPackage();
                        if (item.IsImage && !string.IsNullOrWhiteSpace(item.ImagePath) && File.Exists(item.ImagePath))
                        {
                            var storageFile = await StorageFile.GetFileFromPathAsync(item.ImagePath);
                            package.SetBitmap(Windows.Storage.Streams.RandomAccessStreamReference.CreateFromFile(storageFile));
                            package.SetStorageItems(new IStorageItem[] { storageFile });
                        }
                        else
                        {
                            package.SetText(item.Text ?? "");
                        }

                        _isSettingClipboardInternally = true;
                        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
                        Windows.ApplicationModel.DataTransfer.Clipboard.Flush();
                        clipboardWritten = true;
                        try
                        {
                            _clipboardSequenceTracker.MarkSuppressed(GetClipboardSequenceNumber());
                        }
                        catch { }
                    }
                    finally
                    {
                        _isSettingClipboardInternally = false;
                    }

                    if (clipboardWritten)
                    {
                        bool focusRestored = CollapseIsland(restorePreviousFocus: true);
                        if (focusRestored)
                        {
                            await Task.Delay(40);
                            IntPtr currentForeground = IntPtr.Zero;
                            try { currentForeground = GetForegroundWindow(); } catch { }
                            if (ClipboardCapturePolicy.ShouldInjectPaste(focusRestored, currentForeground, _hwnd))
                            {
                                TrySendCtrlVPaste();
                            }
                        }
                    }
                }
            });
        }

        private void ClipboardItem_DragStarting(UIElement sender, DragStartingEventArgs args)
        {
            RunUiAction(nameof(ClipboardItem_DragStarting), async () =>
            {
                if (sender is FrameworkElement fe && fe.Tag is string id)
                {
                    var item = _allClipboardItems.FirstOrDefault(c => c.Id == id);
                    if (item == null)
                    {
                        args.Cancel = true;
                        return;
                    }

                    _isDraggingFromShelf = true;
                    CancelPendingDragDwell();
                    args.Data.RequestedOperation = DataPackageOperation.Copy;

                    if (item.IsImage && !string.IsNullOrWhiteSpace(item.ImagePath) && File.Exists(item.ImagePath))
                    {
                        var deferral = args.GetDeferral();
                        try
                        {
                            var storageFile = await StorageFile.GetFileFromPathAsync(item.ImagePath);
                            args.Data.SetStorageItems(new IStorageItem[] { storageFile }, readOnly: false);
                            args.Data.SetBitmap(Windows.Storage.Streams.RandomAccessStreamReference.CreateFromFile(storageFile));
                        }
                        finally
                        {
                            deferral.Complete();
                        }
                    }
                    else
                    {
                        string text = item.Text ?? "";
                        args.Data.SetText(text);
                        if (Uri.TryCreate(text.Trim(), UriKind.Absolute, out Uri uri) &&
                            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                        {
                            try { args.Data.SetWebLink(uri); } catch { }
                        }
                    }
                }
            });
        }

        private void ClipboardItem_DropCompleted(UIElement sender, DropCompletedEventArgs args)
        {
            _isDraggingFromShelf = false;
            _lastExpandTick = Environment.TickCount64;
        }

        private void ToggleMaskClipboard_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement b && b.Tag is string id)
            {
                var item = _allClipboardItems.FirstOrDefault(c => c.Id == id);
                if (item != null)
                {
                    item.IsMasked = !item.IsMasked;
                    SaveClipboardHistory();
                    RefreshClipboardFilter();
                    if (!item.IsMasked && item.IsImage && ClipboardListView?.ContainerFromItem(item) != null)
                    {
                        QueueClipboardThumbnailLoad(item);
                    }
                }
            }
        }

        private void TogglePinClipboard_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement b && b.Tag is string id)
            {
                var item = _allClipboardItems.FirstOrDefault(c => c.Id == id);
                if (item != null)
                {
                    item.IsPinned = !item.IsPinned;
                    SaveClipboardHistory();
                    _clipboardSearchDebounceTimer?.Stop();
                    RefreshClipboardFilter();
                }
            }
        }

        private void DeleteClipboardItem_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && b.Tag is string id)
            {
                var item = _allClipboardItems.FirstOrDefault(c => c.Id == id);
                if (item != null)
                {
                    _allClipboardItems.Remove(item);
                    DeleteOrphanedClipboardImage(item.ImagePath);
                    SaveClipboardHistory();
                    _clipboardSearchDebounceTimer?.Stop();
                    RefreshClipboardFilter();
                    RecalculateTargetSize();
                }
            }
        }

    }
}
