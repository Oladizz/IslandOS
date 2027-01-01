using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
#if !ISLANDOS_NO_WINRT
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
#endif

namespace IslandOS.UI
{
    public enum ShelfImageResizeMode
    {
        Percentage,
        TargetWidth
    }

    public readonly struct ShelfImageResizePreset
    {
        public ShelfImageResizePreset(string tag, string suffix, string displayLabel, ShelfImageResizeMode mode, int value)
        {
            Tag = tag;
            Suffix = suffix;
            DisplayLabel = displayLabel;
            Mode = mode;
            Value = value;
        }

        public string Tag { get; }
        public string Suffix { get; }
        public string DisplayLabel { get; }
        public ShelfImageResizeMode Mode { get; }
        public int Value { get; }
    }

    public enum ShelfImageFormat
    {
        Png,
        Jpeg,
        Webp,
        Bmp
    }

    public sealed class ShelfActionResult
    {
        private ShelfActionResult(bool success, string outputPath, string statusMessage, int processedCount, int skippedCount)
        {
            Success = success;
            OutputPath = outputPath ?? string.Empty;
            StatusMessage = statusMessage ?? string.Empty;
            ProcessedCount = processedCount;
            SkippedCount = skippedCount;
        }

        public bool Success { get; }
        public string OutputPath { get; }
        public string StatusMessage { get; }
        public int ProcessedCount { get; }
        public int SkippedCount { get; }

        public static ShelfActionResult Ok(string outputPath, string statusMessage, int processedCount = 1, int skippedCount = 0) =>
            new ShelfActionResult(true, outputPath, statusMessage, processedCount, skippedCount);

        public static ShelfActionResult Fail(string statusMessage, int skippedCount = 0) =>
            new ShelfActionResult(false, string.Empty, statusMessage, 0, skippedCount);
    }

    /// <summary>
    /// Native .NET (System.IO.Compression) and WinRT (Windows.Graphics.Imaging) file actions
    /// for Shelf cards and batch Zip All. Designed for zero idle memory overhead and non-destructive outputs.
    /// </summary>
    public static class ShelfFileActionService
    {
        private static readonly HashSet<string> SupportedImageExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".png",
            ".jpg",
            ".jpeg",
            ".webp",
            ".bmp"
        };

        // WIC container format GUID for WebP encoder (GUID_ContainerFormatWebp).
        private static readonly Guid WebpEncoderGuid = new Guid("e094b0e2-67f2-45b3-b0ea-115337ca7cf3");

        private const int WincodecErrComponentNotFound = unchecked((int)0x88982F50);

