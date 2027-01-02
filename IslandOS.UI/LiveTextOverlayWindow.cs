using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using IslandOS.UI.Accessibility;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;
using Windows.UI;
using WinRT.Interop;

namespace IslandOS.UI
{
    public readonly record struct LiveTextResult(
        bool Copied,
        string ExtractedText,
        int WordCount)
    {
        public static LiveTextResult Cancelled => new LiveTextResult(false, string.Empty, 0);
    }

    /// <summary>
    /// Borderless, per-monitor DPI-aware frozen-screen iPhone-style Live Text overlay.
    /// Runs offline Windows.Media.Ocr in the background across every connected monitor,
    /// highlights all detected text softly, switches the cursor to an I-beam over words,
    /// supports reading-order drag selection, smart background box selection, double-click
    /// word copy, Ctrl+A copy all, and Esc/right-click cancel.
    /// </summary>
    internal sealed partial class LiveTextOverlaySession : IDisposable
    {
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
        private const int WS_EX_TOPMOST = 0x00000008;

        private const uint SWP_SHOWWINDOW = 0x0040;
        private const uint SWP_FRAMECHANGED = 0x0020;
        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);

        private const uint WM_ACTIVATE = 0x0006;
        private const uint WM_SETCURSOR = 0x0020;
        private const uint WM_KEYDOWN = 0x0100;
        private const int WA_INACTIVE = 0;

        private const int VK_RETURN = 0x0D;
        private const int VK_ESCAPE = 0x1B;
        private const int VK_CONTROL = 0x11;
        private const int VK_A = 0x41;
        private const int VK_C = 0x43;

        private const int IDC_ARROW = 32512;
        private const int IDC_IBEAM = 32513;
        private const int IDC_CROSS = 32515;
        private const int HTCLIENT = 1;

        private const int DWMWA_WINDOW_CORNER_PREFERENCE = CameraOverlayDwmPolicy.DwmWindowCornerPreferenceAttribute;
        private const int DWMWCP_DONOTROUND = CameraOverlayDwmPolicy.DwmCornerDoNotRound;
        private const int DWMWA_BORDER_COLOR = CameraOverlayDwmPolicy.DwmBorderColorAttribute;
        private const uint DWMWA_COLOR_NONE = CameraOverlayDwmPolicy.DwmColorNone;

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        private delegate IntPtr SubclassProc(
            IntPtr hWnd,
            uint uMsg,
            IntPtr wParam,
            IntPtr lParam,
            uint uIdSubclass,
            IntPtr dwRefData);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint GetDpiForWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern short GetKeyState(int nVirtKey);

        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowPos(
            IntPtr hWnd,
            IntPtr hWndInsertAfter,
            int X,
            int Y,
            int cx,
            int cy,
            uint uFlags);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr LoadCursor(IntPtr hInstance, IntPtr lpCursorName);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr SetCursor(IntPtr hCursor);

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

