using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using IslandOS.UI;
using Xunit;

namespace IslandOS.UI.Tests
{
    public class UnifiedInternalAlertsTests
    {
        // =========================================================================
        // InternalAlertPolicy tests
        // =========================================================================

        [Fact]
        public void ShouldShowBanner_InternalAlertStillShows_WhenExternalToastsDisabled()
        {
            bool externalAllowed = InternalAlertPolicy.ShouldShowBanner(
                NotificationSource.ExternalToast,
                autoNotificationExpand: false,
                internalAlertsEnabled: true,
                isRecordingActive: false,
                isVoiceListeningActive: false);

            bool internalAllowed = InternalAlertPolicy.ShouldShowBanner(
                NotificationSource.Internal,
                autoNotificationExpand: false,
                internalAlertsEnabled: true,
                isRecordingActive: false,
                isVoiceListeningActive: false);

            Assert.False(externalAllowed);
            Assert.True(internalAllowed);
        }

        [Fact]
        public void ShouldShowBanner_InternalAlertSuppressed_WhenInternalAlertsDisabled()
        {
            bool internalAllowed = InternalAlertPolicy.ShouldShowBanner(
                NotificationSource.Internal,
                autoNotificationExpand: true,
                internalAlertsEnabled: false,
                isRecordingActive: false,
                isVoiceListeningActive: false);

            bool externalAllowed = InternalAlertPolicy.ShouldShowBanner(
                NotificationSource.ExternalToast,
                autoNotificationExpand: true,
                internalAlertsEnabled: false,
                isRecordingActive: false,
                isVoiceListeningActive: false);

            Assert.False(internalAllowed);
            Assert.True(externalAllowed);
        }

        [Theory]
        [InlineData(NotificationSource.ExternalToast, true, false)]
        [InlineData(NotificationSource.ExternalToast, false, true)]
        [InlineData(NotificationSource.Internal, true, false)]
        [InlineData(NotificationSource.Internal, false, true)]
        public void ShouldShowBanner_PassiveAlertsSuppressed_WhileRecordingOrVoiceListening(
            NotificationSource source,
            bool isRecordingActive,
            bool isVoiceListeningActive)
        {
            bool allowed = InternalAlertPolicy.ShouldShowBanner(
                source,
                autoNotificationExpand: true,
                internalAlertsEnabled: true,
                isRecordingActive: isRecordingActive,
                isVoiceListeningActive: isVoiceListeningActive,
                isPassive: true);

            Assert.False(allowed);
        }

        [Fact]
        public void ShouldShowClipboardChip_OnlyWhenCollapsedIdleAndInternalAlertsEnabled()
        {
            Assert.True(InternalAlertPolicy.ShouldShowClipboardChip(
                internalAlertsEnabled: true,
                isExpanded: false,
                isNotificationShowing: false,
                isRecordingActive: false,
                isVoiceListeningActive: false,
                isOsdHudActive: false,
                isDeviceAlertActive: false,
                isBatteryAlertActive: false));

            Assert.False(InternalAlertPolicy.ShouldShowClipboardChip(
                internalAlertsEnabled: false,
                isExpanded: false,
                isNotificationShowing: false,
                isRecordingActive: false,
                isVoiceListeningActive: false,
                isOsdHudActive: false,
                isDeviceAlertActive: false,
                isBatteryAlertActive: false));

            Assert.False(InternalAlertPolicy.ShouldShowClipboardChip(
                internalAlertsEnabled: true,
                isExpanded: true,
                isNotificationShowing: false,
                isRecordingActive: false,
                isVoiceListeningActive: false,
                isOsdHudActive: false,
                isDeviceAlertActive: false,
                isBatteryAlertActive: false));

            Assert.False(InternalAlertPolicy.ShouldShowClipboardChip(
                internalAlertsEnabled: true,
                isExpanded: false,
                isNotificationShowing: true,
                isRecordingActive: false,
                isVoiceListeningActive: false,
                isOsdHudActive: false,
                isDeviceAlertActive: false,
                isBatteryAlertActive: false));

            Assert.False(InternalAlertPolicy.ShouldShowClipboardChip(
                internalAlertsEnabled: true,
                isExpanded: false,
                isNotificationShowing: false,
                isRecordingActive: true,
                isVoiceListeningActive: false,
                isOsdHudActive: false,
                isDeviceAlertActive: false,
                isBatteryAlertActive: false));

            Assert.False(InternalAlertPolicy.ShouldShowClipboardChip(
                internalAlertsEnabled: true,
                isExpanded: false,
                isNotificationShowing: false,
                isRecordingActive: false,
                isVoiceListeningActive: true,
                isOsdHudActive: false,
                isDeviceAlertActive: false,
                isBatteryAlertActive: false));

            Assert.False(InternalAlertPolicy.ShouldShowClipboardChip(
                internalAlertsEnabled: true,
                isExpanded: false,
                isNotificationShowing: false,
                isRecordingActive: false,
                isVoiceListeningActive: false,
                isOsdHudActive: true,
                isDeviceAlertActive: false,
                isBatteryAlertActive: false));
        }

