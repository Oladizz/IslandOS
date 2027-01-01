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

        private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData);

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

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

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

                using SoftwareBitmap bitmap = await CaptureMonitorSoftwareBitmapAsync(hMonitor).ConfigureAwait(false);
                if (bitmap == null)
                {
                    return (false, "", "Screen capture failed.");
                }

                string dir = ScreenshotPathHelper.GetDefaultScreenshotsDirectory();
                string filePath;
                await using (var fs = ScreenshotPathHelper.CreateUniqueScreenshotFile(dir, DateTime.Now, out filePath))
                using (var ras = fs.AsRandomAccessStream())
                {
                    var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, ras).AsTask().ConfigureAwait(false);
                    encoder.SetSoftwareBitmap(bitmap);

                    if (hasMonInfo)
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

                byte[] pixels = await CaptureBgraPixelsAsync(x, y, width, height).ConfigureAwait(false);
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

            try
            {
                return CaptureBgraPixelsAsync(x, y, width, height).GetAwaiter().GetResult();
            }
            catch
            {
                return null;
            }
        }

        private static async Task<byte[]> CaptureBgraPixelsAsync(int x, int y, int width, int height)
        {
            if (!OperatingSystem.IsWindows() || width <= 0 || height <= 0) return null;

            int dstByteCount = checked(width * height * 4);
            byte[] dstBuffer = new byte[dstByteCount];
            int dstStride = checked(width * 4);

            var monitors = EnumerateMonitors();
            if (monitors.Count == 0)
            {
                IntPtr fallbackMonitor = MonitorFromPoint(new POINT { X = x, Y = y }, MONITOR_DEFAULTTOPRIMARY);
                if (fallbackMonitor == IntPtr.Zero) return null;
                var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                if (GetMonitorInfoW(fallbackMonitor, ref info))
                {
                    monitors.Add((fallbackMonitor, info.rcMonitor));
                }
                else
                {
                    monitors.Add((fallbackMonitor, new RECT { Left = x, Top = y, Right = x + width, Bottom = y + height }));
                }
            }

            bool capturedAny = false;
            int reqRight = x + width;
            int reqBottom = y + height;

            foreach (var (hMonitor, rect) in monitors)
            {
                int interLeft = Math.Max(x, rect.Left);
                int interTop = Math.Max(y, rect.Top);
                int interRight = Math.Min(reqRight, rect.Right);
                int interBottom = Math.Min(reqBottom, rect.Bottom);

                if (interRight <= interLeft || interBottom <= interTop)
                {
                    continue;
                }

                using SoftwareBitmap bitmap = await CaptureMonitorSoftwareBitmapAsync(hMonitor).ConfigureAwait(false);
                if (bitmap == null || bitmap.PixelWidth <= 0 || bitmap.PixelHeight <= 0)
                {
                    continue;
                }

                byte[] srcBytes = ExtractBgraBytes(bitmap);
                int srcStride = checked(bitmap.PixelWidth * 4);

                int srcX = Math.Clamp(interLeft - rect.Left, 0, bitmap.PixelWidth);
                int srcY = Math.Clamp(interTop - rect.Top, 0, bitmap.PixelHeight);
                int copyW = Math.Min(interRight - interLeft, bitmap.PixelWidth - srcX);
                int copyH = Math.Min(interBottom - interTop, bitmap.PixelHeight - srcY);
                if (copyW <= 0 || copyH <= 0)
                {
                    continue;
                }

                int dstX = interLeft - x;
                int dstY = interTop - y;
                int copyRowBytes = checked(copyW * 4);

                for (int row = 0; row < copyH; row++)
                {
                    int srcOff = ((srcY + row) * srcStride) + (srcX * 4);
                    int dstOff = ((dstY + row) * dstStride) + (dstX * 4);
                    System.Buffer.BlockCopy(srcBytes, srcOff, dstBuffer, dstOff, copyRowBytes);
                }

                capturedAny = true;
            }

            return capturedAny ? dstBuffer : null;
        }

        private static List<(IntPtr Monitor, RECT Bounds)> EnumerateMonitors()
        {
            var result = new List<(IntPtr, RECT)>();
            MonitorEnumProc callback = (IntPtr hMonitor, IntPtr _, ref RECT rc, IntPtr _) =>
            {
                result.Add((hMonitor, rc));
                return true;
            };
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, callback, IntPtr.Zero);
            GC.KeepAlive(callback);
            return result;
        }

        private static byte[] ExtractBgraBytes(SoftwareBitmap bitmap)
        {
            uint capacity = checked((uint)(bitmap.PixelWidth * bitmap.PixelHeight * 4));
            var winrtBuffer = new Windows.Storage.Streams.Buffer(capacity);
            bitmap.CopyToBuffer(winrtBuffer);

            byte[] bytes = new byte[capacity];
            using var reader = DataReader.FromBuffer(winrtBuffer);
            reader.ReadBytes(bytes);
            return bytes;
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

                TryDisableCaptureBorder(session);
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

        private static void TryDisableCaptureBorder(GraphicsCaptureSession session)
        {
            if (session == null
                || !ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession", "IsBorderRequired"))
            {
                return;
            }

            IntPtr unk = IntPtr.Zero;
            IntPtr session3Ptr = IntPtr.Zero;
            try
            {
                unk = WinRT.MarshalInspectable<GraphicsCaptureSession>.FromManaged(session);
                if (unk == IntPtr.Zero) return;

                Guid iid = IID_IGraphicsCaptureSession3;
                int hr = Marshal.QueryInterface(unk, ref iid, out session3Ptr);
                if (hr >= 0 && session3Ptr != IntPtr.Zero)
                {
                    var session3 = (IGraphicsCaptureSession3)Marshal.GetObjectForIUnknown(session3Ptr);
                    session3.put_IsBorderRequired(false);
                }
            }
            catch
            {
                // Best-effort on Windows 11; ignore on older Windows 10 builds.
            }
            finally
            {
                if (session3Ptr != IntPtr.Zero) Marshal.Release(session3Ptr);
                if (unk != IntPtr.Zero) Marshal.Release(unk);
            }
        }
    }
}
