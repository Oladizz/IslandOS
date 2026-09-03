using System;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using WinRT.Interop;
using Windows.ApplicationModel.DataTransfer;
using System.Diagnostics;

namespace IslandOS.UI
{
    public sealed partial class MainWindow : Window
    {
        private AppWindow _appWindow;
        private bool _startupConfigurationComplete;
        private DispatcherTimer _pomodoroTimer;
        private int _timeRemaining = 25 * 60;
        private bool _isTimerRunning = false;
        
        // Window Animation State
        private DispatcherTimer _animTimer;
        private double _currentWidth = 160;
        private double _currentHeight = 44;
        private double _targetWidth = 160;
        private double _targetHeight = 44;
        private double _currentRadius = 22;
        private double _targetRadius = 22;
        private int _screenWidth = 1920;
        private bool _isHovered = false;

        [DllImport("user32.dll")]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
        
        [DllImport("user32.dll")]
        public static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool bRedraw);
        
        [DllImport("gdi32.dll")]
        public static extern IntPtr CreateRoundRectRgn(int x1, int y1, int x2, int y2, int cx, int cy);
        
        [DllImport("gdi32.dll")]
        public static extern bool DeleteObject(IntPtr hObject);

        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_LAYERED = 0x00080000;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        
        private IntPtr _hwnd;

        public MainWindow()
        {
            try
            {
                this.InitializeComponent();
                this.Activated += OnWindowActivated;
                RootGrid.Loaded += OnWindowLoaded;
                
                // Set up Pomodoro Timer
                _pomodoroTimer = new DispatcherTimer();
                _pomodoroTimer.Interval = TimeSpan.FromSeconds(1);
                _pomodoroTimer.Tick += PomodoroTimer_Tick;

                // Set up Window Animation Timer (runs at ~60fps)
                _animTimer = new DispatcherTimer();
                _animTimer.Interval = TimeSpan.FromMilliseconds(16);
                _animTimer.Tick += AnimTimer_Tick;

                // Setup Calendar
                SetupCalendar();
            }
            catch (Exception ex)
            {
                App.WriteCrashLog("MainWindow constructor failed", ex);
                throw;
            }
        }

        private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
        {
            if (_startupConfigurationComplete) return;
            _startupConfigurationComplete = true;
            ConfigureWindowLayout();
        }

        private void OnWindowLoaded(object sender, RoutedEventArgs e)
        {
            if (_startupConfigurationComplete) return;
            _startupConfigurationComplete = true;
            ConfigureWindowLayout();
        }

        private void ConfigureWindowLayout()
        {
            try
            {
                _hwnd = WindowNative.GetWindowHandle(this);
                if (_hwnd == IntPtr.Zero) return;

                WindowId windowId = Win32Interop.GetWindowIdFromWindow(_hwnd);
                _appWindow = AppWindow.GetFromWindowId(windowId);
                if (_appWindow == null) return;

                var presenter = _appWindow.Presenter as OverlappedPresenter;
                if (presenter != null)
                {
                    presenter.IsAlwaysOnTop = true;
                    presenter.SetBorderAndTitleBar(false, false);
                    presenter.IsMaximizable = false;
                    presenter.IsMinimizable = false;
                    presenter.IsResizable = false;
                }

                // Transparent background setup (no acrylic, pure raw)
                this.SystemBackdrop = null; 
                this.ExtendsContentIntoTitleBar = true;

                // Make window a tool window to fully support hiding from Alt+Tab
                int exStyle = GetWindowLong(_hwnd, GWL_EXSTYLE);
                SetWindowLong(_hwnd, GWL_EXSTYLE, exStyle | WS_EX_TOOLWINDOW);

                var displayArea = DisplayArea.GetFromWindowId(windowId, DisplayAreaFallback.Primary);
                if (displayArea != null)
                {
                    _screenWidth = displayArea.WorkArea.Width;
                }
                
                // Initialize perfectly tight window sizes
                ApplyWindowBounds();
                _animTimer.Start();
            }
            catch (Exception ex)
            {
                App.WriteCrashLog("MainWindow.ConfigureWindowLayout failed", ex);
            }
        }

        // --- SLOW MORPHING WINDOW ANIMATION ---

        private void AnimTimer_Tick(object sender, object e)
        {
            // Lerp sizes for a slow, smooth, deliberate morph over time
            // Lerp factor of 0.08 means it takes about 1 second to fully transition
            double lerp = 0.08;
            
            bool changed = false;
            
            if (Math.Abs(_currentWidth - _targetWidth) > 0.5)
            {
                _currentWidth += (_targetWidth - _currentWidth) * lerp;
                changed = true;
            }
            else _currentWidth = _targetWidth;
            
            if (Math.Abs(_currentHeight - _targetHeight) > 0.5)
            {
                _currentHeight += (_targetHeight - _currentHeight) * lerp;
                changed = true;
            }
            else _currentHeight = _targetHeight;
            
            if (Math.Abs(_currentRadius - _targetRadius) > 0.5)
            {
                _currentRadius += (_targetRadius - _currentRadius) * lerp;
                changed = true;
            }
            else _currentRadius = _targetRadius;

            if (changed && _hwnd != IntPtr.Zero)
            {
                ApplyWindowBounds();
            }
        }

