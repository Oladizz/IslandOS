using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Security.Cryptography;
using Windows.Storage;
using Windows.Storage.Streams;

namespace IslandOS.UI
{
    /// <summary>
    /// 100% offline Windows.Media.Ocr wrapper powering iPhone-style Live Text:
    /// - Screen snapshot OCR for the Win+Shift+T interactive overlay
    /// - Image file OCR for Explorer right-click ("Copy Text from Image") and screenshot cues
    /// - Self-registration of the HKCU File Explorer context menu (no admin required)
    /// </summary>
    internal static class LiveTextOcrService
    {
        private const string ExplorerImageMenuSubkey = @"Software\Classes\SystemFileAssociations\image\shell\IslandOSCopyText";
        private const string ExplorerImageMenuCommandSubkey = ExplorerImageMenuSubkey + @"\command";
        private const string ExplorerImageMenuLabel = "Copy Text from Image";

        private const uint CF_UNICODETEXT = 13;
        private const uint GMEM_MOVEABLE = 0x0002;

        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool OpenClipboard(IntPtr hWndNewOwner);

        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EmptyClipboard();

        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseClipboard();

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr GlobalLock(IntPtr hMem);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalUnlock(IntPtr hMem);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr GlobalFree(IntPtr hMem);

        private static OcrEngine TryCreateOcrEngine()
        {
            if (!OperatingSystem.IsWindows()) return null;

            try
            {
                OcrEngine engine = OcrEngine.TryCreateFromUserProfileLanguages();
                if (engine != null) return engine;
            }
            catch { }

            try
            {
                OcrEngine enUs = OcrEngine.TryCreateFromLanguage(new Language("en-US"));
                if (enUs != null) return enUs;
            }
            catch { }

            try
            {
                Language firstLang = OcrEngine.AvailableRecognizerLanguages?.FirstOrDefault();
                if (firstLang != null)
                {
                    return OcrEngine.TryCreateFromLanguage(firstLang);
                }
            }
            catch { }

            return null;
        }

        public static Task<LiveTextDocument> RecognizeMonitorSnapshotAsync(
            ColorPickerSnapshot snapshot,
            DisplayMonitorInfo monitor,
            CancellationToken cancellationToken = default)
        {
            if (!OperatingSystem.IsWindows() || snapshot == null || monitor == null || monitor.Width <= 0 || monitor.Height <= 0)
            {
                return Task.FromResult(LiveTextDocument.Empty(monitor?.X ?? 0, monitor?.Y ?? 0, monitor?.Width ?? 0, monitor?.Height ?? 0));
            }

            cancellationToken.ThrowIfCancellationRequested();

            int srcW = monitor.Width;
            int srcH = monitor.Height;
            byte[] sliceBuffer = new byte[checked(srcW * srcH * 4)];
            if (!snapshot.CopyRegionBgra(monitor.X, monitor.Y, srcW, srcH, sliceBuffer))
            {
                return Task.FromResult(LiveTextDocument.Empty(monitor.X, monitor.Y, srcW, srcH));
            }

            return RecognizeMonitorBgraAsync(sliceBuffer, srcW, srcH, monitor.X, monitor.Y, cancellationToken);
        }

        public static async Task<LiveTextDocument> RecognizeMonitorBgraAsync(
            byte[] bgraBytes,
            int width,
            int height,
            int originX,
            int originY,
            CancellationToken cancellationToken = default)
        {
            if (!OperatingSystem.IsWindows() || bgraBytes == null || width <= 0 || height <= 0 || bgraBytes.Length < checked(width * height * 4))
            {
                return LiveTextDocument.Empty(originX, originY, width, height);
            }

            cancellationToken.ThrowIfCancellationRequested();

            OcrEngine engine = TryCreateOcrEngine();
            if (engine == null)
            {
                return LiveTextDocument.Empty(originX, originY, width, height);
            }

            int maxDim = (int)Math.Max(1, OcrEngine.MaxImageDimension);
            int ocrW = width;
            int ocrH = height;
            byte[] ocrBytes = bgraBytes;
            double scaleBackX = 1.0;
            double scaleBackY = 1.0;

            if (width > maxDim || height > maxDim)
            {
                double ratio = Math.Min((double)maxDim / width, (double)maxDim / height);
                ocrW = Math.Max(1, (int)Math.Floor(width * ratio));
                ocrH = Math.Max(1, (int)Math.Floor(height * ratio));
                ocrBytes = DownscaleBgraNearest(bgraBytes, width, height, ocrW, ocrH);
                scaleBackX = (double)width / ocrW;
                scaleBackY = (double)height / ocrH;
            }

            IBuffer winrtBuf = CryptographicBuffer.CreateFromByteArray(ocrBytes);
            using SoftwareBitmap bitmap = SoftwareBitmap.CreateCopyFromBuffer(
                winrtBuf,
                BitmapPixelFormat.Bgra8,
                ocrW,
                ocrH,
                BitmapAlphaMode.Premultiplied);

            cancellationToken.ThrowIfCancellationRequested();

            OcrResult result = await engine.RecognizeAsync(bitmap);
            return BuildDocument(result, originX, originY, width, height, scaleBackX, scaleBackY);
        }