        public static bool IsSupportedImageFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return false;
            }

            string ext = Path.GetExtension(path);
            return !string.IsNullOrEmpty(ext) && SupportedImageExtensions.Contains(ext);
        }

        public static string BuildExplorerSelectArguments(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                return string.Empty;
            }

            string sanitized = filePath.Trim().Replace("\"", string.Empty, StringComparison.Ordinal);
            return $"/select,\"{sanitized}\"";
        }

        public static bool TryParseResizeTag(string tag, out ShelfImageResizePreset preset)
        {
            preset = default;
            if (string.IsNullOrWhiteSpace(tag))
            {
                return false;
            }

            string trimmed = tag.Trim();
            if (trimmed.StartsWith("scale:", StringComparison.OrdinalIgnoreCase))
            {
                string rawVal = trimmed.Substring("scale:".Length);
                if (int.TryParse(rawVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out int pct) && pct > 0 && pct <= 400)
                {
                    preset = new ShelfImageResizePreset(trimmed, $"{pct}pct", $"{pct}%", ShelfImageResizeMode.Percentage, pct);
                    return true;
                }
            }
            else if (trimmed.StartsWith("width:", StringComparison.OrdinalIgnoreCase))
            {
                string rawVal = trimmed.Substring("width:".Length);
                if (int.TryParse(rawVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out int width) && width > 0 && width <= 16384)
                {
                    preset = new ShelfImageResizePreset(trimmed, $"{width}w", $"{width} px", ShelfImageResizeMode.TargetWidth, width);
                    return true;
                }
            }

            return false;
        }

        public static bool TryParseFormatTag(string tag, out ShelfImageFormat format)
        {
            format = default;
            if (string.IsNullOrWhiteSpace(tag))
            {
                return false;
            }

            switch (tag.Trim().ToLowerInvariant())
            {
                case "png":
                    format = ShelfImageFormat.Png;
                    return true;
                case "jpg":
                case "jpeg":
                    format = ShelfImageFormat.Jpeg;
                    return true;
                case "webp":
                    format = ShelfImageFormat.Webp;
                    return true;
                case "bmp":
                    format = ShelfImageFormat.Bmp;
                    return true;
                default:
                    return false;
            }
        }

        public static bool TryGetFormatFromExtension(string path, out ShelfImageFormat format)
        {
            format = default;
            if (string.IsNullOrWhiteSpace(path))
            {
                return false;
            }

            string ext = Path.GetExtension(path)?.TrimStart('.');
            return TryParseFormatTag(ext, out format);
        }

        public static string GetExtensionForFormat(ShelfImageFormat format) => format switch
        {
            ShelfImageFormat.Png => ".png",
            ShelfImageFormat.Jpeg => ".jpg",
            ShelfImageFormat.Webp => ".webp",
            ShelfImageFormat.Bmp => ".bmp",
            _ => ".png"
        };

        public static string GetDisplayNameForFormat(ShelfImageFormat format) => format switch
        {
            ShelfImageFormat.Png => "PNG",
            ShelfImageFormat.Jpeg => "JPEG",
            ShelfImageFormat.Webp => "WebP",
            ShelfImageFormat.Bmp => "BMP",
            _ => "PNG"
        };

        public static (uint Width, uint Height) CalculateResizedDimensions(uint sourceWidth, uint sourceHeight, ShelfImageResizePreset preset)
        {
            if (sourceWidth == 0 || sourceHeight == 0)
            {
                throw new ArgumentOutOfRangeException(nameof(sourceWidth), "Source image dimensions must be positive.");
            }

            if (preset.Mode == ShelfImageResizeMode.Percentage)
            {
                double scale = preset.Value / 100.0;
                uint w = Math.Max(1u, (uint)Math.Round(sourceWidth * scale, MidpointRounding.AwayFromZero));
                uint h = Math.Max(1u, (uint)Math.Round(sourceHeight * scale, MidpointRounding.AwayFromZero));
                return (w, h);
            }
            else
            {
                uint targetW = (uint)Math.Max(1, preset.Value);
                double ratio = (double)targetW / sourceWidth;
                uint targetH = Math.Max(1u, (uint)Math.Round(sourceHeight * ratio, MidpointRounding.AwayFromZero));
                return (targetW, targetH);
            }
        }

        public static string BuildZipAllBaseName(DateTime timestamp)
        {
            return $"Shelf_Archive_{timestamp.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture)}";
        }

        public static string GetUniqueOutputPath(string directory, string baseName, string extension, Func<string, bool> fileExists = null)
        {
            if (string.IsNullOrWhiteSpace(directory))
            {
                throw new ArgumentException("Output directory cannot be empty.", nameof(directory));
            }

            string cleanBase = string.IsNullOrWhiteSpace(baseName) ? "output" : baseName.Trim();
            string cleanExt = string.IsNullOrWhiteSpace(extension)
                ? string.Empty
                : (extension.StartsWith(".", StringComparison.Ordinal) ? extension : "." + extension);

            var existsCheck = fileExists ?? File.Exists;
            string candidate = Path.Combine(directory, cleanBase + cleanExt);
            if (!existsCheck(candidate))
            {
                return candidate;
            }

            for (int suffix = 2; suffix < 10000; suffix++)
            {
                candidate = Path.Combine(directory, $"{cleanBase} ({suffix}){cleanExt}");
                if (!existsCheck(candidate))
                {
                    return candidate;
                }
            }

            return Path.Combine(directory, $"{cleanBase}_{Guid.NewGuid():N}{cleanExt}");
        }

        public static string CreateUniqueEntryName(string fileName, HashSet<string> usedEntryNames)
        {
            string cleanName = string.IsNullOrWhiteSpace(fileName) ? "file" : Path.GetFileName(fileName);
            if (usedEntryNames.Add(cleanName))
            {
                return cleanName;
            }

            string stem = Path.GetFileNameWithoutExtension(cleanName);
            string ext = Path.GetExtension(cleanName);
            for (int suffix = 2; suffix < 10000; suffix++)
            {
                string candidate = $"{stem} ({suffix}){ext}";
                if (usedEntryNames.Add(candidate))
                {
                    return candidate;
                }
            }

            string fallback = $"{stem}_{Guid.NewGuid():N}{ext}";
            usedEntryNames.Add(fallback);
            return fallback;
        }

        public static Task<ShelfActionResult> ZipSingleFileAsync(
            string sourcePath,
            string outputDirectoryOverride = null,
            CancellationToken cancellationToken = default)
        {
            return Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
                {
                    string missingName = string.IsNullOrWhiteSpace(sourcePath) ? "file" : Path.GetFileName(sourcePath);
                    return ShelfActionResult.Fail($"File not found: {missingName}");
                }

                string fileName = Path.GetFileName(sourcePath);
                string outputDir = !string.IsNullOrWhiteSpace(outputDirectoryOverride)
                    ? outputDirectoryOverride
                    : Path.GetDirectoryName(sourcePath);

                if (string.IsNullOrWhiteSpace(outputDir))
                {
                    outputDir = Path.GetTempPath();
                }

                string baseName = Path.GetFileNameWithoutExtension(sourcePath);
                string destZipPath = GetUniqueOutputPath(outputDir, baseName, ".zip");

                try
                {
                    using (var archive = ZipFile.Open(destZipPath, ZipArchiveMode.Create))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        archive.CreateEntryFromFile(sourcePath, fileName, CompressionLevel.Optimal);
                    }

                    return ShelfActionResult.Ok(
                        destZipPath,
                        $"Zipped {fileName} → {Path.GetFileName(destZipPath)}",
                        processedCount: 1);
                }
                catch (OperationCanceledException)
                {
                    TryDeletePartialFile(destZipPath);
                    return ShelfActionResult.Fail("Zip canceled.");
                }
                catch (IOException)
                {
                    TryDeletePartialFile(destZipPath);
                    return ShelfActionResult.Fail($"File is in use or locked: {fileName}");
                }
                catch (UnauthorizedAccessException)
                {
                    TryDeletePartialFile(destZipPath);
                    return ShelfActionResult.Fail($"Permission denied zipping {fileName}");
                }
                catch (Exception ex)
                {
                    TryDeletePartialFile(destZipPath);
                    return ShelfActionResult.Fail($"Zip failed: {ex.Message}");
                }
            }, cancellationToken);
        }

        public static Task<ShelfActionResult> ZipMultipleFilesAsync(
            IReadOnlyList<string> sourcePaths,
            DateTime? timestamp = null,
            string outputDirectoryOverride = null,
            CancellationToken cancellationToken = default)
        {
            var snapshot = sourcePaths != null ? sourcePaths.ToList() : new List<string>();
            DateTime stamp = timestamp ?? DateTime.Now;

            return Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();

                var existingPaths = new List<string>();
                int missingCount = 0;

                foreach (string path in snapshot)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                    {
                        existingPaths.Add(path);
                    }
                    else
                    {
                        missingCount++;
                    }
                }

                if (existingPaths.Count < 2)
                {
                    return ShelfActionResult.Fail(
                        existingPaths.Count == 0
                            ? "No staged files exist on disk to zip."
                            : "Need at least 2 existing files to zip.",
                        skippedCount: missingCount);
                }

                string outputDir = !string.IsNullOrWhiteSpace(outputDirectoryOverride)
                    ? outputDirectoryOverride
                    : Path.GetDirectoryName(existingPaths[0]);

                if (string.IsNullOrWhiteSpace(outputDir) || !Directory.Exists(outputDir))
                {
                    outputDir = Path.GetTempPath();
                }

                string baseName = BuildZipAllBaseName(stamp);
                string destZipPath = GetUniqueOutputPath(outputDir, baseName, ".zip");
                var usedEntryNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                try
                {
                    using (var archive = ZipFile.Open(destZipPath, ZipArchiveMode.Create))
                    {
                        foreach (string path in existingPaths)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            string entryName = CreateUniqueEntryName(Path.GetFileName(path), usedEntryNames);
                            archive.CreateEntryFromFile(path, entryName, CompressionLevel.Optimal);
                        }
                    }

                    string archiveName = Path.GetFileName(destZipPath);
                    string skippedNote = missingCount > 0 ? $" ({missingCount} missing skipped)" : string.Empty;
                    return ShelfActionResult.Ok(
                        destZipPath,
                        $"Zipped {existingPaths.Count} files → {archiveName}{skippedNote}",
                        processedCount: existingPaths.Count,
                        skippedCount: missingCount);
                }
                catch (OperationCanceledException)
                {
                    TryDeletePartialFile(destZipPath);
                    return ShelfActionResult.Fail("Zip All canceled.");
                }
                catch (IOException)
                {
                    TryDeletePartialFile(destZipPath);
                    return ShelfActionResult.Fail("Zip All failed: one or more files are locked.");
                }
                catch (UnauthorizedAccessException)
                {
                    TryDeletePartialFile(destZipPath);
                    return ShelfActionResult.Fail("Zip All failed: permission denied.");
                }
                catch (Exception ex)
                {
                    TryDeletePartialFile(destZipPath);
                    return ShelfActionResult.Fail($"Zip All failed: {ex.Message}");
                }
            }, cancellationToken);
        }