        [DllImport("comctl32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowSubclass(
            IntPtr hWnd,
            SubclassProc pfnSubclass,
            uint uIdSubclass,
            IntPtr dwRefData);

        [DllImport("comctl32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool RemoveWindowSubclass(
            IntPtr hWnd,
            SubclassProc pfnSubclass,
            uint uIdSubclass);

        [DllImport("comctl32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr DefSubclassProc(
            IntPtr hWnd,
            uint uMsg,
            IntPtr wParam,
            IntPtr lParam);

        private sealed class MonitorOverlay
        {
            public DisplayMonitorInfo Monitor;
            public Window Window;
            public AppWindow AppWindow;
            public IntPtr Hwnd;
            public Grid RootGrid;
            public Image BackgroundImage;
            public WriteableBitmap BackgroundBitmap;
            public Canvas HighlightCanvas;
            public Border SelectionBoxBorder;
            public Border ToolbarBorder;
            public TextBlock StatusText;
            public Button CopyAllButton;
            public Button CloseButton;
            public double DpiScale = 1.0;
            public SubclassProc SubclassProc;
            public bool IsSubclassed;

            public LiveTextDocument Document;
            public byte[] MonitorBgraSlice;
            public Task<LiveTextDocument> OcrTask;
            public readonly List<Border> WordRects = new List<Border>();
            public readonly HashSet<int> SelectedIndices = new HashSet<int>();
            public bool OcrFinished;
            public bool IsHoveredOverText;
            public bool IsHoveredOverToolbar;
        }

        private readonly TaskCompletionSource<LiveTextResult> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenSource _cts = new();
        private readonly List<MonitorOverlay> _overlays = new();
        private readonly HashSet<IntPtr> _overlayHwnds = new();
        private readonly IReadOnlyList<DisplayMonitorInfo> _monitors;
        private readonly SolidColorBrush _idleWordFillBrush = new SolidColorBrush(Color.FromArgb(44, 56, 189, 248));
        private readonly SolidColorBrush _selectedWordFillBrush = new SolidColorBrush(Color.FromArgb(140, 56, 189, 248));

        private ColorPickerSnapshot _snapshot;
        private IntPtr _arrowCursor;
        private IntPtr _ibeamCursor;
        private IntPtr _crossCursor;
        private MonitorOverlay _activeOverlay;
        private MonitorOverlay _dragOverlay;
        private bool _isDragging;
        private double _dragStartPx;
        private double _dragStartPy;
        private double _dragEndPx;
        private double _dragEndPy;
        private bool _isActivated;
        private bool _completed;
        private bool _disposed;

        public LiveTextOverlaySession(ColorPickerSnapshot snapshot, IReadOnlyList<DisplayMonitorInfo> monitors)
        {
            _snapshot = snapshot;
            _monitors = monitors ?? Array.Empty<DisplayMonitorInfo>();
            try { _arrowCursor = LoadCursor(IntPtr.Zero, new IntPtr(IDC_ARROW)); } catch { }
            try { _ibeamCursor = LoadCursor(IntPtr.Zero, new IntPtr(IDC_IBEAM)); } catch { }
            try { _crossCursor = LoadCursor(IntPtr.Zero, new IntPtr(IDC_CROSS)); } catch { }
        }

        public Task<LiveTextResult> RunAsync()
        {
            try
            {
                if (_snapshot == null || _monitors.Count == 0)
                {
                    Complete(LiveTextResult.Cancelled);
                    return _tcs.Task;
                }

                int cursorX = _snapshot.OriginX + _snapshot.Width / 2;
                int cursorY = _snapshot.OriginY + _snapshot.Height / 2;
                if (GetCursorPos(out POINT pt))
                {
                    cursorX = pt.X;
                    cursorY = pt.Y;
                }

                MonitorOverlay primaryActive = null;
                for (int i = 0; i < _monitors.Count; i++)
                {
                    DisplayMonitorInfo mon = _monitors[i];
                    if (mon.Width <= 0 || mon.Height <= 0) continue;

                    var overlay = CreateMonitorOverlay(mon, (uint)(i + 1));
                    _overlays.Add(overlay);
                    _overlayHwnds.Add(overlay.Hwnd);

                    if (mon.ContainsPoint(cursorX, cursorY))
                    {
                        primaryActive = overlay;
                    }
                }

                if (_overlays.Count == 0)
                {
                    Complete(LiveTextResult.Cancelled);
                    return _tcs.Task;
                }

                _activeOverlay = primaryActive ?? _overlays[0];

                for (int i = 0; i < _overlays.Count; i++)
                {
                    ShowMonitorOverlay(_overlays[i]);
                }

                _isActivated = true;
                try { SetForegroundWindow(_activeOverlay.Hwnd); } catch { }
                try { _activeOverlay.Window.Activate(); } catch { }
                try { _activeOverlay.RootGrid.Focus(FocusState.Programmatic); } catch { }

                // Start offline OCR immediately across all monitors without blocking UI rendering.
                // Hand off each monitor's private BGRA slice so disposing _snapshot on fast Esc cannot race.
                CancellationToken ct = _cts.Token;
                foreach (var ov in _overlays)
                {
                    MonitorOverlay capturedOv = ov;
                    byte[] slice = capturedOv.MonitorBgraSlice;
                    capturedOv.MonitorBgraSlice = null;
                    var dq = capturedOv.Window.DispatcherQueue;
                    int monW = capturedOv.Monitor.Width;
                    int monH = capturedOv.Monitor.Height;
                    int monX = capturedOv.Monitor.X;
                    int monY = capturedOv.Monitor.Y;
                    capturedOv.OcrTask = Task.Run(() => LiveTextOcrService.RecognizeMonitorBgraAsync(slice, monW, monH, monX, monY, ct), ct);
                    _ = capturedOv.OcrTask.ContinueWith(task =>
                    {
                        if (ct.IsCancellationRequested || _completed || _disposed) return;
                        LiveTextDocument doc = task.Status == TaskStatus.RanToCompletion
                            ? task.Result
                            : LiveTextDocument.Empty(monX, monY, monW, monH);
                        dq?.TryEnqueue(() => ApplyOcrResult(capturedOv, doc));
                    }, TaskScheduler.Default);
                }
            }
            catch
            {
                Complete(LiveTextResult.Cancelled);
            }

            return _tcs.Task;
        }

        private MonitorOverlay CreateMonitorOverlay(DisplayMonitorInfo monitor, uint subclassId)
        {
            var bgBitmap = new WriteableBitmap(monitor.Width, monitor.Height);
            byte[] sliceBuffer = new byte[checked(monitor.Width * monitor.Height * 4)];
            bool copiedSlice = _snapshot.CopyRegionBgra(monitor.X, monitor.Y, monitor.Width, monitor.Height, sliceBuffer);
            if (copiedSlice)
            {
                using (Stream pixelStream = bgBitmap.PixelBuffer.AsStream())
                {
                    pixelStream.Write(sliceBuffer, 0, sliceBuffer.Length);
                }
                bgBitmap.Invalidate();
            }

            var bgImage = new Image
            {
                Source = bgBitmap,
                Stretch = Stretch.Fill,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch
            };
            AutomationHelper.SetDecorative(bgImage);

            var dimScrim = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(30, 0, 0, 0)),
                IsHitTestVisible = false
            };

            var selectionBox = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(40, 56, 189, 248)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(204, 56, 189, 248)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                IsHitTestVisible = false,
                Visibility = Visibility.Collapsed
            };

            var highlightCanvas = new Canvas
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                IsHitTestVisible = false
            };
            highlightCanvas.Children.Add(selectionBox);