        public static async Task<(bool Ok, string Text, int WordCount, string Error)> RecognizeImageFileAsync(string rawPath)
        {
            if (!OperatingSystem.IsWindows())
            {
                return (false, string.Empty, 0, "Windows OCR is only available on Windows.");
            }

            if (!LiveTextSelectionEngine.TryValidateOcrImagePath(rawPath, out string fullPath, out string validationError))
            {
                return (false, string.Empty, 0, validationError);
            }

            OcrEngine engine = TryCreateOcrEngine();
            if (engine == null)
            {
                return (false, string.Empty, 0, "No Windows OCR language pack is installed.");
            }

            try
            {
                StorageFile file = await StorageFile.GetFileFromPathAsync(fullPath);
                using IRandomAccessStream stream = await file.OpenAsync(FileAccessMode.Read);
                BitmapDecoder decoder = await BitmapDecoder.CreateAsync(stream);

                uint w = decoder.PixelWidth;
                uint h = decoder.PixelHeight;
                if (w == 0 || h == 0)
                {
                    return (false, string.Empty, 0, "Image has zero dimensions.");
                }

                var transform = new BitmapTransform();
                uint maxDim = OcrEngine.MaxImageDimension;
                if (w > maxDim || h > maxDim)
                {
                    double ratio = Math.Min((double)maxDim / w, (double)maxDim / h);
                    transform.ScaledWidth = Math.Max(1u, (uint)Math.Floor(w * ratio));
                    transform.ScaledHeight = Math.Max(1u, (uint)Math.Floor(h * ratio));
                    transform.InterpolationMode = BitmapInterpolationMode.Linear;
                }

                using SoftwareBitmap bitmap = await decoder.GetSoftwareBitmapAsync(
                    BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Premultiplied,
                    transform,
                    ExifOrientationMode.RespectExifOrientation,
                    ColorManagementMode.DoNotColorManage);

                OcrResult result = await engine.RecognizeAsync(bitmap);
                LiveTextDocument doc = BuildDocument(result, 0, 0, (int)bitmap.PixelWidth, (int)bitmap.PixelHeight, 1.0, 1.0);
                string formatted = LiveTextSelectionEngine.FormatAllText(doc);
                return (true, formatted, doc.FlatWords.Count, string.Empty);
            }
            catch (Exception ex)
            {
                return (false, string.Empty, 0, ex.Message);
            }
        }

        public static int RunOcrImageCli(string rawPath)
        {
            try
            {
                var (ok, text, wordCount, error) = RecognizeImageFileAsync(rawPath).GetAwaiter().GetResult();
                if (!ok)
                {
                    Program.WriteAppLog($"LiveText CLI failed: {error}");
                    return 1;
                }

                if (string.IsNullOrWhiteSpace(text))
                {
                    Program.WriteAppLog("LiveText CLI: no readable text found in image.");
                    return 1;
                }

                if (!TrySetWin32ClipboardText(text))
                {
                    Program.WriteAppLog($"LiveText CLI: failed to copy {wordCount} words to clipboard.");
                    return 1;
                }

                return 0;
            }
            catch (Exception ex)
            {
                Program.WriteAppLog($"LiveText CLI exception: {ex.Message}");
                return 1;
            }
        }

        public static bool TrySetWin32ClipboardText(string text)
        {
            if (!OperatingSystem.IsWindows() || text == null) return false;

            bool opened = false;
            for (int attempt = 0; attempt < 5; attempt++)
            {
                if (OpenClipboard(IntPtr.Zero))
                {
                    opened = true;
                    break;
                }
                Thread.Sleep(20);
            }

            if (!opened) return false;

            IntPtr hGlobal = IntPtr.Zero;
            try
            {
                if (!EmptyClipboard()) return false;

                char[] chars = (text + "\0").ToCharArray();
                int byteCount = chars.Length * sizeof(char);
                hGlobal = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)byteCount);
                if (hGlobal == IntPtr.Zero) return false;

                IntPtr ptr = GlobalLock(hGlobal);
                if (ptr == IntPtr.Zero)
                {
                    GlobalFree(hGlobal);
                    hGlobal = IntPtr.Zero;
                    return false;
                }

                try
                {
                    Marshal.Copy(chars, 0, ptr, chars.Length);
                }
                finally
                {
                    GlobalUnlock(hGlobal);
                }

                if (SetClipboardData(CF_UNICODETEXT, hGlobal) == IntPtr.Zero)
                {
                    GlobalFree(hGlobal);
                    hGlobal = IntPtr.Zero;
                    return false;
                }

