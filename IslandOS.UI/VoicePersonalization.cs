using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace IslandOS.UI
{
    public sealed class VoiceMacro
    {
        public string Name { get; set; } = "";
        public List<string> Commands { get; set; } = new List<string>();
        public bool IsBuiltIn { get; set; }
    }

    public sealed class VoiceLearnedEntry
    {
        public string Heard { get; set; } = "";
        public string Intended { get; set; } = "";
        public bool IsAlias { get; set; }
    }

    public sealed class VoiceProfile
    {
        public Dictionary<string, string> Corrections { get; set; } =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, string> Aliases { get; set; } =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public List<VoiceMacro> Macros { get; set; } = new List<VoiceMacro>();

        public Dictionary<string, int> LearnedWords { get; set; } =
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        public int SilenceTimeoutMs { get; set; } = 1800;
        public float VadSpeechThreshold { get; set; } = 0.15f;

        public static VoiceProfile CreateDefault()
        {
            return new VoiceProfile
            {
                Corrections = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                Aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                Macros = new List<VoiceMacro>
                {
                    new VoiceMacro
                    {
                        Name = "study mode",
                        IsBuiltIn = true,
                        Commands = new List<string> { "data guard on", "start focus 25", "volume 30" }
                    },
                    new VoiceMacro
                    {
                        Name = "recording mode",
                        IsBuiltIn = true,
                        Commands = new List<string> { "open recorder", "noise cancel on", "captions on" }
                    }
                },
                LearnedWords = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase),
                SilenceTimeoutMs = 1800,
                VadSpeechThreshold = 0.15f
            };
        }
    }

    public sealed class VoiceFuzzyMatch
    {
        public string CanonicalCommand { get; init; } = "";
        public double Similarity { get; init; }
        public VoiceIntent Intent { get; init; }
        public bool NeedsConfirmation { get; init; }
    }

    /// <summary>
    /// Cross-platform personalization layer for Lola:
    /// - Post-transcription word/phrase corrections (learned from the user, never mutates base model)
    /// - Custom voice aliases &amp; multi-step macros
    /// - Fuzzy + phonetic command matching with confidence guardrails
    /// - Hotwords export ready for sherpa-onnx contextual biasing
    /// </summary>
    public static class VoicePersonalizer
    {
        public const double AutoExecuteThreshold = 0.78;
        public const double SuggestThreshold = 0.62;

        private static readonly string[] CanonicalCommands =
        {
            "take a screenshot",
            "open screenshots folder",
            "take a screen record",
            "start recording",
            "stop recording",
            "pause recording",
            "resume recording",
            "record this",
            "allow this",
            "block this",
            "system audio only",
            "mic only",
            "both audio",
            "silent recording",
            "test noise cancellation",
            "expand island",
            "collapse island",
            "lock position",
            "unlock position",
            "reset position",
            "optimize ram",
            "data guard on",
            "data guard off",
            "open guard",
            "open chrome",
            "open settings",
            "open wifi settings",
            "open bluetooth settings",
            "open recorder",
            "open tasks",
            "open clipboard",
            "open calendar",
            "open shelf",
            "open focus",
            "open lola",
            "open system",
            "start focus 25",
            "pause timer",
            "resume timer",
            "reset timer",
            "skip timer",
            "start break 5",
            "clear completed tasks",
            "clear clipboard",
            "clear shelf",
            "lock screen",
            "check for updates",
            "top line",
            "floating pill",
            "compact tabs on",
            "compact tabs off",
            "voice noise cancel on",
            "voice noise cancel off",
            "mute",
            "unmute",
            "mute mic",
            "unmute mic",
            "help"
        };

        private static readonly Regex FillerPrefixRegex = new Regex(
            @"^(?:please|can\s+you|could\s+you|would\s+you|will\s+you|just|go\s+ahead\s+and)\s+",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex MultiSpaceRegex = new Regex(@"\s+", RegexOptions.Compiled);

        public static string StripPolitePrefixes(string text)
        {
            string s = (text ?? "").Trim();
            while (true)
            {
                string next = FillerPrefixRegex.Replace(s, "").Trim();
                if (next.Length == s.Length) return s;
                s = next;
            }
        }

        public static string ApplyCorrections(string rawText, VoiceProfile profile)
        {
            if (string.IsNullOrWhiteSpace(rawText) || profile?.Corrections == null || profile.Corrections.Count == 0)
            {
                return rawText ?? "";
            }

            string result = rawText;
            // Apply longer phrases first so multi-word corrections win over single-word entries
            var ordered = profile.Corrections
                .Where(kv => !string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                .OrderByDescending(kv => kv.Key.Length);

            foreach (var kv in ordered)
            {
                string pattern = $@"(?<![A-Za-z0-9]){Regex.Escape(kv.Key.Trim())}(?![A-Za-z0-9])";
                result = Regex.Replace(result, pattern, kv.Value.Trim(), RegexOptions.IgnoreCase);
            }

            return result;
        }

        public static bool TryResolveMacro(string text, VoiceProfile profile, out VoiceMacro macro)
        {
            macro = null;
            if (string.IsNullOrWhiteSpace(text) || profile?.Macros == null || profile.Macros.Count == 0)
            {
                return false;
            }

            string key = NormalizeKey(StripPolitePrefixes(text));
            foreach (var m in profile.Macros)
            {
                if (m != null && !string.IsNullOrWhiteSpace(m.Name) &&
                    string.Equals(NormalizeKey(m.Name), key, StringComparison.OrdinalIgnoreCase))
                {
                    macro = m;
                    return true;
                }
            }

            return false;
        }

        public static bool TryResolveAlias(string text, VoiceProfile profile, out string expandedCommand)
        {
            expandedCommand = "";
            if (string.IsNullOrWhiteSpace(text) || profile?.Aliases == null || profile.Aliases.Count == 0)
            {
                return false;
            }

            string key = NormalizeKey(StripPolitePrefixes(text));
            foreach (var kv in profile.Aliases)
            {
                if (string.Equals(NormalizeKey(kv.Key), key, StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(kv.Value))
                {
                    expandedCommand = kv.Value.Trim();
                    return true;
                }
            }

            return false;
        }

        public static bool IsDestructiveIntent(VoiceIntent intent)
        {
            if (intent == null) return false;
            return intent.Kind switch
            {
                VoiceIntentKind.LockScreen => true,
                VoiceIntentKind.ClipboardControl => string.Equals(intent.Target, "clear", StringComparison.OrdinalIgnoreCase),
                VoiceIntentKind.ShelfControl => string.Equals(intent.Target, "clear", StringComparison.OrdinalIgnoreCase),
                VoiceIntentKind.TaskControl => string.Equals(intent.Target, "delete", StringComparison.OrdinalIgnoreCase) ||
                                               string.Equals(intent.Target, "clear_completed", StringComparison.OrdinalIgnoreCase),
                _ => false
            };
        }

        public static VoiceFuzzyMatch MatchFuzzyCommand(string input, double minSimilarity = SuggestThreshold)
        {
            string norm = NormalizePhonetic(StripPolitePrefixes(input));
            if (norm.Length < 3) return null;

            string bestCmd = null;
            double bestScore = 0.0;

            for (int i = 0; i < CanonicalCommands.Length; i++)
            {
                string candidate = CanonicalCommands[i];
                string candNorm = NormalizePhonetic(candidate);
                double score = ComputeSimilarity(norm, candNorm);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestCmd = candidate;
                }
            }

            if (bestCmd == null || bestScore < minSimilarity)
            {
                return null;
            }

            var intent = VoiceIntentParser.Parse(bestCmd);
            if (!intent.IsMatched) return null;

            bool needsConfirm = bestScore < AutoExecuteThreshold || IsDestructiveIntent(intent);
            return new VoiceFuzzyMatch
            {
                CanonicalCommand = bestCmd,
                Similarity = bestScore,
                Intent = intent,
                NeedsConfirmation = needsConfirm
            };
        }

        public static void RecordRule(VoiceProfile profile, string heard, string intended)
        {
            if (profile == null) return;
            string from = (heard ?? "").Trim();
            string to = (intended ?? "").Trim();
            if (from.Length == 0 || to.Length == 0) return;

            profile.Corrections ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            profile.Aliases ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            profile.LearnedWords ??= new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            // If `intended` parses directly as a valid command, save as a command alias; otherwise as a word/phrase correction.
            var parsed = VoiceIntentParser.Parse(to);
            if (parsed.IsMatched)
            {
                profile.Aliases[from] = to;
            }
            else
            {
                profile.Corrections[from] = to;
            }

            foreach (string token in to.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                string clean = token.Trim('.', ',', '!', '?', ':', ';');
                if (clean.Length >= 2)
                {
                    profile.LearnedWords[clean] = profile.LearnedWords.TryGetValue(clean, out int c) ? c + 1 : 1;
                }
            }
        }

        public static bool RemoveRule(VoiceProfile profile, string heard, bool isAlias)
        {
            if (profile == null || string.IsNullOrWhiteSpace(heard)) return false;
            return isAlias
                ? profile.Aliases?.Remove(heard.Trim()) == true
                : profile.Corrections?.Remove(heard.Trim()) == true;
        }

        public static List<VoiceLearnedEntry> GetLearnedEntries(VoiceProfile profile)
        {
            var list = new List<VoiceLearnedEntry>();
            if (profile == null) return list;

            if (profile.Aliases != null)
            {
                foreach (var kv in profile.Aliases.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
                {
                    list.Add(new VoiceLearnedEntry { Heard = kv.Key, Intended = kv.Value, IsAlias = true });
                }
            }

            if (profile.Corrections != null)
            {
                foreach (var kv in profile.Corrections.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
                {
                    list.Add(new VoiceLearnedEntry { Heard = kv.Key, Intended = kv.Value, IsAlias = false });
                }
            }

            return list;
        }

        /// <summary>
        /// Generates a sherpa-onnx compatible hotwords list with boost scores (one phrase per line).
        /// </summary>
        public static string BuildHotwordsList(VoiceProfile profile, IEnumerable<string> installedAppNames = null)
        {
            var scores = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
            {
                ["Lola"] = 3.0,
                ["IslandOS"] = 3.0,
                ["Data Guard"] = 2.5,
                ["Screen Record"] = 2.5,
                ["Screenshot"] = 2.5
            };

            if (profile?.Macros != null)
            {
                foreach (var m in profile.Macros)
                {
                    if (!string.IsNullOrWhiteSpace(m?.Name)) scores[m.Name.Trim()] = 2.5;
                }
            }

            if (profile?.Aliases != null)
            {
                foreach (string key in profile.Aliases.Keys)
                {
                    if (!string.IsNullOrWhiteSpace(key)) scores[key.Trim()] = 2.5;
                }
            }

            if (profile?.Corrections != null)
            {
                foreach (string val in profile.Corrections.Values)
                {
                    if (!string.IsNullOrWhiteSpace(val)) scores[val.Trim()] = 2.5;
                }
            }

            if (profile?.LearnedWords != null)
            {
                foreach (var kv in profile.LearnedWords.OrderByDescending(k => k.Value).Take(50))
                {
                    if (!scores.ContainsKey(kv.Key))
                    {
                        scores[kv.Key] = Math.Min(3.0, 1.5 + kv.Value * 0.25);
                    }
                }
            }

            if (installedAppNames != null)
            {
                foreach (string app in installedAppNames.Take(40))
                {
                    if (!string.IsNullOrWhiteSpace(app) && !scores.ContainsKey(app.Trim()))
                    {
                        scores[app.Trim()] = 2.0;
                    }
                }
            }

            var sb = new StringBuilder();
            foreach (var kv in scores.OrderByDescending(k => k.Value).ThenBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                sb.Append(kv.Key).Append(" :").Append(kv.Value.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)).Append('\n');
            }
            return sb.ToString();
        }

        public static string NormalizeKey(string input)
        {
            string s = (input ?? "").Trim().TrimEnd('.', '!', '?', ',').ToLowerInvariant();
            return MultiSpaceRegex.Replace(s, " ");
        }

        public static string NormalizePhonetic(string input)
        {
            string s = NormalizeKey(input);
            s = s.Replace("ph", "f")
                 .Replace("ck", "k")
                 .Replace("z", "s")
                 .Replace("sh", "s");
            // Collapse doubled consecutive characters ("screnshot" / "allow" -> "alow")
            var sb = new StringBuilder(s.Length);
            char prev = '\0';
            for (int i = 0; i < s.Length; i++)
            {
                char ch = s[i];
                if (ch == prev && char.IsLetter(ch)) continue;
                sb.Append(ch);
                prev = ch;
            }
            return sb.ToString();
        }

        public static double ComputeSimilarity(string a, string b)
        {
            if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return 1.0;
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return 0.0;

            int dist = LevenshteinDistance(a, b);
            int maxLen = Math.Max(a.Length, b.Length);
            return maxLen == 0 ? 1.0 : Math.Clamp(1.0 - ((double)dist / maxLen), 0.0, 1.0);
        }

        private static int LevenshteinDistance(string a, string b)
        {
            int n = a.Length;
            int m = b.Length;
            var prev = new int[m + 1];
            var curr = new int[m + 1];

            for (int j = 0; j <= m; j++) prev[j] = j;

            for (int i = 1; i <= n; i++)
            {
                curr[0] = i;
                char ca = a[i - 1];
                for (int j = 1; j <= m; j++)
                {
                    int cost = ca == b[j - 1] ? 0 : 1;
                    curr[j] = Math.Min(
                        Math.Min(curr[j - 1] + 1, prev[j] + 1),
                        prev[j - 1] + cost);
                }
                (prev, curr) = (curr, prev);
            }

            return prev[m];
        }
    }

    [JsonSourceGenerationOptions(
        WriteIndented = true,
        PropertyNameCaseInsensitive = true)]
    [JsonSerializable(typeof(VoiceProfile))]
    internal partial class VoiceProfileJsonContext : JsonSerializerContext
    {
    }

    public sealed class VoiceProfileStore
    {
        private readonly string _path;

        public VoiceProfileStore(string path)
        {
            _path = path ?? throw new ArgumentNullException(nameof(path));
        }

        public static string GetDefaultPath()
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(appData, "IslandOS", "voice_profile.json");
        }

        public VoiceProfile Load()
        {
            try
            {
                if (!File.Exists(_path)) return VoiceProfile.CreateDefault();
                string json = File.ReadAllText(_path);
                var loaded = JsonSerializer.Deserialize(json, VoiceProfileJsonContext.Default.VoiceProfile);
                if (loaded == null) return VoiceProfile.CreateDefault();
                loaded.Corrections = new Dictionary<string, string>(
                    loaded.Corrections ?? new Dictionary<string, string>(),
                    StringComparer.OrdinalIgnoreCase);
                loaded.Aliases = new Dictionary<string, string>(
                    loaded.Aliases ?? new Dictionary<string, string>(),
                    StringComparer.OrdinalIgnoreCase);
                loaded.LearnedWords = new Dictionary<string, int>(
                    loaded.LearnedWords ?? new Dictionary<string, int>(),
                    StringComparer.OrdinalIgnoreCase);
                loaded.Macros ??= VoiceProfile.CreateDefault().Macros;
                if (loaded.Macros.Count == 0) loaded.Macros = VoiceProfile.CreateDefault().Macros;
                return loaded;
            }
            catch
            {
                return VoiceProfile.CreateDefault();
            }
        }

        public void Save(VoiceProfile profile)
        {
            if (profile == null) return;
            string dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }
            string json = JsonSerializer.Serialize(profile, VoiceProfileJsonContext.Default.VoiceProfile);
            File.WriteAllText(_path, json);
        }
    }
}
