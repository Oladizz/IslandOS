using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace IslandOS.UI
{
    /// <summary>
    /// 3 user-selectable voice dictation trigger modes exposed in the Voice dropdown.
    /// </summary>
    public enum VoiceTriggerMode
    {
        /// <summary>Only listen when the user presses Ctrl+Shift+Space or clicks Dictate.</summary>
        HotkeyOnly = 0,
        /// <summary>Show a quiet tap-to-speak mic button in the pill whenever a text field is focused.</summary>
        SmartPillPrompt = 1,
        /// <summary>Automatically start listening when a non-password text field is focused, stopping on silence.</summary>
        AutoListenOnFocus = 2
    }

    public enum VoiceIntentKind
    {
        None = 0,
        OpenApp,
        OpenUrl,
        WebSearch,
        OpenWindowsSetting,
        SetVolume,
        AdjustVolume,
        SetMute,
        SetBrightness,
        AdjustBrightness,
        SetMicMute,
        MediaCommand,
        RecorderCommand,
        DataGuardToggle,
        AddTask,
        StartFocusTimer,
        SetShellStyle,
        SetFocusUiMode,
        OpenIslandTab,
        CheckForUpdates,
        LockScreen
    }

    public sealed class VoiceIntent
    {
        public VoiceIntentKind Kind { get; init; }
        public string Target { get; init; } = "";
        public int? NumericValue { get; init; }
        public bool? BoolValue { get; init; }
        public string RawText { get; init; } = "";
        public bool IsMatched => Kind != VoiceIntentKind.None;

        public static VoiceIntent Match(
            VoiceIntentKind kind,
            string rawText,
            string target = "",
            int? numericValue = null,
            bool? boolValue = null) => new VoiceIntent
            {
                Kind = kind,
                Target = target ?? "",
                NumericValue = numericValue,
                BoolValue = boolValue,
                RawText = rawText ?? ""
            };

        public static VoiceIntent Unmatched(string rawText) => new VoiceIntent
        {
            Kind = VoiceIntentKind.None,
            RawText = rawText ?? ""
        };
    }

    /// <summary>
    /// Official Telegram TinyASR Apache 2.0 model URLs & verified SHA-256 digests.
    /// </summary>
    public static class TinyAsrModelCatalog
    {
        public const string DefaultLanguageCode = "en";
        public const string EnglishPackFileName = "en-es-it-pt.tzf";
        public const string EnglishPackGzipUrl = "https://huggingface.co/TelegramMessenger/TinyASR/resolve/main/models/en-es-it-pt.tzf.gz";
        public const string EnglishPackGzipSha256 = "7f2dcfcf16abd076769291aff538afa48ae08697c1ec69b90c7b9896f28b2e20";

        public const string VadFileName = "silero_vad.onnx";
        public const string VadGzipUrl = "https://huggingface.co/TelegramMessenger/TinyASR/resolve/main/models/silero_vad.onnx.gz";
        public const string VadGzipSha256 = "4f4fd094f7d05a852d037c5c190c91fd2c0b87047f4f788da63ad7322e7fbc13";

        public const long MaxModelGzipBytes = 80L * 1024 * 1024;
    }

    /// <summary>
    /// Fast, 100% offline Siri-like intent parser for IslandOS Voice Assistant.
    /// Safely parses spoken/typed commands into curated actions (open apps, open links,
    /// open Windows ms-settings pages, adjust volume/brightness, control IslandOS modules).
    /// </summary>
    public static class VoiceIntentParser
    {
        private static readonly Dictionary<string, string> WindowsSettingsMap =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["settings"] = "ms-settings:",
                ["windows settings"] = "ms-settings:",
                ["wifi"] = "ms-settings:network-wifi",
                ["wi-fi"] = "ms-settings:network-wifi",
                ["wifi settings"] = "ms-settings:network-wifi",
                ["network"] = "ms-settings:network-status",
                ["network settings"] = "ms-settings:network-status",
                ["data usage"] = "ms-settings:datausage",
                ["bluetooth"] = "ms-settings:bluetooth",
                ["bluetooth settings"] = "ms-settings:bluetooth",
                ["sound"] = "ms-settings:sound",
                ["sound settings"] = "ms-settings:sound",
                ["audio settings"] = "ms-settings:sound",
                ["microphone settings"] = "ms-settings:privacy-microphone",
                ["camera settings"] = "ms-settings:privacy-webcam",
                ["display"] = "ms-settings:display",
                ["display settings"] = "ms-settings:display",
                ["battery"] = "ms-settings:batterysaver",
                ["battery settings"] = "ms-settings:batterysaver",
                ["power"] = "ms-settings:powersleep",
                ["power settings"] = "ms-settings:powersleep",
                ["privacy"] = "ms-settings:privacy",
                ["privacy settings"] = "ms-settings:privacy",
                ["apps"] = "ms-settings:appsfeatures",
                ["installed apps"] = "ms-settings:appsfeatures",
                ["startup"] = "ms-settings:startupapps",
                ["startup apps"] = "ms-settings:startupapps",
                ["update"] = "ms-settings:windowsupdate",
                ["windows update"] = "ms-settings:windowsupdate",
                ["updates"] = "ms-settings:windowsupdate",
                ["storage"] = "ms-settings:storagesense",
                ["personalization"] = "ms-settings:personalization",
                ["wallpaper"] = "ms-settings:personalization-background",
                ["notifications"] = "ms-settings:notifications"
            };

        private static readonly Dictionary<string, string> KnownWebsites =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["youtube"] = "https://www.youtube.com",
                ["google"] = "https://www.google.com",
                ["github"] = "https://github.com",
                ["gmail"] = "https://mail.google.com",
                ["whatsapp web"] = "https://web.whatsapp.com",
                ["chatgpt"] = "https://chatgpt.com",
                ["claude"] = "https://claude.ai",
                ["x"] = "https://x.com",
                ["twitter"] = "https://x.com",
                ["reddit"] = "https://www.reddit.com",
                ["netflix"] = "https://www.netflix.com"
            };

        private static readonly Regex WakePrefixRegex = new Regex(
            @"^(?:hey\s+island|hi\s+island|ok\s+island|island|hey\s+siri|assistant)[,\s]+",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex NumberRegex = new Regex(@"\b(\d{1,3})\b", RegexOptions.Compiled);

        public static bool HasWakePrefix(string text)
        {
            return !string.IsNullOrWhiteSpace(text) && WakePrefixRegex.IsMatch(text.Trim());
        }

        public static VoiceIntent Parse(string rawInput)
        {
            string raw = (rawInput ?? "").Trim();
            if (raw.Length == 0) return VoiceIntent.Unmatched(raw);

            string clean = WakePrefixRegex.Replace(raw, "").Trim();
            clean = clean.TrimEnd('.', '!', '?').Trim();
            if (clean.Length == 0) return VoiceIntent.Unmatched(raw);

            string lower = clean.ToLowerInvariant();

            // 1. Lock screen
            if (lower == "lock screen" || lower == "lock laptop" || lower == "lock pc" || lower == "lock my pc")
            {
                return VoiceIntent.Match(VoiceIntentKind.LockScreen, raw);
            }

            // 2. Shell style (Top Line vs Floating Pill)
            if (lower.Contains("top line") || lower.Contains("line mode") || lower == "use line")
            {
                return VoiceIntent.Match(VoiceIntentKind.SetShellStyle, raw, target: "TopEdgeLine");
            }
            if (lower.Contains("pill mode") || lower.Contains("floating pill") || lower == "use pill")
            {
                return VoiceIntent.Match(VoiceIntentKind.SetShellStyle, raw, target: "FloatingPill");
            }

            // 3. Focus UI mode
            if ((lower.Contains("focus mode") || lower.Contains("minimal mode") || lower.Contains("hide icons")) &&
                (lower.Contains("on") || lower.Contains("enable") || lower.StartsWith("hide")))
            {
                return VoiceIntent.Match(VoiceIntentKind.SetFocusUiMode, raw, boolValue: true);
            }
            if ((lower.Contains("focus mode") || lower.Contains("minimal mode") || lower.Contains("show all icons")) &&
                (lower.Contains("off") || lower.Contains("disable") || lower.StartsWith("show")))
            {
                return VoiceIntent.Match(VoiceIntentKind.SetFocusUiMode, raw, boolValue: false);
            }

            // 4. App updates
            if (lower == "check for updates" || lower == "check updates" || lower == "update islandos" || lower == "update app")
            {
                return VoiceIntent.Match(VoiceIntentKind.CheckForUpdates, raw);
            }

            // 5. Data Guard toggle
            if (lower.Contains("data guard"))
            {
                if (lower.Contains("off") || lower.Contains("disable") || lower.Contains("stop"))
                    return VoiceIntent.Match(VoiceIntentKind.DataGuardToggle, raw, boolValue: false);
                if (lower.Contains("on") || lower.Contains("enable") || lower.Contains("start"))
                    return VoiceIntent.Match(VoiceIntentKind.DataGuardToggle, raw, boolValue: true);
                if (lower.StartsWith("open ") || lower.StartsWith("show "))
                    return VoiceIntent.Match(VoiceIntentKind.OpenIslandTab, raw, target: "DataGuard");
            }

            // 6. Screen Recorder voice commands
            if (lower == "start recording" || lower == "record screen" || lower == "start screen recording")
                return VoiceIntent.Match(VoiceIntentKind.RecorderCommand, raw, target: "start");
            if (lower == "stop recording" || lower == "end recording")
                return VoiceIntent.Match(VoiceIntentKind.RecorderCommand, raw, target: "stop");
            if (lower == "pause recording")
                return VoiceIntent.Match(VoiceIntentKind.RecorderCommand, raw, target: "pause");
            if (lower == "resume recording")
                return VoiceIntent.Match(VoiceIntentKind.RecorderCommand, raw, target: "resume");
            if (lower.Contains("noise cancel"))
                return VoiceIntent.Match(VoiceIntentKind.RecorderCommand, raw, target: lower.Contains("off") ? "nc off" : "nc on");
            if (lower.Contains("caption"))
                return VoiceIntent.Match(VoiceIntentKind.RecorderCommand, raw, target: lower.Contains("off") ? "captions off" : "captions on");
            if (lower == "turn on camera" || lower == "open camera bubble" || lower == "camera on")
                return VoiceIntent.Match(VoiceIntentKind.RecorderCommand, raw, target: "cam on");
            if (lower == "turn off camera" || lower == "close camera bubble" || lower == "camera off")
                return VoiceIntent.Match(VoiceIntentKind.RecorderCommand, raw, target: "cam off");

            // 7. Volume / Brightness / Mic
            if (lower == "mute" || lower == "mute volume" || lower == "mute sound")
                return VoiceIntent.Match(VoiceIntentKind.SetMute, raw, boolValue: true);
            if (lower == "unmute" || lower == "unmute volume" || lower == "unmute sound")
                return VoiceIntent.Match(VoiceIntentKind.SetMute, raw, boolValue: false);
            if (lower == "mute mic" || lower == "mute microphone")
                return VoiceIntent.Match(VoiceIntentKind.SetMicMute, raw, boolValue: true);
            if (lower == "unmute mic" || lower == "unmute microphone")
                return VoiceIntent.Match(VoiceIntentKind.SetMicMute, raw, boolValue: false);

            if (lower.Contains("volume"))
            {
                var m = NumberRegex.Match(lower);
                if (m.Success && int.TryParse(m.Groups[1].Value, out int pct))
                    return VoiceIntent.Match(VoiceIntentKind.SetVolume, raw, numericValue: Math.Clamp(pct, 0, 100));
                if (lower.Contains("up") || lower.Contains("increase") || lower.Contains("louder"))
                    return VoiceIntent.Match(VoiceIntentKind.AdjustVolume, raw, numericValue: 12);
                if (lower.Contains("down") || lower.Contains("decrease") || lower.Contains("quieter") || lower.Contains("lower"))
                    return VoiceIntent.Match(VoiceIntentKind.AdjustVolume, raw, numericValue: -12);
            }

            if (lower.Contains("brightness"))
            {
                var m = NumberRegex.Match(lower);
                if (m.Success && int.TryParse(m.Groups[1].Value, out int pct))
                    return VoiceIntent.Match(VoiceIntentKind.SetBrightness, raw, numericValue: Math.Clamp(pct, 5, 100));
                if (lower.Contains("up") || lower.Contains("increase") || lower.Contains("brighter"))
                    return VoiceIntent.Match(VoiceIntentKind.AdjustBrightness, raw, numericValue: 15);
                if (lower.Contains("down") || lower.Contains("decrease") || lower.Contains("dim") || lower.Contains("lower"))
                    return VoiceIntent.Match(VoiceIntentKind.AdjustBrightness, raw, numericValue: -15);
            }

            // 8. Media controls
            if (lower == "play" || lower == "play music" || lower == "resume music")
                return VoiceIntent.Match(VoiceIntentKind.MediaCommand, raw, target: "play");
            if (lower == "pause" || lower == "pause music" || lower == "stop music")
                return VoiceIntent.Match(VoiceIntentKind.MediaCommand, raw, target: "pause");
            if (lower == "next" || lower == "next song" || lower == "next track" || lower == "skip song")
                return VoiceIntent.Match(VoiceIntentKind.MediaCommand, raw, target: "next");
            if (lower == "previous" || lower == "previous song" || lower == "previous track" || lower == "last song")
                return VoiceIntent.Match(VoiceIntentKind.MediaCommand, raw, target: "prev");

            // 9. Add task / Focus timer
            if (lower.StartsWith("add task ") || lower.StartsWith("remind me to "))
            {
                string title = lower.StartsWith("add task ")
                    ? clean.Substring("add task ".Length).Trim()
                    : clean.Substring("remind me to ".Length).Trim();
                if (!string.IsNullOrWhiteSpace(title))
                    return VoiceIntent.Match(VoiceIntentKind.AddTask, raw, target: title);
            }
            if (lower.StartsWith("start focus") || lower.StartsWith("start timer") || lower.StartsWith("pomodoro"))
            {
                var m = NumberRegex.Match(lower);
                int mins = m.Success && int.TryParse(m.Groups[1].Value, out int parsed)
                    ? Math.Clamp(parsed, 1, 240)
                    : 25;
                return VoiceIntent.Match(VoiceIntentKind.StartFocusTimer, raw, numericValue: mins);
            }

            // 10. Web search ("search ...", "google ...")
            if (lower.StartsWith("search for "))
                return VoiceIntent.Match(VoiceIntentKind.WebSearch, raw, target: clean.Substring("search for ".Length).Trim());
            if (lower.StartsWith("search "))
                return VoiceIntent.Match(VoiceIntentKind.WebSearch, raw, target: clean.Substring("search ".Length).Trim());
            if (lower.StartsWith("google "))
                return VoiceIntent.Match(VoiceIntentKind.WebSearch, raw, target: clean.Substring("google ".Length).Trim());

            // 11. Open / Launch / Go to <settings | link | IslandOS tab | Windows app>
            string openTarget = null;
            foreach (string prefix in new[] { "open ", "launch ", "start ", "go to ", "show " })
            {
                if (lower.StartsWith(prefix, StringComparison.Ordinal))
                {
                    openTarget = clean.Substring(prefix.Length).Trim();
                    break;
                }
            }

            if (!string.IsNullOrWhiteSpace(openTarget))
            {
                string targetLower = openTarget.ToLowerInvariant();

                // IslandOS tabs
                if (targetLower == "island settings" || targetLower == "islandos settings")
                    return VoiceIntent.Match(VoiceIntentKind.OpenIslandTab, raw, target: "Settings");
                if (targetLower == "wifi usage" || targetLower == "wi-fi usage" || targetLower == "data usage tab")
                    return VoiceIntent.Match(VoiceIntentKind.OpenIslandTab, raw, target: "WifiUsage");
                if (targetLower == "recorder" || targetLower == "screen recorder")
                    return VoiceIntent.Match(VoiceIntentKind.OpenIslandTab, raw, target: "Record");
                if (targetLower == "tasks" || targetLower == "clipboard" || targetLower == "calendar" || targetLower == "shelf" || targetLower == "media")
                    return VoiceIntent.Match(VoiceIntentKind.OpenIslandTab, raw, target: char.ToUpperInvariant(targetLower[0]) + targetLower.Substring(1));

                // Windows ms-settings pages
                if (WindowsSettingsMap.TryGetValue(targetLower, out string msUri))
                {
                    return VoiceIntent.Match(VoiceIntentKind.OpenWindowsSetting, raw, target: msUri);
                }

                // Known websites
                if (KnownWebsites.TryGetValue(targetLower, out string knownUrl))
                {
                    return VoiceIntent.Match(VoiceIntentKind.OpenUrl, raw, target: knownUrl);
                }

                // Direct URL / domain (e.g. "youtube.com", "https://example.org")
                if (TryNormalizeSafeHttpUrl(openTarget, out string safeUrl))
                {
                    return VoiceIntent.Match(VoiceIntentKind.OpenUrl, raw, target: safeUrl);
                }

                // Otherwise resolve and launch Windows app
                return VoiceIntent.Match(VoiceIntentKind.OpenApp, raw, target: openTarget);
            }

            return VoiceIntent.Unmatched(raw);
        }

        public static bool TryNormalizeSafeHttpUrl(string input, out string normalizedUrl)
        {
            normalizedUrl = "";
            if (string.IsNullOrWhiteSpace(input)) return false;
            string s = input.Trim();
            if (s.Contains(' ')) return false;

            if (s.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                s.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            {
                if (Uri.TryCreate(s, UriKind.Absolute, out var uri) &&
                    (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) &&
                    !string.IsNullOrWhiteSpace(uri.Host) &&
                    uri.Host.Contains('.'))
                {
                    normalizedUrl = uri.AbsoluteUri;
                    return true;
                }
                return false;
            }

            // Bare domain like "github.com" or "docs.python.org/3"
            if (s.Contains('.') && !s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                string withHttps = "https://" + s;
                if (Uri.TryCreate(withHttps, UriKind.Absolute, out var uri) &&
                    !string.IsNullOrWhiteSpace(uri.Host) &&
                    uri.Host.Contains('.') &&
                    uri.Host.Length >= 4)
                {
                    normalizedUrl = uri.AbsoluteUri;
                    return true;
                }
            }

            return false;
        }
    }
}
