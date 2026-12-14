using System;
using System.Text.RegularExpressions;

namespace IslandOS.UI
{
    public static class CalendarMeetingHelper
    {
        private static readonly Regex HttpsUrlRegex = new Regex(
            @"https://[^\s<>""']+",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly char[] AlwaysTrimTrailingChars =
        {
            '.', ',', ';', ':', '!', '?'
        };

        public static bool TryParseAllowedMeetingUri(string rawUrl, out Uri uri)
        {
            uri = null;
            if (string.IsNullOrWhiteSpace(rawUrl))
            {
                return false;
            }

            string trimmed = rawUrl.Trim();
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri parsed))
            {
                return false;
            }

            if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(parsed.Host) || string.IsNullOrWhiteSpace(parsed.Host.TrimEnd('.')))
            {
                return false;
            }

            uri = parsed;
            return true;
        }

        public static string SanitizeMeetingUrl(string rawUrl)
        {
            if (string.IsNullOrWhiteSpace(rawUrl))
            {
                return "";
            }

            string trimmed = rawUrl.Trim();
            return TryParseAllowedMeetingUri(trimmed, out _) ? trimmed : "";
        }

        public static string ExtractUrl(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return "";
            }

            foreach (Match match in HttpsUrlRegex.Matches(text))
            {
                string candidate = TrimTrailingPunctuation(match.Value);
                if (TryParseAllowedMeetingUri(candidate, out _))
                {
                    return candidate;
                }
            }

            return "";
        }

        public static string ExtractMeetingPlatformTag(string url)
        {
            if (!TryParseAllowedMeetingUri(url, out Uri uri))
            {
                return "";
            }

            string host = uri.Host.TrimEnd('.');
            if (IsHostOrSubdomain(host, "zoom.us"))
            {
                return "Zoom";
            }

            if (IsHostOrSubdomain(host, "meet.google.com"))
            {
                return "Meet";
            }

            if (IsHostOrSubdomain(host, "teams.microsoft.com") ||
                IsHostOrSubdomain(host, "teams.live.com"))
            {
                return "Teams";
            }

            return "Link";
        }

        private static bool IsHostOrSubdomain(string host, string allowedDomain)
        {
            return host.Equals(allowedDomain, StringComparison.OrdinalIgnoreCase) ||
                   host.EndsWith("." + allowedDomain, StringComparison.OrdinalIgnoreCase);
        }

        private static string TrimTrailingPunctuation(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return "";
            }

            string result = value;
            bool changed;
            do
            {
                changed = false;
                string trimmed = result.TrimEnd(AlwaysTrimTrailingChars);
                if (trimmed.Length != result.Length)
                {
                    result = trimmed;
                    changed = true;
                }

                if (result.EndsWith(")", StringComparison.Ordinal) && HasUnmatchedClosing(result, '(', ')'))
                {
                    result = result.Substring(0, result.Length - 1);
                    changed = true;
                }
                else if (result.EndsWith("]", StringComparison.Ordinal) && HasUnmatchedClosing(result, '[', ']'))
                {
                    result = result.Substring(0, result.Length - 1);
                    changed = true;
                }
                else if (result.EndsWith("}", StringComparison.Ordinal) && HasUnmatchedClosing(result, '{', '}'))
                {
                    result = result.Substring(0, result.Length - 1);
                    changed = true;
                }
            } while (changed && result.Length > 0);

            return result;
        }

        private static bool HasUnmatchedClosing(string text, char open, char close)
        {
            int openCount = 0;
            int closeCount = 0;
            foreach (char c in text)
            {
                if (c == open) openCount++;
                else if (c == close) closeCount++;
            }

            return closeCount > openCount;
        }
    }
}
