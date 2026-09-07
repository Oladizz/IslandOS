import os

xaml = """<Window
    x:Class="IslandOS.UI.MainWindow"
    xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
    xmlns:media="using:Microsoft.UI.Xaml.Media"
    Title="IslandOS">

    <Grid x:Name="RootGrid" Background="#E6000000" PointerEntered="Island_PointerEntered" PointerExited="Island_PointerExited">
        <Grid x:Name="ExpandedContent" Margin="16,10,16,10">
            <Grid.RowDefinitions>
                <RowDefinition Height="Auto"/>
                <RowDefinition Height="*"/>
            </Grid.RowDefinitions>

            <!-- TOP NAVIGATION PILL -->
            <Grid x:Name="TopNav" HorizontalAlignment="Stretch" Margin="0,0,0,0">
                <!-- Navigation Close (X) Button -->
                <Border x:Name="CloseButton" Background="#33FFFFFF" CornerRadius="12" Width="24" Height="24" HorizontalAlignment="Center" VerticalAlignment="Top" Margin="0,-24,120,0" Opacity="0">
                    <FontIcon Glyph="&#xE711;" FontSize="10" Foreground="#8C8C8C" HorizontalAlignment="Center" VerticalAlignment="Center"/>
                </Border>
                
                <!-- Active Indicator Dot -->
                <Ellipse x:Name="ActiveIndicator" Width="4" Height="4" Fill="#F5A623" HorizontalAlignment="Left" VerticalAlignment="Top" Margin="0,-6,0,0" Opacity="0">
                    <Ellipse.RenderTransform>
                        <TranslateTransform x:Name="IndicatorTransform" X="0"/>
                    </Ellipse.RenderTransform>
                </Ellipse>

                <StackPanel x:Name="NavStack" Orientation="Horizontal" HorizontalAlignment="Center" Spacing="8">
                    
                    <!-- Collapsed State: Name and Audio Waveform -->
                    <StackPanel x:Name="CollapsedContent" Orientation="Horizontal" Spacing="8" VerticalAlignment="Center" HorizontalAlignment="Center">
                        <TextBlock Text="Oladizz" Foreground="White" FontWeight="SemiBold" FontSize="14" VerticalAlignment="Center"/>
                        
                        <!-- Hardware Accelerated Audio Waveform -->
                        <StackPanel Orientation="Horizontal" Spacing="2" VerticalAlignment="Center" Margin="4,0,0,0">
                            <Rectangle Width="3" Height="14" Fill="#1DB954" RadiusX="1.5" RadiusY="1.5">
                                <Rectangle.RenderTransform><ScaleTransform x:Name="Wave1" ScaleY="0.2" CenterY="7"/></Rectangle.RenderTransform>
                            </Rectangle>
                            <Rectangle Width="3" Height="14" Fill="#1DB954" RadiusX="1.5" RadiusY="1.5">
                                <Rectangle.RenderTransform><ScaleTransform x:Name="Wave2" ScaleY="0.5" CenterY="7"/></Rectangle.RenderTransform>
                            </Rectangle>
                            <Rectangle Width="3" Height="14" Fill="#1DB954" RadiusX="1.5" RadiusY="1.5">
                                <Rectangle.RenderTransform><ScaleTransform x:Name="Wave3" ScaleY="0.8" CenterY="7"/></Rectangle.RenderTransform>
                            </Rectangle>
                            <Rectangle Width="3" Height="14" Fill="#1DB954" RadiusX="1.5" RadiusY="1.5">
                                <Rectangle.RenderTransform><ScaleTransform x:Name="Wave4" ScaleY="0.4" CenterY="7"/></Rectangle.RenderTransform>
                            </Rectangle>
                            <Rectangle Width="3" Height="14" Fill="#1DB954" RadiusX="1.5" RadiusY="1.5">
                                <Rectangle.RenderTransform><ScaleTransform x:Name="Wave5" ScaleY="0.6" CenterY="7"/></Rectangle.RenderTransform>
                            </Rectangle>
                        </StackPanel>
                    </StackPanel>

                    <!-- Spotify Tab Icon -->
                    <Border x:Name="SpotifyTab" Background="Transparent" CornerRadius="12" Width="36" Height="32" PointerPressed="Tab_PointerPressed" PointerEntered="Tab_PointerEntered" PointerExited="Tab_PointerExited" Tag="Media" Visibility="Collapsed">
                        <Border.RenderTransform><ScaleTransform ScaleX="1" ScaleY="1" CenterX="18" CenterY="16"/></Border.RenderTransform>
                        <FontIcon Glyph="&#xE189;" FontSize="16" Foreground="#1DB954" HorizontalAlignment="Center" VerticalAlignment="Center"/>
                    </Border>
                    
                    <!-- Calendar Tab Icon -->
                    <Border x:Name="CalendarTab" Background="Transparent" CornerRadius="16" Padding="14,8" PointerPressed="Tab_PointerPressed" PointerEntered="Tab_PointerEntered" PointerExited="Tab_PointerExited" Tag="Calendar" Visibility="Collapsed">
                        <Border.RenderTransform><ScaleTransform ScaleX="1" ScaleY="1" CenterX="40" CenterY="16"/></Border.RenderTransform>
                        <StackPanel Orientation="Horizontal" Spacing="8">
                            <FontIcon Glyph="&#xE787;" FontSize="14" Foreground="White"/>
                            <TextBlock Text="Calendar" Foreground="White" FontSize="14" FontWeight="SemiBold" VerticalAlignment="Center"/>
                        </StackPanel>
                    </Border>

                    <!-- Tasks Tab Icon -->
                    <Border x:Name="TasksTab" Background="Transparent" CornerRadius="12" Width="36" Height="32" PointerPressed="Tab_PointerPressed" PointerEntered="Tab_PointerEntered" PointerExited="Tab_PointerExited" Tag="Tasks" Visibility="Collapsed">
                        <Border.RenderTransform><ScaleTransform ScaleX="1" ScaleY="1" CenterX="18" CenterY="16"/></Border.RenderTransform>
                        <FontIcon Glyph="&#xE73A;" FontSize="14" Foreground="#8C8C8C" HorizontalAlignment="Center" VerticalAlignment="Center"/>
                    </Border>
                    
                    <!-- Clipboard Tab Icon -->
                    <Border x:Name="ClipboardTab" Background="Transparent" CornerRadius="12" Width="36" Height="32" PointerPressed="Tab_PointerPressed" PointerEntered="Tab_PointerEntered" PointerExited="Tab_PointerExited" Tag="Clipboard" Visibility="Collapsed">
                        <Border.RenderTransform><ScaleTransform ScaleX="1" ScaleY="1" CenterX="18" CenterY="16"/></Border.RenderTransform>
                        <FontIcon Glyph="&#xE77F;" FontSize="14" Foreground="#8C8C8C" HorizontalAlignment="Center" VerticalAlignment="Center"/>
                    </Border>
                    
                    <!-- Shelf Tab Icon -->
                    <Border x:Name="ShelfTab" Background="Transparent" CornerRadius="12" Width="36" Height="32" PointerPressed="Tab_PointerPressed" PointerEntered="Tab_PointerEntered" PointerExited="Tab_PointerExited" Tag="Shelf" Visibility="Collapsed">
                        <Border.RenderTransform><ScaleTransform ScaleX="1" ScaleY="1" CenterX="18" CenterY="16"/></Border.RenderTransform>
                        <FontIcon Glyph="&#xE8F1;" FontSize="14" Foreground="#8C8C8C" HorizontalAlignment="Center" VerticalAlignment="Center"/>
                    </Border>
                    
                    <!-- Pomodoro Tab Icon -->
                    <Border x:Name="PomodoroTab" Background="Transparent" CornerRadius="12" Width="36" Height="32" PointerPressed="Tab_PointerPressed" PointerEntered="Tab_PointerEntered" PointerExited="Tab_PointerExited" Tag="Pomodoro" Visibility="Collapsed">
                        <Border.RenderTransform><ScaleTransform ScaleX="1" ScaleY="1" CenterX="18" CenterY="16"/></Border.RenderTransform>
                        <FontIcon Glyph="&#xE916;" FontSize="14" Foreground="#8C8C8C" HorizontalAlignment="Center" VerticalAlignment="Center"/>
                    </Border>
                </StackPanel>
                <!-- Settings Gear Icon -->
                <FontIcon x:Name="SettingsIcon" Glyph="&#xE713;" FontSize="18" Foreground="#555555" HorizontalAlignment="Right" VerticalAlignment="Center" Margin="0,0,8,0" Opacity="0"/>
            </Grid>

            <!-- CONTENT PANELS (Opacity 0 by default) -->
            <Grid x:Name="ContentArea" Grid.Row="1" Margin="0,12,0,0" Opacity="0" Visibility="Collapsed">
                
                <!-- 1. MEDIA PANEL -->
                <StackPanel x:Name="MediaPanel" Visibility="Collapsed">
                    <Grid>
                        <Grid.ColumnDefinitions>
                            <ColumnDefinition Width="Auto"/>
                            <ColumnDefinition Width="*"/>
                            <ColumnDefinition Width="Auto"/>
                        </Grid.ColumnDefinitions>
                        <Border Width="72" Height="72" CornerRadius="8" Background="#1A1A1A" Grid.Column="0" BorderBrush="#33FFFFFF" BorderThickness="1">
                            <FontIcon Glyph="&#xE189;" FontSize="32" Foreground="#1DB954" HorizontalAlignment="Center" VerticalAlignment="Center"/>
                        </Border>
                        <StackPanel Grid.Column="1" Margin="16,0,0,0" VerticalAlignment="Center">
                            <TextBlock Text="Feather" Foreground="White" FontSize="16" FontWeight="SemiBold"/>
                            <TextBlock Text="Sabrina Carpenter" Foreground="#8C8C8C" FontSize="13" Margin="0,2,0,0"/>
                            <ProgressBar Value="45" Maximum="100" Height="3" Margin="0,12,0,0" Foreground="White" Background="#33FFFFFF"/>
                        </StackPanel>
                        <StackPanel Grid.Column="2" Orientation="Horizontal" Spacing="16" VerticalAlignment="Center">
                            <FontIcon Glyph="&#xE892;" FontSize="16" Foreground="White"/>
                            <FontIcon Glyph="&#xE768;" FontSize="22" Foreground="White"/>
                            <FontIcon Glyph="&#xE893;" FontSize="16" Foreground="White"/>
                        </StackPanel>
                    </Grid>
                </StackPanel>

                <!-- 2. CALENDAR PANEL -->
                <StackPanel x:Name="CalendarPanel" Visibility="Visible">
                    <Grid Margin="0,0,0,12">
                        <StackPanel Orientation="Horizontal" HorizontalAlignment="Left" Spacing="6" VerticalAlignment="Center">
                            <FontIcon Glyph="&#xE76B;" FontSize="12" Foreground="#8C8C8C"/>
                            <TextBlock Text="Today" Foreground="#8C8C8C" FontSize="13" FontWeight="SemiBold"/>
                            <FontIcon Glyph="&#xE76C;" FontSize="12" Foreground="#8C8C8C"/>
                        </StackPanel>
                        <TextBlock x:Name="CalendarMonthText" Text="November 2024" Foreground="White" FontSize="14" FontWeight="SemiBold" HorizontalAlignment="Center" VerticalAlignment="Center"/>
                    </Grid>
                    <Grid x:Name="CalendarDaysGrid">
                        <Grid.ColumnDefinitions>
                            <ColumnDefinition Width="*"/>
                            <ColumnDefinition Width="*"/>
                            <ColumnDefinition Width="*"/>
                            <ColumnDefinition Width="*"/>
                            <ColumnDefinition Width="*"/>
                            <ColumnDefinition Width="*"/>
                            <ColumnDefinition Width="*"/>
                        </Grid.ColumnDefinitions>
                        <TextBlock Grid.Column="0" Text="M" Foreground="#555555" HorizontalAlignment="Center" FontSize="12"/>
                        <TextBlock Grid.Column="1" Text="T" Foreground="#555555" HorizontalAlignment="Center" FontSize="12"/>
                        <TextBlock Grid.Column="2" Text="W" Foreground="#555555" HorizontalAlignment="Center" FontSize="12"/>
                        <TextBlock Grid.Column="3" Text="T" Foreground="#555555" HorizontalAlignment="Center" FontSize="12"/>
                        <TextBlock Grid.Column="4" Text="F" Foreground="#555555" HorizontalAlignment="Center" FontSize="12"/>
                        <TextBlock Grid.Column="5" Text="S" Foreground="#555555" HorizontalAlignment="Center" FontSize="12"/>
                        <TextBlock Grid.Column="6" Text="S" Foreground="#555555" HorizontalAlignment="Center" FontSize="12"/>
                    </Grid>
                    <!-- Date numbers generated in C# -->
                    <Grid x:Name="CalendarDatesGrid" Margin="0,8,0,0">
                    </Grid>
                </StackPanel>

                <!-- 3. TASKS PANEL -->
                <StackPanel x:Name="TasksPanel" Visibility="Collapsed">
                    <Border Background="#111111" CornerRadius="12" Padding="12,8" Margin="0,0,0,12" BorderBrush="#22FFFFFF" BorderThickness="1">
                        <TextBlock Text="Add a new task..." Foreground="#555555" FontSize="13"/>
                    </Border>
                </StackPanel>

                <!-- 4. CLIPBOARD PANEL -->
                <StackPanel x:Name="ClipboardPanel" Visibility="Collapsed">
                    <Border Background="#111111" CornerRadius="12" Padding="12,8" Margin="0,0,0,12" BorderBrush="#22FFFFFF" BorderThickness="1">
                        <TextBlock Text="Search clipboard history..." Foreground="#555555" FontSize="13"/>
                    </Border>
                </StackPanel>

                <!-- 5. POMODORO PANEL -->
                <StackPanel x:Name="PomodoroPanel" Visibility="Collapsed" Margin="0,8,0,0">
                    <TextBlock x:Name="TimerText" Text="25:00" Foreground="White" FontSize="44" FontWeight="Black" HorizontalAlignment="Center"/>
                    <TextBlock x:Name="TimerStatus" Text="FOCUS" Foreground="#F5A623" FontSize="11" FontWeight="Bold" HorizontalAlignment="Center" Margin="0,4,0,0"/>
                    <Button Content="Start / Pause" Click="Pomodoro_Toggle" HorizontalAlignment="Center" Margin="0,12,0,0" Background="#26FFFFFF" Foreground="White" BorderThickness="0" CornerRadius="8"/>
                </StackPanel>

                <!-- 6. SHELF PANEL -->
                <StackPanel x:Name="ShelfPanel" Visibility="Collapsed" Margin="0,12,0,0">
                    <TextBlock Text="Drag and drop files here" Foreground="#8C8C8C" FontSize="12" HorizontalAlignment="Center" Margin="0,0,0,12"/>
                    <Grid>
                        <Grid.ColumnDefinitions>
                            <ColumnDefinition Width="*"/>
                            <ColumnDefinition Width="*"/>
                            <ColumnDefinition Width="*"/>
                            <ColumnDefinition Width="*"/>
                        </Grid.ColumnDefinitions>
                        <Grid.RowDefinitions>
                            <RowDefinition Height="80"/>
                            <RowDefinition Height="80"/>
                        </Grid.RowDefinitions>
                        
                        <Border AllowDrop="True" DragOver="Shelf_DragOver" Drop="Shelf_Drop" Grid.Row="0" Grid.Column="0" Background="#111111" CornerRadius="12" Margin="4" BorderThickness="1" BorderBrush="#33FFFFFF"/>
                        <Border AllowDrop="True" DragOver="Shelf_DragOver" Drop="Shelf_Drop" Grid.Row="0" Grid.Column="1" Background="#111111" CornerRadius="12" Margin="4" BorderThickness="1" BorderBrush="#33FFFFFF"/>
                        <Border AllowDrop="True" DragOver="Shelf_DragOver" Drop="Shelf_Drop" Grid.Row="0" Grid.Column="2" Background="#111111" CornerRadius="12" Margin="4" BorderThickness="1" BorderBrush="#33FFFFFF"/>
                        <Border AllowDrop="True" DragOver="Shelf_DragOver" Drop="Shelf_Drop" Grid.Row="0" Grid.Column="3" Background="#111111" CornerRadius="12" Margin="4" BorderThickness="1" BorderBrush="#33FFFFFF"/>
                    </Grid>
                </StackPanel>

            </Grid>
        </Grid>
    </Grid>
</Window>
"""

