using System;
using System.Collections.Generic;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;

namespace IslandOS.UI.Accessibility
{
    /// <summary>
    /// Centralized WinUI 3 UI Automation announcement service backed by a persistent
    /// FrameworkElement anchor (RootLayout). Dispatches polite status updates, assertive
    /// alerts, and debounced coalesced HUD values without moving keyboard focus.
    /// </summary>
    public sealed partial class AccessibilityAnnouncer : IDisposable
    {
        private readonly FrameworkElement _anchorElement;
        private readonly DispatcherQueue _dispatcherQueue;
        private readonly Func<bool> _canAnnounce;
        private readonly Dictionary<string, PendingTransientAnnouncement> _pendingTransients = new(StringComparer.Ordinal);
        private bool _disposed;

        private sealed class PendingTransientAnnouncement
        {
            public DispatcherQueueTimer Timer { get; init; }
            public string Message { get; set; }
        }

        public AccessibilityAnnouncer(
            FrameworkElement anchorElement,
            DispatcherQueue dispatcherQueue,
            Func<bool> canAnnounce = null)
        {
            _anchorElement = anchorElement;
            _dispatcherQueue = dispatcherQueue;
            _canAnnounce = canAnnounce;
        }

        /// <summary>
        /// When true, polite status and transient OSD announcements are suppressed
        /// while critical alerts (AnnounceAlert) remain active.
        /// </summary>
        public bool MuteNonCriticalAnnouncements { get; set; }

        /// <summary>
        /// Announces a polite status update (WCAG ARIA22 / CurrentThenMostRecent).
        /// </summary>
        public void AnnounceStatus(
            string message,
            string activityId = AccessibilityAnnouncementPolicy.StatusActivityId,
            bool actionCompleted = false)
        {
            var profile = actionCompleted ? AnnouncementProfile.ActionCompleted : AnnouncementProfile.PoliteStatus;
            if (!CanDispatch(profile, message))
            {
                return;
            }

            var kind = actionCompleted
                ? AutomationNotificationKind.ActionCompleted
                : AutomationNotificationKind.Other;

            DispatchNotification(
                kind,
                AutomationNotificationProcessing.CurrentThenMostRecent,
                message.Trim(),
                NormalizeActivityId(activityId, AccessibilityAnnouncementPolicy.StatusActivityId));
        }

        /// <summary>
        /// Announces an important alert or warning (WCAG ARIA19 / ImportantAll).
        /// Remains active even when non-critical status announcements are muted.
        /// </summary>
        public void AnnounceAlert(string message, string activityId = "islandos-alert")
        {
            if (!CanDispatch(AnnouncementProfile.ImportantAlert, message))
            {
                return;
            }

            DispatchNotification(
                AutomationNotificationKind.Other,
                AutomationNotificationProcessing.ImportantAll,
                message.Trim(),
                NormalizeActivityId(activityId, "islandos-alert"));
        }

