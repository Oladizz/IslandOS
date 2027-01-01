using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using IslandOS.UI.Accessibility;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.System;
using WinRT.Interop;

namespace IslandOS.UI
{
    /// <summary>
    /// Lightweight borderless, always-on-top, draggable circular front-camera preview bubble.
    /// Uses WS_POPUP + DWMWA_WINDOW_CORNER_PREFERENCE=DWMWCP_DONOTROUND + DWMWA_BORDER_COLOR=NONE
    /// + DPI-scaled CreateEllipticRgn so Windows 11 never draws a square outer DWM border.
    /// Because it is NOT marked WDA_EXCLUDEFROMCAPTURE, toggling it ON automatically includes
    /// the webcam bubble in screen recordings, and toggling it OFF removes it cleanly.
    /// </summary>
    public sealed partial class CameraOverlayWindow : IRecorderCameraOverlay
    {
        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int GetSystemMetrics(int nIndex);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint GetDpiForWindow(IntPtr hWnd);

        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool SetWindowPos(
            IntPtr hWnd,
            IntPtr hWndInsertAfter,
            int X,
            int Y,
            int cx,
            int cy,
            uint uFlags);

        [DllImport("dwmapi.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int DwmSetWindowAttribute(
            IntPtr hwnd,
            int dwAttribute,
            ref int pvAttribute,
            int cbAttribute);

        [DllImport("dwmapi.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int DwmSetWindowAttribute(
            IntPtr hwnd,
            int dwAttribute,
            ref uint pvAttribute,
            int cbAttribute);

        [DllImport("gdi32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr CreateEllipticRgn(int x1, int y1, int x2, int y2);

        [DllImport("gdi32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool DeleteObject(IntPtr hObject);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool bRedraw);

        [DllImport("comctl32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, uint uIdSubclass, IntPtr dwRefData);

        [DllImport("comctl32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool RemoveWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, uint uIdSubclass);

        [DllImport("comctl32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

        private delegate IntPtr SubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, uint uIdSubclass, IntPtr dwRefData);

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        private const int GWL_STYLE = -16;
        private const int GWL_EXSTYLE = -20;
        private const int WS_CAPTION = 0x00C00000;
        private const int WS_THICKFRAME = 0x00040000;
        private const int WS_BORDER = 0x00800000;
        private const int WS_DLGFRAME = 0x00400000;
        private const int WS_SYSMENU = 0x00080000;
        private const int WS_POPUP = unchecked((int)0x80000000);
        private const int WS_VISIBLE = 0x10000000;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_APPWINDOW = 0x00040000;
        private const int WS_EX_NOACTIVATE = 0x08000000;
        private const uint WM_MOUSEACTIVATE = 0x0021;
        private const int MA_NOACTIVATE = 3;

        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_FRAMECHANGED = 0x0020;

        private const int DWMWA_WINDOW_CORNER_PREFERENCE = CameraOverlayDwmPolicy.DwmWindowCornerPreferenceAttribute;
        private const int DWMWCP_DONOTROUND = CameraOverlayDwmPolicy.DwmCornerDoNotRound;
        private const int DWMWA_BORDER_COLOR = CameraOverlayDwmPolicy.DwmBorderColorAttribute;
        private const uint DWMWA_COLOR_NONE = CameraOverlayDwmPolicy.DwmColorNone;

        private const int BubbleLogicalSize = CameraOverlayDwmPolicy.BubbleLogicalSizeDip;
        private const int KeyboardNudgeStepLogical = 20;

        private Window _window;
        private AppWindow _appWindow;
        private IntPtr _hwnd;
        private SubclassProc _subclassProc;
        private bool _isSubclassed;
        private MediaCapture _mediaCapture;
        private MediaSource _mediaSource;
        private MediaPlayer _mediaPlayer;
        private MediaPlayerElement _playerElement;
        private bool _isDragging;
        private POINT _dragStartCursor;
        private PointInt32 _dragStartPos;
        private bool _disposed;

        public bool IsOpen => !_disposed && _window != null;

        public async Task<(bool Ok, string Error)> StartAsync()
        {
            if (_disposed) return (false, "Camera overlay disposed.");
            if (_window != null) return (true, "");

            try
            {
                var groups = await MediaFrameSourceGroup.FindAllAsync();
                if (_disposed)
                {
                    return (false, "Camera overlay disposed.");
                }

                var group = groups.FirstOrDefault(g =>
                    g.SourceInfos.Any(s => s.MediaStreamType == MediaStreamType.VideoPreview ||
                                           s.MediaStreamType == MediaStreamType.VideoRecord));
                if (group == null)
                {
                    return (false, "No webcam detected.");
                }

                var settings = new MediaCaptureInitializationSettings
                {
                    SourceGroup = group,
                    StreamingCaptureMode = StreamingCaptureMode.Video,
                    SharingMode = MediaCaptureSharingMode.SharedReadOnly,
                    MemoryPreference = MediaCaptureMemoryPreference.Auto
                };

                var mediaCapture = new MediaCapture();
                _mediaCapture = mediaCapture;
                await mediaCapture.InitializeAsync(settings);
                if (_disposed)
                {
                    try { mediaCapture.Dispose(); } catch { }
                    if (ReferenceEquals(_mediaCapture, mediaCapture))
                    {
                        _mediaCapture = null;
                    }
                    return (false, "Camera overlay disposed.");
                }

                var videoSource = mediaCapture.FrameSources.Values.FirstOrDefault(s =>
                    s.Info.MediaStreamType == MediaStreamType.VideoPreview ||
                    s.Info.MediaStreamType == MediaStreamType.VideoRecord);

                if (videoSource == null)
                {
                    Dispose();
                    return (false, "Camera has no active video stream.");
                }

                _mediaSource = MediaSource.CreateFromMediaFrameSource(videoSource);
                _mediaPlayer = new MediaPlayer
                {
                    AutoPlay = true,
                    IsMuted = true,
                    RealTimePlayback = true,
                    Source = _mediaSource
                };

                _playerElement = new MediaPlayerElement
                {
                    AreTransportControlsEnabled = false,
                    Stretch = Stretch.UniformToFill,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    VerticalAlignment = VerticalAlignment.Stretch,
                    RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5),
                    RenderTransform = new ScaleTransform { ScaleX = -1 } // Mirror front camera naturally
                };
                _playerElement.SetMediaPlayer(_mediaPlayer);
                AutomationHelper.SetDecorative(_playerElement);

                var rootBorder = new Border
                {
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    VerticalAlignment = VerticalAlignment.Stretch,
                    CornerRadius = new CornerRadius(BubbleLogicalSize / 2.0),
                    BorderThickness = new Thickness(3),
                    BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(230, 239, 68, 68)),
                    Background = new SolidColorBrush(Colors.Black),
                    Child = _playerElement
                };

                AutomationProperties.SetAccessibilityView(rootBorder, AccessibilityView.Raw);

                rootBorder.PointerPressed += OnPointerPressed;
                rootBorder.PointerMoved += OnPointerMoved;
                rootBorder.PointerReleased += OnPointerReleased;

                var focusHost = new ContentControl
                {
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    VerticalAlignment = VerticalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    VerticalContentAlignment = VerticalAlignment.Stretch,
                    IsTabStop = true,
                    UseSystemFocusVisuals = true,
                    Content = rootBorder
                };

                AutomationHelper.SetAccessibleName(
                    focusHost,
                    "Camera preview overlay",
                    helpText: "Drag or use arrow keys to move the camera preview bubble; press Home to reset position");
                AutomationProperties.SetAccessibilityView(focusHost, AccessibilityView.Control);
                focusHost.KeyDown += OnKeyDown;

                _window = new Window
                {
                    Title = "IslandOS Camera",
                    Content = focusHost
                };

                _hwnd = WindowNative.GetWindowHandle(_window);
                WindowId winId = Win32Interop.GetWindowIdFromWindow(_hwnd);
                _appWindow = AppWindow.GetFromWindowId(winId);

                if (_appWindow.Presenter is OverlappedPresenter presenter)
                {
                    presenter.SetBorderAndTitleBar(false, false);
                    presenter.IsAlwaysOnTop = true;
                    presenter.IsResizable = false;
                    presenter.IsMaximizable = false;
                    presenter.IsMinimizable = false;
                }
                _appWindow.IsShownInSwitchers = false;

                _subclassProc = new SubclassProc(CameraWindowProc);
                _isSubclassed = SetWindowSubclass(_hwnd, _subclassProc, 1, IntPtr.Zero);

                StripDwmOuterFrame();

                double dpiScale = GetDpiScale();
                int physSize = Math.Max(120, (int)Math.Round(BubbleLogicalSize * dpiScale));
                int screenW = Math.Max(800, GetSystemMetrics(0));
                int screenH = Math.Max(600, GetSystemMetrics(1));
                var (startX, startY) = CameraOverlayPositionHelper.ComputeDefaultPosition(
                    dpiScale, physSize, screenW, screenH);

                _appWindow.MoveAndResize(new RectInt32(
                    startX,
                    startY,
                    physSize,
                    physSize));

                ApplyCircularClipRegion(physSize);
                _appWindow.Show(false);

                // Re-apply after Show so Windows 11 DWM cannot restore a square border/frame or clear WS_EX_NOACTIVATE.
                StripDwmOuterFrame();
                ApplyCircularClipRegion(physSize);

                return (true, "");
            }
            catch (UnauthorizedAccessException)
            {
                Dispose();
                return (false, "Camera access denied in Windows Privacy settings.");
            }
            catch (Exception ex)
            {
                Dispose();
                return (false, $"Camera error: {ex.Message}");
            }
        }

        private double GetDpiScale()
        {
            if (_hwnd == IntPtr.Zero) return 1.0;
            try
            {
                uint dpi = GetDpiForWindow(_hwnd);
                if (dpi > 0) return dpi / 96.0;
            }
            catch { }
            return 1.0;
        }

        private IntPtr CameraWindowProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, uint uIdSubclass, IntPtr dwRefData)
        {
            if (uMsg == WM_MOUSEACTIVATE)
            {
                return (IntPtr)MA_NOACTIVATE;
            }

            return DefSubclassProc(hWnd, uMsg, wParam, lParam);
        }

        private void StripDwmOuterFrame()
        {
            if (_hwnd == IntPtr.Zero) return;
            try
            {
                int exStyle = GetWindowLong(_hwnd, GWL_EXSTYLE);
                int cleanExStyle = (exStyle | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE) & ~WS_EX_APPWINDOW;
                if (exStyle != cleanExStyle)
                {
                    SetWindowLong(_hwnd, GWL_EXSTYLE, cleanExStyle);
                }

                int style = GetWindowLong(_hwnd, GWL_STYLE);
                int cleanStyle = (style & ~(WS_CAPTION | WS_THICKFRAME | WS_BORDER | WS_DLGFRAME | WS_SYSMENU)) | WS_POPUP | WS_VISIBLE;
                if (style != cleanStyle)
                {
                    SetWindowLong(_hwnd, GWL_STYLE, cleanStyle);
                }

                int cornerPref = DWMWCP_DONOTROUND;
                DwmSetWindowAttribute(_hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPref, sizeof(int));

                uint borderColor = DWMWA_COLOR_NONE;
                DwmSetWindowAttribute(_hwnd, DWMWA_BORDER_COLOR, ref borderColor, sizeof(uint));

                SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, 0, 0,
                    SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
            }
            catch { }
        }

        private void ApplyCircularClipRegion(int physSize)
        {
            if (_hwnd == IntPtr.Zero || physSize <= 0) return;
            IntPtr rgn = CreateEllipticRgn(0, 0, physSize + 1, physSize + 1);
            if (rgn != IntPtr.Zero)
            {
                if (SetWindowRgn(_hwnd, rgn, true) == 0)
                {
                    DeleteObject(rgn);
                }
            }
        }

        public void NudgePosition(int dxLogical, int dyLogical)
        {
            if (_disposed || _appWindow == null) return;
            double dpiScale = GetDpiScale();
            int bubbleSize = GetBubblePhysicalSize(dpiScale);
            int screenW = Math.Max(800, GetSystemMetrics(0));
            int screenH = Math.Max(600, GetSystemMetrics(1));
            PointInt32 current = _appWindow.Position;
            var (nextX, nextY) = CameraOverlayPositionHelper.ComputeNudgedPosition(
                current.X, current.Y, dxLogical, dyLogical, dpiScale, bubbleSize, screenW, screenH);
            _appWindow.Move(new PointInt32(nextX, nextY));
        }

        public void ResetPosition()
        {
            if (_disposed || _appWindow == null) return;
            double dpiScale = GetDpiScale();
            int bubbleSize = GetBubblePhysicalSize(dpiScale);
            int screenW = Math.Max(800, GetSystemMetrics(0));
            int screenH = Math.Max(600, GetSystemMetrics(1));
            var (resetX, resetY) = CameraOverlayPositionHelper.ComputeDefaultPosition(
                dpiScale, bubbleSize, screenW, screenH);
            _appWindow.Move(new PointInt32(resetX, resetY));
        }

        private int GetBubblePhysicalSize(double dpiScale)
        {
            if (_appWindow != null && _appWindow.Size.Width > 0)
            {
                return _appWindow.Size.Width;
            }
            return Math.Max(120, (int)Math.Round(BubbleLogicalSize * dpiScale));
        }

        private (int X, int Y) ClampToScreenBounds(int x, int y)
        {
            double dpiScale = GetDpiScale();
            int bubbleSize = GetBubblePhysicalSize(dpiScale);
            int screenW = Math.Max(800, GetSystemMetrics(0));
            int screenH = Math.Max(600, GetSystemMetrics(1));
            return CameraOverlayPositionHelper.ClampPosition(x, y, bubbleSize, screenW, screenH);
        }

        private void OnKeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (_disposed || _appWindow == null) return;
            switch (e.Key)
            {
                case VirtualKey.Left:
                    NudgePosition(-KeyboardNudgeStepLogical, 0);
                    e.Handled = true;
                    break;
                case VirtualKey.Right:
                    NudgePosition(KeyboardNudgeStepLogical, 0);
                    e.Handled = true;
                    break;
                case VirtualKey.Up:
                    NudgePosition(0, -KeyboardNudgeStepLogical);
                    e.Handled = true;
                    break;
                case VirtualKey.Down:
                    NudgePosition(0, KeyboardNudgeStepLogical);
                    e.Handled = true;
                    break;
                case VirtualKey.Home:
                    ResetPosition();
                    e.Handled = true;
                    break;
            }
        }

        private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (_appWindow == null) return;
            if (GetCursorPos(out POINT pt))
            {
                _isDragging = true;
                _dragStartCursor = pt;
                _dragStartPos = _appWindow.Position;
                if (sender is UIElement el)
                {
                    el.CapturePointer(e.Pointer);
                }
            }
        }

        private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (!_isDragging || _appWindow == null) return;
            if (GetCursorPos(out POINT pt))
            {
                int dx = pt.X - _dragStartCursor.X;
                int dy = pt.Y - _dragStartCursor.Y;
                var (clampedX, clampedY) = ClampToScreenBounds(_dragStartPos.X + dx, _dragStartPos.Y + dy);
                _appWindow.Move(new PointInt32(clampedX, clampedY));
            }
        }

        private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
        {
            if (!_isDragging) return;
            _isDragging = false;
            if (sender is UIElement el)
            {
                el.ReleasePointerCapture(e.Pointer);
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            try
            {
                _playerElement?.SetMediaPlayer(null);
                _playerElement = null;
            }
            catch { }

            try
            {
                if (_mediaPlayer != null)
                {
                    _mediaPlayer.Source = null;
                    _mediaPlayer.Dispose();
                    _mediaPlayer = null;
                }
            }
            catch { }

            try
            {
                _mediaSource?.Dispose();
                _mediaSource = null;
            }
            catch { }

            try
            {
                _mediaCapture?.Dispose();
                _mediaCapture = null;
            }
            catch { }

            try
            {
                if (_isSubclassed && _hwnd != IntPtr.Zero && _subclassProc != null)
                {
                    RemoveWindowSubclass(_hwnd, _subclassProc, 1);
                    _isSubclassed = false;
                }
            }
            catch { }

            try
            {
                _window?.Close();
                _window = null;
            }
            catch { }
        }
    }
}
