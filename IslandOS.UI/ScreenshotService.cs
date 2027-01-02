using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Windows.Foundation.Metadata;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using Windows.Security.Cryptography;
using Windows.Storage.Streams;

namespace IslandOS.UI
{
    /// <summary>
    /// Captures desktop screenshots via single-frame Windows Graphics Capture (D3D11 ->
    /// SoftwareBitmap.CreateCopyFromSurfaceAsync -> BitmapEncoder.SetSoftwareBitmap),
    /// cleanly excluding the IslandOS overlay window without GDI BitBlt, Marshal.Copy,
    /// or artificial Task.Delay workarounds.
    /// </summary>
    internal static class ScreenshotService
    {
        private const uint MONITOR_DEFAULTTOPRIMARY = 0x00000001;
        private const int SM_CXSCREEN = 0;
        private const int SM_CYSCREEN = 1;
        private const int SM_XVIRTUALSCREEN = 76;
        private const int SM_YVIRTUALSCREEN = 77;
        private const int SM_CXVIRTUALSCREEN = 78;
        private const int SM_CYVIRTUALSCREEN = 79;

        private const int D3D_DRIVER_TYPE_HARDWARE = 1;
        private const int D3D_DRIVER_TYPE_WARP = 5;
        private const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;
        private const uint D3D11_SDK_VERSION = 7;

        private static readonly Guid IID_IDXGIDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
        private static readonly Guid IID_IGraphicsCaptureItemInterop = new("3628e81b-3cac-4c60-b7f4-23ce0e0c3356");
        private static readonly Guid IID_GraphicsCaptureItem = new("79c3f95b-31f7-4ec2-a464-632ef5d30760");
        private static readonly Guid IID_IGraphicsCaptureSession3 = new("f2cdd966-22ae-5ea1-9596-3a289344c3be");

        private const int WgcFrameTimeoutMs = 5000;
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

