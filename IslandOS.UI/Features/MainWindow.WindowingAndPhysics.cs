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
    public sealed partial class MainWindow
    {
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

        private void ApplyWindowHitRegion(bool clipped, int left, int top, int right, int bottom, bool force)
        {
            if (_hwnd == IntPtr.Zero) return;

            if (!clipped)
            {
                if (!force && _hasAppliedWindowRegion && !_lastWindowRegionClipped)
                {
                    return;
                }

                SetWindowRgn(_hwnd, IntPtr.Zero, true);
                _lastWindowRegionClipped = false;
                _lastWindowRegionLeft = 0;
                _lastWindowRegionTop = 0;
                _lastWindowRegionRight = 0;
                _lastWindowRegionBottom = 0;
                _hasAppliedWindowRegion = true;
                return;
            }

            if (right <= left || bottom <= top)
            {
                return;
            }

            if (!force && _hasAppliedWindowRegion && _lastWindowRegionClipped &&
                _lastWindowRegionLeft == left && _lastWindowRegionTop == top &&
                _lastWindowRegionRight == right && _lastWindowRegionBottom == bottom)
            {
                return;
            }

            IntPtr rgn = CreateRectRgn(left, top, right, bottom);
            if (rgn == IntPtr.Zero)
            {
                return;
            }

            if (SetWindowRgn(_hwnd, rgn, true) == 0)
            {
                DeleteObject(rgn);
                return;
            }

            _lastWindowRegionClipped = true;
            _lastWindowRegionLeft = left;
            _lastWindowRegionTop = top;
            _lastWindowRegionRight = right;
            _lastWindowRegionBottom = bottom;
            _hasAppliedWindowRegion = true;
        }

        private void UpdateCompositorPassthroughRegions(
            bool force = false,
            bool useTargetBounds = false,
            bool? hasOpenPopupOverride = null)
        {
            if (_appWindow == null || _hwnd == IntPtr.Zero) return;
            EnsureNonClientInputSource();

            if (hasOpenPopupOverride.HasValue)
            {
                _isPopupInputOverrideActive = hasOpenPopupOverride.Value;
            }

            try
            {
                // Always clear Caption & Passthrough regions so transparent canvas pixels never capture input
                // into XAML client space; kernel-level SetWindowRgn owns true cross-process click-through.
                if (_nonClientInputSource != null && (force || !_hasAppliedPassthroughState || (_lastPassthroughRects != null && _lastPassthroughRects.Length > 0)))
                {
                    _nonClientInputSource.ClearRegionRects(NonClientRegionKind.Caption);
                    _nonClientInputSource.ClearRegionRects(NonClientRegionKind.Passthrough);
                    _lastPassthroughRects = Array.Empty<PassthroughRegionRect>();
                    _hasAppliedPassthroughState = true;
                }

                bool hasOpenPopups = _isPopupInputOverrideActive || HasOpenPopups();
                bool allowPassthrough = !_isDraggingWindow && !hasOpenPopups;

                if (!allowPassthrough)
                {
                    ApplyWindowHitRegion(clipped: false, 0, 0, 0, 0, force);
                    return;
                }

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

                ApplyWindowHitRegion(
                    clipped: true,
                    activePill.Left,
                    activePill.Top,
                    activePill.Left + activePill.Width,
                    activePill.Top + activePill.Height,
                    force);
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
                bool isGrowing = _targetWidth > _currentWidth + 0.5 || _targetHeight > _currentHeight + 0.5;
                UpdateCompositorPassthroughRegions(useTargetBounds: isGrowing);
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

    }
}
