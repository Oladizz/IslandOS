using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace IslandOS.UI
{
    /// <summary>
    /// 3 user-selectable voice dictation trigger modes exposed in the Lola dropdown.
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
        LockScreen,
        TakeScreenshot,
        OpenScreenshotsFolder,
        IslandWindowControl,
        IslandSettingToggle,
        FocusTimerControl,
        TaskControl,
        DataGuardAppRule,
        ClipboardControl,
        ShelfControl,
        OptimizeMemory,
        Help,
        ActiveWindowAction,
        KeepAwakeControl,
        PickColor,
        LiveTextCopy
    }

    public sealed class VoiceIntent
    {
        public VoiceIntentKind Kind { get; init; }
        public string Target { get; init; } = "";
        public string Detail { get; init; } = "";
        public int? NumericValue { get; init; }
        public bool? BoolValue { get; init; }
        public string RawText { get; init; } = "";
        public bool IsMatched => Kind != VoiceIntentKind.None;

        public static VoiceIntent Match(
            VoiceIntentKind kind,
            string rawText,
            string target = "",
            int? numericValue = null,
            bool? boolValue = null,
            string detail = "") => new VoiceIntent
            {
                Kind = kind,
                Target = target ?? "",
                Detail = detail ?? "",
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
    /// Official Telegram TinyASR Apache 2.0 model URLs &amp; verified SHA-256 digests.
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
    /// Fast, 100% offline intent parser for Lola (IslandOS voice assistant).
    /// Safely parses spoken/typed commands into curated actions: screenshots, screen recording,
    /// full IslandOS controls &amp; settings, Data Guard allow/block rules, tasks, focus timer,
    /// clipboard/shelf, volume/brightness/media, Windows settings, websites, and apps.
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
                ["notifications"] = "ms-settings:notifications",
                ["colors"] = "ms-settings:colors",
                ["dark mode"] = "ms-settings:colors",
                ["themes"] = "ms-settings:themes",
                ["keyboard"] = "ms-settings:typing",
                ["mouse"] = "ms-settings:mousetouchpad",
                ["time"] = "ms-settings:dateandtime",
                ["date and time"] = "ms-settings:dateandtime",
                ["language"] = "ms-settings:regionlanguage",
                ["about"] = "ms-settings:about",
                ["about pc"] = "ms-settings:about",
                ["windows security"] = "ms-settings:windowsdefender",
                ["defender"] = "ms-settings:windowsdefender"
            };

        private static readonly Dictionary<string, string> KnownWebsites =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["youtube"] = "https://www.youtube.com",
                ["google"] = "https://www.google.com",
                ["github"] = "https://github.com",
                ["gmail"] = "https://mail.google.com",
                ["whatsapp web"] = "https://web.whatsapp.com",
                ["whatsapp"] = "https://web.whatsapp.com",
                ["chatgpt"] = "https://chatgpt.com",
                ["claude"] = "https://claude.ai",
                ["x"] = "https://x.com",
                ["twitter"] = "https://x.com",
                ["reddit"] = "https://www.reddit.com",
                ["netflix"] = "https://www.netflix.com",
                ["instagram"] = "https://www.instagram.com",
                ["facebook"] = "https://www.facebook.com",
                ["linkedin"] = "https://www.linkedin.com",
                ["tiktok"] = "https://www.tiktok.com",
                ["twitch"] = "https://www.twitch.tv",
                ["notion"] = "https://www.notion.so",
                ["figma"] = "https://www.figma.com",
                ["google docs"] = "https://docs.google.com",
                ["google drive"] = "https://drive.google.com",
                ["google maps"] = "https://maps.google.com",
                ["wikipedia"] = "https://www.wikipedia.org",
                ["stackoverflow"] = "https://stackoverflow.com",
                ["amazon"] = "https://www.amazon.com"
            };

        private static readonly Regex WakePrefixRegex = new Regex(
            @"^(?:hey\s+lola|hi\s+lola|ok\s+lola|yo\s+lola|lola|hey\s+island|hi\s+island|ok\s+island|island|hey\s+siri|assistant)[,\s]+",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex StandaloneWakeRegex = new Regex(
            @"^(?:hey\s+lola|hi\s+lola|ok\s+lola|yo\s+lola|lola|hey\s+island|hi\s+island|ok\s+island|island|hey\s+siri|assistant)[.!?,\s]*$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex NumberRegex = new Regex(@"\b(\d{1,3})\b", RegexOptions.Compiled);

        private static readonly string[] GuardRuleSuffixes =
        {
            " in data guard",
            " in guard",
            " on data guard",
            " from internet",
            " internet",
            " data"
        };

        public static bool HasWakePrefix(string text)
        {
            return !string.IsNullOrWhiteSpace(text) && WakePrefixRegex.IsMatch(text.Trim());
        }

        private static string StripGuardRuleSuffixes(string value)
        {
            string s = (value ?? "").Trim();
            foreach (string suffix in GuardRuleSuffixes)
            {
                if (s.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    s = s.Substring(0, s.Length - suffix.Length).Trim();
                }
            }
            return s;
        }

        private static bool? ParseOnOff(string lower)
        {
            if (lower.Contains(" off") || lower.StartsWith("off ") || lower.Contains("disable") || lower.Contains("stop "))
                return false;
            if (lower.Contains(" on") || lower.StartsWith("on ") || lower.Contains("enable") || lower.Contains("start "))
                return true;
            return null;
        }

        public static VoiceIntent Parse(string rawInput)
        {
            string raw = (rawInput ?? "").Trim();
            if (raw.Length == 0) return VoiceIntent.Unmatched(raw);

            if (StandaloneWakeRegex.IsMatch(raw))
                return VoiceIntent.Unmatched(raw);

            string clean = WakePrefixRegex.Replace(raw, "").Trim();
            clean = VoicePersonalizer.StripPolitePrefixes(clean);
            clean = clean.TrimEnd('.', '!', '?').Trim();
            if (clean.Length == 0) return VoiceIntent.Unmatched(raw);

            string lower = clean.ToLowerInvariant();

            // 1. Help
            if (lower == "help" || lower == "commands" || lower == "lola commands" ||
                lower == "what can you do" || lower == "list commands" || lower == "show commands")
            {
                return VoiceIntent.Match(VoiceIntentKind.Help, raw);
            }

            // 1b. Active-window context commands ("record this", "allow this", "block this")
            if (lower == "record this" || lower == "record this window" || lower == "record current window" ||
                lower == "record this app")
            {
                return VoiceIntent.Match(VoiceIntentKind.ActiveWindowAction, raw, target: "record");
            }
            if (lower == "allow this" || lower == "allow this app" || lower == "allow current app")
            {
                return VoiceIntent.Match(VoiceIntentKind.ActiveWindowAction, raw, target: "allow", boolValue: true);
            }
            if (lower == "block this" || lower == "block this app" || lower == "block current app")
            {
                return VoiceIntent.Match(VoiceIntentKind.ActiveWindowAction, raw, target: "block", boolValue: false);
            }
            if (lower == "pin this" || lower == "pin this window" || lower == "pin current window" ||
                lower == "pin active window" || lower == "pin this app" || lower == "keep this window on top" ||
                lower == "always on top")
            {
                return VoiceIntent.Match(VoiceIntentKind.ActiveWindowAction, raw, target: "pin", boolValue: true);
            }
            if (lower == "unpin this" || lower == "unpin this window" || lower == "unpin current window" ||
                lower == "unpin active window" || lower == "unpin this app")
            {
                return VoiceIntent.Match(VoiceIntentKind.ActiveWindowAction, raw, target: "unpin", boolValue: false);
            }
            if (lower == "unpin all" || lower == "unpin all windows")
            {
                return VoiceIntent.Match(VoiceIntentKind.ActiveWindowAction, raw, target: "unpin_all", boolValue: false);
            }

            // 1c. Keep Awake controls ("keep awake", "keep awake for 1 hour", "keep awake off", "allow sleep")
            if (lower == "keep awake off" || lower == "turn off keep awake" || lower == "disable keep awake" ||
                lower == "stop keep awake" || lower == "stay awake off" || lower == "turn off stay awake" ||
                lower == "allow sleep" || lower == "allow pc to sleep" || lower == "normal sleep")
            {
                return VoiceIntent.Match(VoiceIntentKind.KeepAwakeControl, raw, target: "off", boolValue: false);
            }
            if (lower.Contains("keep awake") || lower.Contains("stay awake") ||
                lower.Contains("keep pc awake") || lower.Contains("keep screen awake") ||
                lower.Contains("prevent sleep"))
            {
                bool? onOff = ParseOnOff(lower);
                if (onOff == false)
                {
                    return VoiceIntent.Match(VoiceIntentKind.KeepAwakeControl, raw, target: "off", boolValue: false);
                }

                int? durationMinutes = null;
                var m = NumberRegex.Match(lower);
                if (m.Success && int.TryParse(m.Groups[1].Value, out int amount) && amount > 0)
                {
                    bool isHours = lower.Contains("hour") || lower.Contains(" hr") || Regex.IsMatch(lower, @"\b\d+\s*h\b");
                    durationMinutes = isHours
                        ? Math.Clamp(amount * 60, 1, 720)
                        : Math.Clamp(amount, 1, 720);
                }

                return VoiceIntent.Match(VoiceIntentKind.KeepAwakeControl, raw, target: "on", numericValue: durationMinutes, boolValue: true);
            }

            // 2. Lock screen
            if (lower == "lock screen" || lower == "lock laptop" || lower == "lock pc" || lower == "lock my pc")
            {
                return VoiceIntent.Match(VoiceIntentKind.LockScreen, raw);
            }

            // 3. Screenshots
            if (lower == "open screenshots" || lower == "open screenshots folder" || lower == "show screenshots")
            {
                return VoiceIntent.Match(VoiceIntentKind.OpenScreenshotsFolder, raw);
            }
            if (lower == "take a screenshot" || lower == "take screenshot" || lower == "screenshot" ||
                lower == "screen shot" || lower == "capture screen" || lower == "capture my screen" ||
                lower == "snap screen" || lower == "grab screen" || lower == "take a screen shot")
            {
                return VoiceIntent.Match(VoiceIntentKind.TakeScreenshot, raw);
            }

            // 3b. Screen color picker / eyedropper
            if (lower == "pick color" || lower == "pick a color" || lower == "pick screen color" ||
                lower == "color picker" || lower == "colour picker" ||
                lower == "open color picker" || lower == "launch color picker" || lower == "start color picker" ||
                lower == "eyedropper" || lower == "eye dropper" ||
                lower == "open eyedropper" || lower == "open eye dropper" ||
                lower == "sample color" || lower == "sample pixel" || lower == "sample screen color" ||
                lower == "grab color" || lower == "grab a color" || lower == "get color" ||
                lower == "what color is this" || lower == "what colour is this")
            {
                return VoiceIntent.Match(VoiceIntentKind.PickColor, raw);
            }

            // 3c. iPhone-style Live Text (copy text from any image on screen)
            if (lower == "live text" || lower == "copy text from image" || lower == "copy text on image" ||
                lower == "copy text from screen" || lower == "copy text on screen" ||
                lower == "copy text" || lower == "extract text" || lower == "extract text from image" ||
                lower == "extract text from screen" || lower == "ocr" || lower == "scan text" ||
                lower == "read text on screen" || lower == "read text from image")
            {
                return VoiceIntent.Match(VoiceIntentKind.LiveTextCopy, raw);
            }

            // 4. Optimize RAM / Memory
            if (lower == "optimize ram" || lower == "free memory" || lower == "free ram" ||
                lower == "clean memory" || lower == "clean ram" || lower == "trim ram" || lower == "optimize memory")
            {
                return VoiceIntent.Match(VoiceIntentKind.OptimizeMemory, raw);
            }

            // 5. IslandOS window & position controls
            if (lower == "open island" || lower == "expand island" || lower == "show island")
                return VoiceIntent.Match(VoiceIntentKind.IslandWindowControl, raw, target: "expand");
            if (lower == "close island" || lower == "collapse island" || lower == "minimize island" || lower == "hide island")
                return VoiceIntent.Match(VoiceIntentKind.IslandWindowControl, raw, target: "collapse");
            if (lower == "lock position" || lower == "lock island" || lower == "lock island position")
                return VoiceIntent.Match(VoiceIntentKind.IslandWindowControl, raw, target: "lock_position");
            if (lower == "unlock position" || lower == "unlock island" || lower == "unlock island position")
                return VoiceIntent.Match(VoiceIntentKind.IslandWindowControl, raw, target: "unlock_position");
            if (lower == "reset position" || lower == "center island" || lower == "reset island position")
                return VoiceIntent.Match(VoiceIntentKind.IslandWindowControl, raw, target: "reset_position");

            // 6. Shell style (Top Line vs Bezel Notch vs Floating Pill)
            if (lower.Contains("top line") || lower.Contains("line mode") || lower == "use line")
            {
                return VoiceIntent.Match(VoiceIntentKind.SetShellStyle, raw, target: "TopEdgeLine");
            }
            if (lower.Contains("bezel notch") || lower.Contains("notch mode") || lower == "use notch")
            {
                return VoiceIntent.Match(VoiceIntentKind.SetShellStyle, raw, target: "TopBezelNotch");
            }
            if (lower.Contains("pill mode") || lower.Contains("floating pill") || lower == "use pill")
            {
                return VoiceIntent.Match(VoiceIntentKind.SetShellStyle, raw, target: "FloatingPill");
            }

            // 7. Focus UI / Compact Tabs mode
            if (lower.Contains("compact tabs") || lower.Contains("focus mode") || lower.Contains("minimal mode") ||
                lower.Contains("hide icons") || lower.Contains("show all icons"))
            {
                if (lower.Contains("off") || lower.Contains("disable") || lower.StartsWith("show all"))
                    return VoiceIntent.Match(VoiceIntentKind.SetFocusUiMode, raw, boolValue: false);
                if (lower.Contains("on") || lower.Contains("enable") || lower.StartsWith("hide"))
                    return VoiceIntent.Match(VoiceIntentKind.SetFocusUiMode, raw, boolValue: true);
            }

            // 8. IslandOS settings toggles
            if (lower.Contains("hover to switch tabs") || lower.Contains("hover tabs"))
            {
                var b = ParseOnOff(lower);
                if (b.HasValue) return VoiceIntent.Match(VoiceIntentKind.IslandSettingToggle, raw, target: "hover_tabs", boolValue: b.Value);
            }
            if (lower.Contains("click to expand"))
            {
                var b = ParseOnOff(lower);
                if (b.HasValue) return VoiceIntent.Match(VoiceIntentKind.IslandSettingToggle, raw, target: "click_expand", boolValue: b.Value);
            }
            if (lower.Contains("notification popups") || lower.StartsWith("notifications ") || lower.EndsWith(" notifications"))
            {
                var b = ParseOnOff(lower);
                if (b.HasValue) return VoiceIntent.Match(VoiceIntentKind.IslandSettingToggle, raw, target: "notifications", boolValue: b.Value);
            }
            if (lower.Contains("system huds") || lower.Contains("system hud"))
            {
                var b = ParseOnOff(lower);
                if (b.HasValue) return VoiceIntent.Match(VoiceIntentKind.IslandSettingToggle, raw, target: "system_huds", boolValue: b.Value);
            }
            if (lower.Contains("idle metrics"))
            {
                var b = ParseOnOff(lower);
                if (b.HasValue) return VoiceIntent.Match(VoiceIntentKind.IslandSettingToggle, raw, target: "idle_metrics", boolValue: b.Value);
            }
            if (lower.Contains("auto updates") || lower.Contains("auto update"))
            {
                var b = ParseOnOff(lower);
                if (b.HasValue) return VoiceIntent.Match(VoiceIntentKind.IslandSettingToggle, raw, target: "auto_updates", boolValue: b.Value);
            }
            if (lower.Contains("show in alt tab") || lower.Contains("alt tab") || lower.Contains("alt+tab"))
            {
                var b = ParseOnOff(lower);
                if (b.HasValue) return VoiceIntent.Match(VoiceIntentKind.IslandSettingToggle, raw, target: "alt_tab", boolValue: b.Value);
            }

            // 9. App updates
            if (lower == "check for updates" || lower == "check updates" || lower == "update islandos" || lower == "update app")
            {
                return VoiceIntent.Match(VoiceIntentKind.CheckForUpdates, raw);
            }

            // 10. Data Guard toggle & allow/block app rules
            if (lower.Contains("data guard"))
            {
                if (lower.Contains("off") || lower.Contains("disable") || lower.Contains("stop"))
                    return VoiceIntent.Match(VoiceIntentKind.DataGuardToggle, raw, boolValue: false);
                if (lower.Contains("on") || lower.Contains("enable") || lower.Contains("start"))
                    return VoiceIntent.Match(VoiceIntentKind.DataGuardToggle, raw, boolValue: true);
                if (lower.StartsWith("open ") || lower.StartsWith("show "))
                    return VoiceIntent.Match(VoiceIntentKind.OpenIslandTab, raw, target: "DataGuard");
            }
            if (lower == "guard on" || lower == "enable guard" || lower == "turn on guard")
                return VoiceIntent.Match(VoiceIntentKind.DataGuardToggle, raw, boolValue: true);
            if (lower == "guard off" || lower == "disable guard" || lower == "turn off guard")
                return VoiceIntent.Match(VoiceIntentKind.DataGuardToggle, raw, boolValue: false);

            foreach (string prefix in new[] { "allow " })
            {
                if (lower.StartsWith(prefix, StringComparison.Ordinal))
                {
                    string appName = StripGuardRuleSuffixes(clean.Substring(prefix.Length));
                    if (!string.IsNullOrWhiteSpace(appName))
                        return VoiceIntent.Match(VoiceIntentKind.DataGuardAppRule, raw, target: appName, boolValue: true);
                }
            }
            foreach (string prefix in new[] { "block ", "disallow ", "unallow " })
            {
                if (lower.StartsWith(prefix, StringComparison.Ordinal))
                {
                    string appName = StripGuardRuleSuffixes(clean.Substring(prefix.Length));
                    if (!string.IsNullOrWhiteSpace(appName))
                        return VoiceIntent.Match(VoiceIntentKind.DataGuardAppRule, raw, target: appName, boolValue: false);
                }
            }

            // 11. Screen Recorder voice commands + voice noise cancellation
            if (lower == "take a screen record" || lower == "take a screen recording" ||
                lower == "screen record" || lower == "start screen record" ||
                lower == "start screen recording" || lower == "start recording" ||
                lower == "record screen" || lower == "record my screen" ||
                lower == "capture screen video")
                return VoiceIntent.Match(VoiceIntentKind.RecorderCommand, raw, target: "start");
            if (lower == "record window" || lower == "record active window" || lower == "screen record window")
                return VoiceIntent.Match(VoiceIntentKind.RecorderCommand, raw, target: "start window");
            if (lower == "stop recording" || lower == "stop screen record" || lower == "stop screen recording" ||
                lower == "end recording" || lower == "finish recording")
                return VoiceIntent.Match(VoiceIntentKind.RecorderCommand, raw, target: "stop");
            if (lower == "pause recording" || lower == "pause screen record" || lower == "pause screen recording")
                return VoiceIntent.Match(VoiceIntentKind.RecorderCommand, raw, target: "pause");
            if (lower == "resume recording" || lower == "resume screen record" || lower == "continue recording")
                return VoiceIntent.Match(VoiceIntentKind.RecorderCommand, raw, target: "resume");
            if (lower == "system audio only" || lower == "record system audio only")
                return VoiceIntent.Match(VoiceIntentKind.RecorderCommand, raw, target: "system only");
            if (lower == "mic only" || lower == "record mic only")
                return VoiceIntent.Match(VoiceIntentKind.RecorderCommand, raw, target: "mic only");
            if (lower == "both audio" || lower == "record both audio")
                return VoiceIntent.Match(VoiceIntentKind.RecorderCommand, raw, target: "both");
            if (lower == "silent recording" || lower == "record silent")
                return VoiceIntent.Match(VoiceIntentKind.RecorderCommand, raw, target: "silent");
            if (lower == "mute recording mic" || lower == "recording mic off")
                return VoiceIntent.Match(VoiceIntentKind.RecorderCommand, raw, target: "mic off");
            if (lower == "unmute recording mic" || lower == "recording mic on")
                return VoiceIntent.Match(VoiceIntentKind.RecorderCommand, raw, target: "mic on");
            if (lower == "test mic" || lower == "test noise cancellation" || lower == "test nc")
                return VoiceIntent.Match(VoiceIntentKind.RecorderCommand, raw, target: "test nc");
            if (lower == "open recordings" || lower == "open recordings folder" || lower == "show recordings")
                return VoiceIntent.Match(VoiceIntentKind.RecorderCommand, raw, target: "folder");

            if (lower.Contains("noise cancel"))
            {
                bool enableNc = !lower.Contains("off") && !lower.Contains("disable");
                if (lower.Contains("voice ") || lower.Contains("lola ") || lower.Contains("assistant "))
                    return VoiceIntent.Match(VoiceIntentKind.IslandSettingToggle, raw, target: "voice_nc", boolValue: enableNc);
                return VoiceIntent.Match(VoiceIntentKind.RecorderCommand, raw, target: enableNc ? "nc on" : "nc off");
            }
            if (lower.Contains("caption"))
                return VoiceIntent.Match(VoiceIntentKind.RecorderCommand, raw, target: lower.Contains("off") ? "captions off" : "captions on");
            if (lower == "turn on camera" || lower == "open camera bubble" || lower == "camera on")
                return VoiceIntent.Match(VoiceIntentKind.RecorderCommand, raw, target: "cam on");
            if (lower == "turn off camera" || lower == "close camera bubble" || lower == "camera off")
                return VoiceIntent.Match(VoiceIntentKind.RecorderCommand, raw, target: "cam off");

            // 12. Clipboard & Shelf controls
            if (lower == "clear clipboard" || lower == "clear clipboard history" || lower == "empty clipboard")
                return VoiceIntent.Match(VoiceIntentKind.ClipboardControl, raw, target: "clear");
            if (lower == "clear shelf" || lower == "empty shelf")
                return VoiceIntent.Match(VoiceIntentKind.ShelfControl, raw, target: "clear");

            // 13. Volume / Brightness / Mic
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

            // 14. Media controls
            if (lower == "play" || lower == "play music" || lower == "resume music")
                return VoiceIntent.Match(VoiceIntentKind.MediaCommand, raw, target: "play");
            if (lower == "pause" || lower == "pause music" || lower == "stop music")
                return VoiceIntent.Match(VoiceIntentKind.MediaCommand, raw, target: "pause");
            if (lower == "next" || lower == "next song" || lower == "next track" || lower == "skip song")
                return VoiceIntent.Match(VoiceIntentKind.MediaCommand, raw, target: "next");
            if (lower == "previous" || lower == "previous song" || lower == "previous track" || lower == "last song")
                return VoiceIntent.Match(VoiceIntentKind.MediaCommand, raw, target: "prev");

            // 15. Tasks controls
            if (lower == "clear completed tasks" || lower == "delete completed tasks" || lower == "remove completed tasks")
                return VoiceIntent.Match(VoiceIntentKind.TaskControl, raw, target: "clear_completed");
            if (lower == "how many tasks" || lower == "task count" || lower == "my tasks")
                return VoiceIntent.Match(VoiceIntentKind.TaskControl, raw, target: "count");
            if (lower == "complete task" || lower == "finish task" || lower == "mark task done")
                return VoiceIntent.Match(VoiceIntentKind.TaskControl, raw, target: "complete");
            foreach (string prefix in new[] { "complete task ", "finish task ", "check off " })
            {
                if (lower.StartsWith(prefix, StringComparison.Ordinal))
                {
                    string name = clean.Substring(prefix.Length).Trim();
                    return VoiceIntent.Match(VoiceIntentKind.TaskControl, raw, target: "complete", detail: name);
                }
            }
            if (lower == "delete last task" || lower == "remove last task")
                return VoiceIntent.Match(VoiceIntentKind.TaskControl, raw, target: "delete");
            foreach (string prefix in new[] { "delete task ", "remove task " })
            {
                if (lower.StartsWith(prefix, StringComparison.Ordinal))
                {
                    string name = clean.Substring(prefix.Length).Trim();
                    return VoiceIntent.Match(VoiceIntentKind.TaskControl, raw, target: "delete", detail: name);
                }
            }
            foreach (string prefix in new[] { "add task ", "new task ", "create task ", "remind me to ", "todo " })
            {
                if (lower.StartsWith(prefix, StringComparison.Ordinal))
                {
                    string title = clean.Substring(prefix.Length).Trim();
                    if (!string.IsNullOrWhiteSpace(title))
                        return VoiceIntent.Match(VoiceIntentKind.AddTask, raw, target: title);
                }
            }

            // 16. Focus / Pomodoro controls
            if (lower == "pause timer" || lower == "pause focus" || lower == "pause countdown")
                return VoiceIntent.Match(VoiceIntentKind.FocusTimerControl, raw, target: "pause");
            if (lower == "resume timer" || lower == "resume focus" || lower == "continue timer")
                return VoiceIntent.Match(VoiceIntentKind.FocusTimerControl, raw, target: "resume");
            if (lower == "reset timer" || lower == "reset focus" || lower == "stop timer" || lower == "stop focus")
                return VoiceIntent.Match(VoiceIntentKind.FocusTimerControl, raw, target: "reset");
            if (lower == "skip timer" || lower == "skip focus" || lower == "skip break" || lower == "next phase")
                return VoiceIntent.Match(VoiceIntentKind.FocusTimerControl, raw, target: "skip");
            if (lower.StartsWith("start break") || lower.StartsWith("take a break") || lower.StartsWith("break for "))
            {
                var m = NumberRegex.Match(lower);
                int? mins = m.Success && int.TryParse(m.Groups[1].Value, out int parsed)
                    ? Math.Clamp(parsed, 1, 60)
                    : null;
                return VoiceIntent.Match(VoiceIntentKind.FocusTimerControl, raw, target: "break", numericValue: mins);
            }
            if ((lower.StartsWith("add ") && lower.Contains("minute")) ||
                (lower.StartsWith("extend timer") && lower.Contains("min")))
            {
                var m = NumberRegex.Match(lower);
                if (m.Success && int.TryParse(m.Groups[1].Value, out int parsed))
                    return VoiceIntent.Match(VoiceIntentKind.FocusTimerControl, raw, target: "extend", numericValue: Math.Clamp(parsed, 1, 120));
            }
            if (lower.StartsWith("start focus") || lower.StartsWith("focus for ") ||
                lower.StartsWith("start timer") || lower.StartsWith("set timer ") || lower.StartsWith("pomodoro"))
            {
                var m = NumberRegex.Match(lower);
                int mins = m.Success && int.TryParse(m.Groups[1].Value, out int parsed)
                    ? Math.Clamp(parsed, 1, 240)
                    : 25;
                return VoiceIntent.Match(VoiceIntentKind.StartFocusTimer, raw, numericValue: mins);
            }

            // 17. Web search ("search ...", "google ...")
            if (lower.StartsWith("search for "))
                return VoiceIntent.Match(VoiceIntentKind.WebSearch, raw, target: clean.Substring("search for ".Length).Trim());
            if (lower.StartsWith("search "))
                return VoiceIntent.Match(VoiceIntentKind.WebSearch, raw, target: clean.Substring("search ".Length).Trim());
            if (lower.StartsWith("google "))
                return VoiceIntent.Match(VoiceIntentKind.WebSearch, raw, target: clean.Substring("google ".Length).Trim());

            // 18. Open / Launch / Go to <IslandOS tab | settings | link | Windows app>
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
                if (targetLower == "data guard" || targetLower == "guard")
                    return VoiceIntent.Match(VoiceIntentKind.OpenIslandTab, raw, target: "DataGuard");
                if (targetLower == "voice" || targetLower == "lola" || targetLower == "assistant")
                    return VoiceIntent.Match(VoiceIntentKind.OpenIslandTab, raw, target: "Voice");
                if (targetLower == "system" || targetLower == "system metrics" || targetLower == "metrics" || targetLower == "cpu" || targetLower == "ram")
                    return VoiceIntent.Match(VoiceIntentKind.OpenIslandTab, raw, target: "System");
                if (targetLower == "focus" || targetLower == "focus timer" || targetLower == "pomodoro" || targetLower == "countdown")
                    return VoiceIntent.Match(VoiceIntentKind.OpenIslandTab, raw, target: "Pomodoro");
                if (targetLower == "music tab")
                    return VoiceIntent.Match(VoiceIntentKind.OpenIslandTab, raw, target: "Media");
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
