using System;
using System.IO;
using System.Collections.Generic;
using System.Text.Json;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using WinRT.Interop;
using Windows.ApplicationModel.DataTransfer;
using Windows.Media.Control;
using Windows.System;
using System.Diagnostics;
using System.Threading.Tasks;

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
        private IntPtr _hwnd;
        
        // Shelf Data
        private string[] _shelfItems = new string[4];
        private string _shelfDataPath;

        // Media Data
        private GlobalSystemMediaTransportControlsSessionManager _smtcManager;
        private GlobalSystemMediaTransportControlsSession _currentSession;
        
        // Tasks & Clipboard
        private System.Collections.ObjectModel.ObservableCollection<TaskItem> _tasksList = new System.Collections.ObjectModel.ObservableCollection<TaskItem>();
        private System.Collections.ObjectModel.ObservableCollection<ClipboardItem> _clipboardHistory = new System.Collections.ObjectModel.ObservableCollection<ClipboardItem>();
        private System.Collections.ObjectModel.ObservableCollection<CalendarEventItem> _calendarList = new System.Collections.ObjectModel.ObservableCollection<CalendarEventItem>();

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

        [DllImport("comctl32.dll")]
        public static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, uint uIdSubclass, IntPtr dwRefData);

        [DllImport("comctl32.dll")]
        public static extern IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll")]
        public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        public delegate IntPtr SubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, uint uIdSubclass, IntPtr dwRefData);
        private SubclassProc _subclassProc;

        // Settings Data
        private string _settingsDataPath;
        private bool _expandOnClick = false;
        private bool _isExpanded = false;

        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        
        // Command for Tray Icon Click
        public System.Windows.Input.ICommand ShowWindowCommand { get; } = new RelayCommand(ToggleIslandVisibility);
        private static MainWindow _instance;
        private bool _isHidden = false;

        public MainWindow()
        {
            try
            {
                this.InitializeComponent();
                this.Activated += OnWindowActivated;
                RootGrid.Loaded += OnWindowLoaded;
                
                _shelfDataPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "IslandOS", "shelf.json");
                _settingsDataPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "IslandOS", "settings.json");
                
                _pomodoroTimer = new DispatcherTimer();
                _pomodoroTimer.Interval = TimeSpan.FromSeconds(1);
                _pomodoroTimer.Tick += PomodoroTimer_Tick;

                _animTimer = new DispatcherTimer();
                _animTimer.Interval = TimeSpan.FromMilliseconds(16);
                _animTimer.Tick += AnimTimer_Tick;

                StartAudioWaveform();
                LoadShelf();
                LoadSettings();
                LoadCalendarEvents();
                SetupMediaSync();
                SetupClipboardManager();
                SetupBatteryMonitor();
                
                TasksListView.ItemsSource = _tasksList;
                ClipboardListView.ItemsSource = _clipboardHistory;
                CalendarListView.ItemsSource = _calendarList;
            }
            catch (Exception ex)
            {
                App.WriteCrashLog("MainWindow constructor failed", ex);
                throw;
            }
        }
        
        // --- TASKS LOGIC ---
        private string _pendingTaskTime = null;

        private void TaskTimeToggle_Click(object sender, RoutedEventArgs e)
        {
            TaskDefaultInputGrid.Visibility = Visibility.Collapsed;
            TaskTimeSelectionGrid.Visibility = Visibility.Visible;
            TaskTimePicker.Time = DateTime.Now.TimeOfDay;
        }

        private void TaskTimeCancel_Click(object sender, RoutedEventArgs e)
        {
            TaskTimeSelectionGrid.Visibility = Visibility.Collapsed;
            TaskDefaultInputGrid.Visibility = Visibility.Visible;
            _pendingTaskTime = null;
            TaskTimeToggleBtn.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 140, 140, 140));
        }

        private void TaskTimeDone_Click(object sender, RoutedEventArgs e)
        {
            TaskTimeSelectionGrid.Visibility = Visibility.Collapsed;
            TaskDefaultInputGrid.Visibility = Visibility.Visible;
            
            DateTime dt = DateTime.Today.Add(TaskTimePicker.Time);
            _pendingTaskTime = dt.ToString("h:mm tt");
            
            TaskTimeToggleBtn.Foreground = new SolidColorBrush(Microsoft.UI.Colors.White);
        }

        private void UpdateTaskIndicator()
        {
            int pending = _tasksList.Count(t => !t.IsCompleted);
            if (pending > 0)
            {
                CollapsedTaskIndicator.Visibility = Visibility.Visible;
                CollapsedTaskCount.Text = pending.ToString();
            }
            else
            {
                CollapsedTaskIndicator.Visibility = Visibility.Collapsed;
            }
        }

        private void AddTask_Click(object sender, RoutedEventArgs e)
        {
            if (!string.IsNullOrWhiteSpace(TaskInputBox.Text))
            {
                _tasksList.Add(new TaskItem() { 
                    Title = TaskInputBox.Text,
                    TimeText = _pendingTaskTime
                });
                TaskInputBox.Text = "";
                _pendingTaskTime = null;
                TaskTimeToggleBtn.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 140, 140, 140));
                UpdateTaskIndicator();
            }
        }
        private void TaskInputBox_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == Windows.System.VirtualKey.Enter) AddTask_Click(null, null);
        }
        private void DeleteTask_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && b.Tag is string id)
            {
                for (int i = 0; i < _tasksList.Count; i++)
                    if (_tasksList[i].Id == id) { _tasksList.RemoveAt(i); UpdateTaskIndicator(); break; }
            }
        }
        private void Task_Checked(object sender, RoutedEventArgs e) { UpdateTaskIndicator(); }

        // --- CLIPBOARD LOGIC ---
        private void SetupClipboardManager()
        {
            Windows.ApplicationModel.DataTransfer.Clipboard.ContentChanged += async (s, e) =>
            {
                try
                {
                    var dataPackageView = Windows.ApplicationModel.DataTransfer.Clipboard.GetContent();
                    if (dataPackageView.Contains(StandardDataFormats.Text))
                    {
                        string text = await dataPackageView.GetTextAsync();
                        if (!string.IsNullOrWhiteSpace(text))
                        {
                            DispatcherQueue.TryEnqueue(() => {
                                if (!_clipboardHistory.Any(c => c.Text == text))
                                {
                                    _clipboardHistory.Insert(0, new ClipboardItem { Text = text, TimeString = DateTime.Now.ToString("HH:mm") });
                                    if (_clipboardHistory.Count > 15) _clipboardHistory.RemoveAt(15);
                                }
                            });
                        }
                    }
                }
                catch {}
            };
        }
        
        private void ClearClipboard_Click(object sender, RoutedEventArgs e)
        {
            _clipboardHistory.Clear();
            Windows.ApplicationModel.DataTransfer.Clipboard.Clear();
        }
        
        private void ClipboardListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (e.AddedItems.Count > 0 && e.AddedItems[0] is ClipboardItem item)
            {
                var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
                package.SetText(item.Text);
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
                ClipboardListView.SelectedItem = null; // Reset selection
            }
        }
        
        // --- MEDIA SYNC ---
        private async void SetupMediaSync()
        {
            try
            {
                _smtcManager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
                if (_smtcManager != null)
                {
                    _smtcManager.CurrentSessionChanged += SmtcManager_CurrentSessionChanged;
                    var session = _smtcManager.GetCurrentSession();
                    if (session != null)
                    {
                        session.PlaybackInfoChanged += (s, args) => DispatcherQueue.TryEnqueue(() => UpdateMedia(session));
                        session.TimelinePropertiesChanged += (s, args) => DispatcherQueue.TryEnqueue(() => UpdateTimeline(session));
                    }
                    UpdateMedia(session);
                    UpdateTimeline(session);
                }
            }
            catch {}
        }

        private void SmtcManager_CurrentSessionChanged(GlobalSystemMediaTransportControlsSessionManager sender, CurrentSessionChangedEventArgs args)
        {
            var session = sender.GetCurrentSession();
            if (session != null)
            {
                session.PlaybackInfoChanged += (s, e) => DispatcherQueue.TryEnqueue(() => UpdateMedia(session));
                session.TimelinePropertiesChanged += (s, e) => DispatcherQueue.TryEnqueue(() => UpdateTimeline(session));
            }
            DispatcherQueue.TryEnqueue(() => {
                UpdateMedia(session);
                UpdateTimeline(session);
            });
        }

        private async void UpdateMedia(GlobalSystemMediaTransportControlsSession session)
        {
            if (session == null)
            {
                DispatcherQueue.TryEnqueue(() => {
                    CollapsedText.Visibility = Visibility.Visible;
                    CollapsedMedia.Visibility = Visibility.Collapsed;
                });
                return;
            }
            
            _currentSession = session;
            
            try
            {
                var info = await session.TryGetMediaPropertiesAsync();
                var playbackInfo = session.GetPlaybackInfo();
                
                DispatcherQueue.TryEnqueue(() => {
                    if (info != null)
                    {
                        MediaTitleText.Text = string.IsNullOrEmpty(info.Title) ? "Unknown" : info.Title;
                        MediaArtistText.Text = string.IsNullOrEmpty(info.Artist) ? "Unknown" : info.Artist;
                    }

                    if (playbackInfo != null)
                    {
                        bool isPlaying = playbackInfo.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                        if (isPlaying || playbackInfo.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused)
                        {
                            CollapsedText.Visibility = Visibility.Collapsed;
                            CollapsedMedia.Visibility = Visibility.Visible;
                            CollapsedPlayPauseIcon.Glyph = isPlaying ? "\uE769" : "\uE768";
                        }
                        else
                        {
                            CollapsedText.Visibility = Visibility.Visible;
                            CollapsedMedia.Visibility = Visibility.Collapsed;
                        }
                    }
                });
                
                if (info != null && info.Thumbnail != null)
                {
                    var stream = await info.Thumbnail.OpenReadAsync();
                    DispatcherQueue.TryEnqueue(async () => {
                        var bitmap = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage();
                        await bitmap.SetSourceAsync(stream);
                        AlbumArtImage.Source = bitmap;
                    });
                }
            }
            catch {}
        }
        
        private void UpdateTimeline(GlobalSystemMediaTransportControlsSession session)
        {
            if (session == null) return;
            try
            {
                var timeline = session.GetTimelineProperties();
                if (timeline != null)
                {
                    DispatcherQueue.TryEnqueue(() => {
                        MediaProgressSlider.Maximum = timeline.EndTime.TotalSeconds;
                        MediaProgressSlider.Value = timeline.Position.TotalSeconds;
                        
                        MediaPositionText.Text = $"{(int)timeline.Position.TotalMinutes}:{timeline.Position.Seconds:D2}";
                        MediaDurationText.Text = $"{(int)timeline.EndTime.TotalMinutes}:{timeline.EndTime.Seconds:D2}";
                    });
                }
            }
            catch {}
        }
        
        // --- BATTERY LOGIC ---
        private DispatcherTimer _batteryTimer;
        private Windows.System.Power.BatteryStatus _lastBatteryStatus;
        
        private void SetupBatteryMonitor()
        {
            try
            {
                Windows.System.Power.PowerManager.BatteryStatusChanged += (s, e) => DispatcherQueue.TryEnqueue(UpdateBatteryUI);
                Windows.System.Power.PowerManager.RemainingChargePercentChanged += (s, e) => DispatcherQueue.TryEnqueue(UpdateBatteryUI);
                
                _lastBatteryStatus = Windows.System.Power.PowerManager.BatteryStatus;
                
                _batteryTimer = new DispatcherTimer();
                _batteryTimer.Interval = TimeSpan.FromMinutes(2);
                _batteryTimer.Tick += (s, e) => ShowBatteryForAMinute();
                _batteryTimer.Start();
                
                UpdateBatteryUI();
            }
            catch {}
        }
        
        private void UpdateBatteryUI()
        {
            try
            {
                int charge = Windows.System.Power.PowerManager.RemainingChargePercent;
                var status = Windows.System.Power.PowerManager.BatteryStatus;
                
                BatteryText.Text = $"{charge}%";
                
                if (status == Windows.System.Power.BatteryStatus.Charging)
                {
                    BatteryIcon.Glyph = "\uE83E"; // Battery charging icon
                    BatteryIcon.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 29, 185, 84)); // Green
                    BatteryText.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 29, 185, 84));
                    
                    if (_lastBatteryStatus != Windows.System.Power.BatteryStatus.Charging)
                    {
                        ShowBatteryForAMinute();
                    }
                }
                else
                {
                    BatteryIcon.Glyph = "\uE83F"; // Battery normal icon
                    BatteryIcon.Foreground = new SolidColorBrush(Microsoft.UI.Colors.White);
                    BatteryText.Foreground = new SolidColorBrush(Microsoft.UI.Colors.White);
                }
                
                _lastBatteryStatus = status;
            }
            catch {}
        }
        
        private void ShowBatteryForAMinute()
        {
            if (_isExpanded) return;
            
            CollapsedText.Visibility = Visibility.Collapsed;
            CollapsedMedia.Visibility = Visibility.Collapsed;
            CollapsedBattery.Visibility = Visibility.Visible;
            
            Storyboard sb = new Storyboard();
            DoubleAnimation slideIn = new DoubleAnimation() { To = 0, Duration = new Duration(TimeSpan.FromMilliseconds(300)), EasingFunction = new CircleEase() { EasingMode = EasingMode.EaseOut } };
            DoubleAnimation fadeIn = new DoubleAnimation() { To = 1, Duration = new Duration(TimeSpan.FromMilliseconds(300)) };
            
            Storyboard.SetTarget(slideIn, BatteryTransform);
            Storyboard.SetTargetProperty(slideIn, "X");
            Storyboard.SetTarget(fadeIn, CollapsedBattery);
            Storyboard.SetTargetProperty(fadeIn, "Opacity");
            
            sb.Children.Add(slideIn);
            sb.Children.Add(fadeIn);
            sb.Begin();
            
            // Hide after 1 minute (60,000 ms)
            Task.Delay(60000).ContinueWith(_ => DispatcherQueue.TryEnqueue(() => {
                if (CollapsedBattery.Visibility == Visibility.Visible)
                {
                    Storyboard sbOut = new Storyboard();
                    DoubleAnimation slideOut = new DoubleAnimation() { To = -20, Duration = new Duration(TimeSpan.FromMilliseconds(300)), EasingFunction = new CircleEase() { EasingMode = EasingMode.EaseIn } };
                    DoubleAnimation fadeOut = new DoubleAnimation() { To = 0, Duration = new Duration(TimeSpan.FromMilliseconds(300)) };
                    
                    Storyboard.SetTarget(slideOut, BatteryTransform);
                    Storyboard.SetTargetProperty(slideOut, "X");
                    Storyboard.SetTarget(fadeOut, CollapsedBattery);
                    Storyboard.SetTargetProperty(fadeOut, "Opacity");
                    
                    sbOut.Completed += (s, e) => {
                        CollapsedBattery.Visibility = Visibility.Collapsed;
                        BatteryTransform.X = 20; // reset
                        UpdateMedia(_currentSession); // restore text or media
                    };
                    
                    sbOut.Children.Add(slideOut);
                    sbOut.Children.Add(fadeOut);
                    sbOut.Begin();
                }
            }));
        }

        private async void MediaPlayPause_Click(object sender, RoutedEventArgs e)
        {
            if (_currentSession != null) await _currentSession.TryTogglePlayPauseAsync();
        }
        private async void MediaPrev_Click(object sender, RoutedEventArgs e)
        {
            if (_currentSession != null) await _currentSession.TrySkipPreviousAsync();
        }
        private async void MediaNext_Click(object sender, RoutedEventArgs e)
        {
            if (_currentSession != null) await _currentSession.TrySkipNextAsync();
        }

        // --- AUDIO WAVEFORM ---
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
            anim.To = _rnd.NextDouble() * 0.8 + 0.2; 
            anim.Duration = new Duration(TimeSpan.FromMilliseconds(_rnd.Next(150, 300))); 
            anim.EasingFunction = new SineEase() { EasingMode = EasingMode.EaseInOut };
            
            Storyboard.SetTarget(anim, wave);
            Storyboard.SetTargetProperty(anim, "ScaleY");
            sb.Children.Add(anim);
            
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
                const int WS_EX_APPWINDOW = 0x00040000;
                SetWindowLong(_hwnd, GWL_EXSTYLE, (exStyle | WS_EX_TOOLWINDOW) & ~WS_EX_APPWINDOW);

                var displayArea = DisplayArea.GetFromWindowId(windowId, DisplayAreaFallback.Primary);
                if (displayArea != null)
                {
                    _screenWidth = displayArea.WorkArea.Width;
                }
                
                ApplyWindowBounds();
                
                // Set up global hotkey (Win + Shift + I) -> MOD_WIN (0x0008) | MOD_SHIFT (0x0004) = 0x000C, 'I' is 0x49
                RegisterHotKey(_hwnd, 1, 0x000C, 0x49);
                _subclassProc = new SubclassProc(WindowProc);
                SetWindowSubclass(_hwnd, _subclassProc, 1, IntPtr.Zero);
                
                _animTimer.Start();
                _instance = this;
            }
            catch (Exception ex)
            {
                App.WriteCrashLog("MainWindow.ConfigureWindowLayout failed", ex);
            }
        }
        
        private IntPtr WindowProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, uint uIdSubclass, IntPtr dwRefData)
        {
            if (uMsg == 0x0312) // WM_HOTKEY
            {
                ToggleIslandVisibility(null);
            }
            return DefSubclassProc(hWnd, uMsg, wParam, lParam);
        }

        private static void ToggleIslandVisibility(object parameter)
        {
            if (_instance == null) return;
            if (_instance._isHidden)
            {
                _instance._isHidden = false;
                _instance._appWindow.Show();
            }
            else
            {
                if (!_instance._isExpanded) _instance.ExpandIsland();
                else _instance.CollapseIsland();
            }
        }
        
        private void ShowIsland_Click(object sender, RoutedEventArgs e)
        {
            _isHidden = false;
            _appWindow.Show();
        }

        private void ExitApp_Click(object sender, RoutedEventArgs e)
        {
            UnregisterHotKey(_hwnd, 1);
            Application.Current.Exit();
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

        private void ExpandIsland()
        {
            if (_isExpanded) return;
            _isExpanded = true;
            if (MediaPanel.Visibility == Visibility.Visible) { _targetWidth = 460; _targetHeight = 160; }
            else if (CalendarPanel.Visibility == Visibility.Visible) { _targetWidth = 640; _targetHeight = 360; }
            else if (TasksPanel.Visibility == Visibility.Visible) { _targetWidth = 460; _targetHeight = 340; }
            else if (ClipboardPanel.Visibility == Visibility.Visible) { _targetWidth = 460; _targetHeight = 340; }
            else if (PomodoroPanel.Visibility == Visibility.Visible) { _targetWidth = 460; _targetHeight = 240; }
            else if (ShelfPanel.Visibility == Visibility.Visible) { _targetWidth = 640; _targetHeight = 340; }
            else { _targetWidth = 640; _targetHeight = 360; }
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

        private void CollapseIsland()
        {
            if (!_isExpanded) return;
            _isExpanded = false;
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
            
            // Hide settings if open and restore last tab (actually, just let the user see the same state they left it in)
            // Or if we hide settings, we should restore a tab. For now, let's just let Settings stay open if they left it open.
            // This prevents overlapping panels and resets.
        }

        private void Island_PointerEntered(object sender, PointerRoutedEventArgs e)
        {
            if (!_expandOnClick) ExpandIsland();
        }
        
        private void Island_DragEnter(object sender, DragEventArgs e)
        {
            ExpandIsland();
        }

        private void Island_PointerExited(object sender, PointerRoutedEventArgs e)
        {
            if (!_expandOnClick) CollapseIsland();
        }
        
        private void CollapsedContent_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (_expandOnClick && !_isExpanded) ExpandIsland();
        }
        
        private void CloseButton_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (_expandOnClick && _isExpanded) CollapseIsland();
        }
        
        private void SettingsIcon_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            MediaPanel.Visibility = Visibility.Collapsed;
            CalendarPanel.Visibility = Visibility.Collapsed;
            TasksPanel.Visibility = Visibility.Collapsed;
            ClipboardPanel.Visibility = Visibility.Collapsed;
            PomodoroPanel.Visibility = Visibility.Collapsed;
            ShelfPanel.Visibility = Visibility.Collapsed;
            
            SettingsPanel.Visibility = Visibility.Visible;
            
            foreach (UIElement child in NavStack.Children)
            {
                if (child is Border b)
                {
                    b.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                    if (b.Child is StackPanel sp && sp.Children.Count > 1)
                    {
                        if (sp.Children[0] is FontIcon icon) icon.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 140, 140, 140)); // #8C8C8C
                        if (sp.Children[1] is TextBlock tb) tb.Visibility = Visibility.Collapsed;
                    }
                }
            }
            ActiveIndicator.Opacity = 0;
        }
        
        private void ExpandOnClickToggle_Toggled(object sender, RoutedEventArgs e)
        {
            _expandOnClick = ExpandOnClickToggle.IsOn;
            SaveSettings();
        }
        
        private void LoadSettings()
        {
            try
            {
                if (File.Exists(_settingsDataPath))
                {
                    var data = JsonSerializer.Deserialize<Dictionary<string, bool>>(File.ReadAllText(_settingsDataPath));
                    if (data != null && data.ContainsKey("ExpandOnClick"))
                    {
                        _expandOnClick = data["ExpandOnClick"];
                        ExpandOnClickToggle.IsOn = _expandOnClick;
                    }
                }
            } catch {}
        }
        
        private void SaveSettings()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_settingsDataPath));
                var data = new Dictionary<string, bool> { { "ExpandOnClick", _expandOnClick } };
                File.WriteAllText(_settingsDataPath, JsonSerializer.Serialize(data));
            } catch {}
        }

        private void Tab_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (sender is Border border && border.Tag is string tag)
            {
                var transform = border.TransformToVisual(NavStack);
                var point = transform.TransformPoint(new Windows.Foundation.Point(0, 0));
                
                MediaPanel.Visibility = Visibility.Collapsed;
                CalendarPanel.Visibility = Visibility.Collapsed;
                TasksPanel.Visibility = Visibility.Collapsed;
                ClipboardPanel.Visibility = Visibility.Collapsed;
                PomodoroPanel.Visibility = Visibility.Collapsed;
                ShelfPanel.Visibility = Visibility.Collapsed;
                SettingsPanel.Visibility = Visibility.Collapsed;

                switch (tag)
                {
                    case "Media": MediaPanel.Visibility = Visibility.Visible; _targetWidth = 460; _targetHeight = 160; break;
                    case "Calendar": CalendarPanel.Visibility = Visibility.Visible; _targetWidth = 640; _targetHeight = 360; break;
                    case "Tasks": TasksPanel.Visibility = Visibility.Visible; _targetWidth = 460; _targetHeight = 340; break;
                    case "Clipboard": ClipboardPanel.Visibility = Visibility.Visible; _targetWidth = 460; _targetHeight = 340; break;
                    case "Pomodoro": PomodoroPanel.Visibility = Visibility.Visible; _targetWidth = 460; _targetHeight = 240; break;
                    case "Shelf": ShelfPanel.Visibility = Visibility.Visible; _targetWidth = 640; _targetHeight = 340; break;
                }
                
                foreach (UIElement child in NavStack.Children)
                {
                    if (child is Border b)
                    {
                        b.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                        if (b.Child is StackPanel sp && sp.Children.Count > 1)
                        {
                            if (sp.Children[0] is FontIcon icon) icon.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 140, 140, 140)); // #8C8C8C
                            if (sp.Children[1] is TextBlock tb) tb.Visibility = Visibility.Collapsed;
                        }
                    }
                }
                
                border.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(25, 255, 255, 255)); // Lighter dark pill
                if (border.Child is StackPanel activeSp && activeSp.Children.Count > 1)
                {
                    if (activeSp.Children[0] is FontIcon icon)
                    {
                        if (tag == "Media") icon.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 29, 185, 84)); // Spotify green
                        else icon.Foreground = new SolidColorBrush(Microsoft.UI.Colors.White);
                    }
                    if (activeSp.Children[1] is TextBlock activeTb) activeTb.Visibility = Visibility.Visible;
                }
                
                // Animate indicator under the new center of the expanded tab
                ActiveIndicator.Opacity = 1;
                border.UpdateLayout();
                var newTransform = border.TransformToVisual(NavStack);
                var newPoint = newTransform.TransformPoint(new Windows.Foundation.Point(0, 0));
                
                Storyboard sb = new Storyboard();
                DoubleAnimation moveAnim = new DoubleAnimation();
                moveAnim.To = newPoint.X + (border.ActualWidth / 2) - 2; 
                moveAnim.Duration = new Duration(TimeSpan.FromMilliseconds(300));
                moveAnim.EasingFunction = new CircleEase() { EasingMode = EasingMode.EaseOut };
                
                Storyboard.SetTarget(moveAnim, IndicatorTransform);
                Storyboard.SetTargetProperty(moveAnim, "X");
                sb.Children.Add(moveAnim);
                sb.Begin();
            }
        }

        private void Tab_PointerEntered(object sender, PointerRoutedEventArgs e)
        {
            if (sender is Border border && border.RenderTransform is ScaleTransform scale)
                AnimateScale(scale, 1.15);
        }

        private void Tab_PointerExited(object sender, PointerRoutedEventArgs e)
        {
            if (sender is Border border && border.RenderTransform is ScaleTransform scale)
                AnimateScale(scale, 1.0);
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
        private void StartTimer_Click(object sender, RoutedEventArgs e)
        {
            if (_isTimerRunning)
            {
                _pomodoroTimer.Stop();
                _isTimerRunning = false;
            }
            else
            {
                if (_timeRemaining <= 0)
                {
                    _timeRemaining = 25 * 60;
                    TimerStatus.Text = "FOCUS";
                    TimerStatus.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 245, 166, 35)); // #F5A623
                }
                _pomodoroTimer.Start();
                _isTimerRunning = true;
            }
        }
        
        private void ResetTimer_Click(object sender, RoutedEventArgs e)
        {
            _pomodoroTimer.Stop();
            _isTimerRunning = false;
            _timeRemaining = 25 * 60;
            TimerText.Text = "25:00";
            TimerStatus.Text = "FOCUS";
            TimerStatus.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 245, 166, 35)); // #F5A623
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
                TimerStatus.Text = "BREAK";
                TimerStatus.Foreground = new SolidColorBrush(Microsoft.UI.Colors.Green);
                
                // JIGGLE NOTIFICATION
                Storyboard sb = new Storyboard();
                DoubleAnimation jiggle = new DoubleAnimation() { To = 15, Duration = new Duration(TimeSpan.FromMilliseconds(60)), AutoReverse = true, RepeatBehavior = new RepeatBehavior(6) };
                Storyboard.SetTarget(jiggle, RootTransform);
                Storyboard.SetTargetProperty(jiggle, "X");
                sb.Children.Add(jiggle);
                sb.Begin();
            }
        }

        // --- SHELF DRAG & DROP & PERSISTENCE ---
        private void LoadShelf()
        {
            try
            {
                if (File.Exists(_shelfDataPath))
                {
                    var data = JsonSerializer.Deserialize<string[]>(File.ReadAllText(_shelfDataPath));
                    if (data != null && data.Length == 4)
                    {
                        _shelfItems = data;
                        UpdateShelfUI(0, ShelfSlot0);
                        UpdateShelfUI(1, ShelfSlot1);
                        UpdateShelfUI(2, ShelfSlot2);
                        UpdateShelfUI(3, ShelfSlot3);
                    }
                }
            } catch {}
        }
        
        private void SaveShelf()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_shelfDataPath));
                File.WriteAllText(_shelfDataPath, JsonSerializer.Serialize(_shelfItems));
            } catch {}
        }
        
        private void UpdateShelfUI(int index, Border slot)
        {
            if (!string.IsNullOrEmpty(_shelfItems[index]))
            {
                var ext = Path.GetExtension(_shelfItems[index]).ToLower();
                slot.Background = new SolidColorBrush(Microsoft.UI.Colors.DeepSkyBlue);
                slot.Child = new StackPanel() {
                    VerticalAlignment = VerticalAlignment.Center,
                    Children = {
                        new FontIcon() { Glyph = "", FontSize = 24, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White) },
                        new TextBlock() { Text = ext, FontSize = 10, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0,4,0,0) }
                    }
                };
            }
        }

        private void Shelf_DragOver(object sender, DragEventArgs e)
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
        }

        private async void Shelf_Drop(object sender, DragEventArgs e)
        {
            if (e.DataView.Contains(StandardDataFormats.StorageItems))
            {
                var items = await e.DataView.GetStorageItemsAsync();
                if (items.Count > 0 && sender is Border border && border.Tag is string tagStr && int.TryParse(tagStr, out int index))
                {
                    _shelfItems[index] = items[0].Path;
                    UpdateShelfUI(index, border);
                    SaveShelf();
                }
            }
        }
        
        private async void ShelfSlot_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (sender is Border border && border.Tag is string tagStr && int.TryParse(tagStr, out int index))
            {
                if (!string.IsNullOrEmpty(_shelfItems[index]) && File.Exists(_shelfItems[index]))
                {
                    try {
                        var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(_shelfItems[index]);
                        await Launcher.LaunchFileAsync(file);
                    } catch {}
                }
            }
        }

        private async void LoadCalendarEvents()
        {
            try
            {
                var store = await Windows.ApplicationModel.Appointments.AppointmentManager.RequestStoreAsync(Windows.ApplicationModel.Appointments.AppointmentStoreAccessType.AllCalendarsReadOnly);
                var appts = await store.FindAppointmentsAsync(DateTime.Now.Date, TimeSpan.FromDays(1));
                
                DispatcherQueue.TryEnqueue(() => {
                    CalendarDateText.Text = DateTime.Now.ToString("dddd, d MMMM").ToUpper();
                    _calendarList.Clear();
                    foreach (var a in appts)
                    {
                        string tag = "";
                        if (a.Location.Contains("zoom", StringComparison.OrdinalIgnoreCase) || (a.Details != null && a.Details.Contains("zoom", StringComparison.OrdinalIgnoreCase))) tag = "Zoom";
                        else if (a.Location.Contains("meet", StringComparison.OrdinalIgnoreCase) || (a.Details != null && a.Details.Contains("meet", StringComparison.OrdinalIgnoreCase))) tag = "Meet";
                        else if (a.Location.Contains("teams", StringComparison.OrdinalIgnoreCase) || (a.Details != null && a.Details.Contains("teams", StringComparison.OrdinalIgnoreCase))) tag = "Teams";
                        
                        _calendarList.Add(new CalendarEventItem {
                            Title = a.Subject,
                            TimeText = a.AllDay ? "All day" : a.StartTime.ToString("HH:mm"),
                            ColorBrush = new SolidColorBrush(Microsoft.UI.Colors.Blue),
                            TagText = tag
                        });
                    }
                    if (_calendarList.Count == 0)
                    {
                        _calendarList.Add(new CalendarEventItem { Title = "No events for today", TimeText = "", ColorBrush = new SolidColorBrush(Microsoft.UI.Colors.Gray) });
                    }
                });
            }
            catch
            {
                // Fallback for unpackaged apps without capability
                DispatcherQueue.TryEnqueue(() => {
                    _calendarList.Clear();
                    _calendarList.Add(new CalendarEventItem { Title = "IslandOS Requires Calendar Permission", TimeText = "", ColorBrush = new SolidColorBrush(Microsoft.UI.Colors.Red) });
                    _calendarList.Add(new CalendarEventItem { Title = "Please package the app to read Windows Appointments", TimeText = "", ColorBrush = new SolidColorBrush(Microsoft.UI.Colors.Gray) });
                });
            }
        }
        
        private DateTime _currentGridMonth = DateTime.Now;

        private void CalendarViewToggle_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && b.Tag is string tag)
            {
                if (tag == "List")
                {
                    CalendarListView.Visibility = Visibility.Visible;
                    CalendarGridView.Visibility = Visibility.Collapsed;
                    CalendarListViewBtn.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(51, 255, 255, 255));
                    CalendarGridViewBtn.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                    ((FontIcon)CalendarListViewBtn.Content).Foreground = new SolidColorBrush(Microsoft.UI.Colors.White);
                    ((FontIcon)CalendarGridViewBtn.Content).Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 140, 140, 140));
                }
                else
                {
                    CalendarListView.Visibility = Visibility.Collapsed;
                    CalendarGridView.Visibility = Visibility.Visible;
                    CalendarGridViewBtn.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(51, 255, 255, 255));
                    CalendarListViewBtn.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                    ((FontIcon)CalendarGridViewBtn.Content).Foreground = new SolidColorBrush(Microsoft.UI.Colors.White);
                    ((FontIcon)CalendarListViewBtn.Content).Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 140, 140, 140));
                    
                    GenerateCalendarGrids();
                }
            }
        }

        private void CalendarPrevMonth_Click(object sender, RoutedEventArgs e)
        {
            _currentGridMonth = _currentGridMonth.AddMonths(-1);
            GenerateCalendarGrids();
        }

        private void CalendarNextMonth_Click(object sender, RoutedEventArgs e)
        {
            _currentGridMonth = _currentGridMonth.AddMonths(1);
            GenerateCalendarGrids();
        }

        private void CalendarToday_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            _currentGridMonth = DateTime.Now;
            GenerateCalendarGrids();
        }

        private async void GenerateCalendarGrids()
        {
            LeftMonthGrid.Children.Clear();
            RightMonthGrid.Children.Clear();
            LeftMonthGrid.RowDefinitions.Clear();
            LeftMonthGrid.ColumnDefinitions.Clear();
            RightMonthGrid.RowDefinitions.Clear();
            RightMonthGrid.ColumnDefinitions.Clear();

            DateTime leftMonth = _currentGridMonth;
            DateTime rightMonth = _currentGridMonth.AddMonths(1);

            LeftMonthText.Text = leftMonth.ToString("MMMM");
            RightMonthText.Text = rightMonth.ToString("MMMM");
            
            // Build real events hashset to check if a day has events
            HashSet<DateTime> daysWithEvents = new HashSet<DateTime>();
            try
            {
                var store = await Windows.ApplicationModel.Appointments.AppointmentManager.RequestStoreAsync(Windows.ApplicationModel.Appointments.AppointmentStoreAccessType.AllCalendarsReadOnly);
                var appts = await store.FindAppointmentsAsync(new DateTime(leftMonth.Year, leftMonth.Month, 1).AddDays(-7), TimeSpan.FromDays(70));
                foreach(var a in appts)
                {
                    daysWithEvents.Add(a.StartTime.Date);
                }
            } catch {}

            PopulateMonthGrid(LeftMonthGrid, leftMonth, daysWithEvents);
            PopulateMonthGrid(RightMonthGrid, rightMonth, daysWithEvents);
        }

        private void PopulateMonthGrid(Grid grid, DateTime month, HashSet<DateTime> events)
        {
            for (int i=0; i<7; i++) grid.ColumnDefinitions.Add(new ColumnDefinition() { Width = new GridLength(1, GridUnitType.Star) });
            for (int i=0; i<7; i++) grid.RowDefinitions.Add(new RowDefinition() { Height = GridLength.Auto });
            
            string[] daysOfWeek = { "Mo", "Tu", "We", "Th", "Fr", "Sa", "Su" };
            for(int i=0; i<7; i++)
            {
                var header = new TextBlock() { Text = daysOfWeek[i], Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 140, 140, 140)), FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, Margin=new Thickness(0,0,0,8) };
                Grid.SetColumn(header, i);
                Grid.SetRow(header, 0);
                grid.Children.Add(header);
            }
            
            DateTime firstDayOfMonth = new DateTime(month.Year, month.Month, 1);
            int startDayOfWeek = (int)firstDayOfMonth.DayOfWeek;
            if (startDayOfWeek == 0) startDayOfWeek = 7; // Sunday = 7
            
            DateTime currentDay = firstDayOfMonth.AddDays(-(startDayOfWeek - 1));
            
            for(int r = 1; r < 7; r++)
            {
                for (int c = 0; c < 7; c++)
                {
                    bool isCurrentMonth = currentDay.Month == month.Month;
                    bool isToday = currentDay.Date == DateTime.Now.Date;
                    bool hasEvent = events.Contains(currentDay.Date);

                    var container = new Border() {
                        CornerRadius = new CornerRadius(8),
                        Width = 24, Height = 28,
                        Background = isToday ? new SolidColorBrush(Microsoft.UI.Colors.White) : new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                        HorizontalAlignment = HorizontalAlignment.Center
                    };

                    var text = new TextBlock() {
                        Text = currentDay.Day.ToString(),
                        FontSize = 13,
                        FontWeight = isToday ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.Normal,
                        Foreground = isToday ? new SolidColorBrush(Microsoft.UI.Colors.Black) : (isCurrentMonth ? new SolidColorBrush(Microsoft.UI.Colors.White) : new SolidColorBrush(Windows.UI.Color.FromArgb(255, 100, 100, 100))),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = hasEvent ? new Thickness(0,0,0,4) : new Thickness(0)
                    };
                    
                    var innerGrid = new Grid();
                    innerGrid.Children.Add(text);

                    if (hasEvent)
                    {
                        var dot = new Microsoft.UI.Xaml.Shapes.Ellipse() {
                            Width = 3, Height = 3,
                            Fill = isToday ? new SolidColorBrush(Microsoft.UI.Colors.Black) : new SolidColorBrush(Microsoft.UI.Colors.White),
                            HorizontalAlignment = HorizontalAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Bottom,
                            Margin = new Thickness(0,0,0,4)
                        };
                        innerGrid.Children.Add(dot);
                    }
                    
                    container.Child = innerGrid;
                    Grid.SetRow(container, r);
                    Grid.SetColumn(container, c);
                    grid.Children.Add(container);
                    
                    currentDay = currentDay.AddDays(1);
                }
            }
        }
        // --- DATA BINDING MODELS ---
    }

    public class TaskItem : System.ComponentModel.INotifyPropertyChanged
    {
        public string Id { get; set; } = Guid.NewGuid().ToString();
        
        private string _title;
        public string Title { get => _title; set { _title = value; Notify("Title"); } }
        
        public string TimeText { get; set; }
        public Microsoft.UI.Xaml.Visibility TimeVisibility => string.IsNullOrEmpty(TimeText) ? Microsoft.UI.Xaml.Visibility.Collapsed : Microsoft.UI.Xaml.Visibility.Visible;

        private bool _isCompleted;
        public bool IsCompleted { 
            get => _isCompleted; 
            set { 
                _isCompleted = value; 
                Notify("IsCompleted"); 
                Notify("StrikethroughVisibility");
                Notify("IncompleteVisibility");
            } 
        }
        
        public Microsoft.UI.Xaml.Visibility StrikethroughVisibility => IsCompleted ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
        public Microsoft.UI.Xaml.Visibility IncompleteVisibility => _isCompleted ? Microsoft.UI.Xaml.Visibility.Collapsed : Microsoft.UI.Xaml.Visibility.Visible;

        public event System.ComponentModel.PropertyChangedEventHandler PropertyChanged;
        private void Notify(string prop) => PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(prop));
    }
    
    public class ClipboardItem
    {
        public string Text { get; set; }
        public string TimeString { get; set; }
    }
    
    public class CalendarEventItem
    {
        public string Title { get; set; }
        public string TimeText { get; set; }
        public Microsoft.UI.Xaml.Media.SolidColorBrush ColorBrush { get; set; }
        public string TagText { get; set; }
        public Microsoft.UI.Xaml.Visibility TagVisibility => string.IsNullOrEmpty(TagText) ? Microsoft.UI.Xaml.Visibility.Collapsed : Microsoft.UI.Xaml.Visibility.Visible;
    }
    
    public class RelayCommand : System.Windows.Input.ICommand
    {
        private Action<object> _execute;
        public RelayCommand(Action<object> execute) => _execute = execute;
        public bool CanExecute(object parameter) => true;
        public event EventHandler CanExecuteChanged { add { } remove { } }
        public void Execute(object parameter) => _execute(parameter);
    }
}