#if !ISLANDOS_NO_WINRT
        public static Task<ShelfActionResult> ResizeImageAsync(
            string sourcePath,
            ShelfImageResizePreset preset,
            CancellationToken cancellationToken = default)
        {
            return Task.Run(async () =>
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
                {
                    string missingName = string.IsNullOrWhiteSpace(sourcePath) ? "image" : Path.GetFileName(sourcePath);
                    return ShelfActionResult.Fail($"File not found: {missingName}");
                }

                if (!TryGetFormatFromExtension(sourcePath, out ShelfImageFormat format))
                {
                    return ShelfActionResult.Fail("Unsupported image format.");
                }

                string outputDir = Path.GetDirectoryName(sourcePath);
                if (string.IsNullOrWhiteSpace(outputDir))
                {
                    outputDir = Path.GetTempPath();
                }

                string baseName = $"{Path.GetFileNameWithoutExtension(sourcePath)}_{preset.Suffix}";
                string ext = Path.GetExtension(sourcePath);
                string destPath = GetUniqueOutputPath(outputDir, baseName, ext);

                return await TransformImageCoreAsync(
                    sourcePath,
                    destPath,
                    format,
                    preset,
                    cancellationToken).ConfigureAwait(false);
            }, cancellationToken);
        }

        public static Task<ShelfActionResult> ConvertImageAsync(
            string sourcePath,
            ShelfImageFormat targetFormat,
            CancellationToken cancellationToken = default)
        {
            return Task.Run(async () =>
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
                {
                    string missingName = string.IsNullOrWhiteSpace(sourcePath) ? "image" : Path.GetFileName(sourcePath);
                    return ShelfActionResult.Fail($"File not found: {missingName}");
                }

                if (!IsSupportedImageFile(sourcePath))
                {
                    return ShelfActionResult.Fail("Unsupported image format.");
                }

                string outputDir = Path.GetDirectoryName(sourcePath);
                if (string.IsNullOrWhiteSpace(outputDir))
                {
                    outputDir = Path.GetTempPath();
                }

                string baseName = Path.GetFileNameWithoutExtension(sourcePath);
                string ext = GetExtensionForFormat(targetFormat);
                string destPath = GetUniqueOutputPath(outputDir, baseName, ext);

                return await TransformImageCoreAsync(
                    sourcePath,
                    destPath,
                    targetFormat,
                    resizePreset: null,
                    cancellationToken).ConfigureAwait(false);
            }, cancellationToken);
        }

        private static async Task<ShelfActionResult> TransformImageCoreAsync(
            string sourcePath,
            string destPath,
            ShelfImageFormat targetFormat,
            ShelfImageResizePreset? resizePreset,
            CancellationToken cancellationToken)
        {
            string sourceName = Path.GetFileName(sourcePath);
            try
            {
                using SoftwareBitmap bitmap = await DecodeImageAsync(sourcePath, resizePreset, targetFormat, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();

                await EncodeImageAsync(destPath, bitmap, targetFormat, cancellationToken).ConfigureAwait(false);

                string destName = Path.GetFileName(destPath);
                string message = resizePreset.HasValue
                    ? $"Resized {sourceName} ({bitmap.PixelWidth}×{bitmap.PixelHeight}) → {destName}"
                    : $"Converted {sourceName} to {GetDisplayNameForFormat(targetFormat)} → {destName}";

                return ShelfActionResult.Ok(destPath, message, processedCount: 1);
            }
            catch (OperationCanceledException)
            {
                TryDeletePartialFile(destPath);
                return ShelfActionResult.Fail("Image action canceled.");
            }
            catch (COMException ex) when (ex.HResult == WincodecErrComponentNotFound && targetFormat == ShelfImageFormat.Webp)
            {
                TryDeletePartialFile(destPath);
                return ShelfActionResult.Fail("WebP encoding requires Windows WebP Image Extensions.");
            }
            catch (IOException)
            {
                TryDeletePartialFile(destPath);
                return ShelfActionResult.Fail($"File is in use or locked: {sourceName}");
            }
            catch (UnauthorizedAccessException)
            {
                TryDeletePartialFile(destPath);
                return ShelfActionResult.Fail($"Permission denied saving {Path.GetFileName(destPath)}");
            }
            catch (Exception ex)
            {
                TryDeletePartialFile(destPath);
                return ShelfActionResult.Fail($"Image transform failed: {ex.Message}");
            }
        }

        private static async Task<SoftwareBitmap> DecodeImageAsync(
            string sourcePath,
            ShelfImageResizePreset? resizePreset,
            ShelfImageFormat targetFormat,
            CancellationToken cancellationToken)
        {
            await using var inputStream = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var inputRas = inputStream.AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(inputRas).AsTask(cancellationToken).ConfigureAwait(false);

            uint orientedWidth = decoder.OrientedPixelWidth;
            uint orientedHeight = decoder.OrientedPixelHeight;
            bool isOrientationSwapped = decoder.PixelWidth != orientedWidth || decoder.PixelHeight != orientedHeight;

            var transform = new BitmapTransform
            {
                InterpolationMode = BitmapInterpolationMode.Fant
            };

            if (resizePreset.HasValue)
            {
                var (targetW, targetH) = CalculateResizedDimensions(orientedWidth, orientedHeight, resizePreset.Value);
                // BitmapTransform scales before ExifOrientationMode rotation is applied.
                transform.ScaledWidth = isOrientationSwapped ? targetH : targetW;
                transform.ScaledHeight = isOrientationSwapped ? targetW : targetH;
            }

            BitmapAlphaMode alphaMode = targetFormat == ShelfImageFormat.Jpeg || targetFormat == ShelfImageFormat.Bmp
                ? BitmapAlphaMode.Ignore
                : BitmapAlphaMode.Premultiplied;

            return await decoder.GetSoftwareBitmapAsync(
                BitmapPixelFormat.Bgra8,
                alphaMode,
                transform,
                ExifOrientationMode.RespectExifOrientation,
                ColorManagementMode.ColorManageToSRgb).AsTask(cancellationToken).ConfigureAwait(false);
        }

        private static async Task EncodeImageAsync(
            string destPath,
            SoftwareBitmap bitmap,
            ShelfImageFormat targetFormat,
            CancellationToken cancellationToken)
        {
            Guid encoderId = GetEncoderId(targetFormat);
            await using var outputStream = new FileStream(destPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            using var outputRas = outputStream.AsRandomAccessStream();

            BitmapEncoder encoder;
            if (targetFormat == ShelfImageFormat.Jpeg)
            {
                var propertySet = new BitmapPropertySet
                {
                    { "ImageQuality", new BitmapTypedValue(0.9f, Windows.Foundation.PropertyType.Single) }
                };
                encoder = await BitmapEncoder.CreateAsync(encoderId, outputRas, propertySet).AsTask(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                encoder = await BitmapEncoder.CreateAsync(encoderId, outputRas).AsTask(cancellationToken).ConfigureAwait(false);
            }

            encoder.SetSoftwareBitmap(bitmap);
            await encoder.FlushAsync().AsTask(cancellationToken).ConfigureAwait(false);
        }

        private static Guid GetEncoderId(ShelfImageFormat format) => format switch
        {
            ShelfImageFormat.Png => BitmapEncoder.PngEncoderId,
            ShelfImageFormat.Jpeg => BitmapEncoder.JpegEncoderId,
            ShelfImageFormat.Bmp => BitmapEncoder.BmpEncoderId,
            ShelfImageFormat.Webp => WebpEncoderGuid,
            _ => BitmapEncoder.PngEncoderId
        };
#endif

        private static void TryDeletePartialFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
                // Best-effort cleanup of partial output files.
            }
        }
    }
}