        private void ApplyWindowBounds()
        {
            int w = (int)_currentWidth;
            int h = (int)_currentHeight;
            int r = (int)_currentRadius * 2; // CreateRoundRectRgn diameter
            int x = (_screenWidth - w) / 2;
            int y = 12; // 12px from top

            // Move and resize the actual window container
            _appWindow.MoveAndResize(new Windows.Graphics.RectInt32(x, y, w, h));
            
            // Set the window region to perfectly clip the background out! (creates true pill shape)
            IntPtr hRgn = CreateRoundRectRgn(0, 0, w, h, r, r);
            SetWindowRgn(_hwnd, hRgn, true);
            DeleteObject(hRgn);
        }

        private void Island_PointerEntered(object sender, PointerRoutedEventArgs e)
        {
            _isHovered = true;
            
            // Expand to 4x pill width slowly
            _targetWidth = 640; 
            _targetHeight = 320;
            _targetRadius = 24; // slightly less round when expanded

            CollapsedText.Visibility = Visibility.Collapsed;
            
            foreach (UIElement child in NavStack.Children)
            {
                if (child is Border b) b.Visibility = Visibility.Visible;
            }
            
            ContentArea.Visibility = Visibility.Visible;
            ActiveIndicator.Opacity = 1;
            CloseButton.Opacity = 1;
            SettingsIcon.Opacity = 1;
            
            Storyboard sb = new Storyboard();
            DoubleAnimation opacityAnim = new DoubleAnimation() { To = 1, Duration = new Duration(TimeSpan.FromMilliseconds(800)) };
            Storyboard.SetTarget(opacityAnim, ContentArea);
            Storyboard.SetTargetProperty(opacityAnim, "Opacity");
            sb.Children.Add(opacityAnim);
            sb.Begin();
        }

        private void Island_PointerExited(object sender, PointerRoutedEventArgs e)
        {
            _isHovered = false;
            
            // Shrink back to tiny pill
            _targetWidth = 160;
            _targetHeight = 44;
            _targetRadius = 22; // fully rounded pill

            CollapsedText.Visibility = Visibility.Visible;
            
            foreach (UIElement child in NavStack.Children)
            {
                if (child is Border b) b.Visibility = Visibility.Collapsed;
            }
            
            ContentArea.Opacity = 0;
            ContentArea.Visibility = Visibility.Collapsed;
            ActiveIndicator.Opacity = 0;
            CloseButton.Opacity = 0;
            SettingsIcon.Opacity = 0;
        }

        // --- NAVIGATION & INDICATOR ---