            var statusIcon = new FontIcon
            {
                Glyph = "\uE8C1",
                FontSize = 13,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 56, 189, 248)),
                VerticalAlignment = VerticalAlignment.Center
            };
            AutomationHelper.SetDecorative(statusIcon);

            var statusText = new TextBlock
            {
                Text = "Scanning text…",
                Foreground = new SolidColorBrush(Color.FromArgb(255, 244, 244, 246)),
                FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI"),
                FontSize = 12,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            };

            var copyAllBtn = new Button
            {
                Content = "Copy All",
                Background = new SolidColorBrush(Color.FromArgb(44, 56, 189, 248)),
                Foreground = new SolidColorBrush(Color.FromArgb(255, 224, 242, 254)),
                BorderBrush = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(6),
                Height = 26,
                Padding = new Thickness(9, 0, 9, 0),
                FontSize = 12,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Visibility = Visibility.Collapsed
            };
            AutomationProperties.SetName(copyAllBtn, "Copy all detected text");

            var closeBtn = new Button
            {
                Content = "Esc",
                Background = new SolidColorBrush(Color.FromArgb(34, 255, 255, 255)),
                Foreground = new SolidColorBrush(Color.FromArgb(255, 203, 213, 225)),
                BorderBrush = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(6),
                Height = 26,
                Padding = new Thickness(8, 0, 8, 0),
                FontSize = 12,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
            };
            AutomationProperties.SetName(closeBtn, "Close Live Text overlay");

            var toolbarRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                VerticalAlignment = VerticalAlignment.Center
            };
            toolbarRow.Children.Add(statusIcon);
            toolbarRow.Children.Add(statusText);
            toolbarRow.Children.Add(copyAllBtn);
            toolbarRow.Children.Add(closeBtn);

            var toolbar = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(230, 14, 16, 20)),
                BorderBrush = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(12, 7, 9, 7),
                Margin = new Thickness(0, 16, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Top,
                Child = toolbarRow
            };

            var rootGrid = new Grid
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                Background = new SolidColorBrush(Colors.Transparent),
                IsTabStop = true
            };
            AutomationProperties.SetName(rootGrid, "Live Text OCR overlay");
            AutomationProperties.SetHelpText(rootGrid, "Drag across highlighted text to copy, press Ctrl+A to copy all text, or Escape to cancel.");
            rootGrid.Children.Add(bgImage);
            rootGrid.Children.Add(dimScrim);
            rootGrid.Children.Add(highlightCanvas);
            rootGrid.Children.Add(toolbar);

            var window = new Window
            {
                Title = "IslandOS Live Text",
                Content = rootGrid
            };

            IntPtr hwnd = WindowNative.GetWindowHandle(window);
            WindowId winId = Win32Interop.GetWindowIdFromWindow(hwnd);
            AppWindow appWindow = AppWindow.GetFromWindowId(winId);

            if (appWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.SetBorderAndTitleBar(false, false);
                presenter.IsAlwaysOnTop = true;
                presenter.IsResizable = false;
                presenter.IsMaximizable = false;
                presenter.IsMinimizable = false;
            }
            appWindow.IsShownInSwitchers = false;

            var overlay = new MonitorOverlay
            {
                Monitor = monitor,
                Window = window,
                AppWindow = appWindow,
                Hwnd = hwnd,
                RootGrid = rootGrid,
                BackgroundImage = bgImage,
                BackgroundBitmap = bgBitmap,
                HighlightCanvas = highlightCanvas,
                SelectionBoxBorder = selectionBox,
                ToolbarBorder = toolbar,
                StatusText = statusText,
                CopyAllButton = copyAllBtn,
                CloseButton = closeBtn,
                MonitorBgraSlice = copiedSlice ? sliceBuffer : null
            };

            toolbar.PointerEntered += (_, _) => overlay.IsHoveredOverToolbar = true;
            toolbar.PointerExited += (_, _) => overlay.IsHoveredOverToolbar = false;
            copyAllBtn.Click += (_, _) => CopyAllFromOverlay(overlay);
            closeBtn.Click += (_, _) => Complete(LiveTextResult.Cancelled);

            rootGrid.PointerPressed += (s, e) => OnOverlayPointerPressed(overlay, e);
            rootGrid.PointerMoved += (s, e) => OnOverlayPointerMoved(overlay, e);
            rootGrid.PointerReleased += (s, e) => OnOverlayPointerReleased(overlay, e);
            rootGrid.DoubleTapped += (s, e) => OnOverlayDoubleTapped(overlay, e);

            overlay.SubclassProc = new SubclassProc(OverlayWindowProc);
            overlay.IsSubclassed = SetWindowSubclass(hwnd, overlay.SubclassProc, subclassId, IntPtr.Zero);

            StripWindowFrame(hwnd);
            appWindow.MoveAndResize(new RectInt32(monitor.X, monitor.Y, monitor.Width, monitor.Height));

            return overlay;
        }

        private void ShowMonitorOverlay(MonitorOverlay overlay)
        {
            overlay.AppWindow.Show(false);
            StripWindowFrame(overlay.Hwnd);
            SetWindowPos(
                overlay.Hwnd,
                HWND_TOPMOST,
                overlay.Monitor.X,
                overlay.Monitor.Y,
                overlay.Monitor.Width,
                overlay.Monitor.Height,
                SWP_SHOWWINDOW | SWP_FRAMECHANGED);

            overlay.DpiScale = QueryDpiScale(overlay.Hwnd);
        }

        private void ApplyOcrResult(MonitorOverlay overlay, LiveTextDocument doc)
        {
            if (_completed || _disposed || overlay == null || overlay.OcrFinished) return;

            overlay.Document = doc;
            overlay.OcrFinished = true;
            overlay.DpiScale = QueryDpiScale(overlay.Hwnd);
            double scale = overlay.DpiScale > 0 ? overlay.DpiScale : 1.0;

            // Keep SelectionBoxBorder as the last child on top of word highlights.
            overlay.HighlightCanvas.Children.Clear();
            overlay.WordRects.Clear();

            if (doc != null && doc.HasText)
            {
                for (int i = 0; i < doc.FlatWords.Count; i++)
                {
                    LiveTextWord w = doc.FlatWords[i];
                    var rect = new Border
                    {
                        Width = Math.Max(4.0, (w.Width / scale) + 2.0),
                        Height = Math.Max(6.0, (w.Height / scale) + 2.0),
                        CornerRadius = new CornerRadius(3),
                        Background = _idleWordFillBrush,
                        BorderBrush = new SolidColorBrush(Colors.Transparent),
                        BorderThickness = new Thickness(0),
                        IsHitTestVisible = false
                    };
                    Canvas.SetLeft(rect, Math.Max(0.0, (w.X / scale) - 1.0));
                    Canvas.SetTop(rect, Math.Max(0.0, (w.Y / scale) - 1.0));
                    overlay.WordRects.Add(rect);
                    overlay.HighlightCanvas.Children.Add(rect);
                }

                overlay.StatusText.Text = $"Live Text · Drag text to copy ({doc.FlatWords.Count} words)";
                overlay.CopyAllButton.Visibility = Visibility.Visible;
            }
            else
            {
                overlay.StatusText.Text = "No text detected on screen · Esc to close";
                overlay.CopyAllButton.Visibility = Visibility.Collapsed;
            }

            overlay.HighlightCanvas.Children.Add(overlay.SelectionBoxBorder);

            if (_isDragging && ReferenceEquals(_dragOverlay, overlay))
            {
                UpdateDragVisuals(overlay);
            }
        }

        private void OnOverlayPointerPressed(MonitorOverlay overlay, PointerRoutedEventArgs e)
        {
            if (_completed || _disposed || overlay.IsHoveredOverToolbar) return;

            var props = e.GetCurrentPoint(overlay.RootGrid).Properties;
            if (props.IsRightButtonPressed)
            {
                Complete(LiveTextResult.Cancelled);
                return;
            }

            if (!props.IsLeftButtonPressed) return;

            _activeOverlay = overlay;
            _dragOverlay = overlay;
            _isDragging = true;

            var posDip = e.GetCurrentPoint(overlay.RootGrid).Position;
            double scale = QueryDpiScale(overlay.Hwnd);
            overlay.DpiScale = scale;
            _dragStartPx = posDip.X * scale;
            _dragStartPy = posDip.Y * scale;
            _dragEndPx = _dragStartPx;
            _dragEndPy = _dragStartPy;

            overlay.RootGrid.CapturePointer(e.Pointer);
            UpdateDragVisuals(overlay);
            e.Handled = true;
        }

        private void OnOverlayPointerMoved(MonitorOverlay overlay, PointerRoutedEventArgs e)
        {
            if (_completed || _disposed) return;

            var posDip = e.GetCurrentPoint(overlay.RootGrid).Position;
            double scale = overlay.DpiScale > 0 ? overlay.DpiScale : 1.0;
            double px = posDip.X * scale;
            double py = posDip.Y * scale;

            overlay.IsHoveredOverText = !overlay.IsHoveredOverToolbar &&
                                        overlay.Document != null &&
                                        LiveTextSelectionEngine.HitTestWord(overlay.Document, px, py, 4.0) >= 0;

            if (_isDragging && ReferenceEquals(_dragOverlay, overlay))
            {
                _dragEndPx = px;
                _dragEndPy = py;
                UpdateDragVisuals(overlay);
                e.Handled = true;
            }
        }

        private void OnOverlayPointerReleased(MonitorOverlay overlay, PointerRoutedEventArgs e)
        {
            if (_completed || _disposed || !_isDragging || !ReferenceEquals(_dragOverlay, overlay)) return;

            _isDragging = false;
            try { overlay.RootGrid.ReleasePointerCapture(e.Pointer); } catch { }

            var posDip = e.GetCurrentPoint(overlay.RootGrid).Position;
            double scale = overlay.DpiScale > 0 ? overlay.DpiScale : 1.0;
            _dragEndPx = posDip.X * scale;
            _dragEndPy = posDip.Y * scale;

            if (overlay.OcrFinished)
            {
                FinalizeSelectionAndCopy(overlay);
            }
            else
            {
                _ = FinishSelectionAfterOcrAsync(overlay, _dragStartPx, _dragStartPy, _dragEndPx, _dragEndPy);
            }
            e.Handled = true;
        }

        private async Task FinishSelectionAfterOcrAsync(MonitorOverlay overlay, double sx, double sy, double ex, double ey)
        {
            try
            {
                if (overlay.OcrTask != null)
                {
                    LiveTextDocument doc = await overlay.OcrTask;
                    if (_completed || _disposed) return;
                    ApplyOcrResult(overlay, doc);
                }

                _dragStartPx = sx;
                _dragStartPy = sy;
                _dragEndPx = ex;
                _dragEndPy = ey;
                FinalizeSelectionAndCopy(overlay);
            }
            catch { }
        }

        private void OnOverlayDoubleTapped(MonitorOverlay overlay, DoubleTappedRoutedEventArgs e)
        {
            if (_completed || _disposed || overlay.IsHoveredOverToolbar || overlay.Document == null || !overlay.Document.HasText) return;

            var posDip = e.GetPosition(overlay.RootGrid);
            double scale = overlay.DpiScale > 0 ? overlay.DpiScale : 1.0;
            int lineIdx = LiveTextSelectionEngine.HitTestLine(overlay.Document, posDip.X * scale, posDip.Y * scale, 6.0);
            if (lineIdx >= 0)
            {
                var lineWords = LiveTextSelectionEngine.SelectLine(overlay.Document, lineIdx);
                string text = LiveTextSelectionEngine.FormatSelectedText(overlay.Document, lineWords);
                if (!string.IsNullOrWhiteSpace(text))
                {
                    Complete(new LiveTextResult(true, text, lineWords.Count));
                    e.Handled = true;
                }
            }
        }

        private void UpdateDragVisuals(MonitorOverlay overlay)
        {
            if (overlay?.Document == null || !overlay.Document.HasText)
            {
                UpdateSelectionBoxRect(overlay, show: true);
                return;
            }

            bool isBoxMode = LiveTextSelectionEngine.HitTestWord(overlay.Document, _dragStartPx, _dragStartPy, 10.0) < 0 &&
                             Math.Sqrt(Math.Pow(_dragEndPx - _dragStartPx, 2) + Math.Pow(_dragEndPy - _dragStartPy, 2)) >= 4.0;
            UpdateSelectionBoxRect(overlay, show: isBoxMode);

            IReadOnlyList<int> selected = LiveTextSelectionEngine.SelectWordsForDrag(
                overlay.Document, _dragStartPx, _dragStartPy, _dragEndPx, _dragEndPy);

            foreach (int prevIdx in overlay.SelectedIndices)
            {
                if (prevIdx >= 0 && prevIdx < overlay.WordRects.Count)
                {
                    overlay.WordRects[prevIdx].Background = _idleWordFillBrush;
                }
            }
            overlay.SelectedIndices.Clear();

            for (int i = 0; i < selected.Count; i++)
            {
                int idx = selected[i];
                overlay.SelectedIndices.Add(idx);
                if (idx >= 0 && idx < overlay.WordRects.Count)
                {
                    overlay.WordRects[idx].Background = _selectedWordFillBrush;
                }
            }

            if (selected.Count > 0)
            {
                overlay.StatusText.Text = selected.Count == 1
                    ? "1 word selected · Release to copy"
                    : $"{selected.Count} words selected · Release to copy";
            }
            else if (overlay.Document.HasText)
            {
                overlay.StatusText.Text = $"Live Text · Drag text to copy ({overlay.Document.FlatWords.Count} words)";
            }
        }

        private void UpdateSelectionBoxRect(MonitorOverlay overlay, bool show)
        {
            if (overlay?.SelectionBoxBorder == null) return;
            if (!show)
            {
                overlay.SelectionBoxBorder.Visibility = Visibility.Collapsed;
                return;
            }

            double scale = overlay.DpiScale > 0 ? overlay.DpiScale : 1.0;
            double x = Math.Min(_dragStartPx, _dragEndPx) / scale;
            double y = Math.Min(_dragStartPy, _dragEndPy) / scale;
            double w = Math.Abs(_dragEndPx - _dragStartPx) / scale;
            double h = Math.Abs(_dragEndPy - _dragStartPy) / scale;

            Canvas.SetLeft(overlay.SelectionBoxBorder, x);
            Canvas.SetTop(overlay.SelectionBoxBorder, y);
            overlay.SelectionBoxBorder.Width = Math.Max(1.0, w);
            overlay.SelectionBoxBorder.Height = Math.Max(1.0, h);
            overlay.SelectionBoxBorder.Visibility = Visibility.Visible;
        }

        private void FinalizeSelectionAndCopy(MonitorOverlay overlay)
        {
            overlay.SelectionBoxBorder.Visibility = Visibility.Collapsed;
            if (overlay.Document == null || !overlay.Document.HasText) return;

            IReadOnlyList<int> selected = LiveTextSelectionEngine.SelectWordsForDrag(
                overlay.Document, _dragStartPx, _dragStartPy, _dragEndPx, _dragEndPy);

            string text = LiveTextSelectionEngine.FormatSelectedText(overlay.Document, selected);
            if (!string.IsNullOrWhiteSpace(text))
            {
                Complete(new LiveTextResult(true, text, selected.Count));
            }
        }

        private void CopyAllFromOverlay(MonitorOverlay overlay)
        {
            if (_completed || _disposed || overlay?.Document == null || !overlay.Document.HasText) return;
            string all = LiveTextSelectionEngine.FormatAllText(overlay.Document);
            if (!string.IsNullOrWhiteSpace(all))
            {
                Complete(new LiveTextResult(true, all, overlay.Document.FlatWords.Count));
            }
        }

        private bool HandleVirtualKey(int vk)
        {
            if (vk == VK_ESCAPE)
            {
                Complete(LiveTextResult.Cancelled);
                return true;
            }

            bool ctrl = (GetKeyState(VK_CONTROL) & 0x8000) != 0;
            if (ctrl && vk == VK_A)
            {
                CopyAllFromOverlay(_activeOverlay);
                return true;
            }

            if ((ctrl && vk == VK_C) || vk == VK_RETURN)
            {
                if (_activeOverlay != null && _activeOverlay.SelectedIndices.Count > 0)
                {
                    string text = LiveTextSelectionEngine.FormatSelectedText(_activeOverlay.Document, _activeOverlay.SelectedIndices);
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        Complete(new LiveTextResult(true, text, _activeOverlay.SelectedIndices.Count));
                        return true;
                    }
                }
                CopyAllFromOverlay(_activeOverlay);
                return true;
            }

            return false;
        }

        private IntPtr OverlayWindowProc(
            IntPtr hWnd,
            uint uMsg,
            IntPtr wParam,
            IntPtr lParam,
            uint uIdSubclass,
            IntPtr dwRefData)
        {
            if (_completed || _disposed)
            {
                return DefSubclassProc(hWnd, uMsg, wParam, lParam);
            }

            if (uMsg == WM_SETCURSOR)
            {
                int hitTest = unchecked((short)(lParam.ToInt64() & 0xFFFF));
                if (hitTest == HTCLIENT)
                {
                    MonitorOverlay ov = FindOverlayByHwnd(hWnd);
                    IntPtr cursor = ov != null && ov.IsHoveredOverToolbar
                        ? _arrowCursor
                        : (ov != null && ov.IsHoveredOverText ? _ibeamCursor : _crossCursor);
                    if (cursor != IntPtr.Zero)
                    {
                        SetCursor(cursor);
                        return new IntPtr(1);
                    }
                }
            }
            else if (uMsg == WM_ACTIVATE)
            {
                int state = unchecked((short)(wParam.ToInt64() & 0xFFFF));
                if (_isActivated && state == WA_INACTIVE)
                {
                    if (lParam == IntPtr.Zero || !_overlayHwnds.Contains(lParam))
                    {
                        Complete(LiveTextResult.Cancelled);
                    }
                }
            }
            else if (uMsg == WM_KEYDOWN)
            {
                int vk = unchecked((int)(wParam.ToInt64() & 0xFFFF));
                if (HandleVirtualKey(vk))
                {
                    return IntPtr.Zero;
                }
            }

            return DefSubclassProc(hWnd, uMsg, wParam, lParam);
        }

        private MonitorOverlay FindOverlayByHwnd(IntPtr hwnd)
        {
            for (int i = 0; i < _overlays.Count; i++)
            {
                if (_overlays[i].Hwnd == hwnd) return _overlays[i];
            }
            return null;
        }

        private static double QueryDpiScale(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return 1.0;
            try
            {
                uint dpi = GetDpiForWindow(hwnd);
                if (dpi > 0) return IslandLayoutMath.NormalizeDpiScale(dpi / 96.0);
            }
            catch { }
            return 1.0;
        }

        private static void StripWindowFrame(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return;
            try
            {
                int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
                int cleanExStyle = (exStyle | WS_EX_TOOLWINDOW | WS_EX_TOPMOST) & ~WS_EX_APPWINDOW;
                if (exStyle != cleanExStyle)
                {
                    SetWindowLong(hwnd, GWL_EXSTYLE, cleanExStyle);
                }

                int style = GetWindowLong(hwnd, GWL_STYLE);
                int cleanStyle = (style & ~(WS_CAPTION | WS_THICKFRAME | WS_BORDER | WS_DLGFRAME | WS_SYSMENU)) | WS_POPUP | WS_VISIBLE;
                if (style != cleanStyle)
                {
                    SetWindowLong(hwnd, GWL_STYLE, cleanStyle);
                }

                int cornerPref = DWMWCP_DONOTROUND;
                DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPref, sizeof(int));

                uint borderColor = DWMWA_COLOR_NONE;
                DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref borderColor, sizeof(uint));
            }
            catch { }
        }

        private void Complete(LiveTextResult result)
        {
            if (_completed) return;
            _completed = true;

            try { _cts.Cancel(); } catch { }
            CleanupResources();
            _tcs.TrySetResult(result);
        }

        private void CleanupResources()
        {
            _isActivated = false;
            _isDragging = false;
            _dragOverlay = null;
            _activeOverlay = null;

            try { _snapshot?.Dispose(); } catch { }
            _snapshot = null;

            for (int i = 0; i < _overlays.Count; i++)
            {
                MonitorOverlay ov = _overlays[i];
                try
                {
                    if (ov.IsSubclassed && ov.Hwnd != IntPtr.Zero && ov.SubclassProc != null)
                    {
                        RemoveWindowSubclass(ov.Hwnd, ov.SubclassProc, (uint)(i + 1));
                        ov.IsSubclassed = false;
                    }
                }
                catch { }

                try
                {
                    if (ov.BackgroundImage != null) ov.BackgroundImage.Source = null;
                    ov.BackgroundBitmap = null;
                    ov.HighlightCanvas?.Children.Clear();
                    ov.WordRects.Clear();
                }
                catch { }

                try { ov.Window?.Close(); } catch { }
                ov.MonitorBgraSlice = null;
                ov.Window = null;
                ov.AppWindow = null;
                ov.Hwnd = IntPtr.Zero;
            }

            _overlays.Clear();
            _overlayHwnds.Clear();
            try { _cts.Dispose(); } catch { }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Complete(LiveTextResult.Cancelled);
        }
    }
}
