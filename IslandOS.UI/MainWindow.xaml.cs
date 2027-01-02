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
        private bool _hasAppliedWindowRegion = false;
        private bool _lastWindowRegionClipped = false;
        private int _lastWindowRegionLeft;
        private int _lastWindowRegionTop;
        private int _lastWindowRegionRight;
        private int _lastWindowRegionBottom;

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
                InitializeGlobalFileDragMonitor();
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

    }
}
