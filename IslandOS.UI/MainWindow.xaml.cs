using System;
using System.IO;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using WinRT.Interop;
using Windows.ApplicationModel.DataTransfer;
using Windows.Media.Control;
using Windows.Storage;
using Windows.Storage.FileProperties;
using Windows.Storage.Pickers;
using Windows.System;

namespace IslandOS.UI
{
    public sealed partial class MainWindow : Window
    {
        private AppWindow _appWindow;
        private bool _startupConfigurationComplete;
        private IntPtr _hwnd;
        private static MainWindow _instance;

        // Timers
        private DispatcherTimer _pomodoroTimer;
        private DispatcherTimer _animTimer;
        private DispatcherTimer _systemTickTimer;

        // Pomodoro State
        private int _timeRemaining = 25 * 60;
        private bool _isTimerRunning = false;
        private bool _isBreakPhase = false;
        private int _completedPomodoros = 0;

        // Window Geometry & Physics State (Logical DIPs)
        private double _currentWidth = 154;
        private double _currentHeight = 42;
        private double _targetWidth = 154;
        private double _targetHeight = 42;
        private double _currentRadius = 21;
        private double _targetRadius = 21;
        private int _screenWidth = 1920;

        // Physical Window Bounds Cache (for accurate cursor hit testing)
        private int _windowX = 0;
        private int _windowY = 8;
        private int _windowW = 154;
        private int _windowH = 42;

        // Expansion & Anti-Glitch State
        private bool _isExpanded = false;
        private bool _isHidden = false;
        private bool _expandOnClick = false;
        private bool _autoNotificationExpand = true;
        private string _activeTab = "Media";
        private long _lastExpandTick = 0;
        private long _cursorOutsideStartTick = 0;
        private bool _wasMousePressedOutside = false;

        // Notification Banner State
        private bool _isNotificationShowing = false;
        private int _notificationVersion = 0;
        private HashSet<uint> _seenSystemNotificationIds = new HashSet<uint>();
        private bool _systemNotificationsInitialized = false;
        private bool _systemNotificationAccessGranted = false;

        // Battery State
        private bool _isBatteryAlertActive = false;
        private int _batteryAlertVersion = 0;
        private Windows.System.Power.BatteryStatus _lastBatteryStatus;
        private int _lastBatteryPercent = -1;

        // Media State
        private GlobalSystemMediaTransportControlsSessionManager _smtcManager;
        private GlobalSystemMediaTransportControlsSession _currentSession;
        private bool _isMediaActive = false;
        private bool _isMediaPlaying = false;
        private string _lastMediaTrackKey = "";
        private Random _rnd = new Random();

        // Data Persistence Paths
        private string _appDataDir;
        private string _shelfDataPath;
        private string _settingsDataPath;
        private string _tasksDataPath;
        private string _clipboardDataPath;
        private string _calendarDataPath;

        // Collections
        private string[] _shelfItems = new string[4];
        private ObservableCollection<TaskItem> _tasksList = new ObservableCollection<TaskItem>();
        private List<ClipboardItem> _allClipboardItems = new List<ClipboardItem>();
        private ObservableCollection<ClipboardItem> _filteredClipboardHistory = new ObservableCollection<ClipboardItem>();
        private List<PersistedCalendarEvent> _allCalendarEvents = new List<PersistedCalendarEvent>();
        private ObservableCollection<CalendarEventItem> _calendarList = new ObservableCollection<CalendarEventItem>();

        // Calendar State
        private DateTime _selectedCalendarDate = DateTime.Today;
        private DateTime _currentGridMonth = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
        private bool _isCalendarGridView = false;

        // Tasks Pending Time
        private string _pendingTaskTime = null;

        // Win32 Interop
        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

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

        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_APPWINDOW = 0x00040000;

        public System.Windows.Input.ICommand ShowWindowCommand { get; } = new RelayCommand(ToggleIslandVisibility);

        public MainWindow()
        {
            try
            {
                this.InitializeComponent();
                this.Activated += OnWindowActivated;
                RootGrid.Loaded += OnWindowLoaded;

                _appDataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "IslandOS");
                Directory.CreateDirectory(_appDataDir);

                _shelfDataPath = Path.Combine(_appDataDir, "shelf.json");
                _settingsDataPath = Path.Combine(_appDataDir, "settings.json");
                _tasksDataPath = Path.Combine(_appDataDir, "tasks.json");
                _clipboardDataPath = Path.Combine(_appDataDir, "clipboard.json");
                _calendarDataPath = Path.Combine(_appDataDir, "calendar.json");

                TasksListView.ItemsSource = _tasksList;
                ClipboardListView.ItemsSource = _filteredClipboardHistory;
                CalendarListView.ItemsSource = _calendarList;

                _pomodoroTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                _pomodoroTimer.Tick += PomodoroTimer_Tick;

                _animTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
                _animTimer.Tick += AnimTimer_Tick;

                _systemTickTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                _systemTickTimer.Tick += SystemTickTimer_Tick;

                LoadSettings();
                LoadTasks();
                LoadClipboardHistory();
                LoadShelf();
                LoadCalendarData();
                UpdatePomodoroDotsUI();

                SetupMediaSync();
                SetupClipboardManager();
                SetupBatteryMonitor();
                InitializeSystemNotificationListener();

                CollapsedTimeText.Text = DateTime.Now.ToString("HH:mm");
                UpdateCollapsedState();

                StartAudioWaveform();
                _systemTickTimer.Start();
            }
            catch (Exception ex)
            {
                App.WriteCrashLog("MainWindow constructor failed", ex);
                throw;
            }
        }

        // ====================================================================
        // 1. CENTRALIZED COLLAPSED PILL STATE MACHINE (NO OVERLAP / NO BLANK)
        // ====================================================================
        private void UpdateCollapsedState()
        {
            // Keep live clock and task/pomodoro indicators updated
            CollapsedTimeText.Text = DateTime.Now.ToString("HH:mm");

            int pendingTasks = _tasksList.Count(t => !t.IsCompleted);
            CollapsedTaskIndicator.Visibility = pendingTasks > 0 ? Visibility.Visible : Visibility.Collapsed;
            CollapsedTaskCount.Text = pendingTasks.ToString();

            if (_isTimerRunning)
            {
                CollapsedPomodoroIndicator.Visibility = Visibility.Visible;
                int m = _timeRemaining / 60;
                int s = _timeRemaining % 60;
                CollapsedPomodoroText.Text = $"{m:D2}:{s:D2}";
            }
            else
            {
                CollapsedPomodoroIndicator.Visibility = Visibility.Collapsed;
            }

            // Strictly mutually exclusive visibility inside CollapsedContent
            if (_isBatteryAlertActive)
            {
                CollapsedBattery.Visibility = Visibility.Visible;
                CollapsedMedia.Visibility = Visibility.Collapsed;
                CollapsedDefaultState.Visibility = Visibility.Collapsed;
            }
            else if (_isMediaActive)
            {
                CollapsedBattery.Visibility = Visibility.Collapsed;
                CollapsedMedia.Visibility = Visibility.Visible;
                CollapsedDefaultState.Visibility = Visibility.Collapsed;
            }
            else
            {
                CollapsedBattery.Visibility = Visibility.Collapsed;
                CollapsedMedia.Visibility = Visibility.Collapsed;
                CollapsedDefaultState.Visibility = Visibility.Visible;
            }

            if (!_isExpanded && !_isNotificationShowing)
            {
                RecalculateTargetSize();
            }
        }

        // ====================================================================
        // 2. NOTIFICATION BANNER (AUTO-EXPAND -> SHOW -> AUTO-CONTRACT)
        // ====================================================================
        private async void InitializeSystemNotificationListener()
        {
            try
            {
                var listener = Windows.UI.Notifications.Management.UserNotificationListener.Current;
                var status = await listener.RequestAccessAsync();
                if (status == Windows.UI.Notifications.Management.UserNotificationListenerAccessStatus.Allowed)
                {
                    _systemNotificationAccessGranted = true;
                    var existing = await listener.GetNotificationsAsync(Windows.UI.Notifications.NotificationKinds.Toast);
                    foreach (var n in existing)
                    {
                        _seenSystemNotificationIds.Add(n.Id);
                    }
                    _systemNotificationsInitialized = true;
                }
            }
            catch
            {
                // Unpackaged environment without notification listener capability still receives all IslandOS notifications
            }
        }

        private async Task CheckSystemNotificationsAsync()
        {
            if (!_systemNotificationAccessGranted || !_systemNotificationsInitialized || !_autoNotificationExpand)
                return;

            try
            {
                var listener = Windows.UI.Notifications.Management.UserNotificationListener.Current;
                var notifs = await listener.GetNotificationsAsync(Windows.UI.Notifications.NotificationKinds.Toast);
                foreach (var n in notifs)
                {
                    if (_seenSystemNotificationIds.Add(n.Id))
                    {
                        string appName = "NOTIFICATION";
                        try
                        {
                            if (n.AppInfo?.DisplayInfo != null && !string.IsNullOrWhiteSpace(n.AppInfo.DisplayInfo.DisplayName))
                                appName = n.AppInfo.DisplayInfo.DisplayName.ToUpperInvariant();
                        }
                        catch { }

                        string title = "";
                        string body = "";
                        try
                        {
                            var binding = n.Notification?.Visual?.GetBinding(Windows.UI.Notifications.KnownNotificationBindings.ToastGeneric);
                            if (binding != null)
                            {
                                var texts = binding.GetTextElements().ToList();
                                if (texts.Count > 0) title = texts[0].Text ?? "";
                                if (texts.Count > 1) body = texts[1].Text ?? "";
                            }
                        }
                        catch { }

                        if (!string.IsNullOrWhiteSpace(title) || !string.IsNullOrWhiteSpace(body))
                        {
                            ShowNotificationBanner(appName, string.IsNullOrWhiteSpace(title) ? appName : title, body, "\uE7E7");
                        }
                    }
                }
            }
            catch { }
        }

