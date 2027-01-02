using System;
using System.IO;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using IslandOS.UI.Accessibility;
using IslandOS.UI.Controls;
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
        private readonly GlobalHotkeyManager _hotkeyManager = new GlobalHotkeyManager(logger: Program.WriteAppLog);
        private readonly HotkeyCaptureHook _hotkeyCaptureHook;
        private bool _hotkeySettingsLoaded;
        private HotkeyAction? _capturingHotkeyAction;
        private string _hotkeyStatusBannerMessage;
        private readonly Dictionary<HotkeyAction, HotkeyRowControls> _hotkeyRowControls = new Dictionary<HotkeyAction, HotkeyRowControls>();

        private sealed class HotkeyRowControls
        {
            public ToggleSwitch EnabledToggle { get; init; }
            public Button CaptureButton { get; init; }
            public Border ConflictBadge { get; init; }
            public TextBlock ConflictBadgeText { get; init; }
        }

        // Timers (active-only & one-shot event debounce scheduling)
        private DispatcherTimer _pomodoroTimer;
        private DispatcherTimer _systemMetricsTimer;
        private DispatcherTimer _mediaTimelineTimer;
        private DispatcherTimer _minuteClockTimer;
        private DispatcherTimer _postCollapseHygieneTimer;
        private DispatcherTimer _voiceIdleUnloadTimer;
        private DispatcherTimer _hoverExpandDwellTimer;
        private DispatcherTimer _dragExpandDwellTimer;
        private readonly ShelfDragDwellCoordinator _shelfDragDwellCoordinator = new ShelfDragDwellCoordinator();
        private DispatcherTimer _hoverCollapseDelayTimer;
        private DispatcherTimer _moreTabsHoverCloseTimer;
        private DispatcherTimer _clipboardSearchDebounceTimer;
        private DispatcherTimer _displayChangeDebounceTimer;
        private DisplayAreaWatcher _displayAreaWatcher;
        private MemoryPressureMonitor _memoryPressureMonitor;
        private bool _isMemoryPressureMonitoringActive;
        private IntPtr _expandedForegroundHook = IntPtr.Zero;
        private WinEventDelegate _expandedForegroundWinEventProc;
        private readonly IslandTopMostCoordinator _topMostCoordinator = new IslandTopMostCoordinator();
        private IntPtr _topMostForegroundHook = IntPtr.Zero;
        private WinEventDelegate _topMostForegroundWinEventProc;
        private bool _expandedEscapeRawInputRegistered;
        private bool _systemNotificationListenerSubscribed;
        private bool _systemNotificationCheckInFlight;
        private bool _systemNotificationCheckPending;

        // Pomodoro / Focus State (User Customizable!)
        private int _customFocusMinutes = 25;
        private int _customBreakMinutes = 5;
        private int _timeRemaining = 25 * 60;
        private int _currentPhaseTotalSeconds = 25 * 60;
        private bool _isTimerRunning = false;
        private bool _isBreakPhase = false;
        private int _completedPomodoros = 0;

        // Window Geometry & Physics State (Logical DIPs)
        private double _currentWidth = 138;
        private double _currentHeight = 42;
        private double _targetWidth = 138;
        private double _targetHeight = 42;
        private double _currentRadius = IslandLayoutMath.CollapsedPillCornerRadiusDip;
        private double _targetRadius = IslandLayoutMath.CollapsedPillCornerRadiusDip;
        private int _screenWidth = 1920;
        private int _screenHeight = 1080;

        // Physical Window Bounds Cache (screen rect of the visible pill, used for cursor hit-testing)
        private int _windowX = 0;
        private int _windowY = 8;
        private int _windowW = 138;
        private int _windowH = 42;

        // Fixed-size canvas window (resized only on startup / DPI change -> no per-frame swapchain resize).
        // Reserves transparent margins around the max expanded shell (516x455) so CompositionDropShadow never clips during spring overshoot.
        private const double CanvasLogicalW = 600;
        private const double CanvasLogicalH = 520;
        private double _dpiScale = 1.0;
        private double _shellTopInsetDip = IslandLayoutMath.MaxShadowTopInsetDip;
        private int _canvasX, _canvasY, _canvasW, _canvasH;
        private int _screenX = 0, _screenY = 0;
        private string _targetMonitorId = string.Empty;
        private string _activeMonitorId = string.Empty;
        private bool _isUpdatingMonitorList = false;
        private bool _isPlacingWindow = false;
        private IReadOnlyList<DisplayMonitorInfo> _dragMonitors;

        // GPU-composited clip geometry (attached to ShellClipContainer) and ambient DropShadow (hosted in ShellShadowHost)
        private Visual _shellVisual;
        private CompositionRoundedRectangleGeometry _shellClipGeometry;
        private CompositionPathGeometry _shellPathClipGeometry;
        private CompositionGeometricClip _shellClip;
        private SpriteVisual _shellShadowVisual;
        private DropShadow _shellDropShadow;
        private ShapeVisual _shellShadowMaskVisual;
        private CompositionSpriteShape _shellShadowMaskShape;
        private CompositionColorBrush _shellShadowMaskFillBrush;
        private CompositionVisualSurface _shellShadowMaskSurface;
        private CompositionSurfaceBrush _shellShadowMaskBrush;
        private BezelNotchPathBuilder _bezelNotchPathBuilder;
        private LinearGradientBrush _obsidianShellFillBrush;
        private PillClipBounds _lastClipBounds;
        private bool _hasAppliedPillClip = false;
        private InputNonClientPointerSource _nonClientInputSource;
        private PassthroughRegionRect[] _lastPassthroughRects;
        private bool _hasAppliedPassthroughState = false;
        private bool _isPopupInputOverrideActive = false;

        /// <summary>
        /// Transparent DirectComposition SystemBackdrop that clears the window backdrop to
        /// fully transparent alpha so only the GPU-clipped pill renders opaque pixels.
        /// </summary>
        internal sealed partial class TransparentDirectCompositionBackdrop : SystemBackdrop
        {
            [StructLayout(LayoutKind.Sequential)]
            private struct DispatcherQueueOptions
            {
                internal int dwSize;
                internal int threadType;
                internal int apartmentType;
            }

            [DllImport("CoreMessaging.dll")]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            private static extern int CreateDispatcherQueueController(
                DispatcherQueueOptions options,
                [MarshalAs(UnmanagedType.IUnknown)] out object dispatcherQueueController);

            private readonly Dictionary<ICompositionSupportsSystemBackdrop, Windows.UI.Composition.CompositionColorBrush> _brushes = new();
            private Windows.UI.Composition.Compositor _compositor;
            private object _dispatcherQueueController;

            private void EnsureWindowsSystemDispatcherQueue()
            {
                if (Windows.System.DispatcherQueue.GetForCurrentThread() != null || _dispatcherQueueController != null)
                {
                    return;
                }

                var options = new DispatcherQueueOptions
                {
                    dwSize = Marshal.SizeOf<DispatcherQueueOptions>(),
                    threadType = 2, // DQTYPE_THREAD_CURRENT
                    apartmentType = 2 // DQTAT_COM_STA
                };

                CreateDispatcherQueueController(options, out _dispatcherQueueController);
            }

            protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop connectedTarget, XamlRoot xamlRoot)
            {
                base.OnTargetConnected(connectedTarget, xamlRoot);
                if (connectedTarget == null) return;

                EnsureWindowsSystemDispatcherQueue();
                _compositor ??= new Windows.UI.Composition.Compositor();
                var brush = _compositor.CreateColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));
                connectedTarget.SystemBackdrop = brush;
                _brushes[connectedTarget] = brush;
            }

            protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop disconnectedTarget)
            {
                if (disconnectedTarget != null)
                {
                    disconnectedTarget.SystemBackdrop = null;
                    if (_brushes.Remove(disconnectedTarget, out var brush))
                    {
                        brush.Dispose();
                    }

                    if (_brushes.Count == 0 && _compositor != null)
                    {
                        _compositor.Dispose();
                        _compositor = null;
                    }
                }

                base.OnTargetDisconnected(disconnectedTarget);
            }
        }

        // Position Drag & Lock State
        private bool _isPositionLocked = true;
        private double _customOffsetX = 0; // Logical DIP offset from horizontal center
        private double _customOffsetY = 8; // Logical DIP Y from top of monitor
        private bool _isDraggingWindow = false;
        private POINT _dragStartCursor;
        private int _dragStartCanvasX, _dragStartCanvasY;
        private double _dragMovedDistance = 0;
        private bool _suppressNextCollapsedClick = false;

        // Vsync-driven spring animation state (frame-rate independent, tuned separately for open vs close)
        private bool _isAnimating = false;
        private readonly Stopwatch _animClock = new Stopwatch();
        private double _lastFrameMs = 0;
        private double _velW = 0, _velH = 0, _velR = 0;
        private double _activeStiffness = 390.0;
        private double _activeDamping = 35.0;
        private const double OpenSpringStiffness = 390.0;
        private const double OpenSpringDamping = 35.0;  // Smooth, silky organic open (~0.88 damping ratio)
        private const double CloseSpringStiffness = 460.0;
        private const double CloseSpringDamping = 43.0; // Critically damped close (zero awkward bounce)
        private int _contentTransitionVersion = 0;

        // Collapsed layers + static idle clock with on-demand Oladizz/metrics/battery peek + live HUDs
        private readonly Dictionary<FrameworkElement, bool> _layerShown = new Dictionary<FrameworkElement, bool>();
        private readonly Dictionary<FrameworkElement, CachedLayerAnimation> _layerAnimations = new Dictionary<FrameworkElement, CachedLayerAnimation>();
        private FrameworkElement[] _collapsedLayers;
        private DispatcherCueTimer _ephemeralCueTimer;
        private EphemeralCueCoordinator _cueCoordinator;
        private FrameworkElement _currentIdleSlide;
        private bool _isIdlePeekActive;
        private bool _wasWifiConnected = false;
        private string _lastWifiSsid = null;
        private bool _wasEthernetConnected = false;
        private string _lastEthernetName = "";
        private long _lastEthernetSpeedMbps = 0;
        private WaveformGroup _activeWaveformGroup = WaveformGroup.None;
        private int _waveformGeneration = 0;
        private WaveBarAnimator[] _collapsedWaveAnimators;
        private WaveBarAnimator[] _expandedWaveAnimators;

        private sealed class DispatcherCueTimer : IEphemeralCueTimer
        {
            private readonly DispatcherTimer _timer = new DispatcherTimer();

            public DispatcherCueTimer()
            {
                _timer.Tick += OnTimerTick;
            }

            public event EventHandler Tick;

            public void Start(TimeSpan interval)
            {
                _timer.Stop();
                _timer.Interval = interval;
                _timer.Start();
            }

            public void Stop()
            {
                _timer.Stop();
            }

            private void OnTimerTick(object sender, object e)
            {
                Tick?.Invoke(this, EventArgs.Empty);
            }
        }

        private sealed class CachedLayerAnimation
        {
            private readonly Dictionary<FrameworkElement, bool> _layerShownMap;

            public CachedLayerAnimation(FrameworkElement target, Dictionary<FrameworkElement, bool> layerShownMap)
            {
                Target = target;
                _layerShownMap = layerShownMap;

                if (target.RenderTransform is TranslateTransform existingTransform)
                {
                    Transform = existingTransform;
                }
                else
                {
                    Transform = new TranslateTransform();
                    target.RenderTransform = Transform;
                }

                EaseOut = new CubicEase { EasingMode = EasingMode.EaseOut };
                ShowSlideEase = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.25 };

                FadeAnimation = new DoubleAnimation { EasingFunction = EaseOut };
                Storyboard.SetTarget(FadeAnimation, target);
                Storyboard.SetTargetProperty(FadeAnimation, "Opacity");

                SlideAnimation = new DoubleAnimation { EasingFunction = EaseOut };
                Storyboard.SetTarget(SlideAnimation, Transform);
                Storyboard.SetTargetProperty(SlideAnimation, "Y");

                Storyboard = new Storyboard();
                Storyboard.Children.Add(FadeAnimation);
                Storyboard.Children.Add(SlideAnimation);
                Storyboard.Completed += OnCompleted;
            }

            public FrameworkElement Target { get; }
            public TranslateTransform Transform { get; }
            public Storyboard Storyboard { get; }
            public DoubleAnimation FadeAnimation { get; }
            public DoubleAnimation SlideAnimation { get; }
            public CubicEase EaseOut { get; }
            public BackEase ShowSlideEase { get; }

            private void OnCompleted(object sender, object e)
            {
                if (_layerShownMap.TryGetValue(Target, out bool nowShown) && !nowShown)
                {
                    Target.Visibility = Visibility.Collapsed;
                }
            }
        }

        private sealed record NotificationCuePayload(
            string AppName,
            string Title,
            string Body,
            string Glyph,
            string TargetTab,
            NotificationBannerAction Action,
            Windows.UI.Color? SwatchColor);

        private sealed record OsdCuePayload(
            string Mode,
            int Percent,
            bool IsMuted);

        private sealed record DeviceAlertCuePayload(
            string Title,
            string Subtitle,
            string Glyph,
            Windows.UI.Color Accent,
            string TargetTab);

        private sealed record BatteryCuePayload(
            string StateLabel,
            string BatteryText);

        private sealed record ClipboardChipCuePayload(bool IsImage, int BatchCount = 1);

        private sealed record ScreenshotCuePayload(
            string FilePath,
            ScreenshotCueSource Source,
            Windows.Graphics.Imaging.SoftwareBitmap ThumbnailBitmap,
            Task<string> PendingFilePathTask,
            long Generation);

        // System Metrics, Volume, Brightness, Bluetooth & Caps Lock HUD State
        private readonly SystemMetricsCollector _metricsCollector = new SystemMetricsCollector();
        private bool _showSystemHuds = true;
        private bool _ramAlertEnabled = true;
        private int _ramAlertThreshold = 80;
        private bool _showIdleMetrics = true;
        private bool _isLoadingSettings = false;
        private bool _isUiInitialized = false;

        private bool _isOsdHudActive = false;
        private string _activeOsdMode = ""; // "Volume" or "Brightness"

        private bool _isDeviceAlertActive = false;
        private string _deviceAlertTargetTab = "System";

        private int _lastVolumePercent = -1;
        private bool _lastVolumeMuted = false;
        private bool _lastMicMuted = false;
        private bool _micMuteInitialized = false;
        private string _cachedAudioDeviceName = "";
        private bool _audioOutputDeviceInitialized = false;
        private bool _suppressVolumeSlider = false;
        private int _lastBrightnessPercent = -1;
        private int _lastConfirmedBrightnessPercent = -1;
        private int _brightnessProbeInFlight = 0;
        private bool _suppressBrightnessSlider = false;
        private BrightnessWriteCoalescer _brightnessCoalescer;
        private bool _suppressOsdSlider = false;
        private bool _lastCapsLockState = false;
        private bool _capsLockInitialized = false;
        private bool _lastNumLockState = false;
        private bool _numLockInitialized = false;
        private readonly InputStateCueTracker _inputCueTracker = new InputStateCueTracker();
        private int _passwordCheckGeneration = 0;

        // OS Callback Handles & Subscription State
        private IntPtr _brightnessNotifyHandle = IntPtr.Zero;
        private IntPtr _usbNotifyHandle = IntPtr.Zero;
        private PrivacyIndicatorMonitor _privacyMonitor;
        private PrivacyUsageState _privacyUsageState = PrivacyUsageState.None;
        private readonly DeviceAlertDeduplicator _deviceAlertDeduplicator = new DeviceAlertDeduplicator();
        private int _deviceAlertCoalesceVersion = 0;
        private bool _isCapsLockMonitoringActive = false;
        private bool _capsLockEventSubscribed = false;
        private readonly HardwareMonitorLifecycleController _hardwareMonitorLifecycle = new HardwareMonitorLifecycleController();
        private bool _hardwareMonitorsDisposed => _hardwareMonitorLifecycle.IsDisposed;
        private EventHandler<object> _batteryStatusChangedHandler;
        private EventHandler<object> _batteryChargeChangedHandler;
        private EventHandler<object> _powerSupplyStatusChangedHandler;
        private EventHandler<object> _energySaverStatusChangedHandler;
        private Windows.Networking.Connectivity.NetworkStatusChangedEventHandler _networkStatusChangedHandler;
        private readonly NetworkStatusDebouncer _wifiStatusDebouncer = new NetworkStatusDebouncer();

        // Reusable Status Brushes (avoid per-tick SolidColorBrush allocations)
        private readonly Dictionary<uint, SolidColorBrush> _brushCache = new Dictionary<uint, SolidColorBrush>();
        private readonly Dictionary<uint, LinearGradientBrush> _gradientBrushCache = new Dictionary<uint, LinearGradientBrush>();
        private readonly Dictionary<uint, LinearGradientBrush> _bevelBorderBrushCache = new Dictionary<uint, LinearGradientBrush>();
        private readonly DeferredExpandedStyleGate _expandedStyleGate = new DeferredExpandedStyleGate();
        private bool _deferredStartupStarted = false;
        private bool _mediaHistoryUiDirty = false;
        private int _mediaHistoryRenderGeneration = 0;
        private readonly SystemMetricsRefreshGate _systemMetricsRefreshGate = new SystemMetricsRefreshGate();
        private long _lastCollapsedTick = 0;
        private long _lastVoiceActiveTick = 0;

        private string _preferredMusicApp = "Spotify";
        private bool _isLaunchingMusicApp = false;
        private string _mediaHistoryPath = "";
        private string _mediaArtDir = "";
        private string _activeMediaArtPath = "";
        private int _mediaArtPruneInFlight = 0;
        private readonly List<MediaHistoryItem> _mediaHistory = new List<MediaHistoryItem>();

        private IReadOnlyList<string> _cachedBluetoothDevices = Array.Empty<string>();

        private bool _isRamHigh = false;
        private int _latestRamPercent = 0;
        private int _latestCpuPercent = 0;
        private readonly RamAlertHysteresisPolicy _ramAlertHysteresisPolicy = new RamAlertHysteresisPolicy();

        // Cached idle-control state for dirty checks
        private string _lastCollapsedTimeText;
        private int _lastMetricsSlideRamPercent = -1;
        private int _lastMetricsSlideRamBand = -1;

        // Cached UI-thread SolidColorBrush instances (initialized on UI thread in constructor)
        private SolidColorBrush _brushRamCritical;
        private SolidColorBrush _brushRamWarning;
        private SolidColorBrush _brushRamNormal;
        private SolidColorBrush _brushRamCriticalBorderWarn;
        private SolidColorBrush _brushRamCriticalBorderNormal;
        private SolidColorBrush _brushRamWarningBorder;
        private SolidColorBrush _brushRamNormalBorder;
        private SolidColorBrush _brushMetricsNormal;
        private SolidColorBrush _brushCollapsedRamBgCritical;
        private SolidColorBrush _brushCollapsedRamBgWarning;
        private SolidColorBrush _brushCollapsedRamTextCritical;
        private SolidColorBrush _brushCollapsedRamTextWarning;
        private SolidColorBrush _brushStatusConnectedGreen;
        private SolidColorBrush _brushStatusInactive;
        private SolidColorBrush _brushSkyBlue;
        private SolidColorBrush _brushBluetoothActive;
        private SolidColorBrush _brushMicMutedText;
        private SolidColorBrush _brushMicOnText;
        private SolidColorBrush _brushBatteryCharging;
        private SolidColorBrush _brushBatteryLow;
        private SolidColorBrush _brushDataGuardOnBg;
        private SolidColorBrush _brushDataGuardOnText;
        private SolidColorBrush _brushDataGuardBusyBg;
        private SolidColorBrush _brushDataGuardBusyText;
        private SolidColorBrush _brushDataGuardOffBg;
        private SolidColorBrush _brushDataGuardOffText;
        private SolidColorBrush _brushDataGuardErrorBg;
        private SolidColorBrush _brushDataGuardErrorText;
        private SolidColorBrush _brushDataGuardStatusOn;

        // Data Guard State
        private DataGuardStore _dataGuardStore;
        private DataGuardController _dataGuardController;
        private DataGuardSettings _dataGuardSettings = new();
        private List<DataGuardAppEntry> _dataGuardAllApps = new();
        private ObservableCollection<DataGuardAppEntry> _dataGuardVisibleApps = new();
        private readonly ObservableCollection<DataGuardBlockedEvent> _dataGuardBlockedApps = new();
        private bool _isPollingDataGuardBlocked = false;
        private bool _wasDataGuardEnabled = false;
        private bool _isUpdatingDataGuardToggle = false;
        private int? _pendingDataGuardFocusIndex = null;
        private FocusState? _pendingDataGuardFocusState = null;
        private bool _pendingDataGuardFocusRemoveButton = false;
        private FocusState? _dataGuardMasterTogglePendingFocus = null;
        private CancellationTokenSource _dataGuardRefreshCts;
        private long _dataGuardRefreshSequence;
        private bool _dataGuardSettingsModifiedByUser = false;

        // Wi-Fi Session Data Usage State
        private readonly WifiSessionTracker _wifiSessionTracker = new WifiSessionTracker();
        private readonly ObservableCollection<WifiSessionAppUsage> _wifiSessionApps = new();
        private string _wifiSessionDataPath;
        private bool _isDataGuardWifiView = false;
        private bool _isSamplingWifiSession = false;
        private bool _wifiSessionSamplePending = false;
        private bool _wifiSessionPendingRefreshApps = false;
        private bool _isCurrentWifiMetered = false;
        private string _currentWifiMeteredSsid = "";
        private string _dismissedMeteredSsid = "";
        private string _notifiedMeteredSsid = "";

        // Screen Recorder State (Phase 1)
        private ScreenRecorderController _recorderController;
        private readonly RecorderCameraCoordinator _cameraOverlayCoordinator = new RecorderCameraCoordinator();
        private CameraOverlayWindow _cameraOverlay => _cameraOverlayCoordinator.ActiveOverlay as CameraOverlayWindow;
        private ColorPickerOverlaySession _activeColorPickerSession;
        private bool _isColorPickerLaunching;
        private DispatcherTimer _recorderTimer;
        private List<CapturableWindowInfo> _capturableWindows = new();
        private IntPtr _selectedCaptureHwnd = IntPtr.Zero;
        private CancellationTokenSource _capturableWindowsRefreshCts;
        private long _capturableWindowsRefreshVersion;
        private bool _isStartingRecording = false;
        private bool _isRecordingActive = false;
        private bool _isStoppingRecording = false;
        private bool _recDotPulseOn = true;

        // Auto-Updater State
        private AppUpdateService _appUpdateService;
        private bool _autoUpdateEnabled = true;
        private bool _updateReadyToInstall = false;
        private bool _updateBannerShown = false;

        // Unified Downloads Watcher & Collapsed Progress Ring State
        private DownloadsWatcherService _downloadsWatcherService;
        private UnifiedDownloadFeed _unifiedDownloadFeed;
        private UnifiedDownloadSnapshot _latestDownloadSnapshot = UnifiedDownloadSnapshot.Idle;
        private UnifiedDownloadItem _pendingDownloadFlyoutItem;
        private UnifiedDownloadItem _capturedDownloadFlyoutItem;
        private long _downloadFlyoutGeneration;
        private bool _watchDownloadsFolder = true;

        // Event-driven Screenshot Cue Monitor & Collapsed Thumbnail Pill State
        private ScreenshotCueMonitor _screenshotCueMonitor;
        private readonly ScreenshotCueDeduplicator _screenshotCueDeduplicator = new ScreenshotCueDeduplicator();
        private bool _isScreenshotCueActive = false;
        private string _activeScreenshotFilePath;
        private Task<string> _pendingScreenshotPersistTask;
        private long _screenshotCueGeneration = 0;
        private SoftwareBitmapSource _screenshotCueThumbnailSource;

        // Telegram TinyASR Voice Typing, Captions & Siri-like Assistant State
        private TinyAsrService _tinyAsrService;
        private ExternalTextFocusMonitor _externalTextFocusMonitor;
        private BackgroundTrayTransitionMonitor _backgroundTrayMonitor;
        private readonly HashSet<string> _mutedBackgroundTrayApps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private DispatcherTimer _voicePollTimer;
        private DispatcherTimer _micMeterTimer;
        private VoiceTriggerMode _voiceTriggerMode = VoiceTriggerMode.HotkeyOnly;
        private bool _isVoiceListeningActive = false;
        private long _voiceSessionGeneration = 0;
        private Task _pendingVoiceStopTask = null;
        private bool _voiceNoiseCancellationEnabled = true;
        private VoiceProfileStore _voiceProfileStore;
        private VoiceProfile _voiceProfile = VoiceProfile.CreateDefault();
        private long _moreTabsFlyoutClosedTick = 0;
        private bool _moreTabsOpenedByHover = false;
        private DispatcherTimer _moreTabsHoverOpenTimer;
        private bool _isMicTestRecording = false;
        private DateTime _micTestDeadlineUtc = DateTime.MinValue;
        private double _micWavePhase = 0.0;
        private bool _isExternalTextFocused = false;
        private string _selectedMicDeviceId = string.Empty;
        private bool _isUpdatingMicDeviceCombos = false;
        private List<AudioVolumeController.AudioCaptureDeviceInfo> _cachedMicDevices = new List<AudioVolumeController.AudioCaptureDeviceInfo>();
        private WindowsSpellCheckProvider _spellCheckProvider;
        private AndroidAutocorrectEngine _autocorrectEngine;
        private AutocorrectKeyboardHook _autocorrectHook;
        private DispatcherTimer _autocorrectSuggestionHideTimer;
        private bool _autocorrectEnabled = true;
        private bool _autocorrectShowSuggestions = true;
        private bool _autocorrectAutoCapitalize = true;
        private bool _autocorrectDoubleSpacePeriod = true;
        private bool _autocorrectSkipCodeApps = true;
        private List<string> _autocorrectIgnoredWords = new List<string>();
        private Dictionary<string, string> _autocorrectLearnedPairs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private LiveTextOverlaySession _activeLiveTextSession;
        private bool _isLiveTextLaunching;
        private bool _autocorrectBarVisible = false;
        private int _autocorrectFixesCount = 0;
        private IntPtr _lastAutoTriggeredHwnd = IntPtr.Zero;
        private string _assistantTranscriptBuffer = "";
        private string _lastVoiceTranscript = "";
        private CommandBarEvaluation _lastCommandEvaluation = CommandBarEvaluation.Empty;
        private DispatcherTimer _commandFeedbackTimer;
        private bool _isCommandFeedbackShowing = false;
        private bool _isTopCommandResultRowRealized = false;
        private bool _isTopCommandBarManualOpen = false;
        private DispatcherTimer _micTestBannerDismissTimer;

        // Adaptive Top Edge Line & Focus UI State
        private CollapsedShellStyle _collapsedShellStyle = CollapsedShellStyle.FloatingPill;
        private bool _focusUiMode = false;
        private bool _topLineIsWhite = true;
        private DispatcherTimer _topLineContrastTimer;
        private WinEventDelegate _topLineWinEventProc;
        private IntPtr _topLineForegroundHook = IntPtr.Zero;
        private IntPtr _topLineMoveSizeHook = IntPtr.Zero;
        private bool _isTopLineContrastMonitoringActive = false;
        private readonly TopLineContrastSampleGate _topLineContrastSampleGate = new TopLineContrastSampleGate();

        // Expansion, Focus & Interaction State
        private readonly IslandFocusCoordinator _focusCoordinator = new IslandFocusCoordinator();
        private readonly HoverIntentCoordinator _hoverIntentCoordinator = new HoverIntentCoordinator();
        private readonly Windows.UI.ViewManagement.UISettings _uiSettings = new Windows.UI.ViewManagement.UISettings();
        private string _lastSelectedTabTag;
        private int _tabPanelTransitionVersion;
        private FrameworkElement _activeVisiblePanel;
        private FrameworkElement _outgoingFadingPanel;
        private readonly Dictionary<string, double> _cachedExpandedTabHeights = new(StringComparer.Ordinal);
        private readonly HashSet<FrameworkElement> _trackedTabPanelSizeChanged = new();
        private bool _pendingExpandedResizeAfterTabFade;
        private bool _isSwitchingTab;
        private bool _expandedHeightSyncQueued;
        private bool _navIndicatorResyncQueued;
        private bool _navIndicatorPendingAnimate;
        private bool _navIndicatorLayoutHooked;
        private bool _navIndicatorFallbackQueued;
        private bool _hasPositionedNavIndicator;
        private double _lastNavIndicatorWidth = 30.0;
        private int _navIndicatorAnimVersion;
        private bool _effectiveFoldOverflowTabs = false;
        private bool? _lastRenderedVolumeMuted;
        private bool? _lastRenderedMicMuted;
        private bool _recorderVisualsInitialized;
        private bool _lastRecMicEnabled;
        private bool _lastRecNcEnabled;
        private bool _lastRecSysAudioEnabled;
        private bool _lastRecCamEnabled;
        private bool _lastRecCcEnabled;
        private readonly DesktopUtilityController _desktopUtilityController = new DesktopUtilityController();
        private string _lastDesktopUtilityStatusMessage = "";
        private readonly DeferredTabPanelCoordinator _tabPanelCoordinator = new DeferredTabPanelCoordinator();
        private bool _suppressTextInputBlurDemote = false;
        private FormValidationPresenter _formValidationPresenter;
        private bool _isExpanded = false;
        private bool _isHidden = false;
        private bool _expandOnClick = true;
        private bool _switchTabsOnHover = false;
        private bool _alwaysShowInAltTab = false;
        private bool _autoNotificationExpand = true;
        private bool _muteStatusAnnouncements = false;
        private AccessibilityAnnouncer _accessibilityAnnouncer;
        private bool _isRamCritical = false;
        private string _lastAnnouncedShelfStatus;
        private string _lastAnnouncedTimerStatus;
        private string _lastAnnouncedDataGuardStatus;
        private string _lastAnnouncedUpdateStatus;
        private bool _internalAlertsEnabled = true;
        private bool _isDraggingFromShelf = false;
        private ShelfCardItem _activeShelfContextItem;
        private bool _shelfActionInProgress = false;
        private string _activeTab = "Media";
        private long _lastExpandTick = 0;
        private DispatcherTimer _hoverTabSwitchTimer;
        private readonly TabHoverSwitchCoordinator _tabHoverCoordinator = new TabHoverSwitchCoordinator();
        private string _pendingHoverTabTag;
        private bool _isKeyboardNavigatingTopNav = false;

        // Notification Banner State
        private bool _isNotificationShowing = false;
        private string _notificationTargetTab = null;
        private NotificationBannerAction _notificationAction = null;
        private bool _isClipboardChipActive = false;
        private int _clipboardChipBatchCount = 0;
        private HashSet<uint> _seenSystemNotificationIds = new HashSet<uint>();
        private bool _systemNotificationsInitialized = false;
        private bool _systemNotificationAccessGranted = false;

        // Battery State
        private bool _isBatteryAlertActive = false;
        private readonly BatteryCuePolicy _batteryCuePolicy = new BatteryCuePolicy();
        private bool _isLowBatteryBadgeVisible = false;
        private int _latestBatteryPercent = 100;
        private bool _batteryVisualsInitialized = false;
        private int _lastRenderedBatteryPercent = -1;
        private string _lastBatteryStateLabel = "Battery";
        private string _lastBatteryPercentText = "100%";
        private Windows.System.Power.BatteryStatus _lastRenderedBatteryStatus;
        private Windows.System.Power.PowerSupplyStatus _lastRenderedPowerSupplyStatus;
        private Windows.System.Power.EnergySaverStatus _lastRenderedEnergySaverStatus;

        private bool IsMediaPanelVisible => !_isHidden && _isExpanded && _activeTab == "Media";
        private bool IsTasksPanelVisible => !_isHidden && _isExpanded && _activeTab == "Tasks";

        // Media State
        private GlobalSystemMediaTransportControlsSessionManager _smtcManager;
        private GlobalSystemMediaTransportControlsSession _currentSession;
        private bool _isMediaActive = false;
        private bool _isMediaPlaying = false;
        private string _lastMediaTrackKey = "";
        private string _loadedArtTrackKey = "";
        private int _mediaUpdateVersion = 0;
        private Random _rnd = new Random();

        // Data Persistence Paths & Async Store
        private readonly AsyncJsonStore _jsonStore = new AsyncJsonStore();
        private readonly LazyStoreHydrationCoordinator _storeHydration = new LazyStoreHydrationCoordinator();
        private string _appDataDir;
        private string _localAppDataDir;
        private string _clipboardImagesDir;
        private string _shelfDataPath;
        private string _settingsDataPath;
        private string _tasksDataPath;
        private string _clipboardDataPath;
        private string _legacyClipboardDataPath;
        private string _calendarDataPath;
        private bool _settingsModifiedByUser = false;
        private bool _tasksModifiedByUser = false;
        private bool _clipboardModifiedByUser = false;
        private bool _calendarModifiedByUser = false;
        private bool _shelfModifiedByUser = false;
        private bool _mediaHistoryModifiedByUser = false;
        private bool _isExiting = false;
        private bool _isLaunchingUpdate = false;
        private bool _shutdownResourcesDisposed = false;

        // Clipboard & Button Depth/Noise State
        private readonly ClipboardSequenceTracker _clipboardSequenceTracker = new ClipboardSequenceTracker();
        private bool _clipboardFormatListenerRegistered = false;
        private bool _isSettingClipboardInternally = false;
        private bool _clipboardCaptureInFlight = false;
        private bool _clipboardCapturePending = false;
        private bool _clipboardContentChangedSubscribed = false;
        private byte[] _tactileClickWav;
        private readonly WeakObjectTracker<Button> _styledButtons = new WeakObjectTracker<Button>();

        // Collections
        private readonly ShelfCollectionController<ShelfCardItem> _shelfController = new ShelfCollectionController<ShelfCardItem>(
            path => ShelfCardItem.CreateFile(path),
            () => ShelfCardItem.CreateAddTile());
        private readonly ShelfThumbnailLoader<BitmapImage> _shelfThumbnailLoader = new ShelfThumbnailLoader<BitmapImage>(maxConcurrency: 4, cacheCapacity: 64);
        private readonly Dictionary<UIElement, ShelfCardItem> _realizedShelfElements = new Dictionary<UIElement, ShelfCardItem>();
        private bool _shelfPruneInFlight = false;
        private ObservableCollection<TaskItem> _tasksList = new ObservableCollection<TaskItem>();
        private List<ClipboardItem> _allClipboardItems = new List<ClipboardItem>();
        private BatchObservableCollection<ClipboardItem> _filteredClipboardHistory = new BatchObservableCollection<ClipboardItem>();
        private readonly List<ClipboardItem> _clipboardFilterBuffer = new List<ClipboardItem>();
        private readonly HashSet<string> _clipboardThumbnailsInFlight = new HashSet<string>(StringComparer.Ordinal);
        private List<PersistedCalendarEvent> _allCalendarEvents = new List<PersistedCalendarEvent>();
        private readonly HashSet<DateTime> _calendarEventDates = new HashSet<DateTime>();
        private ObservableCollection<CalendarEventItem> _calendarList = new ObservableCollection<CalendarEventItem>();

        // Calendar State, WinRT Cache & Pooled Month Grid
        private static readonly Windows.UI.Color[] CalendarEventPalette =
        {
            Windows.UI.Color.FromArgb(255, 56, 189, 248),
            Windows.UI.Color.FromArgb(255, 168, 85, 247),
            Windows.UI.Color.FromArgb(255, 16, 185, 129),
            Windows.UI.Color.FromArgb(255, 244, 63, 94),
            Windows.UI.Color.FromArgb(255, 245, 158, 11)
        };
        private DateTime _selectedCalendarDate = DateTime.Today;
        private DateTime _currentGridMonth = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
        private bool _isCalendarGridView = false;
        private Windows.ApplicationModel.Appointments.AppointmentStore _cachedAppointmentStore;
        private DateTime? _calendarStoreLastFailureUtc;
        private readonly CalendarDayCache<CachedWinRtAppointment> _calendarAppointmentCache =
            new CalendarDayCache<CachedWinRtAppointment>(
                CalendarCachePolicy.DefaultAppointmentCacheTtl,
                CalendarCachePolicy.DefaultMaxCachedDates);
        private long _calendarRefreshVersion = 0;
        private MonthGridCell[] _monthGridCells;
        private readonly DateTime[] _monthGridDatesBuffer = new DateTime[CalendarCachePolicy.MonthGridCellCount];

        private sealed class MonthGridCell
        {
            public Button Button { get; init; }
            public TextBlock DayText { get; init; }
            public Microsoft.UI.Xaml.Shapes.Ellipse EventDot { get; init; }
        }
        private readonly UpcomingMeetingScheduler _upcomingMeetingScheduler = new UpcomingMeetingScheduler();
        private UpcomingMeetingAlert _activeUpcomingMeeting = null;
        private List<ScheduledMeetingEntry> _cachedWindowsAppointments = new List<ScheduledMeetingEntry>();
        private DateTime _cachedWindowsAppointmentsDate = DateTime.MinValue;
        private long _lastWindowsAppointmentsFetchTick = 0;
        private bool _isFetchingWindowsAppointments = false;
        private readonly DataGuardBlockedEventBuffer _dataGuardBannerRateLimiter = new DataGuardBlockedEventBuffer();

        // Tasks Pending Time
        private string _pendingTaskTime = null;

        // Win32 & DWM Interop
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

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        [DllImport("user32.dll")]
        private static extern short GetKeyState(int nVirtKey);

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern uint GetClipboardSequenceNumber();

        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AddClipboardFormatListener(IntPtr hwnd);

        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT
        {
            public uint type;
            public InputUnion U;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct InputUnion
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT
        {
            public int dx, dy;
            public uint mouseData, dwFlags, time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KEYBDINPUT
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [DllImport("winmm.dll")]
        private static extern bool PlaySound(byte[] pszSound, IntPtr hmod, uint fdwSound);

        [DllImport("user32.dll")]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [StructLayout(LayoutKind.Sequential)]
        private struct MARGINS
        {
            public int cxLeftWidth;
            public int cxRightWidth;
            public int cyTopHeight;
            public int cyBottomHeight;
        }

        [DllImport("dwmapi.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int DwmExtendFrameIntoClientArea(IntPtr hWnd, ref MARGINS pMarInset);

        private delegate void WinEventDelegate(
            IntPtr hWinEventHook,
            uint eventType,
            IntPtr hwnd,
            int idObject,
            int idChild,
            uint dwEventThread,
            uint dwmsEventTime);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr SetWinEventHook(
            uint eventMin,
            uint eventMax,
            IntPtr hmodWinEventProc,
            WinEventDelegate lpfnWinEventProc,
            uint idProcess,
            uint idThread,
            uint dwFlags);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

        [DllImport("winmm.dll", CharSet = CharSet.Unicode, EntryPoint = "PlaySoundW")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool PlaySoundFile(string pszSound, IntPtr hmod, uint fdwSound);

        private const uint SND_SYNC = 0x0000;
        private const uint SND_FILENAME = 0x00020000;

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref uint pvAttribute, int cbAttribute);

        [DllImport("comctl32.dll")]
        public static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, uint uIdSubclass, IntPtr dwRefData);

        [DllImport("comctl32.dll")]
        public static extern bool RemoveWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, uint uIdSubclass);

        [DllImport("comctl32.dll")]
        public static extern IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct RAWINPUTDEVICE
        {
            public ushort usUsagePage;
            public ushort usUsage;
            public uint dwFlags;
            public IntPtr hwndTarget;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RAWINPUTHEADER
        {
            public uint dwType;
            public uint dwSize;
            public IntPtr hDevice;
            public IntPtr wParam;
        }

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool RegisterRawInputDevices(
            [In] RAWINPUTDEVICE[] pRawInputDevices,
            uint uiNumDevices,
            uint cbSize);

        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint GetRawInputData(
            IntPtr hRawInput,
            uint uiCommand,
            ref RAWINPUTHEADER pData,
            ref uint pcbSize,
            uint cbSizeHeader);

        [StructLayout(LayoutKind.Sequential)]
        private struct RAWKEYBOARD
        {
            public ushort MakeCode;
            public ushort Flags;
            public ushort Reserved;
            public ushort VKey;
            public uint Message;
            public uint ExtraInformation;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct RAWINPUT
        {
            [FieldOffset(0)]
            public RAWINPUTHEADER header;
            [FieldOffset(24)]
            public RAWKEYBOARD keyboard;
        }

        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint GetRawInputData(
            IntPtr hRawInput,
            uint uiCommand,
            ref RAWINPUT pData,
            ref uint pcbSize,
            uint cbSizeHeader);

        private const uint WM_QUERYENDSESSION = 0x0011;
        private const uint WM_ENDSESSION = 0x0016;
        private const uint WM_SETTINGCHANGE = 0x001A;
        private const uint WM_DISPLAYCHANGE = 0x007E;
        private const uint WM_NCHITTEST = 0x0084;
        private const int HTTRANSPARENT = -1;
        private const uint WM_INPUT = 0x00FF;
        private const uint WM_POWERBROADCAST = 0x0218;
        private const uint WM_DPICHANGED = 0x02E0;
        private const uint WM_CLIPBOARDUPDATE = 0x031D;
        private const uint INPUT_KEYBOARD = 1;
        private const uint KEYEVENTF_KEYUP = 0x0002;
        private const ushort VK_CONTROL = 0x11;
        private const ushort VK_V = 0x56;
        private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
        private const uint EVENT_SYSTEM_MOVESIZEEND = 0x000B;
        private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
        private const uint WINEVENT_SKIPOWNPROCESS = 0x0002;
        private const int PBT_POWERSETTINGCHANGE = 0x8013;
        private const uint RID_INPUT = 0x10000003;
        private const uint RID_HEADER = 0x10000005;
        private const uint RIM_TYPEKEYBOARD = 1;
        private const uint RIDEV_REMOVE = 0x00000001;
        private const uint RIDEV_INPUTSINK = 0x00000100;
        private const ushort RI_KEY_BREAK = 0x0001;
        private const ushort VK_ESCAPE = 0x1B;
        private const ushort VK_CAPITAL = 0x14;
        private const ushort VK_NUMLOCK = 0x90;

        public delegate IntPtr SubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, uint uIdSubclass, IntPtr dwRefData);
        private SubclassProc _subclassProc;

        private const int GWL_STYLE = -16;
        private const int GWL_EXSTYLE = -20;
        private const int WS_POPUP = unchecked((int)0x80000000);
        private const int WS_VISIBLE = 0x10000000;
        private const int WS_CAPTION = 0x00C00000;
        private const int WS_THICKFRAME = 0x00040000;
        private const int WS_BORDER = 0x00800000;
        private const int WS_DLGFRAME = 0x00400000;
        private const int WS_SYSMENU = 0x00080000;
        private const uint WM_ERASEBKGND = 0x0014;
        private const uint WM_MOUSEACTIVATE = 0x0021;
        private const uint WM_NCCALCSIZE = 0x0083;
        private const int MA_NOACTIVATE = 3;

        private const int DWMWA_TRANSITIONS_FORCEDISABLED = 3;
        private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        private const int DWMWA_BORDER_COLOR = 34;
        private const int DWMWA_CAPTION_COLOR = 35;
        private const int DWMWCP_DONOTROUND = 1;
        private const uint DWMWA_COLOR_NONE = 0xFFFFFFFE;

        public System.Windows.Input.ICommand ShowWindowCommand { get; } = new RelayCommand(ToggleIslandVisibility);

        public MainWindow()
        {
            try
            {
                this.InitializeComponent();
                InitializeCachedBrushes();
                _hotkeyCaptureHook = new HotkeyCaptureHook(OnHotkeyCaptureHookEvent, logger: Program.WriteAppLog);
                _formValidationPresenter = new FormValidationPresenter(() => RecalculateTargetSize());
                _accessibilityAnnouncer = new AccessibilityAnnouncer(
                    RootLayout,
                    DispatcherQueue,
                    () => _isUiInitialized && _startupConfigurationComplete && !_hardwareMonitorsDisposed);
                _isUiInitialized = true;
                this.Activated += OnWindowActivated;
                this.Closed += MainWindow_Closed;
                RootGrid.Loaded += OnWindowLoaded;
                ExpandedContent.SizeChanged += ExpandedContent_SizeChanged;
                NotificationBanner.SizeChanged += NotificationBanner_SizeChanged;
                NavStack.SizeChanged += OnNavStackSizeChanged;
                FrameworkElement[] navTabButtons =
                {
                    SpotifyTab, SystemTab, DataGuardTab, RecordTab, VoiceTab,
                    CalendarTab, TasksTab, ClipboardTab, ShelfTab, PomodoroTab,
                    MoreTabsButton
                };
                foreach (var navTabBtn in navTabButtons)
                {
                    if (navTabBtn != null)
                    {
                        navTabBtn.SizeChanged += OnNavTabSizeChanged;
                    }
                }

                _appDataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "IslandOS");
                _localAppDataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "IslandOS");
                _clipboardImagesDir = Path.Combine(_localAppDataDir, "clipboard_images");

                _shelfDataPath = Path.Combine(_appDataDir, "shelf.json");
                _settingsDataPath = Path.Combine(_appDataDir, "settings.json");
                _tasksDataPath = Path.Combine(_appDataDir, "tasks.json");
                _clipboardDataPath = Path.Combine(_localAppDataDir, "clipboard.json");
                _legacyClipboardDataPath = Path.Combine(_appDataDir, "clipboard.json");
                _calendarDataPath = Path.Combine(_appDataDir, "calendar.json");
                _mediaHistoryPath = Path.Combine(_appDataDir, "media_history.json");
                _mediaArtDir = Path.Combine(_appDataDir, "media_art");
                _wifiSessionDataPath = Path.Combine(_appDataDir, "wifi_session.json");

                _pomodoroTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                _pomodoroTimer.Tick += PomodoroTimer_Tick;

                _hoverExpandDwellTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(_hoverIntentCoordinator.DwellDelayMs) };
                _hoverExpandDwellTimer.Tick += HoverExpandDwellTimer_Tick;

                _dragExpandDwellTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(_hoverIntentCoordinator.DwellDelayMs) };
                _dragExpandDwellTimer.Tick += DragExpandDwellTimer_Tick;

                _hoverCollapseDelayTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
                _hoverCollapseDelayTimer.Tick += HoverCollapseDelayTimer_Tick;

                _moreTabsHoverCloseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
                _moreTabsHoverCloseTimer.Tick += MoreTabsHoverCloseTimer_Tick;

                _systemMetricsTimer = new DispatcherTimer { Interval = IdleTimerPolicy.SystemMetricsInterval };
                _systemMetricsTimer.Tick += SystemMetricsTimer_Tick;

                _mediaTimelineTimer = new DispatcherTimer { Interval = IdleTimerPolicy.MediaTimelineInterval };
                _mediaTimelineTimer.Tick += MediaTimelineTimer_Tick;

                _minuteClockTimer = new DispatcherTimer();
                _minuteClockTimer.Tick += MinuteClockTimer_Tick;

                _desktopUtilityController.StateChanged += OnDesktopUtilityStateChanged;
                _desktopUtilityController.KeepAwakeExpired += OnDesktopUtilityKeepAwakeExpired;

                _postCollapseHygieneTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(25) };
                _postCollapseHygieneTimer.Tick += PostCollapseHygieneTimer_Tick;

                _voiceIdleUnloadTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(TinyAsrService.DefaultIdleUnloadMs) };
                _voiceIdleUnloadTimer.Tick += VoiceIdleUnloadTimer_Tick;

                _memoryPressureMonitor = new MemoryPressureMonitor();
                _memoryPressureMonitor.LowMemoryDetected += OnLowMemoryPressureDetected;

                _displayChangeDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
                _displayChangeDebounceTimer.Tick += DisplayChangeDebounceTimer_Tick;

                _clipboardSearchDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
                _clipboardSearchDebounceTimer.Tick += ClipboardSearchDebounceTimer_Tick;

                _hoverTabSwitchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(TabHoverSwitchCoordinator.DefaultDwellDelayMs) };
                _hoverTabSwitchTimer.Tick += HoverTabSwitchTimer_Tick;

                _moreTabsHoverOpenTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(TabHoverSwitchCoordinator.DefaultDwellDelayMs) };
                _moreTabsHoverOpenTimer.Tick += MoreTabsHoverOpenTimer_Tick;

                _ephemeralCueTimer = new DispatcherCueTimer();
                _cueCoordinator = new EphemeralCueCoordinator(_ephemeralCueTimer);
                _cueCoordinator.ActiveCueChanged += CueCoordinator_ActiveCueChanged;

                ApplyDepthAndNoiseToTree(CollapsedContent);
                try
                {
                    ElementCompositionPreview.SetIsTranslationEnabled(CollapsedContent, true);
                    ElementCompositionPreview.SetIsTranslationEnabled(ExpandedContent, true);
                }
                catch { }
                CollapsedExpandButton.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(CollapsedExpandButton_PointerPressed), true);
                RootLayout.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(RootLayout_PointerPressed), true);
                RootLayout.LostFocus += RootLayout_LostFocus;
                MoreTabsButton?.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(MoreTabsButton_PointerPressed), true);

                _collapsedLayers = new FrameworkElement[]
                {
                    CollapsedDefaultState, CollapsedBattery, CollapsedClipboardChip, CollapsedScreenshotCue, CollapsedMedia, CollapsedOsdHud, CollapsedDeviceAlert,
                    CollapsedRecording, CollapsedVoiceListening, CollapsedAutocorrectBar, CollapsedTopLine
                };

                for (int i = 0; i < _collapsedLayers.Length; i++)
                {
                    PreallocateLayerAnimation(_collapsedLayers[i]);
                }
                PreallocateLayerAnimation(CollapsedStatusBadgeRail);
                PreallocateLayerAnimation(TimeSlide);
                PreallocateLayerAnimation(BrandSlide);
                PreallocateLayerAnimation(MetricsSlide);
                PreallocateLayerAnimation(BatterySlide);
                _currentIdleSlide = TimeSlide;

                UpdateCollapsedTimeText();
                UpdateCollapsedState();

                SyncActiveTimers();
            }
            catch (Exception ex)
            {
                App.WriteCrashLog("MainWindow constructor failed", ex);
                throw;
            }
        }

        private async Task StartDeferredStartupAsync()
        {
            if (_deferredStartupStarted || _hardwareMonitorsDisposed) return;
            _deferredStartupStarted = true;

            try
            {
                // Wave 1: essential lightweight state right after first paint
                await LoadSettingsAsync();
                SetupBatteryMonitor();
                InitializeVoiceAndShellTimers();
                InitializeScreenRecorder();
                InitializeAppUpdater();
                InitializeDownloadsWatcher();
                InitializeScreenshotCueMonitor();
                SetupMediaSync();
                SetupClipboardManager();
                InitializeDataGuard();
                SyncActiveTimers();

                // Wave 2: stagger secondary hydration & WinRT/COM brokers after boot spikes clear
                int wave2DelayMs = Program.IsAutoStartupLaunch ? 2500 : 800;
                await Task.Delay(wave2DelayMs);
                if (_hardwareMonitorsDisposed) return;

                await Task.WhenAll(
                    InitializeSecondaryPersistenceAsync(),
                    InitializeHardwareBaselinesAsync(),
                    SetupWifiMonitorAsync());
                InitializeSystemNotificationListener();
                EnsureAutocorrectInitialized();
                if (!Program.IsSmokeTest)
                {
                    _ = Task.Run(LiveTextOcrService.EnsureExplorerContextMenuRegistered);
                }

                // Wave 3: compact managed heap if still collapsed and idle without paging out hot UI code
                await Task.Delay(8000);
                if (!_hardwareMonitorsDisposed && !_isExpanded && !_isRecordingActive && !_isVoiceListeningActive)
                {
                    MemoryOptimizer.TrimWorkingSet(triggerOptimizedGc: true, allowWorkingSetEviction: false);
                }
            }
            catch (Exception ex)
            {
                App.WriteCrashLog("StartDeferredStartupAsync failed", ex);
            }
        }

        private async Task InitializeSecondaryPersistenceAsync()
        {
            try
            {
                Task ensureDirsTask = Task.Run(() =>
                {
                    try
                    {
                        Directory.CreateDirectory(_appDataDir);
                        Directory.CreateDirectory(_localAppDataDir);
                        Directory.CreateDirectory(_clipboardImagesDir);
                        Directory.CreateDirectory(_mediaArtDir);
                    }
                    catch { }
                });

                // Keep the 6 secondary JSON stores (tasks.json, clipboard.json, shelf.json,
                // calendar.json, media_history.json, wifi_session.json) unloaded while collapsed
                // and idle; each store hydrates lazily on first tab open or background write.
                await Task.WhenAll(
                    ensureDirsTask,
                    LoadDataGuardSettingsAsync());
            }
            catch { }
        }

        private Task EnqueueOnUiThreadAsync(Action action)
        {
            if (action == null) return Task.CompletedTask;
            var dispatcher = DispatcherQueue;
            if (dispatcher == null) return Task.CompletedTask;
            if (dispatcher.HasThreadAccess)
            {
                try { action(); } catch { }
                return Task.CompletedTask;
            }

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            bool enqueued = dispatcher.TryEnqueue(() =>
            {
                try
                {
                    action();
                }
                catch { }
                finally
                {
                    tcs.TrySetResult(true);
                }
            });

            if (!enqueued)
            {
                tcs.TrySetResult(false);
            }

            return tcs.Task;
        }

        private Task EnsureTasksStoreHydratedAsync() =>
            _storeHydration.EnsureHydratedAsync(SecondaryStoreKind.Tasks, LoadTasksAsync);

        private Task EnsureClipboardStoreHydratedAsync() =>
            _storeHydration.EnsureHydratedAsync(SecondaryStoreKind.Clipboard, LoadClipboardHistoryAsync);

        private Task EnsureShelfStoreHydratedAsync() =>
            _storeHydration.EnsureHydratedAsync(SecondaryStoreKind.Shelf, LoadShelfAsync);

        private Task EnsureCalendarStoreHydratedAsync() =>
            _storeHydration.EnsureHydratedAsync(SecondaryStoreKind.Calendar, LoadCalendarDataAsync);

        private Task EnsureMediaHistoryStoreHydratedAsync() =>
            _storeHydration.EnsureHydratedAsync(SecondaryStoreKind.MediaHistory, LoadMediaHistoryAsync);

        private Task EnsureWifiSessionStoreHydratedAsync() =>
            _storeHydration.EnsureHydratedAsync(SecondaryStoreKind.WifiSession, LoadWifiSessionAsync);

        private void InitializeCachedBrushes()
        {
            _brushRamCritical = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 248, 113, 113));
            _brushRamWarning = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 251, 191, 36));
            _brushRamNormal = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 168, 85, 247));
            _brushRamCriticalBorderWarn = new SolidColorBrush(IslandContrastTokens.AccentRedBorder.ToWinUiColor());
            _brushRamCriticalBorderNormal = new SolidColorBrush(IslandContrastTokens.AccentRedBorder.ToWinUiColor());
            _brushRamWarningBorder = new SolidColorBrush(IslandContrastTokens.AccentAmberBorder.ToWinUiColor());
            _brushRamNormalBorder = new SolidColorBrush(IslandContrastTokens.CardBorder.ToWinUiColor());
            _brushMetricsNormal = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 34, 211, 238));
            _brushCollapsedRamBgCritical = new SolidColorBrush(Windows.UI.Color.FromArgb(70, 239, 68, 68));
            _brushCollapsedRamBgWarning = new SolidColorBrush(Windows.UI.Color.FromArgb(60, 245, 158, 11));
            _brushCollapsedRamTextCritical = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 254, 202, 202));
            _brushCollapsedRamTextWarning = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 253, 230, 138));
            _brushStatusConnectedGreen = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 52, 211, 153));
            _brushStatusInactive = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 100, 116, 139));
            _brushSkyBlue = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 56, 189, 248));
            _brushBluetoothActive = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 129, 140, 248));
            _brushMicMutedText = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 252, 165, 165));
            _brushMicOnText = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 226, 232, 240));
            _brushBatteryCharging = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 16, 185, 129));
            _brushBatteryLow = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 245, 158, 11));
            _brushDataGuardOnBg = new SolidColorBrush(Windows.UI.Color.FromArgb(51, 20, 184, 166));
            _brushDataGuardOnText = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 45, 212, 191));
            _brushDataGuardBusyBg = new SolidColorBrush(Windows.UI.Color.FromArgb(51, 245, 158, 11));
            _brushDataGuardBusyText = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 251, 191, 36));
            _brushDataGuardOffBg = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 30, 41, 59));
            _brushDataGuardOffText = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 148, 163, 184));
            _brushDataGuardErrorBg = new SolidColorBrush(Windows.UI.Color.FromArgb(64, 239, 68, 68));
            _brushDataGuardErrorText = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 252, 165, 165));
            _brushDataGuardStatusOn = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 153, 246, 228));

            TaskItem.InitializeCachedBrushes();
        }

        private void UpdateCollapsedTimeText()
        {
            string nowText = DateTime.Now.ToString("HH:mm");
            if (!string.Equals(nowText, _lastCollapsedTimeText, StringComparison.Ordinal))
            {
                _lastCollapsedTimeText = nowText;
                CollapsedTimeText.Text = nowText;
            }
        }

        // ====================================================================
        // 1. CENTRALIZED COLLAPSED PILL STATE MACHINE (PITCH BLACK, BORDERLESS)
        // ====================================================================
        private CollapsedStatusBadgesState GetCollapsedStatusBadgesState()
        {
            int pendingTasks = _focusUiMode ? 0 : _tasksList.Count(t => !t.IsCompleted);
            bool showRam = _ramAlertEnabled && _isRamHigh;
            bool showDataGuard = _dataGuardController?.CurrentStatus.IsEnabled == true;
            bool showVoicePrompt = _voiceTriggerMode == VoiceTriggerMode.SmartPillPrompt
                && _isExternalTextFocused
                && !_isVoiceListeningActive
                && !_isRecordingActive;
            bool showUpdate = _updateReadyToInstall && !_isRecordingActive;
            bool showPomodoro = _isTimerRunning;
            bool showTasks = pendingTasks > 0;
            bool showMeeting = _activeUpcomingMeeting != null && !_isRecordingActive && !_isVoiceListeningActive;
            bool showKeepAwake = _desktopUtilityController.IsKeepAwakeActive && !_isRecordingActive && !_isVoiceListeningActive;
            bool showMicMuted = _lastMicMuted && !_isRecordingActive && !_isVoiceListeningActive;
            bool showMicPrivacy = _privacyUsageState.IsMicInUse && !_isRecordingActive && !_isVoiceListeningActive;
            bool showCameraPrivacy = _privacyUsageState.IsCameraInUse && !_isRecordingActive && !_isVoiceListeningActive;
            bool showLowBattery = _isLowBatteryBadgeVisible;
            bool showDownload = _latestDownloadSnapshot != null
                && _latestDownloadSnapshot.ShouldShowBadge
                && !_isRecordingActive
                && !_isVoiceListeningActive;

            return new CollapsedStatusBadgesState(
                ShowRamBadge: showRam,
                ShowDataGuardBadge: showDataGuard,
                ShowVoicePromptBadge: showVoicePrompt,
                ShowUpdateBadge: showUpdate,
                ShowPomodoroBadge: showPomodoro,
                ShowTaskBadge: showTasks,
                ShowMeetingBadge: showMeeting,
                ShowKeepAwakeBadge: showKeepAwake,
                ShowMicMutedBadge: showMicMuted,
                ShowMicPrivacyBadge: showMicPrivacy,
                ShowCameraPrivacyBadge: showCameraPrivacy,
                ShowLowBatteryBadge: showLowBattery,
                ShowDownloadBadge: showDownload);
        }

        private void UpdateCollapsedState(bool recalculateSize = true)
        {
            UpdateCollapsedTimeText();

            int pendingTasks = _tasksList.Count(t => !t.IsCompleted);
            CollapsedStatusBadgesState badges = GetCollapsedStatusBadgesState();

            CollapsedTaskIndicator.Visibility = badges.ShowTaskBadge ? Visibility.Visible : Visibility.Collapsed;
            CollapsedTaskCount.Text = pendingTasks.ToString();

            if (badges.ShowPomodoroBadge)
            {
                CollapsedPomodoroIndicator.Visibility = Visibility.Visible;
                int m = _timeRemaining / 60;
                int s = _timeRemaining % 60;
                string timerDisplay = $"{m:D2}:{s:D2}";
                var (pomoGlyph, pomoState) = SemanticCuePolicy.ResolvePomodoroCue(_isBreakPhase);
                var pomoForeground = _isBreakPhase
                    ? GetCachedBrush(0xFF, 0x6E, 0xE7, 0xB7)
                    : GetCachedBrush(0xFF, 0xFB, 0xBF, 0x24);
                CollapsedPomodoroIndicator.Background = _isBreakPhase
                    ? GetCachedBrush(0x33, 0x10, 0xB9, 0x81)
                    : GetCachedBrush(0x33, 0xF5, 0x9E, 0x0B);
                if (CollapsedPomodoroCue != null)
                {
                    CollapsedPomodoroCue.Glyph = pomoGlyph;
                    CollapsedPomodoroCue.ValueText = timerDisplay;
                    CollapsedPomodoroCue.StateIndicator = pomoState;
                    CollapsedPomodoroCue.GlyphForeground = pomoForeground;
                    CollapsedPomodoroCue.ValueForeground = pomoForeground;
                }
                string phaseLabel = _isBreakPhase ? "Break timer" : "Focus timer";
                AutomationProperties.SetName(CollapsedPomodoroIndicator, $"{phaseLabel}: {timerDisplay} remaining. Open Pomodoro module");
            }
            else
            {
                CollapsedPomodoroIndicator.Visibility = Visibility.Collapsed;
            }

            if (badges.ShowRamBadge)
            {
                CollapsedRamIndicator.Visibility = Visibility.Visible;
                RamSeverityInfo ramSeverity = RamSeverityPresentation.Resolve(
                    _latestRamPercent,
                    _ramAlertThreshold,
                    _ramAlertHysteresisPolicy.IsSnoozedForSession);
                AutomationHelper.SetAccessibleName(CollapsedRamIndicator, ramSeverity.CollapsedPillAccessibleName);
                ToolTipService.SetToolTip(CollapsedRamIndicator, ramSeverity.CollapsedPillToolTip);
                bool critical = ramSeverity.Tier == RamSeverityTier.Critical;
                var (_, ramState) = SemanticCuePolicy.ResolveRamCue(_latestRamPercent);
                CollapsedRamIndicator.Background = critical ? _brushCollapsedRamBgCritical : _brushCollapsedRamBgWarning;
                CollapsedRamIndicator.BorderBrush = GetCachedBrush(0, 0, 0, 0);
                if (CollapsedRamCue != null)
                {
                    CollapsedRamCue.Glyph = ramSeverity.CollapsedPillIconGlyph;
                    CollapsedRamCue.ValueText = SemanticCuePolicy.FormatRamBadgeValue(_latestRamPercent);
                    CollapsedRamCue.StateIndicator = ramState;
                    CollapsedRamCue.GlyphForeground = critical ? _brushRamCritical : _brushRamWarning;
                    CollapsedRamCue.ValueForeground = critical ? _brushCollapsedRamTextCritical : _brushCollapsedRamTextWarning;
                }
            }
            else
            {
                CollapsedRamIndicator.Visibility = Visibility.Collapsed;
            }

            if (CollapsedLowBatteryIndicator != null)
            {
                if (badges.ShowLowBatteryBadge)
                {
                    CollapsedLowBatteryIndicator.Visibility = Visibility.Visible;
                    if (CollapsedLowBatteryText != null)
                    {
                        CollapsedLowBatteryText.Text = $"{_latestBatteryPercent}%";
                    }
                    bool criticalBattery = _latestBatteryPercent <= BatteryCuePolicy.CriticalLowBatteryThresholdPercent;
                    CollapsedLowBatteryIndicator.Background = criticalBattery ? _brushCollapsedRamBgCritical : _brushCollapsedRamBgWarning;
                    CollapsedLowBatteryIndicator.BorderBrush = GetCachedBrush(0, 0, 0, 0);
                    if (CollapsedLowBatteryIcon != null)
                    {
                        CollapsedLowBatteryIcon.Foreground = criticalBattery ? _brushRamCritical : _brushRamWarning;
                    }
                    if (CollapsedLowBatteryText != null)
                    {
                        CollapsedLowBatteryText.Foreground = criticalBattery ? _brushCollapsedRamTextCritical : _brushCollapsedRamTextWarning;
                    }
                    string batteryLabel = $"Low battery: {_latestBatteryPercent}% remaining — click to open System";
                    ToolTipService.SetToolTip(CollapsedLowBatteryIndicator, batteryLabel);
                    AutomationProperties.SetName(CollapsedLowBatteryIndicator, batteryLabel);
                }
                else
                {
                    CollapsedLowBatteryIndicator.Visibility = Visibility.Collapsed;
                }
            }

            if (CollapsedDataGuardIndicator != null)
            {
                CollapsedDataGuardIndicator.Visibility = badges.ShowDataGuardBadge
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }

            if (CollapsedVoicePromptBtn != null)
            {
                CollapsedVoicePromptBtn.Visibility = badges.ShowVoicePromptBadge
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }

            if (CollapsedUpdateIndicator != null)
            {
                CollapsedUpdateIndicator.Visibility = badges.ShowUpdateBadge
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }

            ApplyCollapsedDownloadVisuals(badges.ShowDownloadBadge);

            if (CollapsedKeepAwakeIndicator != null)
            {
                if (badges.ShowKeepAwakeBadge)
                {
                    var awakeSnap = _desktopUtilityController.GetKeepAwakeSnapshot();
                    CollapsedKeepAwakeIndicator.Visibility = Visibility.Visible;
                    if (CollapsedKeepAwakeText != null)
                    {
                        CollapsedKeepAwakeText.Text = string.IsNullOrWhiteSpace(awakeSnap.BadgeText)
                            ? "Awake"
                            : awakeSnap.BadgeText;
                    }
                    string awakeLabel = $"Keep Awake {awakeSnap.StatusText} — click to open System";
                    ToolTipService.SetToolTip(CollapsedKeepAwakeIndicator, awakeLabel);
                    AutomationProperties.SetName(CollapsedKeepAwakeIndicator, awakeLabel);
                }
                else
                {
                    CollapsedKeepAwakeIndicator.Visibility = Visibility.Collapsed;
                }
            }

            if (CollapsedMeetingIndicator != null)
            {
                if (badges.ShowMeetingBadge && _activeUpcomingMeeting != null)
                {
                    CollapsedMeetingIndicator.Visibility = Visibility.Visible;
                    int mins = _activeUpcomingMeeting.MinutesRemaining;
                    if (CollapsedMeetingText != null)
                    {
                        CollapsedMeetingText.Text = mins <= 0 ? "Now" : $"{mins}m";
                    }
                    string platformSuffix = string.IsNullOrWhiteSpace(_activeUpcomingMeeting.PlatformTag)
                        ? ""
                        : $" ({_activeUpcomingMeeting.PlatformTag})";
                    string label = mins <= 0
                        ? $"Meeting starting now: {_activeUpcomingMeeting.Title}{platformSuffix}"
                        : $"Meeting in {mins}m: {_activeUpcomingMeeting.Title}{platformSuffix}";
                    ToolTipService.SetToolTip(CollapsedMeetingIndicator, label);
                    AutomationProperties.SetName(CollapsedMeetingIndicator, label);
                }
                else
                {
                    CollapsedMeetingIndicator.Visibility = Visibility.Collapsed;
                }
            }

            if (CollapsedMicMuteIndicator != null)
            {
                CollapsedMicMuteIndicator.Visibility = badges.ShowMicMutedBadge
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }

            if (CollapsedMicPrivacyIndicator != null)
            {
                if (badges.ShowMicPrivacyBadge)
                {
                    CollapsedMicPrivacyIndicator.Visibility = Visibility.Visible;
                    string micLabel = string.IsNullOrWhiteSpace(_privacyUsageState.MicAppName)
                        ? "Microphone in use"
                        : $"Microphone in use by {_privacyUsageState.MicAppName}";
                    ToolTipService.SetToolTip(CollapsedMicPrivacyIndicator, micLabel);
                    AutomationProperties.SetName(CollapsedMicPrivacyIndicator, micLabel);
                }
                else
                {
                    CollapsedMicPrivacyIndicator.Visibility = Visibility.Collapsed;
                }
            }

            if (CollapsedCameraPrivacyIndicator != null)
            {
                if (badges.ShowCameraPrivacyBadge)
                {
                    CollapsedCameraPrivacyIndicator.Visibility = Visibility.Visible;
                    string camLabel = string.IsNullOrWhiteSpace(_privacyUsageState.CameraAppName)
                        ? "Camera in use"
                        : $"Camera in use by {_privacyUsageState.CameraAppName}";
                    ToolTipService.SetToolTip(CollapsedCameraPrivacyIndicator, camLabel);
                    AutomationProperties.SetName(CollapsedCameraPrivacyIndicator, camLabel);
                }
                else
                {
                    CollapsedCameraPrivacyIndicator.Visibility = Visibility.Collapsed;
                }
            }

            if (CollapsedExpandButton != null)
            {
                CollapsedExpandButton.Visibility = _isRecordingActive
                    ? Visibility.Collapsed
                    : Visibility.Visible;
            }

            CollapsedLayerDescriptor descriptor = ResolveCollapsedLayerDescriptor(badges);

            if (!_isExpanded && !descriptor.IsNotificationBanner &&
                NotificationBanner != null && NotificationBanner.Visibility == Visibility.Visible)
            {
                NotificationBanner.Visibility = Visibility.Collapsed;
                ResetContentVisualImmediate(CollapsedContent, 1.0f, 0.0f);
                CollapsedContent.Visibility = Visibility.Visible;
            }

            FrameworkElement activeLayer = GetCollapsedLayerElement(descriptor.Layer);

            if (activeLayer != CollapsedDefaultState && _isIdlePeekActive)
            {
                ExitIdlePeek();
            }

            if (_collapsedLayers != null)
            {
                for (int i = 0; i < _collapsedLayers.Length; i++)
                {
                    FrameworkElement layer = _collapsedLayers[i];
                    if (layer != null)
                    {
                        AnimateLayer(layer, layer == activeLayer, 8);
                    }
                }
            }

            if (CollapsedStatusBadgeRail != null)
            {
                AnimateLayer(CollapsedStatusBadgeRail, descriptor.ShowStatusBadgeRail, 8);
            }

            ApplyShellSurfaceForCurrentMode();

            if (recalculateSize && !_isExpanded && !descriptor.IsNotificationBanner)
            {
                RecalculateTargetSize();
            }

            SyncAudioWaveformState();
            SyncActiveTimers();
        }

        private CollapsedLayerDescriptor ResolveCollapsedLayerDescriptor(CollapsedStatusBadgesState badges)
        {
            return CollapsedLayerResolver.Resolve(
                isRecordingActive: _isRecordingActive && CollapsedRecording != null,
                isVoiceListeningActive: _isVoiceListeningActive && CollapsedVoiceListening != null,
                activeCueKind: _cueCoordinator?.ActiveCueKind,
                isCollapsedTopLineActive: IsCollapsedTopLineActive() && CollapsedTopLine != null,
                isMediaActive: _isMediaActive,
                hasAnyVisibleStatusBadges: badges.HasAnyVisible,
                isAutocorrectBarActive: _autocorrectBarVisible && !_isExpanded && !_isHidden && CollapsedAutocorrectBar != null);
        }

        private FrameworkElement GetCollapsedLayerElement(CollapsedLayerKind layerKind)
        {
            FrameworkElement element = layerKind switch
            {
                CollapsedLayerKind.Recording => CollapsedRecording,
                CollapsedLayerKind.VoiceListening => CollapsedVoiceListening,
                CollapsedLayerKind.OsdHud => CollapsedOsdHud,
                CollapsedLayerKind.DeviceAlert => CollapsedDeviceAlert,
                CollapsedLayerKind.BatteryAlert => CollapsedBattery,
                CollapsedLayerKind.ClipboardChip => CollapsedClipboardChip,
                CollapsedLayerKind.ScreenshotCue => CollapsedScreenshotCue,
                CollapsedLayerKind.AutocorrectBar => CollapsedAutocorrectBar,
                CollapsedLayerKind.TopLine => CollapsedTopLine,
                CollapsedLayerKind.Media => CollapsedMedia,
                _ => CollapsedDefaultState
            };

            return element ?? CollapsedDefaultState;
        }

        private void PreallocateLayerAnimation(FrameworkElement el)
        {
            if (el == null) return;
            _layerShown[el] = el.Visibility == Visibility.Visible;
            if (IsSystemAnimationsEnabled() && !_layerAnimations.ContainsKey(el))
            {
                _layerAnimations[el] = new CachedLayerAnimation(el, _layerShown);
            }
        }

        /// <summary>
        /// GPU-composited fade + vertical slide for collapsed layers / idle peek slides.
        /// Reuses pre-allocated Storyboard, DoubleAnimation, easing, and completion handlers
        /// per element so layer switches allocate zero objects on the UI thread hot path,
        /// and swaps visibility/opacity directly without Storyboard allocation when Windows
        /// reduced motion (UISettings.AnimationsEnabled == false) is active.
        /// </summary>
        private void AnimateLayer(FrameworkElement el, bool show, double offsetY)
        {
            if (el == null) return;
            if (!_layerShown.TryGetValue(el, out bool currentlyShown))
            {
                currentlyShown = el.Visibility == Visibility.Visible;
            }
            if (currentlyShown == show) return;
            _layerShown[el] = show;

            try
            {
                if (!IsSystemAnimationsEnabled())
                {
                    if (_layerAnimations.TryGetValue(el, out CachedLayerAnimation existing))
                    {
                        existing.Storyboard.Stop();
                    }
                    if (el.RenderTransform is TranslateTransform transform)
                    {
                        transform.Y = 0;
                    }
                    el.Opacity = show ? 1 : 0;
                    el.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
                    return;
                }

                if (!_layerAnimations.TryGetValue(el, out CachedLayerAnimation cached))
                {
                    cached = new CachedLayerAnimation(el, _layerShown);
                    _layerAnimations[el] = cached;
                }

                double currentOpacity = el.Opacity;
                cached.Storyboard.Stop();

                var duration = new Duration(TimeSpan.FromMilliseconds(show ? 240 : 160));
                cached.FadeAnimation.From = show ? 0 : currentOpacity;
                cached.FadeAnimation.To = show ? 1 : 0;
                cached.FadeAnimation.Duration = duration;

                cached.SlideAnimation.From = show ? offsetY : 0;
                cached.SlideAnimation.To = show ? 0 : -offsetY;
                cached.SlideAnimation.Duration = duration;
                cached.SlideAnimation.EasingFunction = show ? cached.ShowSlideEase : cached.EaseOut;

                if (show)
                {
                    el.Visibility = Visibility.Visible;
                }

                cached.Storyboard.Begin();
            }
            catch (Exception ex)
            {
                ReportUiCompositionFailure("MainWindow.AnimateLayer failed", ex);
                el.Opacity = show ? 1 : 0;
                el.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        private bool CanPeekIdleMetrics()
        {
            return IdleTimerPolicy.CanPeekIdleMetrics(
                expandOnClick: _expandOnClick,
                showIdleMetrics: _showIdleMetrics,
                isHidden: _isHidden,
                isExpanded: _isExpanded,
                isDraggingWindow: _isDraggingWindow,
                isNotificationShowing: _isNotificationShowing,
                isOsdHudActive: _isOsdHudActive,
                isDeviceAlertActive: _isDeviceAlertActive,
                isBatteryAlertActive: _isBatteryAlertActive,
                isMediaActive: _isMediaActive,
                isRecordingActive: _isRecordingActive,
                isVoiceListeningActive: _isVoiceListeningActive,
                isClipboardChipActive: _cueCoordinator?.ActiveCueKind == EphemeralCueKind.ClipboardChip ||
                                       _cueCoordinator?.ActiveCueKind == EphemeralCueKind.ScreenshotCue,
                isTopLineActive: IsCollapsedTopLineActive());
        }

        private void RefreshIdlePeekMetricsOnDemand()
        {
            if (!_showIdleMetrics || _hardwareMonitorsDisposed) return;

            if (IdleTimerPolicy.ShouldRunIdleRamSampling(
                _isHidden,
                _isExpanded,
                _activeTab,
                _showIdleMetrics,
                _ramAlertEnabled,
                isPeekActive: _isIdlePeekActive))
            {
                try
                {
                    if (_metricsCollector != null)
                    {
                        var ram = _metricsCollector.CollectRamOnly();
                        ApplyRamOnlySnapshot(ram, allowAlerts: false);
                    }
                }
                catch { }
            }

            UpdateBatteryVisuals();
        }

        private void ShowIdleSlide(FrameworkElement target)
        {
            if (target == null || target == _currentIdleSlide) return;

            AnimateLayer(_currentIdleSlide, false, 9);
            AnimateLayer(target, true, 9);
            _currentIdleSlide = target;
        }

        private void EnterIdlePeek(FrameworkElement initialSlide = null)
        {
            if (!CanPeekIdleMetrics()) return;

            if (!_isIdlePeekActive)
            {
                _isIdlePeekActive = true;
                RefreshIdlePeekMetricsOnDemand();
            }

            ShowIdleSlide(initialSlide ?? MetricsSlide);
        }

        private void ExitIdlePeek()
        {
            if (!_isIdlePeekActive && _currentIdleSlide == TimeSlide) return;

            _isIdlePeekActive = false;
            ShowIdleSlide(TimeSlide);
        }

        private void AdvanceIdleCarousel()
        {
            if (!CanPeekIdleMetrics()) return;

            if (!_isIdlePeekActive)
            {
                EnterIdlePeek(MetricsSlide);
                return;
            }

            FrameworkElement next = _currentIdleSlide == MetricsSlide
                ? BatterySlide
                : (_currentIdleSlide == BatterySlide ? BrandSlide : MetricsSlide);
            ShowIdleSlide(next);
        }

        // ====================================================================
        // 2. NOTIFICATION BANNER (AUTO-EXPAND -> SHOW -> AUTO-CONTRACT)
        // ====================================================================
        private void RunUiAction(string operationName, Func<Task> action, Action<Exception> onError = null)
        {
            _ = UiExceptionGuard.RunAsync(operationName, action, onError);
        }

        private void InitializeSystemNotificationListener()
        {
            RunUiAction(nameof(InitializeSystemNotificationListener), async () =>
            {
                try
                {
                    var listener = Windows.UI.Notifications.Management.UserNotificationListener.Current;
                    if (listener == null) return;

                    var status = await listener.RequestAccessAsync();
                    if (status == Windows.UI.Notifications.Management.UserNotificationListenerAccessStatus.Allowed)
                    {
                        _systemNotificationAccessGranted = true;
                        var existing = await listener.GetNotificationsAsync(Windows.UI.Notifications.NotificationKinds.Toast);
                        if (existing != null)
                        {
                            foreach (var n in existing)
                            {
                                _seenSystemNotificationIds.Add(n.Id);
                            }
                        }
                        _systemNotificationsInitialized = true;

                        if (!_systemNotificationListenerSubscribed && !_hardwareMonitorsDisposed)
                        {
                            try
                            {
                                listener.NotificationChanged += OnSystemNotificationChanged;
                                _systemNotificationListenerSubscribed = true;
                            }
                            catch (Exception subEx)
                            {
                                // Unpackaged apps may lack listener event registration support; degrade gracefully.
                                App.WriteCrashLog("UserNotificationListener.NotificationChanged subscription unavailable", subEx);
                            }
                        }
                    }
                    else
                    {
                        // Unpackaged or user-denied access: keep listener disabled without falling back to polling.
                        _systemNotificationAccessGranted = false;
                        _systemNotificationsInitialized = false;
                    }
                }
                catch
                {
                    _systemNotificationAccessGranted = false;
                    _systemNotificationsInitialized = false;
                }
            });
        }

        private void OnSystemNotificationChanged(
            Windows.UI.Notifications.Management.UserNotificationListener sender,
            Windows.UI.Notifications.UserNotificationChangedEventArgs args)
        {
            if (_hardwareMonitorsDisposed || _isHidden || !_systemNotificationAccessGranted || !_systemNotificationsInitialized)
            {
                return;
            }

            DispatcherQueue.TryEnqueue(TriggerSystemNotificationCheck);
        }

        private void TriggerSystemNotificationCheck()
        {
            if (_hardwareMonitorsDisposed || _isHidden)
            {
                return;
            }

            if (_systemNotificationCheckInFlight)
            {
                _systemNotificationCheckPending = true;
                return;
            }

            _systemNotificationCheckInFlight = true;
            RunUiAction(nameof(CheckSystemNotificationsAsync), async () =>
            {
                try
                {
                    do
                    {
                        _systemNotificationCheckPending = false;
                        await CheckSystemNotificationsAsync();
                    } while (_systemNotificationCheckPending && !_hardwareMonitorsDisposed && !_isHidden);
                }
                finally
                {
                    _systemNotificationCheckInFlight = false;
                }
            });
        }

        private async Task CheckSystemNotificationsAsync()
        {
            if (!_systemNotificationAccessGranted || !_systemNotificationsInitialized || !_autoNotificationExpand)
                return;

            try
            {
                var listener = Windows.UI.Notifications.Management.UserNotificationListener.Current;
                var notifs = await listener.GetNotificationsAsync(Windows.UI.Notifications.NotificationKinds.Toast);
                if (notifs == null) return;

                var activeIds = new HashSet<uint>(notifs.Count);
                foreach (var n in notifs)
                {
                    activeIds.Add(n.Id);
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
                            ShowNotificationBanner(
                                appName,
                                string.IsNullOrWhiteSpace(title) ? appName : title,
                                body,
                                "\uE7E7",
                                targetTab: null,
                                source: NotificationSource.ExternalToast);
                        }
                    }
                }

                IdleMemoryHygiene.PruneDismissedNotificationIds(_seenSystemNotificationIds, activeIds);
            }
            catch { }
        }

        public void ShowNotificationBanner(
            string appName,
            string title,
            string body,
            string glyph = "\uE7E7",
            string targetTab = null,
            NotificationSource source = NotificationSource.Internal,
            NotificationBannerAction action = null,
            bool isPassive = true,
            Windows.UI.Color? swatchColor = null)
        {
            if (!InternalAlertPolicy.ShouldShowBanner(
                source,
                _autoNotificationExpand,
                _internalAlertsEnabled,
                _isRecordingActive,
                _isVoiceListeningActive,
                isPassive))
            {
                return;
            }

            DispatcherQueue.TryEnqueue(() =>
            {
                if (!InternalAlertPolicy.ShouldShowBanner(
                    source,
                    _autoNotificationExpand,
                    _internalAlertsEnabled,
                    _isRecordingActive,
                    _isVoiceListeningActive,
                    isPassive))
                {
                    return;
                }

                if (_isExpanded || _cueCoordinator == null) return;

                string resolvedAppName = (appName ?? "ISLANDOS").ToUpperInvariant();
                string resolvedTitle = string.IsNullOrWhiteSpace(title) ? "Notification" : title;
                NotificationBannerAction resolvedAction = action ??
                    (!string.IsNullOrWhiteSpace(targetTab) ? NotificationBannerAction.ExpandTab(targetTab) : null);

                var payload = new NotificationCuePayload(
                    AppName: resolvedAppName,
                    Title: resolvedTitle,
                    Body: body ?? "",
                    Glyph: glyph,
                    TargetTab: !string.IsNullOrWhiteSpace(resolvedAction?.TargetTab)
                        ? resolvedAction.TargetTab
                        : (string.IsNullOrWhiteSpace(targetTab) ? null : targetTab),
                    Action: resolvedAction,
                    SwatchColor: swatchColor);

                _cueCoordinator.Submit(new EphemeralCueRequest(
                    Kind: EphemeralCueKind.NotificationBanner,
                    Priority: EphemeralCuePriority.NotificationBanner,
                    CoalesceKey: $"notif:{resolvedAppName}:{resolvedTitle}",
                    DurationMs: 2200,
                    Payload: payload,
                    IsPassive: isPassive,
                    IsCritical: false,
                    RequeueOnPreempt: true));
            });
        }

        private void CueCoordinator_ActiveCueChanged(object sender, ActiveCueChangedEventArgs e)
        {
            EphemeralCueEntry current = e.CurrentCue;
            EphemeralCueEntry previous = e.PreviousCue;

            _isNotificationShowing = current?.Kind == EphemeralCueKind.NotificationBanner;
            _isOsdHudActive = current?.Kind == EphemeralCueKind.OsdHud;
            _isDeviceAlertActive = current?.Kind == EphemeralCueKind.DeviceAlert;
            _isBatteryAlertActive = current?.Kind == EphemeralCueKind.BatteryAlert;
            _isClipboardChipActive = current?.Kind == EphemeralCueKind.ClipboardChip;
            _isScreenshotCueActive = current?.Kind == EphemeralCueKind.ScreenshotCue;
            if (!_isClipboardChipActive)
            {
                _clipboardChipBatchCount = 0;
                if (ClipboardChipCountText != null)
                {
                    ClipboardChipCountText.Text = string.Empty;
                    ClipboardChipCountText.Visibility = Visibility.Collapsed;
                }
            }
            if (!_isScreenshotCueActive)
            {
                _activeScreenshotFilePath = null;
                _pendingScreenshotPersistTask = null;
                ClearScreenshotCueThumbnail();
            }

            bool leavingNotification = previous?.Kind == EphemeralCueKind.NotificationBanner && !_isNotificationShowing;
            bool deferNotificationCollapse = leavingNotification && current == null && !_isExpanded && NotificationBanner != null && NotificationBanner.Visibility == Visibility.Visible;
            if (leavingNotification)
            {
                _notificationTargetTab = null;
                _notificationAction = null;
                if (NotifBannerActionBadge != null) NotifBannerActionBadge.Visibility = Visibility.Collapsed;
                if (NotifBannerPrimaryActionButton != null) NotifBannerPrimaryActionButton.Visibility = Visibility.Collapsed;
                if (NotifBannerSecondaryActionButton != null) NotifBannerSecondaryActionButton.Visibility = Visibility.Collapsed;
                if (!deferNotificationCollapse && NotificationBanner != null) NotificationBanner.Visibility = Visibility.Collapsed;
            }

            if (current == null)
            {
                if (!_isExpanded)
                {
                    if (deferNotificationCollapse)
                    {
                        int exitVer = ++_contentTransitionVersion;
                        AnimateContentFade(
                            NotificationBanner,
                            show: false,
                            wasVisible: true,
                            durationMs: 150,
                            delayMs: 0,
                            coldStartOffsetY: 0,
                            transitionVersion: exitVer,
                            onCompleted: () =>
                            {
                                if (ContentFadePolicy.ShouldExecuteCompletion(_contentTransitionVersion, exitVer) && !_isExpanded && !_isNotificationShowing)
                                {
                                    NotificationBanner.Visibility = Visibility.Collapsed;
                                    _activeStiffness = CloseSpringStiffness;
                                    _activeDamping = CloseSpringDamping;
                                    ResetContentVisualImmediate(CollapsedContent, 1.0f, 0.0f);
                                    CollapsedContent.Visibility = Visibility.Visible;
                                    UpdateCollapsedState();
                                    RecalculateTargetSize();
                                }
                            });
                    }
                    else
                    {
                        if (leavingNotification)
                        {
                            _activeStiffness = CloseSpringStiffness;
                            _activeDamping = CloseSpringDamping;
                            ResetContentVisualImmediate(CollapsedContent, 1.0f, 0.0f);
                            CollapsedContent.Visibility = Visibility.Visible;
                        }
                        UpdateCollapsedState();
                        if (leavingNotification)
                        {
                            RecalculateTargetSize();
                        }
                    }
                }
                SyncAudioWaveformState();
                return;
            }

            switch (current.Kind)
            {
                case EphemeralCueKind.NotificationBanner:
                    if (current.Payload is NotificationCuePayload notifPayload)
                    {
                        ApplyNotificationBannerCue(notifPayload);
                    }
                    break;

                case EphemeralCueKind.OsdHud:
                    if (leavingNotification && !_isExpanded)
                    {
                        ResetContentVisualImmediate(CollapsedContent, 1.0f, 0.0f);
                        CollapsedContent.Visibility = Visibility.Visible;
                    }
                    if (current.Payload is OsdCuePayload osdPayload)
                    {
                        ApplyOsdHudCue(osdPayload, wasOsdActive: previous?.Kind == EphemeralCueKind.OsdHud);
                    }
                    break;

                case EphemeralCueKind.DeviceAlert:
                    if (leavingNotification && !_isExpanded)
                    {
                        ResetContentVisualImmediate(CollapsedContent, 1.0f, 0.0f);
                        CollapsedContent.Visibility = Visibility.Visible;
                    }
                    if (current.Payload is DeviceAlertCuePayload devicePayload)
                    {
                        ApplyDeviceAlertCue(devicePayload);
                    }
                    break;

                case EphemeralCueKind.BatteryAlert:
                    if (leavingNotification && !_isExpanded)
                    {
                        ResetContentVisualImmediate(CollapsedContent, 1.0f, 0.0f);
                        CollapsedContent.Visibility = Visibility.Visible;
                    }
                    if (current.Payload is BatteryCuePayload batteryPayload)
                    {
                        ApplyBatteryAlertCue(batteryPayload);
                    }
                    break;

                case EphemeralCueKind.ClipboardChip:
                    if (leavingNotification && !_isExpanded)
                    {
                        ResetContentVisualImmediate(CollapsedContent, 1.0f, 0.0f);
                        CollapsedContent.Visibility = Visibility.Visible;
                    }
                    if (current.Payload is ClipboardChipCuePayload clipPayload)
                    {
                        ApplyClipboardChipCue(clipPayload);
                    }
                    break;

                case EphemeralCueKind.ScreenshotCue:
                    if (leavingNotification && !_isExpanded)
                    {
                        ResetContentVisualImmediate(CollapsedContent, 1.0f, 0.0f);
                        CollapsedContent.Visibility = Visibility.Visible;
                    }
                    if (current.Payload is ScreenshotCuePayload screenshotPayload)
                    {
                        ApplyScreenshotCue(screenshotPayload);
                    }
                    break;
            }
        }

        private void ApplyNotificationBannerCue(NotificationCuePayload payload)
        {
            if (_isExpanded) return;

            NotifBannerApp.Text = payload.AppName;
            NotifBannerTime.Text = DateTime.Now.ToString("HH:mm");
            NotifBannerTitle.Text = payload.Title;
            NotifBannerBody.Text = payload.Body;
            NotifBannerBody.Visibility = string.IsNullOrWhiteSpace(payload.Body) ? Visibility.Collapsed : Visibility.Visible;
            NotifBannerIcon.Glyph = payload.Glyph;
            if (NotifBannerIconBorder != null)
            {
                if (payload.SwatchColor.HasValue)
                {
                    Windows.UI.Color sc = payload.SwatchColor.Value;
                    NotifBannerIconBorder.Background = GetCachedBrush(sc.A, sc.R, sc.G, sc.B);
                    NotifBannerIcon.Visibility = Visibility.Collapsed;
                }
                else
                {
                    NotifBannerIconBorder.Background = GetCachedBrush(0x26, 0x38, 0xBD, 0xF8);
                    NotifBannerIcon.Visibility = Visibility.Visible;
                }
            }

            NotificationBannerAction resolvedAction = payload.Action;
            bool isBackgroundTrayAction = resolvedAction?.Kind == NotificationActionKind.BackgroundTrayApp;

            if (NotifBannerActionBadge != null && NotifBannerActionText != null)
            {
                bool showActionBadge = !isBackgroundTrayAction && !string.IsNullOrWhiteSpace(resolvedAction?.ActionLabel);
                NotifBannerActionBadge.Visibility = showActionBadge ? Visibility.Visible : Visibility.Collapsed;
                NotifBannerActionText.Text = showActionBadge ? resolvedAction.ActionLabel : "";
            }

            if (NotifBannerPrimaryActionButton != null)
            {
                NotifBannerPrimaryActionButton.Visibility = isBackgroundTrayAction ? Visibility.Visible : Visibility.Collapsed;
                if (isBackgroundTrayAction)
                {
                    string targetApp = string.IsNullOrWhiteSpace(resolvedAction.TargetAppDisplayName)
                        ? "background app"
                        : resolvedAction.TargetAppDisplayName;
                    if (NotifBannerPrimaryActionText != null)
                    {
                        NotifBannerPrimaryActionText.Text = "End task";
                    }
                    AutomationProperties.SetName(NotifBannerPrimaryActionButton, $"End task for {targetApp}");
                }
            }

            if (NotifBannerSecondaryActionButton != null)
            {
                bool showAllowButton = resolvedAction?.Kind == NotificationActionKind.OpenDataGuard &&
                    DataGuardAppResolver.IsValidWindowsExecutablePath(resolvedAction.BlockedAppPath, out _);
                bool showMuteButton = isBackgroundTrayAction &&
                    !string.IsNullOrWhiteSpace(resolvedAction.TargetExecutableName);

                NotifBannerSecondaryActionButton.Visibility = (showAllowButton || showMuteButton)
                    ? Visibility.Visible
                    : Visibility.Collapsed;

                if (showAllowButton)
                {
                    string allowTarget = string.IsNullOrWhiteSpace(resolvedAction.BlockedAppName)
                        ? "blocked app"
                        : resolvedAction.BlockedAppName;
                    NotifBannerSecondaryActionButton.Background = GetCachedBrush(0x26, 0x14, 0xB8, 0xA6);
                    NotifBannerSecondaryActionButton.BorderBrush = GetCachedBrush(0, 0, 0, 0);
                    if (NotifBannerSecondaryActionText != null)
                    {
                        NotifBannerSecondaryActionText.Text = "Allow";
                        NotifBannerSecondaryActionText.Foreground = GetCachedBrush(0xFF, 0x5E, 0xEA, 0xD4);
                    }
                    AutomationProperties.SetName(NotifBannerSecondaryActionButton, $"Allow {allowTarget}");
                }
                else if (showMuteButton)
                {
                    string muteTarget = string.IsNullOrWhiteSpace(resolvedAction.TargetAppDisplayName)
                        ? resolvedAction.TargetExecutableName
                        : resolvedAction.TargetAppDisplayName;
                    NotifBannerSecondaryActionButton.Background = GetCachedBrush(0x22, 0xFF, 0xFF, 0xFF);
                    NotifBannerSecondaryActionButton.BorderBrush = GetCachedBrush(0, 0, 0, 0);
                    if (NotifBannerSecondaryActionText != null)
                    {
                        NotifBannerSecondaryActionText.Text = "Mute";
                        NotifBannerSecondaryActionText.Foreground = GetCachedBrush(0xFF, 0xCB, 0xD5, 0xE1);
                    }
                    AutomationProperties.SetName(NotifBannerSecondaryActionButton, $"Mute {muteTarget}");
                }
            }

            if (NotificationBannerActionButton != null)
            {
                AutomationProperties.SetName(NotificationBannerActionButton, $"{NotifBannerApp.Text}: {NotifBannerTitle.Text}");
            }

            _contentTransitionVersion++;
            CancelPendingHoverExpand(recalculateSize: false);
            _notificationAction = resolvedAction;
            _notificationTargetTab = payload.TargetTab;

            // Preserve hard modal precedence for recording / voice listening.
            if (!_isRecordingActive && !_isVoiceListeningActive)
            {
                ResetContentVisualImmediate(CollapsedContent, 1.0f, 0.0f);
                ResetContentVisualImmediate(ExpandedContent, 1.0f, 0.0f);
                CollapsedContent.Visibility = Visibility.Collapsed;
                ExpandedContent.Visibility = Visibility.Collapsed;
                AnimateContentFade(
                    NotificationBanner,
                    show: true,
                    wasVisible: NotificationBanner.Visibility == Visibility.Visible,
                    durationMs: 140,
                    delayMs: 0,
                    coldStartOffsetY: 4,
                    transitionVersion: _contentTransitionVersion);
            }

            _accessibilityAnnouncer?.AnnounceAlert(
                AccessibilityAnnouncementPolicy.FormatNotificationBanner(
                    NotifBannerApp.Text,
                    NotifBannerTitle.Text,
                    NotifBannerBody.Text),
                AccessibilityAnnouncementPolicy.NotificationActivityId);
            SyncAudioWaveformState();
            SyncActiveTimers();

            _activeStiffness = OpenSpringStiffness;
            _activeDamping = OpenSpringDamping;
            RecalculateTargetSize();
        }

        private void ApplyOsdHudCue(OsdCuePayload payload, bool wasOsdActive)
        {
            _activeOsdMode = payload.Mode;
            int clamped = Math.Clamp(payload.Percent, 0, 100);
            _suppressOsdSlider = true;
            try
            {
                if (payload.Mode == "Volume")
                {
                    string nextOsdGlyph = payload.IsMuted || clamped == 0 ? "\uE74F" : (clamped < 35 ? "\uE993" : (clamped < 70 ? "\uE994" : "\uE767"));
                    if (!string.Equals(OsdHudIcon.Glyph, nextOsdGlyph, StringComparison.Ordinal))
                    {
                        KineticIconAnimator.PlayGlyphCrossfadeSwap(OsdHudIcon, nextOsdGlyph);
                    }
                    else
                    {
                        OsdHudIcon.Glyph = nextOsdGlyph;
                        if (!wasOsdActive || payload.IsMuted)
                        {
                            KineticIconAnimator.PlayScaleSpringPop(OsdHudIcon);
                        }
                    }
                    var brush = payload.IsMuted ? GetCachedBrush(255, 248, 113, 113) : GetCachedBrush(255, 56, 189, 248);
                    OsdHudIcon.Foreground = brush;
                    OsdHudSlider.Foreground = brush;
                    OsdHudSlider.Value = payload.IsMuted ? 0 : clamped;
                    AutomationProperties.SetName(OsdHudSlider, "Volume");
                    OsdHudValueText.Text = payload.IsMuted ? "0%" : $"{clamped}%";
                }
                else
                {
                    string nextOsdGlyph = "\uE706";
                    if (!string.Equals(OsdHudIcon.Glyph, nextOsdGlyph, StringComparison.Ordinal))
                    {
                        KineticIconAnimator.PlayGlyphCrossfadeSwap(OsdHudIcon, nextOsdGlyph);
                    }
                    else
                    {
                        OsdHudIcon.Glyph = nextOsdGlyph;
                        if (!wasOsdActive)
                        {
                            KineticIconAnimator.PlayScaleSpringPop(OsdHudIcon);
                        }
                    }
                    var brush = GetCachedBrush(255, 251, 191, 36);
                    OsdHudIcon.Foreground = brush;
                    OsdHudSlider.Foreground = brush;
                    OsdHudSlider.Value = clamped;
                    AutomationProperties.SetName(OsdHudSlider, "Brightness");
                    OsdHudValueText.Text = $"{clamped}%";
                }
            }
            finally
            {
                _suppressOsdSlider = false;
            }

            UpdateCollapsedState();

            _accessibilityAnnouncer?.AnnounceTransientValue(
                AccessibilityAnnouncementPolicy.FormatOsdValue(payload.Mode, clamped, payload.IsMuted),
                AccessibilityAnnouncementPolicy.GetOsdActivityId(payload.Mode),
                AccessibilityAnnouncementPolicy.DefaultOsdDebounceMs);
        }

        private void ApplyDeviceAlertCue(DeviceAlertCuePayload payload)
        {
            _deviceAlertTargetTab = payload.TargetTab;

            DeviceAlertCueVisual visual = SemanticCuePolicy.ResolveDeviceAlertVisual(payload.Title, payload.Subtitle, payload.Glyph);
            DeviceAlertIconBg.Fill = GetCachedBrush(48, payload.Accent.R, payload.Accent.G, payload.Accent.B);
            KineticIconAnimator.PlayGlyphCrossfadeSwap(DeviceAlertIcon, visual.Glyph);
            KineticIconAnimator.PlayRotationNudge(DeviceAlertIcon, 10.0f);
            var accentBrush = GetCachedBrush(payload.Accent.A, payload.Accent.R, payload.Accent.G, payload.Accent.B);
            DeviceAlertIcon.Foreground = accentBrush;
            if (DeviceAlertStateIndicator != null)
            {
                bool showIndicator = visual.State == SemanticCueState.Active
                    || visual.State == SemanticCueState.Warning
                    || visual.State == SemanticCueState.Critical;
                DeviceAlertStateIndicator.Background = accentBrush;
                DeviceAlertStateIndicator.Width = visual.State == SemanticCueState.Critical ? 12 : 10;
                DeviceAlertStateIndicator.Visibility = showIndicator ? Visibility.Visible : Visibility.Collapsed;
            }
            DeviceAlertSubtitle.Text = visual.ValueText;
            DeviceAlertSubtitle.Foreground = accentBrush;
            DeviceAlertSubtitle.Visibility = string.IsNullOrWhiteSpace(visual.ValueText)
                ? Visibility.Collapsed
                : Visibility.Visible;

            UpdateCollapsedState();

            _accessibilityAnnouncer?.AnnounceAlert(
                AccessibilityAnnouncementPolicy.FormatDeviceAlert(payload.Title, payload.Subtitle),
                AccessibilityAnnouncementPolicy.DeviceAlertActivityId);
        }

        private void ApplyBatteryAlertCue(BatteryCuePayload payload)
        {
            UpdateCollapsedState();

            _accessibilityAnnouncer?.AnnounceAlert(
                AccessibilityAnnouncementPolicy.FormatBatteryAlert(
                    payload.StateLabel ?? _lastBatteryStateLabel,
                    payload.BatteryText ?? _lastBatteryPercentText),
                AccessibilityAnnouncementPolicy.BatteryAlertActivityId);
        }

        private void ApplyClipboardChipCue(ClipboardChipCuePayload payload)
        {
            _clipboardChipBatchCount = Math.Max(1, payload.BatchCount);

            if (ClipboardChipIcon != null)
            {
                ClipboardChipIcon.Glyph = payload.IsImage ? SemanticCuePolicy.ImageCopyGlyph : SemanticCuePolicy.CopyGlyph;
                KineticIconAnimator.PlayScaleSpringPop(ClipboardChipIcon);
                KineticIconAnimator.PlayRotationNudge(ClipboardChipIcon, 10.0f);
            }
            if (ClipboardChipCheckIcon != null)
            {
                KineticIconAnimator.PlayScaleSpringPop(ClipboardChipCheckIcon);
            }
            if (ClipboardChipCountText != null)
            {
                if (_clipboardChipBatchCount > 1)
                {
                    ClipboardChipCountText.Text = $"Copied ({_clipboardChipBatchCount})";
                    ClipboardChipCountText.Visibility = Visibility.Visible;
                }
                else
                {
                    ClipboardChipCountText.Text = string.Empty;
                    ClipboardChipCountText.Visibility = Visibility.Collapsed;
                }
            }

            UpdateCollapsedState();

            string announcement = _clipboardChipBatchCount > 1
                ? $"Copied ({_clipboardChipBatchCount}) items to clipboard"
                : (payload.IsImage ? "Image copied to clipboard" : "Copied to clipboard");
            _accessibilityAnnouncer?.AnnounceStatus(announcement, actionCompleted: true);
        }

        private void ApplyScreenshotCue(ScreenshotCuePayload payload)
        {
            if (payload == null) return;

            _activeScreenshotFilePath = !string.IsNullOrWhiteSpace(payload.FilePath)
                ? payload.FilePath
                : _activeScreenshotFilePath;
            _pendingScreenshotPersistTask = payload.PendingFilePathTask;

            if (payload.ThumbnailBitmap != null)
            {
                _ = ApplyScreenshotCueThumbnailAsync(payload.ThumbnailBitmap, payload.Generation);
            }
            else if (ScreenshotCueThumbnail != null && ScreenshotCueThumbnail.Visibility != Visibility.Visible && ScreenshotCueFallbackIcon != null)
            {
                ScreenshotCueFallbackIcon.Visibility = Visibility.Visible;
            }

            UpdateCollapsedState();
            _accessibilityAnnouncer?.AnnounceStatus("Screenshot captured", actionCompleted: true);
        }

        private async Task ApplyScreenshotCueThumbnailAsync(Windows.Graphics.Imaging.SoftwareBitmap thumbBitmap, long generation)
        {
            if (thumbBitmap == null) return;
            try
            {
                var source = new SoftwareBitmapSource();
                await source.SetBitmapAsync(thumbBitmap);

                if (generation != _screenshotCueGeneration || !_isScreenshotCueActive || _hardwareMonitorsDisposed)
                {
                    try { source.Dispose(); } catch { }
                    return;
                }

                var previous = _screenshotCueThumbnailSource;
                _screenshotCueThumbnailSource = source;
                if (ScreenshotCueThumbnail != null)
                {
                    ScreenshotCueThumbnail.Source = source;
                    ScreenshotCueThumbnail.Visibility = Visibility.Visible;
                }
                if (ScreenshotCueFallbackIcon != null)
                {
                    ScreenshotCueFallbackIcon.Visibility = Visibility.Collapsed;
                }

                if (previous != null && !ReferenceEquals(previous, source))
                {
                    try { previous.Dispose(); } catch { }
                }
            }
            catch
            {
                if (ScreenshotCueThumbnail != null) ScreenshotCueThumbnail.Visibility = Visibility.Collapsed;
                if (ScreenshotCueFallbackIcon != null) ScreenshotCueFallbackIcon.Visibility = Visibility.Visible;
            }
            finally
            {
                try { thumbBitmap.Dispose(); } catch { }
            }
        }

        private void ClearScreenshotCueThumbnail()
        {
            if (ScreenshotCueThumbnail != null)
            {
                ScreenshotCueThumbnail.Source = null;
                ScreenshotCueThumbnail.Visibility = Visibility.Collapsed;
            }
            if (ScreenshotCueFallbackIcon != null)
            {
                ScreenshotCueFallbackIcon.Visibility = Visibility.Visible;
            }
            if (_screenshotCueThumbnailSource != null)
            {
                try { _screenshotCueThumbnailSource.Dispose(); } catch { }
                _screenshotCueThumbnailSource = null;
            }
        }

        private void HideNotificationBanner(bool restorePreviousFocus = false)
        {
            if (_cueCoordinator?.ActiveCueKind == EphemeralCueKind.NotificationBanner)
            {
                _cueCoordinator.DismissActive(promoteNext: true);
            }
            else
            {
                _isNotificationShowing = false;
                _notificationTargetTab = null;
                _notificationAction = null;
                if (NotifBannerActionBadge != null) NotifBannerActionBadge.Visibility = Visibility.Collapsed;
                if (NotifBannerPrimaryActionButton != null) NotifBannerPrimaryActionButton.Visibility = Visibility.Collapsed;
                if (NotifBannerSecondaryActionButton != null) NotifBannerSecondaryActionButton.Visibility = Visibility.Collapsed;
                if (NotificationBanner != null) NotificationBanner.Visibility = Visibility.Collapsed;
            }

            if (_isExpanded)
            {
                ResetContentVisualImmediate(ExpandedContent, 1.0f, 0.0f);
                ExpandedContent.Visibility = Visibility.Visible;
                SelectTabUI(_activeTab);
                RecalculateTargetSize();
                SyncAudioWaveformState();
            }
            else if (!_isNotificationShowing)
            {
                if (restorePreviousFocus || _focusCoordinator.IsInputFocusPromoted || _focusCoordinator.IsIslandForeground(_hwnd))
                {
                    _focusCoordinator.DemoteInputFocus(_hwnd, restorePreviousFocus: true);
                }
            }
        }

        private void NotificationBanner_PointerEntered(object sender, PointerRoutedEventArgs e)
        {
            _cueCoordinator?.SetPointerHovered(true);
        }

        private void NotificationBanner_PointerExited(object sender, PointerRoutedEventArgs e)
        {
            _cueCoordinator?.SetPointerHovered(false);
        }

        private void NotificationBanner_GotFocus(object sender, RoutedEventArgs e)
        {
            _cueCoordinator?.SetFocusPaused(true);
        }

        private void NotificationBanner_LostFocus(object sender, RoutedEventArgs e)
        {
            var focused = RootLayout?.XamlRoot != null
                ? FocusManager.GetFocusedElement(RootLayout.XamlRoot) as DependencyObject
                : null;
            if (!IsDescendantOf(focused, NotificationBanner))
            {
                _cueCoordinator?.SetFocusPaused(false);
            }
        }

        private void NotificationBanner_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (!_isNotificationShowing) return;
            var origSource = e.OriginalSource as DependencyObject;
            if ((e.Key == VirtualKey.Enter || e.Key == VirtualKey.Space) &&
                !IsDescendantOf(origSource, DismissNotificationButton) &&
                !IsDescendantOf(origSource, NotifBannerPrimaryActionButton) &&
                !IsDescendantOf(origSource, NotifBannerSecondaryActionButton))
            {
                e.Handled = true;
                ActivateNotificationBanner(IslandActivationSource.KeyboardHotkey);
            }
        }

        private void ActivateNotificationBanner(IslandActivationSource activationSource)
        {
            NotificationBannerAction activeAction = _notificationAction;
            string targetTab = ResolveCollapsedTargetTab();

            if (activeAction?.Kind == NotificationActionKind.LaunchMeetingUrl &&
                CalendarMeetingHelper.TryParseAllowedMeetingUri(activeAction.MeetingUrl, out Uri meetingUri))
            {
                _cueCoordinator?.DismissActive(promoteNext: true);

                RunUiAction("LaunchMeetingFromBanner", async () =>
                {
                    try
                    {
                        await Launcher.LaunchUriAsync(meetingUri);
                    }
                    catch { }
                });
                return;
            }

            _cueCoordinator?.ClearAll();

            if (activeAction?.Kind == NotificationActionKind.OpenDataGuard)
            {
                ExpandIsland("DataGuard", activationSource);
                return;
            }

            ExpandIsland(targetTab, activationSource);
        }

        private void NotificationBannerActionButton_Click(object sender, RoutedEventArgs e)
        {
            var source = sender is Control ctrl && ctrl.FocusState == FocusState.Keyboard
                ? IslandActivationSource.KeyboardHotkey
                : IslandActivationSource.PointerClick;
            ActivateNotificationBanner(source);
        }

        private void NotifBannerPrimaryActionButton_Click(object sender, RoutedEventArgs e)
        {
            NotificationBannerAction activeAction = _notificationAction;
            HideNotificationBanner(restorePreviousFocus: true);

            if (activeAction?.Kind == NotificationActionKind.BackgroundTrayApp &&
                activeAction.TargetProcessId > 0)
            {
                int targetPid = activeAction.TargetProcessId;
                string exeName = activeAction.TargetExecutableName;
                string displayName = string.IsNullOrWhiteSpace(activeAction.TargetAppDisplayName)
                    ? BackgroundTrayTransitionMonitor.DeriveDisplayName(exeName)
                    : activeAction.TargetAppDisplayName;

                RunUiAction(nameof(NotifBannerPrimaryActionButton_Click), async () =>
                {
                    BackgroundTrayTransitionMonitor monitor = _backgroundTrayMonitor;
                    BackgroundTrayEndTaskOutcome outcome = monitor != null
                        ? await monitor.TryEndBackgroundProcessAsync(targetPid, exeName)
                        : BackgroundTrayEndTaskOutcome.Failed;

                    if (outcome == BackgroundTrayEndTaskOutcome.AccessDenied)
                    {
                        ShowNotificationBanner(
                            "BACKGROUND APP",
                            $"Couldn't end {displayName}",
                            "Administrator permission is required to stop this app.",
                            "\uE7BA",
                            targetTab: "System",
                            source: NotificationSource.Internal,
                            isPassive: false);
                    }
                    else if (outcome == BackgroundTrayEndTaskOutcome.Failed ||
                             outcome == BackgroundTrayEndTaskOutcome.ExcludedOrSystemProcess)
                    {
                        ShowNotificationBanner(
                            "BACKGROUND APP",
                            $"Couldn't end {displayName}",
                            "The background process could not be stopped.",
                            "\uE7BA",
                            targetTab: "System",
                            source: NotificationSource.Internal,
                            isPassive: false);
                    }
                    else
                    {
                        _accessibilityAnnouncer?.AnnounceStatus($"{displayName} stopped", actionCompleted: true);
                    }
                });
            }
        }

        private void NotifBannerSecondaryActionButton_Click(object sender, RoutedEventArgs e)
        {
            NotificationBannerAction activeAction = _notificationAction;
            HideNotificationBanner(restorePreviousFocus: true);

            if (activeAction?.Kind == NotificationActionKind.OpenDataGuard &&
                DataGuardAppResolver.IsValidWindowsExecutablePath(activeAction.BlockedAppPath, out _))
            {
                RunUiAction(nameof(NotifBannerSecondaryActionButton_Click), async () =>
                {
                    await AllowDataGuardBlockedAppAsync(activeAction.BlockedAppPath, activeAction.BlockedAppName);
                });
            }
            else if (activeAction?.Kind == NotificationActionKind.BackgroundTrayApp &&
                     !string.IsNullOrWhiteSpace(activeAction.TargetExecutableName))
            {
                string key = BackgroundTrayTransitionMonitor.NormalizeExecutableKey(activeAction.TargetExecutableName);
                if (!string.IsNullOrEmpty(key))
                {
                    _mutedBackgroundTrayApps.Add(key);
                    _backgroundTrayMonitor?.MuteApp(key);
                    SaveSettings();

                    string displayName = string.IsNullOrWhiteSpace(activeAction.TargetAppDisplayName)
                        ? BackgroundTrayTransitionMonitor.DeriveDisplayName(key)
                        : activeAction.TargetAppDisplayName;
                    _accessibilityAnnouncer?.AnnounceStatus($"Muted background alerts for {displayName}", actionCompleted: true);
                }
            }
        }

        private void DismissNotification_Click(object sender, RoutedEventArgs e)
        {
            bool isKeyboard = sender is Control ctrl && ctrl.FocusState == FocusState.Keyboard;
            HideNotificationBanner(restorePreviousFocus: isKeyboard);
        }

        // ====================================================================
        // 3. WINDOW CONFIGURATION, TASKBAR HIDING, APP ICON & SMOOTH PHYSICS
        // ====================================================================
        public void ShowWithoutActivation()
        {
            if (!_startupConfigurationComplete)
            {
                _startupConfigurationComplete = true;
                ConfigureWindowLayout();
            }

            if (_hwnd != IntPtr.Zero)
            {
                _focusCoordinator.ApplyNonActivatingStyle(_hwnd);
            }

            _appWindow?.Show(false);
            EnsureAlwaysOnTop(frameChanged: true);
        }

        private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
        {
            if (!_startupConfigurationComplete)
            {
                _startupConfigurationComplete = true;
                ConfigureWindowLayout();
            }

            if (args.WindowActivationState == WindowActivationState.Deactivated)
            {
                bool hasOpenPopups = _isPopupInputOverrideActive || HasOpenPopups();
                IntPtr currentForeground = GetForegroundWindow();
                bool isSameProcessForeground = IsWindowInCurrentProcess(currentForeground);

                if (_focusCoordinator.IsInputFocusPromoted && !hasOpenPopups && !isSameProcessForeground)
                {
                    _focusCoordinator.DemoteInputFocus(_hwnd, restorePreviousFocus: false);
                }

                if (_focusCoordinator.ShouldCollapseOnForegroundLoss(
                        isExpanded: _isExpanded,
                        isDragging: _isDraggingFromShelf || _isDraggingWindow,
                        hasOpenPopups: hasOpenPopups,
                        lastExpandTick: _lastExpandTick,
                        nowTick: Environment.TickCount64,
                        newForegroundHwnd: currentForeground,
                        isNewForegroundSameProcess: isSameProcessForeground))
                {
                    CollapseIsland(restorePreviousFocus: false, collapsedByOutsideClick: true);
                }

                EnsureAlwaysOnTop();
            }
            else if (_isExpanded)
            {
                // Window is now active/foreground: XAML PreviewKeyDown & KeyboardAccelerator handle Escape directly.
                UnregisterExpandedEscapeRawInput();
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

        private bool EnsureCleanWindowStyle()
        {
            if (_hwnd == IntPtr.Zero) return false;
            try
            {
                // Remove WS_THICKFRAME / WS_CAPTION so Windows 11 DWM never forces an 8px rectangular border around the pill
                int style = GetWindowLong(_hwnd, GWL_STYLE);
                int cleanStyle = (style & ~(WS_CAPTION | WS_THICKFRAME | WS_BORDER | WS_DLGFRAME | WS_SYSMENU)) | WS_POPUP | WS_VISIBLE;
                if (style != cleanStyle)
                {
                    SetWindowLong(_hwnd, GWL_STYLE, cleanStyle);
                    return true;
                }
            }
            catch { }
            return false;
        }

        private void StripDwmOuterFrame()
        {
            if (_hwnd == IntPtr.Zero) return;
            try
            {
                bool styleChanged = EnsureCleanWindowStyle();

                // Disable Windows 11 DWM transitions & 8px corner rounding so GPU CompositionGeometricClip owns all rendering
                int disableTransitions = 1;
                DwmSetWindowAttribute(_hwnd, DWMWA_TRANSITIONS_FORCEDISABLED, ref disableTransitions, sizeof(int));

                int cornerPref = DWMWCP_DONOTROUND;
                DwmSetWindowAttribute(_hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPref, sizeof(int));

                // Suppress Windows 11 DWM outer border & caption colors completely
                uint borderColor = DWMWA_COLOR_NONE;
                DwmSetWindowAttribute(_hwnd, DWMWA_BORDER_COLOR, ref borderColor, sizeof(uint));
                uint captionColor = DWMWA_COLOR_NONE;
                DwmSetWindowAttribute(_hwnd, DWMWA_CAPTION_COLOR, ref captionColor, sizeof(uint));

                // Extend DWM glass frame across the entire canvas so DirectComposition per-pixel alpha composes cleanly
                var margins = new MARGINS
                {
                    cxLeftWidth = -1,
                    cxRightWidth = -1,
                    cyTopHeight = -1,
                    cyBottomHeight = -1
                };
                DwmExtendFrameIntoClientArea(_hwnd, ref margins);

                if (styleChanged)
                {
                    // Flush GWL_STYLE changes immediately so Windows discards any cached non-client border frame
                    EnsureAlwaysOnTop(frameChanged: true);
                }
            }
            catch { }
        }

        private void UpdateWindowSwitcherVisibility(bool isExpanded)
        {
            if (_hwnd == IntPtr.Zero || _appWindow == null) return;
            try
            {
                bool showInSwitchers = _focusCoordinator.ShouldShowInTaskSwitcher(isExpanded, _alwaysShowInAltTab, _isRecordingActive);
                if (_appWindow.IsShownInSwitchers != showInSwitchers)
                {
                    _appWindow.IsShownInSwitchers = showInSwitchers;
                }

                int exStyle = GetWindowLong(_hwnd, GWL_EXSTYLE);
                int newExStyle = IslandTopMostCoordinator.ApplyOverlayExStyle(exStyle, showInSwitchers);
                newExStyle = _focusCoordinator.ApplyNoActivateFlag(newExStyle);
                bool exStyleChanged = newExStyle != exStyle;
                if (exStyleChanged)
                {
                    SetWindowLong(_hwnd, GWL_EXSTYLE, newExStyle);
                    StripDwmOuterFrame();
                }

                EnsureAlwaysOnTop(frameChanged: exStyleChanged);
            }
            catch { }
        }

        private void EnsureAlwaysOnTop()
        {
            EnsureAlwaysOnTop(frameChanged: false);
        }

        private void EnsureAlwaysOnTop(bool frameChanged)
        {
            if (_hwnd == IntPtr.Zero || _isHidden || _hardwareMonitorsDisposed) return;
            try
            {
                if (_appWindow?.Presenter is OverlappedPresenter presenter && !presenter.IsAlwaysOnTop)
                {
                    presenter.IsAlwaysOnTop = true;
                }

                _topMostCoordinator.EnsureTopMost(_hwnd, _isHidden, _hardwareMonitorsDisposed, HasOpenPopups(), frameChanged);
            }
            catch { }
        }

        private void RegisterTopMostForegroundHook()
        {
            if (_hardwareMonitorsDisposed || _topMostForegroundHook != IntPtr.Zero) return;
            try
            {
                _topMostForegroundWinEventProc ??= OnTopMostForegroundWinEvent;
                _topMostForegroundHook = SetWinEventHook(
                    EVENT_SYSTEM_FOREGROUND,
                    EVENT_SYSTEM_FOREGROUND,
                    IntPtr.Zero,
                    _topMostForegroundWinEventProc,
                    0,
                    0,
                    WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
            }
            catch { }
        }

        private void UnregisterTopMostForegroundHook()
        {
            if (_topMostForegroundHook == IntPtr.Zero) return;
            try
            {
                UnhookWinEvent(_topMostForegroundHook);
            }
            catch { }
            finally
            {
                _topMostForegroundHook = IntPtr.Zero;
            }
        }

        private void OnTopMostForegroundWinEvent(
            IntPtr hWinEventHook,
            uint eventType,
            IntPtr hwnd,
            int idObject,
            int idChild,
            uint dwEventThread,
            uint dwmsEventTime)
        {
            try
            {
                if (_hardwareMonitorsDisposed || _isHidden || _hwnd == IntPtr.Zero || hwnd == _hwnd) return;
                if (eventType != EVENT_SYSTEM_FOREGROUND) return;
                _autocorrectEngine?.ClearBuffer(resetSentenceStart: true, clearSessionIgnored: true);
                DispatcherQueue?.TryEnqueue(EnsureAlwaysOnTop);
            }
            catch (Exception ex)
            {
                UiExceptionGuard.LogException("MainWindow.OnTopMostForegroundWinEvent failed", ex);
            }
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
                EnsureNonClientInputSource();

                // Load custom IslandOS App Icon for window & system tray
                try
                {
                    string icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "IslandOS.ico");
                    if (File.Exists(icoPath))
                    {
                        _appWindow.SetIcon(icoPath);
                        TrayIcon.IconSource = new BitmapImage(new Uri(icoPath));
                    }
                }
                catch { }

                var presenter = _appWindow.Presenter as OverlappedPresenter;
                if (presenter != null)
                {
                    presenter.IsAlwaysOnTop = true;
                    presenter.SetBorderAndTitleBar(false, false);
                    presenter.IsMaximizable = false;
                    presenter.IsMinimizable = false;
                    presenter.IsResizable = false;
                }

                this.SystemBackdrop = new TransparentDirectCompositionBackdrop();
                EnsureShellVisualClip();

                // Dynamically hide from Alt+Tab when collapsed unless AlwaysShowInAltTab is enabled
                UpdateWindowSwitcherVisibility(_isExpanded);

                StripDwmOuterFrame();

                RefreshActiveMonitorBounds(updateMonitorSelector: true);
                StartDisplayAreaWatcher();

                UpdatePositionLockUI();
                if (_isExpanded) SelectTabUI(_activeTab);
                RecalculateTargetSize(immediate: true);
                PlaceCanvasWindow();
                EnsureAlwaysOnTop();
                RegisterTopMostForegroundHook();

                _hotkeyManager.AttachWindow(_hwnd);
                if (_hotkeySettingsLoaded)
                {
                    _hotkeyManager.ApplySettings(_hotkeyManager.GetSettingsSnapshot());
                }
                _subclassProc = new SubclassProc(WindowProc);
                SetWindowSubclass(_hwnd, _subclassProc, 1, IntPtr.Zero);
                RegisterClipboardFormatListener();

                // Event-driven OS callbacks for display brightness and USB device changes
                _brightnessNotifyHandle = BrightnessController.RegisterBrightnessNotification(_hwnd);
                _usbNotifyHandle = UsbDeviceMonitor.RegisterUsbDeviceNotification(_hwnd);

                // Hover/click-outside hit-testing timer only runs while expanded (saves CPU when idle)
                _instance = this;
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => _ = StartDeferredStartupAsync());
            }
            catch (Exception ex)
            {
                App.WriteCrashLog("MainWindow.ConfigureWindowLayout failed", ex);
            }
        }

        private void RegisterClipboardFormatListener()
        {
            if (_hwnd == IntPtr.Zero || _clipboardFormatListenerRegistered) return;
            try
            {
                _clipboardFormatListenerRegistered = AddClipboardFormatListener(_hwnd);
            }
            catch { }
        }

        private void UnregisterClipboardFormatListener()
        {
            if (!_clipboardFormatListenerRegistered || _hwnd == IntPtr.Zero) return;
            _clipboardFormatListenerRegistered = false;
            try
            {
                RemoveClipboardFormatListener(_hwnd);
            }
            catch { }
        }

        private void EnsureNonClientInputSource()
        {
            if (_nonClientInputSource != null || _appWindow == null) return;
            try
            {
                _nonClientInputSource = InputNonClientPointerSource.GetForWindowId(_appWindow.Id);
                _nonClientInputSource?.ClearRegionRects(NonClientRegionKind.Caption);
            }
            catch { }
        }

        private bool IsPointInInteractiveRegion(int screenX, int screenY)
        {
            if (_isDraggingWindow) return true;
            if (IslandLayoutMath.IsPointInsidePillBounds(screenX, screenY, _windowX, _windowY, _windowW, _windowH))
            {
                return true;
            }
            return _isPopupInputOverrideActive || HasOpenPopups();
        }

        private void UpdateCompositorPassthroughRegions(
            bool force = false,
            bool useTargetBounds = false,
            bool? hasOpenPopupOverride = null)
        {
            if (_appWindow == null || _hwnd == IntPtr.Zero) return;
            EnsureNonClientInputSource();
            if (_nonClientInputSource == null) return;

            if (hasOpenPopupOverride.HasValue)
            {
                _isPopupInputOverrideActive = hasOpenPopupOverride.Value;
            }

            try
            {
                bool hasOpenPopups = _isPopupInputOverrideActive || HasOpenPopups();
                bool allowPassthrough = !_isDraggingWindow && !hasOpenPopups;

                PassthroughRegionRect[] nextRects;
                if (!allowPassthrough)
                {
                    nextRects = Array.Empty<PassthroughRegionRect>();
                }
                else
                {
                    double scale = IslandLayoutMath.NormalizeDpiScale(_dpiScale > 0 ? _dpiScale : GetDpiScale());
                    int canvasW = _canvasW > 0 ? _canvasW : (int)Math.Round(CanvasLogicalW * scale);
                    int canvasH = _canvasH > 0 ? _canvasH : (int)Math.Round(CanvasLogicalH * scale);
                    double activeWidthDip = useTargetBounds ? _targetWidth : _currentWidth;
                    double activeHeightDip = useTargetBounds ? _targetHeight : _currentHeight;
                    double activeRadiusDip = useTargetBounds ? _targetRadius : _currentRadius;

                    PillRegionBounds activePill = IslandLayoutMath.ComputePillRegionBounds(
                        activeWidthDip,
                        activeHeightDip,
                        activeRadiusDip,
                        scale,
                        canvasW,
                        CanvasLogicalW,
                        CanvasLogicalH,
                        _shellTopInsetDip);

                    nextRects = IslandLayoutMath.ComputePassthroughRects(
                        canvasW,
                        canvasH,
                        activePill.Left,
                        activePill.Top,
                        activePill.Width,
                        activePill.Height,
                        allowPassthrough: true);
                }

                if (!force && _hasAppliedPassthroughState &&
                    IslandLayoutMath.ArePassthroughRectsEqual(nextRects, _lastPassthroughRects))
                {
                    return;
                }

                _nonClientInputSource.ClearRegionRects(NonClientRegionKind.Caption);

                if (nextRects.Length == 0)
                {
                    _nonClientInputSource.ClearRegionRects(NonClientRegionKind.Passthrough);
                }
                else
                {
                    var winRects = new Windows.Graphics.RectInt32[nextRects.Length];
                    for (int i = 0; i < nextRects.Length; i++)
                    {
                        PassthroughRegionRect r = nextRects[i];
                        winRects[i] = new Windows.Graphics.RectInt32(r.X, r.Y, r.Width, r.Height);
                    }
                    _nonClientInputSource.SetRegionRects(NonClientRegionKind.Passthrough, winRects);
                }

                _lastPassthroughRects = nextRects;
                _hasAppliedPassthroughState = true;
            }
            catch { }
        }

        private void WindowPopup_Opened(object sender, object e)
        {
            CancelPendingHoverExpand(recalculateSize: !_isExpanded);
            UpdateCompositorPassthroughRegions(hasOpenPopupOverride: true);
        }

        private void WindowPopup_Closed(object sender, object e)
        {
            _isPopupInputOverrideActive = false;
            UpdateCompositorPassthroughRegions(hasOpenPopupOverride: false);
            if (HasOpenPopups())
            {
                DispatcherQueue?.TryEnqueue(() =>
                {
                    UpdateCompositorPassthroughRegions();
                    EnsureAlwaysOnTop();
                    ScheduleHoverCollapseIfCursorOutside();
                });
            }
            else
            {
                EnsureAlwaysOnTop();
                ScheduleHoverCollapseIfCursorOutside();
            }
        }

        private IntPtr WindowProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, uint uIdSubclass, IntPtr dwRefData)
        {
            try
            {
                if (uMsg == WM_NCCALCSIZE && wParam != IntPtr.Zero)
                {
                    return IntPtr.Zero;
                }
                else if (uMsg == WM_ERASEBKGND)
                {
                    return (IntPtr)1;
                }
                else if (uMsg == WM_MOUSEACTIVATE)
                {
                    if (!_focusCoordinator.ShouldAllowMouseActivation())
                    {
                        if (_isExpanded && GetCursorPos(out POINT clickPt))
                        {
                            var textInput = FindEditableTextInputAtScreenPoint(clickPt.X, clickPt.Y);
                            if (textInput != null)
                            {
                                PromoteInputFocusForTextInput(textInput);
                            }
                        }

                        if (!_focusCoordinator.ShouldAllowMouseActivation())
                        {
                            return (IntPtr)MA_NOACTIVATE;
                        }
                    }
                }
                else if (uMsg == WM_NCHITTEST)
                {
                    int screenX = (short)(lParam.ToInt64() & 0xFFFF);
                    int screenY = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                    if (!IsPointInInteractiveRegion(screenX, screenY))
                    {
                        return (IntPtr)HTTRANSPARENT;
                    }
                }
                else if (uMsg == 0x0312) // WM_HOTKEY
                {
                    if (_capturingHotkeyAction == null)
                    {
                        int hotkeyId = wParam.ToInt32();
                        if (_hotkeyManager.TryResolveAction(hotkeyId, out var hotkeyAction))
                        {
                            if (hotkeyAction == HotkeyAction.ToggleIsland)
                            {
                                ToggleIslandVisibility(IslandActivationSource.KeyboardHotkey);
                            }
                            else if (hotkeyAction == HotkeyAction.QuickCommand)
                            {
                                _focusCoordinator.CapturePreviousForegroundWindow(_hwnd);
                                DispatcherQueue.TryEnqueue(OpenQuickCommandBarFromHotkey);
                            }
                            else if (hotkeyAction == HotkeyAction.PinActiveWindow)
                            {
                                _focusCoordinator.CapturePreviousForegroundWindow(_hwnd);
                                DispatcherQueue.TryEnqueue(HandlePinActiveWindowHotkey);
                            }
                            else if (hotkeyAction == HotkeyAction.ToggleKeepAwake)
                            {
                                DispatcherQueue.TryEnqueue(HandleToggleKeepAwakeHotkey);
                            }
                            else if (hotkeyAction == HotkeyAction.PickColor)
                            {
                                _focusCoordinator.CapturePreviousForegroundWindow(_hwnd);
                                DispatcherQueue.TryEnqueue(() => _ = LaunchColorPickerAsync());
                            }
                            else if (hotkeyAction == HotkeyAction.LiveTextCopy)
                            {
                                _focusCoordinator.CapturePreviousForegroundWindow(_hwnd);
                                DispatcherQueue.TryEnqueue(() => _ = LaunchLiveTextAsync());
                            }
                            else if (hotkeyAction == HotkeyAction.VoiceDictate || hotkeyAction == HotkeyAction.VoiceAssistant)
                            {
                                _focusCoordinator.CapturePreviousForegroundWindow(_hwnd);
                                DispatcherQueue.TryEnqueue(() => HandleVoiceHotkey((int)hotkeyAction));
                            }
                            else
                            {
                                DispatcherQueue.TryEnqueue(() => HandleRecorderHotkey((int)hotkeyAction));
                            }
                        }
                    }
                }
                else if (uMsg == WM_CLIPBOARDUPDATE)
                {
                    DispatcherQueue?.TryEnqueue(() => _ = CaptureCurrentClipboardAsync());
                }
                else if (uMsg == WM_POWERBROADCAST && wParam == (IntPtr)PBT_POWERSETTINGCHANGE && lParam != IntPtr.Zero)
                {
                    if (BrightnessController.TryParsePowerBroadcastBrightness(lParam, out int brightnessPercent))
                    {
                        DispatcherQueue.TryEnqueue(() => OnBrightnessPowerSettingChanged(brightnessPercent));
                    }
                }
                else if (uMsg == UsbDeviceMonitor.WM_DEVICECHANGE && lParam != IntPtr.Zero)
                {
                    if (!_hardwareMonitorsDisposed && UsbDeviceMonitor.TryParseDeviceChange(wParam, lParam, out UsbDeviceChangeEvent rawUsb))
                    {
                        _ = Task.Run(() =>
                        {
                            if (_hardwareMonitorsDisposed) return;
                            UsbDeviceChangeEvent resolved = UsbDeviceMonitor.ResolveFriendlyName(rawUsb);
                            OnUsbDeviceChanged(resolved);
                        });
                    }
                }
                else if (uMsg == WM_INPUT && lParam != IntPtr.Zero)
                {
                    try
                    {
                        var header = default(RAWINPUTHEADER);
                        uint headerSize = (uint)Marshal.SizeOf<RAWINPUTHEADER>();
                        uint headerRead = GetRawInputData(lParam, RID_HEADER, ref header, ref headerSize, headerSize);
                        if (headerRead != uint.MaxValue &&
                            header.dwType == RIM_TYPEKEYBOARD &&
                            _expandedEscapeRawInputRegistered &&
                            _isExpanded)
                        {
                            HandleExpandedRawKeyboardInput(lParam);
                        }
                    }
                    catch (Exception ex)
                    {
                        App.WriteCrashLog("MainWindow.WindowProc WM_INPUT failed", ex);
                    }
                }
                else if (uMsg == WM_QUERYENDSESSION)
                {
                    StopActiveRecordingForShutdown(TimeSpan.FromSeconds(4));
                    return DefSubclassProc(hWnd, uMsg, wParam, lParam);
                }
                else if (uMsg == WM_ENDSESSION && wParam != IntPtr.Zero)
                {
                    StopActiveRecordingForShutdown(TimeSpan.FromSeconds(2));
                    _desktopUtilityController.Shutdown(unpinTrackedWindows: true);
                    return DefSubclassProc(hWnd, uMsg, wParam, lParam);
                }
                else if (uMsg == WM_DISPLAYCHANGE || uMsg == WM_SETTINGCHANGE)
                {
                    ScheduleDisplayTopologyRefresh();
                    DispatcherQueue.TryEnqueue(ScheduleTopLineContrastRefresh);
                }
                else if (uMsg == WM_DPICHANGED)
                {
                    uint newDpi = (uint)(wParam.ToInt64() & 0xFFFF);
                    double newScale = IslandLayoutMath.DpiToScale(newDpi);
                    bool hasSuggestedRect = false;
                    RECT suggestedRect = default;
                    if (lParam != IntPtr.Zero)
                    {
                        try
                        {
                            suggestedRect = Marshal.PtrToStructure<RECT>(lParam);
                            hasSuggestedRect = suggestedRect.Right > suggestedRect.Left && suggestedRect.Bottom > suggestedRect.Top;
                        }
                        catch { }
                    }

                    IntPtr result = DefSubclassProc(hWnd, uMsg, wParam, lParam);
                    _dpiScale = newScale;

                    if (_isDraggingWindow)
                    {
                        _canvasW = (int)Math.Round(CanvasLogicalW * _dpiScale);
                        _canvasH = (int)Math.Round(CanvasLogicalH * _dpiScale);
                    }
                    else if (_isPlacingWindow)
                    {
                        DispatcherQueue.TryEnqueue(() =>
                        {
                            PlaceCanvasWindow(dpiScaleOverride: newScale);
                            ScheduleTopLineContrastRefresh();
                        });
                    }
                    else
                    {
                        if (hasSuggestedRect)
                        {
                            int centerX = suggestedRect.Left + (suggestedRect.Right - suggestedRect.Left) / 2;
                            int centerY = suggestedRect.Top + (suggestedRect.Bottom - suggestedRect.Top) / 2;
                            var monitors = GetConnectedMonitors();
                            var active = IslandLayoutMath.FindMonitorForPoint(monitors, centerX, centerY, GetCachedMonitorInfo());
                            ApplyActiveMonitorInfo(active);
                        }
                        else
                        {
                            RefreshActiveMonitorBounds(updateMonitorSelector: false);
                        }

                        PlaceCanvasWindow(dpiScaleOverride: newScale);
                        DispatcherQueue.TryEnqueue(ScheduleTopLineContrastRefresh);
                    }
                    return result;
                }
                else if (uMsg == IslandTopMostCoordinator.WmWindowPosChanged)
                {
                    IntPtr result = DefSubclassProc(hWnd, uMsg, wParam, lParam);
                    if (!_isHidden && !_hardwareMonitorsDisposed && !HasOpenPopups() && _topMostCoordinator.IsTopMostStyleMissing(_hwnd))
                    {
                        DispatcherQueue?.TryEnqueue(EnsureAlwaysOnTop);
                    }
                    return result;
                }
                return DefSubclassProc(hWnd, uMsg, wParam, lParam);
            }
            catch (Exception ex)
            {
                App.WriteCrashLog($"MainWindow.WindowProc failed (uMsg=0x{uMsg:X4})", ex);
                try
                {
                    return DefSubclassProc(hWnd, uMsg, wParam, lParam);
                }
                catch (Exception fallbackEx)
                {
                    App.WriteCrashLog($"MainWindow.WindowProc fallback DefSubclassProc failed (uMsg=0x{uMsg:X4})", fallbackEx);
                    return IntPtr.Zero;
                }
            }
        }

        private DisplayMonitorInfo GetCachedMonitorInfo()
        {
            return new DisplayMonitorInfo(
                _activeMonitorId ?? string.Empty,
                "Display",
                _screenX,
                _screenY,
                Math.Max(1, _screenWidth),
                Math.Max(1, _screenHeight),
                string.IsNullOrEmpty(_activeMonitorId));
        }

        private void ApplyActiveMonitorInfo(DisplayMonitorInfo monitor)
        {
            _activeMonitorId = monitor.Id ?? string.Empty;
            _screenX = monitor.X;
            _screenY = monitor.Y;
            _screenWidth = Math.Max(1, monitor.Width);
            _screenHeight = Math.Max(1, monitor.Height);
        }

        private IReadOnlyList<DisplayMonitorInfo> GetConnectedMonitors()
        {
            var result = new List<DisplayMonitorInfo>();
            try
            {
                var all = DisplayArea.FindAll();
                if (all != null)
                {
                    int displayIndex = 1;
                    for (int i = 0; i < all.Count; i++)
                    {
                        var area = all[i];
                        if (area == null) continue;
                        var bounds = area.OuterBounds.Width > 0 && area.OuterBounds.Height > 0
                            ? area.OuterBounds
                            : area.WorkArea;
                        if (bounds.Width <= 0 || bounds.Height <= 0) continue;

                        string id = area.DisplayId.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        string primarySuffix = area.IsPrimary ? " • Primary" : string.Empty;
                        string label = $"Display {displayIndex} ({bounds.Width}×{bounds.Height}){primarySuffix}";
                        result.Add(new DisplayMonitorInfo(
                            id,
                            label,
                            bounds.X,
                            bounds.Y,
                            bounds.Width,
                            bounds.Height,
                            area.IsPrimary));
                        displayIndex++;
                    }
                }
            }
            catch { }

            if (result.Count == 0 && _hwnd != IntPtr.Zero)
            {
                try
                {
                    WindowId windowId = Win32Interop.GetWindowIdFromWindow(_hwnd);
                    var area = DisplayArea.GetFromWindowId(windowId, DisplayAreaFallback.Primary);
                    if (area != null)
                    {
                        var bounds = area.OuterBounds.Width > 0 && area.OuterBounds.Height > 0
                            ? area.OuterBounds
                            : area.WorkArea;
                        if (bounds.Width > 0 && bounds.Height > 0)
                        {
                            string id = area.DisplayId.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                            string label = $"Display 1 ({bounds.Width}×{bounds.Height}) • Primary";
                            result.Add(new DisplayMonitorInfo(id, label, bounds.X, bounds.Y, bounds.Width, bounds.Height, true));
                        }
                    }
                }
                catch { }
            }

            return result;
        }

        private DisplayMonitorInfo GetActiveMonitorBounds()
        {
            var monitors = GetConnectedMonitors();
            if (IslandLayoutMath.TrySelectTargetMonitor(monitors, _targetMonitorId, out var selected))
            {
                ApplyActiveMonitorInfo(selected);
                return selected;
            }
            return GetCachedMonitorInfo();
        }

        private void RefreshActiveMonitorBounds(bool updateMonitorSelector)
        {
            var monitors = GetConnectedMonitors();
            if (IslandLayoutMath.TrySelectTargetMonitor(monitors, _targetMonitorId, out var selected))
            {
                ApplyActiveMonitorInfo(selected);
            }

            if (updateMonitorSelector)
            {
                SyncDisplayMonitorSelector(monitors);
            }
        }

        private void SyncDisplayMonitorSelector(IReadOnlyList<DisplayMonitorInfo> monitors)
        {
            if (DisplayMonitorCombo == null) return;

            _isUpdatingMonitorList = true;
            try
            {
                DisplayMonitorCombo.Items.Clear();
                var autoItem = new ComboBoxItem
                {
                    Content = "Primary (Auto)",
                    Tag = string.Empty
                };
                DisplayMonitorCombo.Items.Add(autoItem);

                int selectedIndex = 0;
                if (monitors != null)
                {
                    for (int i = 0; i < monitors.Count; i++)
                    {
                        var monitor = monitors[i];
                        var item = new ComboBoxItem
                        {
                            Content = monitor.Label,
                            Tag = monitor.Id
                        };
                        DisplayMonitorCombo.Items.Add(item);

                        if (!string.IsNullOrWhiteSpace(_targetMonitorId) &&
                            string.Equals(monitor.Id, _targetMonitorId, StringComparison.OrdinalIgnoreCase))
                        {
                            selectedIndex = i + 1;
                        }
                    }
                }

                DisplayMonitorCombo.SelectedIndex = selectedIndex;
            }
            catch { }
            finally
            {
                _isUpdatingMonitorList = false;
            }
        }

        private void DisplayMonitorCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isLoadingSettings || _isUpdatingMonitorList || !_isUiInitialized || DisplayMonitorCombo == null)
            {
                return;
            }

            if (DisplayMonitorCombo.SelectedItem is ComboBoxItem item && item.Tag is string monitorId)
            {
                _targetMonitorId = monitorId ?? string.Empty;
                RefreshActiveMonitorBounds(updateMonitorSelector: false);
                PlaceCanvasWindow();
                SaveSettings();
            }
        }

        private void StartDisplayAreaWatcher()
        {
            if (_displayAreaWatcher != null) return;
            try
            {
                _displayAreaWatcher = DisplayArea.CreateWatcher();
                _displayAreaWatcher.Added += DisplayAreaWatcher_Changed;
                _displayAreaWatcher.Removed += DisplayAreaWatcher_Changed;
                _displayAreaWatcher.Updated += DisplayAreaWatcher_Changed;
                _displayAreaWatcher.Start();
            }
            catch
            {
                _displayAreaWatcher = null;
            }
        }

        private void StopDisplayAreaWatcher()
        {
            var watcher = _displayAreaWatcher;
            _displayAreaWatcher = null;
            if (watcher == null) return;

            try
            {
                watcher.Added -= DisplayAreaWatcher_Changed;
                watcher.Removed -= DisplayAreaWatcher_Changed;
                watcher.Updated -= DisplayAreaWatcher_Changed;
                if (watcher.Status == DisplayAreaWatcherStatus.Started ||
                    watcher.Status == DisplayAreaWatcherStatus.EnumerationCompleted)
                {
                    watcher.Stop();
                }
            }
            catch { }
        }

        private void DisplayAreaWatcher_Changed(DisplayAreaWatcher sender, DisplayArea args)
        {
            ScheduleDisplayTopologyRefresh();
        }

        private void ScheduleDisplayTopologyRefresh()
        {
            try
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_hardwareMonitorsDisposed || _displayChangeDebounceTimer == null) return;
                    _displayChangeDebounceTimer.Stop();
                    _displayChangeDebounceTimer.Start();
                });
            }
            catch { }
        }

        private void DisplayChangeDebounceTimer_Tick(object sender, object e)
        {
            _displayChangeDebounceTimer?.Stop();
            if (_hardwareMonitorsDisposed || _isDraggingWindow || _appWindow == null || _hwnd == IntPtr.Zero)
            {
                return;
            }

            RefreshActiveMonitorBounds(updateMonitorSelector: true);
            PlaceCanvasWindow();
        }

        private double TryComputeActualExpandedContentHeight()
        {
            if (ExpandedContent == null ||
                !ExpandedContent.IsLoaded ||
                ExpandedContent.XamlRoot == null ||
                ExpandedContent.Visibility != Visibility.Visible)
            {
                return 0;
            }

            if (_outgoingFadingPanel != null &&
                _activeVisiblePanel != null &&
                _outgoingFadingPanel != _activeVisiblePanel &&
                _outgoingFadingPanel.Visibility == Visibility.Visible)
            {
                if (TopNav != null &&
                    TopCommandBarContainer != null &&
                    ContentArea != null &&
                    _activeVisiblePanel.Visibility == Visibility.Visible &&
                    _activeVisiblePanel.ActualHeight > 0 &&
                    TopNav.ActualHeight > 0)
                {
                    return ExpandedContent.Margin.Top + ExpandedContent.Margin.Bottom +
                        TopNav.ActualHeight +
                        TopCommandBarContainer.ActualHeight +
                        ContentArea.Margin.Top + ContentArea.Margin.Bottom +
                        _activeVisiblePanel.ActualHeight;
                }

                return 0;
            }

            if (ExpandedContent.ActualHeight > 0)
            {
                return ExpandedContent.ActualHeight + ExpandedContent.Margin.Top + ExpandedContent.Margin.Bottom;
            }

            return 0;
        }

        private double MeasureExpandedHeight(double logicalWidth)
        {
            bool widthMatches = RootGrid != null && Math.Abs(RootGrid.Width - logicalWidth) < 1.0;
            double measuredContentHeight = widthMatches ? TryComputeActualExpandedContentHeight() : 0;
            double cachedHeight = 0;
            if (!string.IsNullOrEmpty(_activeTab))
            {
                _cachedExpandedTabHeights.TryGetValue(_activeTab, out cachedHeight);
            }

            double resolved = IslandLayoutMath.ResolveNonMeasuringExpandedHeight(
                measuredContentHeight,
                cachedHeight,
                _targetHeight,
                _isExpanded);

            if (measuredContentHeight > 0 && !string.IsNullOrEmpty(_activeTab))
            {
                _cachedExpandedTabHeights[_activeTab] = resolved;
            }

            SchedulePostLayoutExpandedHeightSync();
            return resolved;
        }

        private void EnsureTabPanelSizeTracking(FrameworkElement panel)
        {
            if (panel != null && _trackedTabPanelSizeChanged.Add(panel))
            {
                panel.SizeChanged += ActiveTabPanel_SizeChanged;
            }
        }

        private void ActiveTabPanel_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (_hardwareMonitorsDisposed || _isExiting || !_isExpanded || !ReferenceEquals(sender, _activeVisiblePanel))
            {
                return;
            }

            SchedulePostLayoutExpandedHeightSync();
        }

        private void SchedulePostLayoutExpandedHeightSync()
        {
            if (_expandedHeightSyncQueued || _hardwareMonitorsDisposed || _isExiting || DispatcherQueue == null)
            {
                return;
            }

            _expandedHeightSyncQueued = true;
            DispatcherQueue.TryEnqueue(
                Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal,
                ApplyPostLayoutExpandedHeight);
        }

        private void ApplyPostLayoutExpandedHeight()
        {
            _expandedHeightSyncQueued = false;
            if (_hardwareMonitorsDisposed ||
                _isExiting ||
                !_isExpanded ||
                ExpandedContent == null ||
                ExpandedContent.Visibility != Visibility.Visible)
            {
                return;
            }

            double contentH = TryComputeActualExpandedContentHeight();
            if (contentH <= 0)
            {
                return;
            }

            double clamped = IslandLayoutMath.ClampExpandedHeight(Math.Ceiling(contentH));
            if (!string.IsNullOrEmpty(_activeTab))
            {
                _cachedExpandedTabHeights[_activeTab] = clamped;
            }

            if (IslandLayoutMath.ShouldUpdateExpandedHeight(clamped, _targetHeight))
            {
                _targetHeight = Math.Round(clamped);
                if (!IsSystemAnimationsEnabled())
                {
                    StopSpringAnimation();
                    _currentHeight = _targetHeight;
                    _velH = 0;
                    ApplyTargetContainerLayout(forceCollapsedSync: false);
                    ApplyPillRegionAndVisuals();
                    UpdateCompositorPassthroughRegions();
                }
                else
                {
                    ApplyTargetContainerLayout(forceCollapsedSync: false);
                    UpdateCompositorPassthroughRegions(useTargetBounds: true);
                    StartSpringAnimation();
                }
            }
        }

        private void ExpandedContent_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (_hardwareMonitorsDisposed || _isExiting)
            {
                return;
            }

            if (_outgoingFadingPanel != null && _outgoingFadingPanel.Visibility == Visibility.Visible)
            {
                _pendingExpandedResizeAfterTabFade = true;
                SchedulePostLayoutExpandedHeightSync();
                return;
            }

            _pendingExpandedResizeAfterTabFade = false;
            ApplyExpandedContentSizeChanged(e.NewSize.Height);
        }

        private void ApplyExpandedContentSizeChanged(double newHeight)
        {
            double verticalMargin = ExpandedContent.Margin.Top + ExpandedContent.Margin.Bottom;
            if (IslandLayoutMath.ShouldApplyExpandedSizeChanged(
                    _isExpanded,
                    ExpandedContent.Visibility == Visibility.Visible,
                    newHeight,
                    verticalMargin,
                    _targetHeight,
                    out double newTargetHeight))
            {
                _targetHeight = Math.Round(newTargetHeight);
                if (!string.IsNullOrEmpty(_activeTab))
                {
                    _cachedExpandedTabHeights[_activeTab] = _targetHeight;
                }

                if (!IsSystemAnimationsEnabled())
                {
                    StopSpringAnimation();
                    _currentHeight = _targetHeight;
                    _velH = 0;
                    ApplyTargetContainerLayout();
                    ApplyPillRegionAndVisuals();
                    UpdateCompositorPassthroughRegions();
                }
                else
                {
                    ApplyTargetContainerLayout();
                    UpdateCompositorPassthroughRegions(useTargetBounds: true);
                    StartSpringAnimation();
                }
            }
        }

        private void NotificationBanner_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (_hardwareMonitorsDisposed ||
                _isExiting ||
                _isExpanded ||
                !_isNotificationShowing ||
                NotificationBanner?.Visibility != Visibility.Visible)
            {
                return;
            }

            double nextH = IslandLayoutMath.ComputeNotificationBannerHeight(e.NewSize.Height);
            if (Math.Abs(nextH - _targetHeight) > IslandLayoutMath.ExpandedHeightDeltaThresholdDip)
            {
                _targetHeight = nextH;
                _targetRadius = IslandLayoutMath.ComputeAdaptiveCornerRadius(false, true, false, _targetHeight);
                if (!IsSystemAnimationsEnabled())
                {
                    StopSpringAnimation();
                    _currentHeight = _targetHeight;
                    _currentRadius = _targetRadius;
                    _velH = _velR = 0;
                    ApplyTargetContainerLayout();
                    ApplyPillRegionAndVisuals();
                    UpdateCompositorPassthroughRegions();
                }
                else
                {
                    ApplyTargetContainerLayout();
                    UpdateCompositorPassthroughRegions(useTargetBounds: true);
                    StartSpringAnimation();
                }
            }
        }

        private bool IsTopBezelNotchActive()
        {
            return _collapsedShellStyle == CollapsedShellStyle.TopBezelNotch;
        }

        private static void ReportUiCompositionFailure(string stage, Exception ex)
        {
            UiExceptionGuard.LogException(stage, ex);
        }

        private void EnsureShellVisualClip()
        {
            if (_shellClipGeometry != null || ShellClipContainer == null) return;
            try
            {
                Visual shellVisual = ElementCompositionPreview.GetElementVisual(ShellClipContainer);
                if (shellVisual == null) return;

                var compositor = shellVisual.Compositor;
                var clipGeometry = compositor.CreateRoundedRectangleGeometry();
                var pathClipGeometry = compositor.CreatePathGeometry();
                var shellClip = compositor.CreateGeometricClip(clipGeometry);
                shellVisual.Clip = shellClip;

                if (ShellShadowHost != null)
                {
                    var shadowMaskFillBrush = compositor.CreateColorBrush(Microsoft.UI.Colors.White);
                    var shadowMaskShape = compositor.CreateSpriteShape(clipGeometry);
                    shadowMaskShape.FillBrush = shadowMaskFillBrush;

                    var shadowMaskVisual = compositor.CreateShapeVisual();
                    shadowMaskVisual.Shapes.Add(shadowMaskShape);

                    var shadowMaskSurface = compositor.CreateVisualSurface();
                    shadowMaskSurface.SourceVisual = shadowMaskVisual;
                    shadowMaskSurface.SourceOffset = Vector2.Zero;

                    var shadowMaskBrush = compositor.CreateSurfaceBrush(shadowMaskSurface);
                    shadowMaskBrush.Stretch = CompositionStretch.Fill;

                    var dropShadow = compositor.CreateDropShadow();
                    dropShadow.BlurRadius = 22f;
                    dropShadow.Offset = new Vector3(0f, 6f, 0f);
                    dropShadow.Color = Windows.UI.Color.FromArgb(190, 0, 0, 0);
                    dropShadow.Opacity = IsCollapsedTopLineActive() ? 0f : 1f;
                    dropShadow.Mask = shadowMaskBrush;

                    var shadowVisual = compositor.CreateSpriteVisual();
                    shadowVisual.Shadow = dropShadow;
                    ElementCompositionPreview.SetElementChildVisual(ShellShadowHost, shadowVisual);

                    _shellShadowMaskFillBrush = shadowMaskFillBrush;
                    _shellShadowMaskShape = shadowMaskShape;
                    _shellShadowMaskVisual = shadowMaskVisual;
                    _shellShadowMaskSurface = shadowMaskSurface;
                    _shellShadowMaskBrush = shadowMaskBrush;
                    _shellDropShadow = dropShadow;
                    _shellShadowVisual = shadowVisual;
                }

                _shellVisual = shellVisual;
                _shellClipGeometry = clipGeometry;
                _shellPathClipGeometry = pathClipGeometry;
                _shellClip = shellClip;
                _hasAppliedPillClip = false;
            }
            catch (Exception ex)
            {
                ReportUiCompositionFailure("MainWindow.EnsureShellVisualClip failed", ex);
            }
        }

        private void InvalidatePillClipCache()
        {
            _hasAppliedPillClip = false;
        }

        private void ApplyTargetContainerLayout(bool forceCollapsedSync = false)
        {
            double maxHeight = Math.Max(IslandLayoutMath.MinPillHeightDip, CanvasLogicalH - _shellTopInsetDip);
            double targetW = Math.Clamp(_targetWidth, IslandLayoutMath.MinPillWidthDip, CanvasLogicalW);
            double targetH = Math.Clamp(_targetHeight, IslandLayoutMath.MinPillHeightDip, maxHeight);
            bool flatTop = IsTopBezelNotchActive();
            double maxR = flatTop ? Math.Min(targetW / 2.0, targetH) : Math.Min(targetW, targetH) / 2.0;
            double targetR = Math.Clamp(_targetRadius, IslandLayoutMath.MinPillRadiusDip, Math.Max(IslandLayoutMath.MinPillRadiusDip, maxR));
            double borderW = Math.Max(targetW, Math.Clamp(_currentWidth, IslandLayoutMath.MinPillWidthDip, CanvasLogicalW));
            double borderH = Math.Max(targetH, Math.Clamp(_currentHeight, IslandLayoutMath.MinPillHeightDip, maxHeight));
            var corner = flatTop
                ? new CornerRadius(0, 0, targetR, targetR)
                : new CornerRadius(targetR);
            var topMargin = new Thickness(0, _shellTopInsetDip, 0, 0);

            if (RootBorder.Width != borderW) RootBorder.Width = borderW;
            if (RootBorder.Height != borderH) RootBorder.Height = borderH;
            if (RootBorder.CornerRadius != corner) RootBorder.CornerRadius = corner;
            if (RootBorder.Margin != topMargin) RootBorder.Margin = topMargin;

            if (_isExpanded)
            {
                if (RootGrid.Width != targetW) RootGrid.Width = targetW;
                if (!double.IsNaN(RootGrid.Height)) RootGrid.Height = double.NaN;
                if (RootGrid.MaxHeight != maxHeight) RootGrid.MaxHeight = maxHeight;
                if (RootGrid.CornerRadius != corner) RootGrid.CornerRadius = corner;
                if (RootGrid.Margin != topMargin) RootGrid.Margin = topMargin;
            }
            else if (_isNotificationShowing)
            {
                double bannerMaxHeight = Math.Min(IslandLayoutMath.MaxNotificationBannerHeightDip, maxHeight);
                if (RootGrid.Width != targetW) RootGrid.Width = targetW;
                if (!double.IsNaN(RootGrid.Height)) RootGrid.Height = double.NaN;
                if (RootGrid.MaxHeight != bannerMaxHeight) RootGrid.MaxHeight = bannerMaxHeight;
                if (RootGrid.CornerRadius != corner) RootGrid.CornerRadius = corner;
                if (RootGrid.Margin != topMargin) RootGrid.Margin = topMargin;
            }
            else
            {
                // Defer shrinking RootGrid while ExpandedContent is fading out during collapse to avoid text reflow.
                bool deferGridShrink = !forceCollapsedSync && ExpandedContent.Visibility == Visibility.Visible;
                if (!deferGridShrink)
                {
                    if (RootGrid.Width != targetW) RootGrid.Width = targetW;
                    if (RootGrid.Height != targetH) RootGrid.Height = targetH;
                    if (RootGrid.MaxHeight != maxHeight) RootGrid.MaxHeight = maxHeight;
                    if (RootGrid.CornerRadius != corner) RootGrid.CornerRadius = corner;
                    if (RootGrid.Margin != topMargin) RootGrid.Margin = topMargin;
                }
            }
        }

        private static bool IsInteractivePopup(Microsoft.UI.Xaml.Controls.Primitives.Popup popup)
        {
            if (popup == null || !popup.IsOpen) return false;
            if (popup.Child is ToolTip) return false;
            return true;
        }

        private bool HasOpenPopups()
        {
            if (_hardwareMonitorsDisposed) return false;
            try
            {
                var root = this.Content?.XamlRoot;
                if (root == null) return false;
                var popups = VisualTreeHelper.GetOpenPopupsForXamlRoot(root);
                for (int i = 0; i < popups.Count; i++)
                {
                    if (IsInteractivePopup(popups[i]))
                    {
                        return true;
                    }
                }
                return false;
            }
            catch (Exception ex)
            {
                if (_hardwareMonitorsDisposed) return false;
                UiExceptionGuard.LogException("MainWindow.HasOpenPopups failed", ex);
                return false;
            }
        }

        private void RecalculateTargetSize(bool immediate = false)
        {
            bool isCollapsedTopLine = false;
            bool isNotificationBanner = false;
            if (_isExpanded)
            {
                ExpandedTabLayoutSpec expandedLayout = IslandLayoutMath.ResolveExpandedTabLayout(
                    _activeTab,
                    _focusUiMode,
                    isPositionUnlocked: !_isPositionLocked);

                if (_effectiveFoldOverflowTabs != expandedLayout.FoldOverflowTabs)
                {
                    ApplyEffectiveTopNavOverflowVisibility(expandedLayout.FoldOverflowTabs, _activeTab);
                    UpdateNavSelectionIndicator(_activeTab, expandedLayout.FoldOverflowTabs, animate: false);
                }

                double logicalW = expandedLayout.ResolvedWidthDip;
                _targetWidth = logicalW;
                _targetHeight = MeasureExpandedHeight(logicalW);
            }
            else
            {
                CollapsedStatusBadgesState badges = GetCollapsedStatusBadgesState();
                CollapsedLayerDescriptor descriptor = ResolveCollapsedLayerDescriptor(badges);
                isCollapsedTopLine = descriptor.IsCollapsedTopLine;
                isNotificationBanner = descriptor.IsNotificationBanner;

                switch (descriptor.Layer)
                {
                    case CollapsedLayerKind.NotificationBanner:
                    {
                        double logicalW = _notificationAction?.Kind == NotificationActionKind.BackgroundTrayApp ? 452 : 410;
                        _targetWidth = logicalW;
                        _targetHeight = IslandLayoutMath.ComputeNotificationBannerHeight(NotificationBanner?.ActualHeight ?? 0);
                        break;
                    }
                    case CollapsedLayerKind.Recording:
                        _targetWidth = 368;
                        _targetHeight = 42;
                        break;
                    case CollapsedLayerKind.VoiceListening:
                        _targetWidth = VoicePillLiveText != null && VoicePillLiveText.Visibility == Visibility.Visible ? 268 : 128;
                        _targetHeight = 42;
                        break;
                    case CollapsedLayerKind.OsdHud:
                        _targetWidth = 208;
                        _targetHeight = 42;
                        break;
                    case CollapsedLayerKind.DeviceAlert:
                        _targetWidth = DeviceAlertSubtitle != null && DeviceAlertSubtitle.Visibility == Visibility.Visible && !string.IsNullOrWhiteSpace(DeviceAlertSubtitle.Text) ? 186 : 104;
                        _targetHeight = 42;
                        break;
                    case CollapsedLayerKind.BatteryAlert:
                        _targetWidth = 116;
                        _targetHeight = 42;
                        break;
                    case CollapsedLayerKind.ClipboardChip:
                        _targetWidth = _clipboardChipBatchCount > 1 ? 142 : 96;
                        _targetHeight = 42;
                        break;
                    case CollapsedLayerKind.ScreenshotCue:
                        _targetWidth = 182;
                        _targetHeight = 42;
                        break;
                    case CollapsedLayerKind.AutocorrectBar:
                        _targetWidth = AutocorrectChip2Btn != null && AutocorrectChip2Btn.Visibility == Visibility.Visible ? 330 : 256;
                        _targetHeight = 42;
                        break;
                    case CollapsedLayerKind.TopLine:
                        _targetWidth = 116;
                        _targetHeight = 9;
                        break;
                    case CollapsedLayerKind.Media:
                    {
                        bool hasTrackTitle = CollapsedTrackTitle != null && !string.IsNullOrWhiteSpace(CollapsedTrackTitle.Text);
                        CollapsedPillLayout mediaLayout = IslandLayoutMath.ComputeCollapsedMediaLayout(
                            hasTrackTitle,
                            badges,
                            IslandLayoutMath.DefaultCanvasLogicalWidth);
                        if (CollapsedTrackTitle != null)
                        {
                            CollapsedTrackTitle.MaxWidth = mediaLayout.TrackTitleMaxWidthDip;
                        }
                        _targetWidth = mediaLayout.TargetWidthDip;
                        _targetHeight = 42;
                        break;
                    }
                    default:
                    {
                        if (CollapsedTrackTitle != null)
                        {
                            CollapsedTrackTitle.MaxWidth = IslandLayoutMath.DefaultMediaTrackTitleMaxWidthDip;
                        }
                        _targetWidth = IslandLayoutMath.ComputeCollapsedDefaultWidth(badges, IslandLayoutMath.DefaultCanvasLogicalWidth);
                        _targetHeight = 42;
                        break;
                    }
                }

                if (!isNotificationBanner && _hoverIntentCoordinator.IsHoverSwellActive)
                {
                    (_targetWidth, _targetHeight) = _hoverIntentCoordinator.GetTargetSizeWithSwell(_targetWidth, _targetHeight);
                }
            }

            _targetRadius = IslandLayoutMath.ComputeAdaptiveCornerRadius(
                _isExpanded,
                isNotificationBanner,
                isCollapsedTopLine,
                _targetHeight);

            ApplyShellSurfaceForCurrentMode();

            bool effectiveImmediate = immediate || !IsSystemAnimationsEnabled();
            if (effectiveImmediate)
            {
                StopSpringAnimation();
                _currentWidth = _targetWidth;
                _currentHeight = _targetHeight;
                _currentRadius = _targetRadius;
                _velW = _velH = _velR = 0;
                ApplyTargetContainerLayout(forceCollapsedSync: true);
                ApplyPillRegionAndVisuals();
                UpdateCompositorPassthroughRegions();
            }
            else
            {
                ApplyTargetContainerLayout(forceCollapsedSync: false);
                UpdateCompositorPassthroughRegions(useTargetBounds: true);
                StartSpringAnimation();
            }
        }

        private void PlaceCanvasWindow(double? dpiScaleOverride = null)
        {
            if (_appWindow == null || _hwnd == IntPtr.Zero || _isPlacingWindow) return;

            _isPlacingWindow = true;
            try
            {
                _dpiScale = IslandLayoutMath.NormalizeDpiScale(dpiScaleOverride ?? GetDpiScale());
                var activeMonitor = GetCachedMonitorInfo();
                double effectiveOffsetY = IslandLayoutMath.ComputeEffectiveShellOffsetY(_collapsedShellStyle, _customOffsetY);
                _shellTopInsetDip = IslandLayoutMath.ComputeShellTopInsetDip(_collapsedShellStyle, effectiveOffsetY);
                double canvasOffsetY = Math.Max(0, effectiveOffsetY - _shellTopInsetDip);

                CanvasPlacementResult placement = IslandLayoutMath.ComputeClampedCanvasPlacement(
                    activeMonitor,
                    _customOffsetX,
                    canvasOffsetY,
                    _collapsedShellStyle == CollapsedShellStyle.TopEdgeLine || _collapsedShellStyle == CollapsedShellStyle.TopBezelNotch,
                    _dpiScale,
                    CanvasLogicalW,
                    CanvasLogicalH);

                _canvasW = placement.CanvasW;
                _canvasH = placement.CanvasH;
                _canvasX = placement.CanvasX;
                _canvasY = placement.CanvasY;

                _appWindow.MoveAndResize(new Windows.Graphics.RectInt32(_canvasX, _canvasY, _canvasW, _canvasH));
                StripDwmOuterFrame();
                EnsureShellVisualClip();
                ApplyTargetContainerLayout();
                InvalidatePillClipCache();
                ApplyPillRegionAndVisuals();
                UpdateCompositorPassthroughRegions(force: true);
                UpdatePositionCoordsLabel();
                EnsureAlwaysOnTop();
            }
            finally
            {
                _isPlacingWindow = false;
            }
        }

        private void UpdatePositionCoordsLabel()
        {
            if (PositionCoordsText == null) return;
            bool isTopDockedStyle = _collapsedShellStyle == CollapsedShellStyle.TopEdgeLine || _collapsedShellStyle == CollapsedShellStyle.TopBezelNotch;
            bool isDefault = Math.Abs(_customOffsetX) < 2 && (isTopDockedStyle ? Math.Abs(_customOffsetY) < 2 : Math.Abs(_customOffsetY - 8) < 2);
            string lockTag = _isPositionLocked ? "Locked" : "Unlocked (drag or arrow keys)";
            PositionCoordsText.Text = isDefault
                ? $"Top Center • {lockTag}"
                : $"Offset ({_customOffsetX:F0}, {_customOffsetY:F0}) • {lockTag}";
        }

        private void UpdatePositionLockUI()
        {
            if (DragUnlockBadge != null)
            {
                DragUnlockBadge.Visibility = _isPositionLocked ? Visibility.Collapsed : Visibility.Visible;
            }
            if (TopCommandToggleBtn != null)
            {
                TopCommandToggleBtn.Visibility = _isPositionLocked ? Visibility.Visible : Visibility.Collapsed;
            }
            if (PositionNudgeRow != null)
            {
                PositionNudgeRow.Visibility = _isPositionLocked ? Visibility.Collapsed : Visibility.Visible;
            }
            UpdatePositionCoordsLabel();

            if (!_isLoadingSettings)
            {
                ExpandedTabLayoutSpec layout = IslandLayoutMath.ResolveExpandedTabLayout(
                    _activeTab,
                    _focusUiMode,
                    isPositionUnlocked: !_isPositionLocked);
                if (_effectiveFoldOverflowTabs != layout.FoldOverflowTabs)
                {
                    ApplyEffectiveTopNavOverflowVisibility(layout.FoldOverflowTabs, _activeTab);
                    UpdateNavSelectionIndicator(_activeTab, layout.FoldOverflowTabs, animate: _isExpanded);
                }
                if (_isExpanded)
                {
                    RecalculateTargetSize();
                }
            }
        }

        private void NudgeIslandPosition(double dx, double dy)
        {
            if (_isPositionLocked) return;
            _customOffsetX += dx;
            _customOffsetY += dy;
            PlaceCanvasWindow();
            SaveSettings();
        }

        private void DragUnlockBadge_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            bool isCtrlDown = (GetKeyState(0x11) & 0x8000) != 0;
            if (!isCtrlDown)
            {
                if (e.Key == VirtualKey.Left || e.Key == VirtualKey.Right ||
                    e.Key == VirtualKey.Home || e.Key == VirtualKey.End)
                {
                    TopNavItem_KeyDown(sender, e);
                }
                return;
            }

            if (_isPositionLocked) return;
            const double step = 20;
            switch (e.Key)
            {
                case VirtualKey.Left:
                    NudgeIslandPosition(-step, 0);
                    e.Handled = true;
                    break;
                case VirtualKey.Right:
                    NudgeIslandPosition(step, 0);
                    e.Handled = true;
                    break;
                case VirtualKey.Up:
                    NudgeIslandPosition(0, -step);
                    e.Handled = true;
                    break;
                case VirtualKey.Down:
                    NudgeIslandPosition(0, step);
                    e.Handled = true;
                    break;
            }
        }

        private void NudgePosition_Click(object sender, RoutedEventArgs e)
        {
            if (_isPositionLocked) return;
            if (sender is Button btn && btn.Tag is string tag)
            {
                var parts = tag.Split(',');
                if (parts.Length == 2 &&
                    double.TryParse(parts[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double dx) &&
                    double.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double dy))
                {
                    NudgeIslandPosition(dx, dy);
                }
            }
        }

        private void StartSpringAnimation()
        {
            if (_hwnd == IntPtr.Zero) return;
            if (!_isAnimating && IslandLayoutMath.IsSpringSettled(
                    _currentWidth, _targetWidth, _velW,
                    _currentHeight, _targetHeight, _velH,
                    _currentRadius, _targetRadius, _velR))
            {
                _currentWidth = _targetWidth;
                _currentHeight = _targetHeight;
                _currentRadius = _targetRadius;
                _velW = _velH = _velR = 0;
                ApplyTargetContainerLayout();
                ApplyPillRegionAndVisuals();
                return;
            }

            if (!_isAnimating)
            {
                _isAnimating = true;
                _animClock.Restart();
                _lastFrameMs = 0;
                CompositionTarget.Rendering += OnCompositionRendering;
            }
        }

        private void StopSpringAnimation()
        {
            if (_isAnimating)
            {
                _isAnimating = false;
                CompositionTarget.Rendering -= OnCompositionRendering;
                _animClock.Stop();
            }
        }

        private void OnCompositionRendering(object sender, object e)
        {
            try
            {
                double nowMs = _animClock.Elapsed.TotalMilliseconds;
                double dt = (nowMs - _lastFrameMs) / 1000.0;
                _lastFrameMs = nowMs;

                // Clamp dt for tab switches / first frame so spring never explodes
                if (dt <= 0.0 || dt > 0.05) dt = 1.0 / 120.0;

                // Sub-step integration for unconditional stability at any refresh rate (30Hz..240Hz)
                int steps = dt > 0.010 ? 2 : 1;
                double subDt = dt / steps;
                double k = _activeStiffness;
                double c = _activeDamping;

                for (int i = 0; i < steps; i++)
                {
                    double accW = k * (_targetWidth - _currentWidth) - c * _velW;
                    _velW += accW * subDt;
                    _currentWidth += _velW * subDt;

                    double accH = k * (_targetHeight - _currentHeight) - c * _velH;
                    _velH += accH * subDt;
                    _currentHeight += _velH * subDt;

                    double accR = k * (_targetRadius - _currentRadius) - c * _velR;
                    _velR += accR * subDt;
                    _currentRadius += _velR * subDt;
                }

                bool settled = IslandLayoutMath.IsSpringSettled(
                    _currentWidth, _targetWidth, _velW,
                    _currentHeight, _targetHeight, _velH,
                    _currentRadius, _targetRadius, _velR);

                if (settled)
                {
                    _currentWidth = _targetWidth;
                    _currentHeight = _targetHeight;
                    _currentRadius = _targetRadius;
                    _velW = _velH = _velR = 0;
                    StopSpringAnimation();
                    ApplyTargetContainerLayout();
                }

                ApplyPillRegionAndVisuals();
                if (settled)
                {
                    UpdateCompositorPassthroughRegions();
                }
            }
            catch (Exception ex)
            {
                StopSpringAnimation();
                ReportUiCompositionFailure("MainWindow.OnCompositionRendering failed", ex);
            }
        }

        /// <summary>
        /// Zero-Win32, zero-XAML-layout pill update: updates only the GPU-composited
        /// CompositionGeometricClip, ambient DropShadow mask/bounds, and the cached physical hit-test rect.
        /// </summary>
        private void ApplyPillRegionAndVisuals()
        {
            if (_hwnd == IntPtr.Zero) return;

            double scale = _dpiScale > 0 ? _dpiScale : GetDpiScale();
            PillRegionBounds region = IslandLayoutMath.ComputePillRegionBounds(
                _currentWidth,
                _currentHeight,
                _currentRadius,
                scale,
                _canvasW,
                CanvasLogicalW,
                CanvasLogicalH,
                _shellTopInsetDip);

            _windowX = _canvasX + region.Left;
            _windowY = _canvasY + region.Top;
            _windowW = region.Width;
            _windowH = region.Height;

            try
            {
                EnsureShellVisualClip();
                if (_shellClip == null || _shellClipGeometry == null) return;

                bool flatTopCorners = IsTopBezelNotchActive();
                PillClipBounds clipBounds = IslandLayoutMath.ComputePillClipBounds(
                    _currentWidth,
                    _currentHeight,
                    _currentRadius,
                    CanvasLogicalW,
                    CanvasLogicalH,
                    _shellTopInsetDip,
                    flatTopCorners);

                if (_hasAppliedPillClip && !IslandLayoutMath.ShouldUpdatePillClip(clipBounds, _lastClipBounds))
                {
                    return;
                }

                CompositionGeometry activeGeometry = _shellClipGeometry;
                if (clipBounds.FlatTopCorners && _shellPathClipGeometry != null)
                {
                    _bezelNotchPathBuilder ??= new BezelNotchPathBuilder();
                    CompositionPath notchPath = _bezelNotchPathBuilder.TryCreateNotchPath(
                        clipBounds.WidthDip,
                        clipBounds.HeightDip,
                        clipBounds.CornerRadiusDip);
                    if (notchPath != null)
                    {
                        _shellPathClipGeometry.Path = notchPath;
                        activeGeometry = _shellPathClipGeometry;
                    }
                }

                if (ReferenceEquals(activeGeometry, _shellClipGeometry))
                {
                    _shellClipGeometry.Offset = Vector2.Zero;
                    _shellClipGeometry.Size = new Vector2(clipBounds.WidthDip, clipBounds.HeightDip);
                    _shellClipGeometry.CornerRadius = new Vector2(clipBounds.CornerRadiusDip, clipBounds.CornerRadiusDip);
                }

                if (!ReferenceEquals(_shellClip.Geometry, activeGeometry))
                {
                    _shellClip.Geometry = activeGeometry;
                }
                _shellClip.Offset = new Vector2(clipBounds.LeftDip, clipBounds.TopDip);

                if (_shellShadowVisual != null && _shellShadowMaskVisual != null && _shellShadowMaskSurface != null && _shellShadowMaskShape != null)
                {
                    var size = new Vector2(clipBounds.WidthDip, clipBounds.HeightDip);
                    if (!ReferenceEquals(_shellShadowMaskShape.Geometry, activeGeometry))
                    {
                        _shellShadowMaskShape.Geometry = activeGeometry;
                    }
                    _shellShadowMaskVisual.Size = size;
                    _shellShadowMaskSurface.SourceSize = size;
                    _shellShadowVisual.Size = size;
                    _shellShadowVisual.Offset = new Vector3(clipBounds.LeftDip, clipBounds.TopDip, 0f);
                }

                _lastClipBounds = clipBounds;
                _hasAppliedPillClip = true;
            }
            catch (Exception ex)
            {
                ReportUiCompositionFailure("MainWindow.ApplyPillRegionAndVisuals failed", ex);
            }
        }

        private bool HasFocusInsideRoot()
        {
            try
            {
                var xamlRoot = RootLayout?.XamlRoot;
                return xamlRoot != null && FocusManager.GetFocusedElement(xamlRoot) != null;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsDescendantOf(DependencyObject element, DependencyObject ancestor)
        {
            if (element == null || ancestor == null) return false;
            DependencyObject current = element;
            while (current != null)
            {
                if (ReferenceEquals(current, ancestor)) return true;
                current = VisualTreeHelper.GetParent(current);
            }
            return false;
        }

        private Control GetTabButtonForTag(string tag)
        {
            return tag switch
            {
                "Media" => SpotifyTab,
                "System" => SystemTab,
                "DataGuard" => DataGuardTab,
                "Record" => RecordTab,
                "Voice" => VoiceTab,
                "Calendar" => CalendarTab,
                "Tasks" => TasksTab,
                "Clipboard" => ClipboardTab,
                "Shelf" => ShelfTab,
                "Pomodoro" => PomodoroTab,
                "Settings" => SettingsButton,
                _ => SpotifyTab
            };
        }

        private FocusState GetFocusedControlFocusState()
        {
            try
            {
                var xamlRoot = RootLayout?.XamlRoot ?? this.Content?.XamlRoot;
                if (xamlRoot != null && FocusManager.GetFocusedElement(xamlRoot) is Control focusedCtrl)
                {
                    return focusedCtrl.FocusState;
                }
            }
            catch { }

            return FocusState.Unfocused;
        }

        private bool IsFocusInsideElement(DependencyObject ancestor)
        {
            if (ancestor == null) return false;
            try
            {
                var xamlRoot = RootLayout?.XamlRoot ?? this.Content?.XamlRoot;
                if (xamlRoot == null) return false;
                var focused = FocusManager.GetFocusedElement(xamlRoot) as DependencyObject;
                return IsDescendantOf(focused, ancestor);
            }
            catch
            {
                return false;
            }
        }

        private bool IsKeyboardFocusContext(object sender = null)
        {
            if (sender is Control senderCtrl && senderCtrl.FocusState == FocusState.Keyboard)
            {
                _focusCoordinator.RecordKeyboardInteraction();
                return true;
            }

            if (GetFocusedControlFocusState() == FocusState.Keyboard)
            {
                _focusCoordinator.RecordKeyboardInteraction();
                return true;
            }

            return _focusCoordinator.IsKeyboardInitiated;
        }

        private static Button FindFocusableButtonInRow(DependencyObject root, bool preferRemoveButton)
        {
            if (root == null) return null;

            Button firstButton = null;
            Button removeButton = null;
            var stack = new Stack<DependencyObject>();
            stack.Push(root);

            while (stack.Count > 0)
            {
                var current = stack.Pop();
                if (current is Button btn && btn.Visibility == Visibility.Visible && btn.IsEnabled && btn.IsTabStop)
                {
                    firstButton ??= btn;
                    string name = AutomationProperties.GetName(btn) ?? string.Empty;
                    if (name.Contains("Remove", StringComparison.OrdinalIgnoreCase))
                    {
                        removeButton = btn;
                    }
                }

                int childCount = VisualTreeHelper.GetChildrenCount(current);
                for (int i = childCount - 1; i >= 0; i--)
                {
                    stack.Push(VisualTreeHelper.GetChild(current, i));
                }
            }

            return preferRemoveButton ? (removeButton ?? firstButton) : (firstButton ?? removeButton);
        }

        private void FocusActiveTabButton()
        {
            var tabButton = GetTabButtonForTag(_activeTab);
            if (tabButton == null || tabButton.Visibility != Visibility.Visible)
            {
                tabButton = (MoreTabsButton != null && MoreTabsButton.Visibility == Visibility.Visible)
                    ? MoreTabsButton
                    : SpotifyTab;
            }
            tabButton?.Focus(_focusCoordinator.ResolveFocusState());
        }

        private bool IsFocusInsideRecordingPill()
        {
            try
            {
                var xamlRoot = RootLayout?.XamlRoot;
                if (xamlRoot == null || CollapsedRecording == null) return false;
                var focused = FocusManager.GetFocusedElement(xamlRoot) as DependencyObject;
                return IsDescendantOf(focused, CollapsedRecording);
            }
            catch
            {
                return false;
            }
        }

        private void FocusRecordingPillPrimaryControl(bool? isKeyboardOverride = null)
        {
            if (_isRecordingActive && !_isExpanded && CollapsedContent?.Visibility == Visibility.Visible)
            {
                RecPillPauseBtn?.Focus(_focusCoordinator.ResolveFocusState(isKeyboardOverride));
            }
        }

        private void HandleRecordingPillActivation(IslandActivationSource activationSource)
        {
            if (!_focusCoordinator.ShouldActivateWindowOnExpand(activationSource))
            {
                return;
            }

            bool isIslandForeground = _hwnd != IntPtr.Zero && GetForegroundWindow() == _hwnd;
            bool isRecordingPillFocused = isIslandForeground && IsFocusInsideRecordingPill();

            if (activationSource == IslandActivationSource.KeyboardHotkey && isRecordingPillFocused)
            {
                _focusCoordinator.DemoteInputFocus(_hwnd, restorePreviousFocus: true);
                UpdateWindowSwitcherVisibility(_isExpanded);
                return;
            }

            _focusCoordinator.PromoteInputFocus(_hwnd, activationSource);
            UpdateWindowSwitcherVisibility(_isExpanded);
            this.Activate();
            bool isKeyboard = activationSource == IslandActivationSource.KeyboardHotkey;
            DispatcherQueue.TryEnqueue(() => FocusRecordingPillPrimaryControl(isKeyboardOverride: isKeyboard));
        }

        private bool IsInlineTextInputFocused()
        {
            if (_capturingHotkeyAction != null)
            {
                return true;
            }

            try
            {
                var xamlRoot = RootLayout?.XamlRoot;
                if (xamlRoot == null) return false;
                var focused = FocusManager.GetFocusedElement(xamlRoot) as DependencyObject;
                if (focused == null) return false;

                if (ClipboardSearchContainer?.Visibility == Visibility.Visible &&
                    IsDescendantOf(focused, ClipboardSearchBox))
                {
                    return true;
                }

                if (DataGuardSearchContainer?.Visibility == Visibility.Visible &&
                    IsDescendantOf(focused, DataGuardSearchBox))
                {
                    return true;
                }

                if (VoiceAssistantCommandBox != null &&
                    !string.IsNullOrEmpty(VoiceAssistantCommandBox.Text) &&
                    IsDescendantOf(focused, VoiceAssistantCommandBox))
                {
                    return true;
                }

                return false;
            }
            catch
            {
                return false;
            }
        }

        private bool IsEditableTextInputFocused()
        {
            if (_capturingHotkeyAction != null)
            {
                return true;
            }

            try
            {
                var xamlRoot = RootLayout?.XamlRoot;
                if (xamlRoot == null) return false;
                var focused = FocusManager.GetFocusedElement(xamlRoot);
                return focused is TextBox || focused is PasswordBox || focused is RichEditBox || focused is AutoSuggestBox;
            }
            catch
            {
                return false;
            }
        }

        private static Control FindEditableTextInputAncestor(DependencyObject source)
        {
            DependencyObject current = source;
            while (current != null)
            {
                if (current is TextBox || current is PasswordBox || current is RichEditBox || current is AutoSuggestBox)
                {
                    return (Control)current;
                }
                current = VisualTreeHelper.GetParent(current);
            }
            return null;
        }

        private Control FindEditableTextInputAtScreenPoint(int screenX, int screenY)
        {
            if (!_isExpanded || RootLayout == null || _hwnd == IntPtr.Zero) return null;
            try
            {
                double scale = IslandLayoutMath.NormalizeDpiScale(_dpiScale > 0 ? _dpiScale : GetDpiScale());
                double dipX = (screenX - _canvasX) / scale;
                double dipY = (screenY - _canvasY) / scale;
                var elements = VisualTreeHelper.FindElementsInHostCoordinates(new Windows.Foundation.Point(dipX, dipY), RootLayout);
                if (elements == null) return null;
                foreach (var el in elements)
                {
                    var textInput = FindEditableTextInputAncestor(el);
                    if (textInput != null && textInput.Visibility == Visibility.Visible && textInput.IsEnabled)
                    {
                        return textInput;
                    }
                }
            }
            catch { }
            return null;
        }

        private void PromoteInputFocusForTextInput(Control textInput)
        {
            if (_hwnd == IntPtr.Zero) return;

            _suppressTextInputBlurDemote = true;
            var source = _focusCoordinator.ActivationSource == IslandActivationSource.KeyboardHotkey
                ? IslandActivationSource.KeyboardHotkey
                : IslandActivationSource.TextInput;

            if (!_focusCoordinator.IsInputFocusPromoted || !_focusCoordinator.IsIslandForeground(_hwnd))
            {
                _focusCoordinator.PromoteInputFocus(_hwnd, source);
                UpdateWindowSwitcherVisibility(_isExpanded);
                this.Activate();
            }

            if (textInput != null)
            {
                try { textInput.Focus(FocusState.Programmatic); } catch { }
                DispatcherQueue.TryEnqueue(() =>
                {
                    try
                    {
                        if (_isExpanded && !IsEditableTextInputFocused())
                        {
                            textInput.Focus(FocusState.Programmatic);
                        }
                    }
                    catch { }
                    finally
                    {
                        _suppressTextInputBlurDemote = false;
                    }
                });
            }
            else
            {
                _suppressTextInputBlurDemote = false;
            }
        }

        private void RootLayout_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (e?.OriginalSource is DependencyObject source)
            {
                var textInput = FindEditableTextInputAncestor(source);
                if (textInput != null)
                {
                    PromoteInputFocusForTextInput(textInput);
                }
            }
        }

        private void RootLayout_LostFocus(object sender, RoutedEventArgs e)
        {
            if (!_isExpanded && _isIdlePeekActive)
            {
                ExitIdlePeek();
            }

            if (!_focusCoordinator.IsInputFocusPromoted ||
                _focusCoordinator.ActivationSource != IslandActivationSource.TextInput)
            {
                return;
            }

            DispatcherQueue.TryEnqueue(() =>
            {
                bool suppress = _suppressTextInputBlurDemote;
                _suppressTextInputBlurDemote = false;

                if (!_focusCoordinator.ShouldDemoteFocusOnTextInputLostFocus(
                        IsEditableTextInputFocused(),
                        _isPopupInputOverrideActive || HasOpenPopups(),
                        suppress))
                {
                    return;
                }

                bool stillForeground = _focusCoordinator.IsIslandForeground(_hwnd);
                _focusCoordinator.DemoteInputFocus(_hwnd, restorePreviousFocus: stillForeground);
                UpdateWindowSwitcherVisibility(_isExpanded);
            });
        }

        private bool TryHandleEscapeDismissal()
        {
            if (_focusCoordinator.ShouldYieldEscapeToInlineInput(HasOpenPopups(), IsInlineTextInputFocused()))
            {
                return false;
            }

            if (_isNotificationShowing)
            {
                HideNotificationBanner(restorePreviousFocus: true);
                return true;
            }

            if (_isExpanded)
            {
                if (VoiceAssistantCommandBox != null && !string.IsNullOrEmpty(VoiceAssistantCommandBox.Text))
                {
                    VoiceAssistantCommandBox.Text = "";
                    HideTopCommandResultRow();
                    return true;
                }

                if (_activeTab == "Clipboard" && ClipboardSearchContainer?.Visibility == Visibility.Visible)
                {
                    _suppressTextInputBlurDemote = true;
                    SetClipboardSearchOpen(false);
                    ClipboardSearchToggleBtn?.Focus(FocusState.Programmatic);
                    return true;
                }

                if (_activeTab == "DataGuard" && DataGuardSearchContainer?.Visibility == Visibility.Visible)
                {
                    _suppressTextInputBlurDemote = true;
                    SetDataGuardSearchOpen(false);
                    DataGuardSearchToggleBtn?.Focus(FocusState.Programmatic);
                    return true;
                }

                if (_activeTab == "Tasks" && TaskTimeSelectionGrid?.Visibility == Visibility.Visible)
                {
                    TaskTimeSelectionGrid.Visibility = Visibility.Collapsed;
                    if (TaskDefaultInputGrid != null) TaskDefaultInputGrid.Visibility = Visibility.Visible;
                    TaskTimeToggleBtn?.Focus(FocusState.Programmatic);
                    return true;
                }

                CollapseIsland(restorePreviousFocus: true);
                return true;
            }

            if (_isRecordingActive && IsFocusInsideRecordingPill())
            {
                _focusCoordinator.DemoteInputFocus(_hwnd, restorePreviousFocus: true);
                UpdateWindowSwitcherVisibility(_isExpanded);
                return true;
            }

            return false;
        }

        private void RootLayout_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (_capturingHotkeyAction != null && e.Key == VirtualKey.Escape)
            {
                e.Handled = true;
                if (!_hotkeyCaptureHook.IsActive)
                {
                    _hotkeyStatusBannerMessage = null;
                    EndHotkeyCapture(demoteFocus: true);
                }
                return;
            }

            if (!_isExpanded && CanPeekIdleMetrics())
            {
                if (e.Key == VirtualKey.Right || e.Key == VirtualKey.Left || e.Key == VirtualKey.Down || e.Key == VirtualKey.Up)
                {
                    AdvanceIdleCarousel();
                    e.Handled = true;
                    return;
                }

                if (e.Key == VirtualKey.Escape && _isIdlePeekActive)
                {
                    ExitIdlePeek();
                    e.Handled = true;
                    return;
                }
            }

            if (e.Key == VirtualKey.Escape && TryHandleEscapeDismissal())
            {
                e.Handled = true;
            }
        }

        private void RootLayout_EscapeAcceleratorInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
        {
            if (TryHandleEscapeDismissal())
            {
                args.Handled = true;
            }
        }

        private bool IsCursorOverMoreTabsOrFlyout(POINT pt)
        {
            if (MoreTabsButton == null || _hwnd == IntPtr.Zero) return false;
            try
            {
                double scale = IslandLayoutMath.NormalizeDpiScale(_dpiScale);
                int originX = _canvasX;
                int originY = _canvasY;

                var ptDip = MoreTabsButton.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point(0, 0));
                int btnLeft = originX + (int)Math.Round(ptDip.X * scale);
                int btnTop = originY + (int)Math.Round(ptDip.Y * scale);
                int btnRight = btnLeft + (int)Math.Round(MoreTabsButton.ActualWidth * scale);
                int btnBottom = btnTop + (int)Math.Round(MoreTabsButton.ActualHeight * scale);
                var buttonRect = new ScreenRect(btnLeft, btnTop, btnRight, btnBottom);

                var popupRects = new List<ScreenRect>();
                var xamlRoot = this.Content?.XamlRoot;
                if (xamlRoot != null)
                {
                    var popups = VisualTreeHelper.GetOpenPopupsForXamlRoot(xamlRoot);
                    for (int i = 0; i < popups.Count; i++)
                    {
                        if (!IsInteractivePopup(popups[i])) continue;
                        if (popups[i].Child is FrameworkElement fe && fe.ActualWidth > 0 && fe.ActualHeight > 0)
                        {
                            var popOrigin = fe.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point(0, 0));
                            int pLeft = originX + (int)Math.Round(popOrigin.X * scale);
                            int pTop = originY + (int)Math.Round(popOrigin.Y * scale);
                            int pRight = pLeft + (int)Math.Round(fe.ActualWidth * scale);
                            int pBottom = pTop + (int)Math.Round(fe.ActualHeight * scale);
                            popupRects.Add(new ScreenRect(pLeft, pTop, pRight, pBottom));
                        }
                    }
                }

                return MoreTabsStateHelper.IsPointOverMoreTabsOrFlyout(pt.X, pt.Y, buttonRect, popupRects, scale);
            }
            catch
            {
                return false;
            }
        }

        private bool IsTextInputFocusedInsideRoot()
        {
            try
            {
                var xamlRoot = RootLayout?.XamlRoot;
                if (xamlRoot == null) return false;
                var focused = FocusManager.GetFocusedElement(xamlRoot);
                return focused is TextBox || focused is PasswordBox || focused is ComboBox;
            }
            catch
            {
                return false;
            }
        }

        private void RegisterExpandedForegroundHook()
        {
            if (_hardwareMonitorsDisposed || _expandedForegroundHook != IntPtr.Zero) return;
            try
            {
                _expandedForegroundWinEventProc ??= OnExpandedForegroundWinEvent;
                _expandedForegroundHook = SetWinEventHook(
                    EVENT_SYSTEM_FOREGROUND,
                    EVENT_SYSTEM_FOREGROUND,
                    IntPtr.Zero,
                    _expandedForegroundWinEventProc,
                    0,
                    0,
                    WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
            }
            catch { }
        }

        private void UnregisterExpandedForegroundHook()
        {
            if (_expandedForegroundHook == IntPtr.Zero) return;
            try
            {
                UnhookWinEvent(_expandedForegroundHook);
            }
            catch { }
            finally
            {
                _expandedForegroundHook = IntPtr.Zero;
            }
        }

        private bool IsWindowInCurrentProcess(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return false;
            if (hwnd == _hwnd) return true;
            try
            {
                GetWindowThreadProcessId(hwnd, out uint pid);
                return pid != 0 && pid == (uint)Environment.ProcessId;
            }
            catch
            {
                return false;
            }
        }

        private void OnExpandedForegroundWinEvent(
            IntPtr hWinEventHook,
            uint eventType,
            IntPtr hwnd,
            int idObject,
            int idChild,
            uint dwEventThread,
            uint dwmsEventTime)
        {
            try
            {
                if (_hardwareMonitorsDisposed || eventType != EVENT_SYSTEM_FOREGROUND) return;
                if (hwnd == IntPtr.Zero || hwnd == _hwnd) return;

                bool hasOpenPopups = _isPopupInputOverrideActive || HasOpenPopups();
                bool isSameProcessForeground = IsWindowInCurrentProcess(hwnd);
                if (!_focusCoordinator.ShouldCollapseOnForegroundLoss(
                        isExpanded: _isExpanded,
                        isDragging: _isDraggingFromShelf || _isDraggingWindow,
                        hasOpenPopups: hasOpenPopups,
                        lastExpandTick: _lastExpandTick,
                        nowTick: Environment.TickCount64,
                        newForegroundHwnd: hwnd,
                        isNewForegroundSameProcess: isSameProcessForeground))
                {
                    return;
                }

                IntPtr targetHwnd = hwnd;
                DispatcherQueue?.TryEnqueue(() =>
                {
                    try
                    {
                        if (_hardwareMonitorsDisposed) return;
                        bool popupsNow = _isPopupInputOverrideActive || HasOpenPopups();
                        bool sameProcNow = IsWindowInCurrentProcess(targetHwnd);
                        if (!_focusCoordinator.ShouldCollapseOnForegroundLoss(
                                isExpanded: _isExpanded,
                                isDragging: _isDraggingFromShelf || _isDraggingWindow,
                                hasOpenPopups: popupsNow,
                                lastExpandTick: _lastExpandTick,
                                nowTick: Environment.TickCount64,
                                newForegroundHwnd: targetHwnd,
                                isNewForegroundSameProcess: sameProcNow))
                        {
                            return;
                        }

                        CollapseIsland(restorePreviousFocus: false, collapsedByOutsideClick: true);
                    }
                    catch (Exception ex)
                    {
                        UiExceptionGuard.LogException("MainWindow.OnExpandedForegroundWinEvent collapse failed", ex);
                    }
                });
            }
            catch (Exception ex)
            {
                UiExceptionGuard.LogException("MainWindow.OnExpandedForegroundWinEvent failed", ex);
            }
        }

        private void RegisterExpandedEscapeRawInput()
        {
            if (_expandedEscapeRawInputRegistered || _hwnd == IntPtr.Zero || _hardwareMonitorsDisposed) return;
            try
            {
                var rid = new RAWINPUTDEVICE[]
                {
                    new RAWINPUTDEVICE
                    {
                        usUsagePage = 0x01, // HID_USAGE_PAGE_GENERIC
                        usUsage = 0x06,     // HID_USAGE_GENERIC_KEYBOARD (Escape dismissal while hover-expanded)
                        dwFlags = RIDEV_INPUTSINK,
                        hwndTarget = _hwnd
                    }
                };
                _expandedEscapeRawInputRegistered = RegisterRawInputDevices(rid, (uint)rid.Length, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
            }
            catch { }
        }

        private void UnregisterExpandedEscapeRawInput()
        {
            if (!_expandedEscapeRawInputRegistered) return;
            _expandedEscapeRawInputRegistered = false;
            try
            {
                var rid = new RAWINPUTDEVICE[]
                {
                    new RAWINPUTDEVICE
                    {
                        usUsagePage = 0x01,
                        usUsage = 0x06,
                        dwFlags = RIDEV_REMOVE,
                        hwndTarget = IntPtr.Zero
                    }
                };
                RegisterRawInputDevices(rid, (uint)rid.Length, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
            }
            catch { }
        }

        private void HandleExpandedRawKeyboardInput(IntPtr lParam)
        {
            if (!_isExpanded || _hardwareMonitorsDisposed) return;
            if (_focusCoordinator.ActivationSource != IslandActivationSource.PointerHover) return;
            if (GetForegroundWindow() == _hwnd) return;

            var raw = default(RAWINPUT);
            uint size = (uint)Marshal.SizeOf<RAWINPUT>();
            uint headerSize = (uint)Marshal.SizeOf<RAWINPUTHEADER>();
            if (GetRawInputData(lParam, RID_INPUT, ref raw, ref size, headerSize) == uint.MaxValue) return;

            bool isKeyDown = (raw.keyboard.Flags & RI_KEY_BREAK) == 0;
            if (isKeyDown && raw.keyboard.VKey == VK_ESCAPE)
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_isExpanded &&
                        _focusCoordinator.ActivationSource == IslandActivationSource.PointerHover &&
                        GetForegroundWindow() != _hwnd)
                    {
                        CollapseIsland(restorePreviousFocus: false);
                    }
                });
            }
        }

        private void ScheduleHoverCollapseIfCursorOutside()
        {
            try
            {
                if (!_isExpanded || _isDraggingFromShelf || _isDraggingWindow || _hwnd == IntPtr.Zero || HasOpenPopups())
                {
                    return;
                }
                if (Environment.TickCount64 - _lastExpandTick <= 300) return;

                bool isIslandForeground = GetForegroundWindow() == _hwnd;
                bool textFocused = isIslandForeground && IsTextInputFocusedInsideRoot();
                if (_focusCoordinator.ShouldSkipCursorOutsideAutoCollapse(_expandOnClick, isIslandForeground, textFocused))
                {
                    return;
                }

                if (!GetCursorPos(out POINT pt) ||
                    IslandLayoutMath.IsPointInsidePillBounds(pt.X, pt.Y, _windowX, _windowY, _windowW, _windowH))
                {
                    return;
                }

                if (_hoverCollapseDelayTimer != null && !_hoverCollapseDelayTimer.IsEnabled)
                {
                    _hoverCollapseDelayTimer.Start();
                }
            }
            catch (Exception ex)
            {
                UiExceptionGuard.LogException("MainWindow.ScheduleHoverCollapseIfCursorOutside failed", ex);
            }
        }

        private void HoverCollapseDelayTimer_Tick(object sender, object e)
        {
            try
            {
                _hoverCollapseDelayTimer?.Stop();
                if (!_isExpanded || _isDraggingFromShelf || _isDraggingWindow || _hwnd == IntPtr.Zero || HasOpenPopups())
                {
                    return;
                }

                if (!GetCursorPos(out POINT pt)) return;
                int margin = IslandLayoutMath.GetScaledHoverMarginPx(_dpiScale);
                bool isInside = pt.X >= (_windowX - margin) && pt.X <= (_windowX + _windowW + margin) &&
                                pt.Y >= (_windowY - margin) && pt.Y <= (_windowY + _windowH + margin);
                if (isInside)
                {
                    // If cursor is in the outer hover grace margin (outside the active pill), re-arm so moving further away still collapses.
                    if (!IslandLayoutMath.IsPointInsidePillBounds(pt.X, pt.Y, _windowX, _windowY, _windowW, _windowH))
                    {
                        _hoverCollapseDelayTimer?.Start();
                    }
                    return;
                }

                bool isIslandForeground = GetForegroundWindow() == _hwnd;
                bool textFocused = isIslandForeground && IsTextInputFocusedInsideRoot();
                if (!_focusCoordinator.ShouldSkipCursorOutsideAutoCollapse(_expandOnClick, isIslandForeground, textFocused))
                {
                    CollapseIsland(restorePreviousFocus: false);
                }
            }
            catch (Exception ex)
            {
                UiExceptionGuard.LogException("MainWindow.HoverCollapseDelayTimer_Tick failed", ex);
            }
        }

        private void MoreTabsHoverCloseTimer_Tick(object sender, object e)
        {
            try
            {
                _moreTabsHoverCloseTimer?.Stop();
                if (MoreTabsFlyout == null || !MoreTabsFlyout.IsOpen || !_moreTabsOpenedByHover)
                {
                    return;
                }

                if (GetCursorPos(out POINT pt))
                {
                    if (!IsCursorOverMoreTabsOrFlyout(pt))
                    {
                        _moreTabsOpenedByHover = false;
                        try { MoreTabsFlyout.Hide(); } catch { }
                    }
                    else
                    {
                        _moreTabsHoverCloseTimer?.Start();
                    }
                }
            }
            catch (Exception ex)
            {
                UiExceptionGuard.LogException("MainWindow.MoreTabsHoverCloseTimer_Tick failed", ex);
            }
        }

        private bool IsSystemAnimationsEnabled()
        {
            try
            {
                return _uiSettings?.AnimationsEnabled ?? true;
            }
            catch
            {
                return true;
            }
        }

        private bool TryGetCursorDipPosition(PointerRoutedEventArgs e, out double xDip, out double yDip)
        {
            double scale = IslandLayoutMath.NormalizeDpiScale(_dpiScale);
            if (GetCursorPos(out POINT pt))
            {
                xDip = pt.X / scale;
                yDip = pt.Y / scale;
                return true;
            }

            if (e != null && RootLayout != null)
            {
                try
                {
                    var pos = e.GetCurrentPoint(RootLayout).Position;
                    xDip = pos.X;
                    yDip = pos.Y;
                    return true;
                }
                catch { }
            }

            xDip = 0;
            yDip = 0;
            return false;
        }

        private void ResetContentVisualImmediate(FrameworkElement el, float opacity = 1.0f, float translationY = 0.0f)
        {
            if (el == null) return;
            try
            {
                if (el.Opacity != 1.0) el.Opacity = 1.0;
                ElementCompositionPreview.SetIsTranslationEnabled(el, true);
                Visual visual = ElementCompositionPreview.GetElementVisual(el);
                if (visual != null)
                {
                    visual.StopAnimation("Opacity");
                    visual.StopAnimation("Translation.Y");
                    visual.Opacity = opacity;
                    visual.Properties.InsertVector3("Translation", new Vector3(0.0f, translationY, 0.0f));
                }
            }
            catch
            {
                el.Opacity = opacity;
            }
        }

        private void PrepareColdStartContentVisual(FrameworkElement el, float coldStartOffsetY, bool animationsEnabled)
        {
            if (el == null) return;
            if (!animationsEnabled)
            {
                ResetContentVisualImmediate(el, 1.0f, 0.0f);
                return;
            }
            ResetContentVisualImmediate(el, 0.0f, coldStartOffsetY);
        }

        private void AnimateContentFade(
            FrameworkElement el,
            bool show,
            bool wasVisible,
            int durationMs,
            int delayMs,
            float coldStartOffsetY,
            int transitionVersion,
            Action onCompleted = null)
        {
            if (el == null) return;

            bool animationsEnabled = IsSystemAnimationsEnabled();
            ContentFadeSpec spec = ContentFadePolicy.ResolveFadeSpec(
                show: show,
                wasVisible: wasVisible,
                durationMs: durationMs,
                delayMs: delayMs,
                coldStartOffsetY: coldStartOffsetY,
                animationsEnabled: animationsEnabled);

            if (el.Opacity != 1.0) el.Opacity = 1.0;

            Visual visual = null;
            Compositor compositor = null;
            try
            {
                ElementCompositionPreview.SetIsTranslationEnabled(el, true);
                visual = ElementCompositionPreview.GetElementVisual(el);
                compositor = visual?.Compositor;
            }
            catch
            {
                visual = null;
                compositor = null;
            }

            if (visual == null || compositor == null || !spec.Animate)
            {
                if (show && el.Visibility != Visibility.Visible)
                {
                    el.Visibility = Visibility.Visible;
                }
                ResetContentVisualImmediate(el, spec.TargetOpacity, spec.TargetOffsetY);
                if (onCompleted != null && ContentFadePolicy.ShouldExecuteCompletion(_contentTransitionVersion, transitionVersion))
                {
                    onCompleted();
                }
                return;
            }

            try
            {
                if (spec.ApplyInitialState)
                {
                    visual.StopAnimation("Opacity");
                    visual.StopAnimation("Translation.Y");
                    visual.Opacity = spec.InitialOpacity;
                    visual.Properties.InsertVector3("Translation", new Vector3(0.0f, spec.InitialOffsetY, 0.0f));
                }
                else if (visual.Properties.TryGetVector3("Translation", out _) == CompositionGetValueStatus.NotFound)
                {
                    visual.Properties.InsertVector3("Translation", Vector3.Zero);
                }

                if (show && el.Visibility != Visibility.Visible)
                {
                    el.Visibility = Visibility.Visible;
                }

                CubicBezierEasingFunction easing = show
                    ? compositor.CreateCubicBezierEasingFunction(new Vector2(0.22f, 1.0f), new Vector2(0.36f, 1.0f))
                    : compositor.CreateCubicBezierEasingFunction(new Vector2(0.32f, 0.0f), new Vector2(0.67f, 0.0f));

                TimeSpan duration = TimeSpan.FromMilliseconds(spec.DurationMs);

                ScalarKeyFrameAnimation opacityAnim = compositor.CreateScalarKeyFrameAnimation();
                opacityAnim.InsertKeyFrame(1.0f, spec.TargetOpacity, easing);
                opacityAnim.Duration = duration;
                if (spec.EffectiveDelayMs > 0)
                {
                    opacityAnim.DelayTime = TimeSpan.FromMilliseconds(spec.EffectiveDelayMs);
                }

                ScalarKeyFrameAnimation translationAnim = compositor.CreateScalarKeyFrameAnimation();
                translationAnim.InsertKeyFrame(1.0f, spec.TargetOffsetY, easing);
                translationAnim.Duration = duration;
                if (spec.EffectiveDelayMs > 0)
                {
                    translationAnim.DelayTime = TimeSpan.FromMilliseconds(spec.EffectiveDelayMs);
                }

                CompositionScopedBatch batch = onCompleted != null
                    ? compositor.CreateScopedBatch(CompositionBatchTypes.Animation)
                    : null;

                visual.StartAnimation("Opacity", opacityAnim);
                visual.StartAnimation("Translation.Y", translationAnim);

                if (batch != null)
                {
                    int capturedVersion = transitionVersion;
                    batch.Completed += (s, args) =>
                    {
                        try
                        {
                            batch.Dispose();
                        }
                        catch { }

                        if (ContentFadePolicy.ShouldExecuteCompletion(_contentTransitionVersion, capturedVersion))
                        {
                            onCompleted();
                        }
                    };
                    batch.End();
                }
            }
            catch (Exception ex)
            {
                ReportUiCompositionFailure("MainWindow.AnimateContentFade failed", ex);
                if (show && el.Visibility != Visibility.Visible)
                {
                    el.Visibility = Visibility.Visible;
                }
                ResetContentVisualImmediate(el, spec.TargetOpacity, spec.TargetOffsetY);
                if (onCompleted != null && ContentFadePolicy.ShouldExecuteCompletion(_contentTransitionVersion, transitionVersion))
                {
                    onCompleted();
                }
            }
        }

        private bool CancelPendingHoverExpand(bool recalculateSize)
        {
            _hoverExpandDwellTimer?.Stop();
            bool hadSwell = _hoverIntentCoordinator.Cancel();
            if (hadSwell && recalculateSize && !_isExpanded && !_isNotificationShowing)
            {
                _activeStiffness = CloseSpringStiffness;
                _activeDamping = CloseSpringDamping;
                RecalculateTargetSize();
            }
            return hadSwell;
        }

        private void EnsureExpandedTreeStyled()
        {
            _expandedStyleGate.EnsureStyled(() =>
                _tabPanelCoordinator.EnsureTopNavStyled(() => ApplyDepthAndNoiseToTree(TopNav)));
        }

        private void ExpandIsland(
            string targetTab = null,
            IslandActivationSource activationSource = IslandActivationSource.PointerClick,
            bool focusCommandBar = false)
        {
            CancelPendingHoverExpand(recalculateSize: false);
            ExitIdlePeek();

            if (!RecordingInteractionPolicy.CanExpandIsland(_isRecordingActive))
            {
                HandleRecordingPillActivation(activationSource);
                return;
            }

            _isExpanded = true;
            _cueCoordinator?.ClearAll();

            EnsureExpandedTreeStyled();

            if (!string.IsNullOrWhiteSpace(targetTab))
            {
                _activeTab = targetTab;
            }

            _focusCoordinator.BeginExpansion(activationSource, _hwnd);
            bool shouldActivate = _focusCoordinator.ShouldActivateWindowOnExpand(activationSource);

            if (ExpandedContent.Visibility == Visibility.Visible)
            {
                UpdateWindowSwitcherVisibility(isExpanded: true);
                SelectTabUI(_activeTab);
                RecalculateTargetSize();
                EnsureAlwaysOnTop();
                SyncAudioWaveformState();

                if (shouldActivate)
                {
                    if (focusCommandBar)
                    {
                        FocusTopCommandBar(selectAll: true);
                    }
                    else
                    {
                        _focusCoordinator.PromoteInputFocus(_hwnd, activationSource);
                        this.Activate();
                        DispatcherQueue.TryEnqueue(() =>
                        {
                            if (_isExpanded) FocusActiveTabButton();
                        });
                    }
                }
                return;
            }

            _lastExpandTick = Environment.TickCount64;
            int ver = ++_contentTransitionVersion;

            UpdateWindowSwitcherVisibility(isExpanded: true);

            _activeStiffness = OpenSpringStiffness;
            _activeDamping = OpenSpringDamping;

            NotificationBanner.Visibility = Visibility.Collapsed;
            ResetContentVisualImmediate(CollapsedContent, 1.0f, 0.0f);
            CollapsedContent.Visibility = Visibility.Collapsed;

            PrepareColdStartContentVisual(
                ExpandedContent,
                ContentFadePolicy.DefaultExpandedColdStartOffsetY,
                IsSystemAnimationsEnabled());
            ExpandedContent.Visibility = Visibility.Visible;

            SelectTabUI(_activeTab);
            RecalculateTargetSize();
            EnsureAlwaysOnTop();
            _postCollapseHygieneTimer?.Stop();
            RegisterExpandedForegroundHook();
            if (!shouldActivate && activationSource == IslandActivationSource.PointerHover)
            {
                RegisterExpandedEscapeRawInput();
            }
            if (_showIdleMetrics || _ramAlertEnabled)
            {
                var expandedRam = _metricsCollector.CollectRamOnly();
                ApplyRamOnlySnapshot(expandedRam, allowAlerts: false);
            }
            SyncActiveTimers();

            if (shouldActivate)
            {
                if (focusCommandBar)
                {
                    FocusTopCommandBar(selectAll: true);
                }
                else
                {
                    _focusCoordinator.PromoteInputFocus(_hwnd, activationSource);
                    this.Activate();
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (_isExpanded) FocusActiveTabButton();
                    });
                }
            }

            AnimateContentFade(
                ExpandedContent,
                show: true,
                wasVisible: false,
                durationMs: 210,
                delayMs: 35,
                coldStartOffsetY: ContentFadePolicy.DefaultExpandedColdStartOffsetY,
                transitionVersion: ver);
            SyncAudioWaveformState();
        }

        internal void RunSmokeTestExpand(string initialTab = "Media")
        {
            ExpandIsland(targetTab: initialTab, activationSource: IslandActivationSource.PointerClick, focusCommandBar: false);
            if (!_isExpanded || ExpandedContent == null || ExpandedContent.Visibility != Visibility.Visible)
            {
                throw new InvalidOperationException($"ExpandIsland did not transition ExpandedContent to Visible for tab '{initialTab}'.");
            }
        }

        internal void RunSmokeTestSelectTab(string tag)
        {
            if (string.IsNullOrWhiteSpace(tag))
            {
                throw new ArgumentException("Smoke test tab tag cannot be null or empty.", nameof(tag));
            }

            _activeTab = tag;
            SelectTabUI(tag);
            RecalculateTargetSize();

            if (!string.Equals(_activeTab, tag, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"SelectTabUI did not activate tab '{tag}'.");
            }
        }

        internal void RunSmokeTestCollapse()
        {
            CollapseIsland(restorePreviousFocus: false, collapsedByOutsideClick: false, preserveFocusInRecordingPill: false);
            if (_isExpanded)
            {
                throw new InvalidOperationException("CollapseIsland left _isExpanded == true.");
            }
        }

        internal bool IsSmokeTestCollapsedSettled()
        {
            return !_isExpanded
                && ExpandedContent != null
                && ExpandedContent.Visibility == Visibility.Collapsed
                && CollapsedContent != null
                && CollapsedContent.Visibility == Visibility.Visible;
        }

        private bool CollapseIsland(
            bool restorePreviousFocus = false,
            bool collapsedByOutsideClick = false,
            bool preserveFocusInRecordingPill = false)
        {
            CancelPendingHoverExpand(recalculateSize: false);

            if (!_isExpanded) return false;
            if (_capturingHotkeyAction != null)
            {
                EndHotkeyCapture(demoteFocus: false);
            }
            bool shouldRestoreFocus = false;
            bool focusedWasKeyboard = false;
            try
            {
                var xamlRoot = this.Content?.XamlRoot;
                if (xamlRoot != null && FocusManager.GetFocusedElement(xamlRoot) is DependencyObject focused)
                {
                    shouldRestoreFocus = IsDescendantOf(focused, ExpandedContent);
                    focusedWasKeyboard = focused is Control focusedCtrl && focusedCtrl.FocusState == FocusState.Keyboard;
                }
            }
            catch { }

            bool focusWithKeyboard = _focusCoordinator.IsKeyboardInitiated || focusedWasKeyboard;

            _isExpanded = false;
            _suppressTextInputBlurDemote = false;
            _commandFeedbackTimer?.Stop();
            _isCommandFeedbackShowing = false;
            _isTopCommandBarManualOpen = false;
            _lastCollapsedTick = Environment.TickCount64;
            _isKeyboardNavigatingTopNav = false;
            CancelPendingHoverTabSwitch();
            CancelPendingMoreTabsHoverOpen();
            FinalizeOutgoingTabPanelTransition();
            _hoverCollapseDelayTimer?.Stop();
            _moreTabsHoverCloseTimer?.Stop();
            UnregisterExpandedForegroundHook();
            UnregisterExpandedEscapeRawInput();
            if (!_isHidden && !_hardwareMonitorsDisposed)
            {
                _postCollapseHygieneTimer?.Stop();
                _postCollapseHygieneTimer?.Start();
            }
            SyncActiveTimers();
            int ver = ++_contentTransitionVersion;

            bool keepRecordingPillFocus = preserveFocusInRecordingPill && _isRecordingActive;
            bool restoredExternal = false;

            if (!keepRecordingPillFocus)
            {
                bool effectiveRestorePreviousFocus = _focusCoordinator.ShouldRestoreFocusOnCollapse(
                    _hwnd,
                    explicitRestoreRequest: restorePreviousFocus,
                    collapsedByOutsideClick: collapsedByOutsideClick);

                restoredExternal = _focusCoordinator.DemoteInputFocus(_hwnd, effectiveRestorePreviousFocus);
            }

            UpdateWindowSwitcherVisibility(isExpanded: false);
            EnsureAlwaysOnTop();

            _activeStiffness = CloseSpringStiffness;
            _activeDamping = CloseSpringDamping;

            NotificationBanner.Visibility = Visibility.Collapsed;

            // Smoothly fade out expanded dashboard while pill springs shut
            AnimateContentFade(
                ExpandedContent,
                show: false,
                wasVisible: ExpandedContent.Visibility == Visibility.Visible,
                durationMs: 115,
                delayMs: 0,
                coldStartOffsetY: ContentFadePolicy.DefaultExpandedColdStartOffsetY,
                transitionVersion: ver,
                onCompleted: () =>
                {
                    if (ContentFadePolicy.ShouldExecuteCompletion(_contentTransitionVersion, ver) && !_isExpanded)
                    {
                        ExpandedContent.Visibility = Visibility.Collapsed;
                        ApplyTargetContainerLayout(forceCollapsedSync: true);
                        if (!_hardwareMonitorsDisposed && !_isHidden && IsCollapsedTopLineActive())
                        {
                            _topLineContrastTimer?.Stop();
                            RequestTopLineBackdropContrastSample();
                        }
                    }
                });

            bool collapsedWasVisible = CollapsedContent.Visibility == Visibility.Visible;
            if (!collapsedWasVisible)
            {
                PrepareColdStartContentVisual(
                    CollapsedContent,
                    ContentFadePolicy.DefaultCollapsedColdStartOffsetY,
                    IsSystemAnimationsEnabled());
                CollapsedContent.Visibility = Visibility.Visible;
            }
            UpdateCollapsedState(recalculateSize: false);
            SyncAudioWaveformState();
            RecalculateTargetSize();

            AnimateContentFade(
                CollapsedContent,
                show: true,
                wasVisible: collapsedWasVisible,
                durationMs: 190,
                delayMs: 55,
                coldStartOffsetY: ContentFadePolicy.DefaultCollapsedColdStartOffsetY,
                transitionVersion: ver);
            if (keepRecordingPillFocus || (shouldRestoreFocus && !restoredExternal && _focusCoordinator.IsIslandForeground(_hwnd)))
            {
                FocusState collapsedFocusState = _focusCoordinator.ResolveFocusState(focusWithKeyboard);
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!_isExpanded && CollapsedContent.Visibility == Visibility.Visible)
                    {
                        if (_isRecordingActive)
                        {
                            FocusRecordingPillPrimaryControl(isKeyboardOverride: focusWithKeyboard);
                        }
                        else
                        {
                            CollapsedExpandButton?.Focus(collapsedFocusState);
                        }
                    }
                });
            }

            return restoredExternal;
        }

        private string ResolveCollapsedTargetTab()
        {
            return CollapsedContextRouter.ResolveTargetTab(
                isNotificationShowing: _isNotificationShowing,
                notificationTargetTab: _notificationTargetTab,
                isVoiceListeningActive: _isVoiceListeningActive,
                isOsdHudActive: _isOsdHudActive,
                isDeviceAlertActive: _isDeviceAlertActive,
                deviceAlertTargetTab: _deviceAlertTargetTab,
                isBatteryAlertActive: _isBatteryAlertActive,
                isMediaActive: _isMediaActive,
                isTimerRunning: _isTimerRunning,
                isClipboardChipActive: _isClipboardChipActive);
        }

        private bool IsCursorInsideActivePill()
        {
            if (_hwnd == IntPtr.Zero || _windowW <= 0 || _windowH <= 0) return false;
            return GetCursorPos(out POINT pt) &&
                IslandLayoutMath.IsPointInsidePillBounds(pt.X, pt.Y, _windowX, _windowY, _windowW, _windowH);
        }

        private void Island_PointerEntered(object sender, PointerRoutedEventArgs e)
        {
            try
            {
                if (!IsCursorInsideActivePill()) return;

                _hoverCollapseDelayTimer?.Stop();
                if (!_isExpanded && _cueCoordinator != null)
                {
                    _cueCoordinator.SetPointerHovered(true);
                }

                if (RecordingInteractionPolicy.CanExpandOnHover(
                        _expandOnClick,
                        _isExpanded,
                        _isDraggingWindow,
                        _isOsdHudActive,
                        _isRecordingActive,
                        isNotificationShowing: _isNotificationShowing,
                        isInteractiveCueActive: _cueCoordinator?.HasActiveInteractiveCue == true,
                        hasOpenPopups: _isPopupInputOverrideActive || HasOpenPopups()))
                {
                    TryGetCursorDipPosition(e, out double xDip, out double yDip);
                    bool swellChanged = _hoverIntentCoordinator.OnPointerEntered(
                        xDip,
                        yDip,
                        Environment.TickCount64,
                        IsSystemAnimationsEnabled());

                    if (_hoverExpandDwellTimer != null)
                    {
                        _hoverExpandDwellTimer.Interval = TimeSpan.FromMilliseconds(_hoverIntentCoordinator.DwellDelayMs);
                        _hoverExpandDwellTimer.Stop();
                        _hoverExpandDwellTimer.Start();
                    }

                    if (swellChanged && !_isNotificationShowing)
                    {
                        _activeStiffness = OpenSpringStiffness;
                        _activeDamping = OpenSpringDamping;
                        RecalculateTargetSize();
                    }
                }
                else if (CanPeekIdleMetrics())
                {
                    EnterIdlePeek(MetricsSlide);
                }
            }
            catch (Exception ex)
            {
                UiExceptionGuard.LogException("MainWindow.Island_PointerEntered failed", ex);
            }
        }

        private void Island_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            try
            {
                bool isInsidePill = IsCursorInsideActivePill();
                if (!_isExpanded)
                {
                    if (isInsidePill)
                    {
                        if (!_hoverIntentCoordinator.IsDwellActive)
                        {
                            if (RecordingInteractionPolicy.CanExpandOnHover(
                                    _expandOnClick,
                                    _isExpanded,
                                    _isDraggingWindow,
                                    _isOsdHudActive,
                                    _isRecordingActive,
                                    isNotificationShowing: _isNotificationShowing,
                                    isInteractiveCueActive: _cueCoordinator?.HasActiveInteractiveCue == true,
                                    hasOpenPopups: _isPopupInputOverrideActive || HasOpenPopups())
                                || (!_isIdlePeekActive && CanPeekIdleMetrics()))
                            {
                                Island_PointerEntered(sender, e);
                            }
                            return;
                        }

                        if (TryGetCursorDipPosition(e, out double xDip, out double yDip))
                        {
                            _hoverIntentCoordinator.OnPointerMoved(xDip, yDip, Environment.TickCount64);
                        }
                    }
                    else if (_hoverIntentCoordinator.IsDwellActive || _isIdlePeekActive)
                    {
                        _cueCoordinator?.SetPointerHovered(false);
                        CancelPendingHoverExpand(recalculateSize: true);
                        ExitIdlePeek();
                    }
                }
                else
                {
                    if (isInsidePill)
                    {
                        _hoverCollapseDelayTimer?.Stop();
                    }
                    else
                    {
                        ScheduleHoverCollapseIfCursorOutside();
                    }
                }
            }
            catch (Exception ex)
            {
                UiExceptionGuard.LogException("MainWindow.Island_PointerMoved failed", ex);
            }
        }

        private void HoverExpandDwellTimer_Tick(object sender, object e)
        {
            try
            {
                _hoverExpandDwellTimer?.Stop();

                if (!RecordingInteractionPolicy.CanExpandOnHover(
                        _expandOnClick,
                        _isExpanded,
                        _isDraggingWindow,
                        _isOsdHudActive,
                        _isRecordingActive,
                        isNotificationShowing: _isNotificationShowing,
                        isInteractiveCueActive: _cueCoordinator?.HasActiveInteractiveCue == true,
                        hasOpenPopups: _isPopupInputOverrideActive || HasOpenPopups()))
                {
                    CancelPendingHoverExpand(recalculateSize: !_isExpanded);
                    return;
                }

                double scale = IslandLayoutMath.NormalizeDpiScale(_dpiScale);
                bool hasCursor = GetCursorPos(out POINT pt);
                bool isInside = hasCursor &&
                    IslandLayoutMath.IsPointInsidePillBounds(pt.X, pt.Y, _windowX, _windowY, _windowW, _windowH);

                double xDip = hasCursor ? pt.X / scale : 0.0;
                double yDip = hasCursor ? pt.Y / scale : 0.0;

                HoverDwellDecision decision = _hoverIntentCoordinator.EvaluateDwellElapsed(
                    xDip,
                    yDip,
                    Environment.TickCount64,
                    isPointerStillInside: isInside);

                if (decision == HoverDwellDecision.Expand)
                {
                    ExpandIsland(ResolveCollapsedTargetTab(), IslandActivationSource.PointerHover);
                }
                else if (decision == HoverDwellDecision.RetryDwell)
                {
                    if (_hoverExpandDwellTimer != null)
                    {
                        _hoverExpandDwellTimer.Interval = TimeSpan.FromMilliseconds(_hoverIntentCoordinator.DwellDelayMs);
                        _hoverExpandDwellTimer.Start();
                    }
                }
                else if (!_isExpanded && !_isNotificationShowing)
                {
                    _activeStiffness = CloseSpringStiffness;
                    _activeDamping = CloseSpringDamping;
                    RecalculateTargetSize();
                }
            }
            catch (Exception ex)
            {
                UiExceptionGuard.LogException("MainWindow.HoverExpandDwellTimer_Tick failed", ex);
            }
        }

        private void Island_PointerExited(object sender, PointerRoutedEventArgs e)
        {
            try
            {
                _cueCoordinator?.SetPointerHovered(false);
                CancelPendingHoverExpand(recalculateSize: !_isExpanded);
                ExitIdlePeek();

                if (!_isExpanded || _isDraggingFromShelf || _isDraggingWindow || HasOpenPopups()) return;
                if (Environment.TickCount64 - _lastExpandTick <= 300) return;

                bool isIslandForeground = GetForegroundWindow() == _hwnd;
                bool textFocused = isIslandForeground && IsTextInputFocusedInsideRoot();
                if (!_focusCoordinator.ShouldSkipCursorOutsideAutoCollapse(_expandOnClick, isIslandForeground, textFocused))
                {
                    if (_hoverCollapseDelayTimer != null && !_hoverCollapseDelayTimer.IsEnabled)
                    {
                        _hoverCollapseDelayTimer.Start();
                    }
                }
            }
            catch (Exception ex)
            {
                UiExceptionGuard.LogException("MainWindow.Island_PointerExited failed", ex);
            }
        }

        private static bool HasStorageItemsPayload(DataPackageView dataView)
        {
            if (dataView == null)
            {
                return false;
            }

            try
            {
                return dataView.Contains(StandardDataFormats.StorageItems);
            }
            catch
            {
                return false;
            }
        }

        private void CancelPendingDragDwell()
        {
            _dragExpandDwellTimer?.Stop();
            _shelfDragDwellCoordinator.Cancel();
        }

        private void Island_DragEnter(object sender, DragEventArgs e)
        {
            bool hasDataView = e.DataView != null;
            bool hasStorageItems = HasStorageItemsPayload(e.DataView);
            if (!ShelfDragDwellCoordinator.ShouldAcceptDragPayload(
                    _isDraggingFromShelf,
                    hasDataView,
                    hasStorageItems))
            {
                CancelPendingDragDwell();
                e.AcceptedOperation = DataPackageOperation.None;
                return;
            }

            if (_shelfDragDwellCoordinator.TryBeginDwell(
                    _isDraggingFromShelf,
                    hasDataView,
                    hasStorageItems,
                    _isExpanded,
                    _activeTab))
            {
                if (_dragExpandDwellTimer != null)
                {
                    _dragExpandDwellTimer.Interval = TimeSpan.FromMilliseconds(_hoverIntentCoordinator.DwellDelayMs);
                    _dragExpandDwellTimer.Stop();
                    _dragExpandDwellTimer.Start();
                }
            }
        }

        private void Island_DragLeave(object sender, DragEventArgs e)
        {
            if (GetCursorPos(out POINT pt) &&
                IslandLayoutMath.IsPointInsidePillBounds(pt.X, pt.Y, _windowX, _windowY, _windowW, _windowH))
            {
                return;
            }

            CancelPendingDragDwell();
        }

        private void DragExpandDwellTimer_Tick(object sender, object e)
        {
            try
            {
                _dragExpandDwellTimer?.Stop();

                if (_hardwareMonitorsDisposed)
                {
                    _shelfDragDwellCoordinator.Cancel();
                    return;
                }

                bool isInside = GetCursorPos(out POINT pt) &&
                    IslandLayoutMath.IsPointInsidePillBounds(pt.X, pt.Y, _windowX, _windowY, _windowW, _windowH);

                if (!_shelfDragDwellCoordinator.CompleteDwell(
                        _isDraggingFromShelf,
                        isPointerStillInside: isInside,
                        _isExpanded,
                        _activeTab))
                {
                    return;
                }

                CancelPendingHoverExpand(recalculateSize: false);
                _activeTab = "Shelf";
                EnsureShelfHydrated();
                if (!_isExpanded)
                {
                    ExpandIsland("Shelf", IslandActivationSource.PointerHover);
                }
                else
                {
                    SelectTabUI("Shelf");
                    RecalculateTargetSize();
                }
            }
            catch (Exception ex)
            {
                UiExceptionGuard.LogException("MainWindow.DragExpandDwellTimer_Tick failed", ex);
            }
        }

        // --- Drag-to-Move (when unlocked in Settings) & Interactive Collapsed Click ---
        private void BeginWindowDrag(UIElement captureElement, PointerRoutedEventArgs e)
        {
            if (_isPositionLocked) return;
            var props = e.GetCurrentPoint(captureElement).Properties;
            if (!props.IsLeftButtonPressed) return;

            CancelPendingHoverExpand(recalculateSize: !_isExpanded);
            ExitIdlePeek();

            if (GetCursorPos(out POINT pt))
            {
                _isDraggingWindow = true;
                UpdateCompositorPassthroughRegions();
                _dragStartCursor = pt;
                _dragStartCanvasX = _canvasX;
                _dragStartCanvasY = _canvasY;
                _dragMovedDistance = 0;
                _dragMonitors = GetConnectedMonitors();
                captureElement.CapturePointer(e.Pointer);
            }
        }

        private void TopNav_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            BeginWindowDrag(TopNav, e);
        }

        private void CollapsedExpandButton_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (!_isPositionLocked)
            {
                BeginWindowDrag(CollapsedContent, e);
            }
        }

        private void CollapsedExpandButton_Click(object sender, RoutedEventArgs e)
        {
            CancelPendingHoverExpand(recalculateSize: false);

            if (_isRecordingActive)
            {
                return;
            }

            if (_suppressNextCollapsedClick)
            {
                _suppressNextCollapsedClick = false;
                return;
            }

            if (!_isExpanded)
            {
                var source = sender is Control ctrl && ctrl.FocusState == FocusState.Keyboard
                    ? IslandActivationSource.KeyboardHotkey
                    : IslandActivationSource.PointerClick;

                ExpandIsland(ResolveCollapsedTargetTab(), source);
            }
        }

        private void IslandDrag_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (!_isDraggingWindow || _appWindow == null) return;
            if (GetCursorPos(out POINT pt))
            {
                int dx = pt.X - _dragStartCursor.X;
                int dy = pt.Y - _dragStartCursor.Y;
                _dragMovedDistance = Math.Max(_dragMovedDistance, Math.Sqrt(dx * dx + dy * dy));

                if (_dragMovedDistance > IslandLayoutMath.GetScaledDragThresholdPx(_dpiScale))
                {
                    var monitors = _dragMonitors != null && _dragMonitors.Count > 0
                        ? _dragMonitors
                        : GetConnectedMonitors();

                    CrossMonitorDragResult drag = IslandLayoutMath.ComputeCrossMonitorDrag(
                        monitors,
                        GetCachedMonitorInfo(),
                        pt.X,
                        pt.Y,
                        _dragStartCanvasX + dx,
                        _dragStartCanvasY + dy,
                        _canvasW,
                        _canvasH,
                        _dpiScale);

                    bool monitorChanged = !string.Equals(drag.ActiveMonitor.Id, _activeMonitorId, StringComparison.OrdinalIgnoreCase);
                    if (monitorChanged)
                    {
                        ApplyActiveMonitorInfo(drag.ActiveMonitor);
                    }

                    if (drag.CanvasX != _canvasX || drag.CanvasY != _canvasY || monitorChanged)
                    {
                        _canvasX = drag.CanvasX;
                        _canvasY = drag.CanvasY;
                        int leftInCanvas = (_canvasW - _windowW) / 2;
                        int topInCanvas = Math.Max(0, (int)Math.Round(_shellTopInsetDip * _dpiScale));
                        _windowX = _canvasX + leftInCanvas;
                        _windowY = _canvasY + topInCanvas;

                        _customOffsetX = drag.OffsetX;
                        _customOffsetY = drag.OffsetY + _shellTopInsetDip;

                        _appWindow.Move(new Windows.Graphics.PointInt32(_canvasX, _canvasY));
                        UpdatePositionCoordsLabel();
                    }
                }
            }
        }

        private void IslandDrag_PointerReleased(object sender, PointerRoutedEventArgs e)
        {
            if (!_isDraggingWindow) return;
            bool wasClick = _dragMovedDistance <= IslandLayoutMath.GetScaledClickThresholdPx(_dpiScale);
            _isDraggingWindow = false;
            _dragMonitors = null;
            try { (sender as UIElement)?.ReleasePointerCapture(e.Pointer); } catch { }

            if (!wasClick)
            {
                if (ReferenceEquals(sender, CollapsedContent)) _suppressNextCollapsedClick = true;
                if (!string.IsNullOrWhiteSpace(_activeMonitorId))
                {
                    _targetMonitorId = _activeMonitorId;
                }
                var monitors = GetConnectedMonitors();
                SyncDisplayMonitorSelector(monitors);
                double currentScale = GetDpiScale();
                if (Math.Abs(currentScale - _dpiScale) > 0.001)
                {
                    PlaceCanvasWindow(dpiScaleOverride: currentScale);
                }
                else
                {
                    UpdateCompositorPassthroughRegions();
                }
                SaveSettings();
            }
            else if (ReferenceEquals(sender, CollapsedContent) && !_isExpanded)
            {
                UpdateCompositorPassthroughRegions();
                _suppressNextCollapsedClick = true;
                ExpandIsland(ResolveCollapsedTargetTab());
            }
            else
            {
                UpdateCompositorPassthroughRegions();
            }
        }

        private void CollapsedRamIndicator_Click(object sender, RoutedEventArgs e)
        {
            ExpandIsland("System");
        }

        private void CollapsedLowBatteryIndicator_Click(object sender, RoutedEventArgs e)
        {
            ExpandIsland("System");
        }

        private void ToggleRamAlertSnooze_Click(object sender, RoutedEventArgs e)
        {
            if (_ramAlertHysteresisPolicy.IsSnoozedForSession)
            {
                _ramAlertHysteresisPolicy.ResetSnooze();
            }
            else
            {
                _ramAlertHysteresisPolicy.SnoozeForSession();
            }

            UpdateRamSnoozeUi();
            UpdateCollapsedState(recalculateSize: false);
        }

        private void UpdateRamSnoozeUi()
        {
            bool snoozed = _ramAlertHysteresisPolicy.IsSnoozedForSession;
            if (CollapsedRamSnoozeMenuItem != null)
            {
                CollapsedRamSnoozeMenuItem.Text = snoozed
                    ? "Resume RAM popups"
                    : "Snooze RAM popups this session";
            }

            if (CollapsedRamIndicator != null)
            {
                RamSeverityInfo ramSeverity = RamSeverityPresentation.Resolve(
                    _latestRamPercent,
                    _ramAlertThreshold,
                    snoozed);
                ToolTipService.SetToolTip(CollapsedRamIndicator, ramSeverity.CollapsedPillToolTip);
            }

            if (SysRamSnoozeBtn != null)
            {
                SysRamSnoozeBtn.Visibility = _ramAlertEnabled ? Visibility.Visible : Visibility.Collapsed;
                SysRamSnoozeBtn.Background = snoozed ? _brushCollapsedRamBgWarning : GetCachedBrush(0xFF, 0x1E, 0x20, 0x26);
                SysRamSnoozeBtn.BorderBrush = GetCachedBrush(0, 0, 0, 0);
                string tooltip = snoozed
                    ? "RAM alert popups snoozed for this session — click to resume"
                    : "Snooze RAM alert popups for this session";
                ToolTipService.SetToolTip(SysRamSnoozeBtn, tooltip);
                AutomationProperties.SetName(SysRamSnoozeBtn, tooltip);
            }

            if (SysRamSnoozeIcon != null)
            {
                SysRamSnoozeIcon.Glyph = snoozed ? "\uE7ED" : "\uEA8F";
                SysRamSnoozeIcon.Foreground = snoozed ? _brushRamWarning : GetCachedBrush(0xFF, 0x94, 0xA3, 0xB8);
            }
        }

        private void CollapsedMicMuteIndicator_Click(object sender, RoutedEventArgs e)
        {
            ExpandIsland("System");
        }

        private void CollapsedDataGuardIndicator_Click(object sender, RoutedEventArgs e)
        {
            ExpandIsland("DataGuard");
        }

        private void CollapsedUpdateIndicator_Click(object sender, RoutedEventArgs e)
        {
            if (_isRecordingActive) return;
            ExpandIsland("Settings");
        }

        private void CollapsedDownloadIndicator_Click(object sender, RoutedEventArgs e)
        {
            if (_isRecordingActive) return;
            var snap = _latestDownloadSnapshot;
            var item = snap?.PrimaryDownload;
            if (item == null)
            {
                return;
            }

            if (item.Source == DownloadSource.Browser)
            {
                if (snap.State == DownloadVisualState.Completed && !string.IsNullOrWhiteSpace(item.FinalFilePath))
                {
                    SyncDownloadActionFlyoutItems(item);
                    if (CollapsedDownloadActionFlyout != null)
                    {
                        _pendingDownloadFlyoutItem = item;
                        CollapsedDownloadActionFlyout.ShowAt(CollapsedDownloadIndicator);
                    }
                    return;
                }

                string downloadsDir = _downloadsWatcherService?.WatchedDirectory
                    ?? KnownFolderResolver.TryGetDownloadsFolderPath();
                if (!string.IsNullOrWhiteSpace(downloadsDir) && Directory.Exists(downloadsDir))
                {
                    ProcessLauncher.TryStartShell(downloadsDir);
                }
                return;
            }

            if (snap.State == DownloadVisualState.Completed || snap.State == DownloadVisualState.Failed)
            {
                _unifiedDownloadFeed?.DismissCompletionCue();
            }

            if (!string.IsNullOrWhiteSpace(item.TargetTab))
            {
                ExpandIsland(item.TargetTab);
            }
        }

        private void SyncDownloadActionFlyoutItems(UnifiedDownloadItem item)
        {
            bool hasFile = item != null
                && item.Source == DownloadSource.Browser
                && !string.IsNullOrWhiteSpace(item.FinalFilePath)
                && File.Exists(item.FinalFilePath);

            if (CollapsedDownloadOpenFileMenuItem != null)
            {
                CollapsedDownloadOpenFileMenuItem.IsEnabled = hasFile;
            }
            if (CollapsedDownloadAddToShelfMenuItem != null)
            {
                CollapsedDownloadAddToShelfMenuItem.IsEnabled = hasFile;
            }
            if (CollapsedDownloadRevealMenuItem != null)
            {
                CollapsedDownloadRevealMenuItem.IsEnabled = hasFile;
            }
        }

        private void CollapsedDownloadActionFlyout_Opening(object sender, object e)
        {
            _downloadFlyoutGeneration++;
            _capturedDownloadFlyoutItem = _pendingDownloadFlyoutItem ?? _latestDownloadSnapshot?.PrimaryDownload;
            _pendingDownloadFlyoutItem = null;
            SyncDownloadActionFlyoutItems(_capturedDownloadFlyoutItem);
            _unifiedDownloadFeed?.PauseCompletionExpiry();
            WindowPopup_Opened(sender, e);
        }

        private void CollapsedDownloadActionFlyout_Closed(object sender, object e)
        {
            long closedGeneration = _downloadFlyoutGeneration;
            _unifiedDownloadFeed?.ResumeCompletionExpiry();
            WindowPopup_Closed(sender, e);
            DispatcherQueue?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (_downloadFlyoutGeneration == closedGeneration)
                {
                    _capturedDownloadFlyoutItem = null;
                }
            });
        }

        private UnifiedDownloadItem ConsumeCapturedDownloadFlyoutItem()
        {
            UnifiedDownloadItem item = _capturedDownloadFlyoutItem ?? _latestDownloadSnapshot?.PrimaryDownload;
            _capturedDownloadFlyoutItem = null;
            return item;
        }

        private void CollapsedDownloadOpenFile_Click(object sender, RoutedEventArgs e)
        {
            var item = ConsumeCapturedDownloadFlyoutItem();
            if (item == null || string.IsNullOrWhiteSpace(item.FinalFilePath) || !File.Exists(item.FinalFilePath))
            {
                return;
            }

            ProcessLauncher.TryStartShell(item.FinalFilePath);
            _unifiedDownloadFeed?.DismissCompletionCue();
        }

        private void CollapsedDownloadAddToShelf_Click(object sender, RoutedEventArgs e)
        {
            var item = ConsumeCapturedDownloadFlyoutItem();
            if (item == null || string.IsNullOrWhiteSpace(item.FinalFilePath) || !File.Exists(item.FinalFilePath))
            {
                return;
            }

            string displayTitle = string.IsNullOrWhiteSpace(item.Title)
                ? Path.GetFileName(item.FinalFilePath)
                : item.Title;

            if (!_storeHydration.IsHydrated(SecondaryStoreKind.Shelf))
            {
                _ = AddDownloadedFileToShelfAfterHydrationAsync(item.FinalFilePath, displayTitle);
                return;
            }

            EnsureShelfHydrated();
            var added = _shelfController.AddFiles(new[] { item.FinalFilePath });
            if (added.Count > 0)
            {
                SaveShelf();
                UpdateShelfHeaderAndSize();
                _accessibilityAnnouncer?.AnnounceStatus(
                    $"Added {displayTitle} to Shelf",
                    UnifiedDownloadFeed.DownloadAnnouncementActivityId,
                    actionCompleted: true);
                _unifiedDownloadFeed?.DismissCompletionCue();
                ShowNotificationBanner(
                    "SHELF",
                    "Added to Shelf",
                    $"{displayTitle} — click to open Shelf",
                    "\uE8F1",
                    targetTab: "Shelf",
                    isPassive: false);
            }
            else
            {
                _accessibilityAnnouncer?.AnnounceStatus(
                    $"{displayTitle} is already on Shelf",
                    UnifiedDownloadFeed.DownloadAnnouncementActivityId,
                    actionCompleted: true);
                _unifiedDownloadFeed?.DismissCompletionCue();
                ShowNotificationBanner(
                    "SHELF",
                    "Already on Shelf",
                    $"{displayTitle} — click to open Shelf",
                    "\uE8F1",
                    targetTab: "Shelf",
                    isPassive: false);
            }
        }

        private async Task AddDownloadedFileToShelfAfterHydrationAsync(string finalFilePath, string displayTitle)
        {
            try
            {
                await EnsureShelfStoreHydratedAsync();
                await EnqueueOnUiThreadAsync(() =>
                {
                    if (_shutdownResourcesDisposed || string.IsNullOrWhiteSpace(finalFilePath) || !File.Exists(finalFilePath))
                    {
                        return;
                    }

                    EnsureShelfHydrated();
                    var added = _shelfController.AddFiles(new[] { finalFilePath });
                    if (added.Count > 0)
                    {
                        SaveShelf();
                        UpdateShelfHeaderAndSize();
                        _accessibilityAnnouncer?.AnnounceStatus(
                            $"Added {displayTitle} to Shelf",
                            UnifiedDownloadFeed.DownloadAnnouncementActivityId,
                            actionCompleted: true);
                        _unifiedDownloadFeed?.DismissCompletionCue();
                        ShowNotificationBanner(
                            "SHELF",
                            "Added to Shelf",
                            $"{displayTitle} — click to open Shelf",
                            "\uE8F1",
                            targetTab: "Shelf",
                            isPassive: false);
                    }
                    else
                    {
                        _accessibilityAnnouncer?.AnnounceStatus(
                            $"{displayTitle} is already on Shelf",
                            UnifiedDownloadFeed.DownloadAnnouncementActivityId,
                            actionCompleted: true);
                        _unifiedDownloadFeed?.DismissCompletionCue();
                        ShowNotificationBanner(
                            "SHELF",
                            "Already on Shelf",
                            $"{displayTitle} — click to open Shelf",
                            "\uE8F1",
                            targetTab: "Shelf",
                            isPassive: false);
                    }
                });
            }
            catch { }
        }

        private void CollapsedDownloadReveal_Click(object sender, RoutedEventArgs e)
        {
            var item = ConsumeCapturedDownloadFlyoutItem();
            if (item == null || string.IsNullOrWhiteSpace(item.FinalFilePath) || !File.Exists(item.FinalFilePath))
            {
                return;
            }

            string args = ShelfFileActionService.BuildExplorerSelectArguments(item.FinalFilePath);
            if (!string.IsNullOrWhiteSpace(args))
            {
                ProcessLauncher.TryStartShell("explorer.exe", args);
            }
            _unifiedDownloadFeed?.DismissCompletionCue();
        }

        private void CollapsedDownloadDismiss_Click(object sender, RoutedEventArgs e)
        {
            _capturedDownloadFlyoutItem = null;
            _unifiedDownloadFeed?.DismissCompletionCue();
        }

        private void CollapsedKeepAwakeIndicator_Click(object sender, RoutedEventArgs e)
        {
            ExpandIsland("System");
        }

        private void CollapsedPomodoroIndicator_Click(object sender, RoutedEventArgs e)
        {
            ExpandIsland("Pomodoro");
        }

        private void CollapsedTaskIndicator_Click(object sender, RoutedEventArgs e)
        {
            ExpandIsland("Tasks");
        }

        private void CollapsedMeetingIndicator_Click(object sender, RoutedEventArgs e)
        {
            var meeting = _activeUpcomingMeeting;
            if (meeting != null && CalendarMeetingHelper.TryParseAllowedMeetingUri(meeting.MeetingUrl, out Uri uri))
            {
                RunUiAction(nameof(CollapsedMeetingIndicator_Click), async () =>
                {
                    try
                    {
                        await Launcher.LaunchUriAsync(uri);
                    }
                    catch
                    {
                        ExpandIsland("Calendar");
                    }
                });
                return;
            }

            ExpandIsland("Calendar");
        }

        private void CollapsedContent_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
        {
            if (_isExpanded) return;
            int delta = e.GetCurrentPoint(CollapsedContent).Properties.MouseWheelDelta;
            int step = delta > 0 ? 4 : -4;

            if (_isOsdHudActive && _activeOsdMode == "Brightness")
            {
                int next = Math.Clamp((_lastBrightnessPercent < 0 ? 50 : _lastBrightnessPercent) + step, 0, 100);
                _lastBrightnessPercent = next;
                ShowOsdHud("Brightness", next, false);
                SyncBrightnessSliderUI(next);
                QueueBrightnessWrite(next);
                e.Handled = true;
            }
            else if (!_isOsdHudActive && CanPeekIdleMetrics())
            {
                AdvanceIdleCarousel();
                e.Handled = true;
            }
            else if (_isOsdHudActive || _expandOnClick)
            {
                int cur = _lastVolumePercent < 0 ? 50 : _lastVolumePercent;
                int next = Math.Clamp(cur + step, 0, 100);
                if (AudioVolumeController.TrySetVolume(next))
                {
                    _lastVolumePercent = next;
                    _lastVolumeMuted = false;
                    ShowOsdHud("Volume", next, false);
                    SyncVolumeSliderUI(next, false);
                }
                e.Handled = true;
            }
        }

        private void OsdHudSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
        {
            if (_suppressOsdSlider || !_isOsdHudActive) return;
            int pct = (int)Math.Clamp(Math.Round(e.NewValue), 0, 100);

            if (_activeOsdMode == "Volume")
            {
                if (AudioVolumeController.TrySetVolume(pct))
                {
                    _lastVolumePercent = pct;
                    _lastVolumeMuted = false;
                    ShowOsdHud("Volume", pct, false);
                    SyncVolumeSliderUI(pct, false);
                }
            }
            else if (_activeOsdMode == "Brightness")
            {
                _lastBrightnessPercent = pct;
                ShowOsdHud("Brightness", pct, false);
                SyncBrightnessSliderUI(pct);
                QueueBrightnessWrite(pct);
            }
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            bool isKeyboard = sender is Control ctrl && ctrl.FocusState == FocusState.Keyboard;
            CollapseIsland(restorePreviousFocus: isKeyboard);
        }

        private static void ToggleIslandVisibility(object parameter)
        {
            if (_instance == null) return;
            _instance.CancelPendingHoverExpand(recalculateSize: false);
            var activationSource = parameter is IslandActivationSource src
                ? src
                : IslandActivationSource.PointerClick;

            if (_instance._isHidden)
            {
                _instance._isHidden = false;
                _instance._appWindow.Show(false);
                _instance.ExpandIsland(_instance.ResolveCollapsedTargetTab(), activationSource);
                _instance.SyncAudioWaveformState();
            }
            else
            {
                if (!_instance._isExpanded)
                {
                    _instance.ExpandIsland(_instance.ResolveCollapsedTargetTab(), activationSource);
                }
                else
                {
                    _instance.CollapseIsland(restorePreviousFocus: activationSource == IslandActivationSource.KeyboardHotkey);
                }
            }
        }

        private void ShowIsland_Click(object sender, RoutedEventArgs e)
        {
            ToggleIslandVisibility(IslandActivationSource.PointerClick);
        }

        private async Task ShutdownDataGuardBeforeExitAsync()
        {
            var controller = _dataGuardController;
            if (controller == null) return;

            try
            {
                controller.StatusChanged -= OnDataGuardStatusChanged;
                Task disableTask = controller.DisableAsync();
                Task completed = await Task.WhenAny(disableTask, Task.Delay(TimeSpan.FromSeconds(2)));
                if (completed == disableTask)
                {
                    await disableTask;
                }
                else
                {
                    _ = disableTask.ContinueWith(
                        static t => _ = t.Exception,
                        TaskContinuationOptions.OnlyOnFaulted);
                }
            }
            catch { }
        }

        private void ExitApp_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(ExitApp_Click), async () =>
            {
                if (_isExiting) return;
                _isExiting = true;
                EndHotkeyCapture(demoteFocus: false);
                _hotkeyManager.UnregisterAll();
                await ShellLifecycleCoordinator.ExecuteAppExitSequenceAsync(
                    shutdownDataGuardAsync: ShutdownDataGuardBeforeExitAsync,
                    cleanupHardwareMonitors: CleanupHardwareMonitors,
                    flushAndDisposeResourcesAsync: FlushAndDisposeShutdownResourcesAsync,
                    exitApplication: () => Application.Current.Exit());
            });
        }

        private void MainWindow_Closed(object sender, WindowEventArgs args)
        {
            try
            {
                EndHotkeyCapture(demoteFocus: false);
            }
            finally
            {
                _hotkeyCaptureHook?.Dispose();
            }
            _accessibilityAnnouncer?.Dispose();
            CleanupHardwareMonitors();
            FlushAndDisposeShutdownResources();
        }

        private async Task FlushAndDisposeShutdownResourcesAsync()
        {
            if (_shutdownResourcesDisposed) return;
            _shutdownResourcesDisposed = true;

            try
            {
                await _jsonStore.FlushAllAsync(TimeSpan.FromSeconds(3));
            }
            catch { }

            DisposeShutdownResources();
        }

        private void FlushAndDisposeShutdownResources()
        {
            if (_shutdownResourcesDisposed) return;
            _shutdownResourcesDisposed = true;

            try
            {
                if (_shellVisual != null)
                {
                    _shellVisual.Clip = null;
                    _shellVisual = null;
                }
                if (ShellShadowHost != null)
                {
                    ElementCompositionPreview.SetElementChildVisual(ShellShadowHost, null);
                }
                _shellShadowVisual?.Dispose();
                _shellShadowVisual = null;
                _shellDropShadow?.Dispose();
                _shellDropShadow = null;
                _shellShadowMaskBrush?.Dispose();
                _shellShadowMaskBrush = null;
                _shellShadowMaskSurface?.Dispose();
                _shellShadowMaskSurface = null;
                _shellShadowMaskVisual?.Dispose();
                _shellShadowMaskVisual = null;
                _shellShadowMaskShape?.Dispose();
                _shellShadowMaskShape = null;
                _shellShadowMaskFillBrush?.Dispose();
                _shellShadowMaskFillBrush = null;
                _shellClip?.Dispose();
                _shellClip = null;
                _shellPathClipGeometry?.Dispose();
                _shellPathClipGeometry = null;
                _shellClipGeometry?.Dispose();
                _shellClipGeometry = null;
                _bezelNotchPathBuilder?.Dispose();
                _bezelNotchPathBuilder = null;
            }
            catch { }
            try
            {
                _jsonStore.FlushAll(TimeSpan.FromSeconds(3));
            }
            catch { }

            DisposeShutdownResources();
        }

        private void DisposeShutdownResources()
        {
            try { _shelfThumbnailLoader?.Dispose(); } catch { }
            try { TrayIcon?.Dispose(); } catch { }
            try { _jsonStore?.Dispose(); } catch { }
        }

        // ====================================================================
        // 4. COLORFUL TOP NAVIGATION TABS, KEYBOARD NAV & HOVER-INTENT SWITCH
        // ====================================================================
        private void TopNav_GotFocus(object sender, RoutedEventArgs e)
        {
            if (e.OriginalSource is Control ctrl &&
                (ctrl.FocusState == FocusState.Keyboard || ctrl.FocusState == FocusState.Programmatic))
            {
                _isKeyboardNavigatingTopNav = true;
                CancelPendingHoverTabSwitch();
                CancelPendingMoreTabsHoverOpen();
            }
        }

        private void TopNav_LostFocus(object sender, RoutedEventArgs e)
        {
            var focused = RootLayout?.XamlRoot != null
                ? FocusManager.GetFocusedElement(RootLayout.XamlRoot) as DependencyObject
                : null;
            if (!IsDescendantOf(focused, TopNav))
            {
                _isKeyboardNavigatingTopNav = false;
            }
        }

        private void TopNavItem_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key != VirtualKey.Left && e.Key != VirtualKey.Right &&
                e.Key != VirtualKey.Home && e.Key != VirtualKey.End)
            {
                return;
            }

            var navItems = new List<Control>
            {
                SpotifyTab, SystemTab, DataGuardTab, RecordTab, VoiceTab, CalendarTab, TasksTab, ClipboardTab, ShelfTab, PomodoroTab
            }.Where(c => c != null && c.Visibility == Visibility.Visible).ToList();
            if (MoreTabsButton != null && MoreTabsButton.Visibility == Visibility.Visible)
            {
                navItems.Add(MoreTabsButton);
            }
            if (DragUnlockBadge != null && DragUnlockBadge.Visibility == Visibility.Visible)
            {
                navItems.Add(DragUnlockBadge);
            }
            if (TopCommandToggleBtn != null && TopCommandToggleBtn.Visibility == Visibility.Visible)
            {
                navItems.Add(TopCommandToggleBtn);
            }
            navItems.Add(SettingsButton);
            navItems.Add(CloseButton);

            int currentIndex = navItems.IndexOf(sender as Control);
            if (currentIndex < 0 || navItems.Count == 0) return;

            int nextIndex = e.Key switch
            {
                VirtualKey.Right => (currentIndex + 1) % navItems.Count,
                VirtualKey.Left => (currentIndex - 1 + navItems.Count) % navItems.Count,
                VirtualKey.Home => 0,
                VirtualKey.End => navItems.Count - 1,
                _ => currentIndex
            };

            _isKeyboardNavigatingTopNav = true;
            CancelPendingHoverTabSwitch();
            CancelPendingMoreTabsHoverOpen();
            navItems[nextIndex].Focus(FocusState.Keyboard);
            e.Handled = true;
        }

        private void ScheduleHoverTabSwitch(string tag)
        {
            if (_focusCoordinator.ShouldIgnoreHoverTabSwitch(_switchTabsOnHover, _isExpanded, _isKeyboardNavigatingTopNav))
            {
                return;
            }

            if (!_tabHoverCoordinator.TryScheduleHoverSwitch(
                tag,
                _activeTab,
                _switchTabsOnHover,
                _isExpanded,
                _isKeyboardNavigatingTopNav,
                Environment.TickCount64,
                out int effectiveDelayMs))
            {
                CancelPendingHoverTabSwitch();
                return;
            }

            _pendingHoverTabTag = tag;
            if (_hoverTabSwitchTimer != null)
            {
                _hoverTabSwitchTimer.Stop();
                _hoverTabSwitchTimer.Interval = TimeSpan.FromMilliseconds(effectiveDelayMs);
                _hoverTabSwitchTimer.Start();
            }
        }

        private void CancelPendingHoverTabSwitch(string tagFilter = null)
        {
            _tabHoverCoordinator.Cancel(tagFilter);
            if (tagFilter == null || string.Equals(_pendingHoverTabTag, tagFilter, StringComparison.Ordinal))
            {
                _pendingHoverTabTag = null;
                _hoverTabSwitchTimer?.Stop();
            }
        }

        private void TopNav_PointerExited(object sender, PointerRoutedEventArgs e)
        {
            CancelPendingHoverTabSwitch();
        }

        private void SwitchExpandedTab(string tag)
        {
            if (string.IsNullOrWhiteSpace(tag) || _hardwareMonitorsDisposed || _isExiting || _isSwitchingTab)
            {
                return;
            }

            _isSwitchingTab = true;
            try
            {
                CancelPendingHoverTabSwitch();
                _tabHoverCoordinator.RecordExplicitSwitch(Environment.TickCount64);
                _activeTab = tag;
                SelectTabUI(tag);
                RecalculateTargetSize();
            }
            finally
            {
                _isSwitchingTab = false;
            }
        }

        private void HoverTabSwitchTimer_Tick(object sender, object e)
        {
            try
            {
                _hoverTabSwitchTimer?.Stop();
                _pendingHoverTabTag = null;

                if (_hardwareMonitorsDisposed || _isExiting || _isSwitchingTab)
                {
                    return;
                }

                if (!_tabHoverCoordinator.TryConsumeElapsedSwitch(
                    _activeTab,
                    _switchTabsOnHover,
                    _isExpanded,
                    _isKeyboardNavigatingTopNav,
                    Environment.TickCount64,
                    out string targetTag))
                {
                    return;
                }

                if (_focusCoordinator.ShouldIgnoreHoverTabSwitch(_switchTabsOnHover, _isExpanded, _isKeyboardNavigatingTopNav))
                {
                    return;
                }

                SwitchExpandedTab(targetTag);
            }
            catch (Exception ex)
            {
                UiExceptionGuard.LogException("MainWindow.HoverTabSwitchTimer_Tick failed", ex);
            }
        }

        private void Tab_Click(object sender, RoutedEventArgs e)
        {
            if (sender is RadioButton tab && tab.Tag is string tag)
            {
                bool wasKeyboardFocus = tab.FocusState == FocusState.Keyboard;
                if (tab.FocusState == FocusState.Pointer)
                {
                    _isKeyboardNavigatingTopNav = false;
                }
                SwitchExpandedTab(tag);
                if (wasKeyboardFocus && tab.Visibility != Visibility.Visible)
                {
                    FocusActiveTabButton();
                }
                PlayTactileButtonClick();
            }
        }

        private void Tab_PointerEntered(object sender, PointerRoutedEventArgs e)
        {
            if (sender is RadioButton tab && tab.Tag is string tag)
            {
                ScheduleHoverTabSwitch(tag);
            }
        }

        private void Tab_PointerExited(object sender, PointerRoutedEventArgs e)
        {
            if (sender is RadioButton tab && tab.Tag is string tag)
            {
                CancelPendingHoverTabSwitch(tag);
            }
        }

        private void SettingsButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Control ctrl && ctrl.FocusState == FocusState.Pointer)
            {
                _isKeyboardNavigatingTopNav = false;
            }
            SwitchExpandedTab("Settings");
        }

        private void SettingsButton_PointerEntered(object sender, PointerRoutedEventArgs e)
        {
            ScheduleHoverTabSwitch("Settings");
        }

        private void SettingsButton_PointerExited(object sender, PointerRoutedEventArgs e)
        {
            CancelPendingHoverTabSwitch("Settings");
        }

        // ====================================================================
        // 4B. 3D BUTTON DEPTH + FILM-GRAIN NOISE TEXTURE + TACTILE CLICK
        // ====================================================================
        private void EnsureTactileClickWav()
        {
            if (_tactileClickWav != null) return;
            try
            {
                // Synthesize a crisp 8ms soft mechanical button tick WAV lazily on first click
                int sampleRate = 44100;
                int numSamples = 360;
                int dataBytes = numSamples * 2;
                using var ms = new MemoryStream(44 + dataBytes);
                using var bw = new BinaryWriter(ms);
                bw.Write(Encoding.ASCII.GetBytes("RIFF"));
                bw.Write(36 + dataBytes);
                bw.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
                bw.Write(16);
                bw.Write((short)1);
                bw.Write((short)1);
                bw.Write(sampleRate);
                bw.Write(sampleRate * 2);
                bw.Write((short)2);
                bw.Write((short)16);
                bw.Write(Encoding.ASCII.GetBytes("data"));
                bw.Write(dataBytes);
                var clickRng = new Random(42);
                for (int i = 0; i < numSamples; i++)
                {
                    double env = Math.Exp(-i / 48.0);
                    double tone = Math.Sin(2.0 * Math.PI * 1350.0 * i / sampleRate) * 0.65
                                + (clickRng.NextDouble() * 2.0 - 1.0) * 0.35;
                    short sample = (short)(tone * env * 5200);
                    bw.Write(sample);
                }
                _tactileClickWav = ms.ToArray();
            }
            catch { }
        }

        private void PlayTactileButtonClick()
        {
            try
            {
                EnsureTactileClickWav();
                if (_tactileClickWav != null)
                {
                    // SND_MEMORY (0x0004) | SND_ASYNC (0x0001) | SND_NODEFAULT (0x0002)
                    PlaySound(_tactileClickWav, IntPtr.Zero, 0x0007);
                }
            }
            catch { }
        }

        private LinearGradientBrush Create3DGradientBrush(Windows.UI.Color baseColor)
        {
            // Master UI Obsidian raised face: subtle 2-tone surface (cached to avoid duplicate DirectComposition brushes)
            bool isNeutralFallback = baseColor.A < 35;
            byte a = isNeutralFallback ? (byte)255 : baseColor.A;
            byte r = isNeutralFallback ? (byte)32 : baseColor.R;
            byte g = isNeutralFallback ? (byte)34 : baseColor.G;
            byte b = isNeutralFallback ? (byte)39 : baseColor.B;
            uint key = ((uint)a << 24) | ((uint)r << 16) | ((uint)g << 8) | b;
            if (_gradientBrushCache.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var topColor = Windows.UI.Color.FromArgb(
                a,
                (byte)Math.Min(255, r + (255 - r) * 4 / 100),
                (byte)Math.Min(255, g + (255 - g) * 4 / 100),
                (byte)Math.Min(255, b + (255 - b) * 4 / 100));

            var botColor = Windows.UI.Color.FromArgb(
                a,
                (byte)(r * 95 / 100),
                (byte)(g * 95 / 100),
                (byte)(b * 95 / 100));

            var brush = new LinearGradientBrush
            {
                StartPoint = new Windows.Foundation.Point(0, 0),
                EndPoint = new Windows.Foundation.Point(0, 1)
            };
            brush.GradientStops.Add(new GradientStop { Color = topColor, Offset = 0.0 });
            brush.GradientStops.Add(new GradientStop { Color = botColor, Offset = 1.0 });
            _gradientBrushCache[key] = brush;
            return brush;
        }

        private LinearGradientBrush Create3DBevelBorderBrush(Windows.UI.Color? accentTint = null)
        {
            uint key = accentTint.HasValue
                ? (0x80000000u | ((uint)accentTint.Value.R << 16) | ((uint)accentTint.Value.G << 8) | accentTint.Value.B)
                : 0u;
            if (_bevelBorderBrushCache.TryGetValue(key, out var cached))
            {
                return cached;
            }

            // High-contrast top-lit bevel rims (>= 3.0:1 against dark surfaces; no low-alpha or black bottom stops)
            var (topRim, midRim, botRim) = IslandContrastTokens.ComputeBevelRimStops(
                accentTint.HasValue ? ContrastColor.FromWinUiColor(accentTint.Value) : (ContrastColor?)null);

            var brush = new LinearGradientBrush
            {
                StartPoint = new Windows.Foundation.Point(0, 0),
                EndPoint = new Windows.Foundation.Point(0, 1)
            };
            brush.GradientStops.Add(new GradientStop { Color = topRim.ToWinUiColor(), Offset = 0.0 });
            brush.GradientStops.Add(new GradientStop { Color = midRim.ToWinUiColor(), Offset = 0.45 });
            brush.GradientStops.Add(new GradientStop { Color = botRim.ToWinUiColor(), Offset = 1.0 });
            _bevelBorderBrushCache[key] = brush;
            return brush;
        }

        private void ApplyDepthAndNoiseToTree(DependencyObject parent)
        {
            if (parent == null) return;
            if (parent is Button btn && !IslandStyling.GetSkipDepthStyling(btn))
            {
                StyleButtonWithDepthAndNoise(btn);
            }

            if (parent is Panel panel)
            {
                foreach (var child in panel.Children)
                {
                    ApplyDepthAndNoiseToTree(child);
                }
            }
            else if (parent is Border border && border.Child != null)
            {
                ApplyDepthAndNoiseToTree(border.Child);
            }
            else if (parent is ScrollViewer sv && sv.Content is DependencyObject svContent)
            {
                ApplyDepthAndNoiseToTree(svContent);
            }
            else if (parent is UserControl uc && uc.Content is DependencyObject ucContent)
            {
                ApplyDepthAndNoiseToTree(ucContent);
            }
            else if (parent is ContentControl cc && cc.Content is DependencyObject ccContent)
            {
                ApplyDepthAndNoiseToTree(ccContent);
            }
            else if (parent is ContentPresenter cp && cp.Content is DependencyObject cpContent)
            {
                ApplyDepthAndNoiseToTree(cpContent);
            }
        }

        private void DynamicButton_Loaded(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn)
            {
                StyleButtonWithDepthAndNoise(btn);
            }
        }

        private void StyleButtonWithDepthAndNoise(Button btn)
        {
            if (btn == null || IslandStyling.GetSkipDepthStyling(btn) || btn == NotificationBannerActionButton) return;
            if (!_styledButtons.TryMark(btn)) return;

            try
            {
                // Enforce crisp square/rectangular geometry (Master UI concentric control radii: 7-8px)
                btn.CornerRadius = new CornerRadius(6);

                Windows.UI.Color baseColor = Windows.UI.Color.FromArgb(255, 29, 31, 36);
                bool hasExplicitFill = false;
                if (btn.Background is SolidColorBrush scb)
                {
                    baseColor = scb.Color;
                    hasExplicitFill = scb.Color.A > 20;
                }

                // Subtle two-tone Obsidian face without outer stroke/outline
                if (hasExplicitFill)
                {
                    btn.Background = Create3DGradientBrush(baseColor);
                }
                btn.BorderBrush = GetCachedBrush(0, 0, 0, 0);
                btn.BorderThickness = new Thickness(0);

                // Crisp physical micro-press (0.5px) + tactile click feedback
                btn.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((s, args) =>
                {
                    btn.Translation = new System.Numerics.Vector3(0, 0.5f, 0);
                    PlayTactileButtonClick();
                }), true);

                btn.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((s, args) =>
                {
                    btn.Translation = new System.Numerics.Vector3(0, 0, 0);
                }), true);

                btn.PointerExited += (s, args) =>
                {
                    btn.Translation = new System.Numerics.Vector3(0, 0, 0);
                };
            }
            catch (Exception ex)
            {
                UiExceptionGuard.LogException("MainWindow.StyleButtonWithDepthAndNoise failed", ex);
            }
        }

        private Windows.UI.Color GetModuleAccentColor(string tag)
        {
            return tag switch
            {
                "Media" => Windows.UI.Color.FromArgb(255, 29, 185, 84),     // Emerald Green
                "System" => Windows.UI.Color.FromArgb(255, 34, 211, 238),   // Bright Cyan
                "DataGuard" => Windows.UI.Color.FromArgb(255, 20, 184, 166), // Teal
                "Record" => Windows.UI.Color.FromArgb(255, 239, 68, 68),     // Coral Red
                "Voice" => Windows.UI.Color.FromArgb(255, 34, 211, 238),     // Electric Cyan
                "Calendar" => Windows.UI.Color.FromArgb(255, 56, 189, 248), // Sky Blue
                "Tasks" => Windows.UI.Color.FromArgb(255, 168, 85, 247),    // Vivid Purple
                "Clipboard" => Windows.UI.Color.FromArgb(255, 6, 182, 212), // Cyan
                "Shelf" => Windows.UI.Color.FromArgb(255, 236, 72, 153),    // Rose Pink
                "Pomodoro" => Windows.UI.Color.FromArgb(255, 245, 158, 11), // Warm Amber
                "Settings" => Windows.UI.Color.FromArgb(255, 129, 140, 248),// Indigo
                _ => Windows.UI.Color.FromArgb(255, 255, 255, 255)
            };
        }

        private FrameworkElement GetRealizedTabPanel(string tag)
        {
            return tag switch
            {
                "Media" => MediaPanel,
                "Calendar" => CalendarPanel,
                "Tasks" => TasksPanel,
                "Clipboard" => ClipboardPanel,
                "Shelf" => ShelfPanel,
                "Pomodoro" => PomodoroPanel,
                "System" => SystemPanel,
                "DataGuard" => DataGuardPanel,
                "Record" => RecordPanel,
                "Voice" => VoicePanel,
                "Settings" => SettingsPanel,
                _ => null
            };
        }

        private void EnsureTabPanelRealized(string tag)
        {
            _tabPanelCoordinator.EnsureTabRealizedAndStyled(
                tag,
                realizePanel: panelName =>
                {
                    if (ContentArea == null) return false;
                    bool prevLoadingSettings = _isLoadingSettings;
                    bool prevUpdatingDataGuard = _isUpdatingDataGuardToggle;
                    bool prevSuppressVolume = _suppressVolumeSlider;
                    bool prevSuppressBrightness = _suppressBrightnessSlider;
                    _isLoadingSettings = true;
                    _isUpdatingDataGuardToggle = true;
                    _suppressVolumeSlider = true;
                    _suppressBrightnessSlider = true;
                    try
                    {
                        FrameworkElement realized = GetRealizedTabPanel(tag)
                            ?? (ContentArea.FindName(panelName) as FrameworkElement)
                            ?? (RootLayout?.FindName(panelName) as FrameworkElement);
                        return realized != null;
                    }
                    finally
                    {
                        _isLoadingSettings = prevLoadingSettings;
                        _isUpdatingDataGuardToggle = prevUpdatingDataGuard;
                        _suppressVolumeSlider = prevSuppressVolume;
                        _suppressBrightnessSlider = prevSuppressBrightness;
                    }
                },
                stylePanel: realizedTag =>
                {
                    var panel = GetRealizedTabPanel(realizedTag);
                    if (panel != null)
                    {
                        ApplyDepthAndNoiseToTree(panel);
                    }
                },
                hydratePanel: HydrateTabPanelOnFirstRealization);
        }

        private void HydrateTabPanelOnFirstRealization(string tag)
        {
            switch (tag)
            {
                case "Media":
                    if (PreferredMusicAppText != null) PreferredMusicAppText.Text = _preferredMusicApp;
                    _mediaHistoryUiDirty = true;
                    if (_currentSession != null)
                    {
                        UpdateMedia(_currentSession);
                    }
                    else
                    {
                        if (MediaPlayPauseBtn != null)
                        {
                            MediaPlayPauseBtn.Glyph = "\uF5B0";
                            AutomationHelper.UpdateMediaPlayPauseButton(MediaPlayPauseBtn, false);
                        }
                        if (MediaShuffleBtn != null)
                        {
                            MediaShuffleBtn.IsChecked = false;
                            MediaShuffleBtn.GlyphForeground = GetCachedBrush(255, 148, 163, 184);
                            AutomationHelper.UpdateMediaShuffleButton(MediaShuffleBtn, false);
                        }
                        if (MediaRepeatBtn != null)
                        {
                            MediaRepeatBtn.IsChecked = false;
                            MediaRepeatBtn.GlyphForeground = GetCachedBrush(255, 148, 163, 184);
                            AutomationHelper.UpdateMediaRepeatButton(MediaRepeatBtn, Windows.Media.MediaPlaybackAutoRepeatMode.None);
                        }
                        ApplyIdleMediaFallback();
                    }
                    UpdatePreferredMusicAppButtonVisibility();
                    EnsureWaveBarAnimatorsInitialized();
                    _ = EnsureMediaHistoryStoreHydratedAsync();
                    break;

                case "Calendar":
                    if (CalendarListView != null) CalendarListView.ItemsSource = _calendarList;
                    _ = EnsureCalendarStoreHydratedAsync();
                    break;

                case "Tasks":
                    if (TasksListView != null) TasksListView.ItemsSource = _tasksList;
                    RefreshTasksEmptyState(announce: false);
                    _ = EnsureTasksStoreHydratedAsync();
                    break;

                case "Clipboard":
                    if (ClipboardListView != null) ClipboardListView.ItemsSource = _filteredClipboardHistory;
                    RefreshClipboardFilter(announce: false);
                    _ = EnsureClipboardStoreHydratedAsync();
                    break;

                case "Shelf":
                    if (ShelfItemsRepeater != null) ShelfItemsRepeater.ItemsSource = _shelfController.Items;
                    UpdateShelfHeaderAndSize(recalculateSize: false, announce: false);
                    _ = EnsureShelfStoreHydratedAsync();
                    break;

                case "Pomodoro":
                    UpdatePomodoroDotsUI();
                    SyncFocusCountdownVisuals(announce: false);
                    break;

                case "System":
                    SyncDesktopUtilityUi();
                    RefreshHotkeyLabelsAndTooltips();
                    break;

                case "DataGuard":
                    if (DataGuardAppsListView != null) DataGuardAppsListView.ItemsSource = _dataGuardVisibleApps;
                    if (DataGuardBlockedListView != null) DataGuardBlockedListView.ItemsSource = _dataGuardBlockedApps;
                    if (WifiSessionAppsListView != null) WifiSessionAppsListView.ItemsSource = _wifiSessionApps;
                    if (_dataGuardController != null) UpdateDataGuardStatusUI(_dataGuardController.CurrentStatus, announce: false);
                    ApplyDataGuardFilter(announce: false);
                    UpdateDataGuardMeteredBannerUI();
                    UpdateDataGuardBlockedSectionVisibility();
                    SetDataGuardSubView(_isDataGuardWifiView);
                    _ = EnsureWifiSessionStoreHydratedAsync();
                    break;

                case "Record":
                    SyncRecorderToggleVisuals();
                    RefreshHotkeyLabelsAndTooltips();
                    if (_recorderController != null)
                    {
                        SetRecorderCaptureMode(_recorderController.State.CaptureMode);
                        string lastPath = _recorderController.State.LastOutputPath;
                        if (!string.IsNullOrWhiteSpace(lastPath))
                        {
                            _ = Task.Run(() =>
                            {
                                bool exists = false;
                                try
                                {
                                    exists = !_hardwareMonitorsDisposed && File.Exists(lastPath);
                                }
                                catch { }

                                if (!exists || _hardwareMonitorsDisposed) return;

                                DispatcherQueue?.TryEnqueue(() =>
                                {
                                    if (_hardwareMonitorsDisposed || _isRecordingActive) return;
                                    if (!string.Equals(_recorderController?.State.LastOutputPath, lastPath, StringComparison.Ordinal))
                                    {
                                        return;
                                    }

                                    if (RecordLastFileNameText != null) RecordLastFileNameText.Text = Path.GetFileName(lastPath);
                                    if (RecordLastFileCard != null) RecordLastFileCard.Visibility = Visibility.Visible;
                                });
                            });
                        }
                    }
                    break;

                case "Voice":
                    bool prevLoadingVoice = _isLoadingSettings;
                    _isLoadingSettings = true;
                    try
                    {
                        if (VoiceTriggerModeCombo != null) VoiceTriggerModeCombo.SelectedIndex = (int)_voiceTriggerMode;
                    }
                    finally
                    {
                        _isLoadingSettings = prevLoadingVoice;
                    }
                    SyncVoiceNoiseCancelUi();
                    RefreshHotkeyLabelsAndTooltips();
                    RefreshVoicePersonalizeUI();
                    if (_tinyAsrService != null) UpdateVoiceUi(_tinyAsrService.GetSnapshot());
                    if (!string.IsNullOrWhiteSpace(_lastVoiceTranscript))
                    {
                        SetVoiceTranscript(_lastVoiceTranscript);
                    }
                    break;

                case "Settings":
                    bool prevLoadingSettings = _isLoadingSettings;
                    _isLoadingSettings = true;
                    try
                    {
                        if (ExpandOnClickToggle != null) ExpandOnClickToggle.IsOn = _expandOnClick;
                        if (SwitchTabsOnHoverToggle != null) SwitchTabsOnHoverToggle.IsOn = _switchTabsOnHover;
                        if (AlwaysShowInAltTabToggle != null) AlwaysShowInAltTabToggle.IsOn = _alwaysShowInAltTab;
                        if (AutoNotificationToggle != null) AutoNotificationToggle.IsOn = _autoNotificationExpand;
                        if (MuteStatusAnnouncementsToggle != null) MuteStatusAnnouncementsToggle.IsOn = _muteStatusAnnouncements;
                        if (LockPositionToggle != null) LockPositionToggle.IsOn = _isPositionLocked;
                        if (RamAlertToggle != null) RamAlertToggle.IsOn = _ramAlertEnabled;
                        if (SystemHudsToggle != null) SystemHudsToggle.IsOn = _showSystemHuds;
                        if (IdleMetricsToggle != null) IdleMetricsToggle.IsOn = _showIdleMetrics;
                        if (FocusUiModeToggle != null) FocusUiModeToggle.IsOn = _focusUiMode;
                        if (WatchDownloadsToggle != null) WatchDownloadsToggle.IsOn = _watchDownloadsFolder;
                        if (AutoUpdateToggle != null) AutoUpdateToggle.IsOn = _autoUpdateEnabled;
                    }
                    finally
                    {
                        _isLoadingSettings = prevLoadingSettings;
                    }
                    UpdatePositionLockUI();
                    UpdateRamThresholdButtonsUI();
                    ApplyShellStyleButtonsUI();
                    EnsureHotkeySettingsRowsBuilt();
                    RefreshHotkeySettingsUi();
                    if (_appUpdateService != null) ApplyUpdateStatusToUI(_appUpdateService.CurrentStatus, announce: false);
                    break;
            }
        }

        private static void ResetTabPanelVisualImmediate(FrameworkElement panel)
        {
            if (panel == null) return;
            try
            {
                if (panel.Opacity != 1.0)
                {
                    panel.Opacity = 1.0;
                }
                ElementCompositionPreview.SetIsTranslationEnabled(panel, true);
                Visual visual = ElementCompositionPreview.GetElementVisual(panel);
                if (visual != null)
                {
                    visual.StopAnimation("Opacity");
                    visual.StopAnimation("Translation.X");
                    visual.StopAnimation("Translation.Y");
                    visual.Opacity = 1.0f;
                    visual.Properties.InsertVector3("Translation", Vector3.Zero);
                }
            }
            catch (Exception ex)
            {
                ReportUiCompositionFailure("MainWindow.ResetTabPanelVisualImmediate failed", ex);
            }
        }

        private void FinalizeOutgoingTabPanelTransition()
        {
            if (_hardwareMonitorsDisposed || _isExiting)
            {
                return;
            }

            _tabPanelTransitionVersion++;
            bool hadPendingResize = _pendingExpandedResizeAfterTabFade;
            _pendingExpandedResizeAfterTabFade = false;
            if (_outgoingFadingPanel != null)
            {
                FrameworkElement outgoing = _outgoingFadingPanel;
                _outgoingFadingPanel = null;
                ResetTabPanelVisualImmediate(outgoing);
                outgoing.IsHitTestVisible = true;
                if (outgoing != _activeVisiblePanel)
                {
                    outgoing.Visibility = Visibility.Collapsed;
                }
            }

            if (hadPendingResize && _isExpanded)
            {
                SchedulePostLayoutExpandedHeightSync();
            }
        }

        private void TransitionModulePanels(string previousTab, string incomingTab)
        {
            int transitionVersion = ++_tabPanelTransitionVersion;
            FrameworkElement incomingPanel = GetRealizedTabPanel(incomingTab);
            EnsureTabPanelSizeTracking(incomingPanel);
            FrameworkElement outgoingPanel = _activeVisiblePanel;

            // Cancel any previously fading panel from a rapid earlier switch immediately
            if (_outgoingFadingPanel != null && _outgoingFadingPanel != incomingPanel && _outgoingFadingPanel != outgoingPanel)
            {
                ResetTabPanelVisualImmediate(_outgoingFadingPanel);
                _outgoingFadingPanel.IsHitTestVisible = true;
                _outgoingFadingPanel.Visibility = Visibility.Collapsed;
                _outgoingFadingPanel = null;
            }

            bool isExpandedVisible = _isExpanded && ExpandedContent?.Visibility == Visibility.Visible;
            TabCrossfadeSpec crossfade = IslandLayoutMath.ResolveTabCrossfade(
                previousTab,
                incomingTab,
                isExpandedVisible,
                IsSystemAnimationsEnabled());

            bool canAnimateCrossfade = crossfade.Animate
                && outgoingPanel != null
                && incomingPanel != null
                && outgoingPanel != incomingPanel
                && outgoingPanel.Visibility == Visibility.Visible;

            FrameworkElement[] realizedPanels =
            {
                MediaPanel, SystemPanel, DataGuardPanel, RecordPanel, VoicePanel,
                CalendarPanel, TasksPanel, ClipboardPanel, ShelfPanel, PomodoroPanel, SettingsPanel
            };

            foreach (var panel in realizedPanels)
            {
                if (panel == null) continue;
                if (panel == incomingPanel) continue;
                if (canAnimateCrossfade && panel == outgoingPanel) continue;

                ResetTabPanelVisualImmediate(panel);
                panel.IsHitTestVisible = true;
                panel.Visibility = Visibility.Collapsed;
            }

            if (incomingPanel != null)
            {
                incomingPanel.IsHitTestVisible = true;
                incomingPanel.Visibility = Visibility.Visible;
            }

            if (incomingTab == "System" && SystemPanel != null)
            {
                SyncDesktopUtilityUi();
            }

            _activeVisiblePanel = incomingPanel;

            if (!canAnimateCrossfade)
            {
                _outgoingFadingPanel = null;
                ResetTabPanelVisualImmediate(incomingPanel);
                if (outgoingPanel != null && outgoingPanel != incomingPanel)
                {
                    ResetTabPanelVisualImmediate(outgoingPanel);
                    outgoingPanel.IsHitTestVisible = true;
                    outgoingPanel.Visibility = Visibility.Collapsed;
                }
                return;
            }

            _outgoingFadingPanel = outgoingPanel;
            outgoingPanel.IsHitTestVisible = false;

            try
            {
                ElementCompositionPreview.SetIsTranslationEnabled(incomingPanel, true);
                ElementCompositionPreview.SetIsTranslationEnabled(outgoingPanel, true);

                Visual incomingVisual = ElementCompositionPreview.GetElementVisual(incomingPanel);
                Visual outgoingVisual = ElementCompositionPreview.GetElementVisual(outgoingPanel);
                Compositor compositor = incomingVisual?.Compositor ?? outgoingVisual?.Compositor;

                if (incomingVisual == null || outgoingVisual == null || compositor == null)
                {
                    FinalizeOutgoingTabPanelTransition();
                    ResetTabPanelVisualImmediate(incomingPanel);
                    return;
                }

                TimeSpan duration = TimeSpan.FromMilliseconds(crossfade.DurationMs);
                CubicBezierEasingFunction easeOut = compositor.CreateCubicBezierEasingFunction(
                    new Vector2(0.22f, 1.0f),
                    new Vector2(0.36f, 1.0f));

                incomingVisual.StopAnimation("Opacity");
                incomingVisual.StopAnimation("Translation.X");
                incomingVisual.StopAnimation("Translation.Y");
                incomingVisual.Opacity = 0.0f;
                incomingVisual.Properties.InsertVector3("Translation", new Vector3(crossfade.IncomingStartOffsetXDip, 0.0f, 0.0f));

                ScalarKeyFrameAnimation inOpacity = compositor.CreateScalarKeyFrameAnimation();
                inOpacity.InsertKeyFrame(0.0f, 0.0f);
                inOpacity.InsertKeyFrame(1.0f, 1.0f, easeOut);
                inOpacity.Duration = duration;

                ScalarKeyFrameAnimation inSlide = compositor.CreateScalarKeyFrameAnimation();
                inSlide.InsertKeyFrame(0.0f, crossfade.IncomingStartOffsetXDip);
                inSlide.InsertKeyFrame(1.0f, 0.0f, easeOut);
                inSlide.Duration = duration;

                outgoingVisual.StopAnimation("Opacity");
                outgoingVisual.StopAnimation("Translation.X");
                outgoingVisual.StopAnimation("Translation.Y");
                if (outgoingVisual.Properties.TryGetVector3("Translation", out _) == CompositionGetValueStatus.NotFound)
                {
                    outgoingVisual.Properties.InsertVector3("Translation", Vector3.Zero);
                }

                ScalarKeyFrameAnimation outOpacity = compositor.CreateScalarKeyFrameAnimation();
                outOpacity.InsertKeyFrame(1.0f, 0.0f, easeOut);
                outOpacity.Duration = duration;

                ScalarKeyFrameAnimation outSlide = compositor.CreateScalarKeyFrameAnimation();
                outSlide.InsertKeyFrame(1.0f, crossfade.OutgoingEndOffsetXDip, easeOut);
                outSlide.Duration = duration;

                CompositionScopedBatch batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
                incomingVisual.StartAnimation("Opacity", inOpacity);
                incomingVisual.StartAnimation("Translation.X", inSlide);
                outgoingVisual.StartAnimation("Opacity", outOpacity);
                outgoingVisual.StartAnimation("Translation.X", outSlide);

                FrameworkElement capturedIncoming = incomingPanel;
                FrameworkElement capturedOutgoing = outgoingPanel;
                int capturedVersion = transitionVersion;
                batch.Completed += (_, _) =>
                {
                    try { batch.Dispose(); }
                    catch (Exception ex) { ReportUiCompositionFailure("MainWindow.TransitionModulePanels batch.Dispose failed", ex); }

                    if (_hardwareMonitorsDisposed || _isExiting)
                    {
                        return;
                    }

                    if (capturedIncoming == _activeVisiblePanel)
                    {
                        ResetTabPanelVisualImmediate(capturedIncoming);
                    }

                    if (capturedOutgoing != _activeVisiblePanel)
                    {
                        ResetTabPanelVisualImmediate(capturedOutgoing);
                        capturedOutgoing.IsHitTestVisible = true;
                        capturedOutgoing.Visibility = Visibility.Collapsed;
                    }

                    if (_tabPanelTransitionVersion == capturedVersion && _outgoingFadingPanel == capturedOutgoing)
                    {
                        _outgoingFadingPanel = null;
                        _pendingExpandedResizeAfterTabFade = false;
                        if (_isExpanded)
                        {
                            SchedulePostLayoutExpandedHeightSync();
                        }
                    }
                };
                batch.End();
            }
            catch (Exception ex)
            {
                ReportUiCompositionFailure("MainWindow.TransitionModulePanels failed", ex);
                FinalizeOutgoingTabPanelTransition();
                ResetTabPanelVisualImmediate(incomingPanel);
            }
        }

        private FrameworkElement ResolveNavIndicatorTarget(string activeTab, bool foldOverflowTabs, out int visibleIndex)
        {
            visibleIndex = -1;
            if (string.Equals(activeTab, "Settings", StringComparison.Ordinal))
            {
                return null;
            }

            if (foldOverflowTabs && MoreTabsStateHelper.IsOverflowTabTag(activeTab))
            {
                visibleIndex = IslandLayoutMath.TopNavPrimaryTabCount;
                return MoreTabsButton != null && MoreTabsButton.Visibility == Visibility.Visible ? MoreTabsButton : null;
            }

            RadioButton[] tabs = { SpotifyTab, SystemTab, DataGuardTab, RecordTab, VoiceTab, CalendarTab, TasksTab, ClipboardTab, ShelfTab, PomodoroTab };
            int idx = 0;
            foreach (var tab in tabs)
            {
                if (tab == null || tab.Visibility != Visibility.Visible) continue;
                if (string.Equals(tab.Tag as string, activeTab, StringComparison.Ordinal))
                {
                    visibleIndex = idx;
                    return tab;
                }
                idx++;
            }

            return null;
        }

        private void OnNavStackSizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (_isExpanded && ExpandedContent?.Visibility == Visibility.Visible)
            {
                ScheduleNavIndicatorResync();
            }
        }

        private void OnNavTabSizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (!_isExpanded || ExpandedContent?.Visibility != Visibility.Visible || _hardwareMonitorsDisposed || _isExiting)
            {
                return;
            }

            FrameworkElement activeTarget = ResolveNavIndicatorTarget(_activeTab, _effectiveFoldOverflowTabs, out _);
            if (ReferenceEquals(sender, activeTarget) &&
                e.NewSize.Width > 0 &&
                Math.Abs(Math.Round(e.NewSize.Width) - _lastNavIndicatorWidth) > 0.5)
            {
                ScheduleNavIndicatorResync();
            }
        }

        private void UnhookNavIndicatorLayoutUpdated()
        {
            if (_navIndicatorLayoutHooked && NavStack != null)
            {
                NavStack.LayoutUpdated -= OnNavStackLayoutUpdated;
            }
            _navIndicatorLayoutHooked = false;
        }

        private void OnNavStackLayoutUpdated(object sender, object e)
        {
            UnhookNavIndicatorLayoutUpdated();
            if (!_navIndicatorResyncQueued)
            {
                return;
            }
            _navIndicatorResyncQueued = false;
            _navIndicatorFallbackQueued = false;
            if (_isExpanded &&
                ExpandedContent?.Visibility == Visibility.Visible &&
                !_hardwareMonitorsDisposed &&
                !_isExiting)
            {
                bool animate = _navIndicatorPendingAnimate;
                _navIndicatorPendingAnimate = false;
                UpdateNavSelectionIndicator(_activeTab, _effectiveFoldOverflowTabs, animate: animate, allowDeferredResync: false);
            }
        }

        private void ScheduleNavIndicatorResync()
        {
            if (_navIndicatorResyncQueued || _hardwareMonitorsDisposed || _isExiting)
            {
                return;
            }

            _navIndicatorResyncQueued = true;

            if (!_navIndicatorLayoutHooked && NavStack != null)
            {
                NavStack.LayoutUpdated += OnNavStackLayoutUpdated;
                _navIndicatorLayoutHooked = true;
            }

            if (!_navIndicatorFallbackQueued && DispatcherQueue != null)
            {
                _navIndicatorFallbackQueued = true;
                DispatcherQueue.TryEnqueue(
                    Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                    () =>
                    {
                        _navIndicatorFallbackQueued = false;
                        UnhookNavIndicatorLayoutUpdated();
                        if (!_navIndicatorResyncQueued)
                        {
                            return;
                        }
                        _navIndicatorResyncQueued = false;
                        if (_isExpanded &&
                            ExpandedContent?.Visibility == Visibility.Visible &&
                            !_hardwareMonitorsDisposed &&
                            !_isExiting)
                        {
                            bool animate = _navIndicatorPendingAnimate;
                            _navIndicatorPendingAnimate = false;
                            UpdateNavSelectionIndicator(_activeTab, _effectiveFoldOverflowTabs, animate: animate, allowDeferredResync: false);
                        }
                    });
            }
        }

        private void UpdateNavSelectionIndicator(string activeTab, bool foldOverflowTabs, bool animate, bool allowDeferredResync = true)
        {
            if (NavSelectionIndicator == null || NavHost == null) return;

            FrameworkElement target = ResolveNavIndicatorTarget(activeTab, foldOverflowTabs, out int visibleIndex);
            bool effectiveAnimate = animate && _hasPositionedNavIndicator && IsSystemAnimationsEnabled();

            try
            {
                ElementCompositionPreview.SetIsTranslationEnabled(NavSelectionIndicator, true);
                Visual visual = ElementCompositionPreview.GetElementVisual(NavSelectionIndicator);
                Compositor compositor = visual?.Compositor;

                if (target == null)
                {
                    ++_navIndicatorAnimVersion;
                    if (visual == null || compositor == null || !effectiveAnimate)
                    {
                        if (visual != null)
                        {
                            visual.StopAnimation("Translation.X");
                            visual.StopAnimation("Scale");
                            visual.StopAnimation("Scale.X");
                            visual.StopAnimation("Opacity");
                            visual.Scale = Vector3.One;
                            visual.Opacity = 0.0f;
                        }
                        NavSelectionIndicator.Opacity = 0.0;
                    }
                    else
                    {
                        NavSelectionIndicator.Opacity = 1.0;
                        visual.StopAnimation("Scale");
                        visual.StopAnimation("Scale.X");
                        visual.StopAnimation("Opacity");
                        visual.Scale = Vector3.One;
                        ScalarKeyFrameAnimation fadeOut = compositor.CreateScalarKeyFrameAnimation();
                        fadeOut.InsertKeyFrame(1.0f, 0.0f);
                        fadeOut.Duration = TimeSpan.FromMilliseconds(IslandLayoutMath.TabCrossfadeDurationMs);
                        visual.StartAnimation("Opacity", fadeOut);
                    }
                    return;
                }

                var tabColor = GetModuleAccentColor(activeTab);
                byte sr = (byte)(24 + (tabColor.R * 22 / 100));
                byte sg = (byte)(26 + (tabColor.G * 22 / 100));
                byte sb = (byte)(31 + (tabColor.B * 22 / 100));
                NavSelectionIndicator.Background = Create3DGradientBrush(Windows.UI.Color.FromArgb(255, sr, sg, sb));
                NavSelectionIndicator.BorderBrush = GetCachedBrush(0, 0, 0, 0);
                NavSelectionIndicator.BorderThickness = new Thickness(0);
                NavSelectionIndicator.Opacity = 1.0;

                // Always defer placement & sizing until post-layout so NavSelectionIndicator never reads
                // stale pre-expansion tab offsets or widths that stretch across neighboring tabs.
                if (allowDeferredResync)
                {
                    _navIndicatorPendingAnimate |= effectiveAnimate;
                    ScheduleNavIndicatorResync();
                    return;
                }

                double targetX;
                double targetWidth;

                if (target.IsLoaded && NavHost.IsLoaded &&
                    target.Visibility == Visibility.Visible && NavHost.Visibility == Visibility.Visible)
                {
                    try
                    {
                        // Never force synchronous layout or Measure here; ScheduleNavIndicatorResync() aligns post-layout geometry.
                        if (target.ActualWidth > 0)
                        {
                            var pt = target.TransformToVisual(NavHost).TransformPoint(new Windows.Foundation.Point(0, 0));
                            targetX = Math.Round(pt.X);
                            targetWidth = Math.Round(target.ActualWidth);
                        }
                        else
                        {
                            targetX = IslandLayoutMath.ComputeFallbackNavIndicatorOffsetX(visibleIndex);
                            targetWidth = IslandLayoutMath.TopNavTabButtonWidthDip;
                        }
                    }
                    catch (ArgumentException)
                    {
                        // Element is not yet connected to NavHost's visual tree; defer until layout settles.
                        targetX = IslandLayoutMath.ComputeFallbackNavIndicatorOffsetX(visibleIndex);
                        targetWidth = IslandLayoutMath.TopNavTabButtonWidthDip;
                    }
                }
                else
                {
                    targetX = IslandLayoutMath.ComputeFallbackNavIndicatorOffsetX(visibleIndex);
                    targetWidth = IslandLayoutMath.TopNavTabButtonWidthDip;
                }

                double prevWidth = _lastNavIndicatorWidth > 0 ? _lastNavIndicatorWidth : IslandLayoutMath.TopNavTabButtonWidthDip;
                double newWidth = Math.Max(IslandLayoutMath.TopNavTabButtonWidthDip, targetWidth);
                NavSelectionIndicator.Width = newWidth;
                _lastNavIndicatorWidth = newWidth;

                if (visual == null || compositor == null || !effectiveAnimate)
                {
                    ++_navIndicatorAnimVersion;
                    if (visual != null)
                    {
                        visual.StopAnimation("Translation.X");
                        visual.StopAnimation("Scale");
                        visual.StopAnimation("Scale.X");
                        visual.StopAnimation("Opacity");
                        visual.Scale = Vector3.One;
                        visual.Properties.InsertVector3("Translation", new Vector3((float)targetX, 0.0f, 0.0f));
                        visual.Opacity = 1.0f;
                    }
                    _hasPositionedNavIndicator = true;
                }
                else
                {
                    int animVersion = ++_navIndicatorAnimVersion;
                    visual.StopAnimation("Translation.X");
                    visual.StopAnimation("Scale");
                    visual.StopAnimation("Scale.X");
                    visual.StopAnimation("Opacity");
                    visual.CenterPoint = new Vector3(0.0f, 15.0f, 0.0f);
                    if (visual.Properties.TryGetVector3("Translation", out _) == CompositionGetValueStatus.NotFound)
                    {
                        visual.Properties.InsertVector3("Translation", new Vector3((float)targetX, 0.0f, 0.0f));
                    }

                    float startScaleX = (float)Math.Clamp(prevWidth / Math.Max(1.0, newWidth), 0.45, 1.5);
                    CubicBezierEasingFunction easeOut = compositor.CreateCubicBezierEasingFunction(
                        new Vector2(0.22f, 1.0f),
                        new Vector2(0.36f, 1.0f));
                    TimeSpan duration = TimeSpan.FromMilliseconds(175);

                    ScalarKeyFrameAnimation slideAnim = compositor.CreateScalarKeyFrameAnimation();
                    slideAnim.InsertKeyFrame(1.0f, (float)targetX, easeOut);
                    slideAnim.Duration = duration;

                    Vector3KeyFrameAnimation scaleAnim = compositor.CreateVector3KeyFrameAnimation();
                    scaleAnim.InsertKeyFrame(0.0f, new Vector3(startScaleX, 1.0f, 1.0f));
                    scaleAnim.InsertKeyFrame(1.0f, Vector3.One, easeOut);
                    scaleAnim.Duration = duration;

                    ScalarKeyFrameAnimation fadeIn = compositor.CreateScalarKeyFrameAnimation();
                    fadeIn.InsertKeyFrame(1.0f, 1.0f, easeOut);
                    fadeIn.Duration = TimeSpan.FromMilliseconds(IslandLayoutMath.TabCrossfadeDurationMs);

                    float finalX = (float)targetX;
                    CompositionScopedBatch batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
                    visual.StartAnimation("Translation.X", slideAnim);
                    visual.StartAnimation("Scale", scaleAnim);
                    visual.StartAnimation("Opacity", fadeIn);
                    batch.Completed += (_, _) =>
                    {
                        try { batch.Dispose(); } catch { }
                        if (_hardwareMonitorsDisposed || _isExiting || _navIndicatorAnimVersion != animVersion) return;
                        try
                        {
                            visual.StopAnimation("Translation.X");
                            visual.StopAnimation("Scale");
                            visual.StopAnimation("Opacity");
                            visual.Scale = Vector3.One;
                            visual.Properties.InsertVector3("Translation", new Vector3(finalX, 0.0f, 0.0f));
                            visual.Opacity = 1.0f;
                        }
                        catch { }
                    };
                    batch.End();
                }
            }
            catch (Exception ex)
            {
                ReportUiCompositionFailure("MainWindow.UpdateNavSelectionIndicator failed", ex);
                try
                {
                    Visual fallbackVisual = ElementCompositionPreview.GetElementVisual(NavSelectionIndicator);
                    if (fallbackVisual != null)
                    {
                        fallbackVisual.StopAnimation("Translation.X");
                        fallbackVisual.StopAnimation("Scale");
                        fallbackVisual.StopAnimation("Scale.X");
                        fallbackVisual.StopAnimation("Opacity");
                        fallbackVisual.Scale = Vector3.One;
                        fallbackVisual.Opacity = target == null ? 0.0f : 1.0f;
                    }
                }
                catch { }
            }
        }

        private void AnimateNavTabLabelReveal(TextBlock label, bool isSelected, bool shouldAnimate)
        {
            if (label == null) return;
            try
            {
                ElementCompositionPreview.SetIsTranslationEnabled(label, true);
                Visual visual = ElementCompositionPreview.GetElementVisual(label);
                Compositor compositor = visual?.Compositor;
                if (visual == null || compositor == null || !isSelected || !shouldAnimate)
                {
                    if (visual != null)
                    {
                        visual.StopAnimation("Opacity");
                        visual.StopAnimation("Translation.X");
                        visual.Opacity = 1.0f;
                        visual.Properties.InsertVector3("Translation", Vector3.Zero);
                    }
                    return;
                }

                visual.StopAnimation("Opacity");
                visual.StopAnimation("Translation.X");
                visual.Opacity = 0.0f;
                visual.Properties.InsertVector3("Translation", new Vector3(-6.0f, 0.0f, 0.0f));

                CubicBezierEasingFunction easeOut = compositor.CreateCubicBezierEasingFunction(
                    new Vector2(0.22f, 1.0f),
                    new Vector2(0.36f, 1.0f));
                TimeSpan duration = TimeSpan.FromMilliseconds(180);

                ScalarKeyFrameAnimation opacityAnim = compositor.CreateScalarKeyFrameAnimation();
                opacityAnim.InsertKeyFrame(0.0f, 0.0f);
                opacityAnim.InsertKeyFrame(1.0f, 1.0f, easeOut);
                opacityAnim.Duration = duration;

                ScalarKeyFrameAnimation slideAnim = compositor.CreateScalarKeyFrameAnimation();
                slideAnim.InsertKeyFrame(0.0f, -6.0f);
                slideAnim.InsertKeyFrame(1.0f, 0.0f, easeOut);
                slideAnim.Duration = duration;

                visual.StartAnimation("Opacity", opacityAnim);
                visual.StartAnimation("Translation.X", slideAnim);
            }
            catch { }
        }

        private void SelectTabUI(string tag)
        {
            if (_capturingHotkeyAction != null && !string.Equals(tag, "Settings", StringComparison.Ordinal))
            {
                EndHotkeyCapture(demoteFocus: true);
            }

            _formValidationPresenter?.ClearAll();

            EnsureTabPanelRealized(tag);

            string previousTab = _lastSelectedTabTag;
            bool tabChanged = !string.IsNullOrEmpty(previousTab) && !string.Equals(previousTab, tag, StringComparison.Ordinal);
            ExpandedTabLayoutSpec expandedLayout = IslandLayoutMath.ResolveExpandedTabLayout(
                tag,
                _focusUiMode,
                isPositionUnlocked: !_isPositionLocked);

            ApplyEffectiveTopNavOverflowVisibility(expandedLayout.FoldOverflowTabs, tag);
            UpdateTopCommandBarVisibility(tag, resetManualWhenMedia: tabChanged);
            TransitionModulePanels(previousTab, tag);

            RadioButton[] tabs = { SpotifyTab, SystemTab, DataGuardTab, RecordTab, VoiceTab, CalendarTab, TasksTab, ClipboardTab, ShelfTab, PomodoroTab };
            var transparentBrush = GetCachedBrush(0, 0, 0, 0);
            bool animateLabel = _isExpanded && _startupConfigurationComplete && tabChanged && IsSystemAnimationsEnabled();

            foreach (var tab in tabs)
            {
                if (tab == null) continue;
                string tabTag = tab.Tag as string ?? "";
                bool isSelected = tabTag == tag;
                var tabColor = GetModuleAccentColor(tabTag);

                tab.IsChecked = isSelected;
                tab.CornerRadius = new CornerRadius(6);
                tab.Height = 30;
                tab.MinWidth = 30;
                tab.Padding = isSelected ? new Thickness(8, 0, 8, 0) : new Thickness(0);
                tab.BorderThickness = new Thickness(0);
                tab.BorderBrush = transparentBrush;
                // Keep every tab resting background transparent so no opaque boxes stack over/under NavSelectionIndicator.
                tab.Background = transparentBrush;

                if (tab.Content is StackPanel sp && sp.Children.Count >= 2)
                {
                    if (sp.Children[0] is FontIcon icon)
                    {
                        icon.Foreground = GetCachedBrush(tabColor.A, tabColor.R, tabColor.G, tabColor.B);
                        if (isSelected &&
                            _startupConfigurationComplete &&
                            tabChanged &&
                            icon.IsLoaded)
                        {
                            KineticIconAnimator.PlayScaleSpringPop(icon);
                        }
                    }
                    if (sp.Children[1] is TextBlock tb)
                    {
                        tb.Visibility = isSelected ? Visibility.Visible : Visibility.Collapsed;
                        AnimateNavTabLabelReveal(tb, isSelected, animateLabel && tb.IsLoaded);
                    }
                }
            }

            _lastSelectedTabTag = tag;
            UpdateMoreTabsButtonVisualState(tag, expandedLayout.FoldOverflowTabs);

            bool shouldAnimateIndicator = _isExpanded
                && ExpandedContent?.Visibility == Visibility.Visible
                && tabChanged;
            UpdateNavSelectionIndicator(tag, expandedLayout.FoldOverflowTabs, animate: shouldAnimateIndicator);

            if (tag == "Media")
            {
                if (_isExpanded && _mediaHistoryUiDirty)
                {
                    RefreshMediaHistoryUI(recalculateSize: false);
                }
                if (_isExpanded && _currentSession != null)
                {
                    UpdateTimeline(_currentSession);
                }
            }
            else if (tag == "Calendar")
            {
                RefreshCalendarUI();
            }
            else if (tag == "Tasks")
            {
                if (_isExpanded)
                {
                    foreach (var task in _tasksList)
                    {
                        task.RefreshRelativeTime();
                    }
                }
            }
            else if (tag == "System" && _isExpanded)
            {
                _systemMetricsRefreshGate.AdvanceGeneration();
                _metricsCollector.ResetSamples();
                RefreshSystemMetricsUI();
                SyncHardwareSlidersFromSystem();
                RefreshAudioDeviceAndMicUI();
                UpdateBluetoothStatusUI(_cachedBluetoothDevices);
            }
            else if ((tag == "Voice" || tag == "Record") && _isExpanded)
            {
                _ = RefreshMicDevicePickersAsync();
                if (tag == "Voice")
                {
                    EnsureAutocorrectInitialized();
                    SyncAutocorrectUi();
                }
            }
            else if (tag == "Clipboard" && _isExpanded)
            {
                EnsureClipboardThumbnailsLoaded();
            }
            else if (tag == "DataGuard" && _isExpanded)
            {
                _ = RefreshDataGuardAppsAsync();
                SampleAndRenderWifiSession(refreshApps: _isDataGuardWifiView);
                if (_dataGuardController?.CurrentStatus.IsEnabled == true)
                {
                    _ = RefreshDataGuardBlockedEventsAsync();
                }
            }
            else if (tag == "Shelf")
            {
                EnsureShelfHydrated();
                if (_isExpanded)
                {
                    EnsureShelfThumbnailsLoaded();
                }
            }

            SyncAudioWaveformState();
            SyncActiveTimers();
        }

        private void SwitchTabsOnHoverToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_isUiInitialized || _isLoadingSettings) return;
            _switchTabsOnHover = SwitchTabsOnHoverToggle.IsOn;
            SaveSettings();
        }

        private void ExpandOnClickToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_isUiInitialized || _isLoadingSettings) return;
            _expandOnClick = ExpandOnClickToggle.IsOn;
            if (_expandOnClick)
            {
                CancelPendingHoverExpand(recalculateSize: !_isExpanded);
            }
            else
            {
                ExitIdlePeek();
            }
            SaveSettings();
        }

        private void AlwaysShowInAltTabToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_isUiInitialized || _isLoadingSettings) return;
            _alwaysShowInAltTab = AlwaysShowInAltTabToggle.IsOn;
            UpdateWindowSwitcherVisibility(_isExpanded);
            SaveSettings();
        }

        private void AutoNotificationToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_isUiInitialized || _isLoadingSettings) return;
            _autoNotificationExpand = AutoNotificationToggle.IsOn;
            SaveSettings();
        }

        private void MuteStatusAnnouncementsToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_isUiInitialized || _isLoadingSettings) return;
            _muteStatusAnnouncements = MuteStatusAnnouncementsToggle.IsOn;
            if (_accessibilityAnnouncer != null)
            {
                _accessibilityAnnouncer.MuteNonCriticalAnnouncements = _muteStatusAnnouncements;
            }
            SaveSettings();
        }

        private void InternalAlertsToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_isUiInitialized || _isLoadingSettings) return;
            _internalAlertsEnabled = InternalAlertsToggle.IsOn;
            SyncBackgroundTrayMonitoring();
            SaveSettings();
        }

        private void LockPositionToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_isUiInitialized || _isLoadingSettings) return;
            _isPositionLocked = LockPositionToggle.IsOn;
            UpdatePositionLockUI();
            SaveSettings();
        }

        private void QuickLockPosition_Click(object sender, RoutedEventArgs e)
        {
            _isPositionLocked = true;
            _isLoadingSettings = true;
            if (LockPositionToggle != null) LockPositionToggle.IsOn = true;
            _isLoadingSettings = false;
            UpdatePositionLockUI();
            SaveSettings();
        }

        private void ResetPosition_Click(object sender, RoutedEventArgs e)
        {
            _customOffsetX = 0;
            _customOffsetY = 8;
            PlaceCanvasWindow();
            SaveSettings();
        }

        private void RamAlertToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_isUiInitialized || _isLoadingSettings) return;
            _ramAlertEnabled = RamAlertToggle.IsOn;
            UpdateRamSnoozeUi();
            SaveSettings();
            UpdateCollapsedState();
            SyncActiveTimers();
        }

        private void RamThreshold_Click(object sender, RoutedEventArgs e)
        {
            if (sender is RadioButton b && b.Tag is string s && int.TryParse(s, out int val))
            {
                _ramAlertThreshold = Math.Clamp(val, 50, 95);
                UpdateRamThresholdButtonsUI();
                _isRamHigh = _latestRamPercent >= _ramAlertThreshold;
                _isRamCritical = _latestRamPercent >= RamAlertHysteresisPolicy.CriticalThresholdPercent;
                UpdateRamSnoozeUi();
                SaveSettings();
                UpdateCollapsedState();
            }
        }

        private void UpdateRamThresholdButtonsUI()
        {
            RadioButton[] btns = { RamThresh75Btn, RamThresh80Btn, RamThresh85Btn, RamThresh90Btn };
            foreach (var btn in btns)
            {
                if (btn == null) continue;
                bool active = btn.Tag is string s && int.TryParse(s, out int v) && v == _ramAlertThreshold;
                btn.IsChecked = active;
            }
        }

        private void SystemHudsToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_isUiInitialized || _isLoadingSettings) return;
            _showSystemHuds = SystemHudsToggle.IsOn;
            SaveSettings();
            SyncActiveTimers();
        }

        private void IdleMetricsToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_isUiInitialized || _isLoadingSettings) return;
            _showIdleMetrics = IdleMetricsToggle.IsOn;
            if (!_showIdleMetrics)
            {
                ExitIdlePeek();
            }
            SaveSettings();
            SyncActiveTimers();
        }

        private void WatchDownloadsToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_isUiInitialized || _isLoadingSettings || WatchDownloadsToggle == null) return;
            _watchDownloadsFolder = WatchDownloadsToggle.IsOn;
            if (_downloadsWatcherService != null)
            {
                _downloadsWatcherService.SetEnabled(_watchDownloadsFolder);
            }
            if (!_watchDownloadsFolder)
            {
                _unifiedDownloadFeed?.ClearBrowserDownloads();
            }
            SaveSettings();
        }

        private void AutoUpdateToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_isUiInitialized || _isLoadingSettings) return;
            _autoUpdateEnabled = AutoUpdateToggle.IsOn;
            if (_appUpdateService != null)
            {
                _appUpdateService.AutoUpdateEnabled = _autoUpdateEnabled;
            }
            SaveSettings();
        }

        private void GlobalHotkeysToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_isUiInitialized || _isLoadingSettings || GlobalHotkeysToggle == null) return;
            EndHotkeyCapture(demoteFocus: true);
            _hotkeyStatusBannerMessage = null;
            _hotkeyManager.SetMasterEnabled(GlobalHotkeysToggle.IsOn);
            SaveSettings();
            RefreshHotkeySettingsUi();
            RefreshHotkeyLabelsAndTooltips();
        }

        private void ResetHotkeys_Click(object sender, RoutedEventArgs e)
        {
            if (!_isUiInitialized) return;
            EndHotkeyCapture(demoteFocus: true);
            _hotkeyStatusBannerMessage = null;
            _hotkeyManager.ResetToDefaults();
            SaveSettings();
            RefreshHotkeySettingsUi();
            RefreshHotkeyLabelsAndTooltips();
        }

        private void EnsureHotkeySettingsRowsBuilt()
        {
            if (HotkeyRowsPanel == null || _hotkeyRowControls.Count > 0)
            {
                return;
            }

            foreach (var meta in GlobalHotkeyManager.AllActionMetadata)
            {
                var action = meta.Action;

                var rowBorder = new Border
                {
                    Background = GetCachedBrush(0xFF, 0x1A, 0x1C, 0x22),
                    BorderBrush = GetCachedBrush(0, 0, 0, 0),
                    BorderThickness = new Thickness(0),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(10, 7, 10, 7)
                };

                var rowGrid = new Grid { ColumnSpacing = 8 };
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var labelStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
                var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                var nameText = new TextBlock
                {
                    Text = meta.DisplayName,
                    Foreground = GetCachedBrush(255, 244, 244, 246),
                    FontSize = 12,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center
                };
                titleRow.Children.Add(nameText);

                if (meta.Scope == HotkeyScope.RecordingSession)
                {
                    var scopePill = new Border
                    {
                        Background = GetCachedBrush(0x22, 0x38, 0xBD, 0xF8),
                        BorderBrush = GetCachedBrush(0, 0, 0, 0),
                        BorderThickness = new Thickness(0),
                        CornerRadius = new CornerRadius(4),
                        Padding = new Thickness(5, 1, 5, 1),
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    scopePill.Child = new TextBlock
                    {
                        Text = "Recording",
                        Foreground = GetCachedBrush(255, 125, 211, 252),
                        FontSize = 9.5,
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
                    };
                    titleRow.Children.Add(scopePill);
                }

                labelStack.Children.Add(titleRow);

                var conflictBadgeText = new TextBlock
                {
                    Text = string.Empty,
                    Foreground = GetCachedBrush(255, 252, 165, 165),
                    FontSize = 10.5,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
                };
                var conflictBadge = new Border
                {
                    Visibility = Visibility.Collapsed,
                    Background = GetCachedBrush(0x26, 0xEF, 0x44, 0x44),
                    BorderBrush = GetCachedBrush(0, 0, 0, 0),
                    BorderThickness = new Thickness(0),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(6, 1, 6, 1),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Child = conflictBadgeText
                };
                labelStack.Children.Add(conflictBadge);
                Grid.SetColumn(labelStack, 0);
                rowGrid.Children.Add(labelStack);

                var captureButton = new Button
                {
                    Content = _hotkeyManager.GetConfiguredShortcutDisplay(action),
                    Background = GetCachedBrush(0xFF, 0x22, 0x25, 0x2D),
                    BorderBrush = GetCachedBrush(0, 0, 0, 0),
                    BorderThickness = new Thickness(0),
                    Foreground = GetCachedBrush(255, 244, 244, 246),
                    CornerRadius = new CornerRadius(6),
                    Height = 28,
                    MinWidth = 108,
                    Padding = new Thickness(8, 0, 8, 0),
                    FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Center
                };
                AutomationProperties.SetName(captureButton, $"Remap {meta.DisplayName} shortcut");
                AutomationProperties.SetHelpText(captureButton, "Click and press a modifier plus key combination, or press Escape to cancel");
                captureButton.Click += (_, _) => BeginHotkeyCapture(action, captureButton);
                captureButton.PreviewKeyDown += (s, args) => HotkeyCaptureButton_PreviewKeyDown(action, captureButton, args);
                captureButton.LostFocus += (_, _) =>
                {
                    if (_capturingHotkeyAction != action)
                    {
                        return;
                    }

                    if (_hotkeyCaptureHook.IsActive)
                    {
                        var focused = captureButton.XamlRoot != null
                            ? FocusManager.GetFocusedElement(captureButton.XamlRoot)
                            : null;
                        if (focused == null || ReferenceEquals(focused, captureButton))
                        {
                            // Ignore transient shell focus changes while the low-level capture hook is active.
                            return;
                        }

                        EndHotkeyCapture(demoteFocus: false);
                        return;
                    }

                    EndHotkeyCapture(demoteFocus: true);
                };
                Grid.SetColumn(captureButton, 1);
                rowGrid.Children.Add(captureButton);

                var enabledToggle = new ToggleSwitch
                {
                    OnContent = "",
                    OffContent = "",
                    MinWidth = 0,
                    VerticalAlignment = VerticalAlignment.Center,
                    IsOn = _hotkeyManager.GetBinding(action).Enabled
                };
                AutomationProperties.SetName(enabledToggle, $"Enable {meta.DisplayName} shortcut");
                enabledToggle.Toggled += (_, _) =>
                {
                    if (!_isUiInitialized || _isLoadingSettings) return;
                    if (_capturingHotkeyAction == action)
                    {
                        EndHotkeyCapture(demoteFocus: true);
                    }
                    _hotkeyStatusBannerMessage = null;
                    _hotkeyManager.SetActionEnabled(action, enabledToggle.IsOn);
                    SaveSettings();
                    RefreshHotkeySettingsUi();
                    RefreshHotkeyLabelsAndTooltips();
                };
                Grid.SetColumn(enabledToggle, 2);
                rowGrid.Children.Add(enabledToggle);

                rowBorder.Child = rowGrid;
                HotkeyRowsPanel.Children.Add(rowBorder);

                _hotkeyRowControls[action] = new HotkeyRowControls
                {
                    EnabledToggle = enabledToggle,
                    CaptureButton = captureButton,
                    ConflictBadge = conflictBadge,
                    ConflictBadgeText = conflictBadgeText
                };
            }
        }

        private void BeginHotkeyCapture(HotkeyAction action, Button captureButton)
        {
            if (!_isUiInitialized || captureButton == null) return;

            if (_capturingHotkeyAction == action)
            {
                EndHotkeyCapture(demoteFocus: true);
                return;
            }

            if (_capturingHotkeyAction != null)
            {
                EndHotkeyCapture(demoteFocus: false);
            }

            try
            {
                _capturingHotkeyAction = action;
                _hotkeyStatusBannerMessage = null;
                _hotkeyManager.SuspendForCapture();
                _hotkeyCaptureHook.Start();
                RefreshHotkeySettingsUi();
                PromoteInputFocusForTextInput(captureButton);
            }
            catch
            {
                EndHotkeyCapture(demoteFocus: false);
                throw;
            }
        }

        private void EndHotkeyCapture(bool demoteFocus)
        {
            bool wasCapturing = _capturingHotkeyAction != null;
            try
            {
                _capturingHotkeyAction = null;
                _hotkeyCaptureHook?.Stop();
            }
            finally
            {
                _hotkeyCaptureHook?.Stop();
            }

            if (!wasCapturing)
            {
                return;
            }

            _hotkeyManager.ResumeAfterCapture();
            RefreshHotkeySettingsUi();
            RefreshHotkeyLabelsAndTooltips();

            if (demoteFocus && _focusCoordinator.IsInputFocusPromoted && _hwnd != IntPtr.Zero)
            {
                bool stillForeground = _focusCoordinator.IsIslandForeground(_hwnd);
                _focusCoordinator.DemoteInputFocus(_hwnd, restorePreviousFocus: stillForeground);
                UpdateWindowSwitcherVisibility(_isExpanded);
            }
        }

        private void OnHotkeyCaptureHookEvent(CapturedHotkeyEvent captured)
        {
            var queue = DispatcherQueue;
            if (queue == null)
            {
                return;
            }

            queue.TryEnqueue(() =>
            {
                var activeAction = _capturingHotkeyAction;
                if (activeAction == null)
                {
                    return;
                }

                ProcessCapturedHotkey(activeAction.Value, captured.Modifiers, captured.VirtualKey, captured.IsEscape);
            });
        }

        private void ProcessCapturedHotkey(HotkeyAction action, uint modifiers, uint virtualKey, bool isEscape)
        {
            if (_capturingHotkeyAction != action)
            {
                return;
            }

            if (isEscape)
            {
                _hotkeyStatusBannerMessage = null;
                EndHotkeyCapture(demoteFocus: true);
                return;
            }

            if (GlobalHotkeyManager.IsModifierOnlyVirtualKey(virtualKey))
            {
                return;
            }

            var result = _hotkeyManager.TryUpdateBinding(action, modifiers, virtualKey);
            if (result.Success)
            {
                _hotkeyStatusBannerMessage = null;
                SaveSettings();
                EndHotkeyCapture(demoteFocus: true);
            }
            else
            {
                _hotkeyStatusBannerMessage = result.ValidationError;
                RefreshHotkeySettingsUi();
            }
        }

        private static uint GetCurrentHotkeyModifiers()
        {
            uint modifiers = HotkeyModifiers.None;

            if (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
            {
                modifiers |= HotkeyModifiers.Control;
            }
            if (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
            {
                modifiers |= HotkeyModifiers.Shift;
            }
            if (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
            {
                modifiers |= HotkeyModifiers.Alt;
            }
            if (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.LeftWindows).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down) ||
                InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.RightWindows).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
            {
                modifiers |= HotkeyModifiers.Win;
            }

            return modifiers;
        }

        private void HotkeyCaptureButton_PreviewKeyDown(HotkeyAction action, Button captureButton, KeyRoutedEventArgs e)
        {
            if (_capturingHotkeyAction != action)
            {
                return;
            }

            e.Handled = true;

            if (_hotkeyCaptureHook.IsActive)
            {
                return;
            }

            if (e.Key == VirtualKey.Escape)
            {
                ProcessCapturedHotkey(action, HotkeyModifiers.None, 0x1B, isEscape: true);
                return;
            }

            uint vk = (uint)e.Key;
            if (GlobalHotkeyManager.IsModifierOnlyVirtualKey(vk))
            {
                return;
            }

            uint modifiers = GetCurrentHotkeyModifiers();
            ProcessCapturedHotkey(action, modifiers, vk, isEscape: false);
        }

        private void RefreshHotkeySettingsUi()
        {
            bool prevLoading = _isLoadingSettings;
            _isLoadingSettings = true;
            try
            {
                if (GlobalHotkeysToggle != null)
                {
                    GlobalHotkeysToggle.IsOn = _hotkeyManager.MasterEnabled;
                }

                if (HotkeyRowsPanel != null)
                {
                    EnsureHotkeySettingsRowsBuilt();
                }

                bool masterEnabled = _hotkeyManager.MasterEnabled;
                foreach (var kvp in _hotkeyRowControls)
                {
                    var action = kvp.Key;
                    var controls = kvp.Value;
                    var binding = _hotkeyManager.GetBinding(action);
                    bool isCapturing = _capturingHotkeyAction == action;

                    if (controls.EnabledToggle != null)
                    {
                        controls.EnabledToggle.IsOn = binding.Enabled;
                        controls.EnabledToggle.IsEnabled = masterEnabled;
                    }

                    if (controls.CaptureButton != null)
                    {
                        controls.CaptureButton.IsEnabled = masterEnabled;
                        controls.CaptureButton.Content = isCapturing
                            ? "Press keys..."
                            : binding.FormatDisplayString();
                        controls.CaptureButton.BorderBrush = GetCachedBrush(0, 0, 0, 0);
                        controls.CaptureButton.Opacity = masterEnabled && binding.Enabled ? 1.0 : 0.6;
                    }

                    if (controls.ConflictBadge != null && controls.ConflictBadgeText != null)
                    {
                        if (_hotkeyManager.TryGetConflict(action, out var conflict))
                        {
                            controls.ConflictBadgeText.Text = conflict.BadgeText;
                            controls.ConflictBadge.Visibility = Visibility.Visible;
                            ToolTipService.SetToolTip(controls.ConflictBadge, conflict.Message);
                        }
                        else
                        {
                            controls.ConflictBadgeText.Text = string.Empty;
                            controls.ConflictBadge.Visibility = Visibility.Collapsed;
                            ToolTipService.SetToolTip(controls.ConflictBadge, null);
                        }
                    }
                }

                if (HotkeyStatusBanner != null && HotkeyStatusText != null)
                {
                    string bannerMessage = _hotkeyStatusBannerMessage;
                    if (string.IsNullOrWhiteSpace(bannerMessage) && _hotkeyManager.Conflicts.Count > 0)
                    {
                        bannerMessage = _hotkeyManager.Conflicts.Values.First().Message;
                    }

                    if (!string.IsNullOrWhiteSpace(bannerMessage))
                    {
                        HotkeyStatusText.Text = bannerMessage;
                        HotkeyStatusBanner.Visibility = Visibility.Visible;
                    }
                    else
                    {
                        HotkeyStatusText.Text = string.Empty;
                        HotkeyStatusBanner.Visibility = Visibility.Collapsed;
                    }
                }
            }
            finally
            {
                _isLoadingSettings = prevLoading;
            }
        }

        private void RefreshHotkeyLabelsAndTooltips()
        {
            string dictateShortcut = _hotkeyManager.GetActiveShortcutDisplay(HotkeyAction.VoiceDictate);
            string assistantShortcut = _hotkeyManager.GetActiveShortcutDisplay(HotkeyAction.VoiceAssistant);
            string recordShortcut = _hotkeyManager.GetActiveShortcutDisplay(HotkeyAction.RecordStartStop);
            string pinShortcut = _hotkeyManager.GetActiveShortcutDisplay(HotkeyAction.PinActiveWindow);
            string awakeShortcut = _hotkeyManager.GetActiveShortcutDisplay(HotkeyAction.ToggleKeepAwake);
            string pickColorShortcut = _hotkeyManager.GetActiveShortcutDisplay(HotkeyAction.PickColor);
            string liveTextShortcut = _hotkeyManager.GetActiveShortcutDisplay(HotkeyAction.LiveTextCopy);
            string quickCommandShortcut = _hotkeyManager.GetActiveShortcutDisplay(HotkeyAction.QuickCommand);

            if (VoiceAssistantCommandBox != null)
            {
                VoiceAssistantCommandBox.PlaceholderText = string.IsNullOrWhiteSpace(quickCommandShortcut)
                    ? "Calculate, convert, or run a command..."
                    : $"Calculate, convert, or run a command... ({quickCommandShortcut})";
                ToolTipService.SetToolTip(
                    VoiceAssistantCommandBox,
                    string.IsNullOrWhiteSpace(quickCommandShortcut)
                        ? "Calculate math, convert units or timezones, or run IslandOS commands"
                        : $"Command & calculator bar ({quickCommandShortcut})");
            }

            if (ClipboardLiveTextBtn != null)
            {
                string liveTextTip = string.IsNullOrWhiteSpace(liveTextShortcut)
                    ? "Copy text from screen (Live Text)"
                    : $"Copy text from screen ({liveTextShortcut})";
                ToolTipService.SetToolTip(ClipboardLiveTextBtn, liveTextTip);
            }

            if (ClipboardColorPickerBtn != null)
            {
                string pickTip = string.IsNullOrWhiteSpace(pickColorShortcut)
                    ? "Pick screen color"
                    : $"Pick screen color ({pickColorShortcut})";
                ToolTipService.SetToolTip(ClipboardColorPickerBtn, pickTip);
            }

            if (SysPinWindowBtn != null)
            {
                string pinTip = string.IsNullOrWhiteSpace(pinShortcut)
                    ? "Pin or unpin the previous active window on top"
                    : $"Pin or unpin the previous active window on top ({pinShortcut})";
                ToolTipService.SetToolTip(SysPinWindowBtn, pinTip);
            }

            if (SysKeepAwakeBtn != null)
            {
                string awakeTip = string.IsNullOrWhiteSpace(awakeShortcut)
                    ? "Prevent display and system sleep"
                    : $"Prevent display and system sleep ({awakeShortcut})";
                ToolTipService.SetToolTip(SysKeepAwakeBtn, awakeTip);
            }

            if (VoiceTriggerHotkeyOnlyItem != null)
            {
                VoiceTriggerHotkeyOnlyItem.Content = AccessibleStateFormatter.GetVoiceTriggerHotkeyOnlyLabel(dictateShortcut);
            }

            if (VoiceDictateBtn != null)
            {
                ToolTipService.SetToolTip(VoiceDictateBtn, string.IsNullOrWhiteSpace(dictateShortcut) ? null : dictateShortcut);
            }

            if (VoiceAskAssistantBtn != null)
            {
                ToolTipService.SetToolTip(VoiceAskAssistantBtn, string.IsNullOrWhiteSpace(assistantShortcut) ? null : assistantShortcut);
            }

            if (RecordStartBtn != null)
            {
                ToolTipService.SetToolTip(RecordStartBtn, AccessibleStateFormatter.GetRecordStartTooltip(recordShortcut));
            }

            if (RecPillStopBtn != null)
            {
                ToolTipService.SetToolTip(RecPillStopBtn, AccessibleStateFormatter.GetRecordStopTooltip(recordShortcut));
            }

            SyncRecorderToggleVisuals();
        }

        private async Task LoadSettingsAsync()
        {
            PersistedSettings doc = null;
            try
            {
                if (!StartupSettingsCache.TryConsumeCached(_settingsDataPath, out doc))
                {
                    doc = await _jsonStore.ReadAsync(_settingsDataPath, IslandOSJsonContext.Default.PersistedSettings);
                }
            }
            catch { }

            DispatcherQueue.TryEnqueue(() =>
            {
                if (_settingsModifiedByUser)
                {
                    if (!_hotkeySettingsLoaded)
                    {
                        _hotkeySettingsLoaded = true;
                        _hotkeyManager.ApplySettings(_hotkeyManager.GetSettingsSnapshot());
                        RefreshHotkeySettingsUi();
                        RefreshHotkeyLabelsAndTooltips();
                    }
                    return;
                }

                string prevTargetMonitorId = _targetMonitorId;
                double prevCustomOffsetX = _customOffsetX;
                double prevCustomOffsetY = _customOffsetY;
                CollapsedShellStyle prevCollapsedShellStyle = _collapsedShellStyle;
                bool prevAlwaysShowInAltTab = _alwaysShowInAltTab;
                bool prevShowIdleMetrics = _showIdleMetrics;
                bool prevFocusUiMode = _focusUiMode;

                _isLoadingSettings = true;
                try
                {
                    if (doc != null)
                    {
                        _expandOnClick = doc.ExpandOnClick;
                        _switchTabsOnHover = doc.SwitchTabsOnHover;
                        _alwaysShowInAltTab = doc.AlwaysShowInAltTab;
                        _autoNotificationExpand = doc.AutoNotification;
                        _muteStatusAnnouncements = doc.MuteStatusAnnouncements;
                        _internalAlertsEnabled = doc.InternalAlertsEnabled;
                        _mutedBackgroundTrayApps.Clear();
                        if (doc.MutedBackgroundTrayApps != null)
                        {
                            foreach (string mutedExe in doc.MutedBackgroundTrayApps)
                            {
                                string normalizedExe = BackgroundTrayTransitionMonitor.NormalizeExecutableKey(mutedExe);
                                if (!string.IsNullOrEmpty(normalizedExe))
                                {
                                    _mutedBackgroundTrayApps.Add(normalizedExe);
                                }
                            }
                        }
                        _backgroundTrayMonitor?.SetMutedApps(_mutedBackgroundTrayApps);
                        _isPositionLocked = doc.IsPositionLocked;
                        _customOffsetX = doc.CustomOffsetX;
                        _customOffsetY = Math.Max(0, doc.CustomOffsetY);
                        _targetMonitorId = doc.TargetMonitorId ?? string.Empty;
                        _ramAlertEnabled = doc.RamAlertEnabled;
                        _ramAlertThreshold = Math.Clamp(doc.RamAlertThreshold, 50, 95);
                        _showSystemHuds = doc.ShowSystemHuds;
                        _showIdleMetrics = doc.ShowIdleMetrics;
                        _autoUpdateEnabled = doc.AutoUpdateEnabled;
                        _watchDownloadsFolder = doc.WatchDownloadsFolder;
                        _focusUiMode = doc.FocusUiMode;
                        if (Enum.TryParse<CollapsedShellStyle>(doc.CollapsedShellStyle, ignoreCase: true, out var parsedShell))
                        {
                            _collapsedShellStyle = parsedShell;
                        }
                        if (Enum.TryParse<VoiceTriggerMode>(doc.VoiceTriggerMode, ignoreCase: true, out var parsedVoiceMode))
                        {
                            _voiceTriggerMode = parsedVoiceMode;
                        }
                        _voiceNoiseCancellationEnabled = doc.VoiceNoiseCancellationEnabled;
                        _selectedMicDeviceId = doc.SelectedMicDeviceId ?? string.Empty;
                        _autocorrectEnabled = doc.AutocorrectEnabled;
                        _autocorrectShowSuggestions = doc.AutocorrectShowSuggestions;
                        _autocorrectAutoCapitalize = doc.AutocorrectAutoCapitalize;
                        _autocorrectDoubleSpacePeriod = doc.AutocorrectDoubleSpacePeriod;
                        _autocorrectSkipCodeApps = doc.AutocorrectSkipCodeApps;
                        _autocorrectIgnoredWords = doc.AutocorrectIgnoredWords != null
                            ? doc.AutocorrectIgnoredWords.Where(static w => !string.IsNullOrWhiteSpace(w)).Distinct(StringComparer.OrdinalIgnoreCase).Take(AndroidAutocorrectEngine.MaxLearnedWords).ToList()
                            : new List<string>();
                        _autocorrectLearnedPairs = doc.AutocorrectLearnedPairs != null
                            ? new Dictionary<string, string>(
                                doc.AutocorrectLearnedPairs.Where(static kv => !string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value)).Take(AndroidAutocorrectEngine.MaxLearnedPairs),
                                StringComparer.OrdinalIgnoreCase)
                            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        if (!string.IsNullOrWhiteSpace(doc.PreferredMusicApp))
                        {
                            _preferredMusicApp = doc.PreferredMusicApp;
                        }

                        if (doc.CustomFocusMinutes >= 1 && doc.CustomFocusMinutes <= 240)
                        {
                            _customFocusMinutes = doc.CustomFocusMinutes;
                        }
                        if (doc.CustomBreakMinutes >= 1 && doc.CustomBreakMinutes <= 60)
                        {
                            _customBreakMinutes = doc.CustomBreakMinutes;
                        }
                    }

                    NativeInterop.SetPreferredMicDevice(_selectedMicDeviceId);
                    if (ExpandOnClickToggle != null) ExpandOnClickToggle.IsOn = _expandOnClick;
                    if (SwitchTabsOnHoverToggle != null) SwitchTabsOnHoverToggle.IsOn = _switchTabsOnHover;
                    if (AlwaysShowInAltTabToggle != null) AlwaysShowInAltTabToggle.IsOn = _alwaysShowInAltTab;
                    if (AutoNotificationToggle != null) AutoNotificationToggle.IsOn = _autoNotificationExpand;
                    if (MuteStatusAnnouncementsToggle != null) MuteStatusAnnouncementsToggle.IsOn = _muteStatusAnnouncements;
                    if (_accessibilityAnnouncer != null) _accessibilityAnnouncer.MuteNonCriticalAnnouncements = _muteStatusAnnouncements;
                    if (InternalAlertsToggle != null) InternalAlertsToggle.IsOn = _internalAlertsEnabled;
                    if (LockPositionToggle != null) LockPositionToggle.IsOn = _isPositionLocked;
                    if (RamAlertToggle != null) RamAlertToggle.IsOn = _ramAlertEnabled;
                    UpdateRamSnoozeUi();
                    if (SystemHudsToggle != null) SystemHudsToggle.IsOn = _showSystemHuds;
                    if (IdleMetricsToggle != null) IdleMetricsToggle.IsOn = _showIdleMetrics;
                    if (FocusUiModeToggle != null) FocusUiModeToggle.IsOn = _focusUiMode;
                    if (VoiceTriggerModeCombo != null) VoiceTriggerModeCombo.SelectedIndex = (int)_voiceTriggerMode;
                    if (_tinyAsrService != null) _tinyAsrService.NoiseCancellationEnabled = _voiceNoiseCancellationEnabled;
                    SyncVoiceNoiseCancelUi();
                    SyncAutocorrectSettingsToEngine();
                    SyncAutocorrectUi();
                    if (WatchDownloadsToggle != null) WatchDownloadsToggle.IsOn = _watchDownloadsFolder;
                    if (_downloadsWatcherService != null)
                    {
                        _downloadsWatcherService.SetEnabled(_watchDownloadsFolder);
                        if (!_watchDownloadsFolder)
                        {
                            _unifiedDownloadFeed?.ClearBrowserDownloads();
                        }
                    }
                    if (AutoUpdateToggle != null) AutoUpdateToggle.IsOn = _autoUpdateEnabled;
                    if (_appUpdateService != null) _appUpdateService.AutoUpdateEnabled = _autoUpdateEnabled;
                    if (PreferredMusicAppText != null) PreferredMusicAppText.Text = _preferredMusicApp;
                }
                finally
                {
                    _isLoadingSettings = false;
                }

                UpdatePositionLockUI();
                UpdateRamThresholdButtonsUI();
                ApplyShellStyleButtonsUI();
                ApplyFocusUiMode();
                SyncVoiceAndTopLineTimers();
                SyncBackgroundTrayMonitoring();

                _hotkeySettingsLoaded = true;
                _hotkeyManager.ApplySettings(doc?.Hotkeys);
                RefreshHotkeySettingsUi();
                RefreshHotkeyLabelsAndTooltips();

                if (!_isTimerRunning)
                {
                    int activeMins = _isBreakPhase ? _customBreakMinutes : _customFocusMinutes;
                    _timeRemaining = activeMins * 60;
                    _currentPhaseTotalSeconds = _timeRemaining;
                }
                SyncFocusCountdownVisuals(announce: false);

                if (_startupConfigurationComplete)
                {
                    bool monitorChanged = !string.Equals(prevTargetMonitorId, _targetMonitorId, StringComparison.OrdinalIgnoreCase);
                    bool offsetChanged = prevCustomOffsetX != _customOffsetX || prevCustomOffsetY != _customOffsetY;
                    bool shellStyleChanged = prevCollapsedShellStyle != _collapsedShellStyle;
                    bool altTabChanged = prevAlwaysShowInAltTab != _alwaysShowInAltTab;
                    bool idleMetricsChanged = prevShowIdleMetrics != _showIdleMetrics;
                    bool focusUiModeChanged = prevFocusUiMode != _focusUiMode;

                    if (monitorChanged)
                    {
                        RefreshActiveMonitorBounds(updateMonitorSelector: true);
                    }
                    if (altTabChanged)
                    {
                        UpdateWindowSwitcherVisibility(_isExpanded);
                    }
                    if (monitorChanged || offsetChanged || shellStyleChanged)
                    {
                        PlaceCanvasWindow();
                    }
                    if (shellStyleChanged || idleMetricsChanged || focusUiModeChanged)
                    {
                        UpdateCollapsedState();
                    }
                }
            });
        }

        private void SaveSettings()
        {
            try
            {
                _settingsModifiedByUser = true;
                var doc = new PersistedSettings
                {
                    ExpandOnClick = _expandOnClick,
                    SwitchTabsOnHover = _switchTabsOnHover,
                    AlwaysShowInAltTab = _alwaysShowInAltTab,
                    AutoNotification = _autoNotificationExpand,
                    MuteStatusAnnouncements = _muteStatusAnnouncements,
                    InternalAlertsEnabled = _internalAlertsEnabled,
                    CustomFocusMinutes = _customFocusMinutes,
                    CustomBreakMinutes = _customBreakMinutes,
                    IsPositionLocked = _isPositionLocked,
                    CustomOffsetX = _customOffsetX,
                    CustomOffsetY = _customOffsetY,
                    TargetMonitorId = _targetMonitorId,
                    RamAlertEnabled = _ramAlertEnabled,
                    RamAlertThreshold = _ramAlertThreshold,
                    ShowSystemHuds = _showSystemHuds,
                    ShowIdleMetrics = _showIdleMetrics,
                    AutoUpdateEnabled = _autoUpdateEnabled,
                    WatchDownloadsFolder = _watchDownloadsFolder,
                    CollapsedShellStyle = _collapsedShellStyle.ToString(),
                    FocusUiMode = _focusUiMode,
                    VoiceTriggerMode = _voiceTriggerMode.ToString(),
                    VoiceNoiseCancellationEnabled = _voiceNoiseCancellationEnabled,
                    SelectedMicDeviceId = _selectedMicDeviceId ?? string.Empty,
                    AutocorrectEnabled = _autocorrectEnabled,
                    AutocorrectShowSuggestions = _autocorrectShowSuggestions,
                    AutocorrectAutoCapitalize = _autocorrectAutoCapitalize,
                    AutocorrectDoubleSpacePeriod = _autocorrectDoubleSpacePeriod,
                    AutocorrectSkipCodeApps = _autocorrectSkipCodeApps,
                    AutocorrectIgnoredWords = (_autocorrectEngine != null
                        ? _autocorrectEngine.GetPersonalIgnoredWords().ToList()
                        : _autocorrectIgnoredWords) ?? new List<string>(),
                    AutocorrectLearnedPairs = (_autocorrectEngine != null
                        ? new Dictionary<string, string>(_autocorrectEngine.GetLearnedPairs(), StringComparer.OrdinalIgnoreCase)
                        : _autocorrectLearnedPairs) ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                    PreferredMusicApp = _preferredMusicApp,
                    Hotkeys = _hotkeyManager.GetSettingsSnapshot(),
                    MutedBackgroundTrayApps = _mutedBackgroundTrayApps.OrderBy(static x => x, StringComparer.OrdinalIgnoreCase).ToList()
                };
                _jsonStore.ScheduleSave(_settingsDataPath, doc, IslandOSJsonContext.Default.PersistedSettings);
            }
            catch { }
        }

        // ====================================================================
        // 5. EVENT-DRIVEN HARDWARE CALLBACKS & ACTIVE-ONLY UI TIMERS
        // ====================================================================
        private bool IsSystemPanelVisible => IdleTimerPolicy.IsSystemPanelVisible(_isHidden, _isExpanded, _activeTab);

        private SolidColorBrush GetCachedBrush(ContrastColor color) =>
            GetCachedBrush(color.A, color.R, color.G, color.B);

        private SolidColorBrush GetCachedBrush(byte a, byte r, byte g, byte b)
        {
            uint key = ((uint)a << 24) | ((uint)r << 16) | ((uint)g << 8) | b;
            if (!_brushCache.TryGetValue(key, out var brush))
            {
                brush = new SolidColorBrush(Windows.UI.Color.FromArgb(a, r, g, b));
                _brushCache[key] = brush;
            }
            return brush;
        }

        private Task InitializeHardwareBaselinesAsync()
        {
            try
            {
                SubscribeInputStateCueEvents();
                InitializeInputStateBaselines();
                SyncCapsLockMonitoring();
                var initialRam = _metricsCollector.CollectRamOnly();
                ApplyRamOnlySnapshot(initialRam, allowAlerts: false);
            }
            catch { }

            return Task.Run(() =>
            {
                if (_hardwareMonitorsDisposed) return;
                try
                {
                    AudioVolumeController.VolumeChanged += OnCoreAudioVolumeChanged;
                    AudioVolumeController.MicMuteChanged += OnCoreAudioMicMuteChanged;
                    AudioVolumeController.DefaultOutputDeviceChanged += OnCoreAudioOutputDeviceChanged;
                    AudioVolumeController.AudioEndpointChanged += OnCoreAudioEndpointChanged;
                    AudioVolumeController.StartMonitoring();

                    _cachedAudioDeviceName = AudioVolumeController.GetDefaultOutputDeviceName();
                    if (AudioVolumeController.TryGetVolume(out int vol, out bool muted))
                    {
                        _lastVolumePercent = vol;
                        _lastVolumeMuted = muted;
                    }
                    if (AudioVolumeController.TryGetMicMute(out bool micMuted))
                    {
                        _lastMicMuted = micMuted;
                    }

                    BluetoothMonitor.ConnectedDevicesChanged += OnBluetoothDevicesChanged;
                    BluetoothMonitor.StartWatching();

                    var privacyMonitor = new PrivacyIndicatorMonitor();
                    privacyMonitor.PrivacyUsageChanged += OnPrivacyUsageChanged;
                    _privacyMonitor = privacyMonitor;
                    privacyMonitor.Start();
                }
                catch { }
            });
        }

        private void OnCoreAudioVolumeChanged(int vol, bool muted)
        {
            if (_hardwareMonitorsDisposed) return;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_hardwareMonitorsDisposed) return;
                bool changed = _lastVolumePercent >= 0 && (vol != _lastVolumePercent || muted != _lastVolumeMuted);
                _lastVolumePercent = vol;
                _lastVolumeMuted = muted;

                if (IsSystemPanelVisible)
                {
                    SyncVolumeSliderUI(vol, muted);
                }

                if (changed && _showSystemHuds && !_isExpanded && !_isHidden)
                {
                    ShowOsdHud("Volume", vol, muted);
                }
            });
        }

        private void OnCoreAudioMicMuteChanged(bool micMuted)
        {
            if (_hardwareMonitorsDisposed) return;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_hardwareMonitorsDisposed) return;
                bool initialized = _micMuteInitialized;
                bool changed = initialized && micMuted != _lastMicMuted;
                _micMuteInitialized = true;
                _lastMicMuted = micMuted;

                if (IsSystemPanelVisible)
                {
                    UpdateMicMuteVisuals(micMuted);
                }

                UpdateCollapsedState();

                if (changed && _showSystemHuds && !_isExpanded && !_isHidden)
                {
                    ShowDeviceAlert(
                        "Microphone",
                        micMuted ? "Muted" : "Unmuted",
                        micMuted ? "\uF781" : "\uE720",
                        micMuted
                            ? Windows.UI.Color.FromArgb(255, 248, 113, 113)
                            : Windows.UI.Color.FromArgb(255, 52, 211, 153),
                        "System",
                        1800);
                }
            });
        }

        private void OnCoreAudioOutputDeviceChanged(string deviceName)
        {
            if (_hardwareMonitorsDisposed) return;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_hardwareMonitorsDisposed) return;
                if (string.IsNullOrWhiteSpace(deviceName)) return;

                bool initialized = _audioOutputDeviceInitialized;
                bool changed = initialized && !string.Equals(deviceName, _cachedAudioDeviceName, StringComparison.OrdinalIgnoreCase);
                _audioOutputDeviceInitialized = true;
                _cachedAudioDeviceName = deviceName;

                if (IsSystemPanelVisible && SysAudioDeviceText != null)
                {
                    SysAudioDeviceText.Text = deviceName;
                }

                if (changed && _showSystemHuds && !_isExpanded && !_isHidden)
                {
                    SubmitDeduplicatedDeviceAlert(new DeviceAlertCandidate(
                        DeviceAlertSource.DefaultAudioOutput,
                        deviceName,
                        IsConnected: true,
                        TimestampMs: Environment.TickCount64));
                }
            });
        }

        private void OnCoreAudioEndpointChanged(AudioEndpointChangeEvent evt)
        {
            if (_hardwareMonitorsDisposed) return;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_hardwareMonitorsDisposed || !_showSystemHuds || _isExpanded || _isHidden) return;
                SubmitDeduplicatedDeviceAlert(new DeviceAlertCandidate(
                    DeviceAlertSource.AudioEndpoint,
                    evt.DeviceName,
                    evt.IsConnected,
                    Environment.TickCount64));
            });
        }

        private void OnUsbDeviceChanged(UsbDeviceChangeEvent evt)
        {
            if (_hardwareMonitorsDisposed) return;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_hardwareMonitorsDisposed || !_showSystemHuds || _isExpanded || _isHidden) return;
                SubmitDeduplicatedDeviceAlert(new DeviceAlertCandidate(
                    DeviceAlertSource.UsbDevice,
                    evt.DeviceName,
                    evt.IsConnected,
                    Environment.TickCount64));
            });
        }

        private void OnPrivacyUsageChanged(PrivacyUsageState state)
        {
            if (_hardwareMonitorsDisposed) return;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_hardwareMonitorsDisposed) return;
                _privacyUsageState = state;
                UpdateCollapsedState();
            });
        }

        private void SubmitDeduplicatedDeviceAlert(DeviceAlertCandidate candidate)
        {
            DeviceAlertSubmitResult result = _deviceAlertDeduplicator.Submit(candidate);
            if (result.EmitImmediately && result.ImmediateAlert.HasValue)
            {
                DisplayDeduplicatedDeviceAlert(result.ImmediateAlert.Value);
            }

            if (result.ScheduleCoalesceFlush)
            {
                int version = ++_deviceAlertCoalesceVersion;
                int delayMs = (int)_deviceAlertDeduplicator.CoalesceWindowMs;
                Task.Delay(delayMs).ContinueWith(_ =>
                {
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (_hardwareMonitorsDisposed || _deviceAlertCoalesceVersion != version) return;
                        DeviceAlertCandidate? flushed = _deviceAlertDeduplicator.FlushPending(Environment.TickCount64);
                        if (flushed.HasValue && _showSystemHuds && !_isExpanded && !_isHidden)
                        {
                            DisplayDeduplicatedDeviceAlert(flushed.Value);
                        }
                    });
                });
            }
        }

        private void DisplayDeduplicatedDeviceAlert(DeviceAlertCandidate alert)
        {
            switch (alert.Source)
            {
                case DeviceAlertSource.DefaultAudioOutput:
                    ShowDeviceAlert(
                        "Audio Output",
                        alert.DeviceName,
                        "\uE7F5",
                        Windows.UI.Color.FromArgb(255, 56, 189, 248),
                        "System",
                        3400);
                    break;
                case DeviceAlertSource.AudioEndpoint:
                    ShowDeviceAlert(
                        alert.IsConnected ? "Audio Connected" : "Audio Disconnected",
                        alert.DeviceName,
                        "\uE7F5",
                        alert.IsConnected
                            ? Windows.UI.Color.FromArgb(255, 56, 189, 248)
                            : Windows.UI.Color.FromArgb(255, 148, 163, 184),
                        "System",
                        3400);
                    break;
                case DeviceAlertSource.UsbDevice:
                    ShowDeviceAlert(
                        alert.IsConnected ? "USB Connected" : "USB Disconnected",
                        alert.DeviceName,
                        "\uE88E",
                        alert.IsConnected
                            ? Windows.UI.Color.FromArgb(255, 52, 211, 153)
                            : Windows.UI.Color.FromArgb(255, 148, 163, 184),
                        "System",
                        3400);
                    break;
            }
        }

        private void OnBrightnessPowerSettingChanged(int brightnessPercent)
        {
            if (_hardwareMonitorsDisposed) return;
            System.Threading.Volatile.Write(ref _lastConfirmedBrightnessPercent, brightnessPercent);
            if (IsBrightnessWriteInFlight()) return;
            bool changed = _lastBrightnessPercent >= 0 && brightnessPercent != _lastBrightnessPercent;
            _lastBrightnessPercent = brightnessPercent;

            if (IsSystemPanelVisible)
            {
                SyncBrightnessSliderUI(brightnessPercent);
            }

            if (changed && _showSystemHuds && !_isExpanded && !_isHidden)
            {
                ShowOsdHud("Brightness", brightnessPercent, false);
            }
        }

        private void SubscribeInputStateCueEvents()
        {
            if (_capsLockEventSubscribed) return;
            InputStateCueMonitor.CapsLockKeyEvent += OnCapsLockKeyEvent;
            InputStateCueMonitor.NumLockKeyEvent += OnNumLockKeyEvent;
            InputStateCueMonitor.TypingBurstTick += OnInputTypingBurstTick;
            InputStateCueMonitor.ForegroundChanged += OnInputForegroundChanged;
            InputStateCueMonitor.KeyboardLayoutDetected += OnKeyboardLayoutDetected;
            _capsLockEventSubscribed = true;
        }

        private void UnsubscribeInputStateCueEvents()
        {
            if (!_capsLockEventSubscribed) return;
            InputStateCueMonitor.CapsLockKeyEvent -= OnCapsLockKeyEvent;
            InputStateCueMonitor.NumLockKeyEvent -= OnNumLockKeyEvent;
            InputStateCueMonitor.TypingBurstTick -= OnInputTypingBurstTick;
            InputStateCueMonitor.ForegroundChanged -= OnInputForegroundChanged;
            InputStateCueMonitor.KeyboardLayoutDetected -= OnKeyboardLayoutDetected;
            _capsLockEventSubscribed = false;
        }

        private void InitializeInputStateBaselines()
        {
            try
            {
                _lastCapsLockState = (GetKeyState(VK_CAPITAL) & 0x0001) != 0;
                _capsLockInitialized = true;
                _lastNumLockState = (GetKeyState(VK_NUMLOCK) & 0x0001) != 0;
                _numLockInitialized = true;
                _inputCueTracker.Reset();
                if (InputStateCueMonitor.TryGetCurrentKeyboardLayoutCode(out string initialLayout))
                {
                    _inputCueTracker.UpdateKeyboardLayout(initialLayout, out _);
                }
            }
            catch { }
        }

        private void OnCapsLockKeyEvent()
        {
            if (_hardwareMonitorsDisposed) return;
            DispatcherQueue.TryEnqueue(HandleCapsLockRawInput);
        }

        private void HandleCapsLockRawInput()
        {
            if (_hardwareMonitorsDisposed || !_showSystemHuds) return;
            try
            {
                bool caps = (GetKeyState(VK_CAPITAL) & 0x0001) != 0;
                if (_capsLockInitialized && caps != _lastCapsLockState)
                {
                    _lastCapsLockState = caps;
                    if (!caps)
                    {
                        _inputCueTracker.OnCapsLockTurnedOff();
                        Interlocked.Increment(ref _passwordCheckGeneration);
                        _cueCoordinator?.DismissByCoalesceKey(InputStateCuePolicy.CapsLockWarningCoalesceKey, promoteNext: false);
                    }

                    if (!_isExpanded && !_isHidden)
                    {
                        ShowDeviceAlert(
                            "Caps Lock",
                            caps ? "ON" : "OFF",
                            "\uE751",
                            caps ? Windows.UI.Color.FromArgb(255, 251, 191, 36) : Windows.UI.Color.FromArgb(255, 148, 163, 184),
                            "System",
                            1800);
                        KineticIconAnimator.PlayRotationNudge(DeviceAlertIcon, caps ? 12.0f : -12.0f);
                    }
                }
                else if (!_capsLockInitialized)
                {
                    _lastCapsLockState = caps;
                    _capsLockInitialized = true;
                }
            }
            catch { }
        }

        private void OnNumLockKeyEvent()
        {
            if (_hardwareMonitorsDisposed) return;
            DispatcherQueue.TryEnqueue(HandleNumLockRawInput);
        }

        private void HandleNumLockRawInput()
        {
            if (_hardwareMonitorsDisposed || !_showSystemHuds) return;
            try
            {
                bool num = (GetKeyState(VK_NUMLOCK) & 0x0001) != 0;
                if (_numLockInitialized && num != _lastNumLockState)
                {
                    _lastNumLockState = num;
                    if (!_isExpanded && !_isHidden)
                    {
                        ShowDeviceAlert(
                            InputStateCuePolicy.NumLockTitle,
                            num ? "ON" : "OFF",
                            "\uE75F",
                            num ? Windows.UI.Color.FromArgb(255, 56, 189, 248) : Windows.UI.Color.FromArgb(255, 148, 163, 184),
                            "System",
                            1800);
                        KineticIconAnimator.PlayRotationNudge(DeviceAlertIcon, num ? 12.0f : -12.0f);
                    }
                }
                else if (!_numLockInitialized)
                {
                    _lastNumLockState = num;
                    _numLockInitialized = true;
                }
            }
            catch { }
        }

        private void OnInputForegroundChanged(IntPtr hwnd)
        {
            if (_hardwareMonitorsDisposed) return;
            DispatcherQueue.TryEnqueue(() => HandleInputForegroundChanged(hwnd));
        }

        private void HandleInputForegroundChanged(IntPtr hwnd)
        {
            if (_hardwareMonitorsDisposed) return;

            bool changed = _inputCueTracker.OnForegroundChanged(hwnd);
            if (!changed || !_showSystemHuds || _isExpanded || _isHidden || hwnd == IntPtr.Zero || hwnd == _hwnd)
            {
                return;
            }

            try
            {
                bool isCapsLockOn = (GetKeyState(VK_CAPITAL) & 0x0001) != 0;
                if (!_inputCueTracker.ShouldCheckPasswordOnFocus(hwnd, isCapsLockOn))
                {
                    return;
                }

                TriggerLazyPasswordFieldCheck(hwnd, warnOnNonPassword: false);
            }
            catch { }
        }

        private void OnInputTypingBurstTick()
        {
            if (_hardwareMonitorsDisposed) return;
            DispatcherQueue.TryEnqueue(HandleInputTypingBurstTick);
        }

        private void HandleInputTypingBurstTick()
        {
            if (_hardwareMonitorsDisposed || !_showSystemHuds || _isExpanded || _isHidden) return;
            try
            {
                bool isCapsLockOn = (GetKeyState(VK_CAPITAL) & 0x0001) != 0;
                if (!isCapsLockOn) return;

                IntPtr fg = InputStateCueMonitor.GetCurrentForegroundWindow();
                if (fg == IntPtr.Zero || fg == _hwnd) return;

                long nowMs = Environment.TickCount64;
                if (!_inputCueTracker.ShouldProcessTypingBurst(fg, isCapsLockOn, nowMs))
                {
                    return;
                }

                if (_inputCueTracker.TryGetCachedPasswordState(fg, out bool cachedIsPassword))
                {
                    EmitCapsLockTypingWarningIfAllowed(fg, cachedIsPassword, nowMs);
                }
                else
                {
                    TriggerLazyPasswordFieldCheck(fg, warnOnNonPassword: true);
                }
            }
            catch { }
        }

        private void TriggerLazyPasswordFieldCheck(IntPtr targetHwnd, bool warnOnNonPassword)
        {
            int generation = Interlocked.Increment(ref _passwordCheckGeneration);
            IntPtr islandHwnd = _hwnd;

            _ = Task.Run(() =>
            {
                bool isPassword = false;
                try
                {
                    isPassword = InputStateCueMonitor.IsFocusedElementPasswordField(
                        isCapsLockOn: true,
                        foregroundHwnd: targetHwnd,
                        islandHwnd: islandHwnd);
                }
                catch
                {
                    isPassword = false;
                }

                try
                {
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (_hardwareMonitorsDisposed || !_showSystemHuds || _isExpanded || _isHidden) return;
                        if (generation != Volatile.Read(ref _passwordCheckGeneration)) return;

                        bool isCapsLockOn = (GetKeyState(VK_CAPITAL) & 0x0001) != 0;
                        if (!isCapsLockOn) return;

                        _inputCueTracker.CachePasswordState(targetHwnd, isPassword);
                        if (isPassword || warnOnNonPassword)
                        {
                            EmitCapsLockTypingWarningIfAllowed(targetHwnd, isPassword, Environment.TickCount64);
                        }
                    });
                }
                catch { }
            });
        }

        private void EmitCapsLockTypingWarningIfAllowed(IntPtr targetHwnd, bool isPasswordField, long nowMs)
        {
            if (!_inputCueTracker.TryConsumeCapsLockWarning(targetHwnd, nowMs))
            {
                return;
            }

            ShowDeviceAlert(
                InputStateCuePolicy.CapsLockWarningTitle,
                isPasswordField ? "Password" : "CAPS ON",
                SemanticCuePolicy.WarningGlyph,
                Windows.UI.Color.FromArgb(255, 251, 191, 36),
                "System",
                isPasswordField ? 3200 : 2200);
        }

        private void OnKeyboardLayoutDetected(string isoCode)
        {
            if (_hardwareMonitorsDisposed || string.IsNullOrWhiteSpace(isoCode)) return;
            DispatcherQueue.TryEnqueue(() => HandleKeyboardLayoutDetected(isoCode));
        }

        private void HandleKeyboardLayoutDetected(string isoCode)
        {
            if (_hardwareMonitorsDisposed || !_showSystemHuds || _isExpanded || _isHidden) return;
            try
            {
                if (_inputCueTracker.UpdateKeyboardLayout(isoCode, out string previousCode))
                {
                    string subtitle = InputStateCuePolicy.FormatLayoutTransitionSubtitle(previousCode, isoCode);
                    if (!string.IsNullOrWhiteSpace(subtitle))
                    {
                        ShowDeviceAlert(
                            InputStateCuePolicy.KeyboardLayoutTitle,
                            subtitle,
                            "\uE774",
                            Windows.UI.Color.FromArgb(255, 56, 189, 248),
                            "System",
                            1800);
                    }
                }
            }
            catch { }
        }

        private void OnBluetoothDevicesChanged(IReadOnlyList<string> connectedDevices, string addedDevice, string removedDevice)
        {
            if (_hardwareMonitorsDisposed) return;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_hardwareMonitorsDisposed) return;
                _cachedBluetoothDevices = connectedDevices ?? Array.Empty<string>();

                if (IsSystemPanelVisible)
                {
                    UpdateBluetoothStatusUI(_cachedBluetoothDevices);
                    if ((!string.IsNullOrWhiteSpace(addedDevice) || !string.IsNullOrWhiteSpace(removedDevice)) &&
                        SysBtIcon != null &&
                        SysBtIcon.IsLoaded)
                    {
                        KineticIconAnimator.PlayScaleSpringPop(SysBtIcon);
                        if (!string.IsNullOrWhiteSpace(addedDevice))
                        {
                            KineticIconAnimator.PlayRotationNudge(SysBtIcon, 10.0f);
                        }
                    }
                }

                if (_showSystemHuds && !_isExpanded && !_isHidden)
                {
                    if (!string.IsNullOrWhiteSpace(addedDevice))
                    {
                        ShowDeviceAlert("Bluetooth", addedDevice, "\uE702", Windows.UI.Color.FromArgb(255, 129, 140, 248), "System", 2200);
                    }
                    else if (!string.IsNullOrWhiteSpace(removedDevice))
                    {
                        ShowDeviceAlert("BT Disconnected", removedDevice, "\uE702", Windows.UI.Color.FromArgb(255, 148, 163, 184), "System", 2000);
                    }
                }
            });
        }

        private void UpdateBluetoothStatusUI(IReadOnlyList<string> connectedDevices)
        {
            if (!IsSystemPanelVisible || SysBluetoothStatusText == null) return;
            int count = connectedDevices?.Count ?? 0;
            SysBluetoothStatusText.Text = count == 0
                ? "BT Idle"
                : (count == 1 ? connectedDevices[0] : $"{count} BT Devices");
            SysBtIcon.Foreground = count > 0
                ? GetCachedBrush(255, 129, 140, 248)
                : GetCachedBrush(255, 100, 116, 139);
        }

        private void SyncHardwareSlidersFromSystem()
        {
            if (AudioVolumeController.TryGetVolume(out int vol, out bool muted))
            {
                _lastVolumePercent = vol;
                _lastVolumeMuted = muted;
                if (IsSystemPanelVisible)
                {
                    SyncVolumeSliderUI(vol, muted);
                }
            }

            if (_lastBrightnessPercent >= 0)
            {
                if (IsSystemPanelVisible)
                {
                    SyncBrightnessSliderUI(_lastBrightnessPercent);
                }
                return;
            }

            if (IsBrightnessWriteInFlight() || _hardwareMonitorsDisposed || _hwnd == IntPtr.Zero)
            {
                return;
            }

            if (System.Threading.Interlocked.CompareExchange(ref _brightnessProbeInFlight, 1, 0) != 0)
            {
                return;
            }

            IntPtr hwnd = _hwnd;
            _ = Task.Run(() =>
            {
                try
                {
                    if (_hardwareMonitorsDisposed) return;
                    if (!BrightnessController.TryGetBrightness(hwnd, out int br, allowDdcFallback: false)) return;

                    DispatcherQueue?.TryEnqueue(() =>
                    {
                        if (_hardwareMonitorsDisposed || _lastBrightnessPercent >= 0 || IsBrightnessWriteInFlight())
                        {
                            return;
                        }

                        _lastBrightnessPercent = br;
                        System.Threading.Volatile.Write(ref _lastConfirmedBrightnessPercent, br);
                        if (IsSystemPanelVisible)
                        {
                            SyncBrightnessSliderUI(br);
                        }
                    });
                }
                catch { }
                finally
                {
                    System.Threading.Interlocked.Exchange(ref _brightnessProbeInFlight, 0);
                }
            });
        }

        private void SyncVolumeSliderUI(int percent, bool muted)
        {
            if (!IsSystemPanelVisible || SysVolumeSlider == null) return;
            _suppressVolumeSlider = true;
            SysVolumeSlider.Value = Math.Clamp(percent, 0, 100);
            SysVolumeText.Text = muted ? "Mute" : $"{percent}%";
            if (SysMuteBtn != null)
            {
                bool muteChanged = _lastRenderedVolumeMuted.HasValue && _lastRenderedVolumeMuted.Value != muted;
                SysMuteBtn.Glyph = muted || percent == 0 ? "\uE74F" : (percent < 35 ? "\uE993" : (percent < 70 ? "\uE994" : "\uE767"));
                SysMuteBtn.GlyphForeground = muted
                    ? GetCachedBrush(255, 248, 113, 113)
                    : GetCachedBrush(255, 56, 189, 248);
                AutomationHelper.UpdateMuteButton(SysMuteBtn, percent, muted);
                if (muteChanged && SysMuteBtn.IsLoaded)
                {
                    KineticIconAnimator.PlayRotationNudge(SysMuteBtn, muted ? -10.0f : 10.0f);
                }
                _lastRenderedVolumeMuted = muted;
            }
            _suppressVolumeSlider = false;
        }

        private void SyncBrightnessSliderUI(int percent)
        {
            if (!IsSystemPanelVisible || SysBrightnessSlider == null) return;
            _suppressBrightnessSlider = true;
            SysBrightnessSlider.Value = Math.Clamp(percent, 0, 100);
            SysBrightnessText.Text = $"{percent}%";
            _suppressBrightnessSlider = false;
        }

        private void ShowOsdHud(string mode, int percent, bool isMuted)
        {
            if (_cueCoordinator == null) return;
            int clamped = Math.Clamp(percent, 0, 100);
            _cueCoordinator.Submit(new EphemeralCueRequest(
                Kind: EphemeralCueKind.OsdHud,
                Priority: EphemeralCuePriority.OsdHud,
                CoalesceKey: $"osd:{mode}",
                DurationMs: 1400,
                Payload: new OsdCuePayload(mode, clamped, isMuted),
                IsPassive: false,
                IsCritical: false,
                RequeueOnPreempt: false));
        }

        private void ShowDeviceAlert(string title, string subtitle, string glyph, Windows.UI.Color accent, string targetTab = "System", int durationMs = 2000)
        {
            if (_cueCoordinator == null) return;
            _cueCoordinator.Submit(new EphemeralCueRequest(
                Kind: EphemeralCueKind.DeviceAlert,
                Priority: EphemeralCuePriority.DeviceAlert,
                CoalesceKey: $"device:{title}",
                DurationMs: durationMs,
                Payload: new DeviceAlertCuePayload(title, subtitle ?? "", glyph, accent, targetTab),
                IsPassive: true,
                IsCritical: false,
                RequeueOnPreempt: true));
        }

        private void RefreshSystemMetricsUI()
        {
            if (_hardwareMonitorsDisposed || !IsSystemPanelVisible) return;
            if (!_systemMetricsRefreshGate.TryBegin(out int generation)) return;

            _ = Task.Run(() =>
            {
                SystemMetricsSnapshot snap = null;
                try
                {
                    if (!_hardwareMonitorsDisposed)
                    {
                        snap = _metricsCollector.Collect();
                    }
                }
                catch
                {
                    snap = null;
                }

                bool enqueued = false;
                try
                {
                    enqueued = DispatcherQueue.TryEnqueue(() =>
                    {
                        _systemMetricsRefreshGate.Complete();
                        if (_hardwareMonitorsDisposed || !IsSystemPanelVisible)
                        {
                            return;
                        }

                        if (!_systemMetricsRefreshGate.ShouldApply(generation, _hardwareMonitorsDisposed, IsSystemPanelVisible))
                        {
                            // A ResetSamples() generation bump occurred while this collection was in-flight;
                            // discard the stale snapshot and trigger a fresh single-flight sample.
                            RefreshSystemMetricsUI();
                            return;
                        }

                        if (snap == null) return;
                        ApplySystemMetricsSnapshot(snap, allowAlerts: true);
                        SampleAndRenderWifiSession(refreshApps: false);
                    });
                }
                catch
                {
                    enqueued = false;
                }

                if (!enqueued)
                {
                    _systemMetricsRefreshGate.Complete();
                }
            });
        }

        private void ApplyRamOnlySnapshot(RamMetricsSnapshot ram, bool allowAlerts)
        {
            int previousRamPercent = _latestRamPercent;
            _latestRamPercent = ram.RamPercent;
            RamSeverityInfo ramSeverity = RamSeverityPresentation.Resolve(ram.RamPercent, _ramAlertThreshold);

            // Update Idle Carousel Metrics Slide (only when RAM % or severity band changes)
            if (MetricsSlideText != null)
            {
                int ramBand = (int)ramSeverity.Tier;
                if (ram.RamPercent != _lastMetricsSlideRamPercent || ramBand != _lastMetricsSlideRamBand)
                {
                    _lastMetricsSlideRamPercent = ram.RamPercent;
                    _lastMetricsSlideRamBand = ramBand;
                    MetricsSlideText.Text = ramSeverity.MetricsSlideText;
                    MetricsSlideIcon.Glyph = ramSeverity.MetricsSlideIconGlyph;
                    MetricsSlideIcon.Foreground = ramSeverity.Tier == RamSeverityTier.Critical
                        ? _brushRamCritical
                        : (ramSeverity.Tier == RamSeverityTier.Warning ? _brushRamWarning : _brushMetricsNormal);
                }
            }

            // High RAM Detection & Collapsed Alert (Hysteresis + Critical Escalation + Session Snooze)
            bool wasRamHigh = _isRamHigh;
            bool wasRamCritical = _isRamCritical;
            _isRamHigh = ramSeverity.Tier != RamSeverityTier.Normal;
            _isRamCritical = ramSeverity.Tier == RamSeverityTier.Critical;
            bool announcedViaDeviceAlert = false;
            RamAlertDecision ramAlertDecision = _ramAlertHysteresisPolicy.Evaluate(
                ram.RamPercent,
                _ramAlertThreshold,
                _ramAlertEnabled,
                allowAlerts);

            if (ramAlertDecision != RamAlertDecision.None && !_isExpanded && !_isHidden)
            {
                bool critical = ramAlertDecision == RamAlertDecision.Critical;
                ShowDeviceAlert(
                    critical ? "RAM Critical" : "High RAM",
                    $"{ram.RamPercent}% ({ram.RamUsedGb:F1} GB)",
                    critical ? RamSeverityPresentation.CriticalGlyph : RamSeverityPresentation.WarningGlyph,
                    critical ? Windows.UI.Color.FromArgb(255, 248, 113, 113) : Windows.UI.Color.FromArgb(255, 251, 191, 36),
                    "System",
                    2400);
                announcedViaDeviceAlert = true;
            }
            if (!_ramAlertHysteresisPolicy.IsSnoozedForSession
                && AccessibilityAnnouncementPolicy.ShouldAnnounceRamTransition(
                    _ramAlertEnabled,
                    allowAlerts,
                    wasRamHigh,
                    _isRamHigh,
                    wasRamCritical,
                    _isRamCritical,
                    announcedViaDeviceAlert))
            {
                _accessibilityAnnouncer?.AnnounceAlert(
                    AccessibilityAnnouncementPolicy.FormatRamAlert(ram.RamPercent, ram.RamUsedGb, _isRamCritical),
                    AccessibilityAnnouncementPolicy.RamAlertActivityId);
            }
            if (wasRamHigh != _isRamHigh || wasRamCritical != _isRamCritical)
            {
                UpdateCollapsedState();
            }
            else if (_ramAlertEnabled && _isRamHigh && previousRamPercent != ram.RamPercent)
            {
                UpdateCollapsedState(recalculateSize: false);
            }
        }

        private void UpdateSystemBatteryChip()
        {
            if (SysBatteryChip == null || SysBatteryCol == null || SysBatteryText == null || SysBatteryIcon == null) return;
            try
            {
                var status = Windows.System.Power.PowerManager.BatteryStatus;
                if (status == Windows.System.Power.BatteryStatus.NotPresent)
                {
                    SysBatteryChip.Visibility = Visibility.Collapsed;
                    SysBatteryCol.Width = new GridLength(0);
                    return;
                }

                int pct = Math.Clamp(Windows.System.Power.PowerManager.RemainingChargePercent, 0, 100);
                bool charging = status == Windows.System.Power.BatteryStatus.Charging;
                SysBatteryChip.Visibility = Visibility.Visible;
                SysBatteryCol.Width = new GridLength(1, GridUnitType.Star);
                SysBatteryText.Text = charging ? $"{pct}%+" : $"{pct}%";
                SysBatteryIcon.Glyph = charging ? "\uE83E" : (pct <= 20 ? "\uE850" : "\uE85A");
                SysBatteryIcon.Foreground = charging
                    ? _brushBatteryCharging
                    : (pct <= 20 ? _brushRamCritical : _brushStatusConnectedGreen);
            }
            catch
            {
                SysBatteryChip.Visibility = Visibility.Collapsed;
                SysBatteryCol.Width = new GridLength(0);
            }
        }

        private void ApplySystemMetricsSnapshot(SystemMetricsSnapshot snap, bool allowAlerts)
        {
            _latestCpuPercent = snap.CpuPercent;
            ApplyRamOnlySnapshot(new RamMetricsSnapshot
            {
                RamPercent = snap.RamPercent,
                RamUsedGb = snap.RamUsedGb,
                RamTotalGb = snap.RamTotalGb
            }, allowAlerts);

            // Skip hidden SystemPanel UI updates and brush allocations when SystemPanel is collapsed
            if (IsSystemPanelVisible && SysCpuText != null)
            {
                SysCpuText.Text = $"{snap.CpuPercent}%";
                SysCpuBar.Value = snap.CpuPercent;
                AutomationHelper.SetProgressAccessibility(SysCpuBar, "CPU usage");
                SysUptimeText.Text = snap.Uptime.TotalDays >= 1
                    ? $"Up {(int)snap.Uptime.TotalDays}d {snap.Uptime.Hours}h"
                    : $"Up {snap.Uptime.Hours}h {snap.Uptime.Minutes}m";

                SysRamPercentText.Text = $"{snap.RamPercent}%";
                SysRamBar.Value = snap.RamPercent;
                SysRamDetailText.Text = $"{snap.RamUsedGb:F1} / {snap.RamTotalGb:F1} GB";

                RamSeverityInfo ramSeverity = RamSeverityPresentation.Resolve(snap.RamPercent, _ramAlertThreshold);
                bool ramCrit = ramSeverity.Tier == RamSeverityTier.Critical;
                bool ramWarn = ramSeverity.Tier == RamSeverityTier.Warning;
                SolidColorBrush ramBrush = ramCrit
                    ? _brushRamCritical
                    : (ramWarn ? _brushRamWarning : _brushRamNormal);
                SysRamBar.Foreground = ramBrush;
                AutomationHelper.SetProgressAccessibility(SysRamBar, ramSeverity.GaugeAccessibleName);
                SysRamIcon.Glyph = ramSeverity.CardIconGlyph;
                SysRamIcon.Foreground = ramBrush;
                SysRamCard.BorderBrush = GetCachedBrush(0, 0, 0, 0);
                if (SysRamSeverityBadge != null && SysRamSeverityBadgeText != null)
                {
                    if (ramSeverity.ShowCardBadge)
                    {
                        SysRamSeverityBadge.Visibility = Visibility.Visible;
                        SysRamSeverityBadge.Background = ramCrit ? _brushCollapsedRamBgCritical : _brushCollapsedRamBgWarning;
                        SysRamSeverityBadge.BorderBrush = GetCachedBrush(0, 0, 0, 0);
                        SysRamSeverityBadgeText.Text = ramSeverity.CardBadgeText;
                        SysRamSeverityBadgeText.Foreground = ramCrit ? _brushCollapsedRamTextCritical : _brushCollapsedRamTextWarning;
                    }
                    else
                    {
                        SysRamSeverityBadge.Visibility = Visibility.Collapsed;
                        SysRamSeverityBadgeText.Text = string.Empty;
                    }
                }

                // Only show the Network throughput card when connected to Wi-Fi or Ethernet.
                bool isNetworkConnected = snap.IsWifiConnected || snap.IsEthernetConnected;
                if (SysNetworkCard != null && SysNetCol != null)
                {
                    SysNetworkCard.Visibility = isNetworkConnected ? Visibility.Visible : Visibility.Collapsed;
                    SysNetCol.Width = isNetworkConnected ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
                }
                if (isNetworkConnected)
                {
                    SysNetDownText.Text = $"↓ {SystemMetricsCollector.FormatSpeed(snap.NetDownBytesPerSec)}";
                    SysNetUpText.Text = $"↑ {SystemMetricsCollector.FormatSpeed(snap.NetUpBytesPerSec)}";
                }

                // Wi-Fi chip
                SysWifiStatusText.Text = snap.IsWifiConnected
                    ? (string.IsNullOrWhiteSpace(_lastWifiSsid) ? "Wi-Fi On" : _lastWifiSsid)
                    : "Wi-Fi Off";
                SysWifiIcon.Foreground = snap.IsWifiConnected ? _brushStatusConnectedGreen : _brushStatusInactive;

                // Ethernet chip — only shown when actually connected.
                if (SysEthernetChip != null && SysEthCol != null)
                {
                    SysEthernetChip.Visibility = snap.IsEthernetConnected ? Visibility.Visible : Visibility.Collapsed;
                    SysEthCol.Width = snap.IsEthernetConnected ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
                }
                if (snap.IsEthernetConnected)
                {
                    SysEthernetStatusText.Text = snap.EthernetSpeedMbps > 0 ? $"Eth {snap.EthernetSpeedMbps}M" : "Ethernet";
                    SysEthIcon.Foreground = _brushSkyBlue;
                }

                // Battery chip (laptops / UPS)
                UpdateSystemBatteryChip();

                // System drive free space chip
                if (SysDiskChip != null && SysDiskText != null && SysDiskIcon != null)
                {
                    if (snap.HasDiskMetrics)
                    {
                        SysDiskChip.Visibility = Visibility.Visible;
                        if (SysDiskCol != null) SysDiskCol.Width = new GridLength(1, GridUnitType.Star);
                        SysDiskText.Text = $"{snap.DiskLabel} {SystemMetricsCollector.FormatStorageGb(snap.DiskFreeGb)}";
                        SysDiskIcon.Foreground = snap.DiskUsedPercent >= 93
                            ? _brushRamCritical
                            : (snap.DiskUsedPercent >= 85 ? _brushRamWarning : GetCachedBrush(255, 148, 163, 184));
                    }
                    else
                    {
                        SysDiskChip.Visibility = Visibility.Collapsed;
                        if (SysDiskCol != null) SysDiskCol.Width = new GridLength(0);
                    }
                }
            }

            _wasEthernetConnected = snap.IsEthernetConnected;
            _lastEthernetName = snap.EthernetName;
            _lastEthernetSpeedMbps = snap.EthernetSpeedMbps;
        }

        // --- Interactive System Panel Controls ---
        private void SysVolumeSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
        {
            if (!_isUiInitialized || _suppressVolumeSlider) return;
            try
            {
                int val = (int)Math.Round(e.NewValue);
                if (AudioVolumeController.TrySetVolume(val))
                {
                    _lastVolumePercent = val;
                    _lastVolumeMuted = false;
                    if (SysVolumeText != null) SysVolumeText.Text = $"{val}%";
                    if (SysMuteBtn != null)
                    {
                        SysMuteBtn.Glyph = val == 0 ? "\uE74F" : (val < 35 ? "\uE993" : (val < 70 ? "\uE994" : "\uE767"));
                        SysMuteBtn.GlyphForeground = GetCachedBrush(255, 56, 189, 248);
                        AutomationHelper.UpdateMuteButton(SysMuteBtn, val, isMuted: false);
                    }
                }
            }
            catch (Exception ex)
            {
                App.WriteCrashLog("SysVolumeSlider_ValueChanged failed", ex);
            }
        }

        private void SysMuteBtn_Click(object sender, RoutedEventArgs e)
        {
            bool nextMute = !_lastVolumeMuted;
            if (AudioVolumeController.TrySetMute(nextMute))
            {
                _lastVolumeMuted = nextMute;
                SyncVolumeSliderUI(_lastVolumePercent < 0 ? 50 : _lastVolumePercent, nextMute);
            }
        }

        private void SysMicMuteBtn_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                bool nextMute = !_lastMicMuted;
                if (AudioVolumeController.TrySetMicMute(nextMute))
                {
                    _micMuteInitialized = true;
                    _lastMicMuted = nextMute;
                    UpdateMicMuteVisuals(nextMute);
                    UpdateCollapsedState();
                }
            }
            catch { }
        }

        private void UpdateMicMuteVisuals(bool isMuted)
        {
            if (!IsSystemPanelVisible) return;
            if (SysMicMuteIcon != null)
            {
                string nextGlyph = isMuted ? "\uF781" : "\uE720";
                if (KineticIconPolicy.ShouldAnimateStateChange(
                    _lastRenderedMicMuted.HasValue,
                    _lastRenderedMicMuted ?? isMuted,
                    isMuted,
                    SysMicMuteIcon.IsLoaded,
                    animationsEnabled: true))
                {
                    KineticIconAnimator.PlayGlyphCrossfadeSwap(SysMicMuteIcon, nextGlyph);
                    KineticIconAnimator.PlayRotationNudge(SysMicMuteIcon, isMuted ? -12.0f : 12.0f);
                }
                else
                {
                    SysMicMuteIcon.Glyph = nextGlyph;
                }
                SysMicMuteIcon.Foreground = isMuted ? _brushRamCritical : _brushStatusConnectedGreen;
                _lastRenderedMicMuted = isMuted;
            }
            if (SysMicMuteBtn != null)
            {
                SysMicMuteBtn.Background = isMuted ? GetCachedBrush(0x26, 0xEF, 0x44, 0x44) : GetCachedBrush(0xFF, 0x1E, 0x20, 0x26);
                SysMicMuteBtn.BorderBrush = GetCachedBrush(0, 0, 0, 0);
                AutomationProperties.SetName(SysMicMuteBtn, isMuted ? "Unmute microphone" : "Mute microphone");
            }
        }

        private void RefreshAudioDeviceAndMicUI()
        {
            if (!IsSystemPanelVisible) return;
            try
            {
                string devName = AudioVolumeController.GetDefaultOutputDeviceName();
                if (!string.IsNullOrWhiteSpace(devName))
                {
                    _cachedAudioDeviceName = devName;
                    if (SysAudioDeviceText != null)
                    {
                        SysAudioDeviceText.Text = devName;
                    }
                }
                else if (!string.IsNullOrWhiteSpace(_cachedAudioDeviceName) && SysAudioDeviceText != null)
                {
                    SysAudioDeviceText.Text = _cachedAudioDeviceName;
                }

                if (AudioVolumeController.TryGetMicMute(out bool micMuted))
                {
                    _lastMicMuted = micMuted;
                    UpdateMicMuteVisuals(micMuted);
                }
            }
            catch { }
        }

        private bool IsBrightnessWriteInFlight()
        {
            return _brightnessCoalescer != null && _brightnessCoalescer.IsWriteInFlight;
        }

        private void QueueBrightnessWrite(int percent)
        {
            if (_brightnessCoalescer == null)
            {
                _brightnessCoalescer = new BrightnessWriteCoalescer(
                    target => BrightnessController.TrySetBrightness(_hwnd, target),
                    onWriteSucceeded: confirmed =>
                    {
                        System.Threading.Volatile.Write(ref _lastConfirmedBrightnessPercent, confirmed);
                    },
                    onWriteFailedNoPending: (_, version) =>
                    {
                        DispatcherQueue?.TryEnqueue(() =>
                        {
                            if (_brightnessCoalescer == null || _brightnessCoalescer.IsWriteInFlight || _brightnessCoalescer.LatestVersion != version)
                            {
                                return;
                            }

                            int confirmed = System.Threading.Volatile.Read(ref _lastConfirmedBrightnessPercent);
                            _lastBrightnessPercent = confirmed;
                            if (confirmed >= 0)
                            {
                                SyncBrightnessSliderUI(confirmed);
                                if (_isOsdHudActive && _activeOsdMode == "Brightness")
                                {
                                    ShowOsdHud("Brightness", confirmed, false);
                                }
                            }
                        });
                    });
            }

            _brightnessCoalescer.Enqueue(percent);
        }

        private void SysBrightnessSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
        {
            if (!_isUiInitialized || _suppressBrightnessSlider) return;
            try
            {
                int val = Math.Clamp((int)Math.Round(e.NewValue), 0, 100);
                _lastBrightnessPercent = val;
                if (SysBrightnessText != null) SysBrightnessText.Text = $"{val}%";
                QueueBrightnessWrite(val);
            }
            catch (Exception ex)
            {
                App.WriteCrashLog("SysBrightnessSlider_ValueChanged failed", ex);
            }
        }

        private void QuickAction_TaskMgr_Click(object sender, RoutedEventArgs e)
        {
            if (ExecutablePathResolver.TryResolveTaskManagerPath(out string taskMgrPath))
            {
                ProcessLauncher.TryStartShell(taskMgrPath);
            }
        }

        private void QuickAction_Sound_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(QuickAction_Sound_Click), async () =>
            {
                await Launcher.LaunchUriAsync(new Uri("ms-settings:sound"));
            });
        }

        private void QuickAction_Bluetooth_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(QuickAction_Bluetooth_Click), async () =>
            {
                await Launcher.LaunchUriAsync(new Uri("ms-settings:bluetooth"));
            });
        }

        private void QuickAction_Network_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(QuickAction_Network_Click), async () =>
            {
                await Launcher.LaunchUriAsync(new Uri("ms-settings:network"));
            });
        }

        private void QuickAction_Display_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(QuickAction_Display_Click), async () =>
            {
                await Launcher.LaunchUriAsync(new Uri("ms-settings:display"));
            });
        }

        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool LockWorkStation();

        private void QuickAction_Lock_Click(object sender, RoutedEventArgs e)
        {
            try { LockWorkStation(); } catch { }
        }

        private void OnDesktopUtilityStateChanged()
        {
            DispatcherQueue?.TryEnqueue(() =>
            {
                if (_hardwareMonitorsDisposed) return;
                SyncDesktopUtilityUi();
                UpdateCollapsedState();
            });
        }

        private void OnDesktopUtilityKeepAwakeExpired()
        {
            DispatcherQueue?.TryEnqueue(() =>
            {
                if (_hardwareMonitorsDisposed) return;
                _lastDesktopUtilityStatusMessage = "Keep Awake timer ended — normal sleep restored.";
                SyncDesktopUtilityUi();
                UpdateCollapsedState();
                ShowNotificationBanner("KEEP AWAKE", "Timer finished", "Normal Windows sleep restored.", "\uE706", "System");
            });
        }

        private void SysPinWindowBtn_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(SysPinWindowBtn_Click), () =>
            {
                var result = _desktopUtilityController.TogglePinWindow(_focusCoordinator.PreviousForegroundHwnd, _hwnd);
                _lastDesktopUtilityStatusMessage = result.Message;
                SyncDesktopUtilityUi();
                if (!result.Success && !_isExpanded)
                {
                    ShowNotificationBanner("PIN WINDOW", "Could not pin window", result.Message, "\uE718", "System");
                }
                return Task.CompletedTask;
            });
        }

        private void SysKeepAwakeBtn_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(SysKeepAwakeBtn_Click), () =>
            {
                var result = _desktopUtilityController.ToggleKeepAwake();
                _lastDesktopUtilityStatusMessage = result.Message;
                SyncDesktopUtilityUi();
                UpdateCollapsedState();
                return Task.CompletedTask;
            });
        }

        private void SysAwakePreset_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(SysAwakePreset_Click), () =>
            {
                string tag = (sender as FrameworkElement)?.Tag as string ?? "";
                KeepAwakePreset preset = tag switch
                {
                    "30m" => KeepAwakePreset.Minutes30,
                    "1h" => KeepAwakePreset.Hours1,
                    "2h" => KeepAwakePreset.Hours2,
                    _ => KeepAwakePreset.Indefinite
                };

                var result = _desktopUtilityController.EnableKeepAwakePreset(preset);
                _lastDesktopUtilityStatusMessage = result.Message;
                SyncDesktopUtilityUi();
                UpdateCollapsedState();
                return Task.CompletedTask;
            });
        }

        private void HandlePinActiveWindowHotkey()
        {
            var result = _desktopUtilityController.TogglePinWindow(_focusCoordinator.PreviousForegroundHwnd, _hwnd);
            _lastDesktopUtilityStatusMessage = result.Message;
            SyncDesktopUtilityUi();
            if (!_isExpanded)
            {
                ShowDeviceAlert(
                    result.Success ? (result.IsPinned ? "Pinned" : "Unpinned") : "Pin Failed",
                    result.Success && !string.IsNullOrWhiteSpace(result.WindowTitle) ? result.WindowTitle : result.Message,
                    "\uE718",
                    result.Success
                        ? Windows.UI.Color.FromArgb(255, 56, 189, 248)
                        : Windows.UI.Color.FromArgb(255, 248, 113, 113),
                    "System",
                    2800);
            }
        }

        private void HandleToggleKeepAwakeHotkey()
        {
            var result = _desktopUtilityController.ToggleKeepAwake();
            _lastDesktopUtilityStatusMessage = result.Message;
            SyncDesktopUtilityUi();
            UpdateCollapsedState();
            if (!_isExpanded)
            {
                bool active = _desktopUtilityController.IsKeepAwakeActive;
                ShowDeviceAlert(
                    "Keep Awake",
                    active ? "On (Indefinite)" : "Off",
                    "\uE706",
                    active
                        ? Windows.UI.Color.FromArgb(255, 251, 191, 36)
                        : Windows.UI.Color.FromArgb(255, 148, 163, 184),
                    "System",
                    2600);
            }
        }

        private void SyncDesktopUtilityUi()
        {
            if (SysPinWindowBtn == null || SysKeepAwakeBtn == null)
            {
                return;
            }

            _desktopUtilityController.PruneClosedWindows();
            IntPtr targetHwnd = _focusCoordinator.PreviousForegroundHwnd;
            bool isTargetPinned = targetHwnd != IntPtr.Zero && _desktopUtilityController.IsWindowPinned(targetHwnd);
            int pinnedCount = _desktopUtilityController.PinnedWindowCount;

            SysPinWindowBtn.IsChecked = isTargetPinned;
            SysPinWindowBtn.Background = isTargetPinned ? GetCachedBrush(0x22, 0x38, 0xBD, 0xF8) : GetCachedBrush(0xFF, 0x18, 0x1A, 0x1F);
            if (SysPinWindowText != null)
            {
                SysPinWindowText.Text = isTargetPinned
                    ? "Unpin Window"
                    : (pinnedCount > 0 ? $"Pin ({pinnedCount})" : "Pin Window");
            }
            if (SysPinWindowIcon != null)
            {
                SysPinWindowIcon.Foreground = isTargetPinned
                    ? GetCachedBrush(255, 56, 189, 248)
                    : GetCachedBrush(255, 148, 163, 184);
            }
            AutomationProperties.SetName(SysPinWindowBtn, isTargetPinned ? "Unpin active window" : "Pin active window on top");

            var awakeSnap = _desktopUtilityController.GetKeepAwakeSnapshot();
            SysKeepAwakeBtn.IsChecked = awakeSnap.IsActive;
            SysKeepAwakeBtn.Background = awakeSnap.IsActive ? GetCachedBrush(0x22, 0xF5, 0x9E, 0x0B) : GetCachedBrush(0xFF, 0x18, 0x1A, 0x1F);
            if (SysKeepAwakeText != null)
            {
                SysKeepAwakeText.Text = awakeSnap.IsActive
                    ? (string.IsNullOrWhiteSpace(awakeSnap.BadgeText) ? "Awake On" : $"Awake · {awakeSnap.BadgeText}")
                    : "Keep Awake";
            }
            if (SysKeepAwakeIcon != null)
            {
                SysKeepAwakeIcon.Foreground = awakeSnap.IsActive
                    ? GetCachedBrush(255, 251, 191, 36)
                    : GetCachedBrush(255, 148, 163, 184);
            }
            AutomationProperties.SetName(SysKeepAwakeBtn, awakeSnap.IsActive ? $"Keep Awake {awakeSnap.StatusText}. Click to turn off" : "Enable Keep Awake");

            HighlightKeepAwakePresetButton(SysAwakePresetIndefBtn, awakeSnap.IsActive && awakeSnap.Preset == KeepAwakePreset.Indefinite);
            HighlightKeepAwakePresetButton(SysAwakePreset30mBtn, awakeSnap.IsActive && awakeSnap.Preset == KeepAwakePreset.Minutes30);
            HighlightKeepAwakePresetButton(SysAwakePreset1hBtn, awakeSnap.IsActive && awakeSnap.Preset == KeepAwakePreset.Hours1);
            HighlightKeepAwakePresetButton(SysAwakePreset2hBtn, awakeSnap.IsActive && awakeSnap.Preset == KeepAwakePreset.Hours2);

            if (SysUtilityStatusText != null)
            {
                if (!string.IsNullOrWhiteSpace(_lastDesktopUtilityStatusMessage))
                {
                    SysUtilityStatusText.Text = _lastDesktopUtilityStatusMessage;
                }
                else if (awakeSnap.IsActive)
                {
                    SysUtilityStatusText.Text = $"Keep Awake {awakeSnap.StatusText}";
                }
                else if (pinnedCount > 0)
                {
                    SysUtilityStatusText.Text = pinnedCount == 1
                        ? "1 window pinned on top"
                        : $"{pinnedCount} windows pinned on top";
                }
                else
                {
                    SysUtilityStatusText.Text = "Pin keeps a window on top; Awake prevents sleep";
                }
            }
        }

        private void HighlightKeepAwakePresetButton(Button btn, bool active)
        {
            if (btn == null) return;
            btn.Background = active
                ? GetCachedBrush(0x33, 0xF5, 0x9E, 0x0B)
                : GetCachedBrush(0xFF, 0x18, 0x1A, 0x1F);
            btn.Foreground = active
                ? GetCachedBrush(0xFF, 0xFD, 0xE6, 0x8A)
                : GetCachedBrush(0xFF, 0xCB, 0xD5, 0xE1);
        }

        private void SyncActiveTimers()
        {
            if (_hardwareMonitorsDisposed) return;

            if (_systemMetricsTimer != null)
            {
                bool runMetrics = IdleTimerPolicy.ShouldRunSystemMetricsTimer(_isHidden, _isExpanded, _activeTab);
                if (runMetrics && !_systemMetricsTimer.IsEnabled) _systemMetricsTimer.Start();
                else if (!runMetrics && _systemMetricsTimer.IsEnabled) _systemMetricsTimer.Stop();
            }

            if (_mediaTimelineTimer != null)
            {
                bool runTimeline = IdleTimerPolicy.ShouldRunMediaTimelineTimer(_isHidden, _isExpanded, _activeTab, _currentSession != null, _isMediaPlaying);
                if (runTimeline && !_mediaTimelineTimer.IsEnabled) _mediaTimelineTimer.Start();
                else if (!runTimeline && _mediaTimelineTimer.IsEnabled) _mediaTimelineTimer.Stop();
            }

            if (_minuteClockTimer != null)
            {
                bool runClock = IdleTimerPolicy.ShouldRunMinuteClockTimer(_isHidden);
                if (runClock && !_minuteClockTimer.IsEnabled) ScheduleNextMinuteClockTick();
                else if (!runClock && _minuteClockTimer.IsEnabled) _minuteClockTimer.Stop();
            }

            SyncMemoryPressureMonitoring();
            SyncVoiceAndTopLineTimers();
            SyncCapsLockMonitoring();
            SyncBackgroundTrayMonitoring();
        }

        private void SyncMemoryPressureMonitoring()
        {
            if (_hardwareMonitorsDisposed || _memoryPressureMonitor == null) return;

            bool shouldMonitor = IdleTimerPolicy.ShouldMonitorLowMemory(_isHidden, _isExpanded, _activeTab, _ramAlertEnabled);
            if (shouldMonitor && !_isMemoryPressureMonitoringActive)
            {
                _isMemoryPressureMonitoringActive = true;
                _memoryPressureMonitor.Start();
            }
            else if (!shouldMonitor && _isMemoryPressureMonitoringActive)
            {
                _isMemoryPressureMonitoringActive = false;
                _memoryPressureMonitor.Stop();
            }
        }

        private void SyncCapsLockMonitoring()
        {
            if (_hardwareMonitorsDisposed) return;

            bool shouldMonitor = IdleTimerPolicy.ShouldMonitorInputStateCues(_showSystemHuds, _isHidden, _isExpanded);
            if (shouldMonitor)
            {
                if (!_isCapsLockMonitoringActive)
                {
                    SubscribeInputStateCueEvents();
                    InitializeInputStateBaselines();
                    _isCapsLockMonitoringActive = true;
                    InputStateCueMonitor.StartMonitoring();
                }
            }
            else if (_isCapsLockMonitoringActive)
            {
                _isCapsLockMonitoringActive = false;
                Interlocked.Increment(ref _passwordCheckGeneration);
                _inputCueTracker.Reset();
                InputStateCueMonitor.StopMonitoring();
            }
        }

        private void ScheduleNextMinuteClockTick()
        {
            if (_minuteClockTimer == null || _hardwareMonitorsDisposed || _isHidden) return;
            _minuteClockTimer.Stop();
            _minuteClockTimer.Interval = IdleTimerPolicy.ComputeNextMinuteDelay(DateTime.Now);
            _minuteClockTimer.Start();
        }

        private void SystemMetricsTimer_Tick(object sender, object e)
        {
            if (!IsSystemPanelVisible)
            {
                _systemMetricsTimer?.Stop();
                return;
            }

            RefreshSystemMetricsUI();
        }

        private void MediaTimelineTimer_Tick(object sender, object e)
        {
            if (!IdleTimerPolicy.ShouldRunMediaTimelineTimer(_isHidden, _isExpanded, _activeTab, _currentSession != null, _isMediaPlaying))
            {
                _mediaTimelineTimer?.Stop();
                return;
            }

            UpdateTimeline(_currentSession);
        }

        private void MinuteClockTimer_Tick(object sender, object e)
        {
            if (_isHidden)
            {
                _minuteClockTimer?.Stop();
                return;
            }

            UpdateCollapsedTimeText();

            bool refreshTaskTimes = IsTasksPanelVisible;
            string nowTimeStr = DateTime.Now.ToString("h:mm tt");
            foreach (var task in _tasksList)
            {
                if (!task.IsCompleted && !task.Notified && !string.IsNullOrEmpty(task.DueTimeText))
                {
                    if (string.Equals(task.DueTimeText, nowTimeStr, StringComparison.OrdinalIgnoreCase))
                    {
                        task.Notified = true;
                        SaveTasks();
                        ShowNotificationBanner("TASKS", "Task Reminder", task.Title, "\uE73A", "Tasks");
                    }
                }
                if (refreshTaskTimes)
                {
                    task.RefreshRelativeTime();
                }
            }

            DateTime now = DateTime.Now;
            CheckUpcomingMeetings(now);
            MaybeRefreshWindowsAppointmentsCacheAsync(now);

            if (_desktopUtilityController.IsKeepAwakeActive)
            {
                _desktopUtilityController.CheckKeepAwakeExpiration();
                if (IsSystemPanelVisible)
                {
                    SyncDesktopUtilityUi();
                }
                UpdateCollapsedState(recalculateSize: false);
            }

            ScheduleNextMinuteClockTick();
        }

        private void TryShowClipboardConfirmationChip(bool isImage)
        {
            if (!_internalAlertsEnabled || _isExpanded || _isRecordingActive || _isVoiceListeningActive || _cueCoordinator == null)
            {
                return;
            }

            if (isImage && _isScreenshotCueActive)
            {
                return;
            }

            int batchCount = _isClipboardChipActive ? _clipboardChipBatchCount + 1 : 1;

            _cueCoordinator.Submit(new EphemeralCueRequest(
                Kind: EphemeralCueKind.ClipboardChip,
                Priority: EphemeralCuePriority.ClipboardChip,
                CoalesceKey: "clipboard",
                DurationMs: 1300,
                Payload: new ClipboardChipCuePayload(isImage, batchCount),
                IsPassive: true,
                IsCritical: false,
                RequeueOnPreempt: false,
                MaxQueueAgeMs: 3000));
        }

        private void CheckUpcomingMeetings(DateTime now)
        {
            var entries = new List<ScheduledMeetingEntry>(_allCalendarEvents.Count + _cachedWindowsAppointments.Count);
            for (int i = 0; i < _allCalendarEvents.Count; i++)
            {
                var ev = _allCalendarEvents[i];
                if (ev == null || ev.Date.Date != now.Date) continue;
                entries.Add(new ScheduledMeetingEntry(
                    Id: ev.Id,
                    Date: ev.Date,
                    Title: ev.Title,
                    TimeText: ev.TimeText,
                    MeetingUrl: ev.MeetingUrl,
                    IsAllDay: string.IsNullOrWhiteSpace(ev.TimeText) ||
                              ev.TimeText.Trim().Equals("All day", StringComparison.OrdinalIgnoreCase)));
            }

            if (_cachedWindowsAppointmentsDate.Date == now.Date)
            {
                for (int i = 0; i < _cachedWindowsAppointments.Count; i++)
                {
                    entries.Add(_cachedWindowsAppointments[i]);
                }
            }

            MeetingCheckResult result = _upcomingMeetingScheduler.Evaluate(entries, now);

            bool indicatorChanged = !Equals(_activeUpcomingMeeting, result.ActiveIndicator);
            _activeUpcomingMeeting = result.ActiveIndicator;
            if (indicatorChanged)
            {
                UpdateCollapsedState();
            }

            for (int i = 0; i < result.AlertsToEmit.Count; i++)
            {
                UpcomingMeetingAlert alert = result.AlertsToEmit[i];
                string timing = alert.MinutesRemaining <= 0
                    ? "Starting now"
                    : $"Starts in {alert.MinutesRemaining} min ({alert.StartTime:HH:mm})";
                string body = alert.HasValidMeetingUrl
                    ? $"{timing} · Click to join"
                    : timing;
                string appHeader = string.IsNullOrWhiteSpace(alert.PlatformTag)
                    ? "MEETING"
                    : $"MEETING · {alert.PlatformTag.ToUpperInvariant()}";

                ShowNotificationBanner(
                    appHeader,
                    alert.Title,
                    body,
                    "\uE787",
                    targetTab: "Calendar",
                    source: NotificationSource.Internal,
                    action: NotificationBannerAction.ForMeeting(alert.MeetingUrl, alert.PlatformTag),
                    isPassive: true);
            }
        }

        private void MaybeRefreshWindowsAppointmentsCacheAsync(DateTime now)
        {
            long nowTick = Environment.TickCount64;
            bool dateChanged = _cachedWindowsAppointmentsDate.Date != now.Date;
            bool stale = (nowTick - _lastWindowsAppointmentsFetchTick) >= 300_000;
            if (_isFetchingWindowsAppointments || (!dateChanged && !stale))
            {
                return;
            }

            _isFetchingWindowsAppointments = true;
            DateTime targetDate = now.Date;

            RunUiAction(nameof(MaybeRefreshWindowsAppointmentsCacheAsync), async () =>
            {
                try
                {
                    var cached = new List<ScheduledMeetingEntry>();
                    var store = await Windows.ApplicationModel.Appointments.AppointmentManager.RequestStoreAsync(
                        Windows.ApplicationModel.Appointments.AppointmentStoreAccessType.AllCalendarsReadOnly);
                    if (store != null)
                    {
                        var appts = await store.FindAppointmentsAsync(targetDate, TimeSpan.FromDays(1));
                        foreach (var a in appts)
                        {
                            string combined = $"{a.Subject} {a.Location} {a.Details}";
                            string url = ExtractUrl(combined);
                            cached.Add(new ScheduledMeetingEntry(
                                Id: a.LocalId ?? "",
                                Date: targetDate,
                                Title: a.Subject ?? "",
                                TimeText: a.AllDay ? "All day" : a.StartTime.LocalDateTime.ToString("HH:mm"),
                                MeetingUrl: url,
                                IsAllDay: a.AllDay,
                                ExplicitStartTime: a.AllDay ? null : a.StartTime.LocalDateTime));
                        }
                    }

                    _cachedWindowsAppointments = cached;
                    _cachedWindowsAppointmentsDate = targetDate;
                    _lastWindowsAppointmentsFetchTick = Environment.TickCount64;
                    CheckUpcomingMeetings(DateTime.Now);
                }
                catch { }
                finally
                {
                    _isFetchingWindowsAppointments = false;
                }
            });
        }

        private void OnLowMemoryPressureDetected()
        {
            if (_hardwareMonitorsDisposed || _isHidden) return;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_hardwareMonitorsDisposed || _isHidden) return;
                if (IdleTimerPolicy.ShouldMonitorLowMemory(_isHidden, _isExpanded, _activeTab, _ramAlertEnabled))
                {
                    var ram = _metricsCollector.CollectRamOnly();
                    ApplyRamOnlySnapshot(ram, allowAlerts: true);
                }
            });
        }

        private void PostCollapseHygieneTimer_Tick(object sender, object e)
        {
            _postCollapseHygieneTimer?.Stop();
            if (_isHidden || _isExpanded || _isRecordingActive || _isVoiceListeningActive || _isMicTestRecording)
            {
                return;
            }

            if (_lastCollapsedTick > 0)
            {
                ReleaseHiddenClipboardThumbnails();
                ReleaseHiddenShelfThumbnails();
                ScheduleMediaArtPrune();
                MemoryOptimizer.TrimWorkingSet(triggerOptimizedGc: true, allowWorkingSetEviction: false);
                _lastCollapsedTick = 0;
            }
        }

        private void VoiceIdleUnloadTimer_Tick(object sender, object e)
        {
            _voiceIdleUnloadTimer?.Stop();
            if (_isHidden || _isExpanded || _isRecordingActive || _isVoiceListeningActive || _isMicTestRecording)
            {
                return;
            }

            long nowTick = Environment.TickCount64;
            if (_tinyAsrService != null &&
                _tinyAsrService.IsIdlePastThreshold(nowTick, TinyAsrService.DefaultIdleUnloadMs, _lastVoiceActiveTick))
            {
                if (_tinyAsrService.TryUnloadModelsIfIdle())
                {
                    MemoryOptimizer.TrimWorkingSet(triggerOptimizedGc: true, allowWorkingSetEviction: false);
                    _lastVoiceActiveTick = 0;
                }
            }
        }

        internal void StopActiveRecordingForShutdown(TimeSpan timeout)
        {
            try
            {
                _recorderTimer?.Stop();
            }
            catch
            {
                // Best-effort shutdown cleanup must never throw.
            }

            try
            {
                _recorderController?.TryStopRecordingWithTimeout(timeout);
            }
            catch
            {
                // Best-effort shutdown cleanup must never throw.
            }

            _isRecordingActive = false;
        }

        internal void RunBestEffortCrashCleanup()
        {
            try
            {
                _desktopUtilityController.Shutdown(unpinTrackedWindows: true);
                CleanupHardwareMonitors();
                _dataGuardController?.Dispose();
            }
            catch
            {
                // Best-effort crash cleanup must never throw.
            }
        }

        private void CleanupHardwareMonitors()
        {
            var (dataGuard, recorder) = CleanupHardwareMonitorsUiOnly();
            if (dataGuard == null && recorder == null) return;

            _ = Task.Run(async () =>
            {
                if (dataGuard != null)
                {
                    try { await dataGuard.DisposeAsync().ConfigureAwait(false); } catch { }
                }
                if (recorder != null)
                {
                    try { await recorder.DisposeAsync().ConfigureAwait(false); } catch { }
                }
            });
        }

        private async Task CleanupHardwareMonitorsAsync()
        {
            var (dataGuard, recorder) = CleanupHardwareMonitorsUiOnly();
            if (dataGuard != null)
            {
                try { await dataGuard.DisposeAsync(); } catch { }
            }
            if (recorder != null)
            {
                try { await recorder.DisposeAsync(); } catch { }
            }
        }

        private (DataGuardController DataGuard, ScreenRecorderController Recorder) CleanupHardwareMonitorsUiOnly()
        {
            if (!_hardwareMonitorLifecycle.TryBeginDispose()) return (null, null);

            DataGuardController dataGuardToDispose = null;
            ScreenRecorderController recorderToDispose = null;

            try { _systemMetricsTimer?.Stop(); } catch { }
            try { _mediaTimelineTimer?.Stop(); } catch { }
            try { _minuteClockTimer?.Stop(); } catch { }
            try { _postCollapseHygieneTimer?.Stop(); } catch { }
            try { _voiceIdleUnloadTimer?.Stop(); } catch { }
            try { _hoverExpandDwellTimer?.Stop(); } catch { }
            try { CancelPendingDragDwell(); } catch { }
            try { _hoverCollapseDelayTimer?.Stop(); } catch { }
            try { _moreTabsHoverCloseTimer?.Stop(); } catch { }
            try { _pomodoroTimer?.Stop(); } catch { }
            try { _appUpdateService?.Dispose(); } catch { }
            try
            {
                if (_downloadsWatcherService != null)
                {
                    _downloadsWatcherService.SnapshotChanged -= OnBrowserDownloadsSnapshotChanged;
                    _downloadsWatcherService.Dispose();
                    _downloadsWatcherService = null;
                }
            }
            catch { }
            try
            {
                if (_screenshotCueMonitor != null)
                {
                    _screenshotCueMonitor.ScreenshotDetected -= OnScreenshotFolderFileDetected;
                    _screenshotCueMonitor.Dispose();
                    _screenshotCueMonitor = null;
                }
                ClearScreenshotCueThumbnail();
            }
            catch { }
            try
            {
                if (_unifiedDownloadFeed != null)
                {
                    _unifiedDownloadFeed.StateChanged -= OnUnifiedDownloadStateChanged;
                    _unifiedDownloadFeed.Dispose();
                    _unifiedDownloadFeed = null;
                }
            }
            catch { }
            try { _micMeterTimer?.Stop(); } catch { }
            try { _voicePollTimer?.Stop(); } catch { }
            try { _topLineContrastTimer?.Stop(); } catch { }
            try { _displayChangeDebounceTimer?.Stop(); } catch { }
            try { _autocorrectSuggestionHideTimer?.Stop(); } catch { }
            UnhookNavIndicatorLayoutUpdated();
            try
            {
                if (_autocorrectHook != null)
                {
                    _autocorrectHook.Dispose();
                    _autocorrectHook = null;
                }
                if (_autocorrectEngine != null)
                {
                    _autocorrectEngine.SuggestionsChanged -= OnAutocorrectSuggestionsChanged;
                    _autocorrectEngine.LearnedDictionaryChanged -= OnAutocorrectLearnedDictionaryChanged;
                }
                if (_activeLiveTextSession != null)
                {
                    _activeLiveTextSession.Dispose();
                    _activeLiveTextSession = null;
                }
                if (_spellCheckProvider != null)
                {
                    _spellCheckProvider.Dispose();
                    _spellCheckProvider = null;
                }
            }
            catch { }
            StopDisplayAreaWatcher();
            UnregisterExpandedForegroundHook();
            UnregisterTopMostForegroundHook();
            UnregisterExpandedEscapeRawInput();
            _isTopLineContrastMonitoringActive = false;
            _topLineContrastSampleGate.Invalidate();
            UnregisterTopLineWinEventHooks();
            DisposeBackgroundTrayMonitor();
            try
            {
                if (_systemNotificationListenerSubscribed)
                {
                    _systemNotificationListenerSubscribed = false;
                    Windows.UI.Notifications.Management.UserNotificationListener.Current.NotificationChanged -= OnSystemNotificationChanged;
                }
            }
            catch { }
            try
            {
                _isMemoryPressureMonitoringActive = false;
                if (_memoryPressureMonitor != null)
                {
                    _memoryPressureMonitor.LowMemoryDetected -= OnLowMemoryPressureDetected;
                    _memoryPressureMonitor.Dispose();
                    _memoryPressureMonitor = null;
                }
            }
            catch { }
            try
            {
                if (_externalTextFocusMonitor != null)
                {
                    _externalTextFocusMonitor.FocusChanged -= OnExternalTextFocusChanged;
                    _externalTextFocusMonitor.Dispose();
                    _externalTextFocusMonitor = null;
                }
            }
            catch { }
            try { _tinyAsrService?.Dispose(); } catch { }
            try
            {
                _desktopUtilityController.StateChanged -= OnDesktopUtilityStateChanged;
                _desktopUtilityController.KeepAwakeExpired -= OnDesktopUtilityKeepAwakeExpired;
                _desktopUtilityController.Shutdown(unpinTrackedWindows: true);
            }
            catch { }
            EndHotkeyCapture(demoteFocus: false);
            try { _hotkeyCaptureHook?.Dispose(); } catch { }
            _hotkeyManager.SetRecordingSessionActive(false);
            _hotkeyManager.UnregisterAll();

            try
            {
                AudioVolumeController.VolumeChanged -= OnCoreAudioVolumeChanged;
                AudioVolumeController.MicMuteChanged -= OnCoreAudioMicMuteChanged;
                AudioVolumeController.DefaultOutputDeviceChanged -= OnCoreAudioOutputDeviceChanged;
                AudioVolumeController.AudioEndpointChanged -= OnCoreAudioEndpointChanged;
                AudioVolumeController.StopMonitoring();
            }
            catch { }

            try
            {
                _deviceAlertCoalesceVersion++;
                _deviceAlertDeduplicator.Clear();
            }
            catch { }

            try
            {
                if (_privacyMonitor != null)
                {
                    _privacyMonitor.PrivacyUsageChanged -= OnPrivacyUsageChanged;
                    _privacyMonitor.Dispose();
                    _privacyMonitor = null;
                }
            }
            catch { }

            try
            {
                BluetoothMonitor.ConnectedDevicesChanged -= OnBluetoothDevicesChanged;
                BluetoothMonitor.StopWatching();
            }
            catch { }

            try
            {
                if (_batteryStatusChangedHandler != null)
                {
                    Windows.System.Power.PowerManager.BatteryStatusChanged -= _batteryStatusChangedHandler;
                    _batteryStatusChangedHandler = null;
                }
                if (_batteryChargeChangedHandler != null)
                {
                    Windows.System.Power.PowerManager.RemainingChargePercentChanged -= _batteryChargeChangedHandler;
                    _batteryChargeChangedHandler = null;
                }
                if (_powerSupplyStatusChangedHandler != null)
                {
                    Windows.System.Power.PowerManager.PowerSupplyStatusChanged -= _powerSupplyStatusChangedHandler;
                    _powerSupplyStatusChangedHandler = null;
                }
                if (_energySaverStatusChangedHandler != null)
                {
                    Windows.System.Power.PowerManager.EnergySaverStatusChanged -= _energySaverStatusChangedHandler;
                    _energySaverStatusChangedHandler = null;
                }
            }
            catch { }

            UnregisterClipboardFormatListener();

            try
            {
                if (_clipboardContentChangedSubscribed)
                {
                    Windows.ApplicationModel.DataTransfer.Clipboard.ContentChanged -= OnClipboardContentChanged;
                    _clipboardContentChangedSubscribed = false;
                }
            }
            catch { }

            try
            {
                _wifiStatusDebouncer.Dispose();
                if (_networkStatusChangedHandler != null)
                {
                    Windows.Networking.Connectivity.NetworkInformation.NetworkStatusChanged -= _networkStatusChangedHandler;
                    _networkStatusChangedHandler = null;
                }
            }
            catch { }

            try
            {
                if (_brightnessNotifyHandle != IntPtr.Zero)
                {
                    BrightnessController.UnregisterBrightnessNotification(_brightnessNotifyHandle);
                    _brightnessNotifyHandle = IntPtr.Zero;
                }
            }
            catch { }

            try
            {
                if (_usbNotifyHandle != IntPtr.Zero)
                {
                    UsbDeviceMonitor.UnregisterUsbDeviceNotification(_usbNotifyHandle);
                    _usbNotifyHandle = IntPtr.Zero;
                }
            }
            catch { }

            try
            {
                UnsubscribeInputStateCueEvents();
                _isCapsLockMonitoringActive = false;
                Interlocked.Increment(ref _passwordCheckGeneration);
                _inputCueTracker.Reset();
                InputStateCueMonitor.StopMonitoring();
            }
            catch { }

            _nonClientInputSource = null;

            try
            {
                _cueCoordinator?.ClearAll();
                _ephemeralCueTimer?.Stop();
                CancelDataGuardRefresh();
                if (_dataGuardController != null)
                {
                    _dataGuardController.StatusChanged -= OnDataGuardStatusChanged;
                    _dataGuardController.BlockedAppDetected -= OnDataGuardBlockedAppDetected;
                    _dataGuardController.BlockedEventReceived -= OnDataGuardBlockedEventReceived;
                    dataGuardToDispose = _dataGuardController;
                    _dataGuardController = null;
                }
            }
            catch { }

            try
            {
                CancelCapturableWindowsRefresh();
                _recorderTimer?.Stop();
                _cameraOverlayCoordinator.InvalidateAndDispose();
                try { _activeColorPickerSession?.Dispose(); } catch { }
                _activeColorPickerSession = null;
                if (_recorderController != null)
                {
                    recorderToDispose = _recorderController;
                    _recorderController = null;
                }
                _isRecordingActive = false;
                _isStoppingRecording = false;
                if (_hwnd != IntPtr.Zero)
                {
                    ScreenRecorderController.SetExcludeFromCapture(_hwnd, false);
                }
            }
            catch { }

            try
            {
                _voicePollTimer?.Stop();
                _topLineContrastTimer?.Stop();
                _micMeterTimer?.Stop();
                PlaySoundFile(null, IntPtr.Zero, 0);
                _voiceSessionGeneration++;
                _pendingVoiceStopTask = null;
                _tinyAsrService?.Dispose();
                _tinyAsrService = null;
                _isVoiceListeningActive = false;
                _isMicTestRecording = false;
            }
            catch { }

            if (_hwnd != IntPtr.Zero)
            {
                _hotkeyManager.UnregisterAll();
                try
                {
                    if (_subclassProc != null)
                    {
                        RemoveWindowSubclass(_hwnd, _subclassProc, 1);
                    }
                }
                catch { }
            }

            return (dataGuardToDispose, recorderToDispose);
        }

        // ====================================================================
        // 6. MEDIA / SPOTIFY MODULE (CIRCULAR ALBUM ART IN COLLAPSED PILL)
        // ====================================================================
        private void SetupMediaSync()
        {
            RunUiAction(nameof(SetupMediaSync), async () =>
            {
                _smtcManager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
                if (_smtcManager != null)
                {
                    _smtcManager.CurrentSessionChanged += SmtcManager_CurrentSessionChanged;
                    AttachSession(_smtcManager.GetCurrentSession());
                }
            });
        }

        private void SmtcManager_CurrentSessionChanged(GlobalSystemMediaTransportControlsSessionManager sender, CurrentSessionChangedEventArgs args)
        {
            DispatcherQueue.TryEnqueue(() => AttachSession(sender.GetCurrentSession()));
        }

        private void CurrentSession_MediaPropertiesChanged(GlobalSystemMediaTransportControlsSession sender, MediaPropertiesChangedEventArgs args)
        {
            DispatcherQueue.TryEnqueue(() => { if (sender == _currentSession) UpdateMedia(sender); });
        }

        private void CurrentSession_PlaybackInfoChanged(GlobalSystemMediaTransportControlsSession sender, PlaybackInfoChangedEventArgs args)
        {
            DispatcherQueue.TryEnqueue(() => { if (sender == _currentSession) UpdateMedia(sender); });
        }

        private void CurrentSession_TimelinePropertiesChanged(GlobalSystemMediaTransportControlsSession sender, TimelinePropertiesChangedEventArgs args)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (sender == _currentSession && IsMediaPanelVisible) UpdateTimeline(sender);
            });
        }

        private void AttachSession(GlobalSystemMediaTransportControlsSession session)
        {
            if (ReferenceEquals(session, _currentSession) && session != null)
            {
                return;
            }

            if (_currentSession != null)
            {
                try
                {
                    _currentSession.MediaPropertiesChanged -= CurrentSession_MediaPropertiesChanged;
                    _currentSession.PlaybackInfoChanged -= CurrentSession_PlaybackInfoChanged;
                    _currentSession.TimelinePropertiesChanged -= CurrentSession_TimelinePropertiesChanged;
                }
                catch { }
            }

            _currentSession = session;
            _loadedArtTrackKey = "";

            if (session != null)
            {
                session.MediaPropertiesChanged += CurrentSession_MediaPropertiesChanged;
                session.PlaybackInfoChanged += CurrentSession_PlaybackInfoChanged;
                session.TimelinePropertiesChanged += CurrentSession_TimelinePropertiesChanged;
            }
            UpdateMedia(session);
            if (IsMediaPanelVisible)
            {
                UpdateTimeline(session);
            }
        }

        private void UpdateMedia(GlobalSystemMediaTransportControlsSession session)
        {
            RunUiAction(nameof(UpdateMedia), async () =>
            {
                int updateVersion = ++_mediaUpdateVersion;

                if (session == null)
                {
                    _isMediaActive = false;
                    _isMediaPlaying = false;
                    _loadedArtTrackKey = "";
                    CollapsedTrackTitle.Text = "";
                    CollapsedAlbumArtBrush.ImageSource = null;
                    CollapsedAlbumArtEllipse.Visibility = Visibility.Collapsed;
                    if (MediaPlayPauseBtn != null)
                    {
                        MediaPlayPauseBtn.Glyph = "\uF5B0";
                        AutomationHelper.UpdateMediaPlayPauseButton(MediaPlayPauseBtn, false);
                    }
                    if (MediaShuffleBtn != null)
                    {
                        MediaShuffleBtn.IsChecked = false;
                        MediaShuffleBtn.GlyphForeground = GetCachedBrush(255, 148, 163, 184);
                        AutomationHelper.UpdateMediaShuffleButton(MediaShuffleBtn, false);
                    }
                    if (MediaRepeatBtn != null)
                    {
                        MediaRepeatBtn.IsChecked = false;
                        MediaRepeatBtn.GlyphForeground = GetCachedBrush(255, 148, 163, 184);
                        AutomationHelper.UpdateMediaRepeatButton(MediaRepeatBtn, Windows.Media.MediaPlaybackAutoRepeatMode.None);
                    }
                    ApplyIdleMediaFallback();
                    UpdatePreferredMusicAppButtonVisibility();
                    UpdateCollapsedState();
                    SyncAudioWaveformState();
                    return;
                }

                try
                {
                    var info = await session.TryGetMediaPropertiesAsync();
                    if (updateVersion != _mediaUpdateVersion || session != _currentSession) return;

                    var playbackInfo = session.GetPlaybackInfo();
                    string appName = GetFriendlyMediaAppName(session.SourceAppUserModelId);

                    string title = info != null && !string.IsNullOrWhiteSpace(info.Title) ? info.Title : "Unknown Track";
                    string artist = info != null && !string.IsNullOrWhiteSpace(info.Artist) ? info.Artist : "Unknown Artist";

                    MediaTitleText.Text = title;
                    MediaArtistText.Text = artist;
                    CollapsedTrackTitle.Text = title;

                    if (playbackInfo != null)
                    {
                        var status = playbackInfo.PlaybackStatus;
                        _isMediaPlaying = status == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                        _isMediaActive = _isMediaPlaying || status == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused;

                        MediaPlayPauseBtn.Glyph = _isMediaPlaying ? "\uE769" : "\uF5B0";
                        AutomationHelper.UpdateMediaPlayPauseButton(MediaPlayPauseBtn, _isMediaPlaying);

                        MediaSourceStatusText.Text = appName;
                        MediaSourceStatusText.Visibility = Visibility.Visible;
                        MediaSourceDot.Visibility = Visibility.Visible;
                        MediaSourceDot.Foreground = _isMediaPlaying
                            ? GetCachedBrush(255, 29, 185, 84)
                            : GetCachedBrush(255, 100, 116, 139);

                        bool shuffle = playbackInfo.IsShuffleActive ?? false;
                        MediaShuffleBtn.IsChecked = shuffle;
                        MediaShuffleBtn.GlyphForeground = shuffle
                            ? GetCachedBrush(255, 29, 185, 84)
                            : GetCachedBrush(255, 148, 163, 184);
                        AutomationHelper.UpdateMediaShuffleButton(MediaShuffleBtn, shuffle);

                        var repeat = playbackInfo.AutoRepeatMode ?? Windows.Media.MediaPlaybackAutoRepeatMode.None;
                        MediaRepeatBtn.IsChecked = AccessibleStateFormatter.GetMediaRepeatToggleState((int)repeat);
                        MediaRepeatBtn.GlyphForeground = repeat != Windows.Media.MediaPlaybackAutoRepeatMode.None
                            ? GetCachedBrush(255, 29, 185, 84)
                            : GetCachedBrush(255, 148, 163, 184);
                        AutomationHelper.UpdateMediaRepeatButton(MediaRepeatBtn, repeat);
                    }
                    else
                    {
                        _isMediaActive = false;
                        _isMediaPlaying = false;
                        MediaPlayPauseBtn.Glyph = "\uF5B0";
                        AutomationHelper.UpdateMediaPlayPauseButton(MediaPlayPauseBtn, false);
                        MediaSourceStatusText.Text = appName;
                        MediaSourceStatusText.Visibility = Visibility.Visible;
                        MediaSourceDot.Visibility = Visibility.Collapsed;
                    }

                    UpdatePreferredMusicAppButtonVisibility();
                    SyncAudioWaveformState();

                    string trackKey = $"{title}|{artist}";
                    bool trackChanged = !string.Equals(_lastMediaTrackKey, trackKey, StringComparison.Ordinal);
                    if (_isMediaPlaying && !string.IsNullOrEmpty(_lastMediaTrackKey) && trackChanged && !_isExpanded)
                    {
                        ShowNotificationBanner("NOW PLAYING", title, artist, "\uE189", "Media");
                    }
                    if (_isMediaActive) _lastMediaTrackKey = trackKey;
                    if (trackChanged && _isExpanded && _activeTab == "Media")
                    {
                        RefreshMediaHistoryUI(recalculateSize: false);
                    }

                    UpdateCollapsedState();

                    if (trackKey == _loadedArtTrackKey && AlbumArtImage.Source != null)
                    {
                        return;
                    }

                    string cachedThumbPath = "";
                    if (info?.Thumbnail != null)
                    {
                        using var stream = await info.Thumbnail.OpenReadAsync();
                        if (updateVersion != _mediaUpdateVersion || session != _currentSession) return;

                        var bmp = new BitmapImage
                        {
                            DecodePixelWidth = 72,
                            DecodePixelType = DecodePixelType.Logical
                        };
                        await bmp.SetSourceAsync(stream);
                        if (updateVersion != _mediaUpdateVersion || session != _currentSession) return;

                        AlbumArtImage.Source = bmp;
                        AutomationHelper.UpdateAlbumArt(AlbumArtImage, title, artist);
                        CollapsedAlbumArtBrush.ImageSource = bmp;
                        CollapsedAlbumArtEllipse.Visibility = Visibility.Visible;
                        _loadedArtTrackKey = trackKey;

                        bool isDedicatedMusic = IsDedicatedMusicApp(session.SourceAppUserModelId, appName);
                        try
                        {
                            if (isDedicatedMusic && !string.IsNullOrEmpty(_mediaArtDir) && title != "Unknown Track")
                            {
                                Directory.CreateDirectory(_mediaArtDir);
                                string safeHash = Math.Abs(trackKey.GetHashCode()).ToString("X8");
                                cachedThumbPath = Path.Combine(_mediaArtDir, $"{safeHash}.img");
                                _activeMediaArtPath = cachedThumbPath;
                                if (!File.Exists(cachedThumbPath))
                                {
                                    stream.Seek(0);
                                    using (var netStream = stream.AsStreamForRead())
                                    using (var fs = File.Create(cachedThumbPath))
                                    {
                                        await netStream.CopyToAsync(fs);
                                    }
                                    ScheduleMediaArtPrune(cachedThumbPath);
                                    if (updateVersion != _mediaUpdateVersion || session != _currentSession) return;
                                }
                            }
                        }
                        catch { cachedThumbPath = ""; }
                    }
                    else
                    {
                        _loadedArtTrackKey = "";
                        _activeMediaArtPath = "";
                        AlbumArtImage.Source = null;
                        AutomationHelper.UpdateAlbumArt(AlbumArtImage, null, null);
                        CollapsedAlbumArtBrush.ImageSource = null;
                        CollapsedAlbumArtEllipse.Visibility = Visibility.Collapsed;
                    }

                    if (_isMediaActive && title != "Unknown Track" && IsDedicatedMusicApp(session.SourceAppUserModelId, appName))
                    {
                        RecordMediaHistory(title, artist, appName, cachedThumbPath);
                    }
                }
                catch
                {
                    if (updateVersion == _mediaUpdateVersion)
                    {
                        UpdateCollapsedState();
                    }
                }
            });
        }

        private void ScheduleMediaArtPrune(string activeFilePath = null)
        {
            string artDir = _mediaArtDir;
            if (string.IsNullOrWhiteSpace(artDir))
            {
                return;
            }

            if (Interlocked.Exchange(ref _mediaArtPruneInFlight, 1) != 0)
            {
                return;
            }

            string protectedPath = string.IsNullOrWhiteSpace(activeFilePath) ? _activeMediaArtPath : activeFilePath;
            _ = Task.Run(() =>
            {
                try
                {
                    IdleMemoryHygiene.PruneMediaArtDirectory(artDir, protectedPath);
                }
                catch { }
                finally
                {
                    Volatile.Write(ref _mediaArtPruneInFlight, 0);
                }
            });
        }

        private bool IsDedicatedMusicApp(string appId, string friendlyName)
        {
            string idLower = (appId ?? "").ToLowerInvariant();
            string nameLower = (friendlyName ?? "").ToLowerInvariant();

            // Explicitly exclude web browsers so random X/Facebook/Instagram/website audio never enters history
            if (idLower.Contains("chrome") || idLower.Contains("msedge") || idLower.Contains("firefox") ||
                idLower.Contains("brave") || idLower.Contains("opera") || idLower.Contains("vivaldi") ||
                idLower.Contains("waterfox") || idLower.Contains("arc.exe") ||
                nameLower == "chrome" || nameLower == "edge" || nameLower == "firefox" || nameLower == "brave")
            {
                return false;
            }

            // Whitelist dedicated music players
            return nameLower == "spotify" ||
                   nameLower == "apple music" ||
                   nameLower == "youtube music" ||
                   nameLower == "vlc" ||
                   nameLower == "foobar2000" ||
                   nameLower == "tidal" ||
                   nameLower == "deezer" ||
                   nameLower == "amazon music" ||
                   nameLower == "musicbee" ||
                   nameLower == "aimp" ||
                   nameLower == "winamp" ||
                   nameLower == "media player" ||
                   idLower.Contains("spotify") ||
                   idLower.Contains("applemusic") ||
                   idLower.Contains("itunes") ||
                   idLower.Contains("zunemusic") ||
                   idLower.Contains("tidal") ||
                   idLower.Contains("deezer") ||
                   idLower.Contains("amazonmusic") ||
                   idLower.Contains("musicbee") ||
                   idLower.Contains("foobar") ||
                   idLower.Contains("vlc");
        }

        private string GetFriendlyMediaAppName(string appId)
        {
            if (string.IsNullOrWhiteSpace(appId)) return "Media";
            string lower = appId.ToLowerInvariant();
            if (lower.Contains("spotify")) return "Spotify";
            if (lower.Contains("applemusic") || lower.Contains("itunes") || lower.Contains("music.ui")) return "Apple Music";
            if (lower.Contains("youtubemusic") || lower.Contains("youtube music")) return "YouTube Music";
            if (lower.Contains("soundcloud")) return "SoundCloud";
            if (lower.Contains("chrome")) return "Chrome";
            if (lower.Contains("msedge") || lower.Contains("microsoftedge") || lower.Contains("edge")) return "Edge";
            if (lower.Contains("firefox") || lower.Contains("308046b0af4a39cb")) return "Firefox";
            if (lower.Contains("brave")) return "Brave";
            if (lower.Contains("opera")) return "Opera";
            if (lower.Contains("vivaldi")) return "Vivaldi";
            if (lower.Contains("arc.exe") || lower.Contains("thebrowser.arc")) return "Arc";
            if (lower.Contains("vlc")) return "VLC";
            if (lower.Contains("foobar")) return "foobar2000";
            if (lower.Contains("tidal")) return "TIDAL";
            if (lower.Contains("deezer")) return "Deezer";
            if (lower.Contains("amazonmusic")) return "Amazon Music";
            if (lower.Contains("musicbee")) return "MusicBee";
            if (lower.Contains("aimp")) return "AIMP";
            if (lower.Contains("winamp")) return "Winamp";
            if (lower.Contains("zunemusic") || lower.Contains("wmplayer") || lower.Contains("mediaplayer")) return "Media Player";
            if (lower.Contains("zunevideo")) return "Movies & TV";
            if (lower.Contains("potplayer")) return "PotPlayer";
            if (lower.Contains("mpc-hc") || lower.Contains("mpc-be")) return "MPC";
            if (lower.Contains("mpv")) return "mpv";
            if (lower.Contains("discord")) return "Discord";
            if (lower.Contains("telegram")) return "Telegram";
            if (lower.Contains("whatsapp")) return "WhatsApp";
            if (lower.Contains("plex")) return "Plex";
            if (lower.Contains("jellyfin")) return "Jellyfin";
            if (lower.Contains("netflix")) return "Netflix";
            if (lower.Contains("primevideo")) return "Prime Video";

            int bang = appId.IndexOf('!');
            string clean = bang > 0 ? appId.Substring(0, bang) : appId;
            clean = Path.GetFileNameWithoutExtension(clean);
            int underscore = clean.IndexOf('_');
            if (underscore > 0 && clean.Length - underscore >= 10)
            {
                clean = clean.Substring(0, underscore);
            }
            int lastDot = clean.LastIndexOf('.');
            if (lastDot >= 0 && lastDot < clean.Length - 1)
            {
                clean = clean.Substring(lastDot + 1);
            }
            return string.IsNullOrWhiteSpace(clean) ? "Media" : clean;
        }

        private void UpdatePreferredMusicAppButtonVisibility()
        {
            if (PreferredMusicAppBtn == null) return;
            // Keep source name ONLY on the left when media is active or when the left source label already names the app.
            bool hideForActiveMedia = _currentSession != null || _isMediaActive;
            bool leftLabelPopulated = !string.IsNullOrWhiteSpace(MediaSourceStatusText?.Text);
            if (hideForActiveMedia)
            {
                PreferredMusicAppBtn.Visibility = Visibility.Collapsed;
            }
            else
            {
                PreferredMusicAppBtn.Visibility = Visibility.Visible;
                if (PreferredMusicAppText != null)
                {
                    PreferredMusicAppText.Text = _preferredMusicApp;
                    PreferredMusicAppText.Visibility = leftLabelPopulated ? Visibility.Collapsed : Visibility.Visible;
                }
            }
        }

        private async Task LoadMediaHistoryAsync()
        {
            List<MediaHistoryItem> filtered = null;
            try
            {
                if (!string.IsNullOrEmpty(_mediaHistoryPath))
                {
                    var items = await _jsonStore.ReadAsync(_mediaHistoryPath, IslandOSJsonContext.Default.ListMediaHistoryItem);
                    if (items != null)
                    {
                        filtered = items.Where(i => IsDedicatedMusicApp("", i.AppName)).Take(8).ToList();
                    }
                }
            }
            catch { }

            await EnqueueOnUiThreadAsync(() =>
            {
                if (filtered != null)
                {
                    if (!_mediaHistoryModifiedByUser)
                    {
                        _mediaHistory.Clear();
                        _mediaHistory.AddRange(filtered);
                    }
                    else
                    {
                        foreach (var item in filtered)
                        {
                            if (_mediaHistory.Count >= 8) break;
                            bool exists = _mediaHistory.Any(x =>
                                string.Equals(x.Title, item.Title, StringComparison.OrdinalIgnoreCase) &&
                                string.Equals(x.Artist, item.Artist, StringComparison.OrdinalIgnoreCase));
                            if (!exists)
                            {
                                _mediaHistory.Add(item);
                            }
                        }
                    }
                }

                RefreshMediaHistoryUI();
                if (_currentSession == null)
                {
                    ApplyIdleMediaFallback();
                }
            });
        }

        private void SaveMediaHistory()
        {
            try
            {
                if (!string.IsNullOrEmpty(_mediaHistoryPath))
                {
                    _mediaHistoryModifiedByUser = true;
                    var snapshot = _mediaHistory.Select(m => new MediaHistoryItem
                    {
                        Title = m.Title,
                        Artist = m.Artist,
                        AppName = m.AppName,
                        ThumbnailPath = m.ThumbnailPath,
                        PlayedAtUtc = m.PlayedAtUtc
                    }).ToList();
                    _jsonStore.ScheduleSave(_mediaHistoryPath, snapshot, IslandOSJsonContext.Default.ListMediaHistoryItem);
                }
            }
            catch { }
        }

        private void RecordMediaHistory(string title, string artist, string appName, string thumbnailPath)
        {
            if (!_storeHydration.IsHydrated(SecondaryStoreKind.MediaHistory))
            {
                _ = RecordMediaHistoryAfterHydrationAsync(title, artist, appName, thumbnailPath);
                return;
            }

            RecordMediaHistoryCore(title, artist, appName, thumbnailPath);
        }

        private async Task RecordMediaHistoryAfterHydrationAsync(string title, string artist, string appName, string thumbnailPath)
        {
            try
            {
                await EnsureMediaHistoryStoreHydratedAsync();
                await EnqueueOnUiThreadAsync(() => RecordMediaHistoryCore(title, artist, appName, thumbnailPath));
            }
            catch { }
        }

        private void RecordMediaHistoryCore(string title, string artist, string appName, string thumbnailPath)
        {
            try
            {
                string resolvedAppName = string.IsNullOrWhiteSpace(appName) ? _preferredMusicApp : appName;
                var existing = _mediaHistory.FirstOrDefault(x =>
                    string.Equals(x.Title, title, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(x.Artist, artist, StringComparison.OrdinalIgnoreCase));

                string thumbToKeep = !string.IsNullOrEmpty(thumbnailPath) ? thumbnailPath : (existing?.ThumbnailPath ?? "");
                if (_mediaHistory.Count > 0)
                {
                    var top = _mediaHistory[0];
                    if (string.Equals(top.Title, title, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(top.Artist, artist, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(top.AppName, resolvedAppName, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(top.ThumbnailPath ?? "", thumbToKeep, StringComparison.OrdinalIgnoreCase))
                    {
                        return;
                    }
                }

                if (existing != null) _mediaHistory.Remove(existing);

                _mediaHistory.Insert(0, new MediaHistoryItem
                {
                    Title = title,
                    Artist = artist,
                    AppName = resolvedAppName,
                    ThumbnailPath = thumbToKeep,
                    PlayedAtUtc = DateTime.UtcNow
                });

                if (_mediaHistory.Count > 8)
                {
                    _mediaHistory.RemoveRange(8, _mediaHistory.Count - 8);
                }

                SaveMediaHistory();
                RefreshMediaHistoryUI();
            }
            catch { }
        }

        private void ApplyIdleMediaFallback()
        {
            if (MediaTitleText == null || MediaArtistText == null || MediaSourceStatusText == null || MediaSourceDot == null || AlbumArtImage == null)
            {
                return;
            }
            try
            {
                if (_mediaHistory.Count > 0)
                {
                    var last = _mediaHistory[0];
                    MediaTitleText.Text = last.Title;
                    MediaArtistText.Text = last.Artist;
                    MediaSourceStatusText.Text = last.AppName;
                    MediaSourceDot.Visibility = Visibility.Collapsed;

                    if (!string.IsNullOrEmpty(last.ThumbnailPath) && File.Exists(last.ThumbnailPath))
                    {
                        var bmp = new BitmapImage
                        {
                            DecodePixelWidth = 72,
                            DecodePixelType = DecodePixelType.Logical
                        };
                        bmp.UriSource = new Uri(last.ThumbnailPath);
                        AlbumArtImage.Source = bmp;
                        AutomationHelper.UpdateAlbumArt(AlbumArtImage, last.Title, last.Artist);
                    }
                    else
                    {
                        AlbumArtImage.Source = null;
                        AutomationHelper.UpdateAlbumArt(AlbumArtImage, null, null);
                    }
                }
                else
                {
                    MediaTitleText.Text = "No Track";
                    MediaArtistText.Text = "";
                    MediaSourceStatusText.Text = "";
                    MediaSourceDot.Visibility = Visibility.Collapsed;
                    AlbumArtImage.Source = null;
                    AutomationHelper.UpdateAlbumArt(AlbumArtImage, null, null);
                }
                UpdatePreferredMusicAppButtonVisibility();
            }
            catch { }
        }

        private void RefreshMediaHistoryUI(bool recalculateSize = true)
        {
            if (MediaHistoryPanel == null || MediaHistorySection == null) return;
            if (!(_isExpanded && _activeTab == "Media"))
            {
                _mediaHistoryUiDirty = true;
                return;
            }
            _mediaHistoryUiDirty = false;
            int renderGeneration = ++_mediaHistoryRenderGeneration;
            try
            {
                MediaHistoryPanel.Children.Clear();
                string shownTitle = MediaTitleText?.Text ?? "";
                string shownArtist = MediaArtistText?.Text ?? "";
                string activeAppLabel = MediaSourceStatusText?.Text ?? "";

                var items = _mediaHistory
                    .Where(x => !(string.Equals(x.Title, shownTitle, StringComparison.OrdinalIgnoreCase) &&
                                  string.Equals(x.Artist, shownArtist, StringComparison.OrdinalIgnoreCase)))
                    .Take(1)
                    .ToList();
                if (items.Count == 0)
                {
                    MediaHistorySection.Visibility = Visibility.Collapsed;
                    return;
                }

                MediaHistorySection.Visibility = Visibility.Visible;
                List<(Border ArtBorder, string ThumbnailPath)> pendingThumbnails = null;
                for (int i = 0; i < items.Count; i++)
                {
                    var item = items[i];
                    bool isMostRecent = (i == 0);

                    var rowGrid = new Grid { ColumnSpacing = 8 };
                    rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                    var artBorder = new Border
                    {
                        Width = 28,
                        Height = 28,
                        CornerRadius = new CornerRadius(7),
                        Background = GetCachedBrush(255, 22, 27, 38)
                    };
                    var fallbackIcon = new FontIcon
                    {
                        Glyph = "\uE189",
                        FontSize = 12,
                        Foreground = GetCachedBrush(255, 29, 185, 84),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    AutomationHelper.SetDecorative(fallbackIcon);
                    artBorder.Child = fallbackIcon;

                    if (!string.IsNullOrEmpty(item.ThumbnailPath))
                    {
                        pendingThumbnails ??= new List<(Border ArtBorder, string ThumbnailPath)>(items.Count);
                        pendingThumbnails.Add((artBorder, item.ThumbnailPath));
                    }
                    Grid.SetColumn(artBorder, 0);
                    rowGrid.Children.Add(artBorder);

                    bool showAppSuffix = !string.IsNullOrWhiteSpace(item.AppName) &&
                        !string.Equals(item.AppName, activeAppLabel, StringComparison.OrdinalIgnoreCase);
                    string subtitleText = showAppSuffix
                        ? (string.IsNullOrWhiteSpace(item.Artist) ? item.AppName : $"{item.Artist} • {item.AppName}")
                        : (item.Artist ?? "");

                    var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 0 };
                    textStack.Children.Add(new TextBlock
                    {
                        Text = item.Title,
                        Foreground = GetCachedBrush(255, 241, 245, 249),
                        FontSize = 11.5,
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        MaxLines = 1
                    });
                    textStack.Children.Add(new TextBlock
                    {
                        Text = subtitleText,
                        Foreground = GetCachedBrush(255, 148, 163, 184),
                        FontSize = 10,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        MaxLines = 1
                    });
                    Grid.SetColumn(textStack, 1);
                    rowGrid.Children.Add(textStack);

                    var playIcon = new FontIcon
                    {
                        Glyph = "\uF5B0",
                        FontSize = 11,
                        Foreground = new SolidColorBrush(isMostRecent
                            ? Windows.UI.Color.FromArgb(255, 29, 185, 84)
                            : Windows.UI.Color.FromArgb(255, 148, 163, 184)),
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    AutomationHelper.SetDecorative(playIcon);
                    Grid.SetColumn(playIcon, 2);
                    rowGrid.Children.Add(playIcon);

                    var rowButton = new Button
                    {
                        Style = Application.Current.Resources["IslandCardButtonStyle"] as Style,
                        Background = GetCachedBrush(18, 255, 255, 255),
                        CornerRadius = new CornerRadius(8),
                        Padding = new Thickness(7, 5, 10, 5),
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        HorizontalContentAlignment = HorizontalAlignment.Stretch,
                        Content = rowGrid
                    };
                    IslandStyling.SetSkipDepthStyling(rowButton, true);
                    string trackLabel = string.IsNullOrWhiteSpace(item.Artist)
                        ? (item.Title ?? "Play track")
                        : $"{item.Title} by {item.Artist}";
                    AutomationProperties.SetName(rowButton, trackLabel);

                    var capturedItem = item;
                    bool capturedIsTop = isMostRecent;
                    rowButton.PointerEntered += (s, ev) =>
                    {
                        rowButton.Background = GetCachedBrush(34, 29, 185, 84);
                    };
                    rowButton.PointerExited += (s, ev) =>
                    {
                        rowButton.Background = GetCachedBrush(18, 255, 255, 255);
                    };
                    rowButton.Click += (s, ev) => RunUiAction("MediaHistoryRow_Click", async () =>
                    {
                        if (capturedIsTop && _currentSession != null)
                        {
                            try { await _currentSession.TryPlayAsync(); } catch { }
                        }
                        else if (capturedIsTop)
                        {
                            await LaunchAndPlayPreferredMusicAppAsync(targetAppOverride: capturedItem.AppName);
                        }
                        else
                        {
                            string query = $"{capturedItem.Title} {capturedItem.Artist}".Trim();
                            await LaunchAndPlayPreferredMusicAppAsync(searchQuery: query, targetAppOverride: capturedItem.AppName);
                        }
                    });

                    MediaHistoryPanel.Children.Add(rowButton);
                }

                if (recalculateSize && _isExpanded && _activeTab == "Media")
                {
                    RecalculateTargetSize();
                }

                if (pendingThumbnails != null && pendingThumbnails.Count > 0)
                {
                    HydrateMediaHistoryThumbnailsAsync(renderGeneration, pendingThumbnails);
                }
            }
            catch { }
        }

        private void HydrateMediaHistoryThumbnailsAsync(
            int renderGeneration,
            List<(Border ArtBorder, string ThumbnailPath)> pendingThumbnails)
        {
            var pathsToCheck = new string[pendingThumbnails.Count];
            for (int i = 0; i < pendingThumbnails.Count; i++)
            {
                pathsToCheck[i] = pendingThumbnails[i].ThumbnailPath;
            }

            _ = Task.Run(() =>
            {
                var existsFlags = new bool[pathsToCheck.Length];
                bool anyExists = false;
                for (int i = 0; i < pathsToCheck.Length; i++)
                {
                    try
                    {
                        if (File.Exists(pathsToCheck[i]))
                        {
                            existsFlags[i] = true;
                            anyExists = true;
                        }
                    }
                    catch
                    {
                        existsFlags[i] = false;
                    }
                }

                if (!anyExists) return;

                DispatcherQueue?.TryEnqueue(() =>
                {
                    if (renderGeneration != _mediaHistoryRenderGeneration)
                    {
                        return;
                    }

                    if (!_isExpanded || _activeTab != "Media")
                    {
                        _mediaHistoryUiDirty = true;
                        return;
                    }

                    for (int i = 0; i < pendingThumbnails.Count; i++)
                    {
                        if (!existsFlags[i]) continue;
                        try
                        {
                            var (artBorder, thumbPath) = pendingThumbnails[i];
                            var bmp = new BitmapImage
                            {
                                DecodePixelWidth = 28,
                                DecodePixelType = DecodePixelType.Logical
                            };
                            bmp.UriSource = new Uri(thumbPath);
                            var thumbImage = new Image
                            {
                                Source = bmp,
                                Stretch = Stretch.UniformToFill
                            };
                            AutomationHelper.SetDecorative(thumbImage);
                            artBorder.Child = thumbImage;
                        }
                        catch { }
                    }
                });
            });
        }

        private void PreferredMusicApp_Click(object sender, RoutedEventArgs e)
        {
            string[] apps = { "Spotify", "YouTube Music", "Apple Music", "VLC" };
            int idx = Array.IndexOf(apps, _preferredMusicApp);
            _preferredMusicApp = apps[(idx + 1) % apps.Length];
            if (PreferredMusicAppText != null) PreferredMusicAppText.Text = _preferredMusicApp;
            SaveSettings();
            if (_currentSession == null) ApplyIdleMediaFallback();
            UpdatePreferredMusicAppButtonVisibility();
        }

        private async Task LaunchAndPlayPreferredMusicAppAsync(string searchQuery = null, string targetAppOverride = null)
        {
            if (_isLaunchingMusicApp) return;
            _isLaunchingMusicApp = true;
            try
            {
                string app = !string.IsNullOrWhiteSpace(targetAppOverride) &&
                             (targetAppOverride == "Spotify" || targetAppOverride == "Apple Music" || targetAppOverride == "YouTube Music" || targetAppOverride == "VLC")
                    ? targetAppOverride
                    : _preferredMusicApp;

                if (MediaSourceStatusText != null) MediaSourceStatusText.Text = app;
                if (MediaSourceDot != null)
                {
                    MediaSourceDot.Visibility = Visibility.Visible;
                    MediaSourceDot.Foreground = GetCachedBrush(255, 56, 189, 248);
                }

                bool launched = false;
                if (app == "Spotify")
                {
                    if (!string.IsNullOrWhiteSpace(searchQuery))
                    {
                        string uri = "spotify:search:" + Uri.EscapeDataString(searchQuery);
                        launched = ProcessLauncher.TryStartShell(uri);
                    }
                    else
                    {
                        string localSpotify = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Spotify", "Spotify.exe");
                        if (File.Exists(localSpotify))
                        {
                            launched = ProcessLauncher.TryStartShell(localSpotify);
                        }
                        if (!launched)
                        {
                            launched = ProcessLauncher.TryStartShell("spotify:");
                        }
                    }
                }
                else if (app == "YouTube Music")
                {
                    string url = !string.IsNullOrWhiteSpace(searchQuery)
                        ? "https://music.youtube.com/search?q=" + Uri.EscapeDataString(searchQuery)
                        : "https://music.youtube.com";
                    launched = ProcessLauncher.TryStartShell(url);
                }
                else if (app == "Apple Music")
                {
                    launched = ProcessLauncher.TryStartShell("music:");
                }
                else if (app == "VLC")
                {
                    if (ExecutablePathResolver.TryResolveVlcPath(out string vlcPath))
                    {
                        launched = ProcessLauncher.TryStart(new ProcessStartInfo
                        {
                            FileName = vlcPath,
                            UseShellExecute = false
                        });
                    }
                }

                // Wait for SMTC session to attach and automatically trigger playback
                if (string.IsNullOrWhiteSpace(searchQuery))
                {
                    bool played = false;
                    for (int attempt = 0; attempt < 16; attempt++)
                    {
                        await Task.Delay(450);
                        try
                        {
                            var sess = _smtcManager?.GetCurrentSession();
                            if (sess != null)
                            {
                                if (sess != _currentSession) AttachSession(sess);
                                var pb = sess.GetPlaybackInfo();
                                if (pb?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                                {
                                    played = true;
                                    break;
                                }
                                bool ok = await sess.TryPlayAsync();
                                if (ok)
                                {
                                    played = true;
                                    break;
                                }
                            }
                        }
                        catch { }
                    }

                    if (!played && launched)
                    {
                        AudioVolumeController.SendMediaPlayPauseKey();
                    }
                }
            }
            catch { }
            finally
            {
                _isLaunchingMusicApp = false;
                if (_currentSession == null) ApplyIdleMediaFallback();
            }
        }

        private void UpdateTimeline(GlobalSystemMediaTransportControlsSession session)
        {
            if (session == null || MediaProgressBar == null || MediaPositionText == null || MediaDurationText == null) return;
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

        private void MediaPlayPause_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(MediaPlayPause_Click), async () =>
            {
                if (_currentSession != null)
                {
                    var pb = _currentSession.GetPlaybackInfo();
                    bool isPlaying = pb?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                    string appName = GetFriendlyMediaAppName(_currentSession.SourceAppUserModelId);
                    bool isMusicApp = IsDedicatedMusicApp(_currentSession.SourceAppUserModelId, appName);

                    // If something is actively playing (even a browser video), allow pausing it.
                    // If it's a dedicated music app (playing or paused), toggle play/pause normally.
                    if (isPlaying || isMusicApp)
                    {
                        await _currentSession.TryTogglePlayPauseAsync();
                        return;
                    }

                    // Otherwise current session is a paused browser/website reel — don't resume it!
                    // Look for any open dedicated music app session first, else launch preferred music app.
                    var musicSession = _smtcManager?.GetSessions()?.FirstOrDefault(s =>
                        IsDedicatedMusicApp(s.SourceAppUserModelId, GetFriendlyMediaAppName(s.SourceAppUserModelId)));
                    if (musicSession != null)
                    {
                        AttachSession(musicSession);
                        await musicSession.TryPlayAsync();
                        return;
                    }
                }

                await LaunchAndPlayPreferredMusicAppAsync();
            });
        }

        private void MediaPrev_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(MediaPrev_Click), async () =>
            {
                if (_currentSession != null) await _currentSession.TrySkipPreviousAsync();
            });
        }

        private void MediaNext_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(MediaNext_Click), async () =>
            {
                if (_currentSession != null) await _currentSession.TrySkipNextAsync();
            });
        }

        private void MediaShuffle_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(MediaShuffle_Click), async () =>
            {
                if (_currentSession != null)
                {
                    bool current = _currentSession.GetPlaybackInfo()?.IsShuffleActive ?? false;
                    bool next = !current;
                    MediaShuffleBtn.IsChecked = next;
                    AutomationHelper.UpdateMediaShuffleButton(MediaShuffleBtn, next);
                    await _currentSession.TryChangeShuffleActiveAsync(next);
                }
                else
                {
                    MediaShuffleBtn.IsChecked = false;
                    AutomationHelper.UpdateMediaShuffleButton(MediaShuffleBtn, false);
                }
            });
        }

        private void MediaRepeat_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(MediaRepeat_Click), async () =>
            {
                if (_currentSession != null)
                {
                    var current = _currentSession.GetPlaybackInfo()?.AutoRepeatMode ?? Windows.Media.MediaPlaybackAutoRepeatMode.None;
                    var next = current switch
                    {
                        Windows.Media.MediaPlaybackAutoRepeatMode.None => Windows.Media.MediaPlaybackAutoRepeatMode.List,
                        Windows.Media.MediaPlaybackAutoRepeatMode.List => Windows.Media.MediaPlaybackAutoRepeatMode.Track,
                        _ => Windows.Media.MediaPlaybackAutoRepeatMode.None
                    };
                    MediaRepeatBtn.IsChecked = AccessibleStateFormatter.GetMediaRepeatToggleState((int)next);
                    AutomationHelper.UpdateMediaRepeatButton(MediaRepeatBtn, next);
                    await _currentSession.TryChangeAutoRepeatModeAsync(next);
                }
                else
                {
                    MediaRepeatBtn.IsChecked = false;
                    AutomationHelper.UpdateMediaRepeatButton(MediaRepeatBtn, Windows.Media.MediaPlaybackAutoRepeatMode.None);
                }
            });
        }

        private sealed class WaveBarAnimator
        {
            public ScaleTransform Target { get; }
            public Storyboard Storyboard { get; }
            public DoubleAnimation Animation { get; }
            public SineEase Easing { get; }
            public WaveformGroup Group { get; }
            public int Generation { get; set; }

            public WaveBarAnimator(ScaleTransform target, WaveformGroup group)
            {
                Target = target;
                Group = group;
                Easing = new SineEase { EasingMode = EasingMode.EaseInOut };
                Animation = new DoubleAnimation
                {
                    EasingFunction = Easing
                };
                Storyboard = new Storyboard();
                Storyboard.SetTarget(Animation, Target);
                Storyboard.SetTargetProperty(Animation, "ScaleY");
                Storyboard.Children.Add(Animation);
            }
        }

        private WaveformGroup DetermineActiveWaveformGroup()
        {
            return WaveformVisibilitySelector.DetermineActiveWaveformGroup(
                isMediaPlaying: _isMediaPlaying,
                isHidden: _isHidden,
                isExpanded: _isExpanded,
                isNotificationShowing: _isNotificationShowing,
                isOsdHudActive: _isOsdHudActive,
                isDeviceAlertActive: _isDeviceAlertActive,
                isBatteryAlertActive: _isBatteryAlertActive,
                isMediaActive: _isMediaActive,
                activeTab: _activeTab);
        }

        private void EnsureWaveBarAnimatorsInitialized()
        {
            if (_collapsedWaveAnimators == null &&
                Wave1 != null && Wave2 != null && Wave3 != null && Wave4 != null)
            {
                _collapsedWaveAnimators = new[]
                {
                    CreateWaveBarAnimator(Wave1, WaveformGroup.Collapsed),
                    CreateWaveBarAnimator(Wave2, WaveformGroup.Collapsed),
                    CreateWaveBarAnimator(Wave3, WaveformGroup.Collapsed),
                    CreateWaveBarAnimator(Wave4, WaveformGroup.Collapsed)
                };
            }

            if (_expandedWaveAnimators == null &&
                PanelWave1 != null && PanelWave2 != null && PanelWave3 != null && PanelWave4 != null)
            {
                _expandedWaveAnimators = new[]
                {
                    CreateWaveBarAnimator(PanelWave1, WaveformGroup.Expanded),
                    CreateWaveBarAnimator(PanelWave2, WaveformGroup.Expanded),
                    CreateWaveBarAnimator(PanelWave3, WaveformGroup.Expanded),
                    CreateWaveBarAnimator(PanelWave4, WaveformGroup.Expanded)
                };
            }
        }

        private WaveBarAnimator CreateWaveBarAnimator(ScaleTransform target, WaveformGroup group)
        {
            var animator = new WaveBarAnimator(target, group);
            animator.Storyboard.Completed += (s, e) => OnWaveBarCompleted(animator);
            return animator;
        }

        private void SyncAudioWaveformState()
        {
            WaveformGroup targetGroup = DetermineActiveWaveformGroup();
            if (targetGroup == _activeWaveformGroup)
            {
                return;
            }

            EnsureWaveBarAnimatorsInitialized();
            if ((targetGroup == WaveformGroup.Collapsed && _collapsedWaveAnimators == null) ||
                (targetGroup == WaveformGroup.Expanded && _expandedWaveAnimators == null))
            {
                return;
            }

            _waveformGeneration++;
            StopWaveformGroup(_activeWaveformGroup);
            _activeWaveformGroup = targetGroup;
            StartWaveformGroup(targetGroup, _waveformGeneration);
        }

        private void StopWaveformGroup(WaveformGroup group)
        {
            WaveBarAnimator[] animators = group switch
            {
                WaveformGroup.Collapsed => _collapsedWaveAnimators,
                WaveformGroup.Expanded => _expandedWaveAnimators,
                _ => null
            };

            if (animators == null) return;

            for (int i = 0; i < animators.Length; i++)
            {
                animators[i].Storyboard.Stop();
                animators[i].Target.ScaleY = 0.25;
            }
        }

        private void StartWaveformGroup(WaveformGroup group, int generation)
        {
            WaveBarAnimator[] animators = group switch
            {
                WaveformGroup.Collapsed => _collapsedWaveAnimators,
                WaveformGroup.Expanded => _expandedWaveAnimators,
                _ => null
            };

            if (animators == null) return;

            for (int i = 0; i < animators.Length; i++)
            {
                StartWaveBarCycle(animators[i], generation);
            }
        }

        private void StartWaveBarCycle(WaveBarAnimator animator, int generation)
        {
            animator.Generation = generation;
            animator.Animation.To = _rnd.NextDouble() * 0.78 + 0.22;
            animator.Animation.Duration = new Duration(TimeSpan.FromMilliseconds(_rnd.Next(150, 270)));
            animator.Storyboard.Begin();
        }

        private void OnWaveBarCompleted(WaveBarAnimator animator)
        {
            if (animator.Generation != _waveformGeneration ||
                _activeWaveformGroup != animator.Group ||
                !_isMediaPlaying)
            {
                return;
            }

            StartWaveBarCycle(animator, _waveformGeneration);
        }

        // ====================================================================
        // 7. BATTERY & NETWORK MONITORS (EVENT-DRIVEN WINRT PUSH SUBSCRIPTIONS)
        // ====================================================================
        private static BatteryPowerStatus MapBatteryStatus(Windows.System.Power.BatteryStatus status) => status switch
        {
            Windows.System.Power.BatteryStatus.NotPresent => BatteryPowerStatus.NotPresent,
            Windows.System.Power.BatteryStatus.Discharging => BatteryPowerStatus.Discharging,
            Windows.System.Power.BatteryStatus.Idle => BatteryPowerStatus.Idle,
            Windows.System.Power.BatteryStatus.Charging => BatteryPowerStatus.Charging,
            _ => BatteryPowerStatus.Idle
        };

        private static ExternalPowerSupplyStatus MapPowerSupplyStatus(Windows.System.Power.PowerSupplyStatus status) => status switch
        {
            Windows.System.Power.PowerSupplyStatus.NotPresent => ExternalPowerSupplyStatus.NotPresent,
            Windows.System.Power.PowerSupplyStatus.Inadequate => ExternalPowerSupplyStatus.Inadequate,
            Windows.System.Power.PowerSupplyStatus.Adequate => ExternalPowerSupplyStatus.Adequate,
            _ => ExternalPowerSupplyStatus.NotPresent
        };

        private static BatteryEnergySaverStatus MapEnergySaverStatus(Windows.System.Power.EnergySaverStatus status) => status switch
        {
            Windows.System.Power.EnergySaverStatus.Disabled => BatteryEnergySaverStatus.Disabled,
            Windows.System.Power.EnergySaverStatus.Off => BatteryEnergySaverStatus.Off,
            Windows.System.Power.EnergySaverStatus.On => BatteryEnergySaverStatus.On,
            _ => BatteryEnergySaverStatus.Off
        };

        private void SetupBatteryMonitor()
        {
            try
            {
                int initialCharge = Windows.System.Power.PowerManager.RemainingChargePercent;
                var initialBatteryStatus = Windows.System.Power.PowerManager.BatteryStatus;
                var initialPowerSupply = Windows.System.Power.PowerManager.PowerSupplyStatus;
                var initialEnergySaver = Windows.System.Power.PowerManager.EnergySaverStatus;

                _batteryCuePolicy.Initialize(
                    initialCharge,
                    MapBatteryStatus(initialBatteryStatus),
                    MapPowerSupplyStatus(initialPowerSupply),
                    MapEnergySaverStatus(initialEnergySaver));

                _batteryStatusChangedHandler = (s, e) => DispatcherQueue.TryEnqueue(OnBatteryChanged);
                _batteryChargeChangedHandler = (s, e) => DispatcherQueue.TryEnqueue(OnBatteryChanged);
                _powerSupplyStatusChangedHandler = (s, e) => DispatcherQueue.TryEnqueue(OnBatteryChanged);
                _energySaverStatusChangedHandler = (s, e) => DispatcherQueue.TryEnqueue(OnBatteryChanged);

                Windows.System.Power.PowerManager.BatteryStatusChanged += _batteryStatusChangedHandler;
                Windows.System.Power.PowerManager.RemainingChargePercentChanged += _batteryChargeChangedHandler;
                Windows.System.Power.PowerManager.PowerSupplyStatusChanged += _powerSupplyStatusChangedHandler;
                Windows.System.Power.PowerManager.EnergySaverStatusChanged += _energySaverStatusChangedHandler;

                UpdateBatteryVisuals();
            }
            catch { }
        }

        private void UpdateBatteryVisuals()
        {
            try
            {
                int rawCharge = Windows.System.Power.PowerManager.RemainingChargePercent;
                var status = Windows.System.Power.PowerManager.BatteryStatus;
                var powerSupply = Windows.System.Power.PowerManager.PowerSupplyStatus;
                var energySaver = Windows.System.Power.PowerManager.EnergySaverStatus;

                var visual = BatteryCuePolicy.ResolveVisualState(
                    rawCharge,
                    MapBatteryStatus(status),
                    MapPowerSupplyStatus(powerSupply),
                    MapEnergySaverStatus(energySaver));

                bool badgeChanged = _isLowBatteryBadgeVisible != visual.ShowLowBatteryBadge
                    || (visual.ShowLowBatteryBadge && _latestBatteryPercent != visual.ChargePercent);

                _latestBatteryPercent = visual.ChargePercent;
                _isLowBatteryBadgeVisible = visual.ShowLowBatteryBadge;

                if (_batteryVisualsInitialized
                    && visual.ChargePercent == _lastRenderedBatteryPercent
                    && status == _lastRenderedBatteryStatus
                    && powerSupply == _lastRenderedPowerSupplyStatus
                    && energySaver == _lastRenderedEnergySaverStatus)
                {
                    if (badgeChanged)
                    {
                        UpdateCollapsedState();
                    }
                    return;
                }

                bool wasInitialized = _batteryVisualsInitialized;
                var prevStatus = _lastRenderedBatteryStatus;
                _batteryVisualsInitialized = true;
                _lastRenderedBatteryPercent = visual.ChargePercent;
                _lastRenderedBatteryStatus = status;
                _lastRenderedPowerSupplyStatus = powerSupply;
                _lastRenderedEnergySaverStatus = energySaver;

                _lastBatteryStateLabel = visual.Label;
                _lastBatteryPercentText = $"{visual.ChargePercent}%";
                BatterySlideText.Text = _lastBatteryPercentText;

                string nextGlyph = visual.Glyph;
                SolidColorBrush nextBrush = visual.Tone switch
                {
                    BatteryVisualTone.Charging => _brushBatteryCharging,
                    BatteryVisualTone.Critical => _brushRamCritical,
                    BatteryVisualTone.Low => _brushBatteryLow,
                    BatteryVisualTone.EnergySaver => _brushStatusConnectedGreen,
                    _ => _brushSkyBlue
                };
                SemanticCueState batteryCueState = visual.Tone switch
                {
                    BatteryVisualTone.Charging => SemanticCueState.Active,
                    BatteryVisualTone.EnergySaver => SemanticCueState.Active,
                    BatteryVisualTone.Low => SemanticCueState.Warning,
                    BatteryVisualTone.Critical => SemanticCueState.Critical,
                    _ => SemanticCueState.None
                };

                if (CollapsedBatteryCue != null)
                {
                    bool statusChanged = wasInitialized && prevStatus != status;
                    bool glyphChanged = !string.Equals(CollapsedBatteryCue.Glyph, nextGlyph, StringComparison.Ordinal);
                    CollapsedBatteryCue.ValueText = _lastBatteryPercentText;
                    CollapsedBatteryCue.Glyph = nextGlyph;
                    CollapsedBatteryCue.GlyphForeground = nextBrush;
                    CollapsedBatteryCue.ValueForeground = nextBrush;
                    CollapsedBatteryCue.StateIndicator = batteryCueState;
                    if (statusChanged && !glyphChanged)
                    {
                        CollapsedBatteryCue.TriggerAttentionPop();
                    }
                }

                if (wasInitialized)
                {
                    bool statusChanged = prevStatus != status;
                    if (!string.Equals(BatterySlideIcon.Glyph, nextGlyph, StringComparison.Ordinal))
                    {
                        KineticIconAnimator.PlayGlyphCrossfadeSwap(BatterySlideIcon, nextGlyph);
                    }
                    else if (statusChanged && BatterySlideIcon.IsLoaded)
                    {
                        KineticIconAnimator.PlayScaleSpringPop(BatterySlideIcon);
                    }
                }
                else
                {
                    BatterySlideIcon.Glyph = nextGlyph;
                }

                BatterySlideIcon.Foreground = nextBrush;
                UpdateSystemBatteryChip();

                if (badgeChanged)
                {
                    UpdateCollapsedState();
                }
            }
            catch { }
        }

        private void OnBatteryChanged()
        {
            if (_hardwareMonitorsDisposed) return;

            try
            {
                int rawCharge = Windows.System.Power.PowerManager.RemainingChargePercent;
                var status = Windows.System.Power.PowerManager.BatteryStatus;
                var powerSupply = Windows.System.Power.PowerManager.PowerSupplyStatus;
                var energySaver = Windows.System.Power.PowerManager.EnergySaverStatus;

                UpdateBatteryVisuals();

                var evaluation = _batteryCuePolicy.EvaluateChange(
                    rawCharge,
                    MapBatteryStatus(status),
                    MapPowerSupplyStatus(powerSupply),
                    MapEnergySaverStatus(energySaver));

                if (evaluation.ShouldAlert)
                {
                    TriggerBatteryPillAlert();
                }
            }
            catch { }
        }

        private void TriggerBatteryPillAlert()
        {
            if (_hardwareMonitorsDisposed || !_showSystemHuds || _isExpanded || _isHidden)
            {
                return;
            }

            if (_cueCoordinator == null) return;

            bool isCritical = _isLowBatteryBadgeVisible;

            _cueCoordinator.Submit(new EphemeralCueRequest(
                Kind: EphemeralCueKind.BatteryAlert,
                Priority: isCritical ? EphemeralCuePriority.CriticalBattery : EphemeralCuePriority.BatteryAlert,
                CoalesceKey: "battery",
                DurationMs: isCritical ? 2800 : 2200,
                Payload: new BatteryCuePayload(_lastBatteryStateLabel, _lastBatteryPercentText),
                IsPassive: true,
                IsCritical: isCritical,
                RequeueOnPreempt: true));
        }

        private async Task SetupWifiMonitorAsync()
        {
            try
            {
                if (_hardwareMonitorsDisposed) return;

                // 1. Run the initial baseline WinRT network probe off the UI thread BEFORE subscribing
                // to NetworkStatusChanged so early network events cannot fire a false startup alert.
                WifiConnectionSnapshot? baselineSnapshot = await Task.Run(() =>
                {
                    if (_hardwareMonitorsDisposed) return (WifiConnectionSnapshot?)null;
                    try
                    {
                        return ProbeWifiConnectionStatus();
                    }
                    catch
                    {
                        return null;
                    }
                });

                if (_hardwareMonitorsDisposed) return;

                var baselineApplied = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                if (!DispatcherQueue.TryEnqueue(() =>
                {
                    try
                    {
                        if (!_hardwareMonitorsDisposed && baselineSnapshot.HasValue)
                        {
                            ApplyWifiConnectionSnapshot(baselineSnapshot.Value, allowAlert: false);
                        }
                        _wifiStatusDebouncer.MarkBaselineCompleted();
                    }
                    finally
                    {
                        baselineApplied.TrySetResult(true);
                    }
                }))
                {
                    return;
                }

                await baselineApplied.Task;
                if (_hardwareMonitorsDisposed) return;

                // 2. Subscribe to NetworkStatusChanged off the UI thread and debounce bursts onto Task.Run.
                await Task.Run(() =>
                {
                    if (_hardwareMonitorsDisposed) return;
                    try
                    {
                        _networkStatusChangedHandler = (s) =>
                        {
                            if (_hardwareMonitorsDisposed) return;
                            ScheduleDebouncedWifiStatusProbe(allowAlert: true);
                        };
                        Windows.Networking.Connectivity.NetworkInformation.NetworkStatusChanged += _networkStatusChangedHandler;
                        if (_hardwareMonitorsDisposed && _networkStatusChangedHandler != null)
                        {
                            Windows.Networking.Connectivity.NetworkInformation.NetworkStatusChanged -= _networkStatusChangedHandler;
                            _networkStatusChangedHandler = null;
                        }
                    }
                    catch { }
                });
            }
            catch { }
        }

        private void ScheduleDebouncedWifiStatusProbe(bool allowAlert)
        {
            if (_hardwareMonitorsDisposed) return;

            _wifiStatusDebouncer.Schedule(
                allowAlert,
                probeOnBackground: (token) =>
                {
                    if (token.IsCancellationRequested || _hardwareMonitorsDisposed) return null;
                    return ProbeWifiConnectionStatus();
                },
                onSnapshotReady: (snapshot, effectiveAllowAlert, sequence, token) =>
                {
                    if (token.IsCancellationRequested || _hardwareMonitorsDisposed || !_wifiStatusDebouncer.IsCurrent(sequence))
                    {
                        return;
                    }

                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (_hardwareMonitorsDisposed || token.IsCancellationRequested || !_wifiStatusDebouncer.IsCurrent(sequence))
                        {
                            return;
                        }

                        ApplyWifiConnectionSnapshot(snapshot, allowAlert: effectiveAllowAlert);
                    });
                });
        }

        private static WifiConnectionSnapshot ProbeWifiConnectionStatus()
        {
            var internetProfile = Windows.Networking.Connectivity.NetworkInformation.GetInternetConnectionProfile();
            bool wifiConnected = internetProfile != null &&
                                 internetProfile.IsWlanConnectionProfile &&
                                 internetProfile.GetNetworkConnectivityLevel() != Windows.Networking.Connectivity.NetworkConnectivityLevel.None;

            string ssid = "";
            if (wifiConnected && internetProfile != null)
            {
                if (internetProfile.WlanConnectionProfileDetails != null)
                {
                    ssid = internetProfile.WlanConnectionProfileDetails.GetConnectedSsid();
                }
                if (string.IsNullOrWhiteSpace(ssid))
                {
                    ssid = internetProfile.ProfileName ?? "Wi-Fi";
                }
            }

            // Also detect Ethernet connect/disconnect via WinRT ConnectionProfiles (IANA type 6 = ethernetCsmacd)
            bool ethConnected = false;
            string ethName = "";
            long ethSpeedMbps = 0;

            var profiles = new List<Windows.Networking.Connectivity.ConnectionProfile>();
            if (internetProfile != null) profiles.Add(internetProfile);
            try
            {
                var allProfiles = Windows.Networking.Connectivity.NetworkInformation.GetConnectionProfiles();
                if (allProfiles != null) profiles.AddRange(allProfiles);
            }
            catch { }

            foreach (var p in profiles)
            {
                if (p == null) continue;
                if (p.GetNetworkConnectivityLevel() == Windows.Networking.Connectivity.NetworkConnectivityLevel.None)
                    continue;

                if (p.IsWlanConnectionProfile)
                {
                    if (!wifiConnected)
                    {
                        wifiConnected = true;
                        try { ssid = p.WlanConnectionProfileDetails?.GetConnectedSsid() ?? ""; } catch { }
                        if (string.IsNullOrWhiteSpace(ssid)) ssid = p.ProfileName ?? "Wi-Fi";
                    }
                    continue;
                }

                if (!p.IsWwanConnectionProfile && p.NetworkAdapter != null && p.NetworkAdapter.IanaInterfaceType == 6)
                {
                    ethConnected = true;
                    ethName = p.ProfileName ?? "Ethernet";
                    ulong bps = p.NetworkAdapter.InboundMaxBitsPerSecond;
                    ethSpeedMbps = bps > 0 ? (long)(bps / 1_000_000UL) : 0;
                    break;
                }
            }

            return new WifiConnectionSnapshot
            {
                IsWifiConnected = wifiConnected,
                WifiSsid = ssid ?? "",
                IsEthernetConnected = ethConnected,
                EthernetName = ethName ?? "",
                EthernetSpeedMbps = ethSpeedMbps
            };
        }

        private void ApplyWifiConnectionSnapshot(WifiConnectionSnapshot snapshot, bool allowAlert)
        {
            if (_hardwareMonitorsDisposed) return;

            try
            {
                bool wifiConnected = snapshot.IsWifiConnected;
                string ssid = snapshot.WifiSsid ?? "";
                bool ethConnected = snapshot.IsEthernetConnected;
                string ethName = snapshot.EthernetName ?? "";
                long ethSpeedMbps = snapshot.EthernetSpeedMbps;

                bool newlyWifiConnected = wifiConnected && (!_wasWifiConnected || (!string.IsNullOrWhiteSpace(ssid) && ssid != _lastWifiSsid));
                bool newlyWifiDisconnected = !wifiConnected && _wasWifiConnected;

                bool ethChanged = ethConnected != _wasEthernetConnected;

                _wasWifiConnected = wifiConnected;
                if (wifiConnected) _lastWifiSsid = ssid;

                _wasEthernetConnected = ethConnected;
                _lastEthernetName = ethName;
                _lastEthernetSpeedMbps = ethSpeedMbps;

                SampleAndRenderWifiSession(refreshApps: newlyWifiConnected || newlyWifiDisconnected);

                if (IsSystemPanelVisible && SysWifiStatusText != null)
                {
                    SysWifiStatusText.Text = wifiConnected
                        ? (string.IsNullOrWhiteSpace(_lastWifiSsid) ? "Wi-Fi On" : _lastWifiSsid)
                        : "Wi-Fi Off";
                    SysWifiIcon.Foreground = wifiConnected
                        ? GetCachedBrush(255, 52, 211, 153)
                        : GetCachedBrush(255, 100, 116, 139);

                    SysEthernetStatusText.Text = ethConnected
                        ? (ethSpeedMbps > 0 ? $"Eth {ethSpeedMbps}M" : "Ethernet On")
                        : "Ethernet Off";
                    SysEthIcon.Foreground = ethConnected
                        ? GetCachedBrush(255, 56, 189, 248)
                        : GetCachedBrush(255, 100, 116, 139);
                }

                if (allowAlert && _showSystemHuds && !_isExpanded && !_isHidden)
                {
                    if (ethChanged)
                    {
                        string ethLabel = ethConnected
                            ? (ethSpeedMbps > 0 ? $"{ethSpeedMbps} Mbps" : "Connected")
                            : "Disconnected";
                        ShowDeviceAlert(
                            "Ethernet",
                            ethLabel,
                            "\uE839",
                            ethConnected
                                ? Windows.UI.Color.FromArgb(255, 56, 189, 248)
                                : Windows.UI.Color.FromArgb(255, 248, 113, 113),
                            "System",
                            2200);
                    }
                    else if (newlyWifiConnected)
                    {
                        ShowDeviceAlert("Wi-Fi", string.IsNullOrWhiteSpace(ssid) ? "Connected" : ssid, "\uE701", Windows.UI.Color.FromArgb(255, 52, 211, 153), "System", 2200);
                    }
                    else if (newlyWifiDisconnected)
                    {
                        ShowDeviceAlert("Wi-Fi", "Disconnected", "\uE701", Windows.UI.Color.FromArgb(255, 248, 113, 113), "System", 2000);
                    }
                }
            }
            catch { }
        }

        // ====================================================================
        // 8. TASKS MODULE
        // ====================================================================
        private async Task LoadTasksAsync()
        {
            List<PersistedTaskItem> items = null;
            try
            {
                items = await _jsonStore.ReadAsync(_tasksDataPath, IslandOSJsonContext.Default.ListPersistedTaskItem);
            }
            catch { }

            await EnqueueOnUiThreadAsync(() =>
            {
                if (items != null)
                {
                    if (!_tasksModifiedByUser)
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
                    else
                    {
                        var existingIds = new HashSet<string>(_tasksList.Select(t => t.Id));
                        foreach (var item in items)
                        {
                            string id = item.Id ?? Guid.NewGuid().ToString();
                            if (existingIds.Add(id))
                            {
                                _tasksList.Add(new TaskItem
                                {
                                    Id = id,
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

                RefreshTasksEmptyState(announce: false);
                UpdateCollapsedState();
                if (_startupConfigurationComplete && !_isExpanded)
                {
                    RecalculateTargetSize();
                }
            });
        }

        private void SaveTasks()
        {
            try
            {
                _tasksModifiedByUser = true;
                var list = _tasksList.Select(t => new PersistedTaskItem
                {
                    Id = t.Id,
                    Title = t.Title,
                    DueTimeText = t.DueTimeText,
                    CreatedAt = t.CreatedAt,
                    IsCompleted = t.IsCompleted,
                    Notified = t.Notified
                }).ToList();
                _jsonStore.ScheduleSave(_tasksDataPath, list, IslandOSJsonContext.Default.ListPersistedTaskItem);
            }
            catch { }
            RefreshTasksEmptyState();
            UpdateCollapsedState();
        }

        private void RefreshTasksEmptyState(bool announce = true)
        {
            if (TasksEmptyStateText == null || TasksListView == null) return;
            bool wasVisible = TasksEmptyStateText.Visibility == Visibility.Visible;
            bool isVisible = _tasksList.Count == 0;
            TasksEmptyStateText.Visibility = isVisible ? Visibility.Visible : Visibility.Collapsed;
            TasksListView.Visibility = isVisible ? Visibility.Collapsed : Visibility.Visible;
            if (announce && isVisible && !wasVisible)
            {
                _accessibilityAnnouncer?.AnnounceStatus(TasksEmptyStateText.Text, "islandos-tasks-status");
            }
        }

        private void SyncTaskTimeToggleState()
        {
            if (TaskTimeToggleBtn == null) return;
            bool hasPendingTime = !string.IsNullOrWhiteSpace(_pendingTaskTime);
            TaskTimeToggleBtn.IsChecked = hasPendingTime;
            TaskTimeToggleBtn.GlyphForeground = hasPendingTime
                ? GetCachedBrush(255, 16, 185, 129)
                : GetCachedBrush(255, 168, 85, 247);
            AutomationHelper.UpdateTaskTimeToggleButton(TaskTimeToggleBtn, _pendingTaskTime);
        }

        private void TaskTimeToggle_Click(object sender, RoutedEventArgs e)
        {
            FocusState focusState = _focusCoordinator.ResolveFocusState(IsKeyboardFocusContext(sender));
            SyncTaskTimeToggleState();
            TaskDefaultInputGrid.Visibility = Visibility.Collapsed;
            TaskTimeSelectionGrid.Visibility = Visibility.Visible;
            TaskTimePicker.Time = DateTime.Now.TimeOfDay;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (TaskTimeSelectionGrid?.Visibility == Visibility.Visible)
                {
                    TaskTimePicker?.Focus(focusState);
                }
            });
        }

        private void TaskTimeCancel_Click(object sender, RoutedEventArgs e)
        {
            FocusState focusState = _focusCoordinator.ResolveFocusState(IsKeyboardFocusContext(sender));
            TaskTimeSelectionGrid.Visibility = Visibility.Collapsed;
            TaskDefaultInputGrid.Visibility = Visibility.Visible;
            _pendingTaskTime = null;
            SyncTaskTimeToggleState();
            DispatcherQueue.TryEnqueue(() =>
            {
                if (TaskDefaultInputGrid?.Visibility == Visibility.Visible)
                {
                    TaskTimeToggleBtn?.Focus(focusState);
                }
            });
        }

        private void TaskTimeDone_Click(object sender, RoutedEventArgs e)
        {
            FocusState focusState = _focusCoordinator.ResolveFocusState(IsKeyboardFocusContext(sender));
            TaskTimeSelectionGrid.Visibility = Visibility.Collapsed;
            TaskDefaultInputGrid.Visibility = Visibility.Visible;

            DateTime dt = DateTime.Today.Add(TaskTimePicker.Time);
            _pendingTaskTime = dt.ToString("h:mm tt");
            SyncTaskTimeToggleState();
            _formValidationPresenter?.ClearError(TasksFormErrorText);
            DispatcherQueue.TryEnqueue(() =>
            {
                if (TaskDefaultInputGrid?.Visibility == Visibility.Visible)
                {
                    TaskTimeToggleBtn?.Focus(focusState);
                }
            });
        }

        private void AddTask_Click(object sender, RoutedEventArgs e)
        {
            ValidationResult validation = FormInputValidator.ValidateTaskInput(
                TaskInputBox.Text,
                _pendingTaskTime,
                out string cleanTitle,
                out string dueTime);

            if (!validation.IsValid)
            {
                _formValidationPresenter?.ShowError(TasksFormErrorText, validation, TaskInputBox, moveFocus: true);
                return;
            }

            _formValidationPresenter?.ClearError(TasksFormErrorText);

            _tasksList.Insert(0, new TaskItem
            {
                Title = cleanTitle,
                DueTimeText = dueTime,
                CreatedAt = DateTime.Now,
                IsCompleted = false
            });

            TaskInputBox.Text = "";
            _pendingTaskTime = null;
            SyncTaskTimeToggleState();

            SaveTasks();
            RecalculateTargetSize();
        }

        private void TaskInputBox_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Enter)
            {
                e.Handled = true;
                AddTask_Click(null, null);
            }
        }

        private void TaskInputBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            _formValidationPresenter?.ClearError(TasksFormErrorText);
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
        // 9. SMART CLIPBOARD MODULE (SINGLE-LINE + COPIED IMAGE SUPPORT)
        // ====================================================================
        private async Task LoadClipboardHistoryAsync()
        {
            List<PersistedClipboardItem> validItems = null;
            try
            {
                validItems = await Task.Run(() =>
                {
                    var items = ClipboardSecurityHelper.LoadEncryptedHistoryWithMigration(
                        _clipboardDataPath,
                        _legacyClipboardDataPath,
                        IslandOSJsonContext.Default.ListPersistedClipboardItem);
                    return items
                        .Where(i => !i.IsImage || (!string.IsNullOrWhiteSpace(i.ImagePath) && File.Exists(i.ImagePath)))
                        .ToList();
                });
            }
            catch { }

            await EnqueueOnUiThreadAsync(() =>
            {
                if (validItems != null)
                {
                    if (!_clipboardModifiedByUser)
                    {
                        _allClipboardItems.Clear();
                        foreach (var i in validItems)
                        {
                            _allClipboardItems.Add(CreateClipboardItem(
                                i.Text,
                                i.SourceApp,
                                i.TimeString,
                                i.IsPinned,
                                i.IsMasked,
                                i.Id,
                                i.IsImage,
                                i.ImagePath,
                                i.ImageDimensions,
                                imageFileVerified: true));
                        }
                    }
                    else
                    {
                        foreach (var i in validItems)
                        {
                            bool duplicate = i.IsImage
                                ? _allClipboardItems.Any(c => c.IsImage && string.Equals(c.ImagePath, i.ImagePath, StringComparison.OrdinalIgnoreCase))
                                : _allClipboardItems.Any(c => !c.IsImage && c.Text == (i.Text ?? ""));
                            if (!duplicate)
                            {
                                _allClipboardItems.Add(CreateClipboardItem(
                                    i.Text,
                                    i.SourceApp,
                                    i.TimeString,
                                    i.IsPinned,
                                    i.IsMasked,
                                    i.Id,
                                    i.IsImage,
                                    i.ImagePath,
                                    i.ImageDimensions,
                                    imageFileVerified: true));
                            }
                        }
                    }
                }

                RefreshClipboardFilter(announce: false);
                if (_isExpanded && _activeTab == "Clipboard")
                {
                    EnsureClipboardThumbnailsLoaded();
                    RecalculateTargetSize();
                }
            });
        }

        private void SaveClipboardHistory()
        {
            try
            {
                _clipboardModifiedByUser = true;
                var list = _allClipboardItems.Select(c => new PersistedClipboardItem
                {
                    Id = c.Id,
                    Text = c.Text,
                    SourceApp = c.SourceApp,
                    TimeString = c.TimeString,
                    IsPinned = c.IsPinned,
                    IsMasked = c.IsMasked,
                    IsImage = c.IsImage,
                    ImagePath = c.ImagePath,
                    ImageDimensions = c.ImageDimensions
                }).ToList();
                _jsonStore.ScheduleSaveEncrypted(
                    _clipboardDataPath,
                    list,
                    IslandOSJsonContext.Default.ListPersistedClipboardItem);
            }
            catch { }
        }

        private void DeleteOrphanedClipboardImage(string imagePath)
        {
            ClipboardSecurityHelper.TryDeleteOrphanedClipboardImage(
                imagePath,
                _clipboardImagesDir,
                _allClipboardItems.Where(c => c.IsImage).Select(c => c.ImagePath));
        }

        private static async Task<object> ReadClipboardFormatDataAsync(DataPackageView dataPackageView, string format)
        {
            object data = await dataPackageView.GetDataAsync(format);
            if (data is Windows.Storage.Streams.IRandomAccessStream ras)
            {
                using (ras)
                {
                    return ReadUpToFourBytes(ras);
                }
            }

            if (data is Windows.Storage.Streams.IRandomAccessStreamReference rasRef)
            {
                using var opened = await rasRef.OpenReadAsync();
                return ReadUpToFourBytes(opened);
            }

            if (data is Windows.Storage.Streams.IBuffer buffer)
            {
                return buffer.ToArray();
            }

            return data;
        }

        private static byte[] ReadUpToFourBytes(Windows.Storage.Streams.IRandomAccessStream ras)
        {
            ras.Seek(0);
            using var stream = ras.AsStreamForRead();
            byte[] buf = new byte[4];
            int totalRead = 0;
            while (totalRead < 4)
            {
                int read = stream.Read(buf, totalRead, 4 - totalRead);
                if (read <= 0) break;
                totalRead += read;
            }
            if (totalRead < 4)
            {
                Array.Resize(ref buf, totalRead);
            }
            return buf;
        }

        private static async Task<bool> ShouldExcludeClipboardContentAsync(DataPackageView dataPackageView)
        {
            if (dataPackageView == null) return false;
            try
            {
                foreach (string excludedFormat in ClipboardSecurityHelper.AlwaysExcludedFormats)
                {
                    if (dataPackageView.Contains(excludedFormat))
                        return true;
                }

                var formats = dataPackageView.AvailableFormats?.ToList() ?? new List<string>();
                if (dataPackageView.Contains(ClipboardSecurityHelper.CanIncludeInClipboardHistoryFormat) &&
                    !formats.Any(f => string.Equals(f, ClipboardSecurityHelper.CanIncludeInClipboardHistoryFormat, StringComparison.OrdinalIgnoreCase)))
                {
                    formats.Add(ClipboardSecurityHelper.CanIncludeInClipboardHistoryFormat);
                }

                return await ClipboardSecurityHelper.ShouldExcludeClipboardContentAsync(
                    formats,
                    format => ReadClipboardFormatDataAsync(dataPackageView, format));
            }
            catch
            {
                return false;
            }
        }

        private uint GetActiveForegroundProcessId()
        {
            try
            {
                IntPtr fg = GetForegroundWindow();
                if (fg != IntPtr.Zero && fg != _hwnd)
                {
                    GetWindowThreadProcessId(fg, out uint pid);
                    return pid;
                }
            }
            catch { }
            return 0;
        }

        private static Task<string> ResolveProcessNameAsync(uint pid)
        {
            if (pid == 0) return Task.FromResult("");
            return Task.Run(() =>
            {
                try
                {
                    using var proc = Process.GetProcessById((int)pid);
                    if (!string.IsNullOrWhiteSpace(proc.ProcessName))
                        return proc.ProcessName;
                }
                catch { }
                return "";
            });
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                    File.Delete(path);
            }
            catch { }
        }

        private void ClipboardListView_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
        {
            if (args.InRecycleQueue) return;
            if (args.Item is ClipboardItem item)
            {
                QueueClipboardThumbnailLoad(item);
            }
        }

        private void QueueClipboardThumbnailLoad(ClipboardItem item)
        {
            if (item == null || !item.IsImage || item.IsMasked || item.ImagePreviewSource != null) return;
            if (!_isExpanded || _activeTab != "Clipboard") return;

            string itemId = item.Id;
            string imagePath = item.ImagePath;
            if (string.IsNullOrEmpty(itemId) || string.IsNullOrWhiteSpace(imagePath)) return;
            if (!_clipboardThumbnailsInFlight.Add(itemId)) return;

            _ = Task.Run(() =>
            {
                bool exists = false;
                try
                {
                    exists = File.Exists(imagePath);
                }
                catch
                {
                    exists = false;
                }

                DispatcherQueue?.TryEnqueue(() =>
                {
                    _clipboardThumbnailsInFlight.Remove(itemId);
                    if (!exists || !_isExpanded || _activeTab != "Clipboard") return;
                    if (item.IsMasked || item.ImagePreviewSource != null) return;
                    if (!string.Equals(item.ImagePath, imagePath, StringComparison.Ordinal)) return;
                    if (!_allClipboardItems.Contains(item) || !_filteredClipboardHistory.Contains(item)) return;
                    if (ClipboardListView == null || ClipboardListView.ContainerFromItem(item) == null) return;

                    item.EnsureImagePreviewLoaded(imageFileVerified: true);
                });
            });
        }

        private void EnsureClipboardThumbnailsLoaded()
        {
            if (ClipboardListView == null) return;
            for (int i = 0; i < _filteredClipboardHistory.Count; i++)
            {
                var item = _filteredClipboardHistory[i];
                if (!item.IsImage || item.IsMasked || item.ImagePreviewSource != null) continue;
                if (ClipboardListView.ContainerFromIndex(i) != null)
                {
                    QueueClipboardThumbnailLoad(item);
                }
            }
        }

        private void ReleaseHiddenClipboardThumbnails()
        {
            for (int i = 0; i < _allClipboardItems.Count; i++)
            {
                _allClipboardItems[i].ReleaseImagePreview();
            }
        }

        private ClipboardItem CreateClipboardItem(
            string text,
            string sourceApp,
            string timeStr,
            bool isPinned = false,
            bool isMasked = false,
            string id = null,
            bool isImage = false,
            string imagePath = null,
            string imageDimensions = null,
            bool imageFileVerified = false)
        {
            var item = new ClipboardItem
            {
                Id = id ?? Guid.NewGuid().ToString(),
                Text = text ?? "",
                SourceApp = sourceApp ?? "",
                TimeString = timeStr ?? DateTime.Now.ToString("HH:mm"),
                IsPinned = isPinned,
                IsMasked = isMasked,
                IsImage = isImage,
                ImagePath = imagePath ?? "",
                ImageDimensions = imageDimensions ?? ""
            };
            bool loadThumb = _isExpanded && _activeTab == "Clipboard";
            item.ComputeVisuals(imageFileVerified, loadThumbnail: loadThumb);
            return item;
        }

        private static string ComputeImageHash(byte[] pixels, uint width, uint height)
        {
            ulong hash = 14695981039346656037UL;
            hash = (hash ^ width) * 1099511628211UL;
            hash = (hash ^ height) * 1099511628211UL;
            if (pixels != null && pixels.Length > 0)
            {
                int step = Math.Max(1, pixels.Length / 4096);
                for (int i = 0; i < pixels.Length; i += step)
                {
                    hash = (hash ^ pixels[i]) * 1099511628211UL;
                }
            }
            return hash.ToString("X16");
        }

        private void SetupClipboardManager()
        {
            try { _clipboardSequenceTracker.MarkObserved(GetClipboardSequenceNumber()); } catch { }
            if (!_clipboardContentChangedSubscribed)
            {
                Windows.ApplicationModel.DataTransfer.Clipboard.ContentChanged += OnClipboardContentChanged;
                _clipboardContentChangedSubscribed = true;
            }
        }

        private void OnClipboardContentChanged(object sender, object e)
        {
            _ = CaptureCurrentClipboardAsync();
        }

        private void UpsertClipboardItemOnUI(ClipboardItem incoming, string sourceApp)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                ClipboardItem existing = incoming.IsImage
                    ? _allClipboardItems.FirstOrDefault(c => c.IsImage && string.Equals(c.ImagePath, incoming.ImagePath, StringComparison.OrdinalIgnoreCase))
                    : _allClipboardItems.FirstOrDefault(c => !c.IsImage && c.Text == incoming.Text);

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
                    int insertIdx = _allClipboardItems.Count(x => x.IsPinned);
                    _allClipboardItems.Insert(Math.Clamp(insertIdx, 0, _allClipboardItems.Count), incoming);
                    var evicted = ClipboardCapturePolicy.EvictExcessUnpinned(
                        _allClipboardItems,
                        x => x.IsPinned,
                        ClipboardCapturePolicy.MaxUnpinnedItems);
                    foreach (var removed in evicted)
                    {
                        DeleteOrphanedClipboardImage(removed.ImagePath);
                    }
                }

                SaveClipboardHistory();
                _clipboardSearchDebounceTimer?.Stop();
                RefreshClipboardFilter();
                if (_isExpanded && _activeTab == "Clipboard") RecalculateTargetSize();
                TryShowClipboardConfirmationChip(incoming.IsImage);
            });
        }

        private async Task CaptureCurrentClipboardAsync()
        {
            if (_isSettingClipboardInternally) return;

            uint capturedSeq = 0;
            try
            {
                capturedSeq = GetClipboardSequenceNumber();
            }
            catch { }

            if (_clipboardSequenceTracker.IsSuppressed(capturedSeq))
            {
                return;
            }

            if (_clipboardCaptureInFlight)
            {
                _clipboardCapturePending = true;
                return;
            }

            if (_clipboardSequenceTracker.ShouldSkipCapture(capturedSeq))
            {
                return;
            }

            _clipboardCaptureInFlight = true;
            _clipboardCapturePending = false;

            try
            {
                uint foregroundPid = GetActiveForegroundProcessId();
                Task<string> sourceAppTask = ResolveProcessNameAsync(foregroundPid);

                var dataPackageView = Windows.ApplicationModel.DataTransfer.Clipboard.GetContent();
                if (dataPackageView == null) return;
                if (await ShouldExcludeClipboardContentAsync(dataPackageView)) return;

                // Hydrate persisted clipboard history before matching tracked images or appending
                // and saving so background captures never overwrite existing persisted records.
                await EnsureClipboardStoreHydratedAsync();

                var trackedImagePaths = _allClipboardItems
                    .Where(c => c.IsImage && !string.IsNullOrWhiteSpace(c.ImagePath))
                    .Select(c => c.ImagePath)
                    .ToList();

                List<string> candidateStoragePaths = null;
                if (dataPackageView.Contains(StandardDataFormats.StorageItems))
                {
                    var items = await dataPackageView.GetStorageItemsAsync();
                    candidateStoragePaths = new List<string>();
                    if (items != null)
                    {
                        foreach (var storageItem in items)
                        {
                            if (storageItem is StorageFile file && !string.IsNullOrWhiteSpace(file.Path))
                            {
                                candidateStoragePaths.Add(file.Path);
                            }
                        }
                    }

                    // If incoming StorageItems already match a tracked image path, reuse that entry
                    // without entering the Bitmap branch or creating a duplicate clip_<hash>.png file.
                    if (ClipboardCapturePolicy.TryMatchTrackedImagePath(
                        candidateStoragePaths,
                        _clipboardImagesDir,
                        trackedImagePaths,
                        out string matchedTrackedPath))
                    {
                        string sourceApp = await sourceAppTask;
                        string matchedExt = Path.GetExtension(matchedTrackedPath)?.TrimStart('.').ToUpperInvariant() ?? "";
                        var matchedItem = CreateClipboardItem(
                            Path.GetFileName(matchedTrackedPath),
                            sourceApp,
                            DateTime.Now.ToString("HH:mm"),
                            isImage: true,
                            imagePath: matchedTrackedPath,
                            imageDimensions: matchedExt);
                        UpsertClipboardItemOnUI(matchedItem, sourceApp);
                        return;
                    }
                }

                // 1. Capture Copied Image / Screenshot (Bitmap)
                if (dataPackageView.Contains(StandardDataFormats.Bitmap))
                {
                    var bmpRef = await dataPackageView.GetBitmapAsync();
                    if (bmpRef != null && !string.IsNullOrEmpty(_clipboardImagesDir))
                    {
                        string imagesDir = _clipboardImagesDir;
                        string sourceApp = await sourceAppTask;
                        string packageOrApp = null;
                        try
                        {
                            packageOrApp = !string.IsNullOrWhiteSpace(dataPackageView.Properties?.PackageFamilyName)
                                ? dataPackageView.Properties.PackageFamilyName
                                : dataPackageView.Properties?.ApplicationName;
                        }
                        catch { }

                        bool isSnippingScreenshot = ScreenshotCueAttribution.IsSnippingToolProcess(sourceApp, packageOrApp);

                        if (isSnippingScreenshot)
                        {
                            var persistTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                            var thumbReadyTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                            long cueGeneration = Interlocked.Increment(ref _screenshotCueGeneration);

                            _ = Task.Run(async () =>
                            {
                                string persistedPath = null;
                                string dims = null;
                                try
                                {
                                    using var stream = await bmpRef.OpenReadAsync();
                                    var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(stream);
                                    uint w = decoder.PixelWidth;
                                    uint h = decoder.PixelHeight;
                                    if (w == 0 || h == 0)
                                    {
                                        thumbReadyTcs.TrySetResult(false);
                                        persistTcs.TrySetResult(null);
                                        return;
                                    }

                                    dims = $"{w}×{h}";

                                    // Decode a small downscaled thumbnail directly without holding full 1080p/4K BGRA buffers on the UI path.
                                    var thumbBitmap = await DecodeDownscaledThumbnailFromDecoderAsync(decoder).ConfigureAwait(false);
                                    thumbReadyTcs.TrySetResult(true);

                                    DispatcherQueue?.TryEnqueue(() =>
                                    {
                                        PresentScreenshotCue(
                                            filePath: null,
                                            source: ScreenshotCueSource.ClipboardSnip,
                                            thumbnailBitmap: thumbBitmap,
                                            pendingFilePathTask: persistTcs.Task,
                                            generation: cueGeneration);
                                    });

                                    // Persist full-resolution PNG asynchronously in the background after cue confirmation is already dispatched.
                                    var pixelProvider = await decoder.GetPixelDataAsync();
                                    byte[] pixels = pixelProvider.DetachPixelData();
                                    string hash = ComputeImageHash(pixels, w, h);
                                    string imgPath = Path.Combine(imagesDir, $"clip_{hash}.png");

                                    if (!ClipboardCapturePolicy.IsTrackedImagePath(imgPath, trackedImagePaths) && !File.Exists(imgPath))
                                    {
                                        Directory.CreateDirectory(imagesDir);
                                        string tempPath = Path.Combine(imagesDir, $"clip_{hash}_{Guid.NewGuid():N}.tmp");
                                        try
                                        {
                                            using (var fs = File.Open(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                                            using (var ras = fs.AsRandomAccessStream())
                                            {
                                                var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(
                                                    Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, ras);
                                                encoder.SetPixelData(
                                                    decoder.BitmapPixelFormat,
                                                    decoder.BitmapAlphaMode,
                                                    w,
                                                    h,
                                                    decoder.DpiX > 0 ? decoder.DpiX : 96,
                                                    decoder.DpiY > 0 ? decoder.DpiY : 96,
                                                    pixels);
                                                await encoder.FlushAsync();
                                            }

                                            if (!File.Exists(imgPath))
                                            {
                                                File.Move(tempPath, imgPath, overwrite: true);
                                            }
                                            else
                                            {
                                                TryDeleteFile(tempPath);
                                            }
                                        }
                                        catch
                                        {
                                            TryDeleteFile(tempPath);
                                            throw;
                                        }
                                    }

                                    persistedPath = imgPath;
                                    persistTcs.TrySetResult(persistedPath);

                                    if (!string.IsNullOrEmpty(persistedPath))
                                    {
                                        DispatcherQueue?.TryEnqueue(() =>
                                        {
                                            if (_screenshotCueGeneration == cueGeneration && string.IsNullOrWhiteSpace(_activeScreenshotFilePath))
                                            {
                                                _activeScreenshotFilePath = persistedPath;
                                            }
                                        });

                                        var imgItem = CreateClipboardItem(
                                            $"Copied Image ({dims})",
                                            sourceApp,
                                            DateTime.Now.ToString("HH:mm"),
                                            isImage: true,
                                            imagePath: persistedPath,
                                            imageDimensions: dims);
                                        UpsertClipboardItemOnUI(imgItem, sourceApp);
                                    }
                                }
                                catch
                                {
                                    thumbReadyTcs.TrySetResult(false);
                                    persistTcs.TrySetResult(persistedPath);
                                }
                            });

                            await thumbReadyTcs.Task;
                            return;
                        }

                        var bmpResult = await Task.Run(async () =>
                        {
                            using var stream = await bmpRef.OpenReadAsync();
                            var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(stream);
                            uint w = decoder.PixelWidth;
                            uint h = decoder.PixelHeight;
                            if (w == 0 || h == 0)
                                return (ImgPath: (string)null, Dims: (string)null);

                            var pixelProvider = await decoder.GetPixelDataAsync();
                            byte[] pixels = pixelProvider.DetachPixelData();
                            string hash = ComputeImageHash(pixels, w, h);
                            string imgPath = Path.Combine(imagesDir, $"clip_{hash}.png");

                            if (!ClipboardCapturePolicy.IsTrackedImagePath(imgPath, trackedImagePaths) && !File.Exists(imgPath))
                            {
                                Directory.CreateDirectory(imagesDir);
                                string tempPath = Path.Combine(imagesDir, $"clip_{hash}_{Guid.NewGuid():N}.tmp");
                                try
                                {
                                    using (var fs = File.Open(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                                    using (var ras = fs.AsRandomAccessStream())
                                    {
                                        var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(
                                            Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, ras);
                                        encoder.SetPixelData(
                                            decoder.BitmapPixelFormat,
                                            decoder.BitmapAlphaMode,
                                            w,
                                            h,
                                            decoder.DpiX > 0 ? decoder.DpiX : 96,
                                            decoder.DpiY > 0 ? decoder.DpiY : 96,
                                            pixels);
                                        await encoder.FlushAsync();
                                    }

                                    if (!File.Exists(imgPath))
                                    {
                                        File.Move(tempPath, imgPath, overwrite: true);
                                    }
                                    else
                                    {
                                        TryDeleteFile(tempPath);
                                    }
                                }
                                catch
                                {
                                    TryDeleteFile(tempPath);
                                    throw;
                                }
                            }

                            return (ImgPath: imgPath, Dims: $"{w}×{h}");
                        });

                        if (!string.IsNullOrEmpty(bmpResult.ImgPath))
                        {
                            var imgItem = CreateClipboardItem(
                                $"Copied Image ({bmpResult.Dims})",
                                sourceApp,
                                DateTime.Now.ToString("HH:mm"),
                                isImage: true,
                                imagePath: bmpResult.ImgPath,
                                imageDimensions: bmpResult.Dims);
                            UpsertClipboardItemOnUI(imgItem, sourceApp);
                            return;
                        }
                    }
                }

                // 2. Capture Copied Image File from Explorer (StorageItems)
                if (candidateStoragePaths != null && candidateStoragePaths.Count > 0 && !string.IsNullOrEmpty(_clipboardImagesDir))
                {
                    string imagesDir = _clipboardImagesDir;
                    var fileResult = await Task.Run(() =>
                    {
                        string[] imgExts = { ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif" };
                        foreach (string sourcePath in candidateStoragePaths)
                        {
                            try
                            {
                                string ext = Path.GetExtension(sourcePath)?.ToLowerInvariant() ?? "";
                                if (!imgExts.Contains(ext) || !File.Exists(sourcePath))
                                    continue;

                                string fileName = Path.GetFileName(sourcePath);
                                string destPath = ClipboardCapturePolicy.ComputeExplorerImageDestPath(sourcePath, imagesDir);
                                if (string.IsNullOrEmpty(destPath))
                                    continue;

                                if (!File.Exists(destPath))
                                {
                                    Directory.CreateDirectory(imagesDir);
                                    string tempPath = Path.Combine(imagesDir, $"file_{Guid.NewGuid():N}.tmp");
                                    try
                                    {
                                        File.Copy(sourcePath, tempPath, overwrite: true);
                                        if (!File.Exists(destPath))
                                        {
                                            File.Move(tempPath, destPath, overwrite: true);
                                        }
                                        else
                                        {
                                            TryDeleteFile(tempPath);
                                        }
                                    }
                                    catch
                                    {
                                        TryDeleteFile(tempPath);
                                        throw;
                                    }
                                }

                                return (FileName: fileName, DestPath: destPath, FormatLabel: ext.TrimStart('.').ToUpperInvariant());
                            }
                            catch
                            {
                                // Source file may have been deleted or locked before copy; degrade safely
                            }
                        }
                        return (FileName: (string)null, DestPath: (string)null, FormatLabel: (string)null);
                    });

                    if (!string.IsNullOrEmpty(fileResult.DestPath))
                    {
                        string sourceApp = await sourceAppTask;
                        var imgItem = CreateClipboardItem(
                            fileResult.FileName,
                            sourceApp,
                            DateTime.Now.ToString("HH:mm"),
                            isImage: true,
                            imagePath: fileResult.DestPath,
                            imageDimensions: fileResult.FormatLabel);
                        UpsertClipboardItemOnUI(imgItem, sourceApp);
                        return;
                    }
                }

                // 3. Capture Copied Text (Single-line or Multi-line)
                if (dataPackageView.Contains(StandardDataFormats.Text))
                {
                    string text = (await dataPackageView.GetTextAsync())?.Trim();
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        text = ClipboardCapturePolicy.TruncateCapturedText(text);
                        string sourceApp = await sourceAppTask;
                        var textItem = CreateClipboardItem(text, sourceApp, DateTime.Now.ToString("HH:mm"));
                        UpsertClipboardItemOnUI(textItem, sourceApp);
                    }
                }
            }
            catch { }
            finally
            {
                bool shouldRescan = false;
                try
                {
                    uint currentSeq = GetClipboardSequenceNumber();
                    if (!_clipboardSequenceTracker.IsSuppressed(currentSeq) &&
                        (currentSeq != capturedSeq || (currentSeq == 0 && _clipboardCapturePending)))
                    {
                        shouldRescan = true;
                    }
                }
                catch
                {
                    shouldRescan = _clipboardCapturePending;
                }

                _clipboardCapturePending = false;
                _clipboardCaptureInFlight = false;

                if (shouldRescan && !_isSettingClipboardInternally)
                {
                    DispatcherQueue?.TryEnqueue(() => _ = CaptureCurrentClipboardAsync());
                }
            }
        }

        private void RefreshClipboardFilter(bool announce = true)
        {
            _clipboardSearchDebounceTimer?.Stop();
            string query = ClipboardSearchBox?.Text?.Trim() ?? "";
            _clipboardFilterBuffer.Clear();
            bool hasQuery = !string.IsNullOrWhiteSpace(query);
            for (int i = 0; i < _allClipboardItems.Count; i++)
            {
                var item = _allClipboardItems[i];
                if (item.IsPinned && (!hasQuery || ClipboardSecurityHelper.MatchesSearchQuery(item.Text, item.SourceApp, item.IsImage, item.IsMasked, query)))
                {
                    _clipboardFilterBuffer.Add(item);
                }
            }
            for (int i = 0; i < _allClipboardItems.Count; i++)
            {
                var item = _allClipboardItems[i];
                if (!item.IsPinned && (!hasQuery || ClipboardSecurityHelper.MatchesSearchQuery(item.Text, item.SourceApp, item.IsImage, item.IsMasked, query)))
                {
                    _clipboardFilterBuffer.Add(item);
                }
            }
            _filteredClipboardHistory.ReplaceAll(_clipboardFilterBuffer);

            if (ClipboardEmptyStateText != null && ClipboardListView != null)
            {
                bool wasVisible = ClipboardEmptyStateText.Visibility == Visibility.Visible;
                bool isVisible = _filteredClipboardHistory.Count == 0;
                ClipboardEmptyStateText.Visibility = isVisible ? Visibility.Visible : Visibility.Collapsed;
                ClipboardListView.Visibility = isVisible ? Visibility.Collapsed : Visibility.Visible;
                if (announce && isVisible && !wasVisible)
                {
                    _accessibilityAnnouncer?.AnnounceStatus(ClipboardEmptyStateText.Text, "islandos-clipboard-status");
                }
            }
        }

        private void ClipboardSearchDebounceTimer_Tick(object sender, object e)
        {
            _clipboardSearchDebounceTimer.Stop();
            RefreshClipboardFilter();
            RecalculateTargetSize();
        }

        private void SetClipboardSearchOpen(bool open)
        {
            if (ClipboardSearchContainer != null) ClipboardSearchContainer.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            if (ClipboardHeaderTitle != null) ClipboardHeaderTitle.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
            if (ClipboardSearchToggleBtn != null)
            {
                ClipboardSearchToggleBtn.Background = open ? GetCachedBrush(0xFF, 0x24, 0x26, 0x2C) : GetCachedBrush(0xFF, 0x18, 0x1A, 0x1F);
                ClipboardSearchToggleBtn.BorderBrush = GetCachedBrush(0, 0, 0, 0);
            }
            if (open)
            {
                PromoteInputFocusForTextInput(ClipboardSearchBox);
            }
            else if (ClipboardSearchBox != null && !string.IsNullOrEmpty(ClipboardSearchBox.Text))
            {
                ClipboardSearchBox.Text = "";
                _clipboardSearchDebounceTimer?.Stop();
                RefreshClipboardFilter();
            }
        }

        private void ClipboardLiveText_Click(object sender, RoutedEventArgs e)
        {
            PlayTactileButtonClick();
            _ = LaunchLiveTextAsync();
        }

        private async Task LaunchLiveTextAsync()
        {
            if (_activeLiveTextSession != null)
            {
                try { _activeLiveTextSession.Dispose(); } catch { }
                _activeLiveTextSession = null;
                return;
            }

            if (_isLiveTextLaunching) return;
            _isLiveTextLaunching = true;

            ColorPickerSnapshot snapshot = null;
            LiveTextOverlaySession session = null;

            try
            {
                if (!_isExpanded)
                {
                    _focusCoordinator.CapturePreviousForegroundWindow(_hwnd);
                }
                else
                {
                    CollapseIsland(restorePreviousFocus: false);
                    await Task.Delay(50);
                }

                var monitors = GetConnectedMonitors();
                VirtualDesktopBounds desktopBounds = ColorPickerGeometry.ComputeVirtualDesktopBounds(monitors);

                var capture = await ScreenshotService.CaptureVirtualDesktopSnapshotAsync(
                    desktopBounds.X,
                    desktopBounds.Y,
                    desktopBounds.Width,
                    desktopBounds.Height,
                    _hwnd,
                    _isRecordingActive);

                if (!capture.Ok || capture.Snapshot == null)
                {
                    ShowNotificationBanner(
                        "LIVE TEXT",
                        "Could not capture screen",
                        string.IsNullOrWhiteSpace(capture.Error) ? "Screen capture failed." : capture.Error,
                        "\uE8C1",
                        "Clipboard",
                        isPassive: false);
                    return;
                }

                snapshot = capture.Snapshot;
                if (monitors == null || monitors.Count == 0)
                {
                    monitors = new[]
                    {
                        new DisplayMonitorInfo("primary", "Display 1", snapshot.OriginX, snapshot.OriginY, snapshot.Width, snapshot.Height, true)
                    };
                }

                session = new LiveTextOverlaySession(snapshot, monitors);
                _activeLiveTextSession = session;

                LiveTextResult result = await session.RunAsync();

                if (result.Copied && !string.IsNullOrWhiteSpace(result.ExtractedText))
                {
                    try
                    {
                        var dp = new DataPackage();
                        dp.SetText(result.ExtractedText);
                        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
                        Windows.ApplicationModel.DataTransfer.Clipboard.Flush();
                    }
                    catch
                    {
                        LiveTextOcrService.TrySetWin32ClipboardText(result.ExtractedText);
                    }

                    _focusCoordinator.TryRestorePreviousForegroundWindow(_hwnd, restorePreviousFocus: true);

                    ShowNotificationBanner(
                        "LIVE TEXT",
                        result.WordCount == 1 ? "Copied 1 word" : $"Copied {result.WordCount} words",
                        "Text copied to clipboard",
                        "\uE8C1",
                        "Clipboard",
                        isPassive: false);
                }
                else
                {
                    _focusCoordinator.TryRestorePreviousForegroundWindow(_hwnd, restorePreviousFocus: true);
                }
            }
            catch (Exception ex)
            {
                App.WriteCrashLog("Live Text OCR failed", ex);
                _focusCoordinator.TryRestorePreviousForegroundWindow(_hwnd, restorePreviousFocus: true);
            }
            finally
            {
                if (ReferenceEquals(_activeLiveTextSession, session))
                {
                    _activeLiveTextSession = null;
                }
                try { session?.Dispose(); } catch { }
                try { snapshot?.Dispose(); } catch { }
                _isLiveTextLaunching = false;
            }
        }

        private void ClipboardColorPicker_Click(object sender, RoutedEventArgs e)
        {
            PlayTactileButtonClick();
            _ = LaunchColorPickerAsync();
        }

        private async Task LaunchColorPickerAsync()
        {
            if (_activeColorPickerSession != null)
            {
                try { _activeColorPickerSession.Dispose(); } catch { }
                _activeColorPickerSession = null;
                return;
            }

            if (_isColorPickerLaunching) return;
            _isColorPickerLaunching = true;

            ColorPickerSnapshot snapshot = null;
            ColorPickerOverlaySession session = null;

            try
            {
                if (!_isExpanded)
                {
                    _focusCoordinator.CapturePreviousForegroundWindow(_hwnd);
                }
                else
                {
                    CollapseIsland(restorePreviousFocus: false);
                    await Task.Delay(50);
                }

                var monitors = GetConnectedMonitors();
                VirtualDesktopBounds desktopBounds = ColorPickerGeometry.ComputeVirtualDesktopBounds(monitors);

                var capture = await ScreenshotService.CaptureVirtualDesktopSnapshotAsync(
                    desktopBounds.X,
                    desktopBounds.Y,
                    desktopBounds.Width,
                    desktopBounds.Height,
                    _hwnd,
                    _isRecordingActive);

                if (!capture.Ok || capture.Snapshot == null)
                {
                    ShowNotificationBanner(
                        "COLOR PICKER",
                        "Could not capture screen",
                        string.IsNullOrWhiteSpace(capture.Error) ? "Screen capture failed." : capture.Error,
                        "\uEF3C",
                        "Clipboard",
                        isPassive: false);
                    return;
                }

                snapshot = capture.Snapshot;
                if (monitors == null || monitors.Count == 0)
                {
                    monitors = new[]
                    {
                        new DisplayMonitorInfo("primary", "Display 1", snapshot.OriginX, snapshot.OriginY, snapshot.Width, snapshot.Height, true)
                    };
                }

                session = new ColorPickerOverlaySession(snapshot, monitors);
                _activeColorPickerSession = session;

                ColorPickerResult result = await session.RunAsync();

                if (result.Picked && !string.IsNullOrEmpty(result.FormattedText))
                {
                    try
                    {
                        var dp = new DataPackage();
                        dp.SetText(result.FormattedText);
                        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
                        Windows.ApplicationModel.DataTransfer.Clipboard.Flush();
                    }
                    catch { }

                    _focusCoordinator.TryRestorePreviousForegroundWindow(_hwnd, restorePreviousFocus: true);

                    var swatch = Windows.UI.Color.FromArgb(255, result.Color.R, result.Color.G, result.Color.B);
                    ShowNotificationBanner(
                        "COLOR PICKED",
                        result.FormattedText,
                        "Copied to clipboard",
                        "\uEF3C",
                        "Clipboard",
                        isPassive: false,
                        swatchColor: swatch);
                }
                else
                {
                    _focusCoordinator.TryRestorePreviousForegroundWindow(_hwnd, restorePreviousFocus: true);
                }
            }
            catch (Exception ex)
            {
                App.WriteCrashLog("Color picker failed", ex);
                _focusCoordinator.TryRestorePreviousForegroundWindow(_hwnd, restorePreviousFocus: true);
            }
            finally
            {
                if (ReferenceEquals(_activeColorPickerSession, session))
                {
                    _activeColorPickerSession = null;
                }
                try { session?.Dispose(); } catch { }
                try { snapshot?.Dispose(); } catch { }
                _isColorPickerLaunching = false;
            }
        }

        private void ClipboardSearchToggle_Click(object sender, RoutedEventArgs e)
        {
            bool isOpen = ClipboardSearchContainer?.Visibility == Visibility.Visible;
            SetClipboardSearchOpen(!isOpen);
        }

        private void ClipboardSearchBox_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Escape)
            {
                e.Handled = true;
                _suppressTextInputBlurDemote = true;
                SetClipboardSearchOpen(false);
                ClipboardSearchToggleBtn?.Focus(FocusState.Programmatic);
            }
        }

        private void ClipboardSearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!_isUiInitialized) return;
            _clipboardSearchDebounceTimer?.Stop();
            _clipboardSearchDebounceTimer?.Start();
        }

        private void ClearClipboard_Click(object sender, RoutedEventArgs e)
        {
            var removed = _allClipboardItems.Where(c => !c.IsPinned).ToList();
            _allClipboardItems.RemoveAll(c => !c.IsPinned);
            foreach (var item in removed)
            {
                DeleteOrphanedClipboardImage(item.ImagePath);
            }
            SaveClipboardHistory();
            _clipboardSearchDebounceTimer?.Stop();
            RefreshClipboardFilter();
            RecalculateTargetSize();
        }

        private static void TrySendCtrlVPaste()
        {
            try
            {
                var inputs = new INPUT[]
                {
                    new INPUT
                    {
                        type = INPUT_KEYBOARD,
                        U = new InputUnion { ki = new KEYBDINPUT { wVk = VK_CONTROL } }
                    },
                    new INPUT
                    {
                        type = INPUT_KEYBOARD,
                        U = new InputUnion { ki = new KEYBDINPUT { wVk = VK_V } }
                    },
                    new INPUT
                    {
                        type = INPUT_KEYBOARD,
                        U = new InputUnion { ki = new KEYBDINPUT { wVk = VK_V, dwFlags = KEYEVENTF_KEYUP } }
                    },
                    new INPUT
                    {
                        type = INPUT_KEYBOARD,
                        U = new InputUnion { ki = new KEYBDINPUT { wVk = VK_CONTROL, dwFlags = KEYEVENTF_KEYUP } }
                    }
                };
                SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
            }
            catch
            {
                // UIPI or OS input restrictions: keep item on clipboard and island collapsed.
            }
        }

        private void ClipboardListView_ItemClick(object sender, ItemClickEventArgs e)
        {
            RunUiAction(nameof(ClipboardListView_ItemClick), async () =>
            {
                if (e.ClickedItem is ClipboardItem item)
                {
                    bool clipboardWritten = false;
                    try
                    {
                        PlayTactileButtonClick();
                        var package = new DataPackage();
                        if (item.IsImage && !string.IsNullOrWhiteSpace(item.ImagePath) && File.Exists(item.ImagePath))
                        {
                            var storageFile = await StorageFile.GetFileFromPathAsync(item.ImagePath);
                            package.SetBitmap(Windows.Storage.Streams.RandomAccessStreamReference.CreateFromFile(storageFile));
                            package.SetStorageItems(new IStorageItem[] { storageFile });
                        }
                        else
                        {
                            package.SetText(item.Text ?? "");
                        }

                        _isSettingClipboardInternally = true;
                        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
                        Windows.ApplicationModel.DataTransfer.Clipboard.Flush();
                        clipboardWritten = true;
                        try
                        {
                            _clipboardSequenceTracker.MarkSuppressed(GetClipboardSequenceNumber());
                        }
                        catch { }
                    }
                    finally
                    {
                        _isSettingClipboardInternally = false;
                    }

                    if (clipboardWritten)
                    {
                        bool focusRestored = CollapseIsland(restorePreviousFocus: true);
                        if (focusRestored)
                        {
                            await Task.Delay(40);
                            IntPtr currentForeground = IntPtr.Zero;
                            try { currentForeground = GetForegroundWindow(); } catch { }
                            if (ClipboardCapturePolicy.ShouldInjectPaste(focusRestored, currentForeground, _hwnd))
                            {
                                TrySendCtrlVPaste();
                            }
                        }
                    }
                }
            });
        }

        private void ClipboardItem_DragStarting(UIElement sender, DragStartingEventArgs args)
        {
            RunUiAction(nameof(ClipboardItem_DragStarting), async () =>
            {
                if (sender is FrameworkElement fe && fe.Tag is string id)
                {
                    var item = _allClipboardItems.FirstOrDefault(c => c.Id == id);
                    if (item == null)
                    {
                        args.Cancel = true;
                        return;
                    }

                    _isDraggingFromShelf = true;
                    CancelPendingDragDwell();
                    args.Data.RequestedOperation = DataPackageOperation.Copy;

                    if (item.IsImage && !string.IsNullOrWhiteSpace(item.ImagePath) && File.Exists(item.ImagePath))
                    {
                        var deferral = args.GetDeferral();
                        try
                        {
                            var storageFile = await StorageFile.GetFileFromPathAsync(item.ImagePath);
                            args.Data.SetStorageItems(new IStorageItem[] { storageFile }, readOnly: false);
                            args.Data.SetBitmap(Windows.Storage.Streams.RandomAccessStreamReference.CreateFromFile(storageFile));
                        }
                        finally
                        {
                            deferral.Complete();
                        }
                    }
                    else
                    {
                        string text = item.Text ?? "";
                        args.Data.SetText(text);
                        if (Uri.TryCreate(text.Trim(), UriKind.Absolute, out Uri uri) &&
                            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                        {
                            try { args.Data.SetWebLink(uri); } catch { }
                        }
                    }
                }
            });
        }

        private void ClipboardItem_DropCompleted(UIElement sender, DropCompletedEventArgs args)
        {
            _isDraggingFromShelf = false;
            _lastExpandTick = Environment.TickCount64;
        }

        private void ToggleMaskClipboard_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement b && b.Tag is string id)
            {
                var item = _allClipboardItems.FirstOrDefault(c => c.Id == id);
                if (item != null)
                {
                    item.IsMasked = !item.IsMasked;
                    SaveClipboardHistory();
                    RefreshClipboardFilter();
                    if (!item.IsMasked && item.IsImage && ClipboardListView?.ContainerFromItem(item) != null)
                    {
                        QueueClipboardThumbnailLoad(item);
                    }
                }
            }
        }

        private void TogglePinClipboard_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement b && b.Tag is string id)
            {
                var item = _allClipboardItems.FirstOrDefault(c => c.Id == id);
                if (item != null)
                {
                    item.IsPinned = !item.IsPinned;
                    SaveClipboardHistory();
                    _clipboardSearchDebounceTimer?.Stop();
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
                    DeleteOrphanedClipboardImage(item.ImagePath);
                    SaveClipboardHistory();
                    _clipboardSearchDebounceTimer?.Stop();
                    RefreshClipboardFilter();
                    RecalculateTargetSize();
                }
            }
        }

        // ====================================================================
        // 10. CALENDAR MODULE (SINGLE-MONTH GRID + COLORFUL AGENDA)
        // ====================================================================
        private async Task LoadCalendarDataAsync()
        {
            List<PersistedCalendarEvent> loaded = null;
            try
            {
                loaded = await _jsonStore.ReadAsync(_calendarDataPath, IslandOSJsonContext.Default.ListPersistedCalendarEvent);
                if (loaded != null)
                {
                    foreach (var ev in loaded)
                    {
                        if (ev != null)
                        {
                            ev.MeetingUrl = CalendarMeetingHelper.SanitizeMeetingUrl(ev.MeetingUrl);
                        }
                    }
                }
            }
            catch { }

            await EnqueueOnUiThreadAsync(() =>
            {
                if (loaded != null)
                {
                    if (!_calendarModifiedByUser)
                    {
                        _allCalendarEvents = loaded;
                    }
                    else
                    {
                        var existingIds = new HashSet<string>(_allCalendarEvents.Select(e => e.Id));
                        foreach (var ev in loaded)
                        {
                            if (existingIds.Add(ev.Id))
                            {
                                _allCalendarEvents.Add(ev);
                            }
                        }
                    }
                }
                RebuildCalendarEventDatesIndex();
                if (_isExpanded && _activeTab == "Calendar")
                {
                    RenderCalendarSnapshot(_selectedCalendarDate, announce: false);
                }
            });
        }

        private void RebuildCalendarEventDatesIndex()
        {
            CalendarCachePolicy.RebuildEventDateIndex(_allCalendarEvents.Select(ev => ev.Date), _calendarEventDates);
        }

        private void SaveCalendarData()
        {
            try
            {
                _calendarModifiedByUser = true;
                var snapshot = _allCalendarEvents.Select(e => new PersistedCalendarEvent
                {
                    Id = e.Id,
                    Date = e.Date,
                    Title = e.Title,
                    TimeText = e.TimeText,
                    MeetingUrl = e.MeetingUrl
                }).ToList();
                _jsonStore.ScheduleSave(_calendarDataPath, snapshot, IslandOSJsonContext.Default.ListPersistedCalendarEvent);
            }
            catch { }
        }

        private void RenderCalendarSnapshot(DateTime targetDate, bool announce = true)
        {
            if (CalendarPanel == null || CalendarDateText == null) return;

            DateTime normalizedDate = targetDate.Date;
            CalendarDateText.Text = targetDate.ToString("dddd, d MMMM").ToUpperInvariant();

            var dayEvents = new List<CalendarEventItem>();
            int colorIdx = 0;

            foreach (var ev in _allCalendarEvents
                .Where(e => e.Date.Date == normalizedDate)
                .OrderBy(e => e.TimeText))
            {
                string meetingUrl = CalendarMeetingHelper.SanitizeMeetingUrl(ev.MeetingUrl);
                string tag = ExtractMeetingPlatformTag(meetingUrl);
                var c = CalendarEventPalette[colorIdx++ % CalendarEventPalette.Length];
                dayEvents.Add(new CalendarEventItem
                {
                    Id = ev.Id,
                    Title = ev.Title,
                    TimeText = string.IsNullOrWhiteSpace(ev.TimeText) ? "All day" : ev.TimeText,
                    MeetingUrl = meetingUrl,
                    TagText = tag,
                    ColorBrush = GetCachedBrush(c.A, c.R, c.G, c.B)
                });
            }

            if (_calendarAppointmentCache.TryGetAny(normalizedDate, out var cachedWinRt) && cachedWinRt != null)
            {
                foreach (var a in cachedWinRt)
                {
                    var c = CalendarEventPalette[colorIdx++ % CalendarEventPalette.Length];
                    dayEvents.Add(new CalendarEventItem
                    {
                        Id = "",
                        Title = a.Subject,
                        TimeText = a.TimeText,
                        MeetingUrl = a.MeetingUrl,
                        TagText = a.TagText,
                        ColorBrush = GetCachedBrush(c.A, c.R, c.G, c.B)
                    });
                }
            }

            _calendarList.Clear();
            foreach (var item in dayEvents) _calendarList.Add(item);

            if (CalendarEmptyStateText != null)
            {
                bool wasVisible = CalendarEmptyStateText.Visibility == Visibility.Visible;
                bool isVisible = _calendarList.Count == 0;
                CalendarEmptyStateText.Visibility = isVisible ? Visibility.Visible : Visibility.Collapsed;
                if (announce && isVisible && !wasVisible)
                {
                    _accessibilityAnnouncer?.AnnounceStatus(CalendarEmptyStateText.Text, "islandos-calendar-status");
                }
            }
            if (CalendarListView != null) CalendarListView.Visibility = _calendarList.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

            if (_isCalendarGridView)
            {
                GenerateSingleMonthGrid();
            }

            if (_isExpanded && _activeTab == "Calendar")
            {
                RecalculateTargetSize();
            }
        }

        private void RefreshCalendarUI(bool announce = true)
        {
            if (CalendarPanel == null || CalendarDateText == null) return;

            DateTime targetDate = _selectedCalendarDate;
            DateTime normalizedDate = targetDate.Date;
            DateTime nowUtc = DateTime.UtcNow;

            // Render local persisted events and any cached WinRT appointments synchronously first
            RenderCalendarSnapshot(targetDate, announce);

            // Bump request version so any in-flight WinRT query for an older date/state is discarded
            long requestVersion = ++_calendarRefreshVersion;

            // Skip WinRT IPC when the selected date already has a fresh cache entry
            if (_calendarAppointmentCache.TryGetFresh(normalizedDate, nowUtc, out _))
            {
                return;
            }

            // Respect retry backoff when AppointmentStore acquisition previously failed
            if (_cachedAppointmentStore == null &&
                !CalendarCachePolicy.ShouldRetryStoreRequest(_calendarStoreLastFailureUtc, nowUtc, CalendarCachePolicy.DefaultStoreRetryBackoff))
            {
                return;
            }

            RunUiAction(nameof(RefreshCalendarUI), async () =>
            {
                try
                {
                    var store = _cachedAppointmentStore;
                    if (store == null)
                    {
                        store = await Windows.ApplicationModel.Appointments.AppointmentManager.RequestStoreAsync(
                            Windows.ApplicationModel.Appointments.AppointmentStoreAccessType.AllCalendarsReadOnly);
                        if (store == null)
                        {
                            _calendarStoreLastFailureUtc = DateTime.UtcNow;
                            return;
                        }

                        _cachedAppointmentStore = store;
                        _calendarStoreLastFailureUtc = null;
                    }

                    var appts = await store.FindAppointmentsAsync(normalizedDate, TimeSpan.FromDays(1));
                    var fetched = new List<CachedWinRtAppointment>(appts?.Count ?? 0);
                    if (appts != null)
                    {
                        List<ScheduledMeetingEntry> todayCache = normalizedDate == DateTime.Today
                            ? new List<ScheduledMeetingEntry>()
                            : null;
                        foreach (var a in appts)
                        {
                            string combined = $"{a.Subject} {a.Location} {a.Details}";
                            string url = ExtractUrl(combined);
                            string tag = ExtractMeetingPlatformTag(url);
                            fetched.Add(new CachedWinRtAppointment(
                                a.Subject,
                                a.AllDay ? "All day" : a.StartTime.ToString("HH:mm"),
                                url,
                                tag));

                            todayCache?.Add(new ScheduledMeetingEntry(
                                Id: a.LocalId ?? "",
                                Date: normalizedDate,
                                Title: a.Subject ?? "",
                                TimeText: a.AllDay ? "All day" : a.StartTime.LocalDateTime.ToString("HH:mm"),
                                MeetingUrl: url,
                                IsAllDay: a.AllDay,
                                ExplicitStartTime: a.AllDay ? null : a.StartTime.LocalDateTime));
                        }

                        if (todayCache != null)
                        {
                            _cachedWindowsAppointments = todayCache;
                            _cachedWindowsAppointmentsDate = DateTime.Today;
                            _lastWindowsAppointmentsFetchTick = Environment.TickCount64;
                        }
                    }

                    _calendarAppointmentCache.Set(normalizedDate, fetched, DateTime.UtcNow);

                    if (!CalendarCachePolicy.IsResponseCurrent(
                        requestVersion,
                        _calendarRefreshVersion,
                        normalizedDate,
                        _selectedCalendarDate))
                    {
                        return;
                    }

                    RenderCalendarSnapshot(_selectedCalendarDate, announce);
                }
                catch
                {
                    _cachedAppointmentStore = null;
                    _calendarStoreLastFailureUtc = DateTime.UtcNow;
                }
            });
        }

        private string ExtractUrl(string text)
        {
            return CalendarCachePolicy.ExtractUrl(text);
        }

        private string ExtractMeetingPlatformTag(string url)
        {
            return CalendarMeetingHelper.ExtractMeetingPlatformTag(url);
        }

        private void AddCalendarEvent_Click(object sender, RoutedEventArgs e)
        {
            ValidationResult titleValidation = FormInputValidator.ValidateCalendarTitle(CalendarEventTitleBox.Text);
            if (!titleValidation.IsValid)
            {
                _formValidationPresenter?.ShowError(
                    CalendarFormErrorText,
                    titleValidation,
                    CalendarEventTitleBox,
                    moveFocus: true);
                return;
            }

            ValidationResult timeValidation = FormInputValidator.ValidateCalendarTime(CalendarEventTimeBox.Text);
            if (!timeValidation.IsValid)
            {
                _formValidationPresenter?.ShowError(
                    CalendarFormErrorText,
                    timeValidation,
                    CalendarEventTimeBox,
                    moveFocus: true);
                return;
            }

            _formValidationPresenter?.ClearError(CalendarFormErrorText);

            string rawTitle = titleValidation.NormalizedValue;
            string url = ExtractUrl(rawTitle);
            string cleanTitle = rawTitle;
            if (!string.IsNullOrEmpty(url) && rawTitle.Length > url.Length)
            {
                cleanTitle = rawTitle.Replace(url, "").Trim();
            }

            string timeStr = timeValidation.NormalizedValue;

            _allCalendarEvents.Add(new PersistedCalendarEvent
            {
                Id = Guid.NewGuid().ToString(),
                Date = _selectedCalendarDate.Date,
                Title = cleanTitle,
                TimeText = timeStr,
                MeetingUrl = url
            });
            _calendarEventDates.Add(_selectedCalendarDate.Date);

            CalendarEventTitleBox.Text = "";
            CalendarEventTimeBox.Text = "";
            SaveCalendarData();
            RefreshCalendarUI();
        }

        private void CalendarEventInput_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Enter)
            {
                e.Handled = true;
                AddCalendarEvent_Click(null, null);
            }
        }

        private void CalendarEventInput_TextChanged(object sender, TextChangedEventArgs e)
        {
            _formValidationPresenter?.ClearError(CalendarFormErrorText);
        }

        private void DeleteCalendarEvent_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && b.Tag is string id && !string.IsNullOrEmpty(id))
            {
                _allCalendarEvents.RemoveAll(ev => ev.Id == id);
                RebuildCalendarEventDatesIndex();
                SaveCalendarData();
                RefreshCalendarUI();
            }
        }

        private void JoinMeeting_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(JoinMeeting_Click), async () =>
            {
                string url = (sender as Button)?.Tag as string;
                ValidationResult urlValidation = FormInputValidator.ValidateMeetingUrl(url);
                if (!urlValidation.IsValid || !CalendarMeetingHelper.TryParseAllowedMeetingUri(urlValidation.NormalizedValue, out Uri uri))
                {
                    _formValidationPresenter?.ShowError(
                        CalendarFormErrorText,
                        urlValidation.IsValid
                            ? ValidationResult.Failure(
                                "Meeting link",
                                "Meeting link is not a valid https:// URL.",
                                "Check that the URL starts with https:// and try again.")
                            : urlValidation,
                        targetControl: sender as Control,
                        moveFocus: false);
                    return;
                }

                _formValidationPresenter?.ClearError(CalendarFormErrorText);
                try
                {
                    bool launched = await Launcher.LaunchUriAsync(uri);
                    if (!launched)
                    {
                        _formValidationPresenter?.ShowError(
                            CalendarFormErrorText,
                            ValidationResult.Failure(
                                "Meeting link",
                                "Could not open the meeting link.",
                                "Check that the https:// URL is valid and a browser is available."),
                            targetControl: sender as Control,
                            moveFocus: false);
                    }
                }
                catch
                {
                    _formValidationPresenter?.ShowError(
                        CalendarFormErrorText,
                        ValidationResult.Failure(
                            "Meeting link",
                            "Could not open the meeting link.",
                            "Check that the https:// URL is valid and try again."),
                        targetControl: sender as Control,
                        moveFocus: false);
                }
            });
        }

        private void SyncCalendarViewButtonsUI()
        {
            if (CalendarListViewBtn != null) CalendarListViewBtn.IsChecked = !_isCalendarGridView;
            if (CalendarGridViewBtn != null) CalendarGridViewBtn.IsChecked = _isCalendarGridView;
        }

        private void CalendarViewToggle_Click(object sender, RoutedEventArgs e)
        {
            if (sender is RadioButton b && b.Tag is string tag)
            {
                _isCalendarGridView = tag == "Grid";

                CalendarAgendaContainer.Visibility = _isCalendarGridView ? Visibility.Collapsed : Visibility.Visible;
                CalendarGridView.Visibility = _isCalendarGridView ? Visibility.Visible : Visibility.Collapsed;
                SyncCalendarViewButtonsUI();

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

        private static readonly Thickness MonthGridCellMargin = new Thickness(0, 2, 0, 2);
        private static readonly Thickness MonthGridZeroPadding = new Thickness(0);
        private static readonly Thickness MonthGridDayTextWithDotMargin = new Thickness(0, 0, 0, 4);
        private static readonly Thickness MonthGridDayTextNoDotMargin = new Thickness(0);
        private static readonly Thickness MonthGridDotMargin = new Thickness(0, 0, 0, 3);
        private static readonly CornerRadius MonthGridCellCornerRadius = new CornerRadius(9);

        private void EnsureMonthGridInitialized()
        {
            if (SingleMonthGrid == null) return;
            if (_monthGridCells != null && SingleMonthGrid.Children.Count > 0) return;

            for (int i = 0; i < CalendarCachePolicy.MonthGridColumns; i++)
                SingleMonthGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            for (int i = 0; i < CalendarCachePolicy.MonthGridTotalRows; i++)
                SingleMonthGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var headerBrush = GetCachedBrush(255, 56, 189, 248);
            var cellStyle = Application.Current.Resources["IslandCardButtonStyle"] as Style;
            var transparentBrush = GetCachedBrush(0, 0, 0, 0);
            var whiteBrush = GetCachedBrush(255, 255, 255, 255);

            for (int i = 0; i < CalendarCachePolicy.WeekdayHeaders.Length; i++)
            {
                var header = new TextBlock
                {
                    Text = CalendarCachePolicy.WeekdayHeaders[i],
                    Foreground = headerBrush,
                    FontSize = 12,
                    FontWeight = Microsoft.UI.Text.FontWeights.Bold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 0, 0, 8)
                };
                Grid.SetColumn(header, i);
                Grid.SetRow(header, 0);
                SingleMonthGrid.Children.Add(header);
            }

            _monthGridCells = new MonthGridCell[CalendarCachePolicy.MonthGridCellCount];
            int idx = 0;
            for (int r = 1; r < CalendarCachePolicy.MonthGridTotalRows; r++)
            {
                for (int c = 0; c < CalendarCachePolicy.MonthGridColumns; c++)
                {
                    var dayText = new TextBlock
                    {
                        FontSize = 13,
                        FontWeight = Microsoft.UI.Text.FontWeights.Normal,
                        Foreground = whiteBrush,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = MonthGridDayTextNoDotMargin
                    };

                    var dot = new Microsoft.UI.Xaml.Shapes.Ellipse
                    {
                        Width = 4,
                        Height = 4,
                        Fill = headerBrush,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Bottom,
                        Margin = MonthGridDotMargin,
                        Visibility = Visibility.Collapsed
                    };

                    var inner = new Grid();
                    inner.Children.Add(dayText);
                    inner.Children.Add(dot);

                    var cellButton = new Button
                    {
                        Style = cellStyle,
                        CornerRadius = MonthGridCellCornerRadius,
                        Width = 36,
                        Height = 30,
                        Margin = MonthGridCellMargin,
                        Padding = MonthGridZeroPadding,
                        Background = transparentBrush,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        HorizontalContentAlignment = HorizontalAlignment.Stretch,
                        VerticalContentAlignment = VerticalAlignment.Stretch,
                        Content = inner
                    };
                    IslandStyling.SetSkipDepthStyling(cellButton, true);
                    cellButton.Click += CalendarGridCell_Click;

                    Grid.SetRow(cellButton, r);
                    Grid.SetColumn(cellButton, c);
                    SingleMonthGrid.Children.Add(cellButton);

                    _monthGridCells[idx++] = new MonthGridCell
                    {
                        Button = cellButton,
                        DayText = dayText,
                        EventDot = dot
                    };
                }
            }
        }

        private void CalendarGridCell_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button cellButton && cellButton.Tag is DateTime cellDate)
            {
                _selectedCalendarDate = cellDate;
                _isCalendarGridView = false;
                CalendarAgendaContainer.Visibility = Visibility.Visible;
                CalendarGridView.Visibility = Visibility.Collapsed;
                SyncCalendarViewButtonsUI();
                RefreshCalendarUI();
            }
        }

        private void GenerateSingleMonthGrid()
        {
            if (SingleMonthGrid == null || SingleMonthText == null) return;

            EnsureMonthGridInitialized();
            if (_monthGridCells == null) return;

            SingleMonthText.Text = _currentGridMonth.ToString("MMMM yyyy");

            CalendarCachePolicy.GenerateMonthGridDates(_currentGridMonth, _monthGridDatesBuffer);
            DateTime today = DateTime.Today;
            DateTime selectedDate = _selectedCalendarDate.Date;
            int currentMonth = _currentGridMonth.Month;

            var brushTodayBg = GetCachedBrush(255, 2, 132, 199);
            var brushSelectedBg = GetCachedBrush(55, 56, 189, 248);
            var brushTransparent = GetCachedBrush(0, 0, 0, 0);
            var brushWhite = GetCachedBrush(255, 255, 255, 255);
            var brushMutedDay = GetCachedBrush(255, 71, 85, 105);
            var brushEventDot = GetCachedBrush(255, 56, 189, 248);

            for (int i = 0; i < CalendarCachePolicy.MonthGridCellCount; i++)
            {
                DateTime cellDate = _monthGridDatesBuffer[i];
                bool isCurrentMonth = cellDate.Month == currentMonth;
                bool isToday = cellDate == today;
                bool isSelected = cellDate == selectedDate;
                bool hasEvent = _calendarEventDates.Contains(cellDate);

                MonthGridCell cell = _monthGridCells[i];
                cell.Button.Tag = cellDate;
                cell.Button.Background = isToday
                    ? brushTodayBg
                    : (isSelected ? brushSelectedBg : brushTransparent);
                AutomationProperties.SetName(cell.Button, cellDate.ToString("D"));
                AutomationProperties.SetHelpText(cell.Button, hasEvent ? "Has scheduled events" : "No scheduled events");

                cell.DayText.Text = CalendarCachePolicy.FormatDayNumber(cellDate.Day);
                cell.DayText.FontWeight = (isToday || isSelected)
                    ? Microsoft.UI.Text.FontWeights.Bold
                    : Microsoft.UI.Text.FontWeights.Normal;
                cell.DayText.Foreground = (isToday || isCurrentMonth)
                    ? brushWhite
                    : brushMutedDay;
                cell.DayText.Margin = hasEvent ? MonthGridDayTextWithDotMargin : MonthGridDayTextNoDotMargin;

                cell.EventDot.Visibility = hasEvent ? Visibility.Visible : Visibility.Collapsed;
                if (hasEvent)
                {
                    cell.EventDot.Fill = isToday ? brushWhite : brushEventDot;
                }
            }
        }

        // ====================================================================
        // 11. POMODORO / FOCUS MODULE (RING + MODE SWITCH + ETA + LIVE STEPPERS)
        // ====================================================================
        private static readonly int[] FocusPresetMinutes = { 15, 25, 45, 60 };
        private static readonly int[] BreakPresetMinutes = { 5, 10, 15, 20 };

        private int GetActivePhaseMinutes() => _isBreakPhase ? _customBreakMinutes : _customFocusMinutes;

        private void SyncFocusCountdownVisuals(bool announce = true)
        {
            int activeMins = Math.Clamp(GetActivePhaseMinutes(), 1, _isBreakPhase ? 60 : 240);
            int m = Math.Max(0, _timeRemaining) / 60;
            int s = Math.Max(0, _timeRemaining) % 60;

            if (TimerText != null) TimerText.Text = $"{m:D2}:{s:D2}";

            int total = Math.Max(1, _currentPhaseTotalSeconds > 0 ? _currentPhaseTotalSeconds : activeMins * 60);
            double pct = Math.Clamp((_timeRemaining * 100.0) / total, 0.0, 100.0);

            var accent = _isBreakPhase
                ? GetCachedBrush(255, 16, 185, 129)   // Emerald for Break
                : GetCachedBrush(255, 245, 158, 11);  // Amber for Focus
            var accentText = _isBreakPhase
                ? GetCachedBrush(255, 110, 231, 183)
                : GetCachedBrush(255, 251, 191, 36);

            if (FocusProgressRing != null)
            {
                FocusProgressRing.Value = pct;
                FocusProgressRing.Foreground = accent;
                AutomationHelper.SetProgressAccessibility(
                    FocusProgressRing,
                    _isBreakPhase ? "Break timer progress" : "Focus timer progress");
            }

            if (TimerEtaText != null)
            {
                if (_isTimerRunning && _timeRemaining > 0)
                {
                    TimerEtaText.Text = $"Ends {DateTime.Now.AddSeconds(_timeRemaining):h:mm tt}";
                }
                else if (_timeRemaining > 0 && _timeRemaining < total)
                {
                    TimerEtaText.Text = "Paused";
                }
                else
                {
                    TimerEtaText.Text = $"{activeMins} min";
                }
            }

            if (TimerStatus != null)
            {
                if (_isTimerRunning)
                {
                    TimerStatus.Text = "Running";
                    TimerStatus.Foreground = accentText;
                }
                else if (_timeRemaining > 0 && _timeRemaining < total)
                {
                    TimerStatus.Text = "Paused";
                    TimerStatus.Foreground = GetCachedBrush(255, 203, 213, 225);
                }
                else
                {
                    TimerStatus.Text = "Ready";
                    TimerStatus.Foreground = GetCachedBrush(255, 142, 149, 162);
                }

                string formattedTimerStatus = AccessibilityAnnouncementPolicy.FormatTimerStatus(
                    _isTimerRunning,
                    _isBreakPhase,
                    _timeRemaining,
                    total);
                if (!string.Equals(formattedTimerStatus, _lastAnnouncedTimerStatus, StringComparison.Ordinal))
                {
                    bool hadPrevious = _lastAnnouncedTimerStatus != null;
                    _lastAnnouncedTimerStatus = formattedTimerStatus;
                    if (announce && hadPrevious)
                    {
                        _accessibilityAnnouncer?.AnnounceStatus(
                            formattedTimerStatus,
                            "islandos-timer-status",
                            actionCompleted: true);
                    }
                }
            }

            if (PomodoroPlayPauseBtn != null)
            {
                PomodoroPlayPauseBtn.Glyph = _isTimerRunning ? "\uE769" : "\uF5B0";
                PomodoroPlayPauseBtn.Background = accent;
                AutomationHelper.UpdatePomodoroPlayPauseButton(PomodoroPlayPauseBtn, _isTimerRunning, _isBreakPhase);
            }

            if (FocusModeBtn != null)
            {
                bool active = !_isBreakPhase;
                FocusModeBtn.Background = active ? GetCachedBrush(0xFF, 0x24, 0x26, 0x2C) : GetCachedBrush(0, 0, 0, 0);
                FocusModeBtn.BorderBrush = GetCachedBrush(0, 0, 0, 0);
                FocusModeBtn.Foreground = active ? GetCachedBrush(255, 251, 191, 36) : GetCachedBrush(255, 142, 149, 162);
            }

            if (BreakModeBtn != null)
            {
                bool active = _isBreakPhase;
                BreakModeBtn.Background = active ? GetCachedBrush(0xFF, 0x24, 0x26, 0x2C) : GetCachedBrush(0, 0, 0, 0);
                BreakModeBtn.BorderBrush = GetCachedBrush(0, 0, 0, 0);
                BreakModeBtn.Foreground = active ? GetCachedBrush(255, 110, 231, 183) : GetCachedBrush(255, 142, 149, 162);
            }

            int[] presets = _isBreakPhase ? BreakPresetMinutes : FocusPresetMinutes;
            Button[] presetButtons = { FocusPresetBtn0, FocusPresetBtn1, FocusPresetBtn2, FocusPresetBtn3 };
            for (int i = 0; i < presetButtons.Length; i++)
            {
                var btn = presetButtons[i];
                if (btn == null) continue;
                int p = presets[i];
                btn.Tag = p.ToString();
                btn.Content = $"{p}m";
                bool selected = activeMins == p;
                btn.Background = selected ? GetCachedBrush(0xFF, 0x24, 0x26, 0x2C) : GetCachedBrush(0xFF, 0x1E, 0x20, 0x26);
                btn.BorderBrush = GetCachedBrush(0, 0, 0, 0);
                btn.Foreground = selected ? accentText : GetCachedBrush(255, 203, 213, 225);
            }

            if (CustomFocusMinutesBox != null
                && CustomFocusMinutesBox.FocusState == FocusState.Unfocused
                && !(_formValidationPresenter?.HasError(PomodoroFormErrorText) ?? false))
            {
                CustomFocusMinutesBox.Text = activeMins.ToString();
            }

            UpdateMoreTabsButtonVisualState(_activeTab);
        }

        private void SetCustomPhaseMinutes(int minutes, bool isBreak)
        {
            int clamped = Math.Clamp(minutes, 1, isBreak ? 60 : 240);
            if (isBreak) _customBreakMinutes = clamped;
            else _customFocusMinutes = clamped;

            _isBreakPhase = isBreak;
            _pomodoroTimer?.Stop();
            _isTimerRunning = false;
            _timeRemaining = clamped * 60;
            _currentPhaseTotalSeconds = _timeRemaining;

            _formValidationPresenter?.ClearError(PomodoroFormErrorText);
            if (CustomFocusMinutesBox != null) CustomFocusMinutesBox.Text = clamped.ToString();
            SaveSettings();
            SyncFocusCountdownVisuals();
            UpdateCollapsedState();
        }

        private void SetCustomFocusMinutes(int minutes) => SetCustomPhaseMinutes(minutes, isBreak: false);

        private void FocusModeSwitch_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && b.Tag is string tag)
            {
                bool toBreak = string.Equals(tag, "Break", StringComparison.OrdinalIgnoreCase);
                if (toBreak == _isBreakPhase && !_isTimerRunning) return;
                _pomodoroTimer?.Stop();
                _isTimerRunning = false;
                _isBreakPhase = toBreak;
                _timeRemaining = GetActivePhaseMinutes() * 60;
                _currentPhaseTotalSeconds = _timeRemaining;
                _formValidationPresenter?.ClearError(PomodoroFormErrorText);
                if (CustomFocusMinutesBox != null) CustomFocusMinutesBox.Text = GetActivePhaseMinutes().ToString();
                SyncFocusCountdownVisuals();
                UpdateCollapsedState();
            }
        }

        private void FocusPreset_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && b.Tag is string tagStr && int.TryParse(tagStr, out int mins))
            {
                SetCustomPhaseMinutes(mins, _isBreakPhase);
            }
        }

        private void AdjustFocusTime_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && b.Tag is string deltaStr && int.TryParse(deltaStr, out int delta))
            {
                if (_isTimerRunning)
                {
                    _timeRemaining = Math.Clamp(_timeRemaining + delta * 60, 60, 240 * 60);
                    _currentPhaseTotalSeconds = Math.Max(_currentPhaseTotalSeconds, _timeRemaining);
                    SyncFocusCountdownVisuals();
                    UpdateCollapsedState();
                }
                else
                {
                    SetCustomPhaseMinutes(GetActivePhaseMinutes() + delta, _isBreakPhase);
                }
            }
        }

        private void ApplyCustomFocusBoxInput(bool moveFocusOnError = true)
        {
            int maxMinutes = _isBreakPhase ? 60 : FormInputValidator.DefaultMaxPomodoroMinutes;
            ValidationResult validation = FormInputValidator.ValidatePomodoroMinutes(
                CustomFocusMinutesBox.Text,
                FormInputValidator.DefaultMinPomodoroMinutes,
                maxMinutes,
                fallbackMinutes: GetActivePhaseMinutes());

            if (!validation.IsValid)
            {
                _formValidationPresenter?.ShowError(
                    PomodoroFormErrorText,
                    validation,
                    CustomFocusMinutesBox,
                    moveFocus: moveFocusOnError);
                return;
            }

            _formValidationPresenter?.ClearError(PomodoroFormErrorText);
            SetCustomPhaseMinutes(int.Parse(validation.NormalizedValue, System.Globalization.CultureInfo.InvariantCulture), _isBreakPhase);
        }

        private void CustomFocusMinutesBox_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Enter)
            {
                e.Handled = true;
                ApplyCustomFocusBoxInput(moveFocusOnError: true);
            }
        }

        private void CustomFocusMinutesBox_LostFocus(object sender, RoutedEventArgs e)
        {
            ApplyCustomFocusBoxInput(moveFocusOnError: false);
        }

        private void CustomFocusMinutesBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            _formValidationPresenter?.ClearError(PomodoroFormErrorText);
        }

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
                    _timeRemaining = GetActivePhaseMinutes() * 60;
                    _currentPhaseTotalSeconds = _timeRemaining;
                }
                _pomodoroTimer.Start();
                _isTimerRunning = true;
            }
            SyncFocusCountdownVisuals();
            UpdateCollapsedState();
        }

        private void ResetTimer_Click(object sender, RoutedEventArgs e)
        {
            _pomodoroTimer.Stop();
            _isTimerRunning = false;
            _timeRemaining = GetActivePhaseMinutes() * 60;
            _currentPhaseTotalSeconds = _timeRemaining;
            SyncFocusCountdownVisuals();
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
                SyncFocusCountdownVisuals();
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

            if (!_isBreakPhase)
            {
                _completedPomodoros = (_completedPomodoros % 4) + 1;
                UpdatePomodoroDotsUI();

                _isBreakPhase = true;
                _timeRemaining = _customBreakMinutes * 60;
                _currentPhaseTotalSeconds = _timeRemaining;

                if (notify)
                {
                    ShowNotificationBanner("FOCUS TIMER", "Focus session complete", $"Time for a {_customBreakMinutes}-minute break.", "\uE916", "Pomodoro");
                }
            }
            else
            {
                _isBreakPhase = false;
                _timeRemaining = _customFocusMinutes * 60;
                _currentPhaseTotalSeconds = _timeRemaining;

                if (notify)
                {
                    ShowNotificationBanner("FOCUS TIMER", "Break finished", $"Ready for your next {_customFocusMinutes}-minute session.", "\uE916", "Pomodoro");
                }
            }
            SyncFocusCountdownVisuals();
            UpdateCollapsedState();
        }

        private void UpdatePomodoroDotsUI()
        {
            if (PomoDot0 == null || PomoDot1 == null || PomoDot2 == null || PomoDot3 == null) return;
            Border[] dots = { PomoDot0, PomoDot1, PomoDot2, PomoDot3 };
            for (int i = 0; i < dots.Length; i++)
            {
                bool completed = i < _completedPomodoros;
                if (completed)
                {
                    dots[i].Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 245, 158, 11));
                    dots[i].BorderThickness = new Thickness(0);
                    var checkIcon = new FontIcon
                    {
                        Glyph = "\uE73E",
                        FontSize = 9,
                        Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 11, 12, 16)),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    AutomationHelper.SetDecorative(checkIcon);
                    dots[i].Child = checkIcon;
                }
                else
                {
                    dots[i].Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                    dots[i].BorderBrush = GetCachedBrush(IslandContrastTokens.PomodoroSessionRing);
                    dots[i].BorderThickness = new Thickness(1.5);
                    dots[i].Child = null;
                }
            }
        }

        // ====================================================================
        // 12. REAL-LIFE SHELF MODULE (UNLIMITED ITEMS + DRAG-OUT COPY REPEATEDLY)
        // ====================================================================
        private async Task LoadShelfAsync()
        {
            List<string> data = null;
            try
            {
                data = await _jsonStore.ReadAsync(_shelfDataPath, IslandOSJsonContext.Default.ListString);
            }
            catch { }

            if (data == null)
            {
                return;
            }

            await EnqueueOnUiThreadAsync(() =>
            {
                if (!_shelfModifiedByUser && !_shelfController.IsHydrated)
                {
                    _shelfController.LoadPersistedPaths(data);
                }
                else
                {
                    _shelfController.AddFiles(data);
                    if (_shelfController.IsHydrated)
                    {
                        UpdateShelfHeaderAndSize(announce: false);
                        _ = PruneMissingShelfFilesAsync();
                        if (_isExpanded && _activeTab == "Shelf")
                        {
                            EnsureShelfThumbnailsLoaded();
                        }
                    }
                }
            });
        }

        private void SaveShelf()
        {
            try
            {
                _shelfModifiedByUser = true;
                var snapshot = new List<string>(_shelfController.Files);
                _jsonStore.ScheduleSave(_shelfDataPath, snapshot, IslandOSJsonContext.Default.ListString);
            }
            catch { }
        }

        private void EnsureShelfHydrated()
        {
            if (!_shelfController.EnsureHydrated())
            {
                return;
            }

            UpdateShelfHeaderAndSize(recalculateSize: false, announce: false);
            _ = PruneMissingShelfFilesAsync();
        }

        private async Task PruneMissingShelfFilesAsync()
        {
            if (_shelfPruneInFlight || _shelfController.FileCount == 0)
            {
                return;
            }

            _shelfPruneInFlight = true;
            try
            {
                var missingPaths = await _shelfController.FindMissingFilesAsync();
                if (missingPaths.Count == 0)
                {
                    return;
                }

                DispatcherQueue.TryEnqueue(() =>
                {
                    var removedItems = _shelfController.RemoveFiles(missingPaths);
                    foreach (var item in removedItems)
                    {
                        _shelfThumbnailLoader.CancelSlot(item);
                        item.Thumbnail = null;
                    }

                    foreach (var path in missingPaths)
                    {
                        _shelfThumbnailLoader.RemoveCached(path);
                    }

                    if (removedItems.Count > 0 || missingPaths.Count > 0)
                    {
                        SaveShelf();
                        UpdateShelfHeaderAndSize();
                    }
                });
            }
            catch { }
            finally
            {
                _shelfPruneInFlight = false;
            }
        }

        private void UpdateShelfHeaderAndSize(bool recalculateSize = true, bool announce = true)
        {
            if (ShelfStatusText != null)
            {
                string nextStatus = _shelfController.StatusText;
                ShelfStatusText.Text = nextStatus;
                if (!string.Equals(nextStatus, _lastAnnouncedShelfStatus, StringComparison.Ordinal))
                {
                    bool hadPrevious = _lastAnnouncedShelfStatus != null;
                    _lastAnnouncedShelfStatus = nextStatus;
                    if (announce && hadPrevious)
                    {
                        _accessibilityAnnouncer?.AnnounceStatus(nextStatus, "islandos-shelf-status", actionCompleted: true);
                    }
                }
            }
            if (ClearShelfBtn != null) ClearShelfBtn.Visibility = _shelfController.FileCount > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (ZipAllShelfBtn != null) ZipAllShelfBtn.IsEnabled = !_shelfActionInProgress && _shelfController.CanZipAll;

            if (recalculateSize && _isExpanded && _activeTab == "Shelf")
            {
                RecalculateTargetSize();
            }
        }

        private void ShowShelfStatusFeedback(string message, bool announce = true)
        {
            if (string.IsNullOrWhiteSpace(message))
            {
                return;
            }

            if (ShelfStatusText != null)
            {
                ShelfStatusText.Text = message;
            }

            if (announce && !string.Equals(message, _lastAnnouncedShelfStatus, StringComparison.Ordinal))
            {
                _lastAnnouncedShelfStatus = message;
                _accessibilityAnnouncer?.AnnounceStatus(message, "islandos-shelf-status", actionCompleted: true);
            }
        }

        private void StageGeneratedShelfFile(string outputPath, string statusMessage)
        {
            if (!string.IsNullOrWhiteSpace(outputPath))
            {
                EnsureShelfHydrated();
                var added = _shelfController.AddFiles(new[] { outputPath });
                if (added.Count > 0)
                {
                    SaveShelf();
                }
                UpdateShelfHeaderAndSize(recalculateSize: true, announce: false);
            }

            ShowShelfStatusFeedback(statusMessage);
        }

        private void ShelfItemsRepeater_ElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
        {
            if (args.Index < 0 || args.Index >= _shelfController.Items.Count)
            {
                return;
            }

            var item = _shelfController.Items[args.Index];
            _realizedShelfElements[args.Element] = item;

            if (item.IsAddTile)
            {
                return;
            }

            _ = LoadCardThumbnailAsync(item);
        }

        private void ShelfItemsRepeater_ElementClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
        {
            if (!_realizedShelfElements.Remove(args.Element, out var item))
            {
                item = (args.Element as FrameworkElement)?.DataContext as ShelfCardItem;
            }

            if (item != null && !item.IsAddTile)
            {
                _shelfThumbnailLoader.CancelSlot(item);
                item.Thumbnail = null;
            }
        }

        private void ReleaseHiddenShelfThumbnails()
        {
            _shelfThumbnailLoader.CancelAll();
            for (int i = 0; i < _shelfController.Items.Count; i++)
            {
                var item = _shelfController.Items[i];
                if (item != null && !item.IsAddTile && item.Thumbnail != null)
                {
                    item.Thumbnail = null;
                }
            }
            _shelfThumbnailLoader.ClearCache();
        }

        private void EnsureShelfThumbnailsLoaded()
        {
            if (_realizedShelfElements.Count == 0)
            {
                return;
            }

            foreach (var item in _realizedShelfElements.Values.ToArray())
            {
                if (item != null && !item.IsAddTile && item.Thumbnail == null)
                {
                    _ = LoadCardThumbnailAsync(item);
                }
            }
        }

        private Task LoadCardThumbnailAsync(ShelfCardItem item)
        {
            if (item == null || item.IsAddTile || string.IsNullOrWhiteSpace(item.FilePath))
            {
                return Task.CompletedTask;
            }

            return _shelfThumbnailLoader.RequestThumbnailAsync(
                slotKey: item,
                path: item.FilePath,
                fetchAsync: FetchShellThumbnailAsync,
                onThumbnailReady: bmp => item.Thumbnail = bmp,
                isStillBound: path =>
                    StringComparer.OrdinalIgnoreCase.Equals(item.FilePath, path) &&
                    _realizedShelfElements.ContainsValue(item),
                onFetchFailed: (failedPath, _ex) =>
                {
                    item.Thumbnail = null;
                    _ = HandleMissingShelfFileAsync(failedPath);
                });
        }

        private async Task<BitmapImage> FetchShellThumbnailAsync(string path, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var file = await StorageFile.GetFileFromPathAsync(path).AsTask(ct);
            ct.ThrowIfCancellationRequested();
            using var thumb = await file.GetThumbnailAsync(ThumbnailMode.SingleItem, 256, ThumbnailOptions.ResizeThumbnail).AsTask(ct);
            ct.ThrowIfCancellationRequested();
            if (thumb == null)
            {
                return null;
            }

            var bmp = new BitmapImage();
            await bmp.SetSourceAsync(thumb).AsTask(ct);
            ct.ThrowIfCancellationRequested();
            return bmp;
        }

        private async Task HandleMissingShelfFileAsync(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;

            try
            {
                bool exists = await Task.Run(() => File.Exists(path));
                if (exists) return;

                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_shelfController.RemoveFile(path, out var removed))
                    {
                        if (removed != null)
                        {
                            _shelfThumbnailLoader.CancelSlot(removed);
                            removed.Thumbnail = null;
                        }
                        _shelfThumbnailLoader.RemoveCached(path);
                        SaveShelf();
                        UpdateShelfHeaderAndSize();
                    }
                });
            }
            catch { }
        }

        private void CopyShelfItem_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(CopyShelfItem_Click), async () =>
            {
                if ((sender as FrameworkElement)?.DataContext is not ShelfCardItem item || item.IsAddTile)
                {
                    return;
                }

                if (string.IsNullOrWhiteSpace(item.FilePath))
                {
                    return;
                }

                bool exists = await Task.Run(() => File.Exists(item.FilePath));
                if (!exists)
                {
                    _ = HandleMissingShelfFileAsync(item.FilePath);
                    return;
                }

                _isSettingClipboardInternally = true;
                try
                {
                    PlayTactileButtonClick();
                    var storageFile = await StorageFile.GetFileFromPathAsync(item.FilePath);
                    var package = new DataPackage
                    {
                        RequestedOperation = DataPackageOperation.Copy
                    };
                    package.SetStorageItems(new IStorageItem[] { storageFile }, readOnly: false);
                    Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
                    Windows.ApplicationModel.DataTransfer.Clipboard.Flush();
                    try { _clipboardSequenceTracker.MarkSuppressed(GetClipboardSequenceNumber()); } catch { }
                }
                catch (FileNotFoundException)
                {
                    _ = HandleMissingShelfFileAsync(item.FilePath);
                }
                finally
                {
                    _isSettingClipboardInternally = false;
                }
            });
        }

        private void RemoveShelfItem_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.DataContext is not ShelfCardItem item || item.IsAddTile)
            {
                return;
            }

            _shelfThumbnailLoader.CancelSlot(item);
            item.Thumbnail = null;
            _shelfThumbnailLoader.RemoveCached(item.FilePath);

            if (_shelfController.RemoveFile(item.FilePath, out _))
            {
                SaveShelf();
                UpdateShelfHeaderAndSize();
            }
        }

        private void ShelfCard_DragStarting(UIElement sender, DragStartingEventArgs args)
        {
            RunUiAction(nameof(ShelfCard_DragStarting), async () =>
            {
                if ((sender as FrameworkElement)?.DataContext is not ShelfCardItem item || item.IsAddTile)
                {
                    return;
                }

                _isDraggingFromShelf = true;
                CancelPendingDragDwell();
                var deferral = args.GetDeferral();
                try
                {
                    bool exists = await Task.Run(() => File.Exists(item.FilePath));
                    if (exists)
                    {
                        var storageFile = await StorageFile.GetFileFromPathAsync(item.FilePath);
                        args.Data.SetStorageItems(new IStorageItem[] { storageFile }, readOnly: false);
                        args.Data.RequestedOperation = DataPackageOperation.Copy;
                    }
                    else
                    {
                        _ = HandleMissingShelfFileAsync(item.FilePath);
                    }
                }
                finally
                {
                    deferral.Complete();
                }
            });
        }

        private void ShelfCard_DropCompleted(UIElement sender, DropCompletedEventArgs args)
        {
            _isDraggingFromShelf = false;
            _lastExpandTick = Environment.TickCount64;
        }

        private void ShelfCard_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(ShelfCard_Click), async () =>
            {
                if ((sender as FrameworkElement)?.DataContext is not ShelfCardItem item || item.IsAddTile)
                {
                    return;
                }

                await LaunchShelfFileAsync(item.FilePath);
            });
        }

        private async Task LaunchShelfFileAsync(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;

            try
            {
                bool exists = await Task.Run(() => File.Exists(path));
                if (!exists)
                {
                    _ = HandleMissingShelfFileAsync(path);
                    return;
                }

                var file = await StorageFile.GetFileFromPathAsync(path);
                await Launcher.LaunchFileAsync(file);
            }
            catch { }
        }

        private void Shelf_DragOver(object sender, DragEventArgs e)
        {
            bool accept = ShelfDragDwellCoordinator.ShouldAcceptDragPayload(
                _isDraggingFromShelf,
                hasDataView: e.DataView != null,
                containsStorageItems: HasStorageItemsPayload(e.DataView));
            e.AcceptedOperation = accept ? DataPackageOperation.Copy : DataPackageOperation.None;
        }

        private void Shelf_Drop(object sender, DragEventArgs e)
        {
            RunUiAction(nameof(Shelf_Drop), async () =>
            {
                CancelPendingDragDwell();
                if (_isDraggingFromShelf) return;
                EnsureShelfHydrated();
                if (!HasStorageItemsPayload(e.DataView))
                {
                    ShowShelfStatusFeedback(ShelfDropClassifier.UnsupportedPayloadMessage);
                    return;
                }

                var items = await e.DataView.GetStorageItemsAsync();
                var candidatePaths = items?.Select(item => item?.Path).ToList() ?? new List<string>();
                await EnsureShelfStoreHydratedAsync();
                var existingSnapshot = _shelfController.Files.ToList();

                var classification = await Task.Run(() => ShelfDropClassifier.Classify(candidatePaths, existingSnapshot));
                var added = _shelfController.AddFiles(classification.ValidFiles);
                string feedbackMessage = ShelfDropClassifier.FormatStatusMessage(classification, added.Count);

                if (added.Count > 0)
                {
                    SaveShelf();
                    UpdateShelfHeaderAndSize(announce: string.IsNullOrEmpty(feedbackMessage));
                }

                if (!string.IsNullOrEmpty(feedbackMessage))
                {
                    ShowShelfStatusFeedback(feedbackMessage);
                }
            });
        }

        private void AddFilesToShelf_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(AddFilesToShelf_Click), async () =>
            {
                EnsureShelfHydrated();
                var picker = new FileOpenPicker();
                InitializeWithWindow.Initialize(picker, _hwnd);
                picker.FileTypeFilter.Add("*");
                var files = await picker.PickMultipleFilesAsync();
                if (files != null && files.Count > 0)
                {
                    var added = _shelfController.AddFiles(files.Select(f => f.Path));
                    if (added.Count > 0)
                    {
                        SaveShelf();
                        UpdateShelfHeaderAndSize();
                    }
                }
            });
        }

        private void ClearShelf_Click(object sender, RoutedEventArgs e)
        {
            EnsureShelfHydrated();
            _shelfThumbnailLoader.CancelAll();
            var removed = _shelfController.Clear();
            foreach (var item in removed)
            {
                item.Thumbnail = null;
            }
            _shelfThumbnailLoader.ClearCache();
            SaveShelf();
            UpdateShelfHeaderAndSize();
        }

        private static MenuFlyout FindShelfCardContextFlyout(DependencyObject startElement)
        {
            DependencyObject current = startElement;
            while (current != null)
            {
                if (current is FrameworkElement fe && fe.ContextFlyout is MenuFlyout flyout)
                {
                    return flyout;
                }
                current = VisualTreeHelper.GetParent(current);
            }
            return null;
        }

        private ShelfCardItem ResolveActiveShelfCardItem(object sender)
        {
            if ((sender as FrameworkElement)?.DataContext is ShelfCardItem direct && !direct.IsAddTile)
            {
                return direct;
            }

            return _activeShelfContextItem != null && !_activeShelfContextItem.IsAddTile
                ? _activeShelfContextItem
                : null;
        }

        private void ShelfCardOverflow_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement anchor)
            {
                return;
            }

            if (anchor.DataContext is ShelfCardItem item && !item.IsAddTile)
            {
                _activeShelfContextItem = item;
            }

            MenuFlyout flyout = FindShelfCardContextFlyout(anchor);
            if (flyout != null)
            {
                PlayTactileButtonClick();
                flyout.ShowAt(anchor, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions
                {
                    Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight
                });
            }
        }

        private void ShelfCardContextFlyout_Opening(object sender, object e)
        {
            WindowPopup_Opened(sender, e);
            if (sender is not MenuFlyout flyout)
            {
                return;
            }

            ShelfCardItem item = (flyout.Target as FrameworkElement)?.DataContext as ShelfCardItem
                ?? _activeShelfContextItem;
            _activeShelfContextItem = item != null && !item.IsAddTile ? item : null;

            bool showImageActions = _activeShelfContextItem != null && _activeShelfContextItem.IsImageFile;
            Visibility imageVisibility = showImageActions ? Visibility.Visible : Visibility.Collapsed;

            foreach (MenuFlyoutItemBase menuItem in flyout.Items)
            {
                if (menuItem.Tag is string tag && string.Equals(tag, "ImageAction", StringComparison.Ordinal))
                {
                    menuItem.Visibility = imageVisibility;
                }
            }
        }

        private void ShelfCardCopyPath_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(ShelfCardCopyPath_Click), async () =>
            {
                ShelfCardItem item = ResolveActiveShelfCardItem(sender);
                if (item == null || string.IsNullOrWhiteSpace(item.FilePath))
                {
                    return;
                }

                bool exists = await Task.Run(() => File.Exists(item.FilePath));
                if (!exists)
                {
                    ShowShelfStatusFeedback($"File not found: {item.FileName}");
                    return;
                }

                _isSettingClipboardInternally = true;
                try
                {
                    PlayTactileButtonClick();
                    var package = new DataPackage
                    {
                        RequestedOperation = DataPackageOperation.Copy
                    };
                    package.SetText(item.FilePath);
                    Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
                    Windows.ApplicationModel.DataTransfer.Clipboard.Flush();
                    try { _clipboardSequenceTracker.MarkSuppressed(GetClipboardSequenceNumber()); } catch { }
                    ShowShelfStatusFeedback($"Copied path: {item.FileName}");
                }
                catch (Exception ex)
                {
                    ShowShelfStatusFeedback($"Could not copy path: {ex.Message}");
                }
                finally
                {
                    _isSettingClipboardInternally = false;
                }
            });
        }

        private void ShelfCardRevealInExplorer_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(ShelfCardRevealInExplorer_Click), async () =>
            {
                ShelfCardItem item = ResolveActiveShelfCardItem(sender);
                if (item == null || string.IsNullOrWhiteSpace(item.FilePath))
                {
                    return;
                }

                bool exists = await Task.Run(() => File.Exists(item.FilePath));
                if (!exists)
                {
                    ShowShelfStatusFeedback($"File not found: {item.FileName}");
                    return;
                }

                PlayTactileButtonClick();
                string args = ShelfFileActionService.BuildExplorerSelectArguments(item.FilePath);
                bool started = ProcessLauncher.TryStart(
                    new ProcessStartInfo
                    {
                        FileName = "explorer.exe",
                        Arguments = args,
                        UseShellExecute = true
                    },
                    out Exception error);

                if (started)
                {
                    ShowShelfStatusFeedback($"Revealed {item.FileName} in Explorer");
                }
                else
                {
                    ShowShelfStatusFeedback($"Could not open Explorer: {error?.Message ?? "launch failed"}");
                }
            });
        }

        private void ShelfCardZipFile_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(ShelfCardZipFile_Click), async () =>
            {
                ShelfCardItem item = ResolveActiveShelfCardItem(sender);
                if (item == null || string.IsNullOrWhiteSpace(item.FilePath))
                {
                    return;
                }

                PlayTactileButtonClick();
                ShowShelfStatusFeedback($"Zipping {item.FileName}...", announce: false);

                ShelfActionResult result = await ShelfFileActionService.ZipSingleFileAsync(item.FilePath);
                if (result.Success)
                {
                    StageGeneratedShelfFile(result.OutputPath, result.StatusMessage);
                }
                else
                {
                    ShowShelfStatusFeedback(result.StatusMessage);
                }
            });
        }

        private void ShelfCardResizeImage_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(ShelfCardResizeImage_Click), async () =>
            {
                ShelfCardItem item = ResolveActiveShelfCardItem(sender);
                if (item == null || string.IsNullOrWhiteSpace(item.FilePath))
                {
                    return;
                }

                string presetTag = (sender as MenuFlyoutItem)?.Tag as string;
                if (!ShelfFileActionService.TryParseResizeTag(presetTag, out ShelfImageResizePreset preset))
                {
                    return;
                }

                PlayTactileButtonClick();
                ShowShelfStatusFeedback($"Resizing {item.FileName} ({preset.DisplayLabel})...", announce: false);

                ShelfActionResult result = await ShelfFileActionService.ResizeImageAsync(item.FilePath, preset);
                if (result.Success)
                {
                    StageGeneratedShelfFile(result.OutputPath, result.StatusMessage);
                }
                else
                {
                    ShowShelfStatusFeedback(result.StatusMessage);
                }
            });
        }

        private void ShelfCardConvertImage_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(ShelfCardConvertImage_Click), async () =>
            {
                ShelfCardItem item = ResolveActiveShelfCardItem(sender);
                if (item == null || string.IsNullOrWhiteSpace(item.FilePath))
                {
                    return;
                }

                string formatTag = (sender as MenuFlyoutItem)?.Tag as string;
                if (!ShelfFileActionService.TryParseFormatTag(formatTag, out ShelfImageFormat targetFormat))
                {
                    return;
                }

                PlayTactileButtonClick();
                string formatName = ShelfFileActionService.GetDisplayNameForFormat(targetFormat);
                ShowShelfStatusFeedback($"Converting {item.FileName} to {formatName}...", announce: false);

                ShelfActionResult result = await ShelfFileActionService.ConvertImageAsync(item.FilePath, targetFormat);
                if (result.Success)
                {
                    StageGeneratedShelfFile(result.OutputPath, result.StatusMessage);
                }
                else
                {
                    ShowShelfStatusFeedback(result.StatusMessage);
                }
            });
        }

        private void ZipAllShelf_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(ZipAllShelf_Click), async () =>
            {
                if (_shelfActionInProgress || !_shelfController.CanZipAll)
                {
                    return;
                }

                _shelfActionInProgress = true;
                if (ZipAllShelfBtn != null) ZipAllShelfBtn.IsEnabled = false;

                try
                {
                    PlayTactileButtonClick();
                    var stagedPaths = _shelfController.Files.ToList();
                    ShowShelfStatusFeedback($"Zipping {stagedPaths.Count} files...", announce: false);

                    ShelfActionResult result = await ShelfFileActionService.ZipMultipleFilesAsync(stagedPaths);
                    if (result.Success)
                    {
                        StageGeneratedShelfFile(result.OutputPath, result.StatusMessage);
                    }
                    else
                    {
                        ShowShelfStatusFeedback(result.StatusMessage);
                    }
                }
                finally
                {
                    _shelfActionInProgress = false;
                    if (ZipAllShelfBtn != null) ZipAllShelfBtn.IsEnabled = _shelfController.CanZipAll;
                }
            });
        }

        // ====================================================================
        // 10B. SCREEN RECORDER MODULE (PHASE 1: PILL CONTROLS, RNNOISE, CAMERA, COMMANDS)
        // ====================================================================
        private void InitializeScreenRecorder()
        {
            try
            {
                _recorderController = new ScreenRecorderController();
                _recorderTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
                _recorderTimer.Tick += RecorderTimer_Tick;

                var recController = _recorderController;
                _ = Task.Run(() => recController.StartCommandPipeServer(commandText =>
                    ScreenRecorderController.DispatchPipeCommandAsync(
                        action => DispatcherQueue != null && DispatcherQueue.TryEnqueue(() => action()),
                        () => ExecuteRecorderCommandAsync(commandText))));

                SyncRecorderToggleVisuals();
            }
            catch { }
        }

        private void HandleRecorderHotkey(int hotkeyId)
        {
            switch (hotkeyId)
            {
                case 2: // Ctrl+Shift+R
                    if (_isRecordingActive) RunUiAction(nameof(HandleRecorderHotkey), () => StopScreenRecordingAsync());
                    else RunUiAction(nameof(StartScreenRecordingAsync), StartScreenRecordingAsync);
                    break;
                case 3: // Ctrl+Shift+P
                    if (_isRecordingActive) ToggleRecorderPause();
                    break;
                case 4: // Ctrl+Shift+M
                    ToggleRecorderMic();
                    break;
                case 5: // Ctrl+Shift+N
                    ToggleRecorderNoiseCancellation();
                    break;
                case 6: // Ctrl+Shift+C
                    _ = ToggleRecorderCameraAsync();
                    break;
                case 7: // Ctrl+Shift+A
                    ToggleRecorderSystemAudio();
                    break;
            }
        }

        private void CancelCapturableWindowsRefresh()
        {
            _capturableWindowsRefreshVersion++;
            CancellationTokenSource cts = _capturableWindowsRefreshCts;
            _capturableWindowsRefreshCts = null;
            if (cts != null)
            {
                try
                {
                    cts.Cancel();
                }
                catch { }
                cts.Dispose();
            }
        }

        private async Task RefreshCapturableWindowsAsync()
        {
            var controller = _recorderController;
            if (controller == null || RecordWindowCombo == null || _isExiting) return;

            CancelCapturableWindowsRefresh();
            long refreshVersion = _capturableWindowsRefreshVersion;
            CancellationTokenSource cts = new CancellationTokenSource();
            _capturableWindowsRefreshCts = cts;
            CancellationToken cancellationToken = cts.Token;

            try
            {
                var windows = await controller.EnumerateCapturableWindowsAsync(_hwnd, cancellationToken) ?? new List<CapturableWindowInfo>();
                if (_isExiting ||
                    _recorderController == null ||
                    RecordWindowCombo == null ||
                    cancellationToken.IsCancellationRequested ||
                    refreshVersion != _capturableWindowsRefreshVersion ||
                    _recorderController.State.CaptureMode != RecorderCaptureMode.Window)
                {
                    return;
                }

                _capturableWindows = windows;
                RecordWindowCombo.ItemsSource = _capturableWindows;
                if (_capturableWindows.Count > 0)
                {
                    int existingIdx = _capturableWindows.FindIndex(w => w.Hwnd == _selectedCaptureHwnd);
                    RecordWindowCombo.SelectedIndex = existingIdx >= 0 ? existingIdx : 0;
                    _selectedCaptureHwnd = _capturableWindows[RecordWindowCombo.SelectedIndex].Hwnd;
                }
                else
                {
                    _selectedCaptureHwnd = IntPtr.Zero;
                }
            }
            catch (OperationCanceledException)
            {
                // Superseded by a newer refresh, capture mode switch, or window shutdown.
            }
            catch
            {
                // Ignore transient enumeration errors to keep the UI responsive.
            }
            finally
            {
                if (ReferenceEquals(_capturableWindowsRefreshCts, cts))
                {
                    _capturableWindowsRefreshCts = null;
                    cts.Dispose();
                }
            }
        }

        private async Task StartScreenRecordingAsync()
        {
            if (_recorderController == null || _isStartingRecording) return;

            if (!ScreenRecorderController.TryValidateStartPreconditions(_isRecordingActive, _isMicTestRunning, out string blockedReason))
            {
                _recorderController.State.StatusMessage = blockedReason;
                if (RecordStatusText != null) RecordStatusText.Text = blockedReason;
                return;
            }

            _isStartingRecording = true;
            try
            {
                IntPtr targetHwnd = IntPtr.Zero;
                if (_recorderController.State.CaptureMode == RecorderCaptureMode.Window)
                {
                    if (_selectedCaptureHwnd == IntPtr.Zero)
                    {
                        await RefreshCapturableWindowsAsync();
                    }

                    if (_isExiting || _recorderController == null || _isRecordingActive)
                    {
                        return;
                    }

                    if (_recorderController.State.CaptureMode == RecorderCaptureMode.Window)
                    {
                        if (_selectedCaptureHwnd == IntPtr.Zero)
                        {
                            if (RecordStatusText != null) RecordStatusText.Text = "No open window found — switched to Full Screen.";
                            _recorderController.State.CaptureMode = RecorderCaptureMode.FullScreen;
                        }
                        else
                        {
                            targetHwnd = _selectedCaptureHwnd;
                        }
                    }
                }

                // Hide IslandOS from the video capture so the compact Recording Pill stays usable on screen without appearing in the MP4.
                ScreenRecorderController.SetExcludeFromCapture(_hwnd, true);

                var (ok, outputPath, error) = _recorderController.StartRecording(targetHwnd, fps: 30);
                if (!ok)
                {
                    ScreenRecorderController.SetExcludeFromCapture(_hwnd, false);
                    if (RecordStatusText != null) RecordStatusText.Text = string.IsNullOrWhiteSpace(error) ? "Could not start recording." : error;
                    return;
                }

                _isRecordingActive = true;
                _hotkeyManager.SetRecordingSessionActive(true);
                RefreshHotkeySettingsUi();
                _recDotPulseOn = true;
                if (RecPillTimerText != null)
                {
                    RecPillTimerText.Text = "00:00";
                    AutomationProperties.SetName(RecPillTimerText, "Recording elapsed time 00:00");
                }

                bool startedByKeyboard = IsKeyboardFocusContext(RecordStartBtn);

                // Collapse dashboard into the compact Recording Controls Pill (pill will not expand while recording).
                if (_isExpanded)
                {
                    CollapseIsland(preserveFocusInRecordingPill: startedByKeyboard);
                }
                else if (startedByKeyboard && _focusCoordinator.IsIslandForeground(_hwnd))
                {
                    DispatcherQueue.TryEnqueue(() => FocusRecordingPillPrimaryControl(isKeyboardOverride: true));
                }

                UpdateWindowSwitcherVisibility(_isExpanded);
                SyncRecorderToggleVisuals();
                UpdateCollapsedState();
                _recorderTimer?.Start();
            }
            finally
            {
                _isStartingRecording = false;
            }
        }

        private void StopScreenRecording(string unexpectedNativeError = null)
        {
            RunUiAction(nameof(StopScreenRecording), () => StopScreenRecordingAsync(unexpectedNativeError));
        }

        private async Task StopScreenRecordingAsync(string unexpectedNativeError = null)
        {
            var controller = _recorderController;
            if (controller == null || !_isRecordingActive || _isStoppingRecording) return;

            bool pillHadFocus = IsFocusInsideRecordingPill();
            FocusState restoreFocusState = _focusCoordinator.ResolveFocusState(
                GetFocusedControlFocusState() == FocusState.Keyboard || _focusCoordinator.IsKeyboardInitiated);

            _isStoppingRecording = true;
            _hotkeyManager.SetRecordingSessionActive(false);
            _recorderTimer?.Stop();

            (bool ok, string outputPath, string error) stopResult;
            try
            {
                stopResult = await controller.StopRecordingAsync();
            }
            finally
            {
                _isRecordingActive = false;
                _isStoppingRecording = false;
            }

            if (_hardwareMonitorsDisposed)
            {
                TryClearRecordingCaptionAudio();
                return;
            }

            RefreshHotkeySettingsUi();
            var (ok, outputPath, error) = stopResult;

            // Close front camera bubble if it was open or starting for the recording
            _cameraOverlayCoordinator.InvalidateAndDispose();
            controller.State.CameraEnabled = false;

            ScreenRecorderController.SetExcludeFromCapture(_hwnd, false);

            UpdateWindowSwitcherVisibility(_isExpanded);
            SyncRecorderToggleVisuals();
            UpdateCollapsedState();

            bool startedCaptionGeneration = false;
            if (unexpectedNativeError != null)
            {
                string errText = !string.IsNullOrWhiteSpace(unexpectedNativeError)
                    ? unexpectedNativeError
                    : (!string.IsNullOrWhiteSpace(error) ? error : "Recording stopped unexpectedly.");
                if (RecordLastFileCard != null) RecordLastFileCard.Visibility = Visibility.Collapsed;
                if (RecordStatusText != null)
                {
                    RecordStatusText.Text = $"Recording error: {errText}";
                }
                ShowNotificationBanner("RECORDING ERROR", "Recording stopped unexpectedly", errText, "\uE783", "Record");
            }
            else if (ok && !string.IsNullOrWhiteSpace(outputPath) && File.Exists(outputPath))
            {
                bool generateCaptions = RecordingInteractionPolicy.ShouldGenerateCaptionsAfterStop(
                    _recorderController.State.HadCaptionAudioThisSession,
                    hasOutputFile: true,
                    unexpectedNativeError: null);
                if (RecordLastFileNameText != null) RecordLastFileNameText.Text = Path.GetFileName(outputPath);
                if (RecordLastFileCard != null) RecordLastFileCard.Visibility = Visibility.Visible;
                if (RecordStatusText != null) RecordStatusText.Text = generateCaptions
                    ? $"Saved MP4: {Path.GetFileName(outputPath)} — generating TinyASR .srt captions..."
                    : $"Saved MP4: {Path.GetFileName(outputPath)}";
                ShowNotificationBanner("RECORDING SAVED", Path.GetFileName(outputPath),
                    generateCaptions ? "Generating offline TinyASR captions (.srt)..." : "Saved to Videos\\IslandOS",
                    "\uE7C8", "Record");

                if (generateCaptions)
                {
                    startedCaptionGeneration = true;
                    _ = GenerateCaptionsForRecordingAsync(outputPath);
                }
            }
            else
            {
                if (RecordLastFileCard != null) RecordLastFileCard.Visibility = Visibility.Collapsed;
                if (RecordStatusText != null)
                {
                    RecordStatusText.Text = !ok
                        ? (!string.IsNullOrWhiteSpace(error) ? $"Recording error: {error}" : "Recording failed to save.")
                        : (string.IsNullOrWhiteSpace(error) ? "Recording stopped." : error);
                }
            }

            if (!startedCaptionGeneration)
            {
                TryClearRecordingCaptionAudio();
            }

            if (pillHadFocus)
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_isExpanded) return;
                    if (NotificationBanner?.Visibility == Visibility.Visible && NotificationBannerActionButton != null)
                    {
                        NotificationBannerActionButton.Focus(restoreFocusState);
                    }
                    else if (CollapsedContent?.Visibility == Visibility.Visible && !_isRecordingActive)
                    {
                        CollapsedExpandButton?.Focus(restoreFocusState);
                    }
                });
            }
        }

        private static void TryClearRecordingCaptionAudio()
        {
            try { NativeInterop.islandos_asr_clear_recording_caption_audio(); } catch { }
        }

        private async Task GenerateCaptionsForRecordingAsync(string mp4Path)
        {
            if (_tinyAsrService == null)
            {
                TryClearRecordingCaptionAudio();
                return;
            }
            try
            {
                var (ok, srtPath, msg) = await _tinyAsrService.GenerateRecordingCaptionsAsync(mp4Path);
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (RecordStatusText != null)
                    {
                        RecordStatusText.Text = ok
                            ? $"Captions saved: {Path.GetFileName(srtPath)}"
                            : $"Captions note: {msg}";
                    }
                    if (ok && !string.IsNullOrWhiteSpace(srtPath))
                    {
                        ShowNotificationBanner("CAPTIONS READY", Path.GetFileName(srtPath), "Offline TinyASR subtitles saved beside MP4", "\uED1E", "Record");
                    }
                });
            }
            catch (Exception ex)
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (RecordStatusText != null) RecordStatusText.Text = $"Caption error: {ex.Message}";
                });
            }
            finally
            {
                if (_tinyAsrService?.IsLoaded == true)
                {
                    TouchVoiceModelActivity();
                }
            }
        }

        private void SetRecordStatusText(string text, bool isError = false, bool announce = true)
        {
            if (RecordStatusText != null)
            {
                RecordStatusText.Text = text ?? string.Empty;
            }

            if (announce && !string.IsNullOrWhiteSpace(text))
            {
                if (isError)
                {
                    _accessibilityAnnouncer?.AnnounceAlert(text, "islandos-recorder-status");
                }
                else
                {
                    _accessibilityAnnouncer?.AnnounceStatus(text, "islandos-recorder-status");
                }
            }
        }

        private void ToggleRecorderPause()
        {
            if (_recorderController == null || !_isRecordingActive) return;
            bool nextPaused = !_recorderController.State.IsPaused;
            _recorderController.SetPaused(nextPaused);
            SyncRecorderToggleVisuals();
            _accessibilityAnnouncer?.AnnounceStatus(
                nextPaused ? "Recording paused" : "Recording resumed",
                "islandos-recorder-status",
                actionCompleted: true);
        }

        private void ToggleRecorderMic()
        {
            if (_recorderController == null) return;
            _recorderController.SetMicEnabled(!_recorderController.State.MicEnabled);
            SyncRecorderToggleVisuals();
        }

        private void ToggleRecorderNoiseCancellation()
        {
            if (_recorderController == null) return;
            _recorderController.SetNoiseCancellationEnabled(!_recorderController.State.NoiseCancellationEnabled);
            SyncRecorderToggleVisuals();
        }

        private void ToggleRecorderSystemAudio()
        {
            if (_recorderController == null) return;
            _recorderController.SetSystemAudioEnabled(!_recorderController.State.SystemAudioEnabled);
            SyncRecorderToggleVisuals();
        }

        private void ToggleRecorderCaptions()
        {
            if (_recorderController == null) return;
            bool next = !_recorderController.State.CaptionsEnabled;
            _recorderController.SetCaptionsEnabled(next);
            SyncRecorderToggleVisuals();
            if (RecordStatusText != null)
            {
                SetRecordStatusText(next
                    ? "Captions (CC) ON — TinyASR will save .srt subtitles beside your MP4."
                    : "Captions (CC) OFF.");
            }
        }

        private async Task<string> SetRecorderCameraAsync(bool enable)
        {
            if (_recorderController == null) return "Recorder unavailable.";

            var result = await _cameraOverlayCoordinator.SetEnabledAsync(
                enable,
                () => new CameraOverlayWindow());

            if (result.WasSuperseded)
            {
                return _recorderController.State.CameraEnabled ? "Camera ON" : "Camera OFF";
            }

            _recorderController.State.CameraEnabled = result.Enabled;
            if (!result.Ok && !string.IsNullOrWhiteSpace(result.Message) && RecordStatusText != null)
            {
                RecordStatusText.Text = result.Message;
            }

            SyncRecorderToggleVisuals();
            return result.Message;
        }

        private Task<string> ToggleRecorderCameraAsync()
        {
            bool next = !(_recorderController?.State.CameraEnabled ?? false);
            return SetRecorderCameraAsync(next);
        }

        private void RecorderTimer_Tick(object sender, object e)
        {
            if (!_isRecordingActive || _recorderController == null)
            {
                _recorderTimer?.Stop();
                return;
            }

            var (nativeRecording, nativeError) = _recorderController.PollNativeStatus();
            if (!nativeRecording)
            {
                _recorderTimer?.Stop();
                StopScreenRecording(unexpectedNativeError: nativeError ?? "");
                return;
            }

            var elapsed = _recorderController.RefreshElapsed();
            RecordingPillCueVisual recCue = SemanticCuePolicy.ResolveRecordingCue(elapsed, _recorderController.State.IsPaused);
            if (RecPillTimerText != null)
            {
                RecPillTimerText.Text = recCue.TimerText;
                AutomationProperties.SetName(RecPillTimerText, recCue.AccessibleTimerName);
            }

            if (RecPillStatusIcon != null)
            {
                if (!string.Equals(RecPillStatusIcon.Glyph, recCue.Glyph, StringComparison.Ordinal))
                {
                    KineticIconAnimator.PlayGlyphCrossfadeSwap(RecPillStatusIcon, recCue.Glyph);
                }

                if (_recorderController.State.IsPaused)
                {
                    RecPillStatusIcon.Foreground = GetCachedBrush(255, 245, 158, 11); // Amber when paused
                    RecPillStatusIcon.Opacity = 1.0;
                }
                else
                {
                    RecPillStatusIcon.Foreground = GetCachedBrush(255, 239, 68, 68);
                    if (KineticIconAnimator.IsAnimationsEnabled())
                    {
                        _recDotPulseOn = !_recDotPulseOn;
                        RecPillStatusIcon.Opacity = _recDotPulseOn ? 1.0 : 0.45;
                    }
                    else
                    {
                        RecPillStatusIcon.Opacity = 1.0;
                    }
                }
            }
        }

        private void SyncRecorderToggleVisuals()
        {
            if (_recorderController == null) return;
            var s = _recorderController.State;
            bool wasInitialized = _recorderVisualsInitialized;

            string pauseShortcut = _hotkeyManager.GetActiveShortcutDisplay(HotkeyAction.RecordPauseResume);
            string micShortcut = _hotkeyManager.GetActiveShortcutDisplay(HotkeyAction.RecordToggleMic);
            string ncShortcut = _hotkeyManager.GetActiveShortcutDisplay(HotkeyAction.RecordToggleNoiseCancellation);
            string sysAudioShortcut = _hotkeyManager.GetActiveShortcutDisplay(HotkeyAction.RecordToggleSystemAudio);
            string camShortcut = _hotkeyManager.GetActiveShortcutDisplay(HotkeyAction.RecordToggleCamera);

            // Pause button on Recording Pill
            if (RecPillPauseBtn != null)
            {
                RecPillPauseBtn.IsChecked = s.IsPaused;
                RecPillPauseBtn.GlyphForeground = s.IsPaused
                    ? GetCachedBrush(255, 251, 191, 36)
                    : GetCachedBrush(255, 255, 255, 255);
                AutomationHelper.UpdateRecorderPauseButton(RecPillPauseBtn, s.IsPaused, pauseShortcut);
            }

            // Mic (Pill + Panel)
            if (RecPillMicBtn != null)
            {
                RecPillMicBtn.IsChecked = s.MicEnabled;
                RecPillMicBtn.Background = s.MicEnabled ? GetCachedBrush(0x26, 0x10, 0xB9, 0x81) : GetCachedBrush(0x26, 0xEF, 0x44, 0x44);
                RecPillMicBtn.GlyphForeground = s.MicEnabled ? GetCachedBrush(255, 52, 211, 153) : GetCachedBrush(255, 248, 113, 113);
                AutomationHelper.UpdateRecorderMicButton(RecPillMicBtn, s.MicEnabled, micShortcut);
            }
            if (RecPillMicMeter != null)
            {
                RecPillMicMeter.Visibility = s.MicEnabled ? Visibility.Visible : Visibility.Collapsed;
            }
            if (RecordOptMicGroup != null)
            {
                RecordOptMicGroup.Background = s.MicEnabled ? GetCachedBrush(0x22, 0x10, 0xB9, 0x81) : GetCachedBrush(0xFF, 0x18, 0x1A, 0x1F);
                RecordOptMicGroup.BorderBrush = GetCachedBrush(0, 0, 0, 0);
            }
            if (RecordOptMicBtn != null)
            {
                RecordOptMicBtn.IsChecked = s.MicEnabled;
                AutomationHelper.UpdateRecorderMicButton(RecordOptMicBtn, s.MicEnabled, micShortcut);
            }
            if (RecordOptMicIcon != null)
            {
                string nextMicGlyph = s.MicEnabled ? "\uE720" : "\uEC54";
                if (KineticIconPolicy.ShouldAnimateStateChange(wasInitialized, _lastRecMicEnabled, s.MicEnabled, RecordOptMicIcon.IsLoaded, animationsEnabled: true))
                {
                    KineticIconAnimator.PlayGlyphCrossfadeSwap(RecordOptMicIcon, nextMicGlyph);
                    KineticIconAnimator.PlayRotationNudge(RecordOptMicIcon, s.MicEnabled ? 10.0f : -10.0f);
                }
                else
                {
                    RecordOptMicIcon.Glyph = nextMicGlyph;
                }
                RecordOptMicIcon.Foreground = s.MicEnabled ? GetCachedBrush(255, 52, 211, 153) : GetCachedBrush(255, 142, 149, 162);
            }

            // Noise Cancellation (Pill + Panel)
            if (RecPillNcBtn != null)
            {
                RecPillNcBtn.IsChecked = s.NoiseCancellationEnabled;
                RecPillNcBtn.Background = s.NoiseCancellationEnabled ? GetCachedBrush(0x26, 0x06, 0xB6, 0xD4) : GetCachedBrush(0x1F, 0xFF, 0xFF, 0xFF);
                RecPillNcBtn.GlyphForeground = s.NoiseCancellationEnabled ? GetCachedBrush(255, 34, 211, 238) : GetCachedBrush(255, 148, 163, 184);
                AutomationHelper.UpdateRecorderNoiseCancellationButton(RecPillNcBtn, s.NoiseCancellationEnabled, ncShortcut);
            }
            if (RecordOptNcBtn != null && RecordOptNcIcon != null && RecordOptNcText != null)
            {
                RecordOptNcBtn.IsChecked = s.NoiseCancellationEnabled;
                RecordOptNcBtn.Background = s.NoiseCancellationEnabled ? GetCachedBrush(0x22, 0x06, 0xB6, 0xD4) : GetCachedBrush(0xFF, 0x18, 0x1A, 0x1F);
                RecordOptNcBtn.BorderBrush = GetCachedBrush(0, 0, 0, 0);
                RecordOptNcIcon.Foreground = s.NoiseCancellationEnabled ? GetCachedBrush(255, 34, 211, 238) : GetCachedBrush(255, 142, 149, 162);
                if (KineticIconPolicy.ShouldAnimateStateChange(wasInitialized, _lastRecNcEnabled, s.NoiseCancellationEnabled, RecordOptNcIcon.IsLoaded, animationsEnabled: true))
                {
                    KineticIconAnimator.PlayScaleSpringPop(RecordOptNcIcon);
                }
                RecordOptNcText.Text = "NC";
                RecordOptNcText.Foreground = s.NoiseCancellationEnabled ? GetCachedBrush(255, 244, 244, 246) : GetCachedBrush(255, 142, 149, 162);
                AutomationHelper.UpdateRecorderNoiseCancellationButton(RecordOptNcBtn, s.NoiseCancellationEnabled, ncShortcut);
            }

            // System Audio (Pill + Panel)
            if (RecPillSysAudioBtn != null)
            {
                RecPillSysAudioBtn.IsChecked = s.SystemAudioEnabled;
                RecPillSysAudioBtn.Background = s.SystemAudioEnabled ? GetCachedBrush(0x26, 0x38, 0xBD, 0xF8) : GetCachedBrush(0x1F, 0xFF, 0xFF, 0xFF);
                RecPillSysAudioBtn.GlyphForeground = s.SystemAudioEnabled ? GetCachedBrush(255, 56, 189, 248) : GetCachedBrush(255, 148, 163, 184);
                AutomationHelper.UpdateRecorderSystemAudioButton(RecPillSysAudioBtn, s.SystemAudioEnabled, sysAudioShortcut);
            }
            if (RecordOptSysAudioBtn != null && RecordOptSysAudioIcon != null)
            {
                RecordOptSysAudioBtn.IsChecked = s.SystemAudioEnabled;
                RecordOptSysAudioBtn.Background = s.SystemAudioEnabled ? GetCachedBrush(0x22, 0x38, 0xBD, 0xF8) : GetCachedBrush(0xFF, 0x18, 0x1A, 0x1F);
                RecordOptSysAudioBtn.BorderBrush = GetCachedBrush(0, 0, 0, 0);
                string nextSysAudioGlyph = s.SystemAudioEnabled ? "\uE767" : "\uE74F";
                if (KineticIconPolicy.ShouldAnimateStateChange(wasInitialized, _lastRecSysAudioEnabled, s.SystemAudioEnabled, RecordOptSysAudioIcon.IsLoaded, animationsEnabled: true))
                {
                    KineticIconAnimator.PlayGlyphCrossfadeSwap(RecordOptSysAudioIcon, nextSysAudioGlyph);
                }
                else
                {
                    RecordOptSysAudioIcon.Glyph = nextSysAudioGlyph;
                }
                RecordOptSysAudioIcon.Foreground = s.SystemAudioEnabled ? GetCachedBrush(255, 56, 189, 248) : GetCachedBrush(255, 142, 149, 162);
                AutomationHelper.UpdateRecorderSystemAudioButton(RecordOptSysAudioBtn, s.SystemAudioEnabled, sysAudioShortcut);
            }

            // Camera (Pill + Panel)
            if (RecPillCamBtn != null)
            {
                RecPillCamBtn.IsChecked = s.CameraEnabled;
                RecPillCamBtn.Background = s.CameraEnabled ? GetCachedBrush(0x26, 0xEC, 0x48, 0x99) : GetCachedBrush(0x1F, 0xFF, 0xFF, 0xFF);
                RecPillCamBtn.GlyphForeground = s.CameraEnabled ? GetCachedBrush(255, 244, 114, 182) : GetCachedBrush(255, 148, 163, 184);
                AutomationHelper.UpdateRecorderCameraButton(RecPillCamBtn, s.CameraEnabled, camShortcut);
            }
            if (RecordOptCamBtn != null && RecordOptCamIcon != null)
            {
                RecordOptCamBtn.IsChecked = s.CameraEnabled;
                RecordOptCamBtn.Background = s.CameraEnabled ? GetCachedBrush(0x22, 0xEC, 0x48, 0x99) : GetCachedBrush(0xFF, 0x18, 0x1A, 0x1F);
                RecordOptCamBtn.BorderBrush = GetCachedBrush(0, 0, 0, 0);
                RecordOptCamIcon.Foreground = s.CameraEnabled ? GetCachedBrush(255, 244, 114, 182) : GetCachedBrush(255, 142, 149, 162);
                if (KineticIconPolicy.ShouldAnimateStateChange(wasInitialized, _lastRecCamEnabled, s.CameraEnabled, RecordOptCamIcon.IsLoaded, animationsEnabled: true))
                {
                    KineticIconAnimator.PlayScaleSpringPop(RecordOptCamIcon);
                }
                AutomationHelper.UpdateRecorderCameraButton(RecordOptCamBtn, s.CameraEnabled, camShortcut);
            }
            if (CameraPositionNudgeRow != null)
            {
                bool showCameraNudge = s.CameraEnabled && _cameraOverlay != null && _cameraOverlay.IsOpen;
                var nextVisibility = showCameraNudge ? Visibility.Visible : Visibility.Collapsed;
                if (CameraPositionNudgeRow.Visibility != nextVisibility)
                {
                    CameraPositionNudgeRow.Visibility = nextVisibility;
                    if (_isExpanded && _activeTab == "Record")
                    {
                        RecalculateTargetSize();
                    }
                }
            }

            // Captions (CC) via Telegram TinyASR (Pill + Panel)
            if (RecPillCcBtn != null)
            {
                RecPillCcBtn.IsChecked = s.CaptionsEnabled;
                RecPillCcBtn.Background = s.CaptionsEnabled ? GetCachedBrush(0x26, 0x22, 0xD3, 0xEE) : GetCachedBrush(0x1F, 0xFF, 0xFF, 0xFF);
                RecPillCcBtn.GlyphForeground = s.CaptionsEnabled ? GetCachedBrush(255, 103, 232, 249) : GetCachedBrush(255, 148, 163, 184);
                AutomationHelper.UpdateRecorderCaptionsButton(RecPillCcBtn, s.CaptionsEnabled);
            }
            if (RecordOptCcBtn != null && RecordOptCcIcon != null)
            {
                RecordOptCcBtn.IsChecked = s.CaptionsEnabled;
                RecordOptCcBtn.Background = s.CaptionsEnabled ? GetCachedBrush(0x22, 0x22, 0xD3, 0xEE) : GetCachedBrush(0xFF, 0x18, 0x1A, 0x1F);
                RecordOptCcBtn.BorderBrush = GetCachedBrush(0, 0, 0, 0);
                RecordOptCcIcon.Foreground = s.CaptionsEnabled ? GetCachedBrush(255, 103, 232, 249) : GetCachedBrush(255, 142, 149, 162);
                if (KineticIconPolicy.ShouldAnimateStateChange(wasInitialized, _lastRecCcEnabled, s.CaptionsEnabled, RecordOptCcIcon.IsLoaded, animationsEnabled: true))
                {
                    KineticIconAnimator.PlayScaleSpringPop(RecordOptCcIcon);
                }
                AutomationHelper.UpdateRecorderCaptionsButton(RecordOptCcBtn, s.CaptionsEnabled);
            }

            _recorderVisualsInitialized = true;
            _lastRecMicEnabled = s.MicEnabled;
            _lastRecNcEnabled = s.NoiseCancellationEnabled;
            _lastRecSysAudioEnabled = s.SystemAudioEnabled;
            _lastRecCamEnabled = s.CameraEnabled;
            _lastRecCcEnabled = s.CaptionsEnabled;

            // Audio Mode Dropdown Checkmarks (Both / System Only / Mic Only / Silent)
            var audioMode = _recorderController.GetCurrentAudioMode();
            if (RecordAudioMenuBoth != null) RecordAudioMenuBoth.IsChecked = audioMode == RecorderAudioMode.Both;
            if (RecordAudioMenuSysOnly != null) RecordAudioMenuSysOnly.IsChecked = audioMode == RecorderAudioMode.SystemOnly;
            if (RecordAudioMenuMicOnly != null) RecordAudioMenuMicOnly.IsChecked = audioMode == RecorderAudioMode.MicOnly;
            if (RecordAudioMenuSilent != null) RecordAudioMenuSilent.IsChecked = audioMode == RecorderAudioMode.Silent;
        }

        private void NudgeCameraPosition_Click(object sender, RoutedEventArgs e)
        {
            if (_cameraOverlay == null || !_cameraOverlay.IsOpen) return;
            if (sender is Button btn && btn.Tag is string tag)
            {
                var parts = tag.Split(',');
                if (parts.Length == 2 &&
                    int.TryParse(parts[0], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int dx) &&
                    int.TryParse(parts[1], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int dy))
                {
                    _cameraOverlay.NudgePosition(dx, dy);
                }
            }
        }

        private void ResetCameraPosition_Click(object sender, RoutedEventArgs e)
        {
            if (_cameraOverlay == null || !_cameraOverlay.IsOpen) return;
            _cameraOverlay.ResetPosition();
        }

        private bool _isMicTestRunning;

        private void RecordAudioMode_Click(object sender, RoutedEventArgs e)
        {
            if (_recorderController == null) return;
            if (sender is Button btn && btn.Tag is string tag &&
                Enum.TryParse<RecorderAudioMode>(tag, ignoreCase: true, out var mode))
            {
                _recorderController.SetAudioMode(mode);
                SyncRecorderToggleVisuals();
                if (RecordStatusText != null)
                {
                    RecordStatusText.Text = FormatAudioModeStatus(mode);
                }
            }
        }

        private static string FormatAudioModeStatus(RecorderAudioMode mode) => mode switch
        {
            RecorderAudioMode.Both => "Audio: System Sound + Mic (Both)",
            RecorderAudioMode.SystemOnly => "Audio: System Sound Only (no outside/mic sound)",
            RecorderAudioMode.MicOnly => "Audio: Mic Only (no PC system sound)",
            RecorderAudioMode.Silent => "Audio: Silent (no sound)",
            _ => "Audio updated."
        };

        private void RecordTestNc_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(RecordTestNc_Click), () => RunMicNoiseTestFromUiAsync());
        }

        private async Task<string> RunMicNoiseTestFromUiAsync()
        {
            if (_recorderController == null) return "Recorder not initialized.";
            if (_isRecordingActive)
            {
                string msg = "Stop recording before running the 4-second mic test.";
                if (RecordStatusText != null) RecordStatusText.Text = msg;
                return msg;
            }
            if (_isMicTestRunning) return "Mic test already running...";

            _isMicTestRunning = true;
            bool ncOn = _recorderController.State.NoiseCancellationEnabled;
            string modeLabel = ncOn ? "NC ON" : "NC OFF";
            bool restoreNcButtonKeyboardFocus = RecordTestNcBtn != null &&
                (RecordTestNcBtn.FocusState == FocusState.Keyboard ||
                 (_focusCoordinator.IsKeyboardInitiated && IsFocusInsideElement(RecordTestNcBtn)));
            try
            {
                try { PlaySoundFile(null, IntPtr.Zero, 0); } catch { }

                // Stage 1: Recording (4s) with live animated mic bars + countdown
                _isMicTestRecording = true;
                _micTestDeadlineUtc = DateTime.UtcNow.AddMilliseconds(4000);
                if (RecordTestNcBtn != null)
                {
                    RecordTestNcBtn.IsEnabled = false;
                    RecordTestNcBtn.Content = "Recording...";
                }
                _micTestBannerDismissTimer?.Stop();
                if (RecordMicTestBanner != null)
                {
                    ResetContentVisualImmediate(RecordMicTestBanner, 1.0f, 0.0f);
                    RecordMicTestBanner.Visibility = Visibility.Visible;
                }
                if (RecordMicWaveBars != null) RecordMicWaveBars.Visibility = Visibility.Visible;
                if (RecordOpenMicSettingsBtn != null) RecordOpenMicSettingsBtn.Visibility = Visibility.Collapsed;
                if (RecordMicTestDot != null)
                {
                    RecordMicTestDot.Glyph = SemanticCuePolicy.MicOnGlyph;
                    RecordMicTestDot.Foreground = GetCachedBrush(255, 239, 68, 68);
                }
                if (RecordMicTestStageText != null) RecordMicTestStageText.Text = $"Recording ({modeLabel}) — 4.0s left, speak now...";
                if (RecordStatusText != null) RecordStatusText.Text = $"Recording 4s mic test ({modeLabel}) — speak now...";
                RecalculateTargetSize();
                SyncVoiceAndTopLineTimers();

                var result = await _recorderController.RunMicNoiseTestAsync(4000);
                _isMicTestRecording = false;
                SyncVoiceAndTopLineTimers();

                if (!result.Ok)
                {
                    if (RecordMicTestDot != null)
                    {
                        RecordMicTestDot.Glyph = SemanticCuePolicy.WarningGlyph;
                        RecordMicTestDot.Foreground = GetCachedBrush(255, 245, 158, 11);
                    }
                    if (RecordMicWaveBars != null) RecordMicWaveBars.Visibility = Visibility.Collapsed;
                    if (RecordMicTestStageText != null) RecordMicTestStageText.Text = result.Error;
                    if (RecordOpenMicSettingsBtn != null) RecordOpenMicSettingsBtn.Visibility = Visibility.Visible;
                    if (RecordStatusText != null) RecordStatusText.Text = result.Error;
                    ScheduleMicTestBannerDismiss(4500);
                    return result.Error;
                }

                float peak = 0f;
                try { peak = NativeInterop.islandos_recorder_get_last_test_peak(); } catch { }
                int peakPct = (int)Math.Round(Math.Clamp(peak, 0f, 1f) * 100f);

                // Stage 2: Playing back synchronously on background thread via Win32 PlaySoundW
                if (RecordTestNcBtn != null) RecordTestNcBtn.Content = "Playing...";
                if (RecordMicTestDot != null)
                {
                    RecordMicTestDot.Glyph = "\uF5B0";
                    RecordMicTestDot.Foreground = GetCachedBrush(255, 16, 185, 129);
                }
                if (RecordMicWaveBars != null) RecordMicWaveBars.Visibility = Visibility.Collapsed;
                if (RecordMicTestStageText != null) RecordMicTestStageText.Text = $"Playing back ({modeLabel} • Peak {peakPct}%)...";
                if (RecordStatusText != null) RecordStatusText.Text = $"Playing back 4s test ({modeLabel})...";

                bool played = await Task.Run(() =>
                {
                    try { return PlaySoundFile(result.WavPath, IntPtr.Zero, SND_FILENAME | SND_SYNC); }
                    catch { return false; }
                });

                // Stage 3: Finished — report exact peak or warn if mic captured 0% silence
                if (peak < 0.01f)
                {
                    string diag = NativeInterop.GetLastMicDiagnostic();
                    bool activeMicMuted = _cachedMicDevices.Any(d =>
                        (!string.IsNullOrEmpty(_selectedMicDeviceId)
                            ? string.Equals(d.Id, _selectedMicDeviceId, StringComparison.OrdinalIgnoreCase)
                            : d.IsDefault) && d.IsMuted);
                    string muteHint = activeMicMuted
                        ? " Selected microphone is muted in Windows."
                        : " Try switching Microphone above or check Windows Mic Privacy.";
                    string warn = string.IsNullOrWhiteSpace(diag)
                        ? $"No mic sound detected (0%).{muteHint}"
                        : $"No mic sound (0%).{muteHint} [{diag}]";
                    if (RecordMicTestDot != null)
                    {
                        RecordMicTestDot.Glyph = SemanticCuePolicy.WarningGlyph;
                        RecordMicTestDot.Foreground = GetCachedBrush(255, 245, 158, 11);
                    }
                    if (RecordMicTestStageText != null) RecordMicTestStageText.Text = string.IsNullOrWhiteSpace(diag)
                        ? "No mic audio detected (0%)"
                        : $"0% audio · {diag}";
                    if (RecordOpenMicSettingsBtn != null) RecordOpenMicSettingsBtn.Visibility = Visibility.Visible;
                    if (RecordStatusText != null) RecordStatusText.Text = warn;
                    ScheduleMicTestBannerDismiss(4500);
                    return warn;
                }

                string doneMsg = played
                    ? $"Finished playing ({modeLabel} • Peak {peakPct}%). Toggle NC to compare."
                    : $"Recorded ({modeLabel} • Peak {peakPct}%), playback failed.";
                if (RecordMicTestDot != null)
                {
                    RecordMicTestDot.Glyph = SemanticCuePolicy.CheckMarkGlyph;
                    RecordMicTestDot.Foreground = GetCachedBrush(255, 52, 211, 153);
                }
                if (RecordMicTestStageText != null) RecordMicTestStageText.Text = played
                    ? $"Finished playing • Peak {peakPct}% ({modeLabel})"
                    : $"Recorded (Peak {peakPct}%) — playback unavailable";
                if (RecordStatusText != null) RecordStatusText.Text = doneMsg;
                ScheduleMicTestBannerDismiss(2600);
                return doneMsg;
            }
            finally
            {
                _isMicTestRecording = false;
                _isMicTestRunning = false;
                SyncVoiceAndTopLineTimers();
                if (RecordTestNcBtn != null)
                {
                    RecordTestNcBtn.Content = "Test NC";
                    RecordTestNcBtn.IsEnabled = true;
                    if (restoreNcButtonKeyboardFocus && _isExpanded && RecordPanel?.Visibility == Visibility.Visible)
                    {
                        RecordTestNcBtn.Focus(FocusState.Keyboard);
                    }
                }
            }
        }

        private void ScheduleMicTestBannerDismiss(int delayMs)
        {
            if (RecordMicTestBanner == null) return;
            if (_micTestBannerDismissTimer == null)
            {
                _micTestBannerDismissTimer = new DispatcherTimer();
                _micTestBannerDismissTimer.Tick += (_, _) =>
                {
                    _micTestBannerDismissTimer.Stop();
                    if (_isMicTestRunning || RecordMicTestBanner == null || RecordMicTestBanner.Visibility != Visibility.Visible) return;
                    int fadeVer = _contentTransitionVersion;
                    AnimateContentFade(
                        RecordMicTestBanner,
                        show: false,
                        wasVisible: true,
                        durationMs: 150,
                        delayMs: 0,
                        coldStartOffsetY: 0,
                        transitionVersion: fadeVer,
                        onCompleted: () =>
                        {
                            if (!_isMicTestRunning && RecordMicTestBanner != null)
                            {
                                RecordMicTestBanner.Visibility = Visibility.Collapsed;
                                if (_isExpanded && RecordPanel?.Visibility == Visibility.Visible)
                                {
                                    RecalculateTargetSize();
                                }
                            }
                        });
                };
            }
            _micTestBannerDismissTimer.Stop();
            _micTestBannerDismissTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(500, delayMs));
            _micTestBannerDismissTimer.Start();
        }

        private void OpenMicPrivacySettings_Click(object sender, RoutedEventArgs e)
        {
            ProcessLauncher.TryStartShell("ms-settings:privacy-microphone");
        }

        private async Task<string> ExecuteRecorderCommandAsync(string input)
        {
            var cmd = ScreenRecorderCommandParser.Parse(input);
            if (!cmd.IsValid)
            {
                if (RecordStatusText != null) RecordStatusText.Text = cmd.ErrorMessage;
                return cmd.ErrorMessage;
            }

            if (_recorderController == null) return "Recorder not initialized.";

            string feedback;
            switch (cmd.Action)
            {
                case RecorderCommandAction.Start:
                    if (cmd.CaptureMode.HasValue)
                    {
                        SetRecorderCaptureMode(cmd.CaptureMode.Value);
                    }
                    await StartScreenRecordingAsync();
                    feedback = _isRecordingActive ? "Recording started." : _recorderController.State.StatusMessage;
                    break;

                case RecorderCommandAction.Stop:
                    await StopScreenRecordingAsync();
                    feedback = _recorderController?.State.StatusMessage ?? "Recording stopped.";
                    break;

                case RecorderCommandAction.ToggleStartStop:
                    if (_isRecordingActive) await StopScreenRecordingAsync();
                    else await StartScreenRecordingAsync();
                    feedback = _isRecordingActive ? "Recording started." : (_recorderController?.State.StatusMessage ?? "Recording stopped.");
                    break;

                case RecorderCommandAction.Pause:
                    if (_isRecordingActive) _recorderController.SetPaused(true);
                    SyncRecorderToggleVisuals();
                    feedback = _isRecordingActive ? "Recording paused." : "Not currently recording.";
                    break;

                case RecorderCommandAction.Resume:
                    if (_isRecordingActive) _recorderController.SetPaused(false);
                    SyncRecorderToggleVisuals();
                    feedback = _isRecordingActive ? "Recording resumed." : "Not currently recording.";
                    break;

                case RecorderCommandAction.TogglePause:
                    ToggleRecorderPause();
                    feedback = _isRecordingActive
                        ? (_recorderController.State.IsPaused ? "Recording paused." : "Recording resumed.")
                        : "Not currently recording.";
                    break;

                case RecorderCommandAction.SetMic:
                    _recorderController.SetMicEnabled(cmd.BoolValue ?? true);
                    SyncRecorderToggleVisuals();
                    feedback = _recorderController.State.MicEnabled ? "Mic ON" : "Mic OFF";
                    break;

                case RecorderCommandAction.ToggleMic:
                    ToggleRecorderMic();
                    feedback = _recorderController.State.MicEnabled ? "Mic ON" : "Mic OFF";
                    break;

                case RecorderCommandAction.SetNoiseCancellation:
                    _recorderController.SetNoiseCancellationEnabled(cmd.BoolValue ?? true);
                    SyncRecorderToggleVisuals();
                    feedback = _recorderController.State.NoiseCancellationEnabled ? "Noise Cancellation ON" : "Noise Cancellation OFF";
                    break;

                case RecorderCommandAction.ToggleNoiseCancellation:
                    ToggleRecorderNoiseCancellation();
                    feedback = _recorderController.State.NoiseCancellationEnabled ? "Noise Cancellation ON" : "Noise Cancellation OFF";
                    break;

                case RecorderCommandAction.SetSystemAudio:
                    _recorderController.SetSystemAudioEnabled(cmd.BoolValue ?? true);
                    SyncRecorderToggleVisuals();
                    feedback = _recorderController.State.SystemAudioEnabled ? "System Audio ON" : "System Audio OFF";
                    break;

                case RecorderCommandAction.ToggleSystemAudio:
                    ToggleRecorderSystemAudio();
                    feedback = _recorderController.State.SystemAudioEnabled ? "System Audio ON" : "System Audio OFF";
                    break;

                case RecorderCommandAction.SetAudioMode:
                {
                    var mode = cmd.AudioMode ?? RecorderAudioMode.Both;
                    _recorderController.SetAudioMode(mode);
                    SyncRecorderToggleVisuals();
                    feedback = FormatAudioModeStatus(mode);
                    break;
                }

                case RecorderCommandAction.TestMic:
                    feedback = await RunMicNoiseTestFromUiAsync();
                    break;

                case RecorderCommandAction.SetCamera:
                    feedback = await SetRecorderCameraAsync(cmd.BoolValue ?? true);
                    break;

                case RecorderCommandAction.ToggleCamera:
                    feedback = await ToggleRecorderCameraAsync();
                    break;

                case RecorderCommandAction.SetCaptions:
                    _recorderController.SetCaptionsEnabled(cmd.BoolValue ?? true);
                    SyncRecorderToggleVisuals();
                    feedback = _recorderController.State.CaptionsEnabled ? "Captions (CC) ON" : "Captions (CC) OFF";
                    break;

                case RecorderCommandAction.ToggleCaptions:
                    ToggleRecorderCaptions();
                    feedback = _recorderController.State.CaptionsEnabled ? "Captions (CC) ON" : "Captions (CC) OFF";
                    break;

                case RecorderCommandAction.OpenFolder:
                    OpenRecordingsFolder();
                    feedback = "Opened Videos\\IslandOS.";
                    break;

                case RecorderCommandAction.Status:
                {
                    var st = _recorderController.State;
                    feedback = st.IsRecording
                        ? $"Recording ({ScreenRecorderPathHelper.FormatDuration(st.Elapsed)}) | Paused={st.IsPaused} | Mic={st.MicEnabled} | NC={st.NoiseCancellationEnabled} | Audio={st.SystemAudioEnabled} | Cam={st.CameraEnabled} | CC={st.CaptionsEnabled}"
                        : $"Idle | Mic={st.MicEnabled} | NC={st.NoiseCancellationEnabled} | Audio={st.SystemAudioEnabled} | Cam={st.CameraEnabled} | CC={st.CaptionsEnabled}";
                    break;
                }

                case RecorderCommandAction.Help:
                    feedback = "Commands: start [screen|window], stop, pause, resume, both, system only, mic only, silent, nc on/off, test nc, cam on/off, cc on/off, folder, status";
                    break;

                default:
                    feedback = "Unknown command.";
                    break;
            }

            if (RecordStatusText != null) RecordStatusText.Text = feedback;
            return feedback;
        }

        private void SetRecorderCaptureMode(RecorderCaptureMode mode)
        {
            if (_recorderController == null) return;
            _recorderController.State.CaptureMode = mode;
            bool isWindow = mode == RecorderCaptureMode.Window;

            if (RecordModeMenuScreen != null) RecordModeMenuScreen.IsChecked = !isWindow;
            if (RecordModeMenuWindow != null) RecordModeMenuWindow.IsChecked = isWindow;
            if (RecordWindowPickerRow != null) RecordWindowPickerRow.Visibility = isWindow ? Visibility.Visible : Visibility.Collapsed;
            if (RecordStartBtn != null)
            {
                string recordShortcut = _hotkeyManager.GetActiveShortcutDisplay(HotkeyAction.RecordStartStop);
                ToolTipService.SetToolTip(
                    RecordStartBtn,
                    AccessibleStateFormatter.FormatLabelWithShortcut(isWindow ? "Record window" : "Record screen", recordShortcut));
            }

            if (isWindow)
            {
                RunUiAction(nameof(RefreshCapturableWindowsAsync), RefreshCapturableWindowsAsync);
            }
            else
            {
                CancelCapturableWindowsRefresh();
            }
        }

        private void OpenRecordingsFolder()
        {
            try
            {
                string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "IslandOS");
                Directory.CreateDirectory(folder);
                ProcessLauncher.TryStartShell(folder);
            }
            catch { }
        }

        private void RecordStart_Click(object sender, RoutedEventArgs e) => RunUiAction(nameof(RecordStart_Click), StartScreenRecordingAsync);
        private void RecPillStop_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(RecPillStop_Click), () => StopScreenRecordingAsync());
        }
        private void RecPillPause_Click(object sender, RoutedEventArgs e) => ToggleRecorderPause();
        private void RecPillMic_Click(object sender, RoutedEventArgs e) => ToggleRecorderMic();
        private void RecPillNc_Click(object sender, RoutedEventArgs e) => ToggleRecorderNoiseCancellation();
        private void RecPillSysAudio_Click(object sender, RoutedEventArgs e) => ToggleRecorderSystemAudio();
        private void RecPillCam_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(RecPillCam_Click), () => ToggleRecorderCameraAsync());
        }
        private void RecPillCc_Click(object sender, RoutedEventArgs e) => ToggleRecorderCaptions();

        private void RecordModeMenu_Click(object sender, RoutedEventArgs e)
        {
            if (sender is ToggleMenuFlyoutItem item && item.Tag is string tag)
            {
                var mode = string.Equals(tag, "Window", StringComparison.OrdinalIgnoreCase)
                    ? RecorderCaptureMode.Window
                    : RecorderCaptureMode.FullScreen;
                SetRecorderCaptureMode(mode);
            }
        }

        private void RecordAudioModeMenu_Click(object sender, RoutedEventArgs e)
        {
            if (_recorderController == null) return;
            if (sender is ToggleMenuFlyoutItem item && item.Tag is string tag &&
                Enum.TryParse<RecorderAudioMode>(tag, ignoreCase: true, out var mode))
            {
                _recorderController.SetAudioMode(mode);
                SyncRecorderToggleVisuals();
                if (RecordStatusText != null)
                {
                    RecordStatusText.Text = FormatAudioModeStatus(mode);
                }
            }
        }

        private void RecordModeScreen_Click(object sender, RoutedEventArgs e) => SetRecorderCaptureMode(RecorderCaptureMode.FullScreen);
        private void RecordModeWindow_Click(object sender, RoutedEventArgs e) => SetRecorderCaptureMode(RecorderCaptureMode.Window);
        private void RecordRefreshWindows_Click(object sender, RoutedEventArgs e) => RunUiAction(nameof(RecordRefreshWindows_Click), RefreshCapturableWindowsAsync);

        private void RecordWindowCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (RecordWindowCombo?.SelectedItem is CapturableWindowInfo info)
            {
                _selectedCaptureHwnd = info.Hwnd;
                if (_recorderController != null)
                {
                    _recorderController.State.TargetWindowTitle = info.Title;
                }
            }
        }

        private void RecordOpenLastVideo_Click(object sender, RoutedEventArgs e)
        {
            string path = _recorderController?.State.LastOutputPath;
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                ProcessLauncher.TryStartShell(path);
            }
        }

        private void RecordOpenFolder_Click(object sender, RoutedEventArgs e) => OpenRecordingsFolder();

        private void RecordAddToShelf_Click(object sender, RoutedEventArgs e)
        {
            string path = _recorderController?.State.LastOutputPath;
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
            if (!_storeHydration.IsHydrated(SecondaryStoreKind.Shelf))
            {
                _ = AddRecordingToShelfAfterHydrationAsync(path);
                return;
            }

            try
            {
                EnsureShelfHydrated();
                var added = _shelfController.AddFiles(new[] { path });
                if (added.Count > 0)
                {
                    SaveShelf();
                    UpdateShelfHeaderAndSize();
                    if (RecordStatusText != null) RecordStatusText.Text = "Added recording to Shelf!";
                }
            }
            catch { }
        }

        private async Task AddRecordingToShelfAfterHydrationAsync(string path)
        {
            try
            {
                await EnsureShelfStoreHydratedAsync();
                await EnqueueOnUiThreadAsync(() =>
                {
                    if (_shutdownResourcesDisposed || string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
                    EnsureShelfHydrated();
                    var added = _shelfController.AddFiles(new[] { path });
                    if (added.Count > 0)
                    {
                        SaveShelf();
                        UpdateShelfHeaderAndSize();
                        if (RecordStatusText != null) RecordStatusText.Text = "Added recording to Shelf!";
                    }
                });
            }
            catch { }
        }

        private void RecordDeleteLastVideo_Click(object sender, RoutedEventArgs e)
        {
            if (_recorderController == null) return;
            string path = _recorderController.State.LastOutputPath;
            if (string.IsNullOrWhiteSpace(path))
            {
                if (RecordLastFileCard != null) RecordLastFileCard.Visibility = Visibility.Collapsed;
                return;
            }

            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }

                string fileName = Path.GetFileName(path);
                _recorderController.State.LastOutputPath = "";
                if (RecordLastFileNameText != null) RecordLastFileNameText.Text = "";
                if (RecordLastFileCard != null) RecordLastFileCard.Visibility = Visibility.Collapsed;
                if (RecordStatusText != null) RecordStatusText.Text = $"Deleted {fileName}.";
            }
            catch (Exception ex)
            {
                if (RecordStatusText != null) RecordStatusText.Text = $"Could not delete recording: {ex.Message}";
            }
        }

        // ====================================================================
        // 11. DATA GUARD MODULE (SIMPLE APP ALLOWLIST FIREWALL)
        // ====================================================================
        private void InitializeDataGuard()
        {
            try
            {
                string storePath = Path.Combine(_appDataDir, "dataguard.json");
                _dataGuardStore = new DataGuardStore(storePath, _jsonStore);
                _dataGuardController = new DataGuardController();
                _dataGuardController.StatusChanged += OnDataGuardStatusChanged;
                _dataGuardController.BlockedAppDetected += OnDataGuardBlockedAppDetected;
                _dataGuardController.BlockedEventReceived += OnDataGuardBlockedEventReceived;

                // Never auto-enable Data Guard on startup (avoid surprise UAC or silently cutting off internet).
                UpdateDataGuardStatusUI(_dataGuardController.CurrentStatus);
            }
            catch (Exception ex)
            {
                App.WriteCrashLog("InitializeDataGuard failed", ex);
            }
        }

        private async Task LoadDataGuardSettingsAsync()
        {
            DataGuardSettings loaded = null;
            try
            {
                var store = _dataGuardStore;
                if (store == null) return;
                loaded = await store.LoadAsync();
            }
            catch (Exception ex)
            {
                App.WriteCrashLog("LoadDataGuardSettingsAsync failed", ex);
                return;
            }

            loaded ??= new DataGuardSettings();
            loaded.AllowedApps ??= new List<DataGuardSavedApp>();

            DispatcherQueue.TryEnqueue(() =>
            {
                if (_dataGuardSettingsModifiedByUser) return;

                _dataGuardSettings = loaded;
                if (_dataGuardController != null)
                {
                    UpdateDataGuardStatusUI(_dataGuardController.CurrentStatus);
                }

                if (_isExpanded && _activeTab == "DataGuard")
                {
                    _ = RefreshDataGuardAppsAsync();
                }
            });
        }

        private void OnDataGuardStatusChanged(DataGuardStatus status)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                status ??= new DataGuardStatus();
                bool unexpectedStop = _wasDataGuardEnabled && !status.IsEnabled && !string.IsNullOrWhiteSpace(status.LastError);
                _wasDataGuardEnabled = status.IsEnabled;

                if (!status.IsEnabled && _dataGuardBlockedApps.Count > 0)
                {
                    _dataGuardBlockedApps.Clear();
                    UpdateDataGuardBlockedSectionVisibility();
                }

                UpdateDataGuardStatusUI(status);
                UpdateCollapsedState();
                SyncActiveTimers();

                if (status.IsEnabled && _isExpanded && _activeTab == "DataGuard" && !_isDataGuardWifiView)
                {
                    _ = RefreshDataGuardBlockedEventsAsync();
                }

                if (unexpectedStop)
                {
                    ShowNotificationBanner(
                        "DATA GUARD",
                        "Data Guard stopped unexpectedly",
                        status.LastError,
                        "\uE7BA",
                        "DataGuard");
                }
            });
        }

        private void OnDataGuardBlockedEventReceived(DataGuardBlockedEvent blockedEvent)
        {
            if (blockedEvent == null || string.IsNullOrWhiteSpace(blockedEvent.ExecutablePath) || _hardwareMonitorsDisposed)
            {
                return;
            }

            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isExiting || _dataGuardController == null || !_dataGuardController.CurrentStatus.IsEnabled)
                {
                    return;
                }

                string pathKey = DataGuardAppResolver.NormalizePathKey(blockedEvent.ExecutablePath);
                if (string.IsNullOrEmpty(pathKey))
                {
                    return;
                }

                bool isAllowed = _dataGuardAllApps.Any(a =>
                    a != null && a.IsAllowed && !string.IsNullOrWhiteSpace(a.ExecutablePath) &&
                    string.Equals(DataGuardAppResolver.NormalizePathKey(a.ExecutablePath), pathKey, StringComparison.Ordinal));
                if (isAllowed)
                {
                    return;
                }

                for (int i = 0; i < _dataGuardBlockedApps.Count; i++)
                {
                    var existing = _dataGuardBlockedApps[i];
                    if (existing != null &&
                        string.Equals(DataGuardAppResolver.NormalizePathKey(existing.ExecutablePath), pathKey, StringComparison.Ordinal))
                    {
                        _dataGuardBlockedApps.RemoveAt(i);
                        break;
                    }
                }

                _dataGuardBlockedApps.Insert(0, blockedEvent);
                while (_dataGuardBlockedApps.Count > DataGuardPipeProtocol.MaxBlockedEvents)
                {
                    _dataGuardBlockedApps.RemoveAt(_dataGuardBlockedApps.Count - 1);
                }

                UpdateDataGuardBlockedSectionVisibility();
            });
        }

        private void OnDataGuardBlockedAppDetected(DataGuardBlockedEvent blockedEvent)
        {
            if (blockedEvent == null || string.IsNullOrWhiteSpace(blockedEvent.ExecutablePath))
            {
                return;
            }

            if (!_dataGuardBannerRateLimiter.TryRecord(blockedEvent.ExecutablePath, DateTime.UtcNow, out DataGuardBlockedEvent coalesced))
            {
                return;
            }

            string appName = !string.IsNullOrWhiteSpace(blockedEvent.DisplayName)
                ? blockedEvent.DisplayName
                : coalesced.DisplayName;
            string exePath = blockedEvent.ExecutablePath;

            ShowNotificationBanner(
                "DATA GUARD",
                $"{appName} blocked",
                "Network access blocked · Click to open Data Guard",
                "\uE83D",
                targetTab: "DataGuard",
                source: NotificationSource.Internal,
                action: NotificationBannerAction.ForDataGuardBlock(exePath, appName),
                isPassive: true);
        }

        private async Task AllowDataGuardBlockedAppAsync(string executablePath, string displayName)
        {
            if (_dataGuardController == null || !DataGuardAppResolver.IsValidWindowsExecutablePath(executablePath, out _))
            {
                return;
            }

            try
            {
                _dataGuardSettings ??= new DataGuardSettings();
                _dataGuardSettings.AllowedApps ??= new List<DataGuardSavedApp>();
                string pathKey = DataGuardAppResolver.NormalizePathKey(executablePath);
                string resolvedName = string.IsNullOrWhiteSpace(displayName)
                    ? DataGuardBlockedEventBuffer.DeriveDisplayName(executablePath)
                    : displayName;

                var existingSaved = _dataGuardSettings.AllowedApps.FirstOrDefault(s =>
                    s != null && string.Equals(DataGuardAppResolver.NormalizePathKey(s.ExecutablePath), pathKey, StringComparison.Ordinal));
                if (existingSaved != null)
                {
                    existingSaved.IsAllowed = true;
                    existingSaved.IsUserAdded = true;
                    if (string.IsNullOrWhiteSpace(existingSaved.DisplayName))
                    {
                        existingSaved.DisplayName = resolvedName;
                    }
                }
                else
                {
                    _dataGuardSettings.AllowedApps.Add(new DataGuardSavedApp
                    {
                        DisplayName = resolvedName,
                        ExecutablePath = executablePath,
                        IsAllowed = true,
                        IsUserAdded = true
                    });
                }

                var existingEntry = _dataGuardAllApps.FirstOrDefault(a =>
                    string.Equals(DataGuardAppResolver.NormalizePathKey(a.ExecutablePath), pathKey, StringComparison.Ordinal));
                if (existingEntry != null)
                {
                    existingEntry.IsAllowed = true;
                }
                else
                {
                    _dataGuardAllApps.Add(new DataGuardAppEntry
                    {
                        Id = pathKey,
                        DisplayName = resolvedName,
                        ExecutablePath = executablePath,
                        ProcessName = Path.GetFileNameWithoutExtension(executablePath),
                        IsAllowed = true,
                        IsUserAdded = true,
                        ResolvedExecutablePaths = new List<string> { executablePath }
                    });
                }

                SaveDataGuardSettings();
                ApplyDataGuardFilter();
                UpdateDataGuardStatusUI(_dataGuardController.CurrentStatus);

                if (_dataGuardController.CurrentStatus.IsEnabled)
                {
                    await _dataGuardController.SyncAllowedAppsAsync(SnapshotDataGuardApps(), _dataGuardSettings.AutoAllowEssentials);
                    UpdateDataGuardStatusUI(_dataGuardController.CurrentStatus);
                }
            }
            catch (Exception ex)
            {
                ShowDataGuardError($"Could not allow app: {ex.Message}");
            }
        }

        private List<DataGuardAppEntry> SnapshotDataGuardApps()
        {
            return DataGuardController.SnapshotAppEntries(_dataGuardAllApps);
        }

        private static List<DataGuardSavedApp> CloneSavedApps(List<DataGuardSavedApp> source)
        {
            if (source == null) return new List<DataGuardSavedApp>();
            return source
                .Where(s => s != null)
                .Select(s => new DataGuardSavedApp
                {
                    DisplayName = s.DisplayName,
                    ExecutablePath = s.ExecutablePath,
                    IsAllowed = s.IsAllowed,
                    IsUserAdded = s.IsUserAdded
                })
                .ToList();
        }

        private static Dictionary<string, bool> SnapshotAllowedStates(IEnumerable<DataGuardAppEntry> entries)
        {
            var map = new Dictionary<string, bool>(StringComparer.Ordinal);
            if (entries == null) return map;
            foreach (var entry in entries)
            {
                if (entry == null || string.IsNullOrWhiteSpace(entry.ExecutablePath)) continue;
                string key = DataGuardAppResolver.NormalizePathKey(entry.ExecutablePath);
                if (!string.IsNullOrEmpty(key))
                {
                    map[key] = entry.IsAllowed;
                }
            }
            return map;
        }

        private void RestoreDataGuardState(List<DataGuardSavedApp> savedSnapshot, Dictionary<string, bool> allowedSnapshot)
        {
            _dataGuardSettings ??= new DataGuardSettings();
            _dataGuardSettings.AllowedApps = savedSnapshot ?? new List<DataGuardSavedApp>();

            if (allowedSnapshot != null)
            {
                foreach (var entry in _dataGuardAllApps)
                {
                    if (entry == null || string.IsNullOrWhiteSpace(entry.ExecutablePath)) continue;
                    string key = DataGuardAppResolver.NormalizePathKey(entry.ExecutablePath);
                    if (allowedSnapshot.TryGetValue(key, out bool prevAllowed))
                    {
                        entry.IsAllowed = prevAllowed;
                    }
                }
            }

            SaveDataGuardSettings();
            ApplyDataGuardFilter();
            SyncWifiSessionAppsDataGuardState();
            if (_dataGuardController != null)
            {
                UpdateDataGuardStatusUI(_dataGuardController.CurrentStatus);
            }
        }

        private void SaveDataGuardSettings()
        {
            try
            {
                _dataGuardSettingsModifiedByUser = true;
                if (_dataGuardStore == null) return;
                _dataGuardSettings ??= new DataGuardSettings();
                _dataGuardSettings.AllowedApps ??= new List<DataGuardSavedApp>();
                _dataGuardStore.ScheduleSave(_dataGuardSettings);
            }
            catch { }
        }

        private void CancelDataGuardRefresh()
        {
            _dataGuardRefreshSequence++;
            CancellationTokenSource cts = _dataGuardRefreshCts;
            _dataGuardRefreshCts = null;
            if (cts != null)
            {
                try
                {
                    cts.Cancel();
                }
                catch { }
                cts.Dispose();
            }
        }

        private async Task RefreshDataGuardAppsAsync()
        {
            var controller = _dataGuardController;
            if (controller == null || _isExiting) return;

            CancelDataGuardRefresh();
            long refreshSequence = _dataGuardRefreshSequence;
            CancellationTokenSource cts = new CancellationTokenSource();
            _dataGuardRefreshCts = cts;
            CancellationToken cancellationToken = cts.Token;

            try
            {
                _dataGuardSettings ??= new DataGuardSettings();
                _dataGuardSettings.AllowedApps ??= new List<DataGuardSavedApp>();
                var savedSnapshot = _dataGuardSettings.AllowedApps
                    .Where(s => s != null)
                    .Select(s => new DataGuardSavedApp
                    {
                        DisplayName = s.DisplayName,
                        ExecutablePath = s.ExecutablePath,
                        IsAllowed = s.IsAllowed,
                        IsUserAdded = s.IsUserAdded
                    })
                    .ToList();

                var apps = await controller.RefreshAppsAsync(savedSnapshot, cancellationToken) ?? new List<DataGuardAppEntry>();
                if (_isExiting ||
                    _dataGuardController == null ||
                    cancellationToken.IsCancellationRequested ||
                    refreshSequence != _dataGuardRefreshSequence)
                {
                    return;
                }

                _dataGuardAllApps = apps;
                ApplyDataGuardFilter(announce: false);
                SyncWifiSessionAppsDataGuardState();
                UpdateDataGuardStatusUI(controller.CurrentStatus, announce: false);

                if (_isExpanded && _activeTab == "DataGuard")
                {
                    RecalculateTargetSize();
                }
            }
            catch (OperationCanceledException)
            {
                // Superseded by a newer refresh or window shutdown.
            }
            catch (Exception ex)
            {
                if (_isExiting ||
                    cancellationToken.IsCancellationRequested ||
                    refreshSequence != _dataGuardRefreshSequence)
                {
                    return;
                }

                ShowDataGuardError($"Could not refresh apps: {ex.Message}");
            }
            finally
            {
                if (ReferenceEquals(_dataGuardRefreshCts, cts))
                {
                    _dataGuardRefreshCts = null;
                    cts.Dispose();
                }
            }
        }

        private void ApplyDataGuardFilter(bool announce = true)
        {
            if (_dataGuardVisibleApps == null) return;

            bool restoreListFocus = _pendingDataGuardFocusIndex.HasValue;
            int previousIndex = _pendingDataGuardFocusIndex ?? 0;
            bool preferRemoveButton = _pendingDataGuardFocusRemoveButton;
            FocusState restoreFocusState = _pendingDataGuardFocusState ?? _focusCoordinator.ResolveFocusState();
            string focusedAppId = null;

            _pendingDataGuardFocusIndex = null;
            _pendingDataGuardFocusState = null;
            _pendingDataGuardFocusRemoveButton = false;

            if (!restoreListFocus && DataGuardAppsListView != null && IsFocusInsideElement(DataGuardAppsListView))
            {
                restoreListFocus = true;
                var xamlRoot = RootLayout?.XamlRoot ?? this.Content?.XamlRoot;
                var focusedObj = xamlRoot != null ? FocusManager.GetFocusedElement(xamlRoot) : null;
                if (focusedObj is FrameworkElement focusedEl)
                {
                    if (focusedEl is Button focusedBtn)
                    {
                        focusedAppId = focusedBtn.Tag as string;
                        string accName = AutomationProperties.GetName(focusedBtn) ?? string.Empty;
                        preferRemoveButton = accName.Contains("Remove", StringComparison.OrdinalIgnoreCase);
                    }
                    if (string.IsNullOrEmpty(focusedAppId) && focusedEl.DataContext is DataGuardAppEntry focusedEntry)
                    {
                        focusedAppId = focusedEntry.Id;
                    }
                }

                if (!string.IsNullOrEmpty(focusedAppId))
                {
                    for (int i = 0; i < _dataGuardVisibleApps.Count; i++)
                    {
                        if (string.Equals(_dataGuardVisibleApps[i].Id, focusedAppId, StringComparison.Ordinal))
                        {
                            previousIndex = i;
                            break;
                        }
                    }
                }

                bool isKeyboard = (focusedObj is Control fc && fc.FocusState == FocusState.Keyboard) || _focusCoordinator.IsKeyboardInitiated;
                restoreFocusState = _focusCoordinator.ResolveFocusState(isKeyboard);
            }

            string query = DataGuardSearchBox?.Text?.Trim() ?? "";
            IEnumerable<DataGuardAppEntry> filtered = _dataGuardAllApps;
            if (!string.IsNullOrEmpty(query))
            {
                filtered = filtered.Where(a =>
                    (!string.IsNullOrEmpty(a.DisplayName) && a.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrEmpty(a.ProcessName) && a.ProcessName.Contains(query, StringComparison.OrdinalIgnoreCase)));
            }

            _dataGuardVisibleApps.Clear();
            foreach (var app in filtered)
            {
                _dataGuardVisibleApps.Add(app);
            }

            if (DataGuardEmptyText != null)
            {
                bool wasVisible = DataGuardEmptyText.Visibility == Visibility.Visible;
                bool isVisible = _dataGuardVisibleApps.Count == 0;
                DataGuardEmptyText.Visibility = isVisible ? Visibility.Visible : Visibility.Collapsed;
                if (announce && isVisible && !wasVisible)
                {
                    _accessibilityAnnouncer?.AnnounceStatus(DataGuardEmptyText.Text, "islandos-dataguard-status");
                }
            }

            if (restoreListFocus)
            {
                int targetIndex = -1;
                if (!string.IsNullOrEmpty(focusedAppId))
                {
                    for (int i = 0; i < _dataGuardVisibleApps.Count; i++)
                    {
                        if (string.Equals(_dataGuardVisibleApps[i].Id, focusedAppId, StringComparison.Ordinal))
                        {
                            targetIndex = i;
                            break;
                        }
                    }
                }

                if (targetIndex < 0 && _dataGuardVisibleApps.Count > 0)
                {
                    targetIndex = Math.Clamp(previousIndex, 0, _dataGuardVisibleApps.Count - 1);
                }

                DispatcherQueue.TryEnqueue(() => RestoreDataGuardListFocus(targetIndex, preferRemoveButton, restoreFocusState));
            }
        }

        private void RestoreDataGuardListFocus(int targetIndex, bool preferRemoveButton, FocusState focusState)
        {
            if (!_isExpanded || DataGuardPanel?.Visibility != Visibility.Visible)
            {
                return;
            }

            if (DataGuardAppsListView != null &&
                DataGuardAppsListView.IsLoaded &&
                DataGuardAppsListView.XamlRoot != null &&
                targetIndex >= 0 &&
                targetIndex < _dataGuardVisibleApps.Count)
            {
                if (DataGuardAppsListView.ContainerFromIndex(targetIndex) is DependencyObject container)
                {
                    var targetButton = FindFocusableButtonInRow(container, preferRemoveButton);
                    if (targetButton != null && targetButton.Focus(focusState))
                    {
                        return;
                    }

                    if (container is Control containerCtrl && containerCtrl.Focus(focusState))
                    {
                        return;
                    }
                }
            }

            if (DataGuardSearchContainer?.Visibility == Visibility.Visible && DataGuardSearchBox != null)
            {
                DataGuardSearchBox.Focus(focusState);
                return;
            }

            if (DataGuardSearchToggleBtn != null && DataGuardSearchToggleBtn.Visibility == Visibility.Visible)
            {
                DataGuardSearchToggleBtn.Focus(focusState);
                return;
            }

            DataGuardMasterToggle?.Focus(focusState);
        }

        private void RestoreDataGuardMasterToggleFocusIfNeeded()
        {
            if (!_dataGuardMasterTogglePendingFocus.HasValue)
            {
                return;
            }

            FocusState state = _dataGuardMasterTogglePendingFocus.Value;
            _dataGuardMasterTogglePendingFocus = null;

            if (_isExpanded && DataGuardPanel?.Visibility == Visibility.Visible && DataGuardMasterToggle != null && DataGuardMasterToggle.IsEnabled)
            {
                DataGuardMasterToggle.Focus(state);
            }
        }

        private void ShowDataGuardError(string errorMessage)
        {
            if (DataGuardErrorIcon != null)
            {
                DataGuardErrorIcon.Visibility = Visibility.Visible;
            }

            if (DataGuardStatusBadge != null && DataGuardStatusBadgeText != null)
            {
                DataGuardStatusBadge.Visibility = Visibility.Visible;
                if (_brushDataGuardErrorBg != null) DataGuardStatusBadge.Background = _brushDataGuardErrorBg;
                if (_brushDataGuardErrorText != null) DataGuardStatusBadgeText.Foreground = _brushDataGuardErrorText;
                DataGuardStatusBadgeText.Text = AccessibleStateFormatter.DataGuardErrorBadgeText;
            }

            if (DataGuardStatusText != null)
            {
                string formatted = AccessibleStateFormatter.FormatDataGuardErrorText(errorMessage);
                DataGuardStatusText.Text = formatted;
                ToolTipService.SetToolTip(DataGuardStatusText, formatted);
                if (_brushDataGuardErrorText != null)
                {
                    DataGuardStatusText.Foreground = _brushDataGuardErrorText;
                }
                if (!string.Equals(formatted, _lastAnnouncedDataGuardStatus, StringComparison.Ordinal))
                {
                    _lastAnnouncedDataGuardStatus = formatted;
                    _accessibilityAnnouncer?.AnnounceAlert($"Data Guard: {formatted}", "islandos-dataguard-status");
                }
            }
        }

        private void UpdateDataGuardStatusUI(DataGuardStatus status, bool announce = true)
        {
            if (DataGuardStatusBadge == null || DataGuardStatusBadgeText == null ||
                DataGuardStatusText == null || DataGuardMasterToggle == null)
            {
                return;
            }

            status ??= new DataGuardStatus();
            int allowedAppsCount = _dataGuardAllApps.Count(a => a.IsAllowed);

            if (status.IsBusy)
            {
                if (DataGuardErrorIcon != null) DataGuardErrorIcon.Visibility = Visibility.Collapsed;
                DataGuardStatusBadge.Visibility = Visibility.Visible;
                DataGuardStatusBadge.Background = _brushDataGuardBusyBg;
                DataGuardStatusBadgeText.Foreground = _brushDataGuardBusyText;
                DataGuardStatusBadgeText.Text = "BUSY";
                string busyText = DataGuardStatusFormatter.FormatStatusText(status, allowedAppsCount);
                DataGuardStatusText.Text = busyText;
                ToolTipService.SetToolTip(DataGuardStatusText, busyText);
                DataGuardStatusText.Foreground = _brushDataGuardBusyText;
                if (DataGuardMasterToggle.FocusState != FocusState.Unfocused || IsFocusInsideElement(DataGuardMasterToggle))
                {
                    bool isKeyboard = DataGuardMasterToggle.FocusState == FocusState.Keyboard || _focusCoordinator.IsKeyboardInitiated;
                    _dataGuardMasterTogglePendingFocus = _focusCoordinator.ResolveFocusState(isKeyboard);
                }
                DataGuardMasterToggle.IsEnabled = false;
                AnnounceDataGuardStatusIfChanged(busyText, announce);
                UpdateDataGuardMeteredBannerUI();
                return;
            }

            DataGuardMasterToggle.IsEnabled = true;
            RestoreDataGuardMasterToggleFocusIfNeeded();

            _isUpdatingDataGuardToggle = true;
            try
            {
                if (DataGuardMasterToggle.IsOn != status.IsEnabled)
                {
                    DataGuardMasterToggle.IsOn = status.IsEnabled;
                }
            }
            finally
            {
                _isUpdatingDataGuardToggle = false;
            }

            if (!string.IsNullOrWhiteSpace(status.LastError))
            {
                ShowDataGuardError(status.LastError);
                UpdateDataGuardMeteredBannerUI();
                return;
            }

            if (DataGuardErrorIcon != null) DataGuardErrorIcon.Visibility = Visibility.Collapsed;

            string statusText = DataGuardStatusFormatter.FormatStatusText(status, allowedAppsCount);
            DataGuardStatusText.Text = statusText;
            ToolTipService.SetToolTip(DataGuardStatusText, statusText);

            if (status.IsEnabled)
            {
                DataGuardStatusBadge.Visibility = Visibility.Visible;
                DataGuardStatusBadge.Background = _brushDataGuardOnBg;
                DataGuardStatusBadgeText.Foreground = _brushDataGuardOnText;
                DataGuardStatusBadgeText.Text = "ON";

                if (allowedAppsCount == 0 && status.AllowedAppCount == 0)
                {
                    DataGuardStatusText.Foreground = _brushDataGuardBusyText;
                }
                else
                {
                    DataGuardStatusText.Foreground = _brushDataGuardStatusOn;
                }
            }
            else
            {
                DataGuardStatusBadge.Visibility = Visibility.Collapsed;
                DataGuardStatusText.Foreground = _brushDataGuardOffText;
            }

            UpdateDataGuardMeteredBannerUI();
            AnnounceDataGuardStatusIfChanged($"Data Guard: {statusText}", announce);
        }

        private void AnnounceDataGuardStatusIfChanged(string text, bool announce)
        {
            if (string.Equals(text, _lastAnnouncedDataGuardStatus, StringComparison.Ordinal))
            {
                return;
            }

            bool hadPrevious = _lastAnnouncedDataGuardStatus != null;
            _lastAnnouncedDataGuardStatus = text;
            if (announce && hadPrevious)
            {
                _accessibilityAnnouncer?.AnnounceStatus(text, "islandos-dataguard-status");
            }
        }

        private void DataGuardMasterToggle_Toggled(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(DataGuardMasterToggle_Toggled), async () =>
            {
                if (_isUpdatingDataGuardToggle || !_isUiInitialized || _dataGuardController == null)
                {
                    return;
                }

                bool wantEnabled = DataGuardMasterToggle.IsOn;
                try
                {
                    if (wantEnabled)
                    {
                        if (_dataGuardAllApps.Count == 0)
                        {
                            await RefreshDataGuardAppsAsync();
                        }

                        bool enabled = await _dataGuardController.EnableAsync(SnapshotDataGuardApps(), _dataGuardSettings.AutoAllowEssentials);
                        if (!enabled)
                        {
                            _isUpdatingDataGuardToggle = true;
                            try
                            {
                                DataGuardMasterToggle.IsOn = false;
                            }
                            finally
                            {
                                _isUpdatingDataGuardToggle = false;
                            }
                        }
                    }
                    else
                    {
                        await _dataGuardController.DisableAsync();
                    }

                    UpdateDataGuardStatusUI(_dataGuardController.CurrentStatus);
                    UpdateCollapsedState();
                }
                catch (Exception ex)
                {
                    _isUpdatingDataGuardToggle = true;
                    try
                    {
                        DataGuardMasterToggle.IsOn = _dataGuardController.CurrentStatus.IsEnabled;
                    }
                    finally
                    {
                        _isUpdatingDataGuardToggle = false;
                    }

                    DataGuardMasterToggle.IsEnabled = true;
                    RestoreDataGuardMasterToggleFocusIfNeeded();
                    ShowDataGuardError($"Data Guard error: {ex.Message}");
                    UpdateCollapsedState();
                }
            });
        }

        private void DataGuardAppCheckBox_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(DataGuardAppCheckBox_Click), async () =>
            {
                if (sender is not FrameworkElement el || _dataGuardController == null)
                {
                    return;
                }

                try
                {
                    DataGuardAppEntry entry = el.DataContext as DataGuardAppEntry;
                    if (entry == null && el.Tag is string id)
                    {
                        entry = _dataGuardAllApps.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.Ordinal));
                    }

                    if (entry == null)
                    {
                        return;
                    }

                    bool isAllowed = !entry.IsAllowed;
                    var prevSaved = CloneSavedApps(_dataGuardSettings.AllowedApps);
                    var prevAllowed = SnapshotAllowedStates(_dataGuardAllApps);

                    entry.IsAllowed = isAllowed;

                    _dataGuardSettings.AllowedApps ??= new List<DataGuardSavedApp>();
                    string pathKey = DataGuardAppResolver.NormalizePathKey(entry.ExecutablePath);
                    var saved = _dataGuardSettings.AllowedApps.FirstOrDefault(s =>
                        string.Equals(DataGuardAppResolver.NormalizePathKey(s.ExecutablePath), pathKey, StringComparison.Ordinal));

                    if (saved != null)
                    {
                        saved.IsAllowed = isAllowed;
                        saved.DisplayName = entry.DisplayName;
                    }
                    else if (isAllowed)
                    {
                        _dataGuardSettings.AllowedApps.Add(new DataGuardSavedApp
                        {
                            DisplayName = entry.DisplayName,
                            ExecutablePath = entry.ExecutablePath,
                            IsAllowed = true,
                            IsUserAdded = entry.IsUserAdded
                        });
                    }

                    SaveDataGuardSettings();
                    SyncWifiSessionAppsDataGuardState();
                    UpdateDataGuardStatusUI(_dataGuardController.CurrentStatus);

                    if (_dataGuardController.CurrentStatus.IsEnabled)
                    {
                        bool synced = await _dataGuardController.SyncAllowedAppsAsync(SnapshotDataGuardApps(), _dataGuardSettings.AutoAllowEssentials);
                        if (!synced)
                        {
                            RestoreDataGuardState(prevSaved, prevAllowed);
                            return;
                        }
                        UpdateDataGuardStatusUI(_dataGuardController.CurrentStatus);
                        if (isAllowed)
                        {
                            RemoveBlockedFeedEntriesForPath(entry.ExecutablePath);
                        }
                    }
                }
                catch (Exception ex)
                {
                    ShowDataGuardError($"Could not update app rule: {ex.Message}");
                }
            });
        }

        private async Task AddDataGuardAppFromPickerAsync()
        {
            if (_dataGuardController == null) return;

            var picker = new FileOpenPicker();
            InitializeWithWindow.Initialize(picker, _hwnd);
            picker.FileTypeFilter.Add(".exe");
            var file = await picker.PickSingleFileAsync();
            if (file == null)
            {
                return;
            }

            if (!DataGuardAppResolver.IsValidWindowsExecutablePath(file.Path, out string validationError))
            {
                ShowDataGuardError(string.IsNullOrWhiteSpace(validationError)
                    ? "Please select a valid Windows .exe file."
                    : validationError);
                return;
            }

            _dataGuardSettings.AllowedApps ??= new List<DataGuardSavedApp>();
            var prevSaved = CloneSavedApps(_dataGuardSettings.AllowedApps);
            var prevAllowed = SnapshotAllowedStates(_dataGuardAllApps);

            string pathKey = DataGuardAppResolver.NormalizePathKey(file.Path);
            var existing = _dataGuardSettings.AllowedApps.FirstOrDefault(s =>
                string.Equals(DataGuardAppResolver.NormalizePathKey(s.ExecutablePath), pathKey, StringComparison.Ordinal));

            if (existing != null)
            {
                existing.IsAllowed = true;
                existing.IsUserAdded = true;
            }
            else
            {
                _dataGuardSettings.AllowedApps.Add(new DataGuardSavedApp
                {
                    DisplayName = DataGuardAppResolver.GetFriendlyAppName(file.Path),
                    ExecutablePath = file.Path,
                    IsAllowed = true,
                    IsUserAdded = true
                });
            }

            SaveDataGuardSettings();
            await RefreshDataGuardAppsAsync();

            if (_dataGuardController.CurrentStatus.IsEnabled)
            {
                bool synced = await _dataGuardController.SyncAllowedAppsAsync(SnapshotDataGuardApps(), _dataGuardSettings.AutoAllowEssentials);
                if (!synced)
                {
                    RestoreDataGuardState(prevSaved, prevAllowed);
                    await RefreshDataGuardAppsAsync();
                    return;
                }
                UpdateDataGuardStatusUI(_dataGuardController.CurrentStatus);
                RemoveBlockedFeedEntriesForPath(file.Path);
            }
        }

        private void DataGuardAddApp_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(DataGuardAddApp_Click), async () =>
            {
                if (_dataGuardController == null) return;

                try
                {
                    await AddDataGuardAppFromPickerAsync();
                }
                catch (Exception ex)
                {
                    ShowDataGuardError($"Could not add app: {ex.Message}");
                }
            });
        }

        private void DataGuardRemoveApp_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(DataGuardRemoveApp_Click), async () =>
            {
                if (sender is not Button btn || btn.Tag is not string id || _dataGuardController == null)
                {
                    return;
                }

                try
                {
                    var entry = _dataGuardAllApps.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.Ordinal));
                    if (entry == null)
                    {
                        return;
                    }

                    if (btn.FocusState != FocusState.Unfocused || _focusCoordinator.IsKeyboardInitiated)
                    {
                        int rowIndex = 0;
                        for (int i = 0; i < _dataGuardVisibleApps.Count; i++)
                        {
                            if (string.Equals(_dataGuardVisibleApps[i].Id, id, StringComparison.Ordinal))
                            {
                                rowIndex = i;
                                break;
                            }
                        }

                        _pendingDataGuardFocusIndex = rowIndex;
                        _pendingDataGuardFocusRemoveButton = true;
                        _pendingDataGuardFocusState = _focusCoordinator.ResolveFocusState(IsKeyboardFocusContext(btn));
                    }

                    _dataGuardSettings.AllowedApps ??= new List<DataGuardSavedApp>();
                    var prevSaved = CloneSavedApps(_dataGuardSettings.AllowedApps);
                    var prevAllowed = SnapshotAllowedStates(_dataGuardAllApps);

                    string pathKey = DataGuardAppResolver.NormalizePathKey(entry.ExecutablePath);
                    _dataGuardSettings.AllowedApps.RemoveAll(s =>
                        string.Equals(DataGuardAppResolver.NormalizePathKey(s.ExecutablePath), pathKey, StringComparison.Ordinal));

                    SaveDataGuardSettings();
                    await RefreshDataGuardAppsAsync();

                    if (_dataGuardController.CurrentStatus.IsEnabled)
                    {
                        bool synced = await _dataGuardController.SyncAllowedAppsAsync(SnapshotDataGuardApps(), _dataGuardSettings.AutoAllowEssentials);
                        if (!synced)
                        {
                            RestoreDataGuardState(prevSaved, prevAllowed);
                            await RefreshDataGuardAppsAsync();
                            return;
                        }
                        UpdateDataGuardStatusUI(_dataGuardController.CurrentStatus);
                    }
                }
                catch (Exception ex)
                {
                    ShowDataGuardError($"Could not remove app: {ex.Message}");
                }
            });
        }

        private void DataGuardRefresh_Click(object sender, RoutedEventArgs e)
        {
            _ = RefreshDataGuardAppsAsync();
            if (_dataGuardController?.CurrentStatus.IsEnabled == true)
            {
                _ = RefreshDataGuardBlockedEventsAsync();
            }
        }

        private void DataGuardClearAllowed_Click(object sender, RoutedEventArgs e)
        {
            if (_dataGuardController == null) return;

            int allowedCount = _dataGuardAllApps.Count(a => a.IsAllowed);
            if (allowedCount == 0)
            {
                allowedCount = _dataGuardSettings?.AllowedApps?.Count(s => s != null && s.IsAllowed) ?? 0;
            }

            if (allowedCount == 0)
            {
                if (DataGuardClearConfirmBar != null) DataGuardClearConfirmBar.Visibility = Visibility.Collapsed;
                return;
            }

            if (DataGuardClearConfirmText != null)
            {
                DataGuardClearConfirmText.Text = _dataGuardController.CurrentStatus.IsEnabled
                    ? $"Clear {allowedCount} allowed {(allowedCount == 1 ? "app" : "apps")}? Non-essential traffic will be blocked."
                    : $"Clear {allowedCount} allowed {(allowedCount == 1 ? "app" : "apps")}?";
            }

            if (DataGuardClearConfirmBar != null)
            {
                DataGuardClearConfirmBar.Visibility = Visibility.Visible;
                if (_isExpanded && _activeTab == "DataGuard")
                {
                    RecalculateTargetSize();
                }
            }
        }

        private void DataGuardClearCancel_Click(object sender, RoutedEventArgs e)
        {
            if (DataGuardClearConfirmBar != null)
            {
                DataGuardClearConfirmBar.Visibility = Visibility.Collapsed;
                if (_isExpanded && _activeTab == "DataGuard")
                {
                    RecalculateTargetSize();
                }
            }
        }

        private void DataGuardClearConfirm_Click(object sender, RoutedEventArgs e)
        {
            if (DataGuardClearConfirmBar != null)
            {
                DataGuardClearConfirmBar.Visibility = Visibility.Collapsed;
            }

            RunUiAction(nameof(DataGuardClearConfirm_Click), async () =>
            {
                if (_dataGuardController == null) return;

                try
                {
                    _dataGuardSettings.AllowedApps ??= new List<DataGuardSavedApp>();
                    var prevSaved = CloneSavedApps(_dataGuardSettings.AllowedApps);
                    var prevAllowed = SnapshotAllowedStates(_dataGuardAllApps);

                    foreach (var saved in _dataGuardSettings.AllowedApps)
                    {
                        saved.IsAllowed = false;
                    }

                    foreach (var entry in _dataGuardAllApps)
                    {
                        entry.IsAllowed = false;
                    }

                    SaveDataGuardSettings();
                    await RefreshDataGuardAppsAsync();

                    if (_dataGuardController.CurrentStatus.IsEnabled)
                    {
                        bool synced = await _dataGuardController.SyncAllowedAppsAsync(SnapshotDataGuardApps(), _dataGuardSettings.AutoAllowEssentials);
                        if (!synced)
                        {
                            RestoreDataGuardState(prevSaved, prevAllowed);
                            await RefreshDataGuardAppsAsync();
                            return;
                        }
                    }

                    UpdateDataGuardStatusUI(_dataGuardController.CurrentStatus);
                }
                catch (Exception ex)
                {
                    ShowDataGuardError($"Could not clear apps: {ex.Message}");
                }
            });
        }

        private void UpdateDataGuardBlockedSectionVisibility()
        {
            if (DataGuardBlockedSection == null) return;

            bool shouldShow = _dataGuardController?.CurrentStatus.IsEnabled == true && _dataGuardBlockedApps.Count > 0;
            Visibility target = shouldShow ? Visibility.Visible : Visibility.Collapsed;
            bool changed = DataGuardBlockedSection.Visibility != target;
            DataGuardBlockedSection.Visibility = target;

            if (DataGuardBlockedCountText != null)
            {
                DataGuardBlockedCountText.Text = _dataGuardBlockedApps.Count.ToString();
            }

            if (changed && _isExpanded && _activeTab == "DataGuard")
            {
                RecalculateTargetSize();
            }
        }

        private void RemoveBlockedFeedEntriesForPath(string executablePath)
        {
            string key = DataGuardAppResolver.NormalizePathKey(executablePath);
            if (string.IsNullOrEmpty(key)) return;

            bool removed = false;
            for (int i = _dataGuardBlockedApps.Count - 1; i >= 0; i--)
            {
                if (string.Equals(DataGuardAppResolver.NormalizePathKey(_dataGuardBlockedApps[i].ExecutablePath), key, StringComparison.Ordinal))
                {
                    _dataGuardBlockedApps.RemoveAt(i);
                    removed = true;
                }
            }

            if (removed)
            {
                UpdateDataGuardBlockedSectionVisibility();
            }
        }

        private async Task RefreshDataGuardBlockedEventsAsync()
        {
            var controller = _dataGuardController;
            if (controller == null || _isExiting || _isPollingDataGuardBlocked || !controller.CurrentStatus.IsEnabled)
            {
                return;
            }

            _isPollingDataGuardBlocked = true;
            try
            {
                var events = await controller.GetBlockedEventsAsync();
                if (_isExiting || _dataGuardController == null || !controller.CurrentStatus.IsEnabled)
                {
                    return;
                }

                var allowedKeys = new HashSet<string>(
                    _dataGuardAllApps
                        .Where(a => a != null && a.IsAllowed && !string.IsNullOrWhiteSpace(a.ExecutablePath))
                        .Select(a => DataGuardAppResolver.NormalizePathKey(a.ExecutablePath)),
                    StringComparer.Ordinal);

                var filtered = (events ?? new List<DataGuardBlockedEvent>())
                    .Where(e => e != null && !string.IsNullOrWhiteSpace(e.ExecutablePath))
                    .Where(e => !allowedKeys.Contains(DataGuardAppResolver.NormalizePathKey(e.ExecutablePath)))
                    .ToList();

                _dataGuardBlockedApps.Clear();
                foreach (var item in filtered)
                {
                    _dataGuardBlockedApps.Add(item);
                }

                UpdateDataGuardBlockedSectionVisibility();
            }
            catch { }
            finally
            {
                _isPollingDataGuardBlocked = false;
            }
        }

        private void DataGuardAllowBlockedApp_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(DataGuardAllowBlockedApp_Click), async () =>
            {
                if (sender is not FrameworkElement el || _dataGuardController == null) return;

                string exePath = el.Tag as string;
                if (string.IsNullOrWhiteSpace(exePath) && el.DataContext is DataGuardBlockedEvent ev)
                {
                    exePath = ev.ExecutablePath;
                }

                if (string.IsNullOrWhiteSpace(exePath) ||
                    !DataGuardAppResolver.IsValidWindowsExecutablePath(exePath, out _))
                {
                    return;
                }

                try
                {
                    _dataGuardSettings.AllowedApps ??= new List<DataGuardSavedApp>();
                    var prevSaved = CloneSavedApps(_dataGuardSettings.AllowedApps);
                    var prevAllowed = SnapshotAllowedStates(_dataGuardAllApps);

                    string pathKey = DataGuardAppResolver.NormalizePathKey(exePath);
                    string friendly = DataGuardAppResolver.GetFriendlyAppName(exePath);

                    var existingEntry = _dataGuardAllApps.FirstOrDefault(a =>
                        string.Equals(DataGuardAppResolver.NormalizePathKey(a.ExecutablePath), pathKey, StringComparison.Ordinal));
                    if (existingEntry != null)
                    {
                        existingEntry.IsAllowed = true;
                    }

                    var saved = _dataGuardSettings.AllowedApps.FirstOrDefault(s =>
                        string.Equals(DataGuardAppResolver.NormalizePathKey(s.ExecutablePath), pathKey, StringComparison.Ordinal));
                    if (saved != null)
                    {
                        saved.IsAllowed = true;
                        saved.DisplayName = friendly;
                    }
                    else
                    {
                        _dataGuardSettings.AllowedApps.Add(new DataGuardSavedApp
                        {
                            DisplayName = friendly,
                            ExecutablePath = exePath,
                            IsAllowed = true,
                            IsUserAdded = true
                        });
                    }

                    SaveDataGuardSettings();
                    await RefreshDataGuardAppsAsync();

                    if (_dataGuardController.CurrentStatus.IsEnabled)
                    {
                        bool synced = await _dataGuardController.SyncAllowedAppsAsync(SnapshotDataGuardApps(), _dataGuardSettings.AutoAllowEssentials);
                        if (!synced)
                        {
                            RestoreDataGuardState(prevSaved, prevAllowed);
                            await RefreshDataGuardAppsAsync();
                            return;
                        }
                        UpdateDataGuardStatusUI(_dataGuardController.CurrentStatus);
                    }

                    RemoveBlockedFeedEntriesForPath(exePath);
                }
                catch (Exception ex)
                {
                    ShowDataGuardError($"Could not allow app: {ex.Message}");
                }
            });
        }

        private void UpdateDataGuardMeteredBannerUI()
        {
            if (DataGuardMeteredBadge != null)
            {
                DataGuardMeteredBadge.Visibility = _isCurrentWifiMetered ? Visibility.Visible : Visibility.Collapsed;
            }

            if (DataGuardMeteredBanner == null) return;

            bool isGuardOn = _dataGuardController?.CurrentStatus.IsEnabled == true;
            bool isDismissed = !string.IsNullOrEmpty(_currentWifiMeteredSsid) &&
                string.Equals(_dismissedMeteredSsid, _currentWifiMeteredSsid, StringComparison.OrdinalIgnoreCase);

            bool showBanner = _isCurrentWifiMetered && !isGuardOn && !isDismissed;
            Visibility target = showBanner ? Visibility.Visible : Visibility.Collapsed;
            bool changed = DataGuardMeteredBanner.Visibility != target;
            DataGuardMeteredBanner.Visibility = target;

            if (showBanner && DataGuardMeteredBannerText != null)
            {
                DataGuardMeteredBannerText.Text = string.IsNullOrWhiteSpace(_currentWifiMeteredSsid)
                    ? "Metered Wi-Fi detected"
                    : $"Metered: {_currentWifiMeteredSsid}";
            }

            if (changed && _isExpanded && _activeTab == "DataGuard")
            {
                RecalculateTargetSize();
            }
        }

        private void DataGuardMeteredEnable_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(DataGuardMeteredEnable_Click), async () =>
            {
                if (_dataGuardController == null || _dataGuardController.CurrentStatus.IsEnabled)
                {
                    return;
                }

                try
                {
                    if (_dataGuardAllApps.Count == 0)
                    {
                        await RefreshDataGuardAppsAsync();
                    }

                    await _dataGuardController.EnableAsync(SnapshotDataGuardApps(), _dataGuardSettings.AutoAllowEssentials);
                    UpdateDataGuardStatusUI(_dataGuardController.CurrentStatus);
                    UpdateCollapsedState();
                }
                catch (Exception ex)
                {
                    ShowDataGuardError($"Data Guard error: {ex.Message}");
                }
            });
        }

        private void DataGuardMeteredDismiss_Click(object sender, RoutedEventArgs e)
        {
            _dismissedMeteredSsid = _currentWifiMeteredSsid;
            UpdateDataGuardMeteredBannerUI();
        }

        private void SetDataGuardSearchOpen(bool open)
        {
            if (DataGuardSearchContainer != null) DataGuardSearchContainer.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            if (DataGuardSearchToggleBtn != null)
            {
                DataGuardSearchToggleBtn.Background = open ? GetCachedBrush(0xFF, 0x24, 0x26, 0x2C) : GetCachedBrush(0xFF, 0x18, 0x1A, 0x1F);
                DataGuardSearchToggleBtn.BorderBrush = GetCachedBrush(0, 0, 0, 0);
            }
            if (open)
            {
                PromoteInputFocusForTextInput(DataGuardSearchBox);
            }
            else if (DataGuardSearchBox != null && !string.IsNullOrEmpty(DataGuardSearchBox.Text))
            {
                DataGuardSearchBox.Text = "";
                ApplyDataGuardFilter();
            }
            if (_isExpanded && _activeTab == "DataGuard")
            {
                RecalculateTargetSize();
            }
        }

        private void DataGuardSearchToggle_Click(object sender, RoutedEventArgs e)
        {
            bool isOpen = DataGuardSearchContainer?.Visibility == Visibility.Visible;
            SetDataGuardSearchOpen(!isOpen);
        }

        private void DataGuardSearchBox_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Escape)
            {
                e.Handled = true;
                _suppressTextInputBlurDemote = true;
                SetDataGuardSearchOpen(false);
                DataGuardSearchToggleBtn?.Focus(FocusState.Programmatic);
            }
        }

        private void DataGuardSearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            ApplyDataGuardFilter();
        }

        // ====================================================================
        // 11B. WI-FI SESSION DATA USAGE (CURRENT & LAST SESSION + TOP APPS)
        // ====================================================================
        private async Task LoadWifiSessionAsync()
        {
            try
            {
                if (string.IsNullOrWhiteSpace(_wifiSessionDataPath)) return;
                var persisted = await _jsonStore.ReadAsync(_wifiSessionDataPath, IslandOSJsonContext.Default.PersistedWifiSessionState);
                if (persisted?.LastSession != null)
                {
                    _wifiSessionTracker.LoadPersistedState(persisted);
                    await EnqueueOnUiThreadAsync(() =>
                    {
                        if (_shutdownResourcesDisposed) return;
                        RenderWifiSessionSnapshot(_wifiSessionTracker.GetSnapshot());
                    });
                }
            }
            catch { }
        }

        private void SaveWifiSessionState()
        {
            try
            {
                if (string.IsNullOrWhiteSpace(_wifiSessionDataPath)) return;
                _jsonStore.ScheduleSave(
                    _wifiSessionDataPath,
                    _wifiSessionTracker.ExportPersistedState(),
                    IslandOSJsonContext.Default.PersistedWifiSessionState);
            }
            catch { }
        }

        private void SampleAndRenderWifiSession(bool refreshApps)
        {
            if (_shutdownResourcesDisposed) return;

            if (_isSamplingWifiSession)
            {
                _wifiSessionSamplePending = true;
                _wifiSessionPendingRefreshApps |= refreshApps;
                return;
            }

            _isSamplingWifiSession = true;
            bool isWifiConnected = _wasWifiConnected;
            string lastWifiSsid = _lastWifiSsid;

            _ = Task.Run(() =>
            {
                WifiSessionSnapshot snap = null;
                try
                {
                    snap = _wifiSessionTracker.SampleNow(isWifiConnected, lastWifiSsid);
                }
                catch { }

                var dispatcher = DispatcherQueue;
                if (dispatcher == null || _shutdownResourcesDisposed)
                {
                    _isSamplingWifiSession = false;
                    _wifiSessionSamplePending = false;
                    _wifiSessionPendingRefreshApps = false;
                    return;
                }

                bool enqueued = dispatcher.TryEnqueue(() =>
                {
                    _isSamplingWifiSession = false;
                    bool runPending = _wifiSessionSamplePending;
                    bool pendingRefreshApps = _wifiSessionPendingRefreshApps;
                    _wifiSessionSamplePending = false;
                    _wifiSessionPendingRefreshApps = false;

                    if (_shutdownResourcesDisposed) return;

                    if (snap != null)
                    {
                        try
                        {
                            if (snap.SessionJustFinalized)
                            {
                                SaveWifiSessionState();
                            }

                            RenderWifiSessionSnapshot(snap);

                            if (refreshApps)
                            {
                                _ = RefreshWifiSessionAppsAsync(force: snap.SessionJustFinalized);
                            }
                        }
                        catch { }
                    }

                    if (runPending)
                    {
                        SampleAndRenderWifiSession(pendingRefreshApps);
                    }
                });

                if (!enqueued)
                {
                    _isSamplingWifiSession = false;
                    _wifiSessionSamplePending = false;
                    _wifiSessionPendingRefreshApps = false;
                }
            });
        }

        private async Task RefreshWifiSessionAppsAsync(bool force)
        {
            try
            {
                var updated = await _wifiSessionTracker.RefreshPerAppUsageAsync(force);
                if (!updated.IsConnected && updated.LastSession != null)
                {
                    SaveWifiSessionState();
                }
                DispatcherQueue?.TryEnqueue(() =>
                {
                    if (_shutdownResourcesDisposed) return;
                    RenderWifiSessionSnapshot(updated);
                });
            }
            catch { }
        }

        private void RenderWifiSessionSnapshot(WifiSessionSnapshot snap)
        {
            if (snap == null) return;
            var rec = snap.ActiveRecord;
            string totalStr = rec != null ? WifiSessionFormatter.FormatBytes(rec.TotalBytes) : "0 B";
            string miniPrefix = snap.IsConnected ? "Wi-Fi" : "Last";

            if (SysWifiSessionSummaryText != null)
            {
                SysWifiSessionSummaryText.Text = rec != null
                    ? $"{(snap.IsConnected ? "Session" : "Last")}: {totalStr}"
                    : "Session: 0 B";
            }

            if (DataGuardSessionMiniText != null)
            {
                DataGuardSessionMiniText.Text = rec != null
                    ? $"{miniPrefix}: {totalStr}"
                    : "Wi-Fi: 0 B";
            }

            if (WifiSessionBadgeText != null && WifiSessionBadge != null)
            {
                if (snap.IsConnected)
                {
                    WifiSessionBadgeText.Text = "CURRENT";
                    WifiSessionBadgeText.Foreground = GetCachedBrush(255, 52, 211, 153);
                    WifiSessionBadge.Background = GetCachedBrush(0x26, 0x10, 0xB9, 0x81);
                }
                else
                {
                    WifiSessionBadgeText.Text = "LAST SESSION";
                    WifiSessionBadgeText.Foreground = GetCachedBrush(255, 251, 191, 36);
                    WifiSessionBadge.Background = GetCachedBrush(0x26, 0xF5, 0x9E, 0x0B);
                }
            }

            bool showMetered = snap.IsConnected && snap.IsMetered;
            _isCurrentWifiMetered = showMetered;
            _currentWifiMeteredSsid = snap.IsConnected ? (rec?.Ssid ?? "") : "";
            if (!showMetered)
            {
                _notifiedMeteredSsid = "";
            }

            if (WifiMeteredBadge != null)
            {
                WifiMeteredBadge.Visibility = showMetered ? Visibility.Visible : Visibility.Collapsed;
            }
            UpdateDataGuardMeteredBannerUI();

            if (snap.MeteredJustDetected && showMetered && _dataGuardController?.CurrentStatus.IsEnabled != true)
            {
                string ssidKey = _currentWifiMeteredSsid ?? "";
                if (!string.Equals(_notifiedMeteredSsid, ssidKey, StringComparison.OrdinalIgnoreCase))
                {
                    _notifiedMeteredSsid = ssidKey;
                    ShowNotificationBanner(
                        "METERED WI-FI",
                        string.IsNullOrWhiteSpace(ssidKey) ? "Metered network detected" : $"Metered: {ssidKey}",
                        "Open Data Guard to turn on protection and save data",
                        "\uE701",
                        "DataGuard");
                }
            }

            if (WifiSessionResetBtn != null)
            {
                WifiSessionResetBtn.Visibility = snap.IsConnected ? Visibility.Visible : Visibility.Collapsed;
            }

            if (rec == null)
            {
                if (WifiSessionSsidText != null) WifiSessionSsidText.Text = "Not connected";
                if (WifiSessionDurationText != null) WifiSessionDurationText.Text = "";
                if (WifiSessionTotalText != null) WifiSessionTotalText.Text = "0 B";
                if (WifiSessionBreakdownText != null) WifiSessionBreakdownText.Text = "Connect to Wi-Fi to start tracking your session";
                WifiSessionFormatter.SyncAppsCollection(_wifiSessionApps, null);
                if (WifiSessionAppsEmptyText != null)
                {
                    WifiSessionAppsEmptyText.Text = "No Wi-Fi session recorded yet.";
                    WifiSessionAppsEmptyText.Visibility = Visibility.Visible;
                }
                return;
            }

            DateTime endTime = snap.IsConnected ? DateTime.UtcNow : (rec.EndedAtUtc ?? DateTime.UtcNow);
            string durStr = WifiSessionFormatter.FormatDuration(endTime - rec.ConnectedAtUtc);

            if (WifiSessionSsidText != null) WifiSessionSsidText.Text = string.IsNullOrWhiteSpace(rec.Ssid) ? "Wi-Fi" : rec.Ssid;
            if (WifiSessionDurationText != null) WifiSessionDurationText.Text = $"• {durStr}";
            if (WifiSessionTotalText != null) WifiSessionTotalText.Text = totalStr;
            if (WifiSessionBreakdownText != null)
            {
                WifiSessionBreakdownText.Text = $"↓ {WifiSessionFormatter.FormatBytes(rec.BytesReceived)}  •  ↑ {WifiSessionFormatter.FormatBytes(rec.BytesSent)}";
            }

            WifiSessionFormatter.SyncAppsCollection(_wifiSessionApps, rec.TopApps);

            SyncWifiSessionAppsDataGuardState();

            if (WifiSessionAppsEmptyText != null)
            {
                WifiSessionAppsEmptyText.Visibility = _wifiSessionApps.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                if (_wifiSessionApps.Count == 0)
                {
                    WifiSessionAppsEmptyText.Text = "No app data yet";
                }
            }
        }

        private void SyncWifiSessionAppsDataGuardState()
        {
            foreach (var app in _wifiSessionApps)
            {
                if (app == null) continue;
                var match = DataGuardAppResolver.FindMatchingAppEntry(app.AppName, app.AttributionId, _dataGuardAllApps);
                app.IsAllowedInDataGuard = match?.IsAllowed ?? false;
                app.MatchedExecutablePath = match?.ExecutablePath ?? "";
            }
        }

        private void WifiSessionAppAction_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(WifiSessionAppAction_Click), async () =>
            {
                if (sender is not FrameworkElement el || el.DataContext is not WifiSessionAppUsage usage || _dataGuardController == null)
                {
                    return;
                }

                try
                {
                    if (_dataGuardAllApps.Count == 0)
                    {
                        await RefreshDataGuardAppsAsync();
                    }

                    var match = DataGuardAppResolver.FindMatchingAppEntry(usage.AppName, usage.AttributionId, _dataGuardAllApps);
                    if (match == null)
                    {
                        await AddDataGuardAppFromPickerAsync();
                        SyncWifiSessionAppsDataGuardState();
                        return;
                    }

                    bool targetAllowed = !match.IsAllowed;
                    var prevSaved = CloneSavedApps(_dataGuardSettings.AllowedApps);
                    var prevAllowed = SnapshotAllowedStates(_dataGuardAllApps);

                    match.IsAllowed = targetAllowed;
                    _dataGuardSettings.AllowedApps ??= new List<DataGuardSavedApp>();
                    string pathKey = DataGuardAppResolver.NormalizePathKey(match.ExecutablePath);
                    var saved = _dataGuardSettings.AllowedApps.FirstOrDefault(s =>
                        string.Equals(DataGuardAppResolver.NormalizePathKey(s.ExecutablePath), pathKey, StringComparison.Ordinal));

                    if (saved != null)
                    {
                        saved.IsAllowed = targetAllowed;
                        saved.DisplayName = match.DisplayName;
                    }
                    else if (targetAllowed)
                    {
                        _dataGuardSettings.AllowedApps.Add(new DataGuardSavedApp
                        {
                            DisplayName = match.DisplayName,
                            ExecutablePath = match.ExecutablePath,
                            IsAllowed = true,
                            IsUserAdded = match.IsUserAdded
                        });
                    }

                    SaveDataGuardSettings();
                    SyncWifiSessionAppsDataGuardState();
                    UpdateDataGuardStatusUI(_dataGuardController.CurrentStatus);

                    if (_dataGuardController.CurrentStatus.IsEnabled)
                    {
                        bool synced = await _dataGuardController.SyncAllowedAppsAsync(SnapshotDataGuardApps(), _dataGuardSettings.AutoAllowEssentials);
                        if (!synced)
                        {
                            RestoreDataGuardState(prevSaved, prevAllowed);
                            return;
                        }
                        UpdateDataGuardStatusUI(_dataGuardController.CurrentStatus);
                        if (targetAllowed)
                        {
                            RemoveBlockedFeedEntriesForPath(match.ExecutablePath);
                        }
                    }
                }
                catch (Exception ex)
                {
                    ShowDataGuardError($"Could not update app rule: {ex.Message}");
                }
            });
        }

        private void SetDataGuardSubView(bool showWifiUsage, bool triggerSample = true)
        {
            _isDataGuardWifiView = showWifiUsage;

            if (DataGuardAppsView != null) DataGuardAppsView.Visibility = showWifiUsage ? Visibility.Collapsed : Visibility.Visible;
            if (DataGuardAppsToolbar != null) DataGuardAppsToolbar.Visibility = showWifiUsage ? Visibility.Collapsed : Visibility.Visible;
            if (showWifiUsage && DataGuardSearchContainer != null && DataGuardSearchContainer.Visibility == Visibility.Visible)
            {
                SetDataGuardSearchOpen(false);
            }
            if (DataGuardWifiUsageView != null) DataGuardWifiUsageView.Visibility = showWifiUsage ? Visibility.Visible : Visibility.Collapsed;

            if (DataGuardAppsViewBtn != null) DataGuardAppsViewBtn.IsChecked = !showWifiUsage;
            if (DataGuardUsageViewBtn != null) DataGuardUsageViewBtn.IsChecked = showWifiUsage;

            if (showWifiUsage && triggerSample)
            {
                SampleAndRenderWifiSession(refreshApps: true);
            }
            else if (_dataGuardController?.CurrentStatus.IsEnabled == true && _isExpanded && _activeTab == "DataGuard")
            {
                _ = RefreshDataGuardBlockedEventsAsync();
            }

            SyncActiveTimers();

            if (_isExpanded && _activeTab == "DataGuard")
            {
                RecalculateTargetSize();
            }
        }

        private void DataGuardSwitchView_Click(object sender, RoutedEventArgs e)
        {
            if (sender is RadioButton btn && btn.Tag is string tag)
            {
                SetDataGuardSubView(string.Equals(tag, "Usage", StringComparison.OrdinalIgnoreCase));
            }
        }

        private void SystemNetworkCard_Click(object sender, RoutedEventArgs e)
        {
            SetDataGuardSubView(showWifiUsage: true, triggerSample: false);
            if (_isExpanded)
            {
                SwitchExpandedTab("DataGuard");
            }
            else
            {
                ExpandIsland("DataGuard");
            }
        }

        private void WifiSessionRefresh_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(WifiSessionRefresh_Click), async () =>
            {
                SampleAndRenderWifiSession(refreshApps: false);
                await RefreshWifiSessionAppsAsync(force: true);
            });
        }

        private void WifiSessionReset_Click(object sender, RoutedEventArgs e)
        {
            var snap = _wifiSessionTracker.ResetCurrentSession();
            RenderWifiSessionSnapshot(snap);
        }
        // ====================================================================
        // 11. AUTO-UPDATER UI INTEGRATION
        // ====================================================================
        private void InitializeAppUpdater()
        {
            try
            {
                _appUpdateService = AppUpdateService.CreateDeferredInstallCheck();
                _appUpdateService.AutoUpdateEnabled = _autoUpdateEnabled;
                _appUpdateService.IsDataGuardActive = () => _dataGuardController?.CurrentStatus.IsEnabled == true;
                _appUpdateService.StatusChanged += OnAppUpdateStatusChanged;
                ApplyUpdateStatusToUI(_appUpdateService.CurrentStatus, announce: false);
                _appUpdateService.StartBackgroundChecks();
            }
            catch { }
        }

        private void OnAppUpdateStatusChanged(UpdateStatusSnapshot snapshot)
        {
            if (snapshot == null) return;
            DispatcherQueue.TryEnqueue(() => ApplyUpdateStatusToUI(snapshot));
        }

        private void ApplyUpdateStatusToUI(UpdateStatusSnapshot snapshot, bool announce = true)
        {
            if (snapshot == null) return;

            _unifiedDownloadFeed?.ReportAppUpdateStatus(snapshot);

            bool ready = snapshot.Stage == UpdateStage.ReadyToInstall;
            bool portableNotice = snapshot.Stage == UpdateStage.PortableNotifyOnly;
            bool failed = snapshot.Stage == UpdateStage.Failed;
            bool wasReady = _updateReadyToInstall;
            _updateReadyToInstall = ready;

            string updateStatusMessage = string.IsNullOrWhiteSpace(snapshot.Message)
                ? $"v{snapshot.CurrentVersion}"
                : snapshot.Message;
            if (UpdateStatusText != null)
            {
                UpdateStatusText.Text = updateStatusMessage;
            }

            if (CheckUpdateBtn != null)
            {
                CheckUpdateBtn.IsEnabled = snapshot.Stage != UpdateStage.Checking &&
                                           snapshot.Stage != UpdateStage.Downloading &&
                                           snapshot.Stage != UpdateStage.Installing;
            }

            if (InstallUpdateBtn != null)
            {
                if (ready)
                {
                    InstallUpdateBtn.Content = "Restart & Update";
                    InstallUpdateBtn.Visibility = Visibility.Visible;
                }
                else if (portableNotice || failed)
                {
                    InstallUpdateBtn.Content = "Open Releases";
                    InstallUpdateBtn.Visibility = Visibility.Visible;
                }
                else
                {
                    InstallUpdateBtn.Visibility = Visibility.Collapsed;
                }
            }

            if (ready != wasReady)
            {
                UpdateCollapsedState();
            }

            bool bannerTriggered = false;
            if (ready && !_updateBannerShown && !_isRecordingActive)
            {
                _updateBannerShown = true;
                bannerTriggered = true;
                ShowNotificationBanner(
                    "UPDATE READY",
                    $"IslandOS v{snapshot.AvailableVersion} downloaded",
                    "Click Update in pill or Settings to restart & install",
                    "\uE896",
                    "Settings");
            }

            if (!string.Equals(updateStatusMessage, _lastAnnouncedUpdateStatus, StringComparison.Ordinal))
            {
                bool hadPrevious = _lastAnnouncedUpdateStatus != null;
                _lastAnnouncedUpdateStatus = updateStatusMessage;
                if (announce && hadPrevious && !bannerTriggered)
                {
                    if (failed)
                    {
                        _accessibilityAnnouncer?.AnnounceAlert(updateStatusMessage, "islandos-update-status");
                    }
                    else
                    {
                        _accessibilityAnnouncer?.AnnounceStatus(updateStatusMessage, "islandos-update-status");
                    }
                }
            }
        }

        private void InitializeDownloadsWatcher()
        {
            try
            {
                if (_unifiedDownloadFeed == null)
                {
                    _unifiedDownloadFeed = new UnifiedDownloadFeed();
                    _unifiedDownloadFeed.StateChanged += OnUnifiedDownloadStateChanged;
                }

                if (_downloadsWatcherService == null)
                {
                    _downloadsWatcherService = new DownloadsWatcherService();
                    _downloadsWatcherService.SnapshotChanged += OnBrowserDownloadsSnapshotChanged;
                }

                if (_watchDownloadsFolder)
                {
                    _downloadsWatcherService.Start();
                }

                if (_appUpdateService != null)
                {
                    _unifiedDownloadFeed.ReportAppUpdateStatus(_appUpdateService.CurrentStatus);
                }

                if (_tinyAsrService != null)
                {
                    _unifiedDownloadFeed.ReportTinyAsrStatus(_tinyAsrService.GetSnapshot());
                }
            }
            catch { }
        }

        private void InitializeScreenshotCueMonitor()
        {
            try
            {
                if (_screenshotCueMonitor == null)
                {
                    _screenshotCueMonitor = new ScreenshotCueMonitor();
                    _screenshotCueMonitor.ScreenshotDetected += OnScreenshotFolderFileDetected;
                }

                _screenshotCueMonitor.Start();
            }
            catch { }
        }

        private void OnScreenshotFolderFileDetected(object sender, ScreenshotDetectedEventArgs e)
        {
            if (e == null || string.IsNullOrWhiteSpace(e.FilePath) || _hardwareMonitorsDisposed)
            {
                return;
            }

            _ = ShowScreenshotCueFromFileAsync(e.FilePath, e.Source);
        }

        private async Task ShowScreenshotCueFromFileAsync(string filePath, ScreenshotCueSource source)
        {
            if (string.IsNullOrWhiteSpace(filePath) || _hardwareMonitorsDisposed)
            {
                return;
            }

            var outcome = _screenshotCueDeduplicator.Evaluate(source, filePath);
            if (outcome == ScreenshotCueDeduplicationOutcome.Suppress)
            {
                return;
            }

            if (outcome == ScreenshotCueDeduplicationOutcome.UpgradeExistingFile)
            {
                DispatcherQueue?.TryEnqueue(() =>
                {
                    if (_isScreenshotCueActive && !_hardwareMonitorsDisposed)
                    {
                        _activeScreenshotFilePath = filePath;
                        _pendingScreenshotPersistTask = null;
                    }
                });
                return;
            }

            long cueGeneration = Interlocked.Increment(ref _screenshotCueGeneration);
            Windows.Graphics.Imaging.SoftwareBitmap thumbBitmap = await Task.Run(
                () => DecodeDownscaledThumbnailFromFileAsync(filePath)).ConfigureAwait(false);

            DispatcherQueue?.TryEnqueue(() =>
            {
                if (_hardwareMonitorsDisposed)
                {
                    try { thumbBitmap?.Dispose(); } catch { }
                    return;
                }

                SubmitScreenshotCueOnUi(
                    filePath: filePath,
                    source: source,
                    thumbnailBitmap: thumbBitmap,
                    pendingFilePathTask: null,
                    generation: cueGeneration);
            });
        }

        private void PresentScreenshotCue(
            string filePath,
            ScreenshotCueSource source,
            Windows.Graphics.Imaging.SoftwareBitmap thumbnailBitmap,
            Task<string> pendingFilePathTask,
            long generation)
        {
            if (_hardwareMonitorsDisposed)
            {
                try { thumbnailBitmap?.Dispose(); } catch { }
                return;
            }

            var outcome = _screenshotCueDeduplicator.Evaluate(source, filePath);
            if (outcome == ScreenshotCueDeduplicationOutcome.Suppress)
            {
                try { thumbnailBitmap?.Dispose(); } catch { }
                return;
            }

            SubmitScreenshotCueOnUi(filePath, source, thumbnailBitmap, pendingFilePathTask, generation);
        }

        private void SubmitScreenshotCueOnUi(
            string filePath,
            ScreenshotCueSource source,
            Windows.Graphics.Imaging.SoftwareBitmap thumbnailBitmap,
            Task<string> pendingFilePathTask,
            long generation)
        {
            if (!_internalAlertsEnabled || _isExpanded || _isRecordingActive || _isVoiceListeningActive || _cueCoordinator == null)
            {
                try { thumbnailBitmap?.Dispose(); } catch { }
                return;
            }

            var result = _cueCoordinator.Submit(new EphemeralCueRequest(
                Kind: EphemeralCueKind.ScreenshotCue,
                Priority: EphemeralCuePriority.ScreenshotCue,
                CoalesceKey: "screenshot-cue",
                DurationMs: 2500,
                Payload: new ScreenshotCuePayload(filePath, source, thumbnailBitmap, pendingFilePathTask, generation),
                IsPassive: true,
                IsCritical: false,
                RequeueOnPreempt: false,
                MaxQueueAgeMs: 5000));

            if (result != EphemeralCueSubmissionResult.Presented && result != EphemeralCueSubmissionResult.CoalescedActive)
            {
                try { thumbnailBitmap?.Dispose(); } catch { }
            }
        }

        private static async Task<Windows.Graphics.Imaging.SoftwareBitmap> DecodeDownscaledThumbnailFromFileAsync(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath)) return null;
            try
            {
                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var ras = fs.AsRandomAccessStream();
                var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(ras).AsTask().ConfigureAwait(false);
                return await DecodeDownscaledThumbnailFromDecoderAsync(decoder).ConfigureAwait(false);
            }
            catch
            {
                return null;
            }
        }

        private static async Task<Windows.Graphics.Imaging.SoftwareBitmap> DecodeDownscaledThumbnailFromDecoderAsync(
            Windows.Graphics.Imaging.BitmapDecoder decoder)
        {
            if (decoder == null || decoder.PixelWidth == 0 || decoder.PixelHeight == 0)
            {
                return null;
            }

            try
            {
                var (targetW, targetH) = ScreenshotCueAttribution.ComputeThumbnailDimensions(
                    decoder.PixelWidth,
                    decoder.PixelHeight);

                var transform = new Windows.Graphics.Imaging.BitmapTransform
                {
                    ScaledWidth = targetW,
                    ScaledHeight = targetH,
                    InterpolationMode = Windows.Graphics.Imaging.BitmapInterpolationMode.Fant
                };

                return await decoder.GetSoftwareBitmapAsync(
                    Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
                    Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied,
                    transform,
                    Windows.Graphics.Imaging.ExifOrientationMode.RespectExifOrientation,
                    Windows.Graphics.Imaging.ColorManagementMode.DoNotColorManage).AsTask().ConfigureAwait(false);
            }
            catch
            {
                return null;
            }
        }

        private async Task<string> ResolveActiveScreenshotFilePathAsync()
        {
            string path = _activeScreenshotFilePath;
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                return path;
            }

            Task<string> pending = _pendingScreenshotPersistTask;
            if (pending != null)
            {
                try
                {
                    Task completed = await Task.WhenAny(pending, Task.Delay(5000));
                    if (completed == pending)
                    {
                        string persisted = await pending;
                        if (!string.IsNullOrWhiteSpace(persisted) && File.Exists(persisted))
                        {
                            return persisted;
                        }
                    }
                }
                catch { }
            }

            path = _activeScreenshotFilePath;
            return !string.IsNullOrWhiteSpace(path) && File.Exists(path) ? path : null;
        }

        private void ScreenshotCueOpen_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(ScreenshotCueOpen_Click), async () =>
            {
                PlayTactileButtonClick();
                string filePath = await ResolveActiveScreenshotFilePathAsync();
                if (string.IsNullOrWhiteSpace(filePath))
                {
                    return;
                }

                ProcessLauncher.TryStartShell(filePath);
                if (_cueCoordinator?.ActiveCueKind == EphemeralCueKind.ScreenshotCue)
                {
                    _cueCoordinator.DismissActive(promoteNext: true);
                }
            });
        }

        private void ScreenshotCueReveal_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(ScreenshotCueReveal_Click), async () =>
            {
                PlayTactileButtonClick();
                string filePath = await ResolveActiveScreenshotFilePathAsync();
                if (string.IsNullOrWhiteSpace(filePath))
                {
                    return;
                }

                string args = ShelfFileActionService.BuildExplorerSelectArguments(filePath);
                if (!string.IsNullOrWhiteSpace(args))
                {
                    ProcessLauncher.TryStartShell("explorer.exe", args);
                }

                if (_cueCoordinator?.ActiveCueKind == EphemeralCueKind.ScreenshotCue)
                {
                    _cueCoordinator.DismissActive(promoteNext: true);
                }
            });
        }

        private void ScreenshotCueCopy_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(ScreenshotCueCopy_Click), async () =>
            {
                PlayTactileButtonClick();
                string filePath = await ResolveActiveScreenshotFilePathAsync();
                if (string.IsNullOrWhiteSpace(filePath))
                {
                    return;
                }

                try
                {
                    var storageFile = await StorageFile.GetFileFromPathAsync(filePath);
                    var package = new DataPackage();
                    package.SetBitmap(Windows.Storage.Streams.RandomAccessStreamReference.CreateFromFile(storageFile));
                    package.SetStorageItems(new IStorageItem[] { storageFile });

                    _isSettingClipboardInternally = true;
                    Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
                    Windows.ApplicationModel.DataTransfer.Clipboard.Flush();
                    try
                    {
                        _clipboardSequenceTracker.MarkSuppressed(GetClipboardSequenceNumber());
                    }
                    catch { }
                }
                catch { }
                finally
                {
                    _isSettingClipboardInternally = false;
                }

                _accessibilityAnnouncer?.AnnounceStatus("Screenshot copied to clipboard", actionCompleted: true);
                if (_cueCoordinator?.ActiveCueKind == EphemeralCueKind.ScreenshotCue)
                {
                    _cueCoordinator.DismissActive(promoteNext: true);
                }
            });
        }

        private void ScreenshotCueOcr_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(ScreenshotCueOcr_Click), async () =>
            {
                PlayTactileButtonClick();
                string filePath = await ResolveActiveScreenshotFilePathAsync();
                if (string.IsNullOrWhiteSpace(filePath))
                {
                    return;
                }

                var (ok, text, wordCount, error) = await LiveTextOcrService.RecognizeImageFileAsync(filePath);
                if (!ok)
                {
                    ShowNotificationBanner(
                        "LIVE TEXT",
                        "Could not read text",
                        string.IsNullOrWhiteSpace(error) ? "OCR failed." : error,
                        "\uE8C1",
                        "Clipboard",
                        isPassive: false);
                    return;
                }

                if (string.IsNullOrWhiteSpace(text))
                {
                    ShowNotificationBanner(
                        "LIVE TEXT",
                        "No text found",
                        "No readable text was detected in this screenshot.",
                        "\uE8C1",
                        "Clipboard",
                        isPassive: false);
                    return;
                }

                try
                {
                    var dp = new DataPackage();
                    dp.SetText(text);
                    Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
                    Windows.ApplicationModel.DataTransfer.Clipboard.Flush();
                }
                catch
                {
                    LiveTextOcrService.TrySetWin32ClipboardText(text);
                }

                _accessibilityAnnouncer?.AnnounceStatus($"Copied {wordCount} words from screenshot", actionCompleted: true);
                if (_cueCoordinator?.ActiveCueKind == EphemeralCueKind.ScreenshotCue)
                {
                    _cueCoordinator.DismissActive(promoteNext: true);
                }
                ShowNotificationBanner(
                    "LIVE TEXT",
                    wordCount == 1 ? "Copied 1 word" : $"Copied {wordCount} words",
                    "Extracted from screenshot",
                    "\uE8C1",
                    "Clipboard",
                    isPassive: false);
            });
        }

        private void OnBrowserDownloadsSnapshotChanged(DownloadsWatcherSnapshot snapshot)
        {
            _unifiedDownloadFeed?.ReportBrowserSnapshot(snapshot);
        }

        private void OnUnifiedDownloadStateChanged(UnifiedDownloadSnapshot snapshot)
        {
            if (snapshot == null || _hardwareMonitorsDisposed) return;

            DispatcherQueue.TryEnqueue(() =>
            {
                if (_hardwareMonitorsDisposed) return;

                _latestDownloadSnapshot = snapshot;
                UpdateCollapsedState();

                if (snapshot.Announcement != null)
                {
                    if (snapshot.Announcement.IsAlert)
                    {
                        _accessibilityAnnouncer?.AnnounceAlert(
                            snapshot.Announcement.Message,
                            snapshot.Announcement.ActivityId);
                    }
                    else
                    {
                        _accessibilityAnnouncer?.AnnounceStatus(
                            snapshot.Announcement.Message,
                            snapshot.Announcement.ActivityId,
                            actionCompleted: true);
                    }
                }
            });
        }

        private void ApplyCollapsedDownloadVisuals(bool showBadge)
        {
            if (CollapsedDownloadIndicator == null) return;

            var snap = _latestDownloadSnapshot;
            var item = snap?.PrimaryDownload;
            if (!showBadge || snap == null || item == null)
            {
                CollapsedDownloadIndicator.Visibility = Visibility.Collapsed;
                if (CollapsedDownloadProgressRing != null)
                {
                    CollapsedDownloadProgressRing.IsActive = false;
                }
                return;
            }

            CollapsedDownloadIndicator.Visibility = Visibility.Visible;

            bool isActive = snap.State == DownloadVisualState.Active;
            bool isCompleted = snap.State == DownloadVisualState.Completed;
            bool isFailed = snap.State == DownloadVisualState.Failed;

            if (CollapsedDownloadProgressRing != null)
            {
                CollapsedDownloadProgressRing.Visibility = isActive ? Visibility.Visible : Visibility.Collapsed;
                CollapsedDownloadProgressRing.IsIndeterminate = item.IsIndeterminate;
                CollapsedDownloadProgressRing.IsActive = isActive;
                if (!item.IsIndeterminate)
                {
                    CollapsedDownloadProgressRing.Value = Math.Clamp(item.Percent, 0, 100);
                }
                CollapsedDownloadProgressRing.Foreground = item.Source == DownloadSource.AppUpdate
                    ? GetCachedBrush(0xFF, 0x34, 0xD3, 0x99)
                    : GetCachedBrush(0xFF, 0x38, 0xBD, 0xF8);
            }

            if (CollapsedDownloadCompleteIcon != null)
            {
                CollapsedDownloadCompleteIcon.Visibility = (isCompleted || isFailed) ? Visibility.Visible : Visibility.Collapsed;
                CollapsedDownloadCompleteIcon.Glyph = isFailed ? "\uE783" : "\uE73E";
                CollapsedDownloadCompleteIcon.Foreground = isFailed
                    ? GetCachedBrush(0xFF, 0xF8, 0x71, 0x71)
                    : GetCachedBrush(0xFF, 0x34, 0xD3, 0x99);
            }

            if (CollapsedDownloadText != null)
            {
                CollapsedDownloadText.Text = item.CompactLabel ?? string.Empty;
                CollapsedDownloadText.Foreground = isFailed
                    ? GetCachedBrush(0xFF, 0xFC, 0xA5, 0xA5)
                    : isCompleted
                        ? GetCachedBrush(0xFF, 0xA7, 0xF3, 0xD0)
                        : GetCachedBrush(0xFF, 0xE0, 0xF2, 0xFE);
            }

            if (isFailed)
            {
                CollapsedDownloadIndicator.Background = GetCachedBrush(0x33, 0xEF, 0x44, 0x44);
                CollapsedDownloadIndicator.BorderBrush = GetCachedBrush(0, 0, 0, 0);
            }
            else if (isCompleted)
            {
                CollapsedDownloadIndicator.Background = GetCachedBrush(0x33, 0x10, 0xB9, 0x81);
                CollapsedDownloadIndicator.BorderBrush = GetCachedBrush(0, 0, 0, 0);
            }
            else
            {
                CollapsedDownloadIndicator.Background = GetCachedBrush(0x33, 0x38, 0xBD, 0xF8);
                CollapsedDownloadIndicator.BorderBrush = GetCachedBrush(0, 0, 0, 0);
            }

            SyncDownloadActionFlyoutItems(item);

            if (!string.IsNullOrWhiteSpace(item.TooltipText))
            {
                ToolTipService.SetToolTip(CollapsedDownloadIndicator, item.TooltipText);
            }
            if (!string.IsNullOrWhiteSpace(item.AccessibleName))
            {
                AutomationProperties.SetName(CollapsedDownloadIndicator, item.AccessibleName);
            }
        }

        private void CheckUpdate_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(CheckUpdate_Click), async () =>
            {
                if (_isExiting || _appUpdateService == null) return;
                try
                {
                    await _appUpdateService.CheckAndDownloadAsync(manual: true);
                }
                catch (OperationCanceledException)
                {
                }
                catch (ObjectDisposedException)
                {
                }
            });
        }

        private void InstallUpdate_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(InstallUpdate_Click), async () =>
            {
                if (_appUpdateService == null) return;
                var status = _appUpdateService.CurrentStatus;

                if (status.Stage == UpdateStage.PortableNotifyOnly || status.Stage == UpdateStage.Failed)
                {
                    ProcessLauncher.TryStartShell($"https://github.com/{AppUpdatePolicy.Owner}/{AppUpdatePolicy.Repo}/releases/latest");
                    return;
                }

                if (!RecordingInteractionPolicy.CanInstallUpdateNow(_isRecordingActive))
                {
                    if (UpdateStatusText != null)
                    {
                        UpdateStatusText.Text = "Stop recording before restarting to install the update.";
                    }
                    return;
                }

                if (_isExiting || _isLaunchingUpdate) return;
                _isLaunchingUpdate = true;
                if (InstallUpdateBtn != null) InstallUpdateBtn.IsEnabled = false;

                string launchErr = "";
                bool launched = await ShellLifecycleCoordinator.ExecuteUpdateInstallSequenceAsync(
                    flushJsonStoreAsync: () => _jsonStore.FlushAllAsync(TimeSpan.FromSeconds(3)),
                    releaseSingleInstanceLock: Program.ReleaseSingleInstanceLock,
                    tryLaunchPendingUpdate: () => _appUpdateService.TryLaunchPendingUpdateNow(out launchErr),
                    shutdownAndExitAsync: async () =>
                    {
                        _isExiting = true;
                        EndHotkeyCapture(demoteFocus: false);
                        _hotkeyManager.UnregisterAll();
                        await ShellLifecycleCoordinator.ExecuteAppExitSequenceAsync(
                            shutdownDataGuardAsync: ShutdownDataGuardBeforeExitAsync,
                            cleanupHardwareMonitors: CleanupHardwareMonitors,
                            flushAndDisposeResourcesAsync: FlushAndDisposeShutdownResourcesAsync,
                            exitApplication: () => Application.Current.Exit());
                    },
                    reacquireSingleInstanceLock: () => Program.TryAcquireSingleInstanceLock());

                if (!launched)
                {
                    _isLaunchingUpdate = false;
                    ApplyUpdateStatusToUI(_appUpdateService.CurrentStatus);
                    if (InstallUpdateBtn != null) InstallUpdateBtn.IsEnabled = true;
                    if (UpdateStatusText != null && !string.IsNullOrWhiteSpace(launchErr))
                    {
                        UpdateStatusText.Text = launchErr;
                    }
                }
            });
        }

        // ====================================================================
        // 12. VOICE TYPING (TINYASR), SIRI-LIKE ASSISTANT, ADAPTIVE TOP LINE & FOCUS UI
        // ====================================================================

        private void InitializeVoiceAndShellTimers()
        {
            if (_tinyAsrService != null || _hardwareMonitorsDisposed) return;

            _tinyAsrService = TinyAsrService.CreateDeferred();
            _tinyAsrService.NoiseCancellationEnabled = _voiceNoiseCancellationEnabled;
            _tinyAsrService.StatusChanged += snap =>
            {
                DispatcherQueue.TryEnqueue(() => UpdateVoiceUi(snap));
            };
            _ = _tinyAsrService.RefreshModelsDownloadedAsync();

            _voicePollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            _voicePollTimer.Tick += VoicePollTimer_Tick;

            _externalTextFocusMonitor = new ExternalTextFocusMonitor();
            _externalTextFocusMonitor.FocusChanged += OnExternalTextFocusChanged;

            _backgroundTrayMonitor = new BackgroundTrayTransitionMonitor();
            _backgroundTrayMonitor.SetMutedApps(_mutedBackgroundTrayApps);
            _backgroundTrayMonitor.BackgroundTrayTransitionDetected += OnBackgroundTrayTransitionDetected;

            _topLineContrastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
            _topLineContrastTimer.Tick += TopLineContrastTimer_Tick;

            _micMeterTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
            _micMeterTimer.Tick += MicMeterTimer_Tick;

            _voiceProfileStore = new VoiceProfileStore(VoiceProfileStore.GetDefaultPath());
            _ = Task.Run(() => _voiceProfileStore.Load()).ContinueWith(t =>
            {
                if (t.IsCompletedSuccessfully && t.Result != null)
                {
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        _voiceProfile = t.Result;
                        RefreshVoicePersonalizeUI();
                    });
                }
            });

            UpdateVoiceUi(_tinyAsrService.GetSnapshot());
            SyncVoiceNoiseCancelUi();
            ApplyShellStyleButtonsUI();
            ApplyFocusUiMode();
            SyncVoiceAndTopLineTimers();
            SyncBackgroundTrayMonitoring();
        }

        private void SyncBackgroundTrayMonitoring()
        {
            if (_hardwareMonitorsDisposed || _backgroundTrayMonitor == null) return;

            bool shouldMonitor = !_isHidden && _internalAlertsEnabled;
            if (shouldMonitor && !_backgroundTrayMonitor.IsRunning)
            {
                _backgroundTrayMonitor.SetMutedApps(_mutedBackgroundTrayApps);
                _backgroundTrayMonitor.Start();
            }
            else if (!shouldMonitor && _backgroundTrayMonitor.IsRunning)
            {
                _backgroundTrayMonitor.Stop();
            }
        }

        private void DisposeBackgroundTrayMonitor()
        {
            try
            {
                if (_backgroundTrayMonitor != null)
                {
                    _backgroundTrayMonitor.BackgroundTrayTransitionDetected -= OnBackgroundTrayTransitionDetected;
                    _backgroundTrayMonitor.Dispose();
                    _backgroundTrayMonitor = null;
                }
            }
            catch { }
        }

        private void OnBackgroundTrayTransitionDetected(object sender, BackgroundTrayTransitionEventArgs e)
        {
            if (e == null || _hardwareMonitorsDisposed) return;

            DispatcherQueue.TryEnqueue(() =>
            {
                if (_hardwareMonitorsDisposed || _cueCoordinator == null) return;

                string exeKey = BackgroundTrayTransitionMonitor.NormalizeExecutableKey(e.ExecutableName);
                bool isMuted = !string.IsNullOrEmpty(exeKey) && _mutedBackgroundTrayApps.Contains(exeKey);

                if (!InternalAlertPolicy.ShouldShowBackgroundTrayCue(
                    internalAlertsEnabled: _internalAlertsEnabled,
                    isExpanded: _isExpanded,
                    isRecordingActive: _isRecordingActive,
                    isVoiceListeningActive: _isVoiceListeningActive,
                    isAppMuted: isMuted))
                {
                    return;
                }

                NotificationBannerAction action = NotificationBannerAction.ForBackgroundTrayApp(
                    e.ProcessId,
                    exeKey,
                    e.DisplayName);

                var payload = new NotificationCuePayload(
                    AppName: "BACKGROUND APP",
                    Title: e.CueText,
                    Body: "Still running after closing its window",
                    Glyph: "\uE7F4",
                    TargetTab: "System",
                    Action: action,
                    SwatchColor: null);

                _cueCoordinator.Submit(new EphemeralCueRequest(
                    Kind: EphemeralCueKind.NotificationBanner,
                    Priority: EphemeralCuePriority.BackgroundTrayCue,
                    CoalesceKey: $"bgtray:{exeKey}",
                    DurationMs: 2600,
                    Payload: payload,
                    IsPassive: true,
                    IsCritical: false,
                    RequeueOnPreempt: true));
            });
        }

        private bool IsCollapsedTopLineActive()
        {
            return IslandLayoutMath.ShouldUseCollapsedTopLine(
                isTopEdgeLineStyle: _collapsedShellStyle == CollapsedShellStyle.TopEdgeLine,
                isExpanded: _isExpanded,
                isNotificationShowing: _isNotificationShowing,
                isRecordingActive: _isRecordingActive,
                isVoiceListeningActive: _isVoiceListeningActive,
                isOsdHudActive: _isOsdHudActive,
                isDeviceAlertActive: _isDeviceAlertActive,
                isBatteryAlertActive: _isBatteryAlertActive,
                isTimerRunning: _isTimerRunning,
                isHighRamWarningActive: _ramAlertEnabled && _isRamHigh,
                isDataGuardActive: _dataGuardController?.CurrentStatus.IsEnabled == true,
                isUpdateReadyToInstall: _updateReadyToInstall,
                isMediaPlaying: _isMediaPlaying,
                isClipboardChipActive: _isClipboardChipActive);
        }

        private LinearGradientBrush GetObsidianShellFillBrush()
        {
            if (_obsidianShellFillBrush != null) return _obsidianShellFillBrush;

            var brush = new LinearGradientBrush
            {
                StartPoint = new Windows.Foundation.Point(0, 0),
                EndPoint = new Windows.Foundation.Point(0, 1)
            };
            brush.GradientStops.Add(new GradientStop { Color = Windows.UI.Color.FromArgb(0xFF, 0x14, 0x16, 0x1B), Offset = 0.0 });
            brush.GradientStops.Add(new GradientStop { Color = Windows.UI.Color.FromArgb(0xFF, 0x0A, 0x0B, 0x0E), Offset = 0.45 });
            brush.GradientStops.Add(new GradientStop { Color = Windows.UI.Color.FromArgb(0xFF, 0x05, 0x06, 0x08), Offset = 1.0 });
            _obsidianShellFillBrush = brush;
            return brush;
        }

        private void ApplyShellSurfaceForCurrentMode()
        {
            if (RootLayout == null || RootBorder == null) return;

            // Keep the fixed transparent canvas root uncolored so only the GPU-clipped shell and ambient shadow render
            RootLayout.Background = GetCachedBrush(0, 0, 0, 0);

            if (IsCollapsedTopLineActive())
            {
                var lineBrush = _topLineIsWhite
                    ? GetCachedBrush(0xF2, 0xFF, 0xFF, 0xFF)
                    : GetCachedBrush(0xEB, 0x09, 0x09, 0x0B);

                RootBorder.Background = lineBrush;
                RootBorder.BorderBrush = GetCachedBrush(0, 0, 0, 0);
                RootBorder.BorderThickness = new Thickness(0);
                if (_shellDropShadow != null)
                {
                    _shellDropShadow.Opacity = 0f;
                }
                if (CollapsedTopLine != null)
                {
                    CollapsedTopLine.Background = lineBrush;
                }
            }
            else
            {
                RootBorder.Background = GetObsidianShellFillBrush();
                RootBorder.BorderBrush = GetCachedBrush(0, 0, 0, 0);
                RootBorder.BorderThickness = new Thickness(0);
                if (_shellDropShadow != null)
                {
                    _shellDropShadow.Opacity = _isHidden ? 0f : 1f;
                }
            }
        }

        private void RequestTopLineBackdropContrastSample()
        {
            if (_hardwareMonitorsDisposed || _isHidden || _hwnd == IntPtr.Zero || !IsCollapsedTopLineActive()) return;

            var monitor = GetActiveMonitorBounds();
            int centerX = _canvasX + (_canvasW / 2);
            int spread = (int)Math.Round(36 * _dpiScale);
            // Sample a few pixels below the 9px top line so we never self-sample our own pixels
            int sampleY = Math.Clamp(_canvasY + (int)Math.Round(15 * _dpiScale), monitor.Y, monitor.Y + Math.Max(1, monitor.Height) - 1);

            Span<int> xs = stackalloc int[3];
            TopLineContrastDebouncePolicy.ComputeSampleXPositions(centerX, spread, monitor.X, monitor.Width, xs);
            int minX = Math.Min(xs[0], Math.Min(xs[1], xs[2]));
            int maxX = Math.Max(xs[0], Math.Max(xs[1], xs[2]));
            int rowWidth = Math.Max(1, (maxX - minX) + 1);
            int offset0 = xs[0] - minX;
            int offset1 = xs[1] - minX;
            int offset2 = xs[2] - minX;

            if (!_topLineContrastSampleGate.TryBeginSample(out long sampleGeneration))
            {
                return;
            }

            _ = Task.Run(() =>
            {
                double avgLum = 0.0;
                bool hasSample = false;
                try
                {
                    byte[] bgraRow = ScreenshotService.CaptureBgraPixels(minX, sampleY, rowWidth, 1);
                    if (bgraRow != null)
                    {
                        hasSample = TopLineContrastHelper.TryComputeRowAverageLuminanceBgra(
                            bgraRow,
                            offset0,
                            offset1,
                            offset2,
                            out avgLum);
                    }
                }
                catch
                {
                    hasSample = false;
                }
                finally
                {
                    _topLineContrastSampleGate.CompleteSample();
                }

                if (!hasSample) return;

                var dispatcher = DispatcherQueue;
                if (dispatcher == null) return;

                dispatcher.TryEnqueue(() =>
                {
                    if (!_topLineContrastSampleGate.ShouldApplyResult(
                        sampleGeneration,
                        _hardwareMonitorsDisposed,
                        _isHidden,
                        IsCollapsedTopLineActive()))
                    {
                        return;
                    }

                    bool nextWhite = TopLineContrastHelper.ShouldUseWhiteLine(avgLum, _topLineIsWhite);
                    if (nextWhite != _topLineIsWhite)
                    {
                        _topLineIsWhite = nextWhite;
                        ApplyShellSurfaceForCurrentMode();
                    }
                });
            });
        }

        private void TopLineContrastTimer_Tick(object sender, object e)
        {
            TopLineContrastDebouncePolicy.ExecuteOneShotTick(
                () => _topLineContrastTimer?.Stop(),
                RequestTopLineBackdropContrastSample);
        }

        private void ScheduleTopLineContrastRefresh()
        {
            if (_topLineContrastTimer == null)
            {
                return;
            }

            TopLineContrastDebouncePolicy.ScheduleOneShotRefresh(
                _hardwareMonitorsDisposed,
                _isHidden,
                IsCollapsedTopLineActive(),
                () => _topLineContrastTimer.Stop(),
                () => _topLineContrastTimer.Start());
        }

        private void OnTopLineWinEvent(
            IntPtr hWinEventHook,
            uint eventType,
            IntPtr hwnd,
            int idObject,
            int idChild,
            uint dwEventThread,
            uint dwmsEventTime)
        {
            try
            {
                if (_hardwareMonitorsDisposed || _isHidden || !IsCollapsedTopLineActive()) return;
                if (eventType != EVENT_SYSTEM_FOREGROUND && eventType != EVENT_SYSTEM_MOVESIZEEND) return;
                if (hwnd == _hwnd) return;
                ScheduleTopLineContrastRefresh();
            }
            catch (Exception ex)
            {
                UiExceptionGuard.LogException("MainWindow.OnTopLineWinEvent failed", ex);
            }
        }

        private void RegisterTopLineWinEventHooks()
        {
            if (_hardwareMonitorsDisposed) return;
            try
            {
                _topLineWinEventProc ??= OnTopLineWinEvent;
                const uint flags = WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS;

                if (_topLineForegroundHook == IntPtr.Zero)
                {
                    _topLineForegroundHook = SetWinEventHook(
                        EVENT_SYSTEM_FOREGROUND,
                        EVENT_SYSTEM_FOREGROUND,
                        IntPtr.Zero,
                        _topLineWinEventProc,
                        0,
                        0,
                        flags);
                }

                if (_topLineMoveSizeHook == IntPtr.Zero)
                {
                    _topLineMoveSizeHook = SetWinEventHook(
                        EVENT_SYSTEM_MOVESIZEEND,
                        EVENT_SYSTEM_MOVESIZEEND,
                        IntPtr.Zero,
                        _topLineWinEventProc,
                        0,
                        0,
                        flags);
                }
            }
            catch
            {
                // Fall back to sampling on shell transitions without throwing if hooks cannot be registered.
            }
        }

        private void UnregisterTopLineWinEventHooks()
        {
            try
            {
                if (_topLineForegroundHook != IntPtr.Zero)
                {
                    UnhookWinEvent(_topLineForegroundHook);
                    _topLineForegroundHook = IntPtr.Zero;
                }
            }
            catch
            {
                _topLineForegroundHook = IntPtr.Zero;
            }

            try
            {
                if (_topLineMoveSizeHook != IntPtr.Zero)
                {
                    UnhookWinEvent(_topLineMoveSizeHook);
                    _topLineMoveSizeHook = IntPtr.Zero;
                }
            }
            catch
            {
                _topLineMoveSizeHook = IntPtr.Zero;
            }
        }

        private void ApplyShellStyleButtonsUI()
        {
            if (ShellStylePillBtn != null) ShellStylePillBtn.IsChecked = _collapsedShellStyle == CollapsedShellStyle.FloatingPill;
            if (ShellStyleNotchBtn != null) ShellStyleNotchBtn.IsChecked = _collapsedShellStyle == CollapsedShellStyle.TopBezelNotch;
            if (ShellStyleLineBtn != null) ShellStyleLineBtn.IsChecked = _collapsedShellStyle == CollapsedShellStyle.TopEdgeLine;
        }

        private void SetCollapsedShellStyle(CollapsedShellStyle style, bool persist = true)
        {
            _collapsedShellStyle = style;
            if (style == CollapsedShellStyle.TopEdgeLine || style == CollapsedShellStyle.TopBezelNotch)
            {
                if (_customOffsetY <= 12) _customOffsetY = 0;
            }
            else
            {
                if (_customOffsetY < 2) _customOffsetY = 8;
            }

            _topLineContrastSampleGate.Invalidate();
            ApplyShellStyleButtonsUI();
            PlaceCanvasWindow();
            UpdateCollapsedState();
            RecalculateTargetSize();
            SyncVoiceAndTopLineTimers();
            if (!_hardwareMonitorsDisposed && !_isHidden && IsCollapsedTopLineActive())
            {
                _topLineContrastTimer?.Stop();
                RequestTopLineBackdropContrastSample();
            }
            if (persist) SaveSettings();
        }

        private void ShellStyle_Click(object sender, RoutedEventArgs e)
        {
            if (sender is RadioButton btn && btn.Tag is string tag &&
                Enum.TryParse<CollapsedShellStyle>(tag, ignoreCase: true, out var style))
            {
                SetCollapsedShellStyle(style, persist: true);
            }
        }

        private void ApplyEffectiveTopNavOverflowVisibility(bool foldOverflowTabs, string activeTab)
        {
            _effectiveFoldOverflowTabs = foldOverflowTabs;
            Visibility secondaryVis = foldOverflowTabs ? Visibility.Collapsed : Visibility.Visible;
            if (CalendarTab != null) CalendarTab.Visibility = secondaryVis;
            if (TasksTab != null) TasksTab.Visibility = secondaryVis;
            if (ClipboardTab != null) ClipboardTab.Visibility = secondaryVis;
            if (ShelfTab != null) ShelfTab.Visibility = secondaryVis;
            if (PomodoroTab != null) PomodoroTab.Visibility = secondaryVis;
            if (TopNavGroupDivider != null) TopNavGroupDivider.Visibility = secondaryVis;
            if (MoreTabsButton != null) MoreTabsButton.Visibility = foldOverflowTabs ? Visibility.Visible : Visibility.Collapsed;

            UpdateMoreTabsButtonVisualState(activeTab, foldOverflowTabs);
        }

        private void ApplyFocusUiMode()
        {
            ExpandedTabLayoutSpec layout = IslandLayoutMath.ResolveExpandedTabLayout(
                _activeTab,
                _focusUiMode,
                isPositionUnlocked: !_isPositionLocked);

            ApplyEffectiveTopNavOverflowVisibility(layout.FoldOverflowTabs, _activeTab);
            UpdateNavSelectionIndicator(_activeTab, layout.FoldOverflowTabs, animate: _isExpanded);
            UpdateCollapsedState();
            RecalculateTargetSize();
        }

        private void UpdateMoreTabsButtonVisualState(string activeTab, bool? foldOverflowTabsOverride = null)
        {
            if (MoreTabCalendarItem != null) MoreTabCalendarItem.IsChecked = string.Equals(activeTab, "Calendar", StringComparison.Ordinal);
            if (MoreTabTasksItem != null) MoreTabTasksItem.IsChecked = string.Equals(activeTab, "Tasks", StringComparison.Ordinal);
            if (MoreTabClipboardItem != null) MoreTabClipboardItem.IsChecked = string.Equals(activeTab, "Clipboard", StringComparison.Ordinal);
            if (MoreTabShelfItem != null) MoreTabShelfItem.IsChecked = string.Equals(activeTab, "Shelf", StringComparison.Ordinal);
            if (MoreTabPomodoroItem != null) MoreTabPomodoroItem.IsChecked = string.Equals(activeTab, "Pomodoro", StringComparison.Ordinal);

            if (MoreTabsButton == null) return;

            bool foldOverflowTabs = foldOverflowTabsOverride ?? _effectiveFoldOverflowTabs;
            OverflowModuleMetadata meta = default;
            bool isOverflowActive = foldOverflowTabs && MoreTabsStateHelper.TryGetOverflowModuleMetadata(activeTab, out meta);
            bool showActivityDot = MoreTabsStateHelper.ShouldShowBackgroundActivityDot(foldOverflowTabs, _isTimerRunning, activeTab);

            if (isOverflowActive)
            {
                var accentColor = GetModuleAccentColor(activeTab);
                var transparentBrush = GetCachedBrush(0, 0, 0, 0);
                MoreTabsButton.Background = transparentBrush;
                MoreTabsButton.BorderBrush = transparentBrush;
                MoreTabsButton.BorderThickness = new Thickness(0);

                if (MoreTabsContentPanel != null) MoreTabsContentPanel.Margin = new Thickness(8, 0, 8, 0);
                if (MoreTabsModuleIcon != null)
                {
                    MoreTabsModuleIcon.Glyph = meta.Glyph;
                    MoreTabsModuleIcon.Foreground = GetCachedBrush(accentColor.A, accentColor.R, accentColor.G, accentColor.B);
                    MoreTabsModuleIcon.Visibility = Visibility.Visible;
                }
                if (MoreTabsActiveLabel != null)
                {
                    MoreTabsActiveLabel.Text = meta.ShortLabel;
                    MoreTabsActiveLabel.Foreground = GetCachedBrush(255, 244, 244, 246);
                    MoreTabsActiveLabel.Visibility = Visibility.Visible;
                }
                if (MoreTabsOverflowIcon != null)
                {
                    MoreTabsOverflowIcon.Glyph = MoreTabsStateHelper.ActiveOverflowChevronGlyph;
                    MoreTabsOverflowIcon.FontSize = 9;
                    MoreTabsOverflowIcon.Foreground = GetCachedBrush(255, 203, 213, 225);
                }
            }
            else
            {
                MoreTabsButton.Background = GetCachedBrush(0, 0, 0, 0);
                MoreTabsButton.BorderBrush = GetCachedBrush(0, 0, 0, 0);
                MoreTabsButton.BorderThickness = new Thickness(0);

                if (MoreTabsContentPanel != null) MoreTabsContentPanel.Margin = new Thickness(0);
                if (MoreTabsModuleIcon != null) MoreTabsModuleIcon.Visibility = Visibility.Collapsed;
                if (MoreTabsActiveLabel != null) MoreTabsActiveLabel.Visibility = Visibility.Collapsed;
                if (MoreTabsOverflowIcon != null)
                {
                    MoreTabsOverflowIcon.Glyph = MoreTabsStateHelper.DefaultMoreGlyph;
                    MoreTabsOverflowIcon.FontSize = 13;
                    MoreTabsOverflowIcon.Foreground = GetCachedBrush(255, 148, 163, 184);
                }
            }

            if (MoreTabsActivityDot != null)
            {
                MoreTabsActivityDot.Visibility = showActivityDot ? Visibility.Visible : Visibility.Collapsed;
            }

            string accessibleName = MoreTabsStateHelper.GetAccessibleName(isOverflowActive, meta.AccessibleLabel, showActivityDot);
            string toolTip = MoreTabsStateHelper.GetToolTip(isOverflowActive, meta.AccessibleLabel, showActivityDot);
            AutomationProperties.SetName(MoreTabsButton, accessibleName);
            ToolTipService.SetToolTip(MoreTabsButton, toolTip);
        }

        private void FocusUiModeToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (_isLoadingSettings || !_isUiInitialized || FocusUiModeToggle == null) return;
            _focusUiMode = FocusUiModeToggle.IsOn;
            ApplyFocusUiMode();
            SaveSettings();
        }

        private void CancelPendingMoreTabsHoverOpen()
        {
            _moreTabsHoverOpenTimer?.Stop();
        }

        private void MoreTabsButton_PointerEntered(object sender, PointerRoutedEventArgs e)
        {
            CancelPendingHoverTabSwitch();
            if (!_isExpanded || _isKeyboardNavigatingTopNav || MoreTabsButton == null || MoreTabsFlyout == null || MoreTabsFlyout.IsOpen) return;
            if ((Environment.TickCount64 - _moreTabsFlyoutClosedTick) <= 250) return;

            _moreTabsHoverOpenTimer?.Stop();
            _moreTabsHoverOpenTimer?.Start();
        }

        private void MoreTabsButton_PointerExited(object sender, PointerRoutedEventArgs e)
        {
            CancelPendingMoreTabsHoverOpen();
            if (MoreTabsFlyout != null && MoreTabsFlyout.IsOpen && _moreTabsOpenedByHover &&
                _moreTabsHoverCloseTimer != null && !_moreTabsHoverCloseTimer.IsEnabled)
            {
                _moreTabsHoverCloseTimer.Start();
            }
        }

        private void MoreTabsButton_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            CancelPendingMoreTabsHoverOpen();
        }

        private void MoreTabsHoverOpenTimer_Tick(object sender, object e)
        {
            try
            {
                _moreTabsHoverOpenTimer?.Stop();
                if (!_isExpanded || _isKeyboardNavigatingTopNav || MoreTabsButton == null || MoreTabsButton.Visibility != Visibility.Visible || MoreTabsFlyout == null || MoreTabsFlyout.IsOpen)
                {
                    return;
                }
                if ((Environment.TickCount64 - _moreTabsFlyoutClosedTick) <= 250) return;

                _moreTabsOpenedByHover = true;
                _moreTabsHoverCloseTimer?.Stop();
                MoreTabsFlyout.ShowAt(MoreTabsButton, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions
                {
                    Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight
                });
            }
            catch (Exception ex)
            {
                UiExceptionGuard.LogException("MainWindow.MoreTabsHoverOpenTimer_Tick failed", ex);
            }
        }

        private void MoreTabsFlyout_Opening(object sender, object e)
        {
            CancelPendingMoreTabsHoverOpen();
            WindowPopup_Opened(sender, e);
            if (_moreTabsOpenedByHover && _moreTabsHoverCloseTimer != null && !_moreTabsHoverCloseTimer.IsEnabled)
            {
                _moreTabsHoverCloseTimer.Start();
            }
        }

        private void MoreTabsFlyout_Closed(object sender, object e)
        {
            CancelPendingMoreTabsHoverOpen();
            _moreTabsHoverCloseTimer?.Stop();
            _moreTabsOpenedByHover = false;
            _moreTabsFlyoutClosedTick = Environment.TickCount64;
            WindowPopup_Closed(sender, e);
        }

        private void MoreTabMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (sender is MenuFlyoutItem item && item.Tag is string tab && !string.IsNullOrWhiteSpace(tab))
            {
                CancelPendingHoverTabSwitch();
                CancelPendingMoreTabsHoverOpen();
                _tabHoverCoordinator.RecordExplicitSwitch(Environment.TickCount64);
                _activeTab = tab;
                SelectTabUI(tab);
                RecalculateTargetSize();
            }
        }

        private void SyncVoiceAndTopLineTimers()
        {
            if (_hardwareMonitorsDisposed) return;

            if (_topLineContrastTimer != null)
            {
                bool runTopLine = !_isHidden && IsCollapsedTopLineActive();
                if (runTopLine)
                {
                    if (!_isTopLineContrastMonitoringActive)
                    {
                        _isTopLineContrastMonitoringActive = true;
                        RegisterTopLineWinEventHooks();
                        ScheduleTopLineContrastRefresh();
                    }
                }
                else
                {
                    _topLineContrastSampleGate.Invalidate();
                    if (_isTopLineContrastMonitoringActive || _topLineForegroundHook != IntPtr.Zero || _topLineMoveSizeHook != IntPtr.Zero)
                    {
                        _isTopLineContrastMonitoringActive = false;
                        UnregisterTopLineWinEventHooks();
                    }
                    if (_topLineContrastTimer.IsEnabled)
                    {
                        _topLineContrastTimer.Stop();
                    }
                }
            }

            if (_externalTextFocusMonitor != null)
            {
                bool runFocusWatch = IdleTimerPolicy.ShouldMonitorTextFocus(
                    _isHidden,
                    _isExpanded,
                    _isRecordingActive,
                    _isVoiceListeningActive,
                    _voiceTriggerMode);
                if (runFocusWatch && !_externalTextFocusMonitor.IsRunning)
                {
                    _externalTextFocusMonitor.Start(_hwnd);
                }
                else if (!runFocusWatch && _externalTextFocusMonitor.IsRunning)
                {
                    _externalTextFocusMonitor.Stop();
                }

                if (_isHidden || _voiceTriggerMode == VoiceTriggerMode.HotkeyOnly)
                {
                    _isExternalTextFocused = false;
                    _lastAutoTriggeredHwnd = IntPtr.Zero;
                }
            }

            if (_voicePollTimer != null)
            {
                if (_isVoiceListeningActive && !_voicePollTimer.IsEnabled) _voicePollTimer.Start();
                else if (!_isVoiceListeningActive && _voicePollTimer.IsEnabled) _voicePollTimer.Stop();
            }

            if (_micMeterTimer != null)
            {
                bool runMeter = !_isHidden && (_isVoiceListeningActive || _isMicTestRecording || (_isRecordingActive && (_recorderController?.State.MicEnabled ?? false)));
                if (runMeter && !_micMeterTimer.IsEnabled) _micMeterTimer.Start();
                else if (!runMeter && _micMeterTimer.IsEnabled) _micMeterTimer.Stop();
            }
        }

        private void MicMeterTimer_Tick(object sender, object e)
        {
            float rawLevel = 0f;
            try { rawLevel = NativeInterop.islandos_get_live_mic_level(); } catch { }
            double lvl = Math.Clamp(rawLevel, 0f, 1f);
            _micWavePhase += 0.55;

            // Compute 5 lively wave scales that stay calm at 0.16 when quiet and bounce up to 1.0 when speaking
            double b1 = Math.Clamp(0.16 + lvl * (0.55 + 0.25 * Math.Sin(_micWavePhase)), 0.14, 1.0);
            double b2 = Math.Clamp(0.20 + lvl * (0.72 + 0.22 * Math.Sin(_micWavePhase + 1.1)), 0.16, 1.0);
            double b3 = Math.Clamp(0.24 + lvl * (0.88 + 0.18 * Math.Sin(_micWavePhase + 2.2)), 0.18, 1.0);
            double b4 = Math.Clamp(0.20 + lvl * (0.72 + 0.22 * Math.Sin(_micWavePhase + 3.3)), 0.16, 1.0);
            double b5 = Math.Clamp(0.16 + lvl * (0.55 + 0.25 * Math.Sin(_micWavePhase + 4.4)), 0.14, 1.0);

            if (_isVoiceListeningActive)
            {
                if (VoicePillBar1 != null) VoicePillBar1.ScaleY = b1;
                if (VoicePillBar2 != null) VoicePillBar2.ScaleY = b2;
                if (VoicePillBar3 != null) VoicePillBar3.ScaleY = b3;
                if (VoicePillBar4 != null) VoicePillBar4.ScaleY = b4;
                if (VoicePillBar5 != null) VoicePillBar5.ScaleY = b5;

                if (VoicePanelBar1 != null) VoicePanelBar1.ScaleY = b1;
                if (VoicePanelBar2 != null) VoicePanelBar2.ScaleY = b2;
                if (VoicePanelBar3 != null) VoicePanelBar3.ScaleY = b3;
                if (VoicePanelBar4 != null) VoicePanelBar4.ScaleY = b4;
                if (VoicePanelBar5 != null) VoicePanelBar5.ScaleY = b5;
            }

            if (_isRecordingActive)
            {
                if (RecPillMicBar1 != null) RecPillMicBar1.ScaleY = b2;
                if (RecPillMicBar2 != null) RecPillMicBar2.ScaleY = b3;
                if (RecPillMicBar3 != null) RecPillMicBar3.ScaleY = b4;
            }

            if (_isMicTestRecording)
            {
                if (RecordMicBar1 != null) RecordMicBar1.ScaleY = b1;
                if (RecordMicBar2 != null) RecordMicBar2.ScaleY = b2;
                if (RecordMicBar3 != null) RecordMicBar3.ScaleY = b3;
                if (RecordMicBar4 != null) RecordMicBar4.ScaleY = b4;
                if (RecordMicBar5 != null) RecordMicBar5.ScaleY = b5;

                if (RecordMicTestStageText != null)
                {
                    double rem = Math.Max(0.0, (_micTestDeadlineUtc - DateTime.UtcNow).TotalSeconds);
                    string modeLabel = (_recorderController?.State.NoiseCancellationEnabled ?? true) ? "NC ON" : "NC OFF";
                    RecordMicTestStageText.Text = $"Recording ({modeLabel}) — {rem:0.0}s left, speak now...";
                }
            }
        }

        private bool EnsureVoiceServiceInitialized()
        {
            if (_hardwareMonitorsDisposed) return false;
            if (_tinyAsrService == null)
            {
                InitializeVoiceAndShellTimers();
            }
            return _tinyAsrService != null;
        }

        private void HandleVoiceHotkey(int hotkeyId)
        {
            RunUiAction(nameof(HandleVoiceHotkey), async () =>
            {
                if (!EnsureVoiceServiceInitialized()) return;

                if (_isRecordingActive)
                {
                    ShowNotificationBanner("VOICE PAUSED", "Recording active", "Stop screen recording to use live dictation", "\uE720", "Voice");
                    return;
                }

                if (hotkeyId == 8)
                {
                    // Ctrl+Shift+Space: Toggle Voice Typing (Dictation)
                    if (_isVoiceListeningActive && _tinyAsrService?.IsAssistantMode == false)
                    {
                        await StopVoiceListeningAndFinalizeAsync();
                    }
                    else
                    {
                        await StartVoiceListeningAsync(assistantMode: false, autoStopOnSilence: false);
                    }
                }
                else if (hotkeyId == 9)
                {
                    // Ctrl+Shift+V: Toggle Siri-like Voice Assistant
                    if (_isVoiceListeningActive && _tinyAsrService?.IsAssistantMode == true)
                    {
                        await StopVoiceListeningAndFinalizeAsync();
                    }
                    else
                    {
                        await StartVoiceListeningAsync(assistantMode: true, autoStopOnSilence: true);
                    }
                }
            });
        }

        private void TouchVoiceModelActivity()
        {
            _lastVoiceActiveTick = Environment.TickCount64;
            _tinyAsrService?.TouchActivity();
            if (!_hardwareMonitorsDisposed && _voiceIdleUnloadTimer != null)
            {
                _voiceIdleUnloadTimer.Stop();
                _voiceIdleUnloadTimer.Start();
            }
        }

        private void VoiceDownloadModel_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(VoiceDownloadModel_Click), async () =>
            {
                if (!EnsureVoiceServiceInitialized()) return;
                var result = await _tinyAsrService.EnsureModelsReadyAsync();
                if (_tinyAsrService.IsLoaded)
                {
                    TouchVoiceModelActivity();
                }
                DispatcherQueue.TryEnqueue(() =>
                {
                    UpdateVoiceUi(_tinyAsrService.GetSnapshot());
                    SetVoiceTranscript(result.Message);
                });
            });
        }

        private void SyncVoiceNoiseCancelUi()
        {
            if (VoiceNoiseCancelBtn == null) return;
            bool on = _voiceNoiseCancellationEnabled;
            VoiceNoiseCancelBtn.IsChecked = on;
            VoiceNoiseCancelBtn.Background = on ? GetCachedBrush(0x26, 0x38, 0xBD, 0xF8) : GetCachedBrush(0xFF, 0x18, 0x1A, 0x1F);
            VoiceNoiseCancelBtn.BorderBrush = GetCachedBrush(0, 0, 0, 0);
            if (VoiceNoiseCancelIcon != null) VoiceNoiseCancelIcon.Foreground = on ? GetCachedBrush(255, 56, 189, 248) : GetCachedBrush(255, 142, 149, 162);
            if (VoiceNoiseCancelText != null) VoiceNoiseCancelText.Foreground = on ? GetCachedBrush(255, 224, 242, 254) : GetCachedBrush(255, 142, 149, 162);
            AutomationHelper.UpdateVoiceNoiseCancellationButton(VoiceNoiseCancelBtn, on);
        }

        private void VoiceNoiseCancel_Click(object sender, RoutedEventArgs e)
        {
            _voiceNoiseCancellationEnabled = !_voiceNoiseCancellationEnabled;
            if (_tinyAsrService != null)
            {
                _tinyAsrService.NoiseCancellationEnabled = _voiceNoiseCancellationEnabled;
            }
            SyncVoiceNoiseCancelUi();
            SaveSettings();
        }

        private async Task RefreshMicDevicePickersAsync()
        {
            if (_hardwareMonitorsDisposed || _isExiting) return;
            List<AudioVolumeController.AudioCaptureDeviceInfo> devices;
            try
            {
                devices = await Task.Run(AudioVolumeController.GetActiveCaptureDevices);
            }
            catch
            {
                return;
            }

            if (_hardwareMonitorsDisposed || _isExiting) return;
            _cachedMicDevices = devices ?? new List<AudioVolumeController.AudioCaptureDeviceInfo>();
            PopulateMicDeviceCombo(VoiceMicDeviceCombo, _cachedMicDevices);
            PopulateMicDeviceCombo(RecordMicDeviceCombo, _cachedMicDevices);
        }

        private void PopulateMicDeviceCombo(ComboBox combo, List<AudioVolumeController.AudioCaptureDeviceInfo> devices)
        {
            if (combo == null) return;
            _isUpdatingMicDeviceCombos = true;
            try
            {
                combo.Items.Clear();
                var defaultItem = new ComboBoxItem
                {
                    Content = "System Default",
                    Tag = string.Empty
                };
                combo.Items.Add(defaultItem);

                int selectedIdx = 0;
                for (int i = 0; i < devices.Count; i++)
                {
                    var dev = devices[i];
                    string label = dev.FriendlyName;
                    if (dev.IsDefault) label += " (Default)";
                    if (dev.IsMuted) label += " (Muted)";
                    combo.Items.Add(new ComboBoxItem
                    {
                        Content = label,
                        Tag = dev.Id
                    });

                    if (!string.IsNullOrEmpty(_selectedMicDeviceId) &&
                        string.Equals(dev.Id, _selectedMicDeviceId, StringComparison.OrdinalIgnoreCase))
                    {
                        selectedIdx = i + 1;
                    }
                }
                combo.SelectedIndex = selectedIdx;
            }
            finally
            {
                _isUpdatingMicDeviceCombos = false;
            }
        }

        private void MicDeviceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isUpdatingMicDeviceCombos || _isLoadingSettings || !_isUiInitialized) return;
            if (sender is not ComboBox combo || combo.SelectedItem is not ComboBoxItem item) return;
            string nextId = item.Tag as string ?? string.Empty;
            if (string.Equals(nextId, _selectedMicDeviceId, StringComparison.OrdinalIgnoreCase)) return;

            _selectedMicDeviceId = nextId;
            NativeInterop.SetPreferredMicDevice(_selectedMicDeviceId);

            // Sync sibling ComboBox selection cleanly without re-entering.
            ComboBox sibling = ReferenceEquals(combo, VoiceMicDeviceCombo) ? RecordMicDeviceCombo : VoiceMicDeviceCombo;
            if (sibling != null)
            {
                _isUpdatingMicDeviceCombos = true;
                try
                {
                    for (int i = 0; i < sibling.Items.Count; i++)
                    {
                        if (sibling.Items[i] is ComboBoxItem sItem &&
                            string.Equals(sItem.Tag as string ?? string.Empty, _selectedMicDeviceId, StringComparison.OrdinalIgnoreCase))
                        {
                            sibling.SelectedIndex = i;
                            break;
                        }
                    }
                }
                finally
                {
                    _isUpdatingMicDeviceCombos = false;
                }
            }

            SaveSettings();
        }

        private void EnsureAutocorrectInitialized()
        {
            if (_hardwareMonitorsDisposed || _isExiting) return;
            if (_autocorrectEngine != null)
            {
                SyncAutocorrectSettingsToEngine();
                return;
            }

            try
            {
                _spellCheckProvider = new WindowsSpellCheckProvider();
                _spellCheckProvider.Initialize();

                _autocorrectEngine = new AndroidAutocorrectEngine(_spellCheckProvider);
                _autocorrectEngine.LoadPersonalIgnoredWords(_autocorrectIgnoredWords);
                _autocorrectEngine.LoadLearnedPairs(_autocorrectLearnedPairs);
                _autocorrectEngine.SuggestionsChanged += OnAutocorrectSuggestionsChanged;
                _autocorrectEngine.LearnedDictionaryChanged += OnAutocorrectLearnedDictionaryChanged;

                _autocorrectSuggestionHideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
                _autocorrectSuggestionHideTimer.Tick += (_, _) =>
                {
                    _autocorrectSuggestionHideTimer?.Stop();
                    _autocorrectEngine?.DismissSuggestions();
                    if (_autocorrectBarVisible)
                    {
                        _autocorrectBarVisible = false;
                        UpdateCollapsedState();
                    }
                };

                _autocorrectHook = new AutocorrectKeyboardHook(
                    _autocorrectEngine,
                    _hwnd,
                    dispatchPost: action =>
                    {
                        if (_hardwareMonitorsDisposed || _isExiting) return;
                        DispatcherQueue?.TryEnqueue(() => action());
                    },
                    applyReplacementOverride: rep =>
                    {
                        if (rep == null) return;
                        AutocorrectKeyboardHook.ApplyReplacement(rep);
                        if (!rep.IsUndo && !rep.IsDoubleSpacePeriod)
                        {
                            _autocorrectFixesCount++;
                        }
                    });

                SyncAutocorrectSettingsToEngine();
                SyncAutocorrectUi();
            }
            catch (Exception ex)
            {
                UiExceptionGuard.LogException("MainWindow.EnsureAutocorrectInitialized failed", ex);
            }
        }

        private void OnAutocorrectLearnedDictionaryChanged()
        {
            if (_hardwareMonitorsDisposed || _isExiting) return;
            DispatcherQueue?.TryEnqueue(() =>
            {
                if (_hardwareMonitorsDisposed || _isExiting || _autocorrectEngine == null) return;
                _autocorrectIgnoredWords = _autocorrectEngine.GetPersonalIgnoredWords().ToList();
                _autocorrectLearnedPairs = new Dictionary<string, string>(
                    _autocorrectEngine.GetLearnedPairs(),
                    StringComparer.OrdinalIgnoreCase);
                SyncAutocorrectUi();
                SaveSettings();
            });
        }

        private void AutocorrectClearLearned_Click(object sender, RoutedEventArgs e)
        {
            PlayTactileButtonClick();
            _autocorrectIgnoredWords.Clear();
            _autocorrectLearnedPairs.Clear();
            _autocorrectEngine?.ClearLearnedData();
            SyncAutocorrectUi();
            SaveSettings();
        }

        private void SyncAutocorrectSettingsToEngine()
        {
            _autocorrectEngine?.ApplySettings(new AutocorrectSettingsSnapshot(
                Enabled: _autocorrectEnabled,
                ShowSuggestions: _autocorrectShowSuggestions,
                AutoCapitalize: _autocorrectAutoCapitalize,
                DoubleSpacePeriod: _autocorrectDoubleSpacePeriod,
                SkipCodeApps: _autocorrectSkipCodeApps));

            if (_autocorrectHook != null)
            {
                if (_autocorrectEnabled && !_hardwareMonitorsDisposed && !_isExiting)
                {
                    _autocorrectHook.Start();
                }
                else
                {
                    _autocorrectHook.Stop();
                }
            }

            if (!_autocorrectEnabled || !_autocorrectShowSuggestions)
            {
                _autocorrectBarVisible = false;
                _autocorrectSuggestionHideTimer?.Stop();
            }
        }

        private void SyncAutocorrectUi()
        {
            var onBg = GetCachedBrush(0x26, 0x38, 0xBD, 0xF8);
            var offBg = GetCachedBrush(0xFF, 0x18, 0x1A, 0x1F);
            var onFg = GetCachedBrush(0xFF, 0xE0, 0xF2, 0xFE);
            var offFg = GetCachedBrush(0xFF, 0x8E, 0x95, 0xA2);
            var transparent = GetCachedBrush(0, 0, 0, 0);

            void ApplyChip(Microsoft.UI.Xaml.Controls.Primitives.ToggleButton btn, bool active)
            {
                if (btn == null) return;
                btn.IsChecked = active;
                btn.Background = active ? onBg : offBg;
                btn.Foreground = active ? onFg : offFg;
                btn.BorderBrush = transparent;
                btn.BorderThickness = new Thickness(0);
            }

            if (AutocorrectEnabledBtn != null)
            {
                ApplyChip(AutocorrectEnabledBtn, _autocorrectEnabled);
                AutocorrectEnabledBtn.Content = _autocorrectEnabled ? "On" : "Off";
            }

            ApplyChip(AutocorrectSuggestionsChipBtn, _autocorrectShowSuggestions);
            ApplyChip(AutocorrectAutoCapChipBtn, _autocorrectAutoCapitalize);
            ApplyChip(AutocorrectDoubleSpaceChipBtn, _autocorrectDoubleSpacePeriod);
            ApplyChip(AutocorrectSkipCodeChipBtn, _autocorrectSkipCodeApps);

            int learnedCount = _autocorrectEngine != null
                ? _autocorrectEngine.LearnedWordCount
                : (_autocorrectIgnoredWords.Count + _autocorrectLearnedPairs.Count);

            if (AutocorrectClearLearnedBtn != null)
            {
                AutocorrectClearLearnedBtn.Visibility = learnedCount > 0 ? Visibility.Visible : Visibility.Collapsed;
            }

            if (AutocorrectStatusText != null)
            {
                if (!_autocorrectEnabled)
                {
                    AutocorrectStatusText.Text = "Off · live typing assistant paused";
                }
                else
                {
                    string provider = _spellCheckProvider?.IsAvailable == true
                        ? _spellCheckProvider.ProviderName
                        : "Built-in Dictionary";
                    if (learnedCount > 0 && _autocorrectFixesCount > 0)
                    {
                        AutocorrectStatusText.Text = $"On · {provider} · {learnedCount} learned · {_autocorrectFixesCount} fixed";
                    }
                    else if (learnedCount > 0)
                    {
                        AutocorrectStatusText.Text = $"On · {provider} · {learnedCount} learned";
                    }
                    else if (_autocorrectFixesCount > 0)
                    {
                        AutocorrectStatusText.Text = $"On · {provider} · {_autocorrectFixesCount} fixed";
                    }
                    else
                    {
                        AutocorrectStatusText.Text = $"On · {provider}";
                    }
                }
            }
        }

        private void OnAutocorrectSuggestionsChanged(AutocorrectSuggestionSnapshot snapshot)
        {
            if (_hardwareMonitorsDisposed || _isExiting) return;
            DispatcherQueue?.TryEnqueue(() =>
            {
                if (_hardwareMonitorsDisposed || _isExiting) return;
                bool show = snapshot != null &&
                            snapshot.Visible &&
                            _autocorrectEnabled &&
                            _autocorrectShowSuggestions &&
                            snapshot.Suggestions != null &&
                            snapshot.Suggestions.Count >= 2;

                if (!show)
                {
                    _autocorrectSuggestionHideTimer?.Stop();
                    if (_autocorrectBarVisible)
                    {
                        _autocorrectBarVisible = false;
                        UpdateCollapsedState();
                    }
                    return;
                }

                if (AutocorrectChip0Text != null) AutocorrectChip0Text.Text = $"\"{snapshot.Suggestions[0]}\"";
                if (AutocorrectChip1Text != null) AutocorrectChip1Text.Text = snapshot.Suggestions[1];
                if (AutocorrectChip2Btn != null && AutocorrectChip2Text != null)
                {
                    bool hasThird = snapshot.Suggestions.Count >= 3 && !string.IsNullOrWhiteSpace(snapshot.Suggestions[2]);
                    AutocorrectChip2Text.Text = hasThird ? snapshot.Suggestions[2] : string.Empty;
                    AutocorrectChip2Btn.Visibility = hasThird ? Visibility.Visible : Visibility.Collapsed;
                }

                int selectedIdx = (snapshot.SelectedIndex >= 0 && snapshot.SelectedIndex < snapshot.Suggestions.Count)
                    ? snapshot.SelectedIndex
                    : 1;
                var activeBg = GetCachedBrush(0x36, 0x38, 0xBD, 0xF8);
                var inactiveBg = GetCachedBrush(0x1A, 0xFF, 0xFF, 0xFF);
                var activeFg = GetCachedBrush(0xFF, 0xF8, 0xFA, 0xFC);
                var inactiveFg = GetCachedBrush(0xFF, 0xCB, 0xD5, 0xE1);
                var transparent = GetCachedBrush(0, 0, 0, 0);

                void StyleChip(Button btn, TextBlock tb, bool isSelected)
                {
                    if (btn != null)
                    {
                        btn.Background = isSelected ? activeBg : inactiveBg;
                        btn.BorderBrush = transparent;
                        btn.BorderThickness = new Thickness(0);
                    }
                    if (tb != null)
                    {
                        tb.Foreground = isSelected ? activeFg : inactiveFg;
                        tb.FontWeight = isSelected
                            ? Microsoft.UI.Text.FontWeights.SemiBold
                            : Microsoft.UI.Text.FontWeights.Normal;
                    }
                }

                StyleChip(AutocorrectChip0Btn, AutocorrectChip0Text, selectedIdx == 0);
                StyleChip(AutocorrectChip1Btn, AutocorrectChip1Text, selectedIdx == 1);
                StyleChip(AutocorrectChip2Btn, AutocorrectChip2Text, selectedIdx == 2);

                _autocorrectBarVisible = true;
                _autocorrectSuggestionHideTimer?.Stop();
                _autocorrectSuggestionHideTimer?.Start();
                UpdateCollapsedState();
            });
        }

        private void AutocorrectChip_Click(object sender, RoutedEventArgs e)
        {
            if (_autocorrectEngine == null) return;
            if (sender is not Button btn || btn.Tag is not string tagStr || !int.TryParse(tagStr, out int chipIndex))
            {
                return;
            }

            _autocorrectSuggestionHideTimer?.Stop();
            var replacement = _autocorrectEngine.ApplySuggestionChip(chipIndex);
            _autocorrectBarVisible = false;
            UpdateCollapsedState();

            if (chipIndex == 0)
            {
                SaveSettings();
                return;
            }

            if (replacement != null)
            {
                AutocorrectKeyboardHook.ApplyReplacement(replacement);
                _autocorrectFixesCount++;
                SyncAutocorrectUi();
            }
        }

        private void AutocorrectEnabled_Click(object sender, RoutedEventArgs e)
        {
            _autocorrectEnabled = !_autocorrectEnabled;
            EnsureAutocorrectInitialized();
            SyncAutocorrectSettingsToEngine();
            SyncAutocorrectUi();
            UpdateCollapsedState();
            SaveSettings();
        }

        private void AutocorrectOptionChip_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Microsoft.UI.Xaml.Controls.Primitives.ToggleButton btn || btn.Tag is not string tag)
            {
                return;
            }

            switch (tag)
            {
                case "Suggestions":
                    _autocorrectShowSuggestions = !_autocorrectShowSuggestions;
                    break;
                case "AutoCap":
                    _autocorrectAutoCapitalize = !_autocorrectAutoCapitalize;
                    break;
                case "DoubleSpace":
                    _autocorrectDoubleSpacePeriod = !_autocorrectDoubleSpacePeriod;
                    break;
                case "SkipCode":
                    _autocorrectSkipCodeApps = !_autocorrectSkipCodeApps;
                    break;
                default:
                    return;
            }

            SyncAutocorrectSettingsToEngine();
            SyncAutocorrectUi();
            UpdateCollapsedState();
            SaveSettings();
        }

        private void VoiceTriggerModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isLoadingSettings || !_isUiInitialized || VoiceTriggerModeCombo == null) return;
            int idx = VoiceTriggerModeCombo.SelectedIndex;
            if (idx >= 0 && idx <= 2)
            {
                _voiceTriggerMode = (VoiceTriggerMode)idx;
                _isExternalTextFocused = false;
                _lastAutoTriggeredHwnd = IntPtr.Zero;
                SaveSettings();
                SyncVoiceAndTopLineTimers();
                UpdateCollapsedState();
            }
        }

        private void VoiceDictate_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(VoiceDictate_Click), async () =>
            {
                if (_isVoiceListeningActive && _tinyAsrService?.IsAssistantMode == false)
                {
                    await StopVoiceListeningAndFinalizeAsync();
                    return;
                }
                await StartVoiceListeningAsync(assistantMode: false, autoStopOnSilence: false);
            });
        }

        private void VoiceAskAssistant_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(VoiceAskAssistant_Click), async () =>
            {
                if (_isVoiceListeningActive && _tinyAsrService?.IsAssistantMode == true)
                {
                    await StopVoiceListeningAndFinalizeAsync();
                    return;
                }
                await StartVoiceListeningAsync(assistantMode: true, autoStopOnSilence: true);
            });
        }

        private void CollapsedVoicePrompt_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(CollapsedVoicePrompt_Click), () => StartVoiceListeningAsync(assistantMode: false, autoStopOnSilence: true));
        }

        private void VoicePillStop_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(VoicePillStop_Click), StopVoiceListeningAndFinalizeAsync);
        }

        private void OpenQuickCommandBarFromHotkey()
        {
            if (_isHidden)
            {
                _isHidden = false;
                _appWindow?.Show(false);
            }

            ExpandIsland(activationSource: IslandActivationSource.KeyboardHotkey, focusCommandBar: true);
        }

        private void UpdateTopCommandBarVisibility(string activeTab, bool resetManualWhenMedia = false)
        {
            if (TopCommandBarContainer == null) return;
            if (resetManualWhenMedia && string.Equals(activeTab, "Media", StringComparison.Ordinal))
            {
                _isTopCommandBarManualOpen = false;
            }
            bool showBar = string.Equals(activeTab, "Voice", StringComparison.Ordinal) || _isTopCommandBarManualOpen;
            Visibility targetVis = showBar ? Visibility.Visible : Visibility.Collapsed;
            if (TopCommandBarContainer.Visibility != targetVis)
            {
                TopCommandBarContainer.Visibility = targetVis;
                if (!showBar)
                {
                    HideTopCommandResultRow();
                }
            }
            if (TopCommandToggleBtn != null)
            {
                TopCommandToggleBtn.GlyphForeground = _isTopCommandBarManualOpen || string.Equals(activeTab, "Voice", StringComparison.Ordinal)
                    ? GetCachedBrush(255, 56, 189, 248)
                    : GetCachedBrush(255, 148, 163, 184);
            }
        }

        private void TopCommandToggleBtn_Click(object sender, RoutedEventArgs e)
        {
            if (string.Equals(_activeTab, "Voice", StringComparison.Ordinal))
            {
                FocusTopCommandBar(selectAll: true);
                return;
            }

            _isTopCommandBarManualOpen = !_isTopCommandBarManualOpen;
            UpdateTopCommandBarVisibility(_activeTab);
            if (_isTopCommandBarManualOpen)
            {
                FocusTopCommandBar(selectAll: true);
            }
            if (_isExpanded)
            {
                RecalculateTargetSize();
            }
        }

        private void FocusTopCommandBar(bool selectAll = true)
        {
            if (VoiceAssistantCommandBox == null) return;
            _isTopCommandBarManualOpen = true;
            UpdateTopCommandBarVisibility(_activeTab);
            PromoteInputFocusForTextInput(VoiceAssistantCommandBox);
            if (selectAll)
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    try
                    {
                        if (VoiceAssistantCommandBox != null && !string.IsNullOrEmpty(VoiceAssistantCommandBox.Text))
                        {
                            VoiceAssistantCommandBox.SelectAll();
                        }
                    }
                    catch { }
                });
            }
        }

        private void VoiceCommandToggle_Click(object sender, RoutedEventArgs e)
        {
            FocusTopCommandBar(selectAll: true);
        }

        private void VoicePersonalizeToggle_Click(object sender, RoutedEventArgs e)
        {
            if (VoicePersonalizeContainer == null) return;
            bool open = VoicePersonalizeContainer.Visibility != Visibility.Visible;
            VoicePersonalizeContainer.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            if (VoicePersonalizeToggleBtn != null)
            {
                VoicePersonalizeToggleBtn.Background = open ? GetCachedBrush(0xFF, 0x24, 0x26, 0x2C) : GetCachedBrush(0xFF, 0x18, 0x1A, 0x1F);
                VoicePersonalizeToggleBtn.BorderBrush = GetCachedBrush(0, 0, 0, 0);
            }
            if (open)
            {
                RefreshVoicePersonalizeUI();
                PromoteInputFocusForTextInput(VoiceLearnFromBox);
            }
            if (_isExpanded && _activeTab == "Voice")
            {
                RecalculateTargetSize();
            }
        }

        private void SaveVoiceProfileAsync()
        {
            var store = _voiceProfileStore;
            var snapshot = _voiceProfile;
            if (store == null || snapshot == null) return;
            _ = Task.Run(() => { try { store.Save(snapshot); } catch { } });
        }

        private void VoiceLearnAdd_Click(object sender, RoutedEventArgs e)
        {
            string from = VoiceLearnFromBox?.Text?.Trim() ?? "";
            string to = VoiceLearnToBox?.Text?.Trim() ?? "";
            if (from.Length == 0 || to.Length == 0) return;

            VoicePersonalizer.RecordRule(_voiceProfile, from, to);
            if (VoiceLearnFromBox != null) VoiceLearnFromBox.Text = "";
            if (VoiceLearnToBox != null) VoiceLearnToBox.Text = "";
            SaveVoiceProfileAsync();
            RefreshVoicePersonalizeUI();
            SetVoiceTranscript($"Saved: \"{from}\" → \"{to}\"");
            if (_isExpanded && _activeTab == "Voice") RecalculateTargetSize();
        }

        private void VoiceLearnBox_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Enter)
            {
                e.Handled = true;
                VoiceLearnAdd_Click(null, null);
            }
        }

        private void RefreshVoicePersonalizeUI()
        {
            if (VoicePersonalizeMetaText != null)
            {
                int macros = _voiceProfile?.Macros?.Count ?? 0;
                int rules = (_voiceProfile?.Aliases?.Count ?? 0) + (_voiceProfile?.Corrections?.Count ?? 0);
                VoicePersonalizeMetaText.Text = $"{macros} macros · {rules} rules";
            }

            if (VoiceLearnedItemsList == null) return;
            VoiceLearnedItemsList.Children.Clear();

            var entries = VoicePersonalizer.GetLearnedEntries(_voiceProfile);
            foreach (var entry in entries.Take(6))
            {
                var row = new Grid { ColumnSpacing = 6 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var label = new TextBlock
                {
                    Text = $"{entry.Heard}  →  {entry.Intended}",
                    Foreground = GetCachedBrush(255, 203, 213, 225),
                    FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                Grid.SetColumn(label, 0);

                var removeIcon = new FontIcon { Glyph = "\uE711", FontSize = 9, Foreground = GetCachedBrush(255, 142, 149, 162) };
                AutomationHelper.SetDecorative(removeIcon);
                var removeBtn = new Button
                {
                    Content = removeIcon,
                    Background = GetCachedBrush(0xFF, 0x1E, 0x20, 0x26),
                    BorderBrush = GetCachedBrush(0, 0, 0, 0),
                    BorderThickness = new Thickness(0),
                    CornerRadius = new CornerRadius(6),
                    Width = 22,
                    Height = 22,
                    Padding = new Thickness(0),
                    Tag = entry
                };
                removeBtn.Click += (s, _) =>
                {
                    if (s is Button b && b.Tag is VoiceLearnedEntry target)
                    {
                        VoicePersonalizer.RemoveRule(_voiceProfile, target.Heard, target.IsAlias);
                        SaveVoiceProfileAsync();
                        RefreshVoicePersonalizeUI();
                        if (_isExpanded && _activeTab == "Voice") RecalculateTargetSize();
                    }
                };
                Grid.SetColumn(removeBtn, 1);

                row.Children.Add(label);
                row.Children.Add(removeBtn);
                VoiceLearnedItemsList.Children.Add(row);
            }
        }

        private void SetVoiceTranscript(string text)
        {
            _lastVoiceTranscript = text ?? "";
            if (VoiceTranscriptText == null) return;
            VoiceTranscriptText.Text = _lastVoiceTranscript;
            VoiceTranscriptText.Visibility = string.IsNullOrWhiteSpace(_lastVoiceTranscript) ? Visibility.Collapsed : Visibility.Visible;
        }

        private bool EnsureTopCommandResultRowRealized()
        {
            if (_isTopCommandResultRowRealized && TopCommandResultRow != null)
            {
                return true;
            }

            try
            {
                if (TopCommandBarContainer?.FindName("TopCommandResultRow") is Border)
                {
                    _isTopCommandResultRowRealized = true;
                    return TopCommandResultRow != null;
                }
            }
            catch { }

            return TopCommandResultRow != null;
        }

        private void HideTopCommandResultRow()
        {
            _commandFeedbackTimer?.Stop();
            _isCommandFeedbackShowing = false;
            _lastCommandEvaluation = CommandBarEvaluation.Empty;

            if (TopCommandResultRow != null && TopCommandResultRow.Visibility != Visibility.Collapsed)
            {
                TopCommandResultRow.Visibility = Visibility.Collapsed;
                if (_isExpanded) RecalculateTargetSize();
            }
        }

        private void ApplyTopCommandEvaluation(CommandBarEvaluation eval)
        {
            _lastCommandEvaluation = eval ?? CommandBarEvaluation.Empty;

            if (!_lastCommandEvaluation.HasResult)
            {
                HideTopCommandResultRow();
                return;
            }

            if (!EnsureTopCommandResultRowRealized()) return;

            (byte r, byte g, byte b) = _lastCommandEvaluation.Kind switch
            {
                CommandBarResultKind.Calculation => ((byte)0x38, (byte)0xBD, (byte)0xF8),
                CommandBarResultKind.UnitConversion => ((byte)0x2D, (byte)0xD4, (byte)0xBF),
                CommandBarResultKind.TimezoneConversion => ((byte)0xA7, (byte)0x8B, (byte)0xFA),
                CommandBarResultKind.Command => ((byte)0x34, (byte)0xD3, (byte)0x99),
                CommandBarResultKind.Unsupported => ((byte)0xFB, (byte)0xBF, (byte)0x24),
                _ => ((byte)0x94, (byte)0xA3, (byte)0xB8)
            };

            if (TopCommandResultBadge != null)
            {
                TopCommandResultBadge.Background = GetCachedBrush(0x26, r, g, b);
            }
            if (TopCommandResultBadgeText != null)
            {
                TopCommandResultBadgeText.Text = _lastCommandEvaluation.CategoryBadge;
                TopCommandResultBadgeText.Foreground = GetCachedBrush(0xFF, r, g, b);
            }
            if (TopCommandResultText != null)
            {
                TopCommandResultText.Text = _lastCommandEvaluation.DisplayText;
            }
            if (TopCommandResultHint != null)
            {
                TopCommandResultHint.Text = _lastCommandEvaluation.ActionHint;
            }

            AutomationProperties.SetName(
                TopCommandResultRow,
                string.IsNullOrWhiteSpace(_lastCommandEvaluation.ActionHint)
                    ? _lastCommandEvaluation.DisplayText
                    : $"{_lastCommandEvaluation.DisplayText}. {_lastCommandEvaluation.ActionHint}");

            bool visibilityChanged = TopCommandResultRow.Visibility != Visibility.Visible;
            ResetContentVisualImmediate(TopCommandResultRow, 1.0f, 0.0f);
            TopCommandResultRow.Visibility = Visibility.Visible;
            if (visibilityChanged && _isExpanded)
            {
                RecalculateTargetSize();
            }
        }

        private void ShowTopCommandFeedback(string badge, string message, byte r, byte g, byte b)
        {
            if (!EnsureTopCommandResultRowRealized()) return;

            _isCommandFeedbackShowing = true;
            if (TopCommandResultBadge != null)
            {
                TopCommandResultBadge.Background = GetCachedBrush(0x26, r, g, b);
            }
            if (TopCommandResultBadgeText != null)
            {
                TopCommandResultBadgeText.Text = badge;
                TopCommandResultBadgeText.Foreground = GetCachedBrush(0xFF, r, g, b);
            }
            if (TopCommandResultText != null)
            {
                TopCommandResultText.Text = message;
            }
            if (TopCommandResultHint != null)
            {
                TopCommandResultHint.Text = "";
            }
            AutomationProperties.SetName(TopCommandResultRow, message);

            bool visibilityChanged = TopCommandResultRow.Visibility != Visibility.Visible;
            ResetContentVisualImmediate(TopCommandResultRow, 1.0f, 0.0f);
            TopCommandResultRow.Visibility = Visibility.Visible;
            if (visibilityChanged && _isExpanded)
            {
                RecalculateTargetSize();
            }

            _accessibilityAnnouncer?.AnnounceStatus(message, "islandos-command-bar");

            if (_commandFeedbackTimer == null)
            {
                _commandFeedbackTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1400) };
                _commandFeedbackTimer.Tick += (_, _) =>
                {
                    _commandFeedbackTimer.Stop();
                    if (!_isCommandFeedbackShowing) return;
                    _isCommandFeedbackShowing = false;
                    string currentText = VoiceAssistantCommandBox?.Text ?? "";
                    if (string.IsNullOrWhiteSpace(currentText))
                    {
                        if (TopCommandResultRow != null && TopCommandResultRow.Visibility == Visibility.Visible)
                        {
                            int fadeVer = _contentTransitionVersion;
                            AnimateContentFade(
                                TopCommandResultRow,
                                show: false,
                                wasVisible: true,
                                durationMs: 140,
                                delayMs: 0,
                                coldStartOffsetY: 0,
                                transitionVersion: fadeVer,
                                onCompleted: () =>
                                {
                                    if (!_isCommandFeedbackShowing && string.IsNullOrWhiteSpace(VoiceAssistantCommandBox?.Text))
                                    {
                                        HideTopCommandResultRow();
                                    }
                                });
                        }
                        else
                        {
                            HideTopCommandResultRow();
                        }
                    }
                    else
                    {
                        ApplyTopCommandEvaluation(CommandBarEvaluator.Evaluate(currentText, _voiceProfile));
                    }
                };
            }

            _commandFeedbackTimer.Stop();
            _commandFeedbackTimer.Start();
        }

        private void VoiceAssistantCommandBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            _commandFeedbackTimer?.Stop();
            _isCommandFeedbackShowing = false;
            string text = VoiceAssistantCommandBox?.Text ?? "";
            ApplyTopCommandEvaluation(CommandBarEvaluator.Evaluate(text, _voiceProfile));
        }

        private async Task ExecuteTopCommandPrimaryActionAsync()
        {
            if (VoiceAssistantCommandBox == null) return;

            string raw = VoiceAssistantCommandBox.Text ?? "";
            if (string.IsNullOrWhiteSpace(raw)) return;

            var eval = CommandBarEvaluator.Evaluate(raw, _voiceProfile);
            _lastCommandEvaluation = eval;

            if (eval.CanCopy)
            {
                try
                {
                    var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
                    dp.SetText(eval.CopyText);
                    Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
                    ShowTopCommandFeedback("COPIED", $"Copied {eval.CopyText}", 0x34, 0xD3, 0x99);
                }
                catch
                {
                    ShowTopCommandFeedback("ERROR", "Could not copy to clipboard", 0xEF, 0x44, 0x44);
                }
                return;
            }

            if (eval.Kind == CommandBarResultKind.Unsupported)
            {
                ApplyTopCommandEvaluation(eval);
                return;
            }

            VoiceAssistantCommandBox.Text = "";
            HideTopCommandResultRow();
            string reply = await ExecuteVoiceAssistantCommandAsync(raw);
            if (_isExpanded && !string.IsNullOrWhiteSpace(reply))
            {
                ShowTopCommandReplyFeedback(reply);
            }
        }

        private void ShowTopCommandReplyFeedback(string reply)
        {
            if (string.IsNullOrWhiteSpace(reply)) return;

            if (reply.StartsWith("Command failed:", StringComparison.OrdinalIgnoreCase) ||
                reply.StartsWith("Couldn't find", StringComparison.OrdinalIgnoreCase) ||
                reply.StartsWith("Could not ", StringComparison.OrdinalIgnoreCase) ||
                reply.StartsWith("Failed to ", StringComparison.OrdinalIgnoreCase) ||
                reply.StartsWith("Screenshot failed:", StringComparison.OrdinalIgnoreCase) ||
                reply.StartsWith("Blocked unsafe", StringComparison.OrdinalIgnoreCase))
            {
                ShowTopCommandFeedback("ERROR", reply, 0xEF, 0x44, 0x44);
            }
            else if (reply.StartsWith("Heard \"", StringComparison.OrdinalIgnoreCase) ||
                     reply.StartsWith("Did you mean", StringComparison.OrdinalIgnoreCase) ||
                     reply.StartsWith("No speech", StringComparison.OrdinalIgnoreCase))
            {
                ShowTopCommandFeedback("INFO", reply, 0xFB, 0xBF, 0x24);
            }
            else
            {
                ShowTopCommandFeedback("DONE", reply, 0x34, 0xD3, 0x99);
            }
        }

        private void VoiceAssistantCommandBox_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Enter && VoiceAssistantCommandBox != null)
            {
                e.Handled = true;
                RunUiAction(nameof(VoiceAssistantCommandBox_PreviewKeyDown), ExecuteTopCommandPrimaryActionAsync);
            }
        }

        private void VoiceAssistantCommandBox_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Escape)
            {
                if (VoiceAssistantCommandBox != null && !string.IsNullOrEmpty(VoiceAssistantCommandBox.Text))
                {
                    e.Handled = true;
                    VoiceAssistantCommandBox.Text = "";
                    HideTopCommandResultRow();
                }
                return;
            }

            if (e.Key == VirtualKey.Enter && !e.Handled && VoiceAssistantCommandBox != null)
            {
                e.Handled = true;
                RunUiAction(nameof(VoiceAssistantCommandBox_KeyDown), ExecuteTopCommandPrimaryActionAsync);
            }
        }

        private void TopCommandResultRow_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            e.Handled = true;
            _suppressTextInputBlurDemote = true;
            RunUiAction(nameof(TopCommandResultRow_PointerPressed), async () =>
            {
                try
                {
                    await ExecuteTopCommandPrimaryActionAsync();
                }
                finally
                {
                    _suppressTextInputBlurDemote = false;
                }
            });
        }

        private async Task StartVoiceListeningAsync(bool assistantMode, bool autoStopOnSilence)
        {
            if (!EnsureVoiceServiceInitialized()) return;

            if (_pendingVoiceStopTask != null)
            {
                await _pendingVoiceStopTask;
            }
            else if (_isVoiceListeningActive)
            {
                await StopVoiceListeningAndFinalizeAsync();
            }

            if (_hardwareMonitorsDisposed || _tinyAsrService == null) return;

            long startGeneration = ++_voiceSessionGeneration;
            _assistantTranscriptBuffer = "";

            if (VoicePillLiveText != null)
            {
                VoicePillLiveText.Text = string.Empty;
                VoicePillLiveText.Visibility = Visibility.Collapsed;
            }

            if (VoiceLiveMeterLabel != null)
            {
                VoiceLiveMeterLabel.Text = assistantMode ? "Listening for command..." : "Listening...";
            }

            if (VoicePillModeIcon != null)
            {
                VoicePillModeIcon.Glyph = SemanticCuePolicy.ResolveVoiceModeGlyph(assistantMode);
                VoicePillModeIcon.Foreground = assistantMode
                    ? GetCachedBrush(255, 129, 140, 248) // Indigo for Assistant
                    : GetCachedBrush(255, 34, 211, 238); // Cyan for Dictation
            }

            _accessibilityAnnouncer?.AnnounceStatus(
                (_tinyAsrService?.ModelsDownloadedCached == true)
                    ? (assistantMode ? "Listening for command" : "Voice dictation listening")
                    : "Downloading voice model");

            // Ensure dictation always targets the external foreground window, whether starting from
            // the expanded Voice panel or while collapsed with IslandOS holding foreground focus.
            if (!assistantMode)
            {
                if (_isExpanded)
                {
                    CollapseIsland(restorePreviousFocus: true);
                }
                else if (_focusCoordinator.IsInputFocusPromoted || _focusCoordinator.IsIslandForeground(_hwnd))
                {
                    _focusCoordinator.DemoteInputFocus(_hwnd, restorePreviousFocus: true);
                    UpdateWindowSwitcherVisibility(isExpanded: false);
                }
            }

            var (ok, message) = await _tinyAsrService.StartListeningAsync(assistantMode, autoStopOnSilence);
            if (_hardwareMonitorsDisposed || _tinyAsrService == null || startGeneration != _voiceSessionGeneration)
            {
                return;
            }

            if (!ok)
            {
                if (_tinyAsrService.IsLoaded)
                {
                    TouchVoiceModelActivity();
                }
                SetVoiceTranscript(message);
                ShowNotificationBanner("LOLA", "Could not start mic", message, "\uE720", "Voice");
                UpdateVoiceUi(_tinyAsrService.GetSnapshot());
                return;
            }

            TouchVoiceModelActivity();
            _isVoiceListeningActive = true;
            UpdateVoiceUi(_tinyAsrService.GetSnapshot());
            UpdateCollapsedState();
            RecalculateTargetSize();
            SyncVoiceAndTopLineTimers();
        }

        private Task StopVoiceListeningAndFinalizeAsync()
            => StopVoiceListeningAndFinalizeAsync(completionStatusOverride: null);

        private Task StopVoiceListeningAndFinalizeAsync(string completionStatusOverride)
        {
            if (_pendingVoiceStopTask != null)
            {
                return _pendingVoiceStopTask;
            }

            if (_tinyAsrService == null || !_isVoiceListeningActive)
            {
                return Task.CompletedTask;
            }

            var service = _tinyAsrService;
            long stopGeneration = _voiceSessionGeneration;
            bool wasAssistant = service.IsAssistantMode;
            string capturedAssistantBuffer = _assistantTranscriptBuffer;
            _assistantTranscriptBuffer = "";

            _isVoiceListeningActive = false;
            TouchVoiceModelActivity();
            _voicePollTimer?.Stop();

            Task<string> stopTask = string.IsNullOrWhiteSpace(completionStatusOverride)
                ? _tinyAsrService.StopListeningAsync()
                : _tinyAsrService.StopListeningAsync(completionStatusOverride);
            UpdateVoiceUi(service.GetSnapshot());
            UpdateCollapsedState();
            RecalculateTargetSize();
            SyncVoiceAndTopLineTimers();

            Task finalizeTask = FinalizeVoiceListeningAfterStopAsync(
                service,
                stopTask,
                stopGeneration,
                wasAssistant,
                capturedAssistantBuffer,
                hasNativeError: !string.IsNullOrWhiteSpace(completionStatusOverride));

            if (!finalizeTask.IsCompleted)
            {
                _pendingVoiceStopTask = finalizeTask;
            }

            return finalizeTask;
        }

        private async Task FinalizeVoiceListeningAfterStopAsync(
            TinyAsrService service,
            Task<string> stopTask,
            long stopGeneration,
            bool wasAssistant,
            string capturedAssistantBuffer,
            bool hasNativeError = false)
        {
            try
            {
                string tail = await stopTask;
                if (_hardwareMonitorsDisposed || _tinyAsrService != service || stopGeneration != _voiceSessionGeneration)
                {
                    return;
                }

                TouchVoiceModelActivity();
                UpdateVoiceUi(service.GetSnapshot());
                UpdateCollapsedState();
                RecalculateTargetSize();
                SyncVoiceAndTopLineTimers();

                if (wasAssistant)
                {
                    string fullCmd = $"{capturedAssistantBuffer} {tail}".Trim();
                    if (!string.IsNullOrWhiteSpace(fullCmd))
                    {
                        RunUiAction(nameof(ExecuteVoiceAssistantCommandAsync), async () =>
                        {
                            string reply = await ExecuteVoiceAssistantCommandAsync(fullCmd);
                            if (_isExpanded && !string.IsNullOrWhiteSpace(reply) &&
                                !string.Equals(_activeTab, "Voice", StringComparison.OrdinalIgnoreCase))
                            {
                                ShowTopCommandReplyFeedback(reply);
                            }
                        });
                    }
                    else if (!hasNativeError)
                    {
                        const string noSpeechMsg = "No speech detected. Check your microphone and try again.";
                        SetVoiceTranscript(noSpeechMsg);
                        if (_isExpanded && !string.Equals(_activeTab, "Voice", StringComparison.OrdinalIgnoreCase))
                        {
                            ShowTopCommandFeedback("INFO", noSpeechMsg, 0xFB, 0xBF, 0x24);
                        }
                        else if (!_isExpanded)
                        {
                            ShowNotificationBanner("LOLA", "No speech detected", "Check your microphone and try again", "\uE720", "Voice");
                        }
                    }
                }
                else if (!string.IsNullOrWhiteSpace(tail))
                {
                    if (VoiceIntentParser.HasWakePrefix(tail))
                    {
                        RunUiAction(nameof(ExecuteVoiceAssistantCommandAsync), () => ExecuteVoiceAssistantCommandAsync(tail));
                    }
                    else
                    {
                        string correctedTail = VoicePersonalizer.ApplyCorrections(tail, _voiceProfile);
                        TinyAsrService.TypeTextIntoFocusedWindow(correctedTail);
                        SetVoiceTranscript($"Typed: \"{correctedTail}\"");
                    }
                }
            }
            finally
            {
                _pendingVoiceStopTask = null;
            }
        }

        private void VoicePollTimer_Tick(object sender, object e)
        {
            if (_tinyAsrService == null || !_isVoiceListeningActive)
            {
                _voicePollTimer?.Stop();
                return;
            }

            var (committed, partial, isActive, eouTriggered) = _tinyAsrService.PollListening();

            if (!string.IsNullOrWhiteSpace(committed))
            {
                if (_tinyAsrService.IsAssistantMode)
                {
                    _assistantTranscriptBuffer = string.IsNullOrWhiteSpace(_assistantTranscriptBuffer)
                        ? committed
                        : $"{_assistantTranscriptBuffer} {committed}";
                }
                else if (VoiceIntentParser.HasWakePrefix(committed))
                {
                    RunUiAction(nameof(ExecuteVoiceAssistantCommandAsync), () => ExecuteVoiceAssistantCommandAsync(committed));
                }
                else
                {
                    string correctedCommitted = VoicePersonalizer.ApplyCorrections(committed, _voiceProfile);
                    TinyAsrService.TypeTextIntoFocusedWindow(correctedCommitted + " ");
                    SetVoiceTranscript($"Typed: \"{correctedCommitted}\"");
                }
            }

            string transcript = SemanticCuePolicy.ResolveVoicePillTranscript(partial, committed);
            bool hasTranscript = !string.IsNullOrWhiteSpace(transcript);

            if (VoicePillLiveText != null)
            {
                Visibility nextVisibility = hasTranscript ? Visibility.Visible : Visibility.Collapsed;
                bool visibilityChanged = VoicePillLiveText.Visibility != nextVisibility;
                VoicePillLiveText.Text = transcript;
                VoicePillLiveText.Visibility = nextVisibility;
                if (visibilityChanged && !_isExpanded)
                {
                    RecalculateTargetSize();
                }
            }

            if (VoiceLiveMeterLabel != null)
            {
                VoiceLiveMeterLabel.Text = hasTranscript
                    ? transcript
                    : (_tinyAsrService.IsAssistantMode ? "Listening for command..." : "Listening...");
            }

            if (eouTriggered || !isActive)
            {
                string nativeErr = !isActive && !eouTriggered ? NativeInterop.GetAsrLastError() : "";
                string statusOverride = !string.IsNullOrWhiteSpace(nativeErr) ? $"Mic error: {nativeErr}" : null;
                _voicePollTimer?.Stop();
                RunUiAction(nameof(VoicePollTimer_Tick), async () =>
                {
                    await StopVoiceListeningAndFinalizeAsync(statusOverride);
                    if (_hardwareMonitorsDisposed) return;
                    if (!string.IsNullOrWhiteSpace(nativeErr))
                    {
                        SetVoiceTranscript($"Mic error: {nativeErr}");
                        if (VoiceStatusText != null) VoiceStatusText.Text = $"Mic error: {nativeErr}";
                        ShowNotificationBanner("MIC ERROR", "Voice listening stopped", nativeErr, "\uE720", "Voice");
                    }
                });
            }
        }

        private void OnExternalTextFocusChanged(bool isFocused, IntPtr focusedHwnd)
        {
            if (_hardwareMonitorsDisposed) return;

            DispatcherQueue.TryEnqueue(() =>
            {
                RunUiAction(nameof(OnExternalTextFocusChanged), async () =>
                {
                    if (!IdleTimerPolicy.ShouldMonitorTextFocus(
                            _isHidden,
                            _isExpanded,
                            _isRecordingActive,
                            _isVoiceListeningActive,
                            _voiceTriggerMode))
                    {
                        _externalTextFocusMonitor?.Stop();
                        return;
                    }

                    if (isFocused != _isExternalTextFocused)
                    {
                        _isExternalTextFocused = isFocused;
                        if (!isFocused)
                        {
                            _lastAutoTriggeredHwnd = IntPtr.Zero;
                        }
                        UpdateCollapsedState();
                    }

                    if (isFocused &&
                        _voiceTriggerMode == VoiceTriggerMode.AutoListenOnFocus &&
                        focusedHwnd != IntPtr.Zero &&
                        focusedHwnd != _lastAutoTriggeredHwnd &&
                        _tinyAsrService?.ModelsDownloadedCached == true)
                    {
                        _lastAutoTriggeredHwnd = focusedHwnd;
                        await StartVoiceListeningAsync(assistantMode: false, autoStopOnSilence: true);
                    }
                });
            });
        }

        private void UpdateVoiceUi(TinyAsrStatusSnapshot snap)
        {
            if (snap == null) return;

            _unifiedDownloadFeed?.ReportTinyAsrStatus(snap);

            if (VoiceStatusText != null)
            {
                VoiceStatusText.Text = snap.StatusMessage;
            }

            if (VoiceDownloadModelBtn != null)
            {
                if (snap.ModelsLoaded)
                {
                    VoiceDownloadModelBtn.Visibility = Visibility.Collapsed;
                }
                else if (snap.IsDownloading)
                {
                    VoiceDownloadModelBtn.Visibility = Visibility.Visible;
                    VoiceDownloadModelBtn.IsEnabled = false;
                    VoiceDownloadModelBtn.Content = $"{snap.DownloadPercent}%";
                }
                else if (snap.ModelsDownloaded)
                {
                    VoiceDownloadModelBtn.Visibility = Visibility.Visible;
                    VoiceDownloadModelBtn.IsEnabled = true;
                    VoiceDownloadModelBtn.Content = "Load";
                }
                else
                {
                    VoiceDownloadModelBtn.Visibility = Visibility.Visible;
                    VoiceDownloadModelBtn.IsEnabled = true;
                    VoiceDownloadModelBtn.Content = "Download";
                }
            }

            if (VoiceDictateBtn != null)
            {
                bool dictating = snap.IsListening && !snap.IsAssistantMode;
                VoiceDictateBtn.Content = dictating ? "Stop" : "Dictate";
            }

            if (VoiceAskAssistantBtn != null)
            {
                bool assisting = snap.IsListening && snap.IsAssistantMode;
                VoiceAskAssistantBtn.Content = assisting ? "Stop" : "Ask Lola";
            }

            if (VoiceLiveMeterBar != null)
            {
                VoiceLiveMeterBar.Visibility = snap.IsListening ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        private async Task<string> ExecuteVoiceAssistantCommandAsync(string text)
        {
            return await ExecuteVoiceAssistantCommandInternalAsync(text, depth: 0);
        }

        private async Task<string> ExecuteVoiceAssistantCommandInternalAsync(string text, int depth)
        {
            string rawTrimmed = (text ?? "").Trim();
            if (rawTrimmed.Length == 0 || depth > 2) return "";

            // Step 1: Post-transcription personal corrections
            string trimmed = depth == 0 ? VoicePersonalizer.ApplyCorrections(rawTrimmed, _voiceProfile) : rawTrimmed;

            // Step 2: Multi-step user/built-in macros (e.g. "study mode", "recording mode")
            if (depth == 0 && VoicePersonalizer.TryResolveMacro(trimmed, _voiceProfile, out var macro) && macro.Commands?.Count > 0)
            {
                var stepReplies = new List<string>();
                foreach (string stepCmd in macro.Commands)
                {
                    stepReplies.Add(await ExecuteVoiceAssistantCommandInternalAsync(stepCmd, depth + 1));
                }
                string macroReply = $"{macro.Name}: {string.Join(" · ", stepReplies)}";
                SetVoiceTranscript(macroReply);
                if (!_isExpanded) ShowNotificationBanner("LOLA", macro.Name, string.Join(" · ", stepReplies), "\uE720", "Voice");
                return macroReply;
            }

            // Step 3: Custom voice aliases (e.g. "my browser" -> "open chrome")
            if (depth == 0 && VoicePersonalizer.TryResolveAlias(trimmed, _voiceProfile, out string aliasTarget))
            {
                return await ExecuteVoiceAssistantCommandInternalAsync(aliasTarget, depth + 1);
            }

            // Step 4: Exact parser + safe fuzzy/phonetic fallback with confidence guardrails
            var intent = VoiceIntentParser.Parse(trimmed);
            string fuzzyNote = "";
            if (!intent.IsMatched && depth == 0)
            {
                var fuzzy = VoicePersonalizer.MatchFuzzyCommand(trimmed);
                if (fuzzy != null)
                {
                    if (!fuzzy.NeedsConfirmation)
                    {
                        intent = fuzzy.Intent;
                        fuzzyNote = $" (matched \"{fuzzy.CanonicalCommand}\")";
                    }
                    else
                    {
                        string suggestReply = $"Did you mean \"{fuzzy.CanonicalCommand}\"? Click the person icon to save it as an alias.";
                        SetVoiceTranscript(suggestReply);
                        if (!_isExpanded) ShowNotificationBanner("LOLA", "Did you mean?", fuzzy.CanonicalCommand, "\uE720", "Voice");
                        return suggestReply;
                    }
                }
            }

            string reply;

            if (!intent.IsMatched)
            {
                if (depth == 0)
                {
                    var eval = CommandBarEvaluator.Evaluate(trimmed);
                    if (eval.CanCopy)
                    {
                        try
                        {
                            var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
                            dp.SetText(eval.CopyText);
                            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
                        }
                        catch { }

                        reply = $"{eval.DisplayText} (copied)";
                        SetVoiceTranscript(reply);
                        if (!_isExpanded) ShowNotificationBanner("LOLA", rawTrimmed, eval.DisplayText, "\uE720", "Voice");
                        return reply;
                    }
                    if (eval.Kind == CommandBarResultKind.Unsupported)
                    {
                        reply = eval.DisplayText;
                        SetVoiceTranscript(reply);
                        if (!_isExpanded) ShowNotificationBanner("LOLA", rawTrimmed, eval.DisplayText, "\uE720", "Voice");
                        return reply;
                    }
                }

                reply = $"Heard \"{rawTrimmed}\" — try: record this, allow this, study mode, take a screenshot, or \"help\".";
                SetVoiceTranscript(reply);
                if (!_isExpanded) ShowNotificationBanner("LOLA", "Command not matched", rawTrimmed, "\uE720", "Voice");
                return reply;
            }

            try
            {
                switch (intent.Kind)
                {
                    case VoiceIntentKind.Help:
                        reply = "Lola can: pin/unpin this window, keep awake (30m/1h/2h/off), record this, allow/block this, study mode, take a screenshot, screen record, manage Guard/tasks/Focus, clear clipboard/shelf, open any tab, or open apps & sites.";
                        break;

                    case VoiceIntentKind.KeepAwakeControl:
                    {
                        bool turnOn = intent.BoolValue ?? !string.Equals(intent.Target, "off", StringComparison.OrdinalIgnoreCase);
                        DesktopUtilityOperationResult awakeResult;
                        if (turnOn)
                        {
                            TimeSpan? duration = intent.NumericValue.HasValue && intent.NumericValue.Value > 0
                                ? TimeSpan.FromMinutes(intent.NumericValue.Value)
                                : null;
                            awakeResult = _desktopUtilityController.EnableKeepAwake(duration);
                        }
                        else
                        {
                            awakeResult = _desktopUtilityController.DisableKeepAwake();
                        }
                        _lastDesktopUtilityStatusMessage = awakeResult.Message;
                        SyncDesktopUtilityUi();
                        UpdateCollapsedState();
                        reply = awakeResult.Message;
                        break;
                    }

                    case VoiceIntentKind.ActiveWindowAction:
                    {
                        if (intent.Target == "unpin_all")
                        {
                            int unpinned = _desktopUtilityController.UnpinAll(_hwnd);
                            reply = unpinned == 0
                                ? "No pinned windows to unpin."
                                : (unpinned == 1 ? "Unpinned 1 window." : $"Unpinned {unpinned} windows.");
                            _lastDesktopUtilityStatusMessage = reply;
                            SyncDesktopUtilityUi();
                            break;
                        }

                        var appInfo = TinyAsrService.GetActiveExternalAppInfo(_hwnd, _focusCoordinator.PreviousForegroundHwnd);
                        if (intent.Target == "pin" || intent.Target == "unpin")
                        {
                            IntPtr targetHwnd = appInfo.Hwnd != IntPtr.Zero
                                ? appInfo.Hwnd
                                : _focusCoordinator.PreviousForegroundHwnd;
                            bool pin = intent.Target == "pin";
                            var pinResult = _desktopUtilityController.SetWindowPinned(targetHwnd, pin, _hwnd);
                            _lastDesktopUtilityStatusMessage = pinResult.Message;
                            SyncDesktopUtilityUi();
                            reply = pinResult.Message;
                        }
                        else if (intent.Target == "record")
                        {
                            if (appInfo.Hwnd == IntPtr.Zero)
                            {
                                reply = "No active window found to record.";
                            }
                            else
                            {
                                _selectedCaptureHwnd = appInfo.Hwnd;
                                SetRecorderCaptureMode(RecorderCaptureMode.Window);
                                await StartScreenRecordingAsync();
                                string winLabel = string.IsNullOrWhiteSpace(appInfo.WindowTitle) ? "active window" : appInfo.WindowTitle;
                                reply = $"Recording {winLabel}.";
                            }
                        }
                        else if (intent.Target == "allow" || intent.Target == "block")
                        {
                            if (string.IsNullOrWhiteSpace(appInfo.ExePath))
                            {
                                reply = "Could not detect the active app.";
                            }
                            else
                            {
                                bool allow = intent.Target == "allow";
                                if (_dataGuardController == null)
                                {
                                    reply = "Data Guard unavailable.";
                                    break;
                                }
                                if (_dataGuardAllApps.Count == 0) await RefreshDataGuardAppsAsync();
                                string key = DataGuardAppResolver.NormalizePathKey(appInfo.ExePath);
                                string friendly = DataGuardAppResolver.GetFriendlyAppName(appInfo.ExePath);
                                var match = _dataGuardAllApps.FirstOrDefault(a =>
                                    string.Equals(DataGuardAppResolver.NormalizePathKey(a.ExecutablePath), key, StringComparison.Ordinal));
                                var prevSaved = CloneSavedApps(_dataGuardSettings.AllowedApps);
                                var prevAllowed = SnapshotAllowedStates(_dataGuardAllApps);
                                if (match != null)
                                {
                                    match.IsAllowed = allow;
                                }
                                _dataGuardSettings.AllowedApps ??= new List<DataGuardSavedApp>();
                                var saved = _dataGuardSettings.AllowedApps.FirstOrDefault(s =>
                                    string.Equals(DataGuardAppResolver.NormalizePathKey(s.ExecutablePath), key, StringComparison.Ordinal));
                                if (saved != null)
                                {
                                    saved.IsAllowed = allow;
                                    saved.DisplayName = friendly;
                                }
                                else if (allow)
                                {
                                    _dataGuardSettings.AllowedApps.Add(new DataGuardSavedApp
                                    {
                                        DisplayName = friendly,
                                        ExecutablePath = appInfo.ExePath,
                                        IsAllowed = true,
                                        IsUserAdded = true
                                    });
                                }
                                SaveDataGuardSettings();
                                SyncWifiSessionAppsDataGuardState();
                                UpdateDataGuardStatusUI(_dataGuardController.CurrentStatus);
                                if (_dataGuardController.CurrentStatus.IsEnabled)
                                {
                                    bool synced = await _dataGuardController.SyncAllowedAppsAsync(SnapshotDataGuardApps(), _dataGuardSettings.AutoAllowEssentials);
                                    if (!synced)
                                    {
                                        RestoreDataGuardState(prevSaved, prevAllowed);
                                        reply = $"Failed to update {friendly} in Guard.";
                                        break;
                                    }
                                    UpdateDataGuardStatusUI(_dataGuardController.CurrentStatus);
                                }
                                reply = allow ? $"Allowed {friendly} in Guard." : $"Blocked {friendly} in Guard.";
                            }
                        }
                        else
                        {
                            reply = "Done.";
                        }
                        break;
                    }

                    case VoiceIntentKind.TakeScreenshot:
                    {
                        var monitor = GetActiveMonitorBounds();
                        var shot = await ScreenshotService.CaptureScreenToPngAsync(
                            monitor.X, monitor.Y, monitor.Width, monitor.Height, _hwnd, _isRecordingActive, DispatcherQueue);
                        if (!shot.Ok)
                        {
                            reply = $"Screenshot failed: {shot.Error}";
                        }
                        else
                        {
                            try
                            {
                                var sf = await Windows.Storage.StorageFile.GetFileFromPathAsync(shot.FilePath);
                                var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
                                dp.SetBitmap(Windows.Storage.Streams.RandomAccessStreamReference.CreateFromFile(sf));
                                dp.SetStorageItems(new IStorageItem[] { sf });
                                _isSettingClipboardInternally = true;
                                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
                                Windows.ApplicationModel.DataTransfer.Clipboard.Flush();
                                try
                                {
                                    _clipboardSequenceTracker.MarkSuppressed(GetClipboardSequenceNumber());
                                }
                                catch { }
                            }
                            catch { }
                            finally
                            {
                                _isSettingClipboardInternally = false;
                            }
                            string fileName = Path.GetFileName(shot.FilePath);
                            reply = $"Saved {fileName} & copied to clipboard.";
                            _ = ShowScreenshotCueFromFileAsync(shot.FilePath, ScreenshotCueSource.VoiceCapture);
                        }
                        break;
                    }

                    case VoiceIntentKind.PickColor:
                    {
                        _ = LaunchColorPickerAsync();
                        reply = "Opened color picker.";
                        break;
                    }

                    case VoiceIntentKind.LiveTextCopy:
                    {
                        _ = LaunchLiveTextAsync();
                        reply = "Opened Live Text OCR.";
                        break;
                    }

                    case VoiceIntentKind.OpenScreenshotsFolder:
                    {
                        string dir = ScreenshotPathHelper.GetDefaultScreenshotsDirectory();
                        Directory.CreateDirectory(dir);
                        ProcessLauncher.StartAndDispose(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"\"{dir}\"", UseShellExecute = true });
                        reply = "Opened screenshots folder.";
                        break;
                    }

                    case VoiceIntentKind.IslandWindowControl:
                        switch (intent.Target)
                        {
                            case "expand":
                                ExpandIsland(ResolveCollapsedTargetTab(), IslandActivationSource.KeyboardHotkey);
                                reply = "Expanded Island.";
                                break;
                            case "collapse":
                                CollapseIsland(restorePreviousFocus: true);
                                reply = "Collapsed Island.";
                                break;
                            case "lock_position":
                                _isPositionLocked = true;
                                if (LockPositionToggle != null) LockPositionToggle.IsOn = true;
                                UpdatePositionLockUI();
                                SaveSettings();
                                reply = "Island position locked.";
                                break;
                            case "unlock_position":
                                _isPositionLocked = false;
                                if (LockPositionToggle != null) LockPositionToggle.IsOn = false;
                                UpdatePositionLockUI();
                                SaveSettings();
                                reply = "Island position unlocked.";
                                break;
                            case "reset_position":
                                ResetPosition_Click(null, null);
                                reply = "Reset Island position.";
                                break;
                            default:
                                reply = "Done.";
                                break;
                        }
                        break;

                    case VoiceIntentKind.IslandSettingToggle:
                    {
                        bool on = intent.BoolValue ?? true;
                        switch (intent.Target)
                        {
                            case "voice_nc":
                                _voiceNoiseCancellationEnabled = on;
                                if (_tinyAsrService != null) _tinyAsrService.NoiseCancellationEnabled = on;
                                SyncVoiceNoiseCancelUi();
                                SaveSettings();
                                reply = on ? "Voice noise cancellation ON." : "Voice noise cancellation OFF.";
                                break;
                            case "hover_tabs":
                                _switchTabsOnHover = on;
                                if (SwitchTabsOnHoverToggle != null) SwitchTabsOnHoverToggle.IsOn = on;
                                SaveSettings();
                                reply = on ? "Hover to switch tabs ON." : "Hover to switch tabs OFF.";
                                break;
                            case "click_expand":
                                _expandOnClick = on;
                                if (ExpandOnClickToggle != null) ExpandOnClickToggle.IsOn = on;
                                SaveSettings();
                                reply = on ? "Click to expand ON." : "Click to expand OFF.";
                                break;
                            case "notifications":
                                _autoNotificationExpand = on;
                                if (AutoNotificationToggle != null) AutoNotificationToggle.IsOn = on;
                                SaveSettings();
                                reply = on ? "Notification popups ON." : "Notification popups OFF.";
                                break;
                            case "system_huds":
                                _showSystemHuds = on;
                                if (SystemHudsToggle != null) SystemHudsToggle.IsOn = on;
                                SaveSettings();
                                SyncActiveTimers();
                                reply = on ? "System HUDs ON." : "System HUDs OFF.";
                                break;
                            case "idle_metrics":
                                _showIdleMetrics = on;
                                if (IdleMetricsToggle != null) IdleMetricsToggle.IsOn = on;
                                SaveSettings();
                                reply = on ? "Idle metrics ON." : "Idle metrics OFF.";
                                break;
                            case "auto_updates":
                                _autoUpdateEnabled = on;
                                if (AutoUpdateToggle != null) AutoUpdateToggle.IsOn = on;
                                if (_appUpdateService != null) _appUpdateService.AutoUpdateEnabled = on;
                                SaveSettings();
                                reply = on ? "Auto updates ON." : "Auto updates OFF.";
                                break;
                            case "alt_tab":
                                _alwaysShowInAltTab = on;
                                if (AlwaysShowInAltTabToggle != null) AlwaysShowInAltTabToggle.IsOn = on;
                                UpdateWindowSwitcherVisibility(_isExpanded);
                                SaveSettings();
                                reply = on ? "Show in Alt+Tab ON." : "Show in Alt+Tab OFF.";
                                break;
                            default:
                                reply = "Setting updated.";
                                break;
                        }
                        break;
                    }

                    case VoiceIntentKind.OptimizeMemory:
                        MemoryOptimizer.TrimWorkingSet(triggerOptimizedGc: true, minIntervalMs: 0, allowWorkingSetEviction: true);
                        reply = "Memory optimized.";
                        break;

                    case VoiceIntentKind.OpenApp:
                    {
                        var (ok, msg) = TinyAsrService.TryLaunchAppByName(intent.Target);
                        reply = msg;
                        _ = ok;
                        break;
                    }

                    case VoiceIntentKind.OpenUrl:
                        if (VoiceIntentParser.TryNormalizeSafeHttpUrl(intent.Target, out string safeUrl))
                        {
                            ProcessLauncher.StartAndDispose(new ProcessStartInfo { FileName = safeUrl, UseShellExecute = true });
                            reply = $"Opened {safeUrl}";
                        }
                        else
                        {
                            reply = "Blocked unsafe URL.";
                        }
                        break;

                    case VoiceIntentKind.WebSearch:
                    {
                        string searchUrl = "https://www.google.com/search?q=" + Uri.EscapeDataString(intent.Target);
                        ProcessLauncher.StartAndDispose(new ProcessStartInfo { FileName = searchUrl, UseShellExecute = true });
                        reply = $"Searching Google for \"{intent.Target}\".";
                        break;
                    }

                    case VoiceIntentKind.OpenWindowsSetting:
                        if (!string.IsNullOrWhiteSpace(intent.Target) &&
                            intent.Target.StartsWith("ms-settings:", StringComparison.OrdinalIgnoreCase))
                        {
                            ProcessLauncher.StartAndDispose(new ProcessStartInfo { FileName = intent.Target, UseShellExecute = true });
                            reply = $"Opened Windows Settings ({intent.Target}).";
                        }
                        else
                        {
                            reply = "Invalid settings URI.";
                        }
                        break;

                    case VoiceIntentKind.SetVolume:
                    {
                        int pct = Math.Clamp(intent.NumericValue ?? 50, 0, 100);
                        AudioVolumeController.TrySetVolume(pct);
                        _lastVolumePercent = pct;
                        SyncVolumeSliderUI(pct, _lastVolumeMuted);
                        ShowOsdHud("Volume", pct, _lastVolumeMuted);
                        reply = $"Volume set to {pct}%.";
                        break;
                    }

                    case VoiceIntentKind.AdjustVolume:
                    {
                        int cur = _lastVolumePercent >= 0 ? _lastVolumePercent : 50;
                        if (AudioVolumeController.TryGetVolume(out int actual, out _)) cur = actual;
                        int next = Math.Clamp(cur + (intent.NumericValue ?? 10), 0, 100);
                        AudioVolumeController.TrySetVolume(next);
                        _lastVolumePercent = next;
                        SyncVolumeSliderUI(next, _lastVolumeMuted);
                        ShowOsdHud("Volume", next, _lastVolumeMuted);
                        reply = $"Volume set to {next}%.";
                        break;
                    }

                    case VoiceIntentKind.SetMute:
                    {
                        bool mute = intent.BoolValue ?? true;
                        AudioVolumeController.TrySetMute(mute);
                        _lastVolumeMuted = mute;
                        SyncVolumeSliderUI(_lastVolumePercent < 0 ? 50 : _lastVolumePercent, mute);
                        ShowOsdHud("Volume", _lastVolumePercent < 0 ? 50 : _lastVolumePercent, mute);
                        reply = mute ? "Muted volume." : "Unmuted volume.";
                        break;
                    }

                    case VoiceIntentKind.SetMicMute:
                    {
                        bool mute = intent.BoolValue ?? true;
                        AudioVolumeController.TrySetMicMute(mute);
                        _micMuteInitialized = true;
                        _lastMicMuted = mute;
                        UpdateMicMuteVisuals(mute);
                        UpdateCollapsedState();
                        reply = mute ? "Microphone muted." : "Microphone unmuted.";
                        break;
                    }

                    case VoiceIntentKind.SetBrightness:
                    {
                        int pct = Math.Clamp(intent.NumericValue ?? 60, 5, 100);
                        QueueBrightnessWrite(pct);
                        ShowOsdHud("Brightness", pct, false);
                        reply = $"Brightness set to {pct}%.";
                        break;
                    }

                    case VoiceIntentKind.AdjustBrightness:
                    {
                        int cur = _lastBrightnessPercent >= 0 ? _lastBrightnessPercent : 60;
                        int next = Math.Clamp(cur + (intent.NumericValue ?? 15), 5, 100);
                        QueueBrightnessWrite(next);
                        ShowOsdHud("Brightness", next, false);
                        reply = $"Brightness set to {next}%.";
                        break;
                    }

                    case VoiceIntentKind.MediaCommand:
                        if (intent.Target == "next") MediaNext_Click(null, null);
                        else if (intent.Target == "prev") MediaPrev_Click(null, null);
                        else MediaPlayPause_Click(null, null);
                        reply = $"Media: {intent.Target}.";
                        break;

                    case VoiceIntentKind.RecorderCommand:
                        reply = await ExecuteRecorderCommandAsync(intent.Target);
                        break;

                    case VoiceIntentKind.DataGuardToggle:
                    {
                        bool enable = intent.BoolValue ?? true;
                        if (_dataGuardController != null)
                        {
                            if (enable)
                            {
                                if (_dataGuardAllApps.Count == 0) await RefreshDataGuardAppsAsync();
                                bool ok = await _dataGuardController.EnableAsync(SnapshotDataGuardApps(), _dataGuardSettings.AutoAllowEssentials);
                                reply = ok ? "Data Guard ON." : "Data Guard requires approval / failed to enable.";
                            }
                            else
                            {
                                await _dataGuardController.DisableAsync();
                                reply = "Data Guard OFF.";
                            }
                            UpdateDataGuardStatusUI(_dataGuardController.CurrentStatus);
                            UpdateCollapsedState();
                        }
                        else
                        {
                            reply = "Data Guard unavailable.";
                        }
                        break;
                    }

                    case VoiceIntentKind.DataGuardAppRule:
                    {
                        bool allow = intent.BoolValue ?? true;
                        if (_dataGuardController == null)
                        {
                            reply = "Data Guard unavailable.";
                            break;
                        }
                        if (_dataGuardAllApps.Count == 0) await RefreshDataGuardAppsAsync();
                        string q = intent.Target.Trim();
                        var match = _dataGuardAllApps.FirstOrDefault(a =>
                            string.Equals(a.DisplayName, q, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(Path.GetFileNameWithoutExtension(a.ExecutablePath), q, StringComparison.OrdinalIgnoreCase))
                            ?? _dataGuardAllApps.FirstOrDefault(a =>
                                (a.DisplayName?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false) ||
                                (Path.GetFileName(a.ExecutablePath)?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false));

                        if (match == null)
                        {
                            reply = $"Could not find \"{q}\" in Guard.";
                            break;
                        }

                        var prevSaved = CloneSavedApps(_dataGuardSettings.AllowedApps);
                        var prevAllowed = SnapshotAllowedStates(_dataGuardAllApps);
                        match.IsAllowed = allow;
                        _dataGuardSettings.AllowedApps ??= new List<DataGuardSavedApp>();
                        string pathKey = DataGuardAppResolver.NormalizePathKey(match.ExecutablePath);
                        var saved = _dataGuardSettings.AllowedApps.FirstOrDefault(s =>
                            string.Equals(DataGuardAppResolver.NormalizePathKey(s.ExecutablePath), pathKey, StringComparison.Ordinal));
                        if (saved != null)
                        {
                            saved.IsAllowed = allow;
                            saved.DisplayName = match.DisplayName;
                        }
                        else if (allow)
                        {
                            _dataGuardSettings.AllowedApps.Add(new DataGuardSavedApp
                            {
                                DisplayName = match.DisplayName,
                                ExecutablePath = match.ExecutablePath,
                                IsAllowed = true,
                                IsUserAdded = match.IsUserAdded
                            });
                        }
                        SaveDataGuardSettings();
                        SyncWifiSessionAppsDataGuardState();
                        UpdateDataGuardStatusUI(_dataGuardController.CurrentStatus);
                        if (_dataGuardController.CurrentStatus.IsEnabled)
                        {
                            bool synced = await _dataGuardController.SyncAllowedAppsAsync(SnapshotDataGuardApps(), _dataGuardSettings.AutoAllowEssentials);
                            if (!synced)
                            {
                                RestoreDataGuardState(prevSaved, prevAllowed);
                                reply = $"Failed to update {match.DisplayName} in Guard.";
                                break;
                            }
                            UpdateDataGuardStatusUI(_dataGuardController.CurrentStatus);
                        }
                        reply = allow ? $"Allowed {match.DisplayName} in Guard." : $"Blocked {match.DisplayName} in Guard.";
                        break;
                    }

                    case VoiceIntentKind.AddTask:
                        await EnsureTasksStoreHydratedAsync();
                        _tasksList.Insert(0, new TaskItem
                        {
                            Title = intent.Target,
                            CreatedAt = DateTime.Now,
                            IsCompleted = false
                        });
                        SaveTasks();
                        RecalculateTargetSize();
                        reply = $"Added task: \"{intent.Target}\".";
                        break;

                    case VoiceIntentKind.TaskControl:
                        await EnsureTasksStoreHydratedAsync();
                        switch (intent.Target)
                        {
                            case "clear_completed":
                            {
                                var done = _tasksList.Where(t => t.IsCompleted).ToList();
                                foreach (var t in done) _tasksList.Remove(t);
                                SaveTasks();
                                RecalculateTargetSize();
                                reply = done.Count > 0 ? $"Cleared {done.Count} completed task(s)." : "No completed tasks.";
                                break;
                            }
                            case "complete":
                            {
                                TaskItem task = string.IsNullOrWhiteSpace(intent.Detail)
                                    ? _tasksList.FirstOrDefault(t => !t.IsCompleted)
                                    : _tasksList.FirstOrDefault(t => !t.IsCompleted && (t.Title?.Contains(intent.Detail, StringComparison.OrdinalIgnoreCase) ?? false));
                                if (task != null)
                                {
                                    task.IsCompleted = true;
                                    SaveTasks();
                                    reply = $"Completed \"{task.Title}\".";
                                }
                                else
                                {
                                    reply = "No matching task found.";
                                }
                                break;
                            }
                            case "delete":
                            {
                                TaskItem task = string.IsNullOrWhiteSpace(intent.Detail)
                                    ? _tasksList.FirstOrDefault()
                                    : _tasksList.FirstOrDefault(t => t.Title?.Contains(intent.Detail, StringComparison.OrdinalIgnoreCase) ?? false);
                                if (task != null)
                                {
                                    _tasksList.Remove(task);
                                    SaveTasks();
                                    RecalculateTargetSize();
                                    reply = $"Deleted \"{task.Title}\".";
                                }
                                else
                                {
                                    reply = "No matching task found.";
                                }
                                break;
                            }
                            case "count":
                            {
                                int open = _tasksList.Count(t => !t.IsCompleted);
                                int completed = _tasksList.Count(t => t.IsCompleted);
                                reply = $"{open} open, {completed} completed task(s).";
                                break;
                            }
                            default:
                                reply = "Tasks updated.";
                                break;
                        }
                        break;

                    case VoiceIntentKind.StartFocusTimer:
                    {
                        int mins = Math.Clamp(intent.NumericValue ?? 25, 1, 240);
                        _customFocusMinutes = mins;
                        _isBreakPhase = false;
                        _timeRemaining = mins * 60;
                        _currentPhaseTotalSeconds = _timeRemaining;
                        _pomodoroTimer?.Start();
                        _isTimerRunning = true;
                        SyncFocusCountdownVisuals();
                        UpdateCollapsedState();
                        reply = $"Started {mins}-minute focus timer.";
                        break;
                    }

                    case VoiceIntentKind.FocusTimerControl:
                        switch (intent.Target)
                        {
                            case "pause":
                                _pomodoroTimer?.Stop();
                                _isTimerRunning = false;
                                SyncFocusCountdownVisuals();
                                UpdateCollapsedState();
                                reply = "Timer paused.";
                                break;
                            case "resume":
                                if (_timeRemaining <= 0)
                                {
                                    _timeRemaining = GetActivePhaseMinutes() * 60;
                                    _currentPhaseTotalSeconds = _timeRemaining;
                                }
                                _pomodoroTimer?.Start();
                                _isTimerRunning = true;
                                SyncFocusCountdownVisuals();
                                UpdateCollapsedState();
                                reply = "Timer resumed.";
                                break;
                            case "reset":
                                ResetTimer_Click(null, null);
                                reply = "Timer reset.";
                                break;
                            case "skip":
                                CompleteCurrentPomodoroPhase(notify: false);
                                reply = _isBreakPhase ? "Switched to break." : "Switched to focus.";
                                break;
                            case "break":
                            {
                                int mins = Math.Clamp(intent.NumericValue ?? _customBreakMinutes, 1, 60);
                                _customBreakMinutes = mins;
                                _isBreakPhase = true;
                                _timeRemaining = mins * 60;
                                _currentPhaseTotalSeconds = _timeRemaining;
                                _pomodoroTimer?.Start();
                                _isTimerRunning = true;
                                SyncFocusCountdownVisuals();
                                UpdateCollapsedState();
                                reply = $"Started {mins}-minute break.";
                                break;
                            }
                            case "extend":
                            {
                                int add = Math.Clamp(intent.NumericValue ?? 5, 1, 120);
                                _timeRemaining = Math.Clamp(_timeRemaining + add * 60, 60, 240 * 60);
                                _currentPhaseTotalSeconds = Math.Max(_currentPhaseTotalSeconds, _timeRemaining);
                                SyncFocusCountdownVisuals();
                                UpdateCollapsedState();
                                reply = $"Added {add} minute(s) to timer.";
                                break;
                            }
                            default:
                                reply = "Timer updated.";
                                break;
                        }
                        break;

                    case VoiceIntentKind.ClipboardControl:
                        if (intent.Target == "clear")
                        {
                            ClearClipboard_Click(null, null);
                            reply = "Clipboard history cleared.";
                        }
                        else reply = "Done.";
                        break;

                    case VoiceIntentKind.ShelfControl:
                        if (intent.Target == "clear")
                        {
                            ClearShelf_Click(null, null);
                            reply = "Shelf cleared.";
                        }
                        else reply = "Done.";
                        break;

                    case VoiceIntentKind.SetShellStyle:
                    {
                        if (!Enum.TryParse<CollapsedShellStyle>(intent.Target, ignoreCase: true, out var targetStyle))
                        {
                            targetStyle = CollapsedShellStyle.FloatingPill;
                        }
                        SetCollapsedShellStyle(targetStyle, persist: true);
                        reply = targetStyle switch
                        {
                            CollapsedShellStyle.TopEdgeLine => "Switched to Top Line.",
                            CollapsedShellStyle.TopBezelNotch => "Switched to Bezel Notch.",
                            _ => "Switched to Floating Pill."
                        };
                        break;
                    }

                    case VoiceIntentKind.SetFocusUiMode:
                        _focusUiMode = intent.BoolValue ?? true;
                        if (FocusUiModeToggle != null) FocusUiModeToggle.IsOn = _focusUiMode;
                        ApplyFocusUiMode();
                        SaveSettings();
                        reply = _focusUiMode ? "Compact Tabs ON." : "Compact Tabs OFF.";
                        break;

                    case VoiceIntentKind.OpenIslandTab:
                        if (string.Equals(intent.Target, "WifiUsage", StringComparison.OrdinalIgnoreCase))
                        {
                            ExpandIsland("DataGuard", IslandActivationSource.KeyboardHotkey);
                            SetDataGuardSubView(showWifiUsage: true);
                            reply = "Opened Wi-Fi Usage.";
                        }
                        else
                        {
                            ExpandIsland(intent.Target, IslandActivationSource.KeyboardHotkey);
                            reply = $"Opened {intent.Target}.";
                        }
                        break;

                    case VoiceIntentKind.CheckForUpdates:
                        if (_appUpdateService != null)
                        {
                            await _appUpdateService.CheckAndDownloadAsync(manual: true);
                            reply = "Checking for IslandOS updates...";
                        }
                        else
                        {
                            reply = "Updater unavailable.";
                        }
                        break;

                    case VoiceIntentKind.LockScreen:
                        TinyAsrService.TriggerLockWorkstation();
                        reply = "Locked screen.";
                        break;

                    default:
                        reply = "Done.";
                        break;
                }
            }
            catch (Exception ex)
            {
                reply = $"Command failed: {ex.Message}";
            }

            string finalReply = string.IsNullOrEmpty(fuzzyNote) ? reply : reply + fuzzyNote;
            if (depth == 0)
            {
                SetVoiceTranscript(finalReply);
                if (!_isExpanded && intent.Kind != VoiceIntentKind.TakeScreenshot && intent.Kind != VoiceIntentKind.PickColor && intent.Kind != VoiceIntentKind.LiveTextCopy)
                {
                    ShowNotificationBanner("LOLA", rawTrimmed, finalReply, "\uE720", "Voice");
                }
            }
            return finalReply;
        }
    }

    // ====================================================================
    // DATA MODELS
    // ====================================================================
    public partial class CalendarEventItem
    {
        public string Id { get; set; }
        public string Title { get; set; }
        public string TimeText { get; set; }
        public string MeetingUrl { get; set; }
        public SolidColorBrush ColorBrush { get; set; }
        public string TagText { get; set; }
        public Visibility TagVisibility =>
            !string.IsNullOrEmpty(TagText) && CalendarMeetingHelper.TryParseAllowedMeetingUri(MeetingUrl, out _)
                ? Visibility.Visible
                : Visibility.Collapsed;
        public string DeleteAccessibleName => string.IsNullOrWhiteSpace(Title)
            ? "Delete event"
            : $"Delete event: {Title}";
    }

    public partial class ShelfCardItem : INotifyPropertyChanged
    {
        public bool IsAddTile { get; private set; }
        public bool IsImageFile { get; private set; }
        public string FilePath { get; private set; } = string.Empty;
        public string FileName { get; private set; } = string.Empty;
        public string ExtensionLabel { get; private set; } = "FILE";
        public string ToolTipText { get; private set; } = string.Empty;
        public string OpenAutomationName { get; private set; } = string.Empty;
        public string RemoveAutomationName { get; private set; } = string.Empty;
        public string MoreActionsAccessibleName => string.IsNullOrWhiteSpace(FileName)
            ? "More actions for shelf file"
            : $"More actions for {FileName}";
        public string CopyAccessibleName => string.IsNullOrWhiteSpace(FileName)
            ? "Copy file from shelf"
            : $"Copy {FileName} to clipboard";
        public string RemoveAccessibleName => string.IsNullOrWhiteSpace(FileName)
            ? "Remove file from shelf"
            : $"Remove {FileName} from shelf";
        public string ThumbnailAccessibleName => _thumbnail != null && !string.IsNullOrWhiteSpace(FileName)
            ? $"Preview of {FileName}"
            : string.Empty;
        public AccessibilityView ThumbnailAccessibilityView => _thumbnail != null && !string.IsNullOrWhiteSpace(FileName)
            ? AccessibilityView.Content
            : AccessibilityView.Raw;

        private BitmapImage _thumbnail;
        public BitmapImage Thumbnail
        {
            get => _thumbnail;
            set
            {
                if (!ReferenceEquals(_thumbnail, value))
                {
                    _thumbnail = value;
                    Notify(nameof(Thumbnail));
                    Notify(nameof(ThumbnailAccessibleName));
                    Notify(nameof(ThumbnailAccessibilityView));
                }
            }
        }

        public static ShelfCardItem CreateFile(string path)
        {
            string fileName = Path.GetFileName(path);
            string ext = Path.GetExtension(path)?.TrimStart('.').ToUpperInvariant();
            if (string.IsNullOrEmpty(ext))
            {
                ext = "FILE";
            }

            return new ShelfCardItem
            {
                IsAddTile = false,
                IsImageFile = ShelfFileActionService.IsSupportedImageFile(path),
                FilePath = path,
                FileName = fileName,
                ExtensionLabel = ext,
                ToolTipText = $"{fileName}\nClick to open • Drag out to copy • Right-click for more actions",
                OpenAutomationName = $"Open {fileName}",
                RemoveAutomationName = $"Remove {fileName} from Shelf"
            };
        }

        public static ShelfCardItem CreateAddTile()
        {
            return new ShelfCardItem
            {
                IsAddTile = true
            };
        }

        public event PropertyChangedEventHandler PropertyChanged;
        private void Notify(string prop) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
    }

    public sealed partial class ShelfItemTemplateSelector : DataTemplateSelector
    {
        public DataTemplate FileCardTemplate { get; set; }
        public DataTemplate AddTileTemplate { get; set; }

        protected override DataTemplate SelectTemplateCore(object item)
        {
            return item is ShelfCardItem card && card.IsAddTile
                ? AddTileTemplate
                : FileCardTemplate;
        }

        protected override DataTemplate SelectTemplateCore(object item, DependencyObject container)
            => SelectTemplateCore(item);
    }

    public partial class RelayCommand : System.Windows.Input.ICommand
    {
        private readonly Action<object> _execute;
        public RelayCommand(Action<object> execute) => _execute = execute;
        public bool CanExecute(object parameter) => true;
        public event EventHandler CanExecuteChanged { add { } remove { } }
        public void Execute(object parameter) => _execute(parameter);
    }
}