        [Fact]
        public void NotificationBannerAction_ForMeeting_ValidatesHttpsUrl()
        {
            var validAction = NotificationBannerAction.ForMeeting("https://meet.google.com/abc-defg-hij", "Meet");
            Assert.Equal(NotificationActionKind.LaunchMeetingUrl, validAction.Kind);
            Assert.Equal("Join · Meet", validAction.ActionLabel);
            Assert.Equal("https://meet.google.com/abc-defg-hij", validAction.MeetingUrl);

            var insecureAction = NotificationBannerAction.ForMeeting("http://meet.google.com/abc-defg-hij", "Meet");
            Assert.Equal(NotificationActionKind.ExpandTab, insecureAction.Kind);
            Assert.Equal("Calendar", insecureAction.TargetTab);
            Assert.Null(insecureAction.MeetingUrl);

            var scriptAction = NotificationBannerAction.ForMeeting("javascript:alert(1)", "");
            Assert.Equal(NotificationActionKind.ExpandTab, scriptAction.Kind);
            Assert.Equal("Calendar", scriptAction.TargetTab);
        }

        // =========================================================================
        // UpcomingMeetingScheduler tests
        // =========================================================================

        [Fact]
        public void UpcomingMeetingScheduler_EmitsOnceAtTMinus5AndKeepsIndicator()
        {
            var scheduler = new UpcomingMeetingScheduler();
            var today = new DateTime(2026, 5, 10, 0, 0, 0);
            var entries = new[]
            {
                new ScheduledMeetingEntry(
                    Id: "evt-1",
                    Date: today,
                    Title: "Design Sync",
                    TimeText: "14:00",
                    MeetingUrl: "https://zoom.us/j/123456789")
            };

            // T-6m: outside window
            var tMinus6 = scheduler.Evaluate(entries, today.AddHours(13).AddMinutes(54));
            Assert.Empty(tMinus6.AlertsToEmit);
            Assert.Null(tMinus6.ActiveIndicator);

            // T-5m: emits once + sets active indicator
            var tMinus5 = scheduler.Evaluate(entries, today.AddHours(13).AddMinutes(55));
            Assert.Single(tMinus5.AlertsToEmit);
            Assert.Equal("Design Sync", tMinus5.AlertsToEmit[0].Title);
            Assert.Equal("Zoom", tMinus5.AlertsToEmit[0].PlatformTag);
            Assert.Equal("https://zoom.us/j/123456789", tMinus5.AlertsToEmit[0].MeetingUrl);
            Assert.Equal(5, tMinus5.AlertsToEmit[0].MinutesRemaining);
            Assert.NotNull(tMinus5.ActiveIndicator);
            Assert.Equal("Design Sync", tMinus5.ActiveIndicator.Title);

            // T-3m: deduplicated (no second banner), but active indicator remains
            var tMinus3 = scheduler.Evaluate(entries, today.AddHours(13).AddMinutes(57));
            Assert.Empty(tMinus3.AlertsToEmit);
            Assert.NotNull(tMinus3.ActiveIndicator);
            Assert.Equal(3, tMinus3.ActiveIndicator.MinutesRemaining);

            // T+1m: meeting already started -> indicator clears
            var tPlus1 = scheduler.Evaluate(entries, today.AddHours(14).AddMinutes(1));
            Assert.Empty(tPlus1.AlertsToEmit);
            Assert.Null(tPlus1.ActiveIndicator);
        }

