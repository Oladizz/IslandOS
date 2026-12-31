using System;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace IslandOS.UI
{
    /// <summary>
    /// Contents of update.json published next to IslandOS-Setup.exe on the GitHub "latest" release.
    /// </summary>
    public sealed class UpdateManifest
    {
        [JsonPropertyName("version")] public string Version { get; set; } = "";
        [JsonPropertyName("sha256")] public string Sha256 { get; set; } = "";
        [JsonPropertyName("installerUrl")] public string InstallerUrl { get; set; } = "";
        [JsonPropertyName("commit")] public string Commit { get; set; } = "";
    }

    /// <summary>
    /// Persisted record of a downloaded + verified installer waiting to be applied.
    /// </summary>
    public sealed class PendingUpdateState
    {
        public string Version { get; set; } = "";
        public string Sha256 { get; set; } = "";
        public string InstallerPath { get; set; } = "";
        public DateTime DownloadedAtUtc { get; set; }
        public int LaunchInstallAttempts { get; set; }
    }

    public enum UpdateStage
    {
        Idle = 0,
        Checking,
        UpToDate,
        Downloading,
        ReadyToInstall,
        Installing,
        Failed,
        Disabled,
        PortableNotifyOnly
    }

    /// <summary>
    /// Pure, platform-independent update rules (unit tested).
    /// </summary>
    public static class AppUpdatePolicy
    {
        public const string Owner = "Oladizz";
        public const string Repo = "IslandOS";
        public const string ManifestUrl = "https://github.com/Oladizz/IslandOS/releases/latest/download/update.json";
        public const string TrustedDownloadPathPrefix = "/Oladizz/IslandOS/releases/download/";
        public const string ExpectedPublisherName = "Oladizz";
        public const string ExpectedSignerThumbprint = "";
        public const string InnoAppId = "{D142981E-4B07-4C78-9B9D-14C78160B5B1}";
        public const string PostUpdateRelaunchArg = "--post-update";

        public const long MaxManifestBytes = 64 * 1024;
        public const long MaxInstallerBytes = 500L * 1024 * 1024;

        /// <summary>Max times we auto-run a pending installer at app launch before falling back to the manual badge.</summary>
        public const int MaxLaunchInstallAttempts = 1;

        public static readonly TimeSpan InitialCheckDelay = TimeSpan.FromSeconds(45);
        public static readonly TimeSpan CheckInterval = TimeSpan.FromHours(6);
        public static readonly TimeSpan PostUpdateMutexRetryTimeout = TimeSpan.FromSeconds(5);

        public static bool HasPostUpdateRelaunchArg(string[] args)
        {
            if (args == null) return false;
            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], PostUpdateRelaunchArg, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        public static bool TryParseVersion(string text, out Version version)
        {
            version = null;
            if (string.IsNullOrWhiteSpace(text)) return false;
            string t = text.Trim();
            if (t.StartsWith("v", StringComparison.OrdinalIgnoreCase)) t = t.Substring(1);
            int plus = t.IndexOfAny(new[] { '+', '-' });
            if (plus >= 0) t = t.Substring(0, plus);
            if (!System.Version.TryParse(t, out var parsed)) return false;
            version = Normalize(parsed);
            return true;
        }

        public static Version Normalize(Version v)
        {
            if (v == null) return new Version(0, 0, 0, 0);
            return new Version(
                Math.Max(0, v.Major),
                Math.Max(0, v.Minor),
                Math.Max(0, v.Build),
                Math.Max(0, v.Revision));
        }

        public static bool IsNewer(Version current, Version candidate)
        {
            if (candidate == null) return false;
            return Normalize(candidate).CompareTo(Normalize(current)) > 0;
        }

        public static string FormatVersion(Version v)
        {
            var n = Normalize(v);
            return n.Revision > 0
                ? n.ToString(4)
                : n.ToString(3);
        }

        /// <summary>Only allow HTTPS downloads of release assets from this exact GitHub repository.</summary>
        public static bool IsTrustedDownloadUrl(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)) return false;
            if (!string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase)) return false;
            if (!uri.IsDefaultPort) return false;
            if (!string.IsNullOrEmpty(uri.UserInfo)) return false;
            string path = uri.AbsolutePath;
            if (!path.StartsWith(TrustedDownloadPathPrefix, StringComparison.Ordinal)) return false;
            if (path.Contains("/../", StringComparison.Ordinal) || path.Contains("%2e", StringComparison.OrdinalIgnoreCase)) return false;
            return path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsValidSha256Hex(string hex)
        {
            if (string.IsNullOrEmpty(hex) || hex.Length != 64) return false;
            foreach (char c in hex)
            {
                bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!ok) return false;
            }
            return true;
        }

        /// <summary>Parses and validates update.json. Returns null with an error message if anything is off.</summary>
        public static UpdateManifest ParseManifest(string json, out Version version, out string error)
        {
            version = null;
            error = "";
            if (string.IsNullOrWhiteSpace(json))
            {
                error = "Empty update manifest.";
                return null;
            }

            UpdateManifest m;
            try
            {
                m = JsonSerializer.Deserialize<UpdateManifest>(json);
            }
            catch (JsonException)
            {
                error = "Malformed update manifest.";
                return null;
            }

            if (m == null)
            {
                error = "Malformed update manifest.";
                return null;
            }
            if (!TryParseVersion(m.Version, out version))
            {
                error = "Update manifest has an invalid version.";
                return null;
            }
            if (!IsValidSha256Hex(m.Sha256))
            {
                error = "Update manifest has an invalid checksum.";
                return null;
            }
            if (!IsTrustedDownloadUrl(m.InstallerUrl))
            {
                error = "Update manifest points to an untrusted download location.";
                return null;
            }

            m.Sha256 = m.Sha256.ToLowerInvariant();
            return m;
        }

        /// <summary>
        /// Should Program.Main hand off to a pending installer before starting the UI?
        /// Only for installed (not portable) copies, only for a strictly newer version,
        /// and only once per version so a failing installer can never trap the app in a restart loop.
        /// </summary>
        public static bool ShouldInstallPendingOnLaunch(
            PendingUpdateState pending,
            Version currentVersion,
            bool isInstalledCopy,
            bool autoUpdateEnabled)
        {
            if (!autoUpdateEnabled || !isInstalledCopy || pending == null) return false;
            if (!TryParseVersion(pending.Version, out var pendingVersion)) return false;
            if (!IsNewer(currentVersion, pendingVersion)) return false;
            if (!IsValidSha256Hex(pending.Sha256)) return false;
            if (string.IsNullOrWhiteSpace(pending.InstallerPath)) return false;
            return pending.LaunchInstallAttempts < MaxLaunchInstallAttempts;
        }

        /// <summary>Inno Setup command line for an unattended in-place upgrade.</summary>
        public static string[] BuildInstallerArguments(bool relaunchAfterInstall)
        {
            return relaunchAfterInstall
                ? new[] { "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/CLOSEAPPLICATIONS", "/RELAUNCH=1" }
                : new[] { "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/CLOSEAPPLICATIONS" };
        }

        public static string BuildInstallerFileName(Version v)
        {
            return string.Format(CultureInfo.InvariantCulture, "IslandOS-Setup-{0}.exe", FormatVersion(v));
        }

        /// <summary>
        /// Validates that an Authenticode signer certificate belongs to the expected IslandOS publisher,
        /// and matches the pinned certificate thumbprint when configured.
        /// </summary>
        public static bool IsTrustedSignerCertificate(string subject, string thumbprint, string expectedThumbprint = null)
        {
            string pinnedThumbprint = string.IsNullOrWhiteSpace(expectedThumbprint)
                ? ExpectedSignerThumbprint
                : expectedThumbprint;

            if (!string.IsNullOrWhiteSpace(pinnedThumbprint))
            {
                string normalizedExpected = NormalizeThumbprint(pinnedThumbprint);
                string normalizedActual = NormalizeThumbprint(thumbprint);
                if (string.IsNullOrEmpty(normalizedExpected) ||
                    !string.Equals(normalizedActual, normalizedExpected, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            if (string.IsNullOrWhiteSpace(subject))
            {
                return false;
            }

            return SubjectHasExpectedPublisherRdn(subject);
        }

        private static string NormalizeThumbprint(string thumbprint)
        {
            if (string.IsNullOrWhiteSpace(thumbprint)) return "";
            var chars = new char[thumbprint.Length];
            int count = 0;
            foreach (char c in thumbprint)
            {
                if (char.IsWhiteSpace(c) || c == ':') continue;
                chars[count++] = char.ToUpperInvariant(c);
            }
            return new string(chars, 0, count);
        }

        private static bool SubjectHasExpectedPublisherRdn(string subject)
        {
            int i = 0;
            int len = subject.Length;
            while (i < len)
            {
                while (i < len && (subject[i] == ' ' || subject[i] == ',' || subject[i] == ';')) i++;
                if (i >= len) break;

                int keyStart = i;
                while (i < len && subject[i] != '=' && subject[i] != ',' && subject[i] != ';') i++;
                if (i >= len || subject[i] != '=')
                {
                    while (i < len && subject[i] != ',' && subject[i] != ';') i++;
                    continue;
                }

                string key = subject.Substring(keyStart, i - keyStart).Trim();
                i++; // skip '='

                while (i < len && subject[i] == ' ') i++;

                string value;
                if (i < len && subject[i] == '"')
                {
                    i++; // skip opening quote
                    var sb = new System.Text.StringBuilder();
                    while (i < len)
                    {
                        if (subject[i] == '"' && i + 1 < len && subject[i + 1] == '"')
                        {
                            sb.Append('"');
                            i += 2;
                            continue;
                        }
                        if (subject[i] == '"')
                        {
                            i++;
                            break;
                        }
                        sb.Append(subject[i++]);
                    }
                    value = sb.ToString().Trim();
                    while (i < len && subject[i] != ',' && subject[i] != ';') i++;
                }
                else
                {
                    var sb = new System.Text.StringBuilder();
                    while (i < len && subject[i] != ',' && subject[i] != ';')
                    {
                        if (subject[i] == '\\' && i + 1 < len)
                        {
                            sb.Append(subject[i + 1]);
                            i += 2;
                            continue;
                        }
                        sb.Append(subject[i++]);
                    }
                    value = sb.ToString().Trim();
                }

                if ((string.Equals(key, "CN", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(key, "O", StringComparison.OrdinalIgnoreCase)) &&
                    (string.Equals(value, ExpectedPublisherName, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(value, Repo, StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