cs = """using System;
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
        
        private Random _rnd = new Random();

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
                
                _pomodoroTimer = new DispatcherTimer();
                _pomodoroTimer.Interval = TimeSpan.FromSeconds(1);
                _pomodoroTimer.Tick += PomodoroTimer_Tick;

                _animTimer = new DispatcherTimer();
                _animTimer.Interval = TimeSpan.FromMilliseconds(16);
                _animTimer.Tick += AnimTimer_Tick;

                SetupCalendar();
                
                // Start Audio Waveform Animation
                StartAudioWaveform();
            }
            catch (Exception ex)
            {
                App.WriteCrashLog("MainWindow constructor failed", ex);
                throw;
            }
        }
        
        private void StartAudioWaveform()
        {
            AnimateWaveBar(Wave1);
            AnimateWaveBar(Wave2);
            AnimateWaveBar(Wave3);
            AnimateWaveBar(Wave4);
            AnimateWaveBar(Wave5);
        }

        private void AnimateWaveBar(ScaleTransform wave)
        {
            Storyboard sb = new Storyboard();
            DoubleAnimation anim = new DoubleAnimation();
            anim.To = _rnd.NextDouble() * 0.8 + 0.2; // Random scale between 0.2 and 1.0
            anim.Duration = new Duration(TimeSpan.FromMilliseconds(_rnd.Next(150, 300))); // Random fluid speed
            anim.EasingFunction = new SineEase() { EasingMode = EasingMode.EaseInOut };
            
            Storyboard.SetTarget(anim, wave);
            Storyboard.SetTargetProperty(anim, "ScaleY");
            sb.Children.Add(anim);
            
            // Loop by firing another animation when this one completes
            sb.Completed += (s, e) => AnimateWaveBar(wave);
            sb.Begin();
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

                this.SystemBackdrop = null; 
                this.ExtendsContentIntoTitleBar = true;

                int exStyle = GetWindowLong(_hwnd, GWL_EXSTYLE);
                SetWindowLong(_hwnd, GWL_EXSTYLE, exStyle | WS_EX_TOOLWINDOW);

                var displayArea = DisplayArea.GetFromWindowId(windowId, DisplayAreaFallback.Primary);
                if (displayArea != null)
                {
                    _screenWidth = displayArea.WorkArea.Width;
                }
                
                ApplyWindowBounds();
                _animTimer.Start();
            }
            catch (Exception ex)
            {
                App.WriteCrashLog("MainWindow.ConfigureWindowLayout failed", ex);
            }
        }

        private void AnimTimer_Tick(object sender, object e)
        {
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
            int r = (int)_currentRadius * 2;
            int x = (_screenWidth - w) / 2;
            int y = 12;

            _appWindow.MoveAndResize(new Windows.Graphics.RectInt32(x, y, w, h));
            
            IntPtr hRgn = CreateRoundRectRgn(0, 0, w, h, r, r);
            SetWindowRgn(_hwnd, hRgn, true);
            DeleteObject(hRgn);
        }

        private void Island_PointerEntered(object sender, PointerRoutedEventArgs e)
        {
            _targetWidth = 640; 
            _targetHeight = 320;
            _targetRadius = 24;

            CollapsedContent.Visibility = Visibility.Collapsed;
            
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
            _targetWidth = 160;
            _targetHeight = 44;
            _targetRadius = 22;

            CollapsedContent.Visibility = Visibility.Visible;
            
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

        private void Tab_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (sender is Border border && border.Tag is string tag)
            {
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
                
                foreach (UIElement child in NavStack.Children)
                {
                    if (child is Border b && b != border) b.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                }
                border.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(38, 255, 255, 255));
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
                    border.Child = new FontIcon() { Glyph = "\uE8E5", FontSize = 24, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White) };
                }
            }
        }
        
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
"""

with open("IslandOS.UI/MainWindow.xaml", "w") as f:
    f.write(xaml)

with open("IslandOS.UI/MainWindow.xaml.cs", "w") as f:
    f.write(cs)