        [Fact]
        public void UpcomingMeetingScheduler_SkipsAllDayEventsAndRejectsNonHttpsUrls()
        {
            var scheduler = new UpcomingMeetingScheduler();
            var today = new DateTime(2026, 5, 10, 0, 0, 0);
            var entries = new[]
            {
                new ScheduledMeetingEntry("all-day-flag", today, "Company Holiday", "10:00", "https://zoom.us/j/1", IsAllDay: true),
                new ScheduledMeetingEntry("all-day-text", today, "Offsite", "All day", "https://zoom.us/j/2"),
                new ScheduledMeetingEntry(
                    Id: "bad-url",
                    Date: today,
                    Title: "Standup",
                    TimeText: "10:00",
                    MeetingUrl: "file:///C:/Windows/System32/calc.exe")
            };

            var result = scheduler.Evaluate(entries, today.AddHours(9).AddMinutes(56));
            Assert.Single(result.AlertsToEmit);
            Assert.Equal("Standup", result.AlertsToEmit[0].Title);
            Assert.Equal(string.Empty, result.AlertsToEmit[0].MeetingUrl);
            Assert.False(result.AlertsToEmit[0].HasValidMeetingUrl);
        }

        [Fact]
        public void UpcomingMeetingScheduler_SelectsSoonestIndicatorAndSupportsExplicitStartTime()
        {
            var scheduler = new UpcomingMeetingScheduler();
            var today = new DateTime(2026, 5, 10, 0, 0, 0);
            var entries = new[]
            {
                new ScheduledMeetingEntry("later", today, "Later Call", "10:05", "https://teams.microsoft.com/l/meetup-join/xyz"),
                new ScheduledMeetingEntry(
                    Id: "win-appt-1",
                    Date: today,
                    Title: "Sooner WinRT Appt",
                    TimeText: "",
                    MeetingUrl: "https://meet.google.com/aaa-bbbb-ccc",
                    ExplicitStartTime: today.AddHours(10).AddMinutes(2))
            };

            var result = scheduler.Evaluate(entries, today.AddHours(10).AddMinutes(0));
            Assert.Equal(2, result.AlertsToEmit.Count);
            Assert.Equal("Sooner WinRT Appt", result.AlertsToEmit[0].Title);
            Assert.Equal("Meet", result.AlertsToEmit[0].PlatformTag);
            Assert.Equal("Later Call", result.AlertsToEmit[1].Title);
            Assert.Equal("Teams", result.AlertsToEmit[1].PlatformTag);
            Assert.NotNull(result.ActiveIndicator);
            Assert.Equal("Sooner WinRT Appt", result.ActiveIndicator.Title);
        }

        // =========================================================================
        // DataGuardPipeProtocol & DataGuardBlockedEventBuffer tests
        // =========================================================================

        [Fact]
        public void DataGuardPipeProtocol_ValidateRequest_AllowsEventsCommandAndRejectsUnknown()
        {
            var eventsReq = new DataGuardCommand { Command = "events" };
            var eventsValidation = DataGuardPipeProtocol.ValidateRequest(eventsReq);
            Assert.True(eventsValidation.IsValid);
            Assert.True(string.IsNullOrEmpty(eventsValidation.Error));

            var unknownReq = new DataGuardCommand { Command = "unknown-cmd" };
            var unknownValidation = DataGuardPipeProtocol.ValidateRequest(unknownReq);
            Assert.False(unknownValidation.IsValid);
            Assert.False(string.IsNullOrWhiteSpace(unknownValidation.Error));
        }

