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

    }
}
