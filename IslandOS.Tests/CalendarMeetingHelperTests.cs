using System;
using IslandOS.UI;
using Xunit;

namespace IslandOS.Tests
{
    public class CalendarMeetingHelperTests
    {
        [Theory]
        [InlineData("https://zoom.us/j/123456789")]
        [InlineData("https://us02web.zoom.us/j/123456789?pwd=abc")]
        [InlineData("https://meet.google.com/abc-defg-hij")]
        [InlineData("https://teams.microsoft.com/l/meetup-join/19%3ameeting")]
        [InlineData("https://teams.live.com/meet/9384729384")]
        [InlineData("  https://example.com/meeting/room-1  ")]
        [InlineData("HTTPS://ZOOM.US/j/999")]
        public void TryParseAllowedMeetingUri_AcceptsValidHttpsUrls(string rawUrl)
        {
            bool result = CalendarMeetingHelper.TryParseAllowedMeetingUri(rawUrl, out Uri uri);

            Assert.True(result);
            Assert.NotNull(uri);
            Assert.Equal(Uri.UriSchemeHttps, uri.Scheme);
            Assert.False(string.IsNullOrWhiteSpace(uri.Host));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("http://zoom.us/j/123456789")]
        [InlineData("http://meet.google.com/abc-defg-hij")]
        [InlineData("file:///C:/Windows/System32/cmd.exe")]
        [InlineData("file://attacker/share/payload.exe")]
        [InlineData("ms-settings:windowsupdate")]
        [InlineData("ms-msdt:/id PCWDiagnostic")]
        [InlineData("javascript:alert(1)")]
        [InlineData("mailto:user@example.com")]
        [InlineData("/relative/path")]
        [InlineData("https://")]
        [InlineData("https:///no-host")]
        [InlineData("https://./dot-only-host")]
        public void TryParseAllowedMeetingUri_RejectsNonHttpsOrInvalidUrls(string rawUrl)
        {
            bool result = CalendarMeetingHelper.TryParseAllowedMeetingUri(rawUrl, out Uri uri);

            Assert.False(result);
            Assert.Null(uri);
        }

        [Theory]
        [InlineData("  https://zoom.us/j/123  ", "https://zoom.us/j/123")]
        [InlineData("http://zoom.us/j/123", "")]
        [InlineData("file:///C:/Windows/System32/calc.exe", "")]
        [InlineData("ms-settings:privacy", "")]
        [InlineData("", "")]
        [InlineData(null, "")]
        public void SanitizeMeetingUrl_PreservesOnlyValidHttpsUrls(string rawUrl, string expected)
        {
            Assert.Equal(expected, CalendarMeetingHelper.SanitizeMeetingUrl(rawUrl));
        }

        [Theory]
        [InlineData("Join Zoom meeting: https://us02web.zoom.us/j/123456789", "https://us02web.zoom.us/j/123456789")]
        [InlineData("Join here (https://zoom.us/j/123456789).", "https://zoom.us/j/123456789")]
        [InlineData("Google Meet <https://meet.google.com/abc-defg-hij>, see you soon!", "https://meet.google.com/abc-defg-hij")]
        [InlineData("Teams link [https://teams.microsoft.com/l/meetup-join/19%3ameeting];", "https://teams.microsoft.com/l/meetup-join/19%3ameeting")]
        [InlineData("HTML invite <a href=\"https://teams.live.com/meet/12345\">Join</a>", "https://teams.live.com/meet/12345")]
        [InlineData("Wiki ref https://example.com/room_(1) done", "https://example.com/room_(1)")]
        [InlineData("Wrapped wiki ref (https://example.com/room_(1)).", "https://example.com/room_(1)")]
        [InlineData("Old http://zoom.us/j/111 replaced by https://zoom.us/j/222", "https://zoom.us/j/222")]
        [InlineData("Plaintext http://zoom.us/j/123456789 only", "")]
        [InlineData("Local file:///C:/Windows/System32/cmd.exe", "")]
        [InlineData("Settings ms-settings:windowsupdate", "")]
        [InlineData("Zoom sync with no link", "")]
        [InlineData("", "")]
        [InlineData(null, "")]
        public void ExtractUrl_ExtractsOnlyValidatedHttpsUrlsAndTrimsTrailingPunctuation(string inviteText, string expected)
        {
            Assert.Equal(expected, CalendarMeetingHelper.ExtractUrl(inviteText));
        }

