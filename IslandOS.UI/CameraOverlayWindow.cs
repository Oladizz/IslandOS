using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.Core;
using Windows.Media.Playback;
using WinRT.Interop;

namespace IslandOS.UI
{
    /// <summary>
    /// Lightweight borderless, always-on-top, draggable front-camera preview bubble.
    /// Because it is NOT marked WDA_EXCLUDEFROMCAPTURE, toggling it ON automatically includes
    /// the webcam bubble in screen recordings, and toggling it OFF removes it cleanly.
    /// </summary>
    public sealed class CameraOverlayWindow : IDisposable
    {
        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int GetSystemMetrics(int nIndex);

        [DllImport("gdi32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr CreateEllipticRgn(int x1, int y1, int x2, int y2);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool bRedraw);

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        private const int BubbleSizePx = 188;

        private Window _window;
        private AppWindow _appWindow;
        private IntPtr _hwnd;
        private MediaCapture _mediaCapture;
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

                _mediaCapture = new MediaCapture();
                await _mediaCapture.InitializeAsync(settings);

                var videoSource = _mediaCapture.FrameSources.Values.FirstOrDefault(s =>
                    s.Info.MediaStreamType == MediaStreamType.VideoPreview ||
                    s.Info.MediaStreamType == MediaStreamType.VideoRecord);

                if (videoSource == null)
                {
                    Dispose();
                    return (false, "Camera has no active video stream.");
                }

                _mediaPlayer = new MediaPlayer
                {
                    AutoPlay = true,
                    IsMuted = true,
                    RealTimePlayback = true,
                    Source = MediaSource.CreateFromMediaFrameSource(videoSource)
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

                var rootBorder = new Border
                {
                    Width = BubbleSizePx,
                    Height = BubbleSizePx,
                    CornerRadius = new CornerRadius(BubbleSizePx / 2.0),
                    BorderThickness = new Thickness(3),
                    BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(220, 239, 68, 68)),
                    Background = new SolidColorBrush(Colors.Black),
                    Child = _playerElement
                };

                rootBorder.PointerPressed += OnPointerPressed;
                rootBorder.PointerMoved += OnPointerMoved;
                rootBorder.PointerReleased += OnPointerReleased;

                _window = new Window
                {
                    Title = "IslandOS Camera",
                    Content = rootBorder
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

                int screenW = Math.Max(800, GetSystemMetrics(0));
                int screenH = Math.Max(600, GetSystemMetrics(1));
                _appWindow.MoveAndResize(new RectInt32(
                    screenW - BubbleSizePx - 28,
                    screenH - BubbleSizePx - 76,
                    BubbleSizePx,
                    BubbleSizePx));

                IntPtr rgn = CreateEllipticRgn(0, 0, BubbleSizePx, BubbleSizePx);
                if (rgn != IntPtr.Zero)
                {
                    SetWindowRgn(_hwnd, rgn, true);
                }

                _window.Activate();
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
                _appWindow.Move(new PointInt32(_dragStartPos.X + dx, _dragStartPos.Y + dy));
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
                _mediaPlayer?.Dispose();
                _mediaPlayer = null;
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
                _window?.Close();
                _window = null;
            }
            catch { }
        }
    }
}
