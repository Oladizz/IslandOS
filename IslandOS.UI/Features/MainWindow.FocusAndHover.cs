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

    }
}