        [Theory]
        [InlineData("https://zoom.us/j/123456789", "Zoom")]
        [InlineData("https://us02web.zoom.us/j/123456789", "Zoom")]
        [InlineData("https://company.zoom.us/j/123456789", "Zoom")]
        [InlineData("https://meet.google.com/abc-defg-hij", "Meet")]
        [InlineData("https://sub.meet.google.com/abc-defg-hij", "Meet")]
        [InlineData("https://teams.microsoft.com/l/meetup-join/19%3ameeting", "Teams")]
        [InlineData("https://gov.teams.microsoft.com/l/meetup-join/19%3ameeting", "Teams")]
        [InlineData("https://teams.live.com/meet/9384729384", "Teams")]
        public void ExtractMeetingPlatformTag_AssignsTrustedBadgeOnlyForAllowlistedHosts(string url, string expectedTag)
        {
            Assert.Equal(expectedTag, CalendarMeetingHelper.ExtractMeetingPlatformTag(url));
        }

        [Theory]
        [InlineData("https://evil.example/zoom.us/j/123")]
        [InlineData("https://evilzoom.us/j/123")]
        [InlineData("https://zoom.us.evil.example/j/123")]
        [InlineData("https://zoom.us@evil.example/j/123")]
        [InlineData("https://evilmeet.google.com/abc")]
        [InlineData("https://meet.google.com.evil.example/abc")]
        [InlineData("https://evilteams.microsoft.com/l/meetup-join/1")]
        [InlineData("https://teams.microsoft.com.evil.example/l/meetup-join/1")]
        [InlineData("https://teams.live.com.evil.example/meet/1")]
        [InlineData("https://meet.jit.si/my-room")]
        public void ExtractMeetingPlatformTag_ReturnsGenericLinkForUntrustedHttpsHosts(string url)
        {
            Assert.Equal("Link", CalendarMeetingHelper.ExtractMeetingPlatformTag(url));
        }

        [Theory]
        [InlineData("http://zoom.us/j/123456789")]
        [InlineData("http://meet.google.com/abc-defg-hij")]
        [InlineData("http://teams.microsoft.com/l/meetup-join/1")]
        [InlineData("file:///C:/zoom.us/meeting.exe")]
        [InlineData("ms-settings:windowsupdate")]
        [InlineData("")]
        [InlineData(null)]
        public void ExtractMeetingPlatformTag_ReturnsEmptyForInvalidOrNonHttpsUrls(string url)
        {
            Assert.Equal("", CalendarMeetingHelper.ExtractMeetingPlatformTag(url));
        }

        [Fact]
        public void UntrustedInviteWithZoomInSubject_NeverGetsZoomBadge()
        {
            string subject = "Urgent Zoom CEO Sync";
            string location = "Zoom Room";
            string details = "Join at https://evil.example/login?ref=zoom.us";
            string combined = $"{subject} {location} {details}";

            string extractedUrl = CalendarMeetingHelper.ExtractUrl(combined);
            string tag = CalendarMeetingHelper.ExtractMeetingPlatformTag(extractedUrl);

            Assert.Equal("https://evil.example/login?ref=zoom.us", extractedUrl);
            Assert.Equal("Link", tag);
            Assert.NotEqual("Zoom", tag);
        }

        [Fact]
        public void UntrustedInviteWithZoomInSubjectAndNonHttpsLink_IsCompletelyRejected()
        {
            string subject = "Zoom Meeting";
            string details = "Click http://zoom.us/j/123 or ms-settings:windowsupdate or file:///C:/bad.exe";
            string combined = $"{subject} {details}";

            string extractedUrl = CalendarMeetingHelper.ExtractUrl(combined);
            string tag = CalendarMeetingHelper.ExtractMeetingPlatformTag(extractedUrl);

            Assert.Equal("", extractedUrl);
            Assert.Equal("", tag);
        }
    }
}