        public void ShowNotificationBanner(string appName, string title, string body, string glyph = "\uE7E7")
        {
            if (!_autoNotificationExpand) return;

            DispatcherQueue.TryEnqueue(() =>
            {
                _notificationVersion++;
                int currentVer = _notificationVersion;

                NotifBannerApp.Text = (appName ?? "ISLANDOS").ToUpperInvariant();
                NotifBannerTime.Text = DateTime.Now.ToString("HH:mm");
                NotifBannerTitle.Text = string.IsNullOrWhiteSpace(title) ? "Notification" : title;
                NotifBannerBody.Text = body ?? "";
                NotifBannerBody.Visibility = string.IsNullOrWhiteSpace(body) ? Visibility.Collapsed : Visibility.Visible;
                NotifBannerIcon.Glyph = glyph;

                if (_isExpanded)
                {
                    // If already expanded, briefly show notification banner at top or switch clean state
                    return;
                }

                _isNotificationShowing = true;
                CollapsedContent.Visibility = Visibility.Collapsed;
                ExpandedContent.Visibility = Visibility.Collapsed;
                NotificationBanner.Visibility = Visibility.Visible;

                RecalculateTargetSize();

                // Automatically contract after 4.2 seconds
                Task.Delay(4200).ContinueWith(_ =>
                {
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (_notificationVersion == currentVer && _isNotificationShowing)
                        {
                            HideNotificationBanner();
                        }
                    });
                });
            });
        }

        private void HideNotificationBanner()
        {
            _isNotificationShowing = false;
            NotificationBanner.Visibility = Visibility.Collapsed;

            if (_isExpanded)
            {
                ExpandedContent.Visibility = Visibility.Visible;
            }
            else
            {
                CollapsedContent.Visibility = Visibility.Visible;
                UpdateCollapsedState();
            }

            RecalculateTargetSize();
        }

        private void DismissNotification_Click(object sender, RoutedEventArgs e)
        {
            _notificationVersion++;
            HideNotificationBanner();
        }

        private void NotificationBanner_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            _notificationVersion++;
            _isNotificationShowing = false;
            NotificationBanner.Visibility = Visibility.Collapsed;
            ExpandIsland();
        }

        // ====================================================================
        // 3. WINDOW CONFIGURATION, DPI-AWARE SIZE-TO-FIT & HOVER ANTI-GLITCH
        // ====================================================================
        private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
        {
            if (!_startupConfigurationComplete)
            {
                _startupConfigurationComplete = true;
                ConfigureWindowLayout();
            }
            else if (args.WindowActivationState == WindowActivationState.Deactivated && _expandOnClick && _isExpanded)
            {
                // When in Click mode, deactivating the window by clicking another app collapses the island
                if (Environment.TickCount64 - _lastExpandTick > 300)
                {
                    CollapseIsland();
                }
            }
        }

        private void OnWindowLoaded(object sender, RoutedEventArgs e)
        {
            if (_startupConfigurationComplete) return;
            _startupConfigurationComplete = true;
            ConfigureWindowLayout();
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
                SetWindowLong(_hwnd, GWL_EXSTYLE, (exStyle | WS_EX_TOOLWINDOW) & ~WS_EX_APPWINDOW);

                var displayArea = DisplayArea.GetFromWindowId(windowId, DisplayAreaFallback.Primary);
                if (displayArea != null)
                {
                    _screenWidth = displayArea.OuterBounds.Width > 0 ? displayArea.OuterBounds.Width : displayArea.WorkArea.Width;
                }

                SelectTabUI(_activeTab);
                RecalculateTargetSize(immediate: true);
                ApplyWindowBounds();

                // Global Hotkey: Win + Shift + I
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

        private void RecalculateTargetSize(bool immediate = false)
        {
            if (_isExpanded)
            {
                double logicalW = 480;
                switch (_activeTab)
                {
                    case "Media": logicalW = 470; break;
                    case "Calendar": logicalW = _isCalendarGridView ? 430 : 510; break;
                    case "Tasks": logicalW = 480; break;
                    case "Clipboard": logicalW = 500; break;
                    case "Shelf": logicalW = 490; break;
                    case "Pomodoro": logicalW = 460; break;
                    case "Settings": logicalW = 450; break;
                }

                // DesiredSize already includes ExpandedContent's Margin; only add the 1px border on each side.
                _targetWidth = logicalW;
                _targetHeight = MeasureExpandedHeight(logicalW);
                _targetRadius = 26;
                RootBorder.CornerRadius = new CornerRadius(26);

                // Re-measure once ListView items have been realized so the island hugs its real content
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    if (_isExpanded) _targetHeight = MeasureExpandedHeight(_targetWidth);
                });
            }
            else if (_isNotificationShowing)
            {
                double logicalW = 410;
                NotificationBanner.Measure(new Windows.Foundation.Size(logicalW - 2, double.PositiveInfinity));
                double measuredH = NotificationBanner.DesiredSize.Height + 2;
                _targetWidth = logicalW;
                _targetHeight = Math.Clamp(measuredH, 72, 115);
                _targetRadius = 24;
                RootBorder.CornerRadius = new CornerRadius(24);
            }
            else
            {
                // Collapsed Pill Size
                if (_isBatteryAlertActive)
                {
                    _targetWidth = 186;
                }
                else if (_isMediaActive)
                {
                    _targetWidth = string.IsNullOrWhiteSpace(CollapsedTrackTitle.Text) ? 164 : 210;
                }
                else
                {
                    int pendingTasks = _tasksList.Count(t => !t.IsCompleted);
                    bool extraBadges = pendingTasks > 0 || _isTimerRunning;
                    _targetWidth = extraBadges ? 186 : 136;
                }

                _targetHeight = 42;
                _targetRadius = 21;
                RootBorder.CornerRadius = new CornerRadius(21);
            }

            if (immediate)
            {
                _currentWidth = _targetWidth;
                _currentHeight = _targetHeight;
                _currentRadius = _targetRadius;
            }
        }

        private double MeasureExpandedHeight(double logicalWidth)
        {
            ExpandedContent.Measure(new Windows.Foundation.Size(logicalWidth - 2, double.PositiveInfinity));
            return Math.Clamp(ExpandedContent.DesiredSize.Height + 2, 120, 440);
        }

        private bool HasOpenPopups()
        {
            try
            {
                var root = this.Content?.XamlRoot;
                return root != null && VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Count > 0;
            }
            catch { return false; }
        }

        private void AnimTimer_Tick(object sender, object e)
        {
            // 1. Smooth exponential spring interpolation for size & corner radius
            double lerp = 0.26;
            bool changed = false;

            if (Math.Abs(_currentWidth - _targetWidth) > 0.4)
            {
                _currentWidth += (_targetWidth - _currentWidth) * lerp;
                changed = true;
            }
            else if (_currentWidth != _targetWidth)
            {
                _currentWidth = _targetWidth;
                changed = true;
            }

            if (Math.Abs(_currentHeight - _targetHeight) > 0.4)
            {
                _currentHeight += (_targetHeight - _currentHeight) * lerp;
                changed = true;
            }
            else if (_currentHeight != _targetHeight)
            {
                _currentHeight = _targetHeight;
                changed = true;
            }

            if (Math.Abs(_currentRadius - _targetRadius) > 0.4)
            {
                _currentRadius += (_targetRadius - _currentRadius) * lerp;
                changed = true;
            }
            else if (_currentRadius != _targetRadius)
            {
                _currentRadius = _targetRadius;
                changed = true;
            }

            if (changed && _hwnd != IntPtr.Zero)
            {
                ApplyWindowBounds();
            }

            // 2. Physical Cursor Hit-Testing for Glitch-Free Hover & Click-Outside Collapse
            if (_isExpanded && _hwnd != IntPtr.Zero && !HasOpenPopups() && GetCursorPos(out POINT pt))
            {
                int margin = 14;
                bool isInside = pt.X >= (_windowX - margin) && pt.X <= (_windowX + _windowW + margin) &&
                                pt.Y >= (_windowY - margin) && pt.Y <= (_windowY + _windowH + margin);

                long now = Environment.TickCount64;

                if (!_expandOnClick)
                {
                    // Hover mode: only collapse if cursor stays outside continuously for 220ms after initial 320ms expansion grace
                    if (isInside)
                    {
                        _cursorOutsideStartTick = 0;
                    }
                    else if (now - _lastExpandTick > 320)
                    {
                        if (_cursorOutsideStartTick == 0)
                        {
                            _cursorOutsideStartTick = now;
                        }
                        else if (now - _cursorOutsideStartTick > 220)
                        {
                            _cursorOutsideStartTick = 0;
                            CollapseIsland();
                        }
                    }
                }
                else
                {
                    // Click mode: collapse when user clicks anywhere outside the island window
                    bool mouseDown = (GetAsyncKeyState(0x01) & 0x8000) != 0 || (GetAsyncKeyState(0x02) & 0x8000) != 0;
                    if (!isInside && mouseDown && !_wasMousePressedOutside && (now - _lastExpandTick > 320))
                    {
                        CollapseIsland();
                    }
                    _wasMousePressedOutside = mouseDown;
                }
            }
        }

        private void ApplyWindowBounds()
        {
            if (_appWindow == null || _hwnd == IntPtr.Zero) return;

            double scale = GetDpiScale();
            int w = Math.Max(80, (int)Math.Round(_currentWidth * scale));
            int h = Math.Max(32, (int)Math.Round(_currentHeight * scale));
            int r = Math.Max(16, (int)Math.Round(_currentRadius * 2 * scale));
            int x = (_screenWidth - w) / 2;
            int y = (int)Math.Round(8 * scale);

            _windowX = x;
            _windowY = y;
            _windowW = w;
            _windowH = h;

            _appWindow.MoveAndResize(new Windows.Graphics.RectInt32(x, y, w, h));

            // +1 on right/bottom prevents GDI region from clipping the 1px right/bottom border
            IntPtr hRgn = CreateRoundRectRgn(0, 0, w + 1, h + 1, r, r);
            SetWindowRgn(_hwnd, hRgn, true);
            DeleteObject(hRgn);
        }

        private void ExpandIsland()
        {
            if (_isExpanded) return;
            _isExpanded = true;
            _isNotificationShowing = false;
            _lastExpandTick = Environment.TickCount64;
            _cursorOutsideStartTick = 0;

            CollapsedContent.Visibility = Visibility.Collapsed;
            NotificationBanner.Visibility = Visibility.Collapsed;
            ExpandedContent.Visibility = Visibility.Visible;

            SelectTabUI(_activeTab);
            RecalculateTargetSize();
        }

        private void CollapseIsland()
        {
            if (!_isExpanded) return;
            _isExpanded = false;
            _cursorOutsideStartTick = 0;

            ExpandedContent.Visibility = Visibility.Collapsed;
            NotificationBanner.Visibility = Visibility.Collapsed;
            CollapsedContent.Visibility = Visibility.Visible;

            UpdateCollapsedState();
            RecalculateTargetSize();
        }

        private void Island_PointerEntered(object sender, PointerRoutedEventArgs e)
        {
            _cursorOutsideStartTick = 0;
            if (!_expandOnClick && !_isExpanded)
            {
                ExpandIsland();
            }
        }

        private void Island_PointerExited(object sender, PointerRoutedEventArgs e)
        {
            // Handled smoothly via physical cursor tracking in AnimTimer_Tick to prevent resize hover glitches
        }

        private void Island_DragEnter(object sender, DragEventArgs e)
        {
            _activeTab = "Shelf";
            if (!_isExpanded) ExpandIsland();
            else
            {
                SelectTabUI("Shelf");
                RecalculateTargetSize();
            }
        }

        private void CollapsedContent_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (!_isExpanded)
            {
                ExpandIsland();
            }
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            CollapseIsland();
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
            _appWindow?.Show();
            if (!_isExpanded) ExpandIsland();
        }

        private void ExitApp_Click(object sender, RoutedEventArgs e)
        {
            if (_hwnd != IntPtr.Zero) UnregisterHotKey(_hwnd, 1);
            Application.Current.Exit();
        }

        // ====================================================================
        // 4. TOP NAVIGATION TABS & SETTINGS
        // ====================================================================
        private void Tab_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (sender is Border border && border.Tag is string tag)
            {
                _activeTab = tag;
                SelectTabUI(tag);
                RecalculateTargetSize();
            }
        }

        private void SettingsButton_Click(object sender, RoutedEventArgs e)
        {
            _activeTab = "Settings";
            SelectTabUI("Settings");
            RecalculateTargetSize();
        }

        private void SelectTabUI(string tag)
        {
            MediaPanel.Visibility = tag == "Media" ? Visibility.Visible : Visibility.Collapsed;
            CalendarPanel.Visibility = tag == "Calendar" ? Visibility.Visible : Visibility.Collapsed;
            TasksPanel.Visibility = tag == "Tasks" ? Visibility.Visible : Visibility.Collapsed;
            ClipboardPanel.Visibility = tag == "Clipboard" ? Visibility.Visible : Visibility.Collapsed;
            ShelfPanel.Visibility = tag == "Shelf" ? Visibility.Visible : Visibility.Collapsed;
            PomodoroPanel.Visibility = tag == "Pomodoro" ? Visibility.Visible : Visibility.Collapsed;
            SettingsPanel.Visibility = tag == "Settings" ? Visibility.Visible : Visibility.Collapsed;

            SettingsIcon.Foreground = new SolidColorBrush(tag == "Settings"
                ? Microsoft.UI.Colors.White
                : Windows.UI.Color.FromArgb(255, 140, 140, 140));

            Border[] tabs = { SpotifyTab, CalendarTab, TasksTab, ClipboardTab, ShelfTab, PomodoroTab };
            foreach (var tab in tabs)
            {
                bool isSelected = (tab.Tag as string) == tag;
                tab.Background = isSelected
                    ? new SolidColorBrush(Windows.UI.Color.FromArgb(38, 255, 255, 255))
                    : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                tab.Padding = isSelected ? new Thickness(12, 6, 12, 6) : new Thickness(10, 6, 10, 6);

                if (tab.Child is StackPanel sp && sp.Children.Count >= 2)
                {
                    if (sp.Children[0] is FontIcon icon)
                    {
                        if ((tab.Tag as string) == "Media")
                            icon.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 29, 185, 84)); // Spotify green
                        else
                            icon.Foreground = new SolidColorBrush(isSelected
                                ? Microsoft.UI.Colors.White
                                : Windows.UI.Color.FromArgb(255, 140, 140, 140));
                    }
                    if (sp.Children[1] is TextBlock tb)
                    {
                        tb.Visibility = isSelected ? Visibility.Visible : Visibility.Collapsed;
                    }
                }
            }

            if (tag == "Calendar")
            {
                RefreshCalendarUI();
            }
        }

        private void ExpandOnClickToggle_Toggled(object sender, RoutedEventArgs e)
        {
            _expandOnClick = ExpandOnClickToggle.IsOn;
            SaveSettings();
        }

        private void AutoNotificationToggle_Toggled(object sender, RoutedEventArgs e)
        {
            _autoNotificationExpand = AutoNotificationToggle.IsOn;
            SaveSettings();
        }

        private void LoadSettings()
        {
            try
            {
                if (File.Exists(_settingsDataPath))
                {
                    var data = JsonSerializer.Deserialize<Dictionary<string, bool>>(File.ReadAllText(_settingsDataPath));
                    if (data != null)
                    {
                        if (data.TryGetValue("ExpandOnClick", out bool expandClick))
                        {
                            _expandOnClick = expandClick;
                            ExpandOnClickToggle.IsOn = _expandOnClick;
                        }
                        if (data.TryGetValue("AutoNotification", out bool autoNotif))
                        {
                            _autoNotificationExpand = autoNotif;
                            AutoNotificationToggle.IsOn = _autoNotificationExpand;
                        }
                    }
                }
            }
            catch { }
        }

        private void SaveSettings()
        {
            try
            {
                var data = new Dictionary<string, bool>
                {
                    { "ExpandOnClick", _expandOnClick },
                    { "AutoNotification", _autoNotificationExpand }
                };
                File.WriteAllText(_settingsDataPath, JsonSerializer.Serialize(data));
            }
            catch { }
        }

        // ====================================================================
        // 5. SYSTEM TICK TIMER (CLOCK, MEDIA TIMELINE, TASK REMINDERS, NOTIFS)
        // ====================================================================
        private async void SystemTickTimer_Tick(object sender, object e)
        {
            CollapsedTimeText.Text = DateTime.Now.ToString("HH:mm");

            // Keep the expanded island sized to its live content (lists/async data can change height)
            if (_isExpanded)
            {
                _targetHeight = MeasureExpandedHeight(_targetWidth);
            }

            // Live update media timeline while playing
            if (_currentSession != null && _isMediaPlaying)
            {
                UpdateTimeline(_currentSession);
            }

            // Check due task reminders
            string nowTimeStr = DateTime.Now.ToString("h:mm tt");
            foreach (var task in _tasksList)
            {
                if (!task.IsCompleted && !task.Notified && !string.IsNullOrEmpty(task.DueTimeText))
                {
                    if (string.Equals(task.DueTimeText, nowTimeStr, StringComparison.OrdinalIgnoreCase))
                    {
                        task.Notified = true;
                        SaveTasks();
                        ShowNotificationBanner("TASKS", "Task Reminder", task.Title, "\uE73A");
                    }
                }
                task.RefreshRelativeTime();
            }

            // Poll Windows Toast Notifications
            await CheckSystemNotificationsAsync();
        }

        // ====================================================================
        // 6. MEDIA / SPOTIFY MODULE (SMTC + LIVE WAVEFORM)
        // ====================================================================
        private async void SetupMediaSync()
        {
            try
            {
                _smtcManager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
                if (_smtcManager != null)
                {
                    _smtcManager.CurrentSessionChanged += SmtcManager_CurrentSessionChanged;
                    AttachSession(_smtcManager.GetCurrentSession());
                }
            }
            catch { }
        }

        private void SmtcManager_CurrentSessionChanged(GlobalSystemMediaTransportControlsSessionManager sender, CurrentSessionChangedEventArgs args)
        {
            DispatcherQueue.TryEnqueue(() => AttachSession(sender.GetCurrentSession()));
        }

        private void AttachSession(GlobalSystemMediaTransportControlsSession session)
        {
            _currentSession = session;
            if (session != null)
            {
                // Ignore events from sessions that are no longer the current one
                session.MediaPropertiesChanged += (s, args) => DispatcherQueue.TryEnqueue(() => { if (s == _currentSession) UpdateMedia(s); });
                session.PlaybackInfoChanged += (s, args) => DispatcherQueue.TryEnqueue(() => { if (s == _currentSession) UpdateMedia(s); });
                session.TimelinePropertiesChanged += (s, args) => DispatcherQueue.TryEnqueue(() => { if (s == _currentSession) UpdateTimeline(s); });
            }
            UpdateMedia(session);
            UpdateTimeline(session);
        }

        private async void UpdateMedia(GlobalSystemMediaTransportControlsSession session)
        {
            if (session == null)
            {
                _isMediaActive = false;
                _isMediaPlaying = false;
                MediaTitleText.Text = "No Track Playing";
                MediaArtistText.Text = "Play media in any app";
                CollapsedTrackTitle.Text = "";
                AlbumArtImage.Source = null;
                CollapsedAlbumArtImage.Source = null;
                UpdateCollapsedState();
                return;
            }

            try
            {
                var info = await session.TryGetMediaPropertiesAsync();
                var playbackInfo = session.GetPlaybackInfo();

                string title = info != null && !string.IsNullOrWhiteSpace(info.Title) ? info.Title : "Unknown Track";
                string artist = info != null && !string.IsNullOrWhiteSpace(info.Artist) ? info.Artist : "Unknown Artist";

                MediaTitleText.Text = title.ToUpperInvariant();
                MediaArtistText.Text = artist.ToUpperInvariant();
                CollapsedTrackTitle.Text = title;

                if (playbackInfo != null)
                {
                    var status = playbackInfo.PlaybackStatus;
                    _isMediaPlaying = status == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                    _isMediaActive = _isMediaPlaying || status == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused;

                    ExpandedPlayPauseIcon.Glyph = _isMediaPlaying ? "\uE769" : "\uE768";

                    bool shuffle = playbackInfo.IsShuffleActive ?? false;
                    MediaShuffleIcon.Foreground = new SolidColorBrush(shuffle
                        ? Windows.UI.Color.FromArgb(255, 29, 185, 84)
                        : Windows.UI.Color.FromArgb(255, 119, 119, 119));

                    var repeat = playbackInfo.AutoRepeatMode ?? Windows.Media.MediaPlaybackAutoRepeatMode.None;
                    MediaRepeatIcon.Foreground = new SolidColorBrush(repeat != Windows.Media.MediaPlaybackAutoRepeatMode.None
                        ? Windows.UI.Color.FromArgb(255, 29, 185, 84)
                        : Windows.UI.Color.FromArgb(255, 119, 119, 119));
                }
                else
                {
                    _isMediaActive = false;
                    _isMediaPlaying = false;
                }

                // Notify on track change if playing
                string trackKey = $"{title}|{artist}";
                if (_isMediaPlaying && !string.IsNullOrEmpty(_lastMediaTrackKey) && _lastMediaTrackKey != trackKey && !_isExpanded)
                {
                    ShowNotificationBanner("NOW PLAYING", title, artist, "\uE189");
                }
                if (_isMediaActive) _lastMediaTrackKey = trackKey;

                UpdateCollapsedState();

                if (info?.Thumbnail != null)
                {
                    using var stream = await info.Thumbnail.OpenReadAsync();
                    var bmp1 = new BitmapImage();
                    await bmp1.SetSourceAsync(stream);
                    AlbumArtImage.Source = bmp1;

                    stream.Seek(0);
                    var bmp2 = new BitmapImage();
                    await bmp2.SetSourceAsync(stream);
                    CollapsedAlbumArtImage.Source = bmp2;
                }
            }
            catch
            {
                UpdateCollapsedState();
            }
        }

        private void UpdateTimeline(GlobalSystemMediaTransportControlsSession session)
        {
            if (session == null) return;
            try
            {
                var tl = session.GetTimelineProperties();
                if (tl != null)
                {
                    double totalSec = Math.Max(1, tl.EndTime.TotalSeconds);
                    double posSec = tl.Position.TotalSeconds;

                    if (_isMediaPlaying && tl.LastUpdatedTime != DateTimeOffset.MinValue)
                    {
                        double elapsed = (DateTimeOffset.UtcNow - tl.LastUpdatedTime).TotalSeconds;
                        if (elapsed > 0 && elapsed < 3600)
                            posSec = Math.Min(totalSec, posSec + elapsed);
                    }

                    MediaProgressBar.Maximum = totalSec;
                    MediaProgressBar.Value = Math.Clamp(posSec, 0, totalSec);

                    TimeSpan pos = TimeSpan.FromSeconds(posSec);
                    TimeSpan dur = TimeSpan.FromSeconds(tl.EndTime.TotalSeconds);
                    MediaPositionText.Text = $"{(int)pos.TotalMinutes}:{pos.Seconds:D2}";
                    MediaDurationText.Text = $"{(int)dur.TotalMinutes}:{dur.Seconds:D2}";
                }
            }
            catch { }
        }

        private async void MediaPlayPause_Click(object sender, RoutedEventArgs e)
        {
            try { if (_currentSession != null) await _currentSession.TryTogglePlayPauseAsync(); } catch { }
        }

        private async void MediaPrev_Click(object sender, RoutedEventArgs e)
        {
            try { if (_currentSession != null) await _currentSession.TrySkipPreviousAsync(); } catch { }
        }

        private async void MediaNext_Click(object sender, RoutedEventArgs e)
        {
            try { if (_currentSession != null) await _currentSession.TrySkipNextAsync(); } catch { }
        }

        private async void MediaShuffle_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_currentSession != null)
                {
                    bool current = _currentSession.GetPlaybackInfo()?.IsShuffleActive ?? false;
                    await _currentSession.TryChangeShuffleActiveAsync(!current);
                }
            }
            catch { }
        }

        private async void MediaRepeat_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_currentSession != null)
                {
                    var current = _currentSession.GetPlaybackInfo()?.AutoRepeatMode ?? Windows.Media.MediaPlaybackAutoRepeatMode.None;
                    var next = current == Windows.Media.MediaPlaybackAutoRepeatMode.None
                        ? Windows.Media.MediaPlaybackAutoRepeatMode.List
                        : Windows.Media.MediaPlaybackAutoRepeatMode.None;
                    await _currentSession.TryChangeAutoRepeatModeAsync(next);
                }
            }
            catch { }
        }

        private void StartAudioWaveform()
        {
            AnimateWaveBar(Wave1);
            AnimateWaveBar(Wave2);
            AnimateWaveBar(Wave3);
            AnimateWaveBar(Wave4);
            AnimateWaveBar(PanelWave1);
            AnimateWaveBar(PanelWave2);
            AnimateWaveBar(PanelWave3);
            AnimateWaveBar(PanelWave4);
        }

        private void AnimateWaveBar(ScaleTransform wave)
        {
            Storyboard sb = new Storyboard();
            double targetScale = _isMediaPlaying ? (_rnd.NextDouble() * 0.75 + 0.25) : 0.22;
            DoubleAnimation anim = new DoubleAnimation
            {
                To = targetScale,
                Duration = new Duration(TimeSpan.FromMilliseconds(_rnd.Next(160, 280))),
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
            };

            Storyboard.SetTarget(anim, wave);
            Storyboard.SetTargetProperty(anim, "ScaleY");
            sb.Children.Add(anim);
            sb.Completed += (s, e) => AnimateWaveBar(wave);
            sb.Begin();
        }

        // ====================================================================
        // 7. BATTERY MONITOR (EXCLUSIVE, NON-OVERLAPPING)
        // ====================================================================
        private void SetupBatteryMonitor()
        {
            try
            {
                _lastBatteryStatus = Windows.System.Power.PowerManager.BatteryStatus;
                _lastBatteryPercent = Windows.System.Power.PowerManager.RemainingChargePercent;

                Windows.System.Power.PowerManager.BatteryStatusChanged += (s, e) => DispatcherQueue.TryEnqueue(OnBatteryChanged);
                Windows.System.Power.PowerManager.RemainingChargePercentChanged += (s, e) => DispatcherQueue.TryEnqueue(OnBatteryChanged);

                UpdateBatteryVisuals();
            }
            catch { }
        }

        private void UpdateBatteryVisuals()
        {
            try
            {
                int charge = Math.Clamp(Windows.System.Power.PowerManager.RemainingChargePercent, 0, 100);
                var status = Windows.System.Power.PowerManager.BatteryStatus;

                BatteryText.Text = $"{charge}%";

                if (status == Windows.System.Power.BatteryStatus.Charging)
                {
                    BatteryStateLabel.Text = "Charging";
                    BatteryIcon.Glyph = "\uE83E";
                    var green = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 29, 185, 84));
                    BatteryIcon.Foreground = green;
                    BatteryText.Foreground = green;
                }
                else if (charge <= 20)
                {
                    BatteryStateLabel.Text = "Low Battery";
                    BatteryIcon.Glyph = "\uE850";
                    var orange = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 245, 166, 35));
                    BatteryIcon.Foreground = orange;
                    BatteryText.Foreground = orange;
                }
                else
                {
                    BatteryStateLabel.Text = "Battery";
                    BatteryIcon.Glyph = "\uE83F";
                    var white = new SolidColorBrush(Microsoft.UI.Colors.White);
                    BatteryIcon.Foreground = white;
                    BatteryText.Foreground = white;
                }
            }
            catch { }
        }

        private void OnBatteryChanged()
        {
            try
            {
                var status = Windows.System.Power.PowerManager.BatteryStatus;
                int charge = Math.Clamp(Windows.System.Power.PowerManager.RemainingChargePercent, 0, 100);

                UpdateBatteryVisuals();

                bool statusChanged = status != _lastBatteryStatus;
                bool becameLow = charge <= 20 && _lastBatteryPercent > 20;

                _lastBatteryStatus = status;
                _lastBatteryPercent = charge;

                if (statusChanged || becameLow)
                {
                    TriggerBatteryPillAlert();
                }
            }
            catch { }
        }

        private void TriggerBatteryPillAlert()
        {
            _batteryAlertVersion++;
            int ver = _batteryAlertVersion;
            _isBatteryAlertActive = true;
            UpdateCollapsedState();

            Task.Delay(4000).ContinueWith(_ =>
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_batteryAlertVersion == ver)
                    {
                        _isBatteryAlertActive = false;
                        UpdateCollapsedState();
                    }
                });
            });
        }

        // ====================================================================
        // 8. TASKS MODULE (PERSISTENT + NLP TIME EXTRACTION + REMINDERS)
        // ====================================================================
        private void LoadTasks()
        {
            try
            {
                if (File.Exists(_tasksDataPath))
                {
                    var items = JsonSerializer.Deserialize<List<PersistedTaskItem>>(File.ReadAllText(_tasksDataPath));
                    if (items != null)
                    {
                        _tasksList.Clear();
                        foreach (var item in items)
                        {
                            _tasksList.Add(new TaskItem
                            {
                                Id = item.Id ?? Guid.NewGuid().ToString(),
                                Title = item.Title ?? "",
                                DueTimeText = item.DueTimeText,
                                CreatedAt = item.CreatedAt == default ? DateTime.Now : item.CreatedAt,
                                IsCompleted = item.IsCompleted,
                                Notified = item.Notified
                            });
                        }
                    }
                }
            }
            catch { }
            RefreshTasksEmptyState();
        }

        private void SaveTasks()
        {
            try
            {
                var list = _tasksList.Select(t => new PersistedTaskItem
                {
                    Id = t.Id,
                    Title = t.Title,
                    DueTimeText = t.DueTimeText,
                    CreatedAt = t.CreatedAt,
                    IsCompleted = t.IsCompleted,
                    Notified = t.Notified
                }).ToList();
                File.WriteAllText(_tasksDataPath, JsonSerializer.Serialize(list));
            }
            catch { }
            RefreshTasksEmptyState();
            UpdateCollapsedState();
        }

        private void RefreshTasksEmptyState()
        {
            TasksEmptyStateText.Visibility = _tasksList.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            TasksListView.Visibility = _tasksList.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        }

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
            TaskTimeToggleBtn.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 119, 119, 119));
        }

        private void TaskTimeDone_Click(object sender, RoutedEventArgs e)
        {
            TaskTimeSelectionGrid.Visibility = Visibility.Collapsed;
            TaskDefaultInputGrid.Visibility = Visibility.Visible;

            DateTime dt = DateTime.Today.Add(TaskTimePicker.Time);
            _pendingTaskTime = dt.ToString("h:mm tt");
            TaskTimeToggleBtn.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 29, 185, 84));
        }

        private void AddTask_Click(object sender, RoutedEventArgs e)
        {
            string raw = TaskInputBox.Text?.Trim();
            if (string.IsNullOrWhiteSpace(raw)) return;

            string dueTime = _pendingTaskTime;
            string cleanTitle = raw;

            // Simple NLP extraction for "at 5pm" / "at 14:30" if user didn't pick time manually
            if (string.IsNullOrEmpty(dueTime))
            {
                var match = Regex.Match(raw, @"\bat\s+(\d{1,2}(?::\d{2})?\s*(?:am|pm)?)\b", RegexOptions.IgnoreCase);
                if (match.Success && DateTime.TryParse(match.Groups[1].Value, out DateTime parsedTime))
                {
                    dueTime = parsedTime.ToString("h:mm tt");
                    cleanTitle = raw.Remove(match.Index, match.Length).Trim();
                }
            }

            _tasksList.Insert(0, new TaskItem
            {
                Title = string.IsNullOrWhiteSpace(cleanTitle) ? raw : cleanTitle,
                DueTimeText = dueTime,
                CreatedAt = DateTime.Now,
                IsCompleted = false
            });

            TaskInputBox.Text = "";
            _pendingTaskTime = null;
            TaskTimeToggleBtn.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 119, 119, 119));

            SaveTasks();
            RecalculateTargetSize();
        }

        private void TaskInputBox_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Enter) AddTask_Click(null, null);
        }

        private void DeleteTask_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && b.Tag is string id)
            {
                var item = _tasksList.FirstOrDefault(t => t.Id == id);
                if (item != null)
                {
                    _tasksList.Remove(item);
                    SaveTasks();
                    RecalculateTargetSize();
                }
            }
        }

        private void Task_Checked(object sender, RoutedEventArgs e)
        {
            SaveTasks();
        }

        // ====================================================================
        // 9. SMART CLIPBOARD MODULE (SEARCH, MASK, PIN, DELETE, APP CAPTURE)
        // ====================================================================
        private void LoadClipboardHistory()
        {
            try
            {
                if (File.Exists(_clipboardDataPath))
                {
                    var items = JsonSerializer.Deserialize<List<PersistedClipboardItem>>(File.ReadAllText(_clipboardDataPath));
                    if (items != null)
                    {
                        _allClipboardItems.Clear();
                        foreach (var i in items)
                        {
                            _allClipboardItems.Add(CreateClipboardItem(i.Text, i.SourceApp, i.TimeString, i.IsPinned, i.IsMasked, i.Id));
                        }
                    }
                }
            }
            catch { }
            RefreshClipboardFilter();
        }

        private void SaveClipboardHistory()
        {
            try
            {
                var list = _allClipboardItems.Select(c => new PersistedClipboardItem
                {
                    Id = c.Id,
                    Text = c.Text,
                    SourceApp = c.SourceApp,
                    TimeString = c.TimeString,
                    IsPinned = c.IsPinned,
                    IsMasked = c.IsMasked
                }).ToList();
                File.WriteAllText(_clipboardDataPath, JsonSerializer.Serialize(list));
            }
            catch { }
        }

        private string GetActiveForegroundAppName()
        {
            try
            {
                IntPtr fg = GetForegroundWindow();
                if (fg != IntPtr.Zero && fg != _hwnd)
                {
                    GetWindowThreadProcessId(fg, out uint pid);
                    if (pid != 0)
                    {
                        using var proc = Process.GetProcessById((int)pid);
                        if (!string.IsNullOrWhiteSpace(proc.ProcessName))
                            return proc.ProcessName;
                    }
                }
            }
            catch { }
            return "";
        }

        private ClipboardItem CreateClipboardItem(string text, string sourceApp, string timeStr, bool isPinned = false, bool isMasked = false, string id = null)
        {
            var item = new ClipboardItem
            {
                Id = id ?? Guid.NewGuid().ToString(),
                Text = text ?? "",
                SourceApp = sourceApp ?? "",
                TimeString = timeStr ?? DateTime.Now.ToString("HH:mm"),
                IsPinned = isPinned,
                IsMasked = isMasked
            };
            item.ComputeVisuals();
            return item;
        }

        private void SetupClipboardManager()
        {
            // Capture current clipboard content on launch if available
            CaptureCurrentClipboardAsync();

            Windows.ApplicationModel.DataTransfer.Clipboard.ContentChanged += (s, e) =>
            {
                CaptureCurrentClipboardAsync();
            };
        }

        private async void CaptureCurrentClipboardAsync()
        {
            try
            {
                string sourceApp = GetActiveForegroundAppName();
                var dataPackageView = Windows.ApplicationModel.DataTransfer.Clipboard.GetContent();
                if (dataPackageView != null && dataPackageView.Contains(StandardDataFormats.Text))
                {
                    string text = (await dataPackageView.GetTextAsync())?.Trim();
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        DispatcherQueue.TryEnqueue(() =>
                        {
                            var existing = _allClipboardItems.FirstOrDefault(c => c.Text == text);
                            if (existing != null)
                            {
                                existing.TimeString = DateTime.Now.ToString("HH:mm");
                                if (!string.IsNullOrEmpty(sourceApp)) existing.SourceApp = sourceApp;
                                _allClipboardItems.Remove(existing);
                                int insertIdx = existing.IsPinned ? 0 : _allClipboardItems.Count(x => x.IsPinned);
                                _allClipboardItems.Insert(Math.Clamp(insertIdx, 0, _allClipboardItems.Count), existing);
                            }
                            else
                            {
                                var newItem = CreateClipboardItem(text, sourceApp, DateTime.Now.ToString("HH:mm"));
                                int insertIdx = _allClipboardItems.Count(x => x.IsPinned);
                                _allClipboardItems.Insert(Math.Clamp(insertIdx, 0, _allClipboardItems.Count), newItem);
                                while (_allClipboardItems.Count > 25)
                                {
                                    var lastUnpinned = _allClipboardItems.LastOrDefault(x => !x.IsPinned);
                                    if (lastUnpinned != null) _allClipboardItems.Remove(lastUnpinned);
                                    else break;
                                }
                            }
                            SaveClipboardHistory();
                            RefreshClipboardFilter();
                            if (_isExpanded && _activeTab == "Clipboard") RecalculateTargetSize();
                        });
                    }
                }
            }
            catch { }
        }

        private void RefreshClipboardFilter()
        {
            string query = ClipboardSearchBox?.Text?.Trim() ?? "";
            _filteredClipboardHistory.Clear();

            IEnumerable<ClipboardItem> source = _allClipboardItems
                .OrderByDescending(c => c.IsPinned);

            if (!string.IsNullOrWhiteSpace(query))
            {
                source = source.Where(c =>
                    (c.Text != null && c.Text.Contains(query, StringComparison.OrdinalIgnoreCase)) ||
                    (c.SourceApp != null && c.SourceApp.Contains(query, StringComparison.OrdinalIgnoreCase)));
            }

            foreach (var item in source)
            {
                _filteredClipboardHistory.Add(item);
            }

            if (ClipboardEmptyStateText != null && ClipboardListView != null)
            {
                ClipboardEmptyStateText.Visibility = _filteredClipboardHistory.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                ClipboardListView.Visibility = _filteredClipboardHistory.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            }
        }

        private void ClipboardSearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            RefreshClipboardFilter();
            RecalculateTargetSize();
        }

        private void ClearClipboard_Click(object sender, RoutedEventArgs e)
        {
            _allClipboardItems.RemoveAll(c => !c.IsPinned);
            SaveClipboardHistory();
            RefreshClipboardFilter();
            RecalculateTargetSize();
        }

        private void ClipboardItem_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (sender is Border b && b.Tag is string id)
            {
                var item = _allClipboardItems.FirstOrDefault(c => c.Id == id);
                if (item != null)
                {
                    try
                    {
                        var package = new DataPackage();
                        package.SetText(item.Text);
                        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
                    }
                    catch { }
                }
            }
        }

        private void ToggleMaskClipboard_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && b.Tag is string id)
            {
                var item = _allClipboardItems.FirstOrDefault(c => c.Id == id);
                if (item != null)
                {
                    item.IsMasked = !item.IsMasked;
                    SaveClipboardHistory();
                }
            }
        }

        private void TogglePinClipboard_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && b.Tag is string id)
            {
                var item = _allClipboardItems.FirstOrDefault(c => c.Id == id);
                if (item != null)
                {
                    item.IsPinned = !item.IsPinned;
                    SaveClipboardHistory();
                    RefreshClipboardFilter();
                }
            }
        }

        private void DeleteClipboardItem_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && b.Tag is string id)
            {
                var item = _allClipboardItems.FirstOrDefault(c => c.Id == id);
                if (item != null)
                {
                    _allClipboardItems.Remove(item);
                    SaveClipboardHistory();
                    RefreshClipboardFilter();
                    RecalculateTargetSize();
                }
            }
        }

        // ====================================================================
        // 10. CALENDAR MODULE (AGENDA + SINGLE-MONTH GRID + REAL PERSISTENCE)
        // ====================================================================
        private void LoadCalendarData()
        {
            try
            {
                if (File.Exists(_calendarDataPath))
                {
                    var loaded = JsonSerializer.Deserialize<List<PersistedCalendarEvent>>(File.ReadAllText(_calendarDataPath));
                    if (loaded != null) _allCalendarEvents = loaded;
                }
            }
            catch { }
            RefreshCalendarUI();
        }

        private void SaveCalendarData()
        {
            try
            {
                File.WriteAllText(_calendarDataPath, JsonSerializer.Serialize(_allCalendarEvents));
            }
            catch { }
        }

        private async void RefreshCalendarUI()
        {
            CalendarDateText.Text = _selectedCalendarDate.ToString("dddd, d MMMM").ToUpperInvariant();

            var dayEvents = new List<CalendarEventItem>();

            // 1. Load user's saved events for the selected date
            foreach (var ev in _allCalendarEvents.Where(e => e.Date.Date == _selectedCalendarDate.Date).OrderBy(e => e.TimeText))
            {
                string tag = ExtractMeetingPlatformTag(ev.Title, ev.MeetingUrl);
                dayEvents.Add(new CalendarEventItem
                {
                    Id = ev.Id,
                    Title = ev.Title,
                    TimeText = string.IsNullOrWhiteSpace(ev.TimeText) ? "All day" : ev.TimeText,
                    MeetingUrl = ev.MeetingUrl,
                    TagText = tag,
                    ColorBrush = !string.IsNullOrEmpty(tag)
                        ? new SolidColorBrush(Windows.UI.Color.FromArgb(255, 59, 130, 246))
                        : new SolidColorBrush(Windows.UI.Color.FromArgb(255, 29, 185, 84))
                });
            }

            // 2. Also merge real Windows AppointmentStore events if available on system
            try
            {
                var store = await Windows.ApplicationModel.Appointments.AppointmentManager.RequestStoreAsync(
                    Windows.ApplicationModel.Appointments.AppointmentStoreAccessType.AllCalendarsReadOnly);
                if (store != null)
                {
                    var appts = await store.FindAppointmentsAsync(_selectedCalendarDate.Date, TimeSpan.FromDays(1));
                    foreach (var a in appts)
                    {
                        string combined = $"{a.Subject} {a.Location} {a.Details}";
                        string url = ExtractUrl(combined);
                        string tag = ExtractMeetingPlatformTag(combined, url);
                        dayEvents.Add(new CalendarEventItem
                        {
                            Id = "",
                            Title = a.Subject,
                            TimeText = a.AllDay ? "All day" : a.StartTime.ToString("HH:mm"),
                            MeetingUrl = url,
                            TagText = tag,
                            ColorBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 59, 130, 246))
                        });
                    }
                }
            }
            catch { }

            _calendarList.Clear();
            foreach (var item in dayEvents) _calendarList.Add(item);

            CalendarEmptyStateText.Visibility = _calendarList.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            CalendarListView.Visibility = _calendarList.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

            if (_isCalendarGridView)
            {
                GenerateSingleMonthGrid();
            }

            if (_isExpanded && _activeTab == "Calendar")
            {
                RecalculateTargetSize();
            }
        }

        private string ExtractUrl(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "";
            var m = Regex.Match(text, @"https?://[^\s]+", RegexOptions.IgnoreCase);
            return m.Success ? m.Value : "";
        }

        private string ExtractMeetingPlatformTag(string title, string url)
        {
            string combined = $"{title} {url}";
            if (combined.Contains("zoom.us", StringComparison.OrdinalIgnoreCase) || combined.Contains("zoom", StringComparison.OrdinalIgnoreCase))
                return "Zoom";
            if (combined.Contains("meet.google", StringComparison.OrdinalIgnoreCase) || combined.Contains("meet", StringComparison.OrdinalIgnoreCase))
                return "Meet";
            if (combined.Contains("teams.microsoft", StringComparison.OrdinalIgnoreCase) || combined.Contains("teams", StringComparison.OrdinalIgnoreCase))
                return "Teams";
            return "";
        }

        private void AddCalendarEvent_Click(object sender, RoutedEventArgs e)
        {
            string rawTitle = CalendarEventTitleBox.Text?.Trim();
            if (string.IsNullOrWhiteSpace(rawTitle)) return;

            string url = ExtractUrl(rawTitle);
            string cleanTitle = rawTitle;
            if (!string.IsNullOrEmpty(url) && rawTitle.Length > url.Length)
            {
                cleanTitle = rawTitle.Replace(url, "").Trim();
            }

            string timeStr = CalendarEventTimeBox.Text?.Trim();
            if (string.IsNullOrWhiteSpace(timeStr))
            {
                timeStr = DateTime.Now.ToString("HH:mm");
            }

            _allCalendarEvents.Add(new PersistedCalendarEvent
            {
                Id = Guid.NewGuid().ToString(),
                Date = _selectedCalendarDate.Date,
                Title = cleanTitle,
                TimeText = timeStr,
                MeetingUrl = url
            });

            CalendarEventTitleBox.Text = "";
            CalendarEventTimeBox.Text = "";
            SaveCalendarData();
            RefreshCalendarUI();
        }

        private void CalendarEventInput_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Enter) AddCalendarEvent_Click(null, null);
        }

        private void DeleteCalendarEvent_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && b.Tag is string id && !string.IsNullOrEmpty(id))
            {
                _allCalendarEvents.RemoveAll(ev => ev.Id == id);
                SaveCalendarData();
                RefreshCalendarUI();
            }
        }

        private async void JoinMeeting_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && b.Tag is string url && !string.IsNullOrWhiteSpace(url))
            {
                try
                {
                    if (Uri.TryCreate(url, UriKind.Absolute, out Uri uri))
                        await Launcher.LaunchUriAsync(uri);
                }
                catch { }
            }
        }

        private void CalendarViewToggle_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && b.Tag is string tag)
            {
                _isCalendarGridView = tag == "Grid";

                CalendarAgendaContainer.Visibility = _isCalendarGridView ? Visibility.Collapsed : Visibility.Visible;
                CalendarGridView.Visibility = _isCalendarGridView ? Visibility.Visible : Visibility.Collapsed;

                CalendarListViewBtn.Background = new SolidColorBrush(!_isCalendarGridView
                    ? Windows.UI.Color.FromArgb(255, 38, 38, 38)
                    : Microsoft.UI.Colors.Transparent);
                CalendarGridViewBtn.Background = new SolidColorBrush(_isCalendarGridView
                    ? Windows.UI.Color.FromArgb(255, 38, 38, 38)
                    : Microsoft.UI.Colors.Transparent);

                ((FontIcon)CalendarListViewBtn.Content).Foreground = new SolidColorBrush(!_isCalendarGridView
                    ? Microsoft.UI.Colors.White
                    : Windows.UI.Color.FromArgb(255, 140, 140, 140));
                ((FontIcon)CalendarGridViewBtn.Content).Foreground = new SolidColorBrush(_isCalendarGridView
                    ? Microsoft.UI.Colors.White
                    : Windows.UI.Color.FromArgb(255, 140, 140, 140));

                if (_isCalendarGridView)
                {
                    GenerateSingleMonthGrid();
                }
                RecalculateTargetSize();
            }
        }

        private void CalendarPrev_Click(object sender, RoutedEventArgs e)
        {
            if (_isCalendarGridView)
            {
                _currentGridMonth = _currentGridMonth.AddMonths(-1);
                GenerateSingleMonthGrid();
            }
            else
            {
                _selectedCalendarDate = _selectedCalendarDate.AddDays(-1);
                _currentGridMonth = new DateTime(_selectedCalendarDate.Year, _selectedCalendarDate.Month, 1);
                RefreshCalendarUI();
            }
        }

        private void CalendarNext_Click(object sender, RoutedEventArgs e)
        {
            if (_isCalendarGridView)
            {
                _currentGridMonth = _currentGridMonth.AddMonths(1);
                GenerateSingleMonthGrid();
            }
            else
            {
                _selectedCalendarDate = _selectedCalendarDate.AddDays(1);
                _currentGridMonth = new DateTime(_selectedCalendarDate.Year, _selectedCalendarDate.Month, 1);
                RefreshCalendarUI();
            }
        }

        private void CalendarToday_Click(object sender, RoutedEventArgs e)
        {
            _selectedCalendarDate = DateTime.Today;
            _currentGridMonth = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
            RefreshCalendarUI();
        }

        private void GenerateSingleMonthGrid()
        {
            SingleMonthGrid.Children.Clear();
            SingleMonthGrid.RowDefinitions.Clear();
            SingleMonthGrid.ColumnDefinitions.Clear();

            SingleMonthText.Text = _currentGridMonth.ToString("MMMM yyyy");

            HashSet<DateTime> eventDates = _allCalendarEvents.Select(ev => ev.Date.Date).ToHashSet();

            for (int i = 0; i < 7; i++)
                SingleMonthGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            for (int i = 0; i < 7; i++)
                SingleMonthGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            string[] daysOfWeek = { "Mo", "Tu", "We", "Th", "Fr", "Sa", "Su" };
            for (int i = 0; i < 7; i++)
            {
                var header = new TextBlock
                {
                    Text = daysOfWeek[i],
                    Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 120, 120, 120)),
                    FontSize = 12,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 0, 0, 8)
                };
                Grid.SetColumn(header, i);
                Grid.SetRow(header, 0);
                SingleMonthGrid.Children.Add(header);
            }

            DateTime firstDay = new DateTime(_currentGridMonth.Year, _currentGridMonth.Month, 1);
            int startDow = (int)firstDay.DayOfWeek;
            if (startDow == 0) startDow = 7; // Monday = 1 .. Sunday = 7

            DateTime cur = firstDay.AddDays(-(startDow - 1));

            for (int r = 1; r < 7; r++)
            {
                for (int c = 0; c < 7; c++)
                {
                    DateTime cellDate = cur.Date;
                    bool isCurrentMonth = cellDate.Month == _currentGridMonth.Month;
                    bool isToday = cellDate == DateTime.Today;
                    bool isSelected = cellDate == _selectedCalendarDate.Date;
                    bool hasEvent = eventDates.Contains(cellDate);

                    var cellBorder = new Border
                    {
                        CornerRadius = new CornerRadius(8),
                        Width = 34,
                        Height = 30,
                        Margin = new Thickness(0, 2, 0, 2),
                        Background = isToday
                            ? new SolidColorBrush(Microsoft.UI.Colors.White)
                            : (isSelected
                                ? new SolidColorBrush(Windows.UI.Color.FromArgb(45, 255, 255, 255))
                                : new SolidColorBrush(Microsoft.UI.Colors.Transparent)),
                        HorizontalAlignment = HorizontalAlignment.Center
                    };

                    var dayText = new TextBlock
                    {
                        Text = cellDate.Day.ToString(),
                        FontSize = 13,
                        FontWeight = (isToday || isSelected) ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.Normal,
                        Foreground = isToday
                            ? new SolidColorBrush(Microsoft.UI.Colors.Black)
                            : (isCurrentMonth
                                ? new SolidColorBrush(Microsoft.UI.Colors.White)
                                : new SolidColorBrush(Windows.UI.Color.FromArgb(255, 80, 80, 80))),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = hasEvent ? new Thickness(0, 0, 0, 4) : new Thickness(0)
                    };

                    var inner = new Grid();
                    inner.Children.Add(dayText);

                    if (hasEvent)
                    {
                        var dot = new Microsoft.UI.Xaml.Shapes.Ellipse
                        {
                            Width = 4,
                            Height = 4,
                            Fill = isToday
                                ? new SolidColorBrush(Microsoft.UI.Colors.Black)
                                : new SolidColorBrush(Windows.UI.Color.FromArgb(255, 29, 185, 84)),
                            HorizontalAlignment = HorizontalAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Bottom,
                            Margin = new Thickness(0, 0, 0, 3)
                        };
                        inner.Children.Add(dot);
                    }

                    cellBorder.Child = inner;
                    cellBorder.PointerPressed += (s, args) =>
                    {
                        _selectedCalendarDate = cellDate;
                        _isCalendarGridView = false;
                        CalendarAgendaContainer.Visibility = Visibility.Visible;
                        CalendarGridView.Visibility = Visibility.Collapsed;
                        CalendarListViewBtn.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 38, 38, 38));
                        CalendarGridViewBtn.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                        ((FontIcon)CalendarListViewBtn.Content).Foreground = new SolidColorBrush(Microsoft.UI.Colors.White);
                        ((FontIcon)CalendarGridViewBtn.Content).Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 140, 140, 140));
                        RefreshCalendarUI();
                    };

                    Grid.SetRow(cellBorder, r);
                    Grid.SetColumn(cellBorder, c);
                    SingleMonthGrid.Children.Add(cellBorder);

                    cur = cur.AddDays(1);
                }
            }
        }

        // ====================================================================
        // 11. POMODORO MODULE (TIMER, SKIP, DYNAMIC SESSION DOTS, NOTIFICATION)
        // ====================================================================
        private void StartTimer_Click(object sender, RoutedEventArgs e)
        {
            if (_isTimerRunning)
            {
                _pomodoroTimer.Stop();
                _isTimerRunning = false;
                PomodoroPlayPauseIcon.Glyph = "\uE768";
            }
            else
            {
                if (_timeRemaining <= 0)
                {
                    _timeRemaining = _isBreakPhase ? 5 * 60 : 25 * 60;
                }
                _pomodoroTimer.Start();
                _isTimerRunning = true;
                PomodoroPlayPauseIcon.Glyph = "\uE769";
            }
            UpdateCollapsedState();
        }

        private void ResetTimer_Click(object sender, RoutedEventArgs e)
        {
            _pomodoroTimer.Stop();
            _isTimerRunning = false;
            _isBreakPhase = false;
            _timeRemaining = 25 * 60;
            TimerText.Text = "25:00";
            TimerStatus.Text = "FOCUS";
            TimerStatus.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 245, 166, 35));
            PomodoroPlayPauseIcon.Glyph = "\uE768";
            UpdateCollapsedState();
        }

        private void SkipTimer_Click(object sender, RoutedEventArgs e)
        {
            CompleteCurrentPomodoroPhase(notify: false);
        }

        private void PomodoroTimer_Tick(object sender, object e)
        {
            if (_timeRemaining > 0)
            {
                _timeRemaining--;
                int m = _timeRemaining / 60;
                int s = _timeRemaining % 60;
                TimerText.Text = $"{m:D2}:{s:D2}";
                UpdateCollapsedState();
            }
            else
            {
                CompleteCurrentPomodoroPhase(notify: true);
            }
        }

        private void CompleteCurrentPomodoroPhase(bool notify)
        {
            _pomodoroTimer.Stop();
            _isTimerRunning = false;
            PomodoroPlayPauseIcon.Glyph = "\uE768";

            if (!_isBreakPhase)
            {
                _completedPomodoros = (_completedPomodoros % 4) + 1;
                UpdatePomodoroDotsUI();

                _isBreakPhase = true;
                _timeRemaining = 5 * 60;
                TimerText.Text = "05:00";
                TimerStatus.Text = "BREAK";
                TimerStatus.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 29, 185, 84));

                if (notify)
                {
                    ShowNotificationBanner("POMODORO", "Focus Session Complete!", "Time for a 5-minute break.", "\uE916");
                }
            }
            else
            {
                _isBreakPhase = false;
                _timeRemaining = 25 * 60;
                TimerText.Text = "25:00";
                TimerStatus.Text = "FOCUS";
                TimerStatus.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 245, 166, 35));

                if (notify)
                {
                    ShowNotificationBanner("POMODORO", "Break Finished", "Ready to start your next 25-minute focus session.", "\uE916");
                }
            }
            UpdateCollapsedState();
        }

        private void UpdatePomodoroDotsUI()
        {
            Border[] dots = { PomoDot0, PomoDot1, PomoDot2, PomoDot3 };
            for (int i = 0; i < dots.Length; i++)
            {
                bool completed = i < _completedPomodoros;
                if (completed)
                {
                    dots[i].Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 245, 166, 35));
                    dots[i].BorderThickness = new Thickness(0);
                    dots[i].Child = new FontIcon
                    {
                        Glyph = "\uE73E",
                        FontSize = 14,
                        Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 17, 17, 17)),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                }
                else
                {
                    dots[i].Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                    dots[i].BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(51, 255, 255, 255));
                    dots[i].BorderThickness = new Thickness(2);
                    dots[i].Child = null;
                }
            }
        }

        // ====================================================================
        // 12. THE SHELF MODULE (THUMBNAIL PREVIEWS, DRAG-DROP, OPEN, REMOVE)
        // ====================================================================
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
                    }
                }
            }
            catch { }

            UpdateShelfSlotUI(0, ShelfSlot0);
            UpdateShelfSlotUI(1, ShelfSlot1);
            UpdateShelfSlotUI(2, ShelfSlot2);
            UpdateShelfSlotUI(3, ShelfSlot3);
        }

        private void SaveShelf()
        {
            try
            {
                File.WriteAllText(_shelfDataPath, JsonSerializer.Serialize(_shelfItems));
            }
            catch { }
        }

        private async void UpdateShelfSlotUI(int index, Border slot)
        {
            string path = _shelfItems[index];
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                _shelfItems[index] = null;
                slot.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 20, 20, 20));
                slot.Child = new StackPanel
                {
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Spacing = 4,
                    Children =
                    {
                        new FontIcon { Glyph = "\uE710", FontSize = 16, Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 85, 85, 85)) },
                        new TextBlock { Text = "Drop / Add", FontSize = 11, Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 85, 85, 85)) }
                    }
                };
                return;
            }

            string fileName = Path.GetFileName(path);
            var root = new Grid { CornerRadius = new CornerRadius(11) };

            // Thumbnail image preview
            var previewImage = new Image { Stretch = Stretch.UniformToFill };
            root.Children.Add(previewImage);

            // Bottom gradient label
            var bottomBar = new Border
            {
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(190, 10, 10, 10)),
                VerticalAlignment = VerticalAlignment.Bottom,
                Padding = new Thickness(6, 3, 6, 3),
                Child = new TextBlock
                {
                    Text = fileName,
                    Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
                    FontSize = 10.5,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxLines = 1
                }
            };
            root.Children.Add(bottomBar);

            // Top-right remove button
            var removeBtn = new Button
            {
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(180, 20, 20, 20)),
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(10),
                Width = 20,
                Height = 20,
                Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 4, 4, 0),
                Content = new FontIcon { Glyph = "\uE711", FontSize = 8, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White) }
            };
            removeBtn.Click += (s, e) =>
            {
                _shelfItems[index] = null;
                SaveShelf();
                UpdateShelfSlotUI(index, slot);
            };
            root.Children.Add(removeBtn);

            slot.Child = root;

            try
            {
                var file = await StorageFile.GetFileFromPathAsync(path);
                using var thumb = await file.GetThumbnailAsync(ThumbnailMode.SingleItem, 256, ThumbnailOptions.ResizeThumbnail);
                if (thumb != null)
                {
                    var bmp = new BitmapImage();
                    await bmp.SetSourceAsync(thumb);
                    previewImage.Source = bmp;
                }
            }
            catch { }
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
                    SaveShelf();
                    UpdateShelfSlotUI(index, border);
                }
            }
        }

        private async void ShelfSlot_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (sender is Border border && border.Tag is string tagStr && int.TryParse(tagStr, out int index))
            {
                if (!string.IsNullOrEmpty(_shelfItems[index]) && File.Exists(_shelfItems[index]))
                {
                    try
                    {
                        var file = await StorageFile.GetFileFromPathAsync(_shelfItems[index]);
                        await Launcher.LaunchFileAsync(file);
                    }
                    catch { }
                }
                else
                {
                    try
                    {
                        var picker = new FileOpenPicker();
                        InitializeWithWindow.Initialize(picker, _hwnd);
                        picker.FileTypeFilter.Add("*");
                        var file = await picker.PickSingleFileAsync();
                        if (file != null)
                        {
                            _shelfItems[index] = file.Path;
                            SaveShelf();
                            UpdateShelfSlotUI(index, border);
                        }
                    }
                    catch { }
                }
            }
        }
    }

    // ====================================================================
    // DATA MODELS
    // ====================================================================
    public class PersistedTaskItem
    {
        public string Id { get; set; }
        public string Title { get; set; }
        public string DueTimeText { get; set; }
        public DateTime CreatedAt { get; set; }
        public bool IsCompleted { get; set; }
        public bool Notified { get; set; }
    }

    public class TaskItem : INotifyPropertyChanged
    {
        public string Id { get; set; } = Guid.NewGuid().ToString();

        private string _title;
        public string Title
        {
            get => _title;
            set { _title = value; Notify(nameof(Title)); }
        }

        public string DueTimeText { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.Now;
        public bool Notified { get; set; }

        public string DisplayTime
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(DueTimeText)) return DueTimeText;
                TimeSpan age = DateTime.Now - CreatedAt;
                if (age.TotalMinutes < 1) return "now";
                if (age.TotalHours < 1) return $"{(int)age.TotalMinutes}m";
                if (age.TotalDays < 1) return $"{(int)age.TotalHours}h";
                return $"{(int)age.TotalDays}d";
            }
        }

        private bool _isCompleted;
        public bool IsCompleted
        {
            get => _isCompleted;
            set
            {
                _isCompleted = value;
                Notify(nameof(IsCompleted));
                Notify(nameof(StrikethroughVisibility));
                Notify(nameof(IncompleteVisibility));
                Notify(nameof(TitleBrush));
            }
        }

        public Visibility StrikethroughVisibility => _isCompleted ? Visibility.Visible : Visibility.Collapsed;
        public Visibility IncompleteVisibility => _isCompleted ? Visibility.Collapsed : Visibility.Visible;
        public SolidColorBrush TitleBrush => _isCompleted
            ? new SolidColorBrush(Windows.UI.Color.FromArgb(255, 119, 119, 119))
            : new SolidColorBrush(Microsoft.UI.Colors.White);

        public void RefreshRelativeTime() => Notify(nameof(DisplayTime));

        public event PropertyChangedEventHandler PropertyChanged;
        private void Notify(string prop) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
    }

    public class PersistedClipboardItem
    {
        public string Id { get; set; }
        public string Text { get; set; }
        public string SourceApp { get; set; }
        public string TimeString { get; set; }
        public bool IsPinned { get; set; }
        public bool IsMasked { get; set; }
    }

    public class ClipboardItem : INotifyPropertyChanged
    {
        public string Id { get; set; } = Guid.NewGuid().ToString();
        public string Text { get; set; } = "";
        public string SourceApp { get; set; } = "";
        public string TimeString { get; set; } = "";

        private bool _isPinned;
        public bool IsPinned
        {
            get => _isPinned;
            set
            {
                _isPinned = value;
                Notify(nameof(IsPinned));
                Notify(nameof(PinBackground));
                Notify(nameof(PinForeground));
            }
        }

        private bool _isMasked;
        public bool IsMasked
        {
            get => _isMasked;
            set
            {
                _isMasked = value;
                Notify(nameof(IsMasked));
                Notify(nameof(DisplayText));
            }
        }

        public string DisplayText => _isMasked ? "••••••••••••••••••••" : Text;

        public SolidColorBrush PinBackground => _isPinned
            ? new SolidColorBrush(Windows.UI.Color.FromArgb(255, 245, 166, 35))
            : new SolidColorBrush(Windows.UI.Color.FromArgb(255, 36, 36, 36));

        public SolidColorBrush PinForeground => _isPinned
            ? new SolidColorBrush(Windows.UI.Color.FromArgb(255, 17, 17, 17))
            : new SolidColorBrush(Windows.UI.Color.FromArgb(255, 170, 170, 170));

        public SolidColorBrush BadgeBrush { get; set; } = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 42, 42, 42));
        public string BadgeGlyph { get; set; } = "\uE8C8";

        public void ComputeVisuals()
        {
            string t = Text?.Trim() ?? "";
            // Detect Hex color (#RRGGBB)
            var hexMatch = Regex.Match(t, @"^#([0-9A-Fa-f]{6})$");
            if (hexMatch.Success)
            {
                string hex = hexMatch.Groups[1].Value;
                byte r = Convert.ToByte(hex.Substring(0, 2), 16);
                byte g = Convert.ToByte(hex.Substring(2, 2), 16);
                byte b = Convert.ToByte(hex.Substring(4, 2), 16);
                BadgeBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, r, g, b));
                BadgeGlyph = "";
                return;
            }

            if (t.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || t.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                BadgeBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 37, 99, 235));
                BadgeGlyph = "\uE71B"; // Link icon
                return;
            }

            if (t.Contains("=") || t.Contains("{") || t.Contains("function") || t.Contains("public "))
            {
                BadgeBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 14, 116, 144));
                BadgeGlyph = "\uE943"; // Code icon
                return;
            }

            BadgeBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 45, 45, 45));
            BadgeGlyph = "\uE8C8";
        }

        public event PropertyChangedEventHandler PropertyChanged;
        private void Notify(string prop) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
    }

    public class PersistedCalendarEvent
    {
        public string Id { get; set; }
        public DateTime Date { get; set; }
        public string Title { get; set; }
        public string TimeText { get; set; }
        public string MeetingUrl { get; set; }
    }

    public class CalendarEventItem
    {
        public string Id { get; set; }
        public string Title { get; set; }
        public string TimeText { get; set; }
        public string MeetingUrl { get; set; }
        public SolidColorBrush ColorBrush { get; set; }
        public string TagText { get; set; }
        public Visibility TagVisibility => string.IsNullOrEmpty(TagText) ? Visibility.Collapsed : Visibility.Visible;
    }

    public class RelayCommand : System.Windows.Input.ICommand
    {
        private readonly Action<object> _execute;
        public RelayCommand(Action<object> execute) => _execute = execute;
        public bool CanExecute(object parameter) => true;
        public event EventHandler CanExecuteChanged { add { } remove { } }
        public void Execute(object parameter) => _execute(parameter);
    }
}