        private void Tab_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (sender is Border border && border.Tag is string tag)
            {
                // Animate indicator dot to the selected tab
                var transform = border.TransformToVisual(NavStack);
                var point = transform.TransformPoint(new Windows.Foundation.Point(0, 0));
                
                Storyboard sb = new Storyboard();
                DoubleAnimation moveAnim = new DoubleAnimation();
                moveAnim.To = point.X + (border.ActualWidth / 2) - 2; 
                moveAnim.Duration = new Duration(TimeSpan.FromMilliseconds(400));
                moveAnim.EasingFunction = new CircleEase() { EasingMode = EasingMode.EaseOut };
                
                Storyboard.SetTarget(moveAnim, IndicatorTransform);
                Storyboard.SetTargetProperty(moveAnim, "X");
                sb.Children.Add(moveAnim);
                sb.Begin();

                // Switch panels
                MediaPanel.Visibility = Visibility.Collapsed;
                CalendarPanel.Visibility = Visibility.Collapsed;
                TasksPanel.Visibility = Visibility.Collapsed;
                ClipboardPanel.Visibility = Visibility.Collapsed;
                PomodoroPanel.Visibility = Visibility.Collapsed;
                ShelfPanel.Visibility = Visibility.Collapsed;

                switch (tag)
                {
                    case "Media": MediaPanel.Visibility = Visibility.Visible; break;
                    case "Calendar": CalendarPanel.Visibility = Visibility.Visible; break;
                    case "Tasks": TasksPanel.Visibility = Visibility.Visible; break;
                    case "Clipboard": ClipboardPanel.Visibility = Visibility.Visible; break;
                    case "Pomodoro": PomodoroPanel.Visibility = Visibility.Visible; break;
                    case "Shelf": ShelfPanel.Visibility = Visibility.Visible; break;
                }
                
                // Update active appearance
                foreach (UIElement child in NavStack.Children)
                {
                    if (child is Border b && b != border) b.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                }
                border.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(38, 255, 255, 255)); // #26FFFFFF
            }
        }

        private void Tab_PointerEntered(object sender, PointerRoutedEventArgs e)
        {
            if (sender is Border border && border.RenderTransform is ScaleTransform scale)
            {
                AnimateScale(scale, 1.15);
            }
        }

        private void Tab_PointerExited(object sender, PointerRoutedEventArgs e)
        {
            if (sender is Border border && border.RenderTransform is ScaleTransform scale)
            {
                AnimateScale(scale, 1.0);
            }
        }

        private void AnimateScale(ScaleTransform scale, double to)
        {
            Storyboard sb = new Storyboard();
            DoubleAnimation scaleX = new DoubleAnimation() { To = to, Duration = new Duration(TimeSpan.FromMilliseconds(150)) };
            DoubleAnimation scaleY = new DoubleAnimation() { To = to, Duration = new Duration(TimeSpan.FromMilliseconds(150)) };
            Storyboard.SetTarget(scaleX, scale);
            Storyboard.SetTargetProperty(scaleX, "ScaleX");
            Storyboard.SetTarget(scaleY, scale);
            Storyboard.SetTargetProperty(scaleY, "ScaleY");
            sb.Children.Add(scaleX);
            sb.Children.Add(scaleY);
            sb.Begin();
        }

        // --- POMODORO TIMER ---
        
        private void Pomodoro_Toggle(object sender, RoutedEventArgs e)
        {
            _isTimerRunning = !_isTimerRunning;
            if (_isTimerRunning) _pomodoroTimer.Start();
            else _pomodoroTimer.Stop();
        }

        private void PomodoroTimer_Tick(object sender, object e)
        {
            if (_timeRemaining > 0)
            {
                _timeRemaining--;
                int m = _timeRemaining / 60;
                int s = _timeRemaining % 60;
                TimerText.Text = $"{m:D2}:{s:D2}";
            }
            else
            {
                _pomodoroTimer.Stop();
                _isTimerRunning = false;
                TimerStatus.Text = "BREAK TIME";
                TimerStatus.Foreground = new SolidColorBrush(Microsoft.UI.Colors.Green);
            }
        }

        // --- SHELF DRAG & DROP ---

        private void Shelf_DragOver(object sender, DragEventArgs e)
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
        }

        private void Shelf_Drop(object sender, DragEventArgs e)
        {
            if (e.DataView.Contains(StandardDataFormats.StorageItems))
            {
                if (sender is Border border)
                {
                    border.Background = new SolidColorBrush(Microsoft.UI.Colors.DeepSkyBlue);
                    border.Child = new FontIcon() { Glyph = "", FontSize = 24, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White) };
                }
            }
        }

        // --- CALENDAR LOGIC ---
        
        private void SetupCalendar()
        {
            var now = DateTime.Now;
            CalendarMonthText.Text = now.ToString("MMMM yyyy");
            
            CalendarDatesGrid.ColumnDefinitions.Clear();
            CalendarDatesGrid.RowDefinitions.Clear();
            for (int i=0; i<7; i++) CalendarDatesGrid.ColumnDefinitions.Add(new ColumnDefinition() { Width = new GridLength(1, GridUnitType.Star) });
            for (int i=0; i<5; i++) CalendarDatesGrid.RowDefinitions.Add(new RowDefinition() { Height = GridLength.Auto });

            int day = 1;
            for (int r = 0; r < 5; r++)
            {
                for (int c = 0; c < 7; c++)
                {
                    if (day <= DateTime.DaysInMonth(now.Year, now.Month))
                    {
                        var tb = new TextBlock() { 
                            Text = day.ToString(), 
                            HorizontalAlignment = HorizontalAlignment.Center, 
                            Margin = new Thickness(0, 8, 0, 8),
                            FontSize = 13,
                            Foreground = new SolidColorBrush((day == now.Day) ? Microsoft.UI.Colors.White : Windows.UI.Color.FromArgb(255, 140, 140, 140)),
                            FontWeight = (day == now.Day) ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.Normal
                        };
                        
                        if (day == now.Day)
                        {
                            var bg = new Border() { Background = new SolidColorBrush(Microsoft.UI.Colors.DeepSkyBlue), CornerRadius = new CornerRadius(16), Width = 28, Height = 28 };
                            bg.Child = tb;
                            Grid.SetRow(bg, r);
                            Grid.SetColumn(bg, c);
                            CalendarDatesGrid.Children.Add(bg);
                        }
                        else
                        {
                            Grid.SetRow(tb, r);
                            Grid.SetColumn(tb, c);
                            CalendarDatesGrid.Children.Add(tb);
                        }
                        day++;
                    }
                }
            }
        }
    }
}
