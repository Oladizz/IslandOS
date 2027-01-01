using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace IslandOS.UI
{
    /// <summary>
    /// Captures the desktop screen to a PNG file using GDI BitBlt + WinRT BitmapEncoder,
    /// temporarily excluding the IslandOS overlay window so it never photobombs screenshots.
    /// </summary>
    internal static class ScreenshotService
    {
        private const int SRCCOPY = 0x00CC0020;
        private const int CAPTUREBLT = 0x40000000;
        private const uint BI_RGB = 0;
        private const uint DIB_RGB_COLORS = 0;

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFOHEADER
        {
            public uint biSize;
            public int biWidth;
            public int biHeight;
            public ushort biPlanes;
            public ushort biBitCount;
            public uint biCompression;
            public uint biSizeImage;
            public int biXPelsPerMeter;
            public int biYPelsPerMeter;
            public uint biClrUsed;
            public uint biClrImportant;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFO
        {
            public BITMAPINFOHEADER bmiHeader;
            public uint bmiColors;
        }

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int GetSystemMetrics(int nIndex);

        [DllImport("gdi32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeleteDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);

        [DllImport("gdi32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeleteObject(IntPtr ho);

        [DllImport("gdi32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr CreateDIBSection(
            IntPtr hdc,
            ref BITMAPINFO pbmi,
            uint usage,
            out IntPtr ppvBits,
            IntPtr hSection,
            uint offset);

        [DllImport("gdi32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool BitBlt(
            IntPtr hdc,
            int x,
            int y,
            int cx,
            int cy,
            IntPtr hdcSrc,
            int x1,
            int y1,
            int rop);

        public static async Task<(bool Ok, string FilePath, string Error)> CaptureScreenToPngAsync(
            int x,
            int y,
            int width,
            int height,
            IntPtr excludeHwnd,
            bool alreadyExcluded)
        {
            if (!OperatingSystem.IsWindows())
            {
                return (false, "", "Screenshots are only supported on Windows.");
            }

            bool temporarilyExcluded = false;
            try
            {
                if (width <= 0 || height <= 0)
                {
                    x = 0;
                    y = 0;
                    width = GetSystemMetrics(0);  // SM_CXSCREEN
                    height = GetSystemMetrics(1); // SM_CYSCREEN
                }

                if (width <= 0 || height <= 0)
                {
                    return (false, "", "Could not determine screen dimensions.");
                }

                if (!alreadyExcluded && excludeHwnd != IntPtr.Zero)
                {
                    ScreenRecorderController.SetExcludeFromCapture(excludeHwnd, true);
                    temporarilyExcluded = true;
                    await Task.Delay(35).ConfigureAwait(false);
                }

                byte[] pixels = await Task.Run(() => CaptureBgraPixels(x, y, width, height)).ConfigureAwait(false);
                if (pixels == null)
                {
                    return (false, "", "Screen capture failed.");
                }

                string dir = ScreenshotPathHelper.GetDefaultScreenshotsDirectory();
                Directory.CreateDirectory(dir);
                string filePath = ScreenshotPathHelper.BuildScreenshotFilePath(dir, DateTime.Now);

                await using (var fs = new FileStream(filePath, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
                using (var ras = fs.AsRandomAccessStream())
                {
                    var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, ras).AsTask().ConfigureAwait(false);
                    encoder.SetPixelData(
                        BitmapPixelFormat.Bgra8,
                        BitmapAlphaMode.Ignore,
                        (uint)width,
                        (uint)height,
                        96,
                        96,
                        pixels);
                    await encoder.FlushAsync().AsTask().ConfigureAwait(false);
                }

                return (true, filePath, "");
            }
            catch (Exception ex)
            {
                return (false, "", ex.Message);
            }
            finally
            {
                if (temporarilyExcluded && excludeHwnd != IntPtr.Zero)
                {
                    try { ScreenRecorderController.SetExcludeFromCapture(excludeHwnd, false); } catch { }
                }
            }
        }

        private const int SM_XVIRTUALSCREEN = 76;
        private const int SM_YVIRTUALSCREEN = 77;
        private const int SM_CXVIRTUALSCREEN = 78;
        private const int SM_CYVIRTUALSCREEN = 79;

        public static async Task<(bool Ok, ColorPickerSnapshot Snapshot, string Error)> CaptureVirtualDesktopSnapshotAsync(
            int x,
            int y,
            int width,
            int height,
            IntPtr excludeHwnd,
            bool alreadyExcluded)
        {
            if (!OperatingSystem.IsWindows())
            {
                return (false, null, "Color picker is only supported on Windows.");
            }

            bool temporarilyExcluded = false;
            try
            {
                if (width <= 0 || height <= 0)
                {
                    x = GetSystemMetrics(SM_XVIRTUALSCREEN);
                    y = GetSystemMetrics(SM_YVIRTUALSCREEN);
                    width = GetSystemMetrics(SM_CXVIRTUALSCREEN);
                    height = GetSystemMetrics(SM_CYVIRTUALSCREEN);
                    if (width <= 0 || height <= 0)
                    {
                        x = 0;
                        y = 0;
                        width = GetSystemMetrics(0);  // SM_CXSCREEN
                        height = GetSystemMetrics(1); // SM_CYSCREEN
                    }
                }

                if (width <= 0 || height <= 0)
                {
                    return (false, null, "Could not determine desktop dimensions.");
                }

                if (!alreadyExcluded && excludeHwnd != IntPtr.Zero)
                {
                    ScreenRecorderController.SetExcludeFromCapture(excludeHwnd, true);
                    temporarilyExcluded = true;
                    await Task.Delay(35).ConfigureAwait(false);
                }

                byte[] pixels = await Task.Run(() => CaptureBgraPixels(x, y, width, height)).ConfigureAwait(false);
                if (pixels == null)
                {
                    return (false, null, "Screen capture failed.");
                }

                return (true, new ColorPickerSnapshot(x, y, width, height, pixels), "");
            }
            catch (Exception ex)
            {
                return (false, null, ex.Message);
            }
            finally
            {
                if (temporarilyExcluded && excludeHwnd != IntPtr.Zero)
                {
                    try { ScreenRecorderController.SetExcludeFromCapture(excludeHwnd, false); } catch { }
                }
            }
        }

        internal static byte[] CaptureBgraPixels(int x, int y, int width, int height)
        {
            if (!OperatingSystem.IsWindows() || width <= 0 || height <= 0) return null;

            IntPtr screenDc = IntPtr.Zero;
            IntPtr memDc = IntPtr.Zero;
            IntPtr dib = IntPtr.Zero;
            IntPtr oldObj = IntPtr.Zero;

            try
            {
                screenDc = GetDC(IntPtr.Zero);
                if (screenDc == IntPtr.Zero) return null;

                memDc = CreateCompatibleDC(screenDc);
                if (memDc == IntPtr.Zero) return null;

                var bmi = new BITMAPINFO
                {
                    bmiHeader = new BITMAPINFOHEADER
                    {
                        biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                        biWidth = width,
                        biHeight = -height, // top-down DIB
                        biPlanes = 1,
                        biBitCount = 32,
                        biCompression = BI_RGB
                    }
                };

                dib = CreateDIBSection(screenDc, ref bmi, DIB_RGB_COLORS, out IntPtr bitsPtr, IntPtr.Zero, 0);
                if (dib == IntPtr.Zero || bitsPtr == IntPtr.Zero) return null;

                oldObj = SelectObject(memDc, dib);
                bool copied = BitBlt(memDc, 0, 0, width, height, screenDc, x, y, SRCCOPY | CAPTUREBLT);
                if (!copied) return null;

                int byteCount = checked(width * height * 4);
                byte[] buffer = new byte[byteCount];
                Marshal.Copy(bitsPtr, buffer, 0, byteCount);
                return buffer;
            }
            finally
            {
                if (oldObj != IntPtr.Zero && memDc != IntPtr.Zero) SelectObject(memDc, oldObj);
                if (dib != IntPtr.Zero) DeleteObject(dib);
                if (memDc != IntPtr.Zero) DeleteDC(memDc);
                if (screenDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screenDc);
            }
        }
    }
}
