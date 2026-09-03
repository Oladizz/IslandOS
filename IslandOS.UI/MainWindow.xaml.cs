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
        private DispatcherTimer _hoverTimer;
        private DispatcherTimer _pomodoroTimer;
        private int _timeRemaining = 25 * 60;
        private bool _isTimerRunning = false;
        private bool _isExpanded = false;

        [DllImport("user32.dll")]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_LAYERED = 0x00080000;
        private const int WS_EX_TRANSPARENT = 0x00000020;
        private const int WS_EX_TOOLWINDOW = 0x00000080;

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
                IntPtr hwnd = WindowNative.GetWindowHandle(this);
                if (hwnd == IntPtr.Zero) return;

                WindowId windowId = Win32Interop.GetWindowIdFromWindow(hwnd);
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

                // Transparent background setup
                this.SystemBackdrop = null; // No acrylic/mica, pure transparent
                this.ExtendsContentIntoTitleBar = true;

                // Make window a layered tool window to fully support transparency and hide from Alt+Tab
                int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
                SetWindowLong(hwnd, GWL_EXSTYLE, exStyle | WS_EX_LAYERED | WS_EX_TOOLWINDOW);

                // Resize to full screen width (invisible wrapper) so notch can sit in middle
                var displayArea = DisplayArea.GetFromWindowId(windowId, DisplayAreaFallback.Primary);
                if (displayArea != null)
                {
                    // Full width, short height so it doesn't block clicks below the notch
                    _appWindow.Resize(new Windows.Graphics.SizeInt32(displayArea.WorkArea.Width, 600));
                    _appWindow.Move(new Windows.Graphics.PointInt32(0, 0));
                }
            }
            catch (Exception ex)
            {
                App.WriteCrashLog("MainWindow.ConfigureWindowLayout failed", ex);
            }
        }

        // --- ANIMATIONS & MORPHING ---

        private void Island_PointerEntered(object sender, PointerRoutedEventArgs e)
        {
            _isExpanded = true;
            AnimateExpansion(true);
        }

        private void Island_PointerExited(object sender, PointerRoutedEventArgs e)
        {
            _isExpanded = false;
            AnimateExpansion(false);
        }

        private void PillBorder_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            // Optional: force expand on click if needed
        }

        private void AnimateExpansion(bool expand)
        {
            // Spring/Morph animation simulation
            Storyboard sb = new Storyboard();
            
            DoubleAnimation widthAnim = new DoubleAnimation();
            widthAnim.To = expand ? 550 : 160;
            widthAnim.Duration = new Duration(TimeSpan.FromMilliseconds(300));
            widthAnim.EnableDependentAnimation = true;
            Storyboard.SetTarget(widthAnim, IslandContainer);
            Storyboard.SetTargetProperty(widthAnim, "Width");

            DoubleAnimation radiusAnim = new DoubleAnimation();
            radiusAnim.To = expand ? 32 : 20;
            radiusAnim.Duration = new Duration(TimeSpan.FromMilliseconds(300));
            radiusAnim.EnableDependentAnimation = true;
            Storyboard.SetTarget(radiusAnim, PillBorder);
            Storyboard.SetTargetProperty(radiusAnim, "CornerRadius");

            sb.Children.Add(widthAnim);
            sb.Children.Add(radiusAnim);

            if (expand)
            {
                CollapsedText.Visibility = Visibility.Collapsed;
                
                foreach (UIElement child in NavStack.Children)
                {
                    if (child is Border b) b.Visibility = Visibility.Visible;
                }
                
                ContentArea.Visibility = Visibility.Visible;
                ActiveIndicator.Opacity = 1;
                CloseButton.Opacity = 1;
                SettingsIcon.Opacity = 1;
                
                DoubleAnimation opacityAnim = new DoubleAnimation() { To = 1, Duration = new Duration(TimeSpan.FromMilliseconds(400)) };
                Storyboard.SetTarget(opacityAnim, ContentArea);
                Storyboard.SetTargetProperty(opacityAnim, "Opacity");
                sb.Children.Add(opacityAnim);
            }
            else
            {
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

            sb.Begin();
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
                // Calculate center of the tab relative to the NavStack
                moveAnim.To = point.X + (border.ActualWidth / 2) - 2; 
                moveAnim.Duration = new Duration(TimeSpan.FromMilliseconds(300));
                
                // Easing function for smooth slide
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
                // Visually indicate item dropped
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
            
            // Simple generic calendar setup
            // (Real app would compute days of month, here we just fill some dots)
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