        [DllImport("gdi32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeleteDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int nWidth, int nHeight);

        [DllImport("gdi32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

        [DllImport("gdi32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeleteObject(IntPtr hObject);

        [DllImport("gdi32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool BitBlt(
            IntPtr hdcDest,
            int nXDest,
            int nYDest,
            int nWidth,
            int nHeight,
            IntPtr hdcSrc,
            int nXSrc,
            int nYSrc,
            int dwRop);

        [DllImport("gdi32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int GetDIBits(
            IntPtr hdc,
            IntPtr hbmp,
            uint uStartScan,
            uint cScanLines,
            [Out] byte[] lpvBits,
            ref BITMAPINFO lpbi,
            uint uUsage);

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        [ComImport]
        [System.Runtime.InteropServices.Guid("3628e81b-3cac-4c60-b7f4-23ce0e0c3356")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IGraphicsCaptureItemInterop
        {
            int CreateForWindow(
                IntPtr window,
                [In] ref Guid iid,
                out IntPtr result);

            int CreateForMonitor(
                IntPtr monitor,
                [In] ref Guid iid,
                out IntPtr result);
        }

        [ComImport]
        [System.Runtime.InteropServices.Guid("f2cdd966-22ae-5ea1-9596-3a289344c3be")]
        [InterfaceType(ComInterfaceType.InterfaceIsIInspectable)]
        private interface IGraphicsCaptureSession3
        {
            [return: MarshalAs(UnmanagedType.U1)]
            bool get_IsBorderRequired();

            void put_IsBorderRequired([MarshalAs(UnmanagedType.U1)] bool value);
        }

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int GetSystemMetrics(int nIndex);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO lpmi);

        [DllImport("d3d11.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int D3D11CreateDevice(
            IntPtr pAdapter,
            int driverType,
            IntPtr software,
            uint flags,
            IntPtr pFeatureLevels,
            uint featureLevels,
            uint sdkVersion,
            out IntPtr ppDevice,
            out int pFeatureLevel,
            out IntPtr ppImmediateContext);

        [DllImport("d3d11.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int CreateDirect3D11DeviceFromDXGIDevice(
            IntPtr dxgiDevice,
            out IntPtr graphicsDevice);

        [DllImport("combase.dll", CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int WindowsCreateString(
            string sourceString,
            uint length,
            out IntPtr hstring);

        [DllImport("combase.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int WindowsDeleteString(IntPtr hstring);

        [DllImport("combase.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int RoGetActivationFactory(
            IntPtr activatableClassId,
            [In] ref Guid iid,
            out IntPtr factory);

        public static async Task<(bool Ok, string FilePath, string Error)> CaptureScreenToPngAsync(
            int x,
            int y,
            int width,
            int height,
            IntPtr excludeHwnd,
            bool alreadyExcluded,
            DispatcherQueue dispatcherQueue = null)
        {
            if (!OperatingSystem.IsWindows())
            {
                return (false, "", "Screenshots are only supported on Windows.");
            }

            DispatcherQueue uiDispatcher = dispatcherQueue ?? DispatcherQueue.GetForCurrentThread();
            bool temporarilyExcluded = false;
            try
            {
                if (width <= 0 || height <= 0)
                {
                    x = 0;
                    y = 0;
                    width = GetSystemMetrics(SM_CXSCREEN);
                    height = GetSystemMetrics(SM_CYSCREEN);
                }

                if (width <= 0 || height <= 0)
                {
                    return (false, "", "Could not determine screen dimensions.");
                }

                if (!alreadyExcluded && excludeHwnd != IntPtr.Zero)
                {
                    await MarshalCaptureExclusionOnUiThreadAsync(uiDispatcher, excludeHwnd, exclude: true).ConfigureAwait(false);
                    temporarilyExcluded = true;
                }

                var center = new POINT { X = x + (width / 2), Y = y + (height / 2) };
                IntPtr hMonitor = MonitorFromPoint(center, MONITOR_DEFAULTTOPRIMARY);
                if (hMonitor == IntPtr.Zero)
                {
                    return (false, "", "Could not resolve target monitor for screenshot.");
                }

                var monInfo = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                bool hasMonInfo = GetMonitorInfoW(hMonitor, ref monInfo);

                bool alreadyCropped = false;
                SoftwareBitmap bitmap = await CaptureMonitorSoftwareBitmapAsync(hMonitor).ConfigureAwait(false);
                if (bitmap == null)
                {
                    byte[] gdiBytes = CaptureBgraPixelsGdi(x, y, width, height);
                    if (gdiBytes == null)
                    {
                        return (false, "", "Screen capture failed.");
                    }
                    bitmap = SoftwareBitmap.CreateCopyFromBuffer(
                        CryptographicBuffer.CreateFromByteArray(gdiBytes),
                        BitmapPixelFormat.Bgra8,
                        width,
                        height,
                        BitmapAlphaMode.Ignore);
                    alreadyCropped = true;
                }

                using (bitmap)
                {
                    string dir = ScreenshotPathHelper.GetDefaultScreenshotsDirectory();
                    string filePath;
                    await using (var fs = ScreenshotPathHelper.CreateUniqueScreenshotFile(dir, DateTime.Now, out filePath))
                    using (var ras = fs.AsRandomAccessStream())
                    {
                        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, ras).AsTask().ConfigureAwait(false);
                        encoder.SetSoftwareBitmap(bitmap);

                        if (!alreadyCropped && hasMonInfo)
                        {
                            int monX = monInfo.rcMonitor.Left;
                            int monY = monInfo.rcMonitor.Top;
                            int relX = Math.Clamp(x - monX, 0, bitmap.PixelWidth);
                            int relY = Math.Clamp(y - monY, 0, bitmap.PixelHeight);
                            int cropW = Math.Clamp(width, 0, bitmap.PixelWidth - relX);
                            int cropH = Math.Clamp(height, 0, bitmap.PixelHeight - relY);

                            if (cropW > 0 && cropH > 0
                                && (relX != 0 || relY != 0 || cropW != bitmap.PixelWidth || cropH != bitmap.PixelHeight))
                            {
                                encoder.BitmapTransform.Bounds = new BitmapBounds
                                {
                                    X = (uint)relX,
                                    Y = (uint)relY,
                                    Width = (uint)cropW,
                                    Height = (uint)cropH,
                                };
                            }
                        }

                        await encoder.FlushAsync().AsTask().ConfigureAwait(false);
                    }

                    return (true, filePath, "");
                }
            }
            catch (Exception ex)
            {
                return (false, "", ex.Message);
            }
            finally
            {
                if (temporarilyExcluded && excludeHwnd != IntPtr.Zero)
                {
                    await MarshalCaptureExclusionOnUiThreadAsync(uiDispatcher, excludeHwnd, exclude: false).ConfigureAwait(false);
                }
            }
        }

        private static Task MarshalCaptureExclusionOnUiThreadAsync(DispatcherQueue dispatcher, IntPtr excludeHwnd, bool exclude)
        {
            if (excludeHwnd == IntPtr.Zero)
            {
                return Task.CompletedTask;
            }

            if (dispatcher == null || dispatcher.HasThreadAccess)
            {
                try { ScreenRecorderController.SetExcludeFromCapture(excludeHwnd, exclude); } catch { }
                return Task.CompletedTask;
            }

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            bool enqueued = false;
            try
            {
                enqueued = dispatcher.TryEnqueue(() =>
                {
                    try
                    {
                        ScreenRecorderController.SetExcludeFromCapture(excludeHwnd, exclude);
                    }
                    catch { }
                    finally
                    {
                        tcs.TrySetResult(true);
                    }
                });
            }
            catch
            {
                enqueued = false;
            }

            if (!enqueued)
            {
                tcs.TrySetResult(false);
            }

            return tcs.Task;
        }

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
                        width = GetSystemMetrics(SM_CXSCREEN);
                        height = GetSystemMetrics(SM_CYSCREEN);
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
                }

                byte[] pixels = await Task.Run(() => CaptureBgraPixelsGdi(x, y, width, height)).ConfigureAwait(false);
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
            return CaptureBgraPixelsGdi(x, y, width, height);
        }

        private static byte[] CaptureBgraPixelsGdi(int x, int y, int width, int height)
        {
            if (!OperatingSystem.IsWindows() || width <= 0 || height <= 0) return null;

            IntPtr screenDc = IntPtr.Zero;
            IntPtr memDc = IntPtr.Zero;
            IntPtr hBitmap = IntPtr.Zero;
            IntPtr oldObj = IntPtr.Zero;

            try
            {
                screenDc = GetDC(IntPtr.Zero);
                if (screenDc == IntPtr.Zero) return null;

                memDc = CreateCompatibleDC(screenDc);
                if (memDc == IntPtr.Zero) return null;

                hBitmap = CreateCompatibleBitmap(screenDc, width, height);
                if (hBitmap == IntPtr.Zero) return null;

                oldObj = SelectObject(memDc, hBitmap);
                if (oldObj == IntPtr.Zero) return null;

                if (!BitBlt(memDc, 0, 0, width, height, screenDc, x, y, SRCCOPY | CAPTUREBLT))
                {
                    if (!BitBlt(memDc, 0, 0, width, height, screenDc, x, y, SRCCOPY))
                    {
                        return null;
                    }
                }

                // Restore bitmap before GetDIBits per Win32 contract.
                SelectObject(memDc, oldObj);
                oldObj = IntPtr.Zero;

                var bmi = new BITMAPINFO
                {
                    bmiHeader = new BITMAPINFOHEADER
                    {
                        biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                        biWidth = width,
                        biHeight = -height, // Top-down BGRA rows
                        biPlanes = 1,
                        biBitCount = 32,
                        biCompression = BI_RGB
                    }
                };

                byte[] pixels = new byte[checked(width * height * 4)];
                int lines = GetDIBits(memDc, hBitmap, 0, (uint)height, pixels, ref bmi, DIB_RGB_COLORS);
                return lines == height ? pixels : null;
            }
            catch
            {
                return null;
            }
            finally
            {
                if (oldObj != IntPtr.Zero && memDc != IntPtr.Zero) SelectObject(memDc, oldObj);
                if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
                if (memDc != IntPtr.Zero) DeleteDC(memDc);
                if (screenDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        private static async Task<SoftwareBitmap> CaptureMonitorSoftwareBitmapAsync(IntPtr hMonitor)
        {
            if (hMonitor == IntPtr.Zero || !GraphicsCaptureSession.IsSupported())
            {
                return null;
            }

            IntPtr d3dDevicePtr = IntPtr.Zero;
            IntPtr d3dContextPtr = IntPtr.Zero;
            IntPtr dxgiDevicePtr = IntPtr.Zero;
            IntPtr winrtDevicePtr = IntPtr.Zero;
            IDirect3DDevice d3dDevice = null;
            Direct3D11CaptureFramePool framePool = null;
            GraphicsCaptureSession session = null;

            try
            {
                int hr = D3D11CreateDevice(
                    IntPtr.Zero,
                    D3D_DRIVER_TYPE_HARDWARE,
                    IntPtr.Zero,
                    D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                    IntPtr.Zero,
                    0,
                    D3D11_SDK_VERSION,
                    out d3dDevicePtr,
                    out _,
                    out d3dContextPtr);

                if (hr < 0 || d3dDevicePtr == IntPtr.Zero)
                {
                    hr = D3D11CreateDevice(
                        IntPtr.Zero,
                        D3D_DRIVER_TYPE_WARP,
                        IntPtr.Zero,
                        D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                        IntPtr.Zero,
                        0,
                        D3D11_SDK_VERSION,
                        out d3dDevicePtr,
                        out _,
                        out d3dContextPtr);
                }

                if (hr < 0 || d3dDevicePtr == IntPtr.Zero)
                {
                    return null;
                }

                Guid dxgiGuid = IID_IDXGIDevice;
                hr = Marshal.QueryInterface(d3dDevicePtr, ref dxgiGuid, out dxgiDevicePtr);
                if (hr < 0 || dxgiDevicePtr == IntPtr.Zero)
                {
                    return null;
                }

                hr = CreateDirect3D11DeviceFromDXGIDevice(dxgiDevicePtr, out winrtDevicePtr);
                if (hr < 0 || winrtDevicePtr == IntPtr.Zero)
                {
                    return null;
                }

                d3dDevice = WinRT.MarshalInterface<IDirect3DDevice>.FromAbi(winrtDevicePtr);
                GraphicsCaptureItem item = CreateCaptureItemForMonitor(hMonitor);
                if (item == null || item.Size.Width <= 0 || item.Size.Height <= 0)
                {
                    return null;
                }

                framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                    d3dDevice,
                    DirectXPixelFormat.B8G8R8A8UIntNormalized,
                    1,
                    item.Size);

                session = framePool.CreateCaptureSession(item);

                if (!TryDisableCaptureBorder(session))
                {
                    // Avoid flashing the yellow WGC capture border; caller falls back to borderless GDI capture.
                    return null;
                }
                if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041)
                    && ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession", "IsCursorCaptureEnabled"))
                {
                    session.IsCursorCaptureEnabled = false;
                }

                var frameTcs = new TaskCompletionSource<SoftwareBitmap>(TaskCreationOptions.RunContinuationsAsynchronously);
                int completed = 0;

                framePool.FrameArrived += async (sender, _) =>
                {
                    if (Interlocked.Exchange(ref completed, 1) != 0)
                    {
                        using var extra = sender.TryGetNextFrame();
                        return;
                    }

                    try
                    {
                        using Direct3D11CaptureFrame frame = sender.TryGetNextFrame();
                        if (frame?.Surface == null)
                        {
                            frameTcs.TrySetResult(null);
                            return;
                        }

                        SoftwareBitmap copy = await SoftwareBitmap
                            .CreateCopyFromSurfaceAsync(frame.Surface, BitmapAlphaMode.Ignore)
                            .AsTask()
                            .ConfigureAwait(false);
                        frameTcs.TrySetResult(copy);
                    }
                    catch (Exception ex)
                    {
                        frameTcs.TrySetException(ex);
                    }
                };

                session.StartCapture();

                using var cts = new CancellationTokenSource(WgcFrameTimeoutMs);
                using var reg = cts.Token.Register(() => frameTcs.TrySetResult(null));
                return await frameTcs.Task.ConfigureAwait(false);
            }
            finally
            {
                try { session?.Dispose(); } catch { }
                try { framePool?.Dispose(); } catch { }
                try { d3dDevice?.Dispose(); } catch { }
                if (winrtDevicePtr != IntPtr.Zero) Marshal.Release(winrtDevicePtr);
                if (dxgiDevicePtr != IntPtr.Zero) Marshal.Release(dxgiDevicePtr);
                if (d3dContextPtr != IntPtr.Zero) Marshal.Release(d3dContextPtr);
                if (d3dDevicePtr != IntPtr.Zero) Marshal.Release(d3dDevicePtr);
            }
        }

        private static GraphicsCaptureItem CreateCaptureItemForMonitor(IntPtr hMonitor)
        {
            const string className = "Windows.Graphics.Capture.GraphicsCaptureItem";
            IntPtr hstring = IntPtr.Zero;
            IntPtr factoryPtr = IntPtr.Zero;
            IntPtr itemPtr = IntPtr.Zero;

            try
            {
                int hr = WindowsCreateString(className, (uint)className.Length, out hstring);
                if (hr < 0 || hstring == IntPtr.Zero)
                {
                    return null;
                }

                Guid interopGuid = IID_IGraphicsCaptureItemInterop;
                hr = RoGetActivationFactory(hstring, ref interopGuid, out factoryPtr);
                if (hr < 0 || factoryPtr == IntPtr.Zero)
                {
                    return null;
                }

                var interop = (IGraphicsCaptureItemInterop)Marshal.GetObjectForIUnknown(factoryPtr);
                Guid itemGuid = IID_GraphicsCaptureItem;
                hr = interop.CreateForMonitor(hMonitor, ref itemGuid, out itemPtr);
                if (hr < 0 || itemPtr == IntPtr.Zero)
                {
                    return null;
                }

                return WinRT.MarshalInspectable<GraphicsCaptureItem>.FromAbi(itemPtr);
            }
            finally
            {
                if (itemPtr != IntPtr.Zero) Marshal.Release(itemPtr);
                if (factoryPtr != IntPtr.Zero) Marshal.Release(factoryPtr);
                if (hstring != IntPtr.Zero) WindowsDeleteString(hstring);
            }
        }

        private static bool TryDisableCaptureBorder(GraphicsCaptureSession session)
        {
            if (session == null
                || !ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession", "IsBorderRequired"))
            {
                return false;
            }

            IntPtr unk = IntPtr.Zero;
            IntPtr session3Ptr = IntPtr.Zero;
            try
            {
                unk = WinRT.MarshalInspectable<GraphicsCaptureSession>.FromManaged(session);
                if (unk == IntPtr.Zero) return false;

                Guid iid = IID_IGraphicsCaptureSession3;
                int hr = Marshal.QueryInterface(unk, ref iid, out session3Ptr);
                if (hr >= 0 && session3Ptr != IntPtr.Zero)
                {
                    var session3 = (IGraphicsCaptureSession3)Marshal.GetObjectForIUnknown(session3Ptr);
                    session3.put_IsBorderRequired(false);
                    return true;
                }
            }
            catch
            {
                // Best-effort on Windows 11; caller falls back to borderless GDI on refusal.
            }
            finally
            {
                if (session3Ptr != IntPtr.Zero) Marshal.Release(session3Ptr);
                if (unk != IntPtr.Zero) Marshal.Release(unk);
            }
            return false;
        }
    }
}