                // Ownership transferred to the clipboard subsystem on success.
                hGlobal = IntPtr.Zero;
                return true;
            }
            catch
            {
                if (hGlobal != IntPtr.Zero)
                {
                    try { GlobalFree(hGlobal); } catch { }
                }
                return false;
            }
            finally
            {
                try { CloseClipboard(); } catch { }
            }
        }

        public static void EnsureExplorerContextMenuRegistered()
        {
            if (!OperatingSystem.IsWindows()) return;

            try
            {
                string exePath = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exePath) ||
                    !exePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                    !File.Exists(exePath))
                {
                    return;
                }

                using RegistryKey shellKey = Registry.CurrentUser.CreateSubKey(ExplorerImageMenuSubkey, writable: true);
                if (shellKey != null)
                {
                    shellKey.SetValue(null, ExplorerImageMenuLabel, RegistryValueKind.String);
                    shellKey.SetValue("Icon", $"\"{exePath}\",0", RegistryValueKind.String);
                }

                using RegistryKey cmdKey = Registry.CurrentUser.CreateSubKey(ExplorerImageMenuCommandSubkey, writable: true);
                if (cmdKey != null)
                {
                    cmdKey.SetValue(null, $"\"{exePath}\" {LiveTextSelectionEngine.OcrImageCliFlag} \"%1\"", RegistryValueKind.String);
                }
            }
            catch
            {
                // Non-fatal: installer.iss also registers this key cleanly.
            }
        }

        private static LiveTextDocument BuildDocument(
            OcrResult result,
            int originX,
            int originY,
            int pixelW,
            int pixelH,
            double scaleBackX,
            double scaleBackY)
        {
            if (result?.Lines == null || result.Lines.Count == 0)
            {
                return LiveTextDocument.Empty(originX, originY, pixelW, pixelH);
            }

            var lines = new List<LiveTextLine>(result.Lines.Count);
            var flatWords = new List<LiveTextWord>();

            for (int lineIdx = 0; lineIdx < result.Lines.Count; lineIdx++)
            {
                OcrLine ocrLine = result.Lines[lineIdx];
                if (ocrLine?.Words == null || ocrLine.Words.Count == 0) continue;

                var lineWords = new List<LiveTextWord>(ocrLine.Words.Count);
                double minX = double.MaxValue;
                double minY = double.MaxValue;
                double maxR = double.MinValue;
                double maxB = double.MinValue;

                for (int wIdx = 0; wIdx < ocrLine.Words.Count; wIdx++)
                {
                    OcrWord ow = ocrLine.Words[wIdx];
                    string text = (ow?.Text ?? string.Empty).Trim();
                    if (text.Length == 0) continue;

                    double x = ow.BoundingRect.X * scaleBackX;
                    double y = ow.BoundingRect.Y * scaleBackY;
                    double w = Math.Max(1.0, ow.BoundingRect.Width * scaleBackX);
                    double h = Math.Max(1.0, ow.BoundingRect.Height * scaleBackY);

                    var word = new LiveTextWord(flatWords.Count, lines.Count, lineWords.Count, text, x, y, w, h);
                    flatWords.Add(word);
                    lineWords.Add(word);

                    if (x < minX) minX = x;
                    if (y < minY) minY = y;
                    if (x + w > maxR) maxR = x + w;
                    if (y + h > maxB) maxB = y + h;
                }

                if (lineWords.Count == 0) continue;

                string lineText = string.Join(" ", lineWords.Select(static w => w.Text));
                lines.Add(new LiveTextLine(
                    lines.Count,
                    lineText,
                    minX,
                    minY,
                    Math.Max(1.0, maxR - minX),
                    Math.Max(1.0, maxB - minY),
                    lineWords));
            }

            if (flatWords.Count == 0)
            {
                return LiveTextDocument.Empty(originX, originY, pixelW, pixelH);
            }

            return new LiveTextDocument(originX, originY, pixelW, pixelH, lines, flatWords);
        }

        private static byte[] DownscaleBgraNearest(byte[] src, int srcW, int srcH, int dstW, int dstH)
        {
            byte[] dst = new byte[checked(dstW * dstH * 4)];
            for (int y = 0; y < dstH; y++)
            {
                int sy = Math.Min(srcH - 1, (int)((long)y * srcH / dstH));
                int srcRow = sy * srcW * 4;
                int dstRow = y * dstW * 4;
                for (int x = 0; x < dstW; x++)
                {
                    int sx = Math.Min(srcW - 1, (int)((long)x * srcW / dstW));
                    int si = srcRow + (sx * 4);
                    int di = dstRow + (x * 4);
                    dst[di] = src[si];
                    dst[di + 1] = src[si + 1];
                    dst[di + 2] = src[si + 2];
                    dst[di + 3] = src[si + 3];
                }
            }
            return dst;
        }
    }
}
