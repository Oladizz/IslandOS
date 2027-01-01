using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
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
    public readonly record struct ColorPickerResult(
        bool Picked,
        RgbColor Color,
        ColorFormatMode Format,
        string FormattedText,
        int ScreenX,
        int ScreenY)
    {
        public static ColorPickerResult Cancelled =>
            new ColorPickerResult(false, default, ColorFormatMode.Hex, string.Empty, 0, 0);
    }

    /// <summary>
    /// Borderless, per-monitor DPI-aware frozen-frame pixel loupe overlay session.
    /// Creates one topmost WinUI overlay window per connected monitor, renders the
    /// frozen desktop snapshot, tracks physical pixel coordinates accurately across
    /// mixed-DPI monitors, supports arrow-key single-pixel nudging and HEX/RGB/HSL
    /// cycling, and disposes all snapshot buffers and native handles immediately on exit.
    /// </summary>
    internal sealed partial class ColorPickerOverlaySession : IDisposable
    {
        private const int LoupeGridCells = 11;
        private const int LoupeCellPixels = 14;
        private const int LoupeBitmapSize = LoupeGridCells * LoupeCellPixels; // 154 px
        private const double LoupeCardWidthDip = 186.0;
        private const double LoupeCardHeightDip = 236.0;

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

        private const int VK_TAB = 0x09;
        private const int VK_RETURN = 0x0D;
        private const int VK_ESCAPE = 0x1B;
        private const int VK_SPACE = 0x20;
        private const int VK_LEFT = 0x25;
        private const int VK_UP = 0x26;
        private const int VK_RIGHT = 0x27;
        private const int VK_DOWN = 0x28;
        private const int VK_F = 0x46;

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
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetCursorPos(int X, int Y);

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
            public SubclassProc SubclassProc;
            public bool IsSubclassed;
            public Grid RootGrid;
            public Image BackgroundImage;
            public WriteableBitmap BackgroundBitmap;
            public Border LoupeCard;
            public Image LoupeGridImage;
            public WriteableBitmap LoupeBitmap;
            public Border SwatchBorder;
            public SolidColorBrush SwatchBrush;
            public TextBlock ValueText;
            public TextBlock FormatBadgeText;
            public TextBlock CoordsText;
            public double DpiScale = 1.0;
        }

        private readonly IReadOnlyList<DisplayMonitorInfo> _monitors;
        private readonly List<MonitorOverlay> _overlays = new List<MonitorOverlay>();
        private readonly HashSet<IntPtr> _overlayHwnds = new HashSet<IntPtr>();
        private readonly TaskCompletionSource<ColorPickerResult> _tcs =
            new TaskCompletionSource<ColorPickerResult>(TaskCreationOptions.RunContinuationsAsynchronously);

        private ColorPickerSnapshot _snapshot;
        private byte[] _loupeScratchBuffer;
        private IntPtr _crossCursor;
        private ColorFormatMode _formatMode = ColorFormatMode.Hex;
        private int _currentX;
        private int _currentY;
        private RgbColor _currentColor;
        private bool _isActivated;
        private bool _completed;
        private bool _disposed;

        public ColorPickerOverlaySession(
            ColorPickerSnapshot snapshot,
            IReadOnlyList<DisplayMonitorInfo> monitors)
        {
            _snapshot = snapshot ?? throw new ArgumentNullException(nameof(snapshot));
            _monitors = monitors ?? throw new ArgumentNullException(nameof(monitors));
        }

        public Task<ColorPickerResult> RunAsync()
        {
            if (_disposed || _completed)
            {
                return Task.FromResult(ColorPickerResult.Cancelled);
            }

            try
            {
                _crossCursor = LoadCursor(IntPtr.Zero, new IntPtr(IDC_CROSS));
                _loupeScratchBuffer = new byte[LoupeBitmapSize * LoupeBitmapSize * 4];

                int startX = _snapshot.OriginX + _snapshot.Width / 2;
                int startY = _snapshot.OriginY + _snapshot.Height / 2;
                if (GetCursorPos(out POINT pt))
                {
                    (startX, startY) = ColorPickerGeometry.ClampToMonitors(pt.X, pt.Y, _monitors);
                }

                _currentX = startX;
                _currentY = startY;

                MonitorOverlay activeOverlay = null;
                for (int i = 0; i < _monitors.Count; i++)
                {
                    DisplayMonitorInfo mon = _monitors[i];
                    if (mon.Width <= 0 || mon.Height <= 0) continue;

                    var overlay = CreateMonitorOverlay(mon, (uint)(i + 1));
                    _overlays.Add(overlay);
                    _overlayHwnds.Add(overlay.Hwnd);

                    if (mon.ContainsPoint(_currentX, _currentY))
                    {
                        activeOverlay = overlay;
                    }
                }

                if (_overlays.Count == 0)
                {
                    Complete(ColorPickerResult.Cancelled);
                    return _tcs.Task;
                }

                activeOverlay ??= _overlays[0];

                for (int i = 0; i < _overlays.Count; i++)
                {
                    ShowMonitorOverlay(_overlays[i]);
                }

                _isActivated = true;
                try { SetForegroundWindow(activeOverlay.Hwnd); } catch { }
                try { activeOverlay.Window.Activate(); } catch { }
                try { activeOverlay.RootGrid.Focus(FocusState.Programmatic); } catch { }

                UpdateSampledPixel(_currentX, _currentY);
            }
            catch
            {
                Complete(ColorPickerResult.Cancelled);
            }

            return _tcs.Task;
        }

        private MonitorOverlay CreateMonitorOverlay(DisplayMonitorInfo monitor, uint subclassId)
        {
            var bgBitmap = new WriteableBitmap(monitor.Width, monitor.Height);
            byte[] sliceBuffer = new byte[checked(monitor.Width * monitor.Height * 4)];
            if (_snapshot.CopyRegionBgra(monitor.X, monitor.Y, monitor.Width, monitor.Height, sliceBuffer))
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

            var loupeBitmap = new WriteableBitmap(LoupeBitmapSize, LoupeBitmapSize);
            var loupeGridImage = new Image
            {
                Source = loupeBitmap,
                Width = LoupeBitmapSize,
                Height = LoupeBitmapSize,
                Stretch = Stretch.Fill
            };
            AutomationHelper.SetDecorative(loupeGridImage);

            var loupeGridBorder = new Border
            {
                Width = LoupeBitmapSize,
                Height = LoupeBitmapSize,
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Color.FromArgb(140, 255, 255, 255)),
                Background = new SolidColorBrush(Colors.Black),
                Child = loupeGridImage
            };

            var swatchBrush = new SolidColorBrush(Colors.Black);
            var swatchBorder = new Border
            {
                Width = 28,
                Height = 28,
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1.5),
                BorderBrush = new SolidColorBrush(Color.FromArgb(180, 255, 255, 255)),
                Background = swatchBrush,
                VerticalAlignment = VerticalAlignment.Center
            };

            var valueText = new TextBlock
            {
                Text = "#000000",
                Foreground = new SolidColorBrush(Colors.White),
                FontFamily = new FontFamily("Cascadia Mono, Consolas, Segoe UI"),
                FontSize = 13.5,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1
            };

            var formatBadgeText = new TextBlock
            {
                Text = "HEX",
                Foreground = new SolidColorBrush(Color.FromArgb(255, 56, 189, 248)),
                FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI"),
                FontSize = 10,
                FontWeight = Microsoft.UI.Text.FontWeights.Bold
            };

            var coordsText = new TextBlock
            {
                Text = "0, 0",
                Foreground = new SolidColorBrush(Color.FromArgb(255, 148, 163, 184)),
                FontFamily = new FontFamily("Cascadia Mono, Consolas, Segoe UI"),
                FontSize = 10
            };

            var metaRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8
            };
            metaRow.Children.Add(formatBadgeText);
            metaRow.Children.Add(coordsText);

            var readoutStack = new StackPanel
            {
                Spacing = 1,
                VerticalAlignment = VerticalAlignment.Center
            };
            readoutStack.Children.Add(valueText);
            readoutStack.Children.Add(metaRow);

            var infoGrid = new Grid
            {
                ColumnSpacing = 8,
                Margin = new Thickness(0, 8, 0, 0)
            };
            infoGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            infoGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(swatchBorder, 0);
            Grid.SetColumn(readoutStack, 1);
            infoGrid.Children.Add(swatchBorder);
            infoGrid.Children.Add(readoutStack);

            var hintText = new TextBlock
            {
                Text = "Tab: Format • ↑↓←→: Nudge • Esc: Cancel",
                Foreground = new SolidColorBrush(Color.FromArgb(210, 148, 163, 184)),
                FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI"),
                FontSize = 9.5,
                Margin = new Thickness(0, 6, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1
            };

            var cardContent = new StackPanel();
            cardContent.Children.Add(loupeGridBorder);
            cardContent.Children.Add(infoGrid);
            cardContent.Children.Add(hintText);

            var loupeCard = new Border
            {
                Width = LoupeCardWidthDip,
                Padding = new Thickness(10),
                CornerRadius = new CornerRadius(12),
                Background = new SolidColorBrush(Color.FromArgb(242, 18, 20, 26)),
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Color.FromArgb(120, 255, 255, 255)),
                IsHitTestVisible = false,
                Visibility = Visibility.Collapsed,
                Child = cardContent
            };

            var hudCanvas = new Canvas
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                IsHitTestVisible = false
            };
            hudCanvas.Children.Add(loupeCard);

            var rootGrid = new Grid
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                Background = new SolidColorBrush(Colors.Transparent),
                IsTabStop = true
            };
            AutomationProperties.SetName(rootGrid, "Screen color picker overlay");
            AutomationProperties.SetHelpText(
                rootGrid,
                "Move cursor or press arrow keys to inspect pixels. Press Tab to switch HEX, RGB, or HSL. Left-click or press Enter to copy. Right-click or press Escape to cancel.");
            rootGrid.Children.Add(bgImage);
            rootGrid.Children.Add(hudCanvas);

            rootGrid.PointerMoved += OnOverlayPointerMoved;
            rootGrid.PointerPressed += OnOverlayPointerPressed;
            rootGrid.PointerWheelChanged += OnOverlayPointerWheelChanged;
            rootGrid.KeyDown += OnOverlayKeyDown;

            var window = new Window
            {
                Title = "IslandOS Color Picker",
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
                LoupeCard = loupeCard,
                LoupeGridImage = loupeGridImage,
                LoupeBitmap = loupeBitmap,
                SwatchBorder = swatchBorder,
                SwatchBrush = swatchBrush,
                ValueText = valueText,
                FormatBadgeText = formatBadgeText,
                CoordsText = coordsText
            };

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
                if (hitTest == HTCLIENT && _crossCursor != IntPtr.Zero)
                {
                    SetCursor(_crossCursor);
                    return new IntPtr(1);
                }
            }
            else if (uMsg == WM_ACTIVATE)
            {
                int state = unchecked((short)(wParam.ToInt64() & 0xFFFF));
                if (_isActivated && state == WA_INACTIVE)
                {
                    // Cancel immediately when focus switches to any external window (outside our overlay windows).
                    if (lParam == IntPtr.Zero || !_overlayHwnds.Contains(lParam))
                    {
                        Complete(ColorPickerResult.Cancelled);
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

        private bool HandleVirtualKey(int vk)
        {
            if (_completed || _disposed) return false;

            switch (vk)
            {
                case VK_ESCAPE:
                    Complete(ColorPickerResult.Cancelled);
                    return true;
                case VK_RETURN:
                    ConfirmCurrentColor();
                    return true;
                case VK_TAB:
                case VK_SPACE:
                case VK_F:
                    CycleFormat(forward: true);
                    return true;
                case VK_LEFT:
                    NudgeBy(-1, 0);
                    return true;
                case VK_RIGHT:
                    NudgeBy(1, 0);
                    return true;
                case VK_UP:
                    NudgeBy(0, -1);
                    return true;
                case VK_DOWN:
                    NudgeBy(0, 1);
                    return true;
                default:
                    return false;
            }
        }

        private void OnOverlayKeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (HandleVirtualKey((int)e.Key))
            {
                e.Handled = true;
            }
        }

        private void OnOverlayPointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (_completed || _disposed) return;
            if (GetCursorPos(out POINT pt))
            {
                var (x, y) = ColorPickerGeometry.ClampToMonitors(pt.X, pt.Y, _monitors);
                if (x != _currentX || y != _currentY)
                {
                    UpdateSampledPixel(x, y);
                }
            }
        }

        private void OnOverlayPointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (_completed || _disposed) return;
            PointerPoint point = e.GetCurrentPoint(null);
            if (point.Properties.IsRightButtonPressed)
            {
                e.Handled = true;
                Complete(ColorPickerResult.Cancelled);
                return;
            }

            if (point.Properties.IsLeftButtonPressed)
            {
                e.Handled = true;
                if (GetCursorPos(out POINT pt))
                {
                    var (x, y) = ColorPickerGeometry.ClampToMonitors(pt.X, pt.Y, _monitors);
                    UpdateSampledPixel(x, y);
                }
                ConfirmCurrentColor();
            }
        }

        private void OnOverlayPointerWheelChanged(object sender, PointerRoutedEventArgs e)
        {
            if (_completed || _disposed) return;
            int delta = e.GetCurrentPoint(null).Properties.MouseWheelDelta;
            if (delta != 0)
            {
                CycleFormat(forward: delta < 0);
                e.Handled = true;
            }
        }

        private void NudgeBy(int dx, int dy)
        {
            var (nextX, nextY) = ColorPickerGeometry.NudgePixel(_currentX, _currentY, dx, dy, _monitors);
            try { SetCursorPos(nextX, nextY); } catch { }
            UpdateSampledPixel(nextX, nextY);
        }

        private void CycleFormat(bool forward)
        {
            _formatMode = forward
                ? ColorPickerColorMath.NextFormat(_formatMode)
                : ColorPickerColorMath.PreviousFormat(_formatMode);
            UpdateSampledPixel(_currentX, _currentY);
        }

        private void ConfirmCurrentColor()
        {
            string formatted = ColorPickerColorMath.FormatColor(_currentColor, _formatMode);
            Complete(new ColorPickerResult(true, _currentColor, _formatMode, formatted, _currentX, _currentY));
        }

        private void UpdateSampledPixel(int screenX, int screenY)
        {
            if (_completed || _disposed || _snapshot == null || _snapshot.IsDisposed) return;

            _currentX = screenX;
            _currentY = screenY;

            if (!_snapshot.TrySamplePixel(screenX, screenY, out RgbColor sampled))
            {
                return;
            }

            _currentColor = sampled;
            string formatted = ColorPickerColorMath.FormatColor(sampled, _formatMode);
            string formatLabel = ColorPickerColorMath.GetFormatLabel(_formatMode);
            string coords = $"{screenX}, {screenY}";

            bool loupeRendered = _loupeScratchBuffer != null &&
                _snapshot.RenderMagnifiedLoupeBgra(
                    screenX,
                    screenY,
                    LoupeGridCells,
                    LoupeCellPixels,
                    _loupeScratchBuffer);

            MonitorOverlay activeOverlay = null;
            for (int i = 0; i < _overlays.Count; i++)
            {
                if (_overlays[i].Monitor.ContainsPoint(screenX, screenY))
                {
                    activeOverlay = _overlays[i];
                    break;
                }
            }
            activeOverlay ??= _overlays.Count > 0 ? _overlays[0] : null;

            for (int i = 0; i < _overlays.Count; i++)
            {
                MonitorOverlay ov = _overlays[i];
                if (!ReferenceEquals(ov, activeOverlay))
                {
                    if (ov.LoupeCard.Visibility != Visibility.Collapsed)
                    {
                        ov.LoupeCard.Visibility = Visibility.Collapsed;
                    }
                    continue;
                }

                ov.DpiScale = QueryDpiScale(ov.Hwnd);
                var (cursorDipX, cursorDipY) = ColorPickerGeometry.PhysicalToMonitorDip(
                    screenX, screenY, ov.Monitor, ov.DpiScale);

                double monitorDipW = ov.Monitor.Width / ov.DpiScale;
                double monitorDipH = ov.Monitor.Height / ov.DpiScale;
                var (leftDip, topDip) = ColorPickerGeometry.ComputeLoupePositionDip(
                    cursorDipX,
                    cursorDipY,
                    monitorDipW,
                    monitorDipH,
                    LoupeCardWidthDip,
                    LoupeCardHeightDip);

                Canvas.SetLeft(ov.LoupeCard, leftDip);
                Canvas.SetTop(ov.LoupeCard, topDip);

                if (loupeRendered)
                {
                    using (Stream stream = ov.LoupeBitmap.PixelBuffer.AsStream())
                    {
                        stream.Write(_loupeScratchBuffer, 0, _loupeScratchBuffer.Length);
                    }
                    ov.LoupeBitmap.Invalidate();
                }

                ov.SwatchBrush.Color = Color.FromArgb(255, sampled.R, sampled.G, sampled.B);
                ov.ValueText.Text = formatted;
                ov.FormatBadgeText.Text = formatLabel;
                ov.CoordsText.Text = coords;
                if (ov.LoupeCard.Visibility != Visibility.Visible)
                {
                    ov.LoupeCard.Visibility = Visibility.Visible;
                }
            }
        }

        private void Complete(ColorPickerResult result)
        {
            if (_completed) return;
            _completed = true;

            CleanupResources();
            _tcs.TrySetResult(result);
        }

        private void CleanupResources()
        {
            _isActivated = false;

            try { _snapshot?.Dispose(); } catch { }
            _snapshot = null;
            _loupeScratchBuffer = null;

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
                    if (ov.RootGrid != null)
                    {
                        ov.RootGrid.PointerMoved -= OnOverlayPointerMoved;
                        ov.RootGrid.PointerPressed -= OnOverlayPointerPressed;
                        ov.RootGrid.PointerWheelChanged -= OnOverlayPointerWheelChanged;
                        ov.RootGrid.KeyDown -= OnOverlayKeyDown;
                    }
                }
                catch { }

                try
                {
                    if (ov.BackgroundImage != null) ov.BackgroundImage.Source = null;
                    if (ov.LoupeGridImage != null) ov.LoupeGridImage.Source = null;
                    ov.BackgroundBitmap = null;
                    ov.LoupeBitmap = null;
                }
                catch { }

                try { ov.Window?.Close(); } catch { }
                ov.Window = null;
                ov.AppWindow = null;
                ov.Hwnd = IntPtr.Zero;
            }

            _overlays.Clear();
            _overlayHwnds.Clear();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Complete(ColorPickerResult.Cancelled);
        }
    }
}