        /// <summary>
        /// Announces a rapidly changing HUD value (e.g., volume or brightness) with a trailing
        /// debounce guard and AutomationNotificationProcessing.MostRecent so stale speech is superseded.
        /// </summary>
        public void AnnounceTransientValue(
            string message,
            string activityId,
            int debounceMs = AccessibilityAnnouncementPolicy.DefaultOsdDebounceMs)
        {
            if (!CanDispatch(AnnouncementProfile.TransientValue, message))
            {
                return;
            }

            string normalizedMessage = message.Trim();
            string normalizedId = NormalizeActivityId(activityId, AccessibilityAnnouncementPolicy.OsdVolumeActivityId);
            int safeDebounceMs = Math.Max(0, debounceMs);

            if (safeDebounceMs == 0)
            {
                DispatchNotification(
                    AutomationNotificationKind.Other,
                    AutomationNotificationProcessing.MostRecent,
                    normalizedMessage,
                    normalizedId);
                return;
            }

            void ScheduleOnUiThread()
            {
                if (_disposed || !CanDispatch(AnnouncementProfile.TransientValue, normalizedMessage))
                {
                    return;
                }

                if (!_pendingTransients.TryGetValue(normalizedId, out var entry))
                {
                    var timer = _dispatcherQueue.CreateTimer();
                    timer.IsRepeating = false;
                    entry = new PendingTransientAnnouncement
                    {
                        Timer = timer,
                        Message = normalizedMessage
                    };
                    string capturedId = normalizedId;
                    timer.Tick += (_, _) =>
                    {
                        timer.Stop();
                        if (_disposed)
                        {
                            return;
                        }

                        if (_pendingTransients.TryGetValue(capturedId, out var pending) &&
                            CanDispatch(AnnouncementProfile.TransientValue, pending.Message))
                        {
                            RaiseOnUiThread(
                                AutomationNotificationKind.Other,
                                AutomationNotificationProcessing.MostRecent,
                                pending.Message,
                                capturedId);
                        }
                    };
                    _pendingTransients[normalizedId] = entry;
                }
                else
                {
                    entry.Message = normalizedMessage;
                }

                entry.Timer.Stop();
                entry.Timer.Interval = TimeSpan.FromMilliseconds(safeDebounceMs);
                entry.Timer.Start();
            }

            if (_dispatcherQueue == null)
            {
                return;
            }

            if (_dispatcherQueue.HasThreadAccess)
            {
                ScheduleOnUiThread();
            }
            else
            {
                _dispatcherQueue.TryEnqueue(ScheduleOnUiThread);
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            void StopTimers()
            {
                foreach (var entry in _pendingTransients.Values)
                {
                    try
                    {
                        entry.Timer?.Stop();
                    }
                    catch { }
                }

                _pendingTransients.Clear();
            }

            if (_dispatcherQueue != null)
            {
                if (_dispatcherQueue.HasThreadAccess)
                {
                    StopTimers();
                }
                else
                {
                    _dispatcherQueue.TryEnqueue(StopTimers);
                }
            }
            else
            {
                _pendingTransients.Clear();
            }
        }

        private bool CanDispatch(AnnouncementProfile profile, string message)
        {
            if (_disposed || _anchorElement == null || _dispatcherQueue == null)
            {
                return false;
            }

            bool isInitialized = _canAnnounce == null || _canAnnounce();
            return AccessibilityAnnouncementPolicy.ShouldAnnounce(
                profile,
                message,
                isInitialized,
                MuteNonCriticalAnnouncements);
        }

        private void DispatchNotification(
            AutomationNotificationKind kind,
            AutomationNotificationProcessing processing,
            string message,
            string activityId)
        {
            if (_dispatcherQueue == null || _disposed)
            {
                return;
            }

            if (_dispatcherQueue.HasThreadAccess)
            {
                RaiseOnUiThread(kind, processing, message, activityId);
            }
            else
            {
                _dispatcherQueue.TryEnqueue(() => RaiseOnUiThread(kind, processing, message, activityId));
            }
        }

        private void RaiseOnUiThread(
            AutomationNotificationKind kind,
            AutomationNotificationProcessing processing,
            string message,
            string activityId)
        {
            if (_disposed || _anchorElement == null || string.IsNullOrWhiteSpace(message))
            {
                return;
            }

            try
            {
                var peer = FrameworkElementAutomationPeer.FromElement(_anchorElement)
                           ?? FrameworkElementAutomationPeer.CreatePeerForElement(_anchorElement);
                peer?.RaiseNotificationEvent(kind, processing, message, activityId);
            }
            catch
            {
                // Ignore UIA errors when window teardown races with queued notifications.
            }
        }

        private static string NormalizeActivityId(string activityId, string fallback)
        {
            return string.IsNullOrWhiteSpace(activityId) ? fallback : activityId.Trim();
        }
    }
}