        [Fact]
        public void DataGuardPipeProtocol_EventsResponse_FitsWithinMaxMessageBytes()
        {
            var events = new List<DataGuardBlockedEvent>();
            DateTime now = new DateTime(2026, 5, 10, 12, 0, 0, DateTimeKind.Utc);
            for (int i = 0; i < DataGuardPipeProtocol.MaxBlockedEventsPerResponse; i++)
            {
                events.Add(new DataGuardBlockedEvent
                {
                    ExecutablePath = $@"C:\Program Files\SampleVendor\AppNumber{i:D2}\SampleBinary{i:D2}.exe",
                    DisplayName = $"SampleBinary{i:D2}",
                    BlockedAtUtc = now.AddSeconds(i)
                });
            }

            var response = new DataGuardResponse
            {
                Ok = true,
                IsActive = true,
                BlockedEvents = events
            };
            string json = JsonSerializer.Serialize(response);
            int byteCount = Encoding.UTF8.GetByteCount(json);

            Assert.True(byteCount < DataGuardPipeProtocol.MaxMessageBytes,
                $"Serialized events response was {byteCount} bytes, exceeding limit {DataGuardPipeProtocol.MaxMessageBytes}.");

            var roundTripped = JsonSerializer.Deserialize<DataGuardResponse>(json);
            Assert.NotNull(roundTripped);
            Assert.True(roundTripped.Ok);
            Assert.NotNull(roundTripped.BlockedEvents);
            Assert.Equal(DataGuardPipeProtocol.MaxBlockedEventsPerResponse, roundTripped.BlockedEvents.Count);
        }

        [Fact]
        public void DataGuardBlockedEventBuffer_Enforces30SecondCooldownAndBoundedCapacity()
        {
            // Even if a shorter cooldown is passed, buffer enforces MinimumCooldown (30s)
            var buffer = new DataGuardBlockedEventBuffer(maxCapacity: 2, cooldown: TimeSpan.FromSeconds(5));
            DateTime t0 = new DateTime(2026, 5, 10, 12, 0, 0, DateTimeKind.Utc);

            Assert.True(buffer.TryRecord(@"C:\Apps\One.exe", t0, out var first));
            Assert.Equal("One", first.DisplayName);

            // Same executable (different case) within 29s is coalesced
            Assert.False(buffer.TryRecord(@"c:\apps\one.exe", t0.AddSeconds(29), out _));

            // After 30s, allowed again
            Assert.True(buffer.TryRecord(@"C:\Apps\One.exe", t0.AddSeconds(30), out _));

            // Recording two more distinct apps into capacity=2 evicts the oldest
            Assert.True(buffer.TryRecord(@"C:\Apps\Two.exe", t0.AddSeconds(31), out _));
            Assert.True(buffer.TryRecord(@"C:\Apps\Three.exe", t0.AddSeconds(32), out _));

            var drained = buffer.Drain();
            Assert.Equal(2, drained.Count);
            Assert.Equal("Two", drained[0].DisplayName);
            Assert.Equal("Three", drained[1].DisplayName);

            // Subsequent drain is empty
            Assert.Empty(buffer.Drain());
        }

        [Fact]
        public void DataGuardBlockedEventBuffer_ConvertNtDevicePathToDosPath_MapsKnownVolumes()
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [@"\Device\HarddiskVolume3"] = "C:",
                [@"\Device\HarddiskVolume4"] = "D:"
            };

            string converted = DataGuardBlockedEventBuffer.ConvertNtDevicePathToDosPath(
                @"\Device\HarddiskVolume3\Program Files\Discord\Discord.exe",
                map);
            Assert.Equal(@"C:\Program Files\Discord\Discord.exe", converted);

            // Must not partially match HarddiskVolume30 against HarddiskVolume3
            string unmatched = DataGuardBlockedEventBuffer.ConvertNtDevicePathToDosPath(
                @"\Device\HarddiskVolume30\App.exe",
                map);
            Assert.Equal(@"\Device\HarddiskVolume30\App.exe", unmatched);
        }

        [Fact]
        public void IslandLayoutMath_MeetingBadgeAddsWidthToBadgeRail()
        {
            double withoutMeeting = IslandLayoutMath.ComputeBadgeRailWidth(
                CollapsedStatusBadgesState.None);
            double withMeeting = IslandLayoutMath.ComputeBadgeRailWidth(
                CollapsedStatusBadgesState.None with { ShowMeetingBadge = true });

            Assert.True(withMeeting > withoutMeeting);
            Assert.Equal(IslandLayoutMath.MeetingBadgeWidthDip, withMeeting - withoutMeeting, precision: 3);
        }
    }
}
