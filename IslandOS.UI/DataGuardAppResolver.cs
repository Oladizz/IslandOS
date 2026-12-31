using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace IslandOS.UI
{
    /// <summary>
    /// Pure cross-platform validation, friendly naming, helper-bundle resolution,
    /// and app-list merging for Data Guard.
    /// </summary>
    public static class DataGuardAppResolver
    {
        public const int MaxWindowsPathLength = 32767;
        public const int MaxBundleScanFiles = 64;

        private static readonly char[] InvalidWindowsFileNameChars = { ':', '"', '*', '?', '<', '>', '|' };

        private static readonly Dictionary<string, string> FriendlyAppNames =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["chrome.exe"] = "Google Chrome",
                ["msedge.exe"] = "Microsoft Edge",
                ["firefox.exe"] = "Mozilla Firefox",
                ["brave.exe"] = "Brave Browser",
                ["opera.exe"] = "Opera",
                ["vivaldi.exe"] = "Vivaldi",
                ["code.exe"] = "Visual Studio Code",
                ["discord.exe"] = "Discord",
                ["spotify.exe"] = "Spotify",
                ["telegram.exe"] = "Telegram",
                ["whatsapp.exe"] = "WhatsApp",
                ["zoom.exe"] = "Zoom",
                ["slack.exe"] = "Slack",
                ["teams.exe"] = "Microsoft Teams",
                ["ms-teams.exe"] = "Microsoft Teams",
                ["steam.exe"] = "Steam",
                ["epicgameslauncher.exe"] = "Epic Games",
                ["git.exe"] = "Git",
                ["node.exe"] = "Node.js",
                ["python.exe"] = "Python",
                ["curl.exe"] = "cURL",
                ["vlc.exe"] = "VLC Media Player",
                ["obs64.exe"] = "OBS Studio",
                ["figma.exe"] = "Figma",
                ["notion.exe"] = "Notion",
                ["postman.exe"] = "Postman",
                ["islandos.exe"] = "IslandOS"
            };

        private static readonly HashSet<string> GenericDescriptions =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "application",
                "windows application",
                "executable",
                "microsoft windows",
                "electron",
                "launcher"
            };

        private static readonly HashSet<string> ExcludedHelperExactFileNames =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "update.exe",
                "updater.exe",
                "autoupdate.exe",
                "autoupdater.exe",
                "googleupdate.exe",
                "microsoftedgeupdate.exe",
                "elevation_service.exe",
                "os_update_handler.exe",
                "crashpad_handler.exe",
                "createdump.exe",
                "squirrel.exe",
                "install.exe",
                "installer.exe",
                "uninstaller.exe",
                "setup.exe",
                "werfault.exe",
                "wermgr.exe",
                "crashreport.exe",
                "crashreporter.exe"
            };

        private static readonly string[] ExcludedHelperPrefixes =
        {
            "uninstall",
            "unins0",
            "setup",
            "vc_redist",
            "vcredist",
            "helper_installer",
            "googleupdate",
            "microsoftedgeupdate"
        };

        private static readonly string[] ExcludedHelperSubstrings =
        {
            "update",
            "updater",
            "installer",
            "unins00"
        };

        private static readonly HashSet<string> SystemNoiseProcesses =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "system",
                "system idle process",
                "idle",
                "registry",
                "memory compression",
                "secure system",
                "smss",
                "smss.exe",
                "csrss",
                "csrss.exe",
                "wininit",
                "wininit.exe",
                "services",
                "services.exe",
                "lsass",
                "lsass.exe",
                "lsm",
                "lsm.exe",
                "dwm",
                "dwm.exe",
                "winlogon",
                "winlogon.exe",
                "fontdrvhost",
                "fontdrvhost.exe",
                "spoolsv",
                "spoolsv.exe",
                "conhost",
                "conhost.exe",
                "dllhost",
                "dllhost.exe",
                "sihost",
                "sihost.exe",
                "taskhostw",
                "taskhostw.exe",
                "svchost",
                "svchost.exe",
                "tiworker",
                "tiworker.exe",
                "usoclient",
                "usoclient.exe",
                "mousocoreworker",
                "mousocoreworker.exe",
                "trustedinstaller",
                "trustedinstaller.exe",
                "wuauclt",
                "wuauclt.exe",
                "wuaucltcore",
                "wuaucltcore.exe",
                "musnotification",
                "musnotification.exe",
                "musnotificationux",
                "musnotificationux.exe",
                "compattelrunner",
                "compattelrunner.exe"
            };

        private static readonly HashSet<string> UnsafeProfileChildFolders =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "downloads",
                "desktop",
                "documents",
                "temp"
            };

        public static bool IsValidWindowsExecutablePath(string path, out string error)
        {
            error = "";
            if (string.IsNullOrWhiteSpace(path))
            {
                error = "Executable path is empty.";
                return false;
            }

            if (path.Length > MaxWindowsPathLength)
            {
                error = $"Executable path exceeds maximum length of {MaxWindowsPathLength} characters.";
                return false;
            }

            if (char.IsWhiteSpace(path[0]) || char.IsWhiteSpace(path[path.Length - 1]))
            {
                error = "Executable path must not have leading or trailing whitespace.";
                return false;
            }

            for (int i = 0; i < path.Length; i++)
            {
                if (char.IsControl(path[i]))
                {
                    error = "Executable path must not contain control characters.";
                    return false;
                }
            }

            if (path.StartsWith(@"\\?\", StringComparison.Ordinal) ||
                path.StartsWith(@"\\.\", StringComparison.Ordinal) ||
                path.StartsWith(@"\??\", StringComparison.Ordinal))
            {
                error = "Device and extended-length Windows paths are not allowed.";
                return false;
            }

            if (path.IndexOf("://", StringComparison.Ordinal) >= 0)
            {
                error = "URLs are not valid executable paths.";
                return false;
            }

            if (path.Length < 4 ||
                !char.IsAsciiLetter(path[0]) ||
                path[1] != ':' ||
                (path[2] != '\\' && path[2] != '/'))
            {
                error = "Executable path must be an absolute local Windows drive path (for example, C:\\Program Files\\App\\app.exe).";
                return false;
            }

            string normalized = path.Replace('/', '\\');
            string remainder = normalized.Substring(3);
            string[] segments = remainder.Split('\\');
            if (segments.Length == 0)
            {
                error = "Executable path must include an executable file name.";
                return false;
            }

            for (int i = 0; i < segments.Length; i++)
            {
                string segment = segments[i];
                if (string.IsNullOrEmpty(segment))
                {
                    error = "Executable path must not contain empty path segments or trailing slashes.";
                    return false;
                }

                if (string.Equals(segment, ".", StringComparison.Ordinal) ||
                    string.Equals(segment, "..", StringComparison.Ordinal))
                {
                    error = "Executable path must not contain path traversal segments.";
                    return false;
                }

                if (segment.IndexOfAny(InvalidWindowsFileNameChars) >= 0)
                {
                    error = "Executable path contains invalid Windows path characters.";
                    return false;
                }

                if (segment[segment.Length - 1] == ' ' || segment[segment.Length - 1] == '.')
                {
                    error = "Executable path segments must not end with a space or dot.";
                    return false;
                }
            }

            string fileName = segments[segments.Length - 1];
            if (!fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || fileName.Length <= 4)
            {
                error = "Executable path must point to a .exe file.";
                return false;
            }

            return true;
        }

        public static bool IsExcludedHelperFileName(string fileName)
        {
            string name = GetWindowsFileName(fileName);
            if (string.IsNullOrWhiteSpace(name))
            {
                return true;
            }

            string lower = name.Trim().ToLowerInvariant();
            if (ExcludedHelperExactFileNames.Contains(lower))
            {
                return true;
            }

            for (int i = 0; i < ExcludedHelperPrefixes.Length; i++)
            {
                if (lower.StartsWith(ExcludedHelperPrefixes[i], StringComparison.Ordinal))
                {
                    return true;
                }
            }

            string stem = lower.EndsWith(".exe", StringComparison.Ordinal)
                ? lower.Substring(0, lower.Length - 4)
                : lower;

            for (int i = 0; i < ExcludedHelperSubstrings.Length; i++)
            {
                if (stem.IndexOf(ExcludedHelperSubstrings[i], StringComparison.Ordinal) >= 0)
                {
                    return true;
                }
            }

            return false;
        }

        public static string NormalizePathKey(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return "";
            }

            string cleaned = path.Trim().Trim('"').Trim();
            if (cleaned.Length == 0)
            {
                return "";
            }

            string replaced = cleaned.Replace('/', '\\');
            bool isUncPrefix = replaced.StartsWith(@"\\", StringComparison.Ordinal) &&
                (replaced.Length == 2 || replaced[2] != '\\');

            StringBuilder sb = new StringBuilder(replaced.Length);
            int startIndex = 0;
            if (isUncPrefix)
            {
                sb.Append(@"\\");
                startIndex = 2;
            }

            bool previousWasSlash = false;
            for (int i = startIndex; i < replaced.Length; i++)
            {
                char ch = replaced[i];
                if (ch == '\\')
                {
                    if (!previousWasSlash)
                    {
                        sb.Append('\\');
                        previousWasSlash = true;
                    }
                }
                else
                {
                    sb.Append(ch);
                    previousWasSlash = false;
                }
            }

            return sb.ToString().ToLowerInvariant();
        }

        public static string GetFriendlyAppName(string executablePath, string fileDescription = null)
        {
            string fileName = GetWindowsFileName(executablePath);
            if (!string.IsNullOrEmpty(fileName) && FriendlyAppNames.TryGetValue(fileName, out string mappedName))
            {
                return mappedName;
            }

            if (!string.IsNullOrWhiteSpace(fileDescription))
            {
                string trimmedDescription = fileDescription.Trim();
                if (!GenericDescriptions.Contains(trimmedDescription) &&
                    !string.Equals(trimmedDescription, fileName, StringComparison.OrdinalIgnoreCase))
                {
                    return trimmedDescription;
                }
            }

            return CleanExecutableDisplayName(fileName);
        }

        public static List<string> ExpandExecutableBundle(
            string primaryExecutablePath,
            bool checkFileSystem = true,
            Func<string, IEnumerable<string>> enumerateExeFiles = null)
        {
            return ExpandExecutableBundle(
                primaryExecutablePath,
                checkFileSystem,
                enumerateExeFiles,
                directoryScanCache: null);
        }

        private static List<string> ExpandExecutableBundle(
            string primaryExecutablePath,
            bool checkFileSystem,
            Func<string, IEnumerable<string>> enumerateExeFiles,
            Dictionary<string, List<string>> directoryScanCache)
        {
            List<string> bundle = new List<string>();
            if (!IsValidWindowsExecutablePath(primaryExecutablePath, out _))
            {
                return bundle;
            }

            HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
            string primaryKey = NormalizePathKey(primaryExecutablePath);
            seen.Add(primaryKey);
            bundle.Add(primaryExecutablePath);

            string directory = GetWindowsDirectoryPath(primaryExecutablePath);
            if (string.IsNullOrWhiteSpace(directory) || IsUnsafeDirectoryForExpansion(directory))
            {
                return bundle;
            }

            string normalizedDirectory = NormalizeDirectoryKey(directory);
            List<string> directoryExecutables;
            if (directoryScanCache != null &&
                directoryScanCache.TryGetValue(normalizedDirectory, out List<string> cached))
            {
                directoryExecutables = cached;
            }
            else
            {
                directoryExecutables = ScanDirectoryExecutables(
                    directory,
                    normalizedDirectory,
                    checkFileSystem,
                    enumerateExeFiles);
                if (directoryScanCache != null)
                {
                    directoryScanCache[normalizedDirectory] = directoryExecutables;
                }
            }

            for (int i = 0; i < directoryExecutables.Count; i++)
            {
                string candidate = directoryExecutables[i];
                string candidateKey = NormalizePathKey(candidate);
                if (seen.Add(candidateKey))
                {
                    bundle.Add(candidate);
                }
            }

            return bundle;
        }

        private static List<string> ScanDirectoryExecutables(
            string directory,
            string normalizedDirectory,
            bool checkFileSystem,
            Func<string, IEnumerable<string>> enumerateExeFiles)
        {
            List<string> result = new List<string>();
            IEnumerable<string> candidates = null;
            if (enumerateExeFiles != null)
            {
                try
                {
                    candidates = enumerateExeFiles(directory);
                }
                catch
                {
                    return result;
                }
            }
            else if (checkFileSystem)
            {
                try
                {
                    if (!Directory.Exists(directory))
                    {
                        return result;
                    }

                    candidates = Directory.EnumerateFiles(directory, "*.exe", SearchOption.TopDirectoryOnly);
                }
                catch (Exception ex) when (
                    ex is IOException ||
                    ex is UnauthorizedAccessException ||
                    ex is ArgumentException ||
                    ex is NotSupportedException)
                {
                    return result;
                }
            }

            if (candidates == null)
            {
                return result;
            }

            HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
            int scanned = 0;
            try
            {
                foreach (string candidate in candidates)
                {
                    if (scanned >= MaxBundleScanFiles)
                    {
                        break;
                    }

                    scanned++;
                    if (!IsValidWindowsExecutablePath(candidate, out _))
                    {
                        continue;
                    }

                    string candidateDirectory = NormalizeDirectoryKey(GetWindowsDirectoryPath(candidate));
                    if (!string.Equals(candidateDirectory, normalizedDirectory, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (IsExcludedHelperFileName(candidate))
                    {
                        continue;
                    }

                    string candidateKey = NormalizePathKey(candidate);
                    if (seen.Add(candidateKey))
                    {
                        result.Add(candidate);
                    }
                }
            }
            catch (Exception ex) when (
                ex is IOException ||
                ex is UnauthorizedAccessException ||
                ex is ArgumentException ||
                ex is NotSupportedException)
            {
                // Return the valid executables already collected.
            }

            return result;
        }

        public static List<DataGuardAppEntry> BuildAppList(
            IEnumerable<DataGuardSavedApp> savedApps,
            IEnumerable<RunningAppProcessInfo> runningProcesses,
            Func<string, IEnumerable<string>> enumerateExeFiles = null)
        {
            Dictionary<string, DataGuardAppEntry> entriesByKey =
                new Dictionary<string, DataGuardAppEntry>(StringComparer.Ordinal);

            if (savedApps != null)
            {
                foreach (DataGuardSavedApp saved in savedApps)
                {
                    if (saved == null || !IsValidWindowsExecutablePath(saved.ExecutablePath, out _))
                    {
                        continue;
                    }

                    string key = NormalizePathKey(saved.ExecutablePath);
                    if (entriesByKey.ContainsKey(key))
                    {
                        continue;
                    }

                    string fileName = GetWindowsFileName(saved.ExecutablePath);
                    string displayName = !string.IsNullOrWhiteSpace(saved.DisplayName)
                        ? saved.DisplayName.Trim()
                        : GetFriendlyAppName(saved.ExecutablePath);

                    entriesByKey[key] = new DataGuardAppEntry
                    {
                        Id = key,
                        DisplayName = displayName,
                        ExecutablePath = saved.ExecutablePath,
                        ProcessName = fileName,
                        IsAllowed = saved.IsAllowed,
                        IsRunning = false,
                        IsUserAdded = saved.IsUserAdded
                    };
                }
            }

            if (runningProcesses != null)
            {
                foreach (RunningAppProcessInfo process in runningProcesses)
                {
                    if (process == null || !IsValidWindowsExecutablePath(process.ExecutablePath, out _))
                    {
                        continue;
                    }

                    if (IsSystemNoiseProcess(process.ProcessName, process.ExecutablePath))
                    {
                        continue;
                    }

                    string key = NormalizePathKey(process.ExecutablePath);
                    if (entriesByKey.TryGetValue(key, out DataGuardAppEntry existing))
                    {
                        existing.IsRunning = true;
                        if (string.IsNullOrWhiteSpace(existing.DisplayName))
                        {
                            existing.DisplayName = GetFriendlyAppName(process.ExecutablePath, process.FileDescription);
                        }

                        if (string.IsNullOrWhiteSpace(existing.ProcessName))
                        {
                            existing.ProcessName = GetWindowsFileName(process.ExecutablePath);
                        }
                    }
                    else
                    {
                        entriesByKey[key] = new DataGuardAppEntry
                        {
                            Id = key,
                            DisplayName = GetFriendlyAppName(process.ExecutablePath, process.FileDescription),
                            ExecutablePath = process.ExecutablePath,
                            ProcessName = GetWindowsFileName(process.ExecutablePath),
                            IsAllowed = false,
                            IsRunning = true,
                            IsUserAdded = false
                        };
                    }
                }
            }

            Dictionary<string, List<string>> directoryScanCache =
                new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (DataGuardAppEntry entry in entriesByKey.Values)
            {
                List<string> resolved = ExpandExecutableBundle(
                    entry.ExecutablePath,
                    checkFileSystem: true,
                    enumerateExeFiles: enumerateExeFiles,
                    directoryScanCache: directoryScanCache);
                entry.ResolvedExecutablePaths = resolved;
                entry.HelperCount = Math.Max(0, resolved.Count - 1);
            }

            return entriesByKey.Values
                .OrderByDescending(e => e.IsAllowed)
                .ThenByDescending(e => e.IsRunning)
                .ThenBy(e => e.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(e => e.ExecutablePath, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public static List<string> CollectAllowedExecutablePaths(IEnumerable<DataGuardAppEntry> entries)
        {
            List<string> result = new List<string>();
            if (entries == null)
            {
                return result;
            }

            HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (DataGuardAppEntry entry in entries)
            {
                if (entry == null || !entry.IsAllowed)
                {
                    continue;
                }

                TryAddAllowedPath(entry.ExecutablePath, seen, result);
                if (result.Count >= DataGuardPipeProtocol.MaxAllowedExecutables)
                {
                    break;
                }

                if (entry.ResolvedExecutablePaths != null)
                {
                    for (int i = 0; i < entry.ResolvedExecutablePaths.Count; i++)
                    {
                        TryAddAllowedPath(entry.ResolvedExecutablePaths[i], seen, result);
                        if (result.Count >= DataGuardPipeProtocol.MaxAllowedExecutables)
                        {
                            return result;
                        }
                    }
                }
            }

            return result;
        }

        public static DataGuardAppEntry FindMatchingAppEntry(
            string appName,
            string attributionId,
            IEnumerable<DataGuardAppEntry> entries)
        {
            if (entries == null)
            {
                return null;
            }

            List<DataGuardAppEntry> list = entries as List<DataGuardAppEntry> ?? entries.Where(e => e != null).ToList();
            if (list.Count == 0)
            {
                return null;
            }

            // 1. Exact executable path match from attributionId if it is a valid Windows .exe path.
            if (!string.IsNullOrWhiteSpace(attributionId) &&
                IsValidWindowsExecutablePath(attributionId, out _))
            {
                string attrKey = NormalizePathKey(attributionId);
                for (int i = 0; i < list.Count; i++)
                {
                    DataGuardAppEntry entry = list[i];
                    if (string.Equals(NormalizePathKey(entry.ExecutablePath), attrKey, StringComparison.Ordinal))
                    {
                        return entry;
                    }

                    if (entry.ResolvedExecutablePaths != null)
                    {
                        for (int j = 0; j < entry.ResolvedExecutablePaths.Count; j++)
                        {
                            if (string.Equals(NormalizePathKey(entry.ResolvedExecutablePaths[j]), attrKey, StringComparison.Ordinal))
                            {
                                return entry;
                            }
                        }
                    }
                }
            }

            string trimmedName = (appName ?? "").Trim();
            string friendlyFromAttr = !string.IsNullOrWhiteSpace(attributionId)
                ? GetFriendlyAppName(attributionId)
                : "";

            // 2. Exact DisplayName match.
            if (!string.IsNullOrEmpty(trimmedName))
            {
                DataGuardAppEntry exactDisplay = list.FirstOrDefault(e =>
                    string.Equals(e.DisplayName?.Trim(), trimmedName, StringComparison.OrdinalIgnoreCase));
                if (exactDisplay != null)
                {
                    return exactDisplay;
                }
            }

            if (!string.IsNullOrEmpty(friendlyFromAttr))
            {
                DataGuardAppEntry attrDisplay = list.FirstOrDefault(e =>
                    string.Equals(e.DisplayName?.Trim(), friendlyFromAttr, StringComparison.OrdinalIgnoreCase));
                if (attrDisplay != null)
                {
                    return attrDisplay;
                }
            }

            // 3. Exact process / executable file stem match.
            if (!string.IsNullOrEmpty(trimmedName))
            {
                string nameStem = trimmedName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    ? trimmedName.Substring(0, trimmedName.Length - 4)
                    : trimmedName;

                DataGuardAppEntry procMatch = list.FirstOrDefault(e =>
                {
                    string exeName = GetWindowsFileName(e.ExecutablePath);
                    string exeStem = exeName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                        ? exeName.Substring(0, exeName.Length - 4)
                        : exeName;
                    string procStem = (e.ProcessName ?? "").EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                        ? e.ProcessName.Substring(0, e.ProcessName.Length - 4)
                        : (e.ProcessName ?? "");
                    return string.Equals(exeName, trimmedName, StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(exeStem, nameStem, StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(procStem, nameStem, StringComparison.OrdinalIgnoreCase);
                });

                if (procMatch != null)
                {
                    return procMatch;
                }

                // 4. Case-insensitive substring fallback (prefer running/allowed entry).
                DataGuardAppEntry containsMatch = list
                    .Where(e =>
                        (!string.IsNullOrEmpty(e.DisplayName) && e.DisplayName.Contains(trimmedName, StringComparison.OrdinalIgnoreCase)) ||
                        (!string.IsNullOrEmpty(e.ProcessName) && e.ProcessName.Contains(nameStem, StringComparison.OrdinalIgnoreCase)))
                    .OrderByDescending(e => e.IsAllowed)
                    .ThenByDescending(e => e.IsRunning)
                    .FirstOrDefault();

                if (containsMatch != null)
                {
                    return containsMatch;
                }
            }

            return null;
        }

        private static void TryAddAllowedPath(string path, HashSet<string> seen, List<string> result)
        {
            if (result.Count >= DataGuardPipeProtocol.MaxAllowedExecutables)
            {
                return;
            }

            if (!IsValidWindowsExecutablePath(path, out _))
            {
                return;
            }

            string key = NormalizePathKey(path);
            if (seen.Add(key))
            {
                result.Add(path);
            }
        }

        internal static bool IsSystemNoiseProcess(string processName, string executablePath)
        {
            if (!string.IsNullOrWhiteSpace(processName) &&
                SystemNoiseProcesses.Contains(processName.Trim()))
            {
                return true;
            }

            string fileName = GetWindowsFileName(executablePath);
            if (!string.IsNullOrWhiteSpace(fileName) &&
                SystemNoiseProcesses.Contains(fileName))
            {
                return true;
            }

            return false;
        }

        private static string GetWindowsFileName(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return "";
            }

            string cleaned = path.Trim().Trim('"').Replace('/', '\\');
            int lastSlash = cleaned.LastIndexOf('\\');
            if (lastSlash >= 0)
            {
                return lastSlash + 1 < cleaned.Length ? cleaned.Substring(lastSlash + 1) : "";
            }

            return cleaned;
        }

        private static string GetWindowsDirectoryPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return "";
            }

            string cleaned = path.Trim().Trim('"').Replace('/', '\\');
            int lastSlash = cleaned.LastIndexOf('\\');
            if (lastSlash < 0)
            {
                return "";
            }

            if (lastSlash == 2 && cleaned.Length >= 3 && char.IsAsciiLetter(cleaned[0]) && cleaned[1] == ':')
            {
                return cleaned.Substring(0, 3);
            }

            return cleaned.Substring(0, lastSlash);
        }

        private static string NormalizeDirectoryKey(string directoryPath)
        {
            string normalized = NormalizePathKey(directoryPath);
            if (normalized.Length > 3 && normalized.EndsWith("\\", StringComparison.Ordinal))
            {
                normalized = normalized.TrimEnd('\\');
            }

            return normalized;
        }

        private static bool IsUnsafeDirectoryForExpansion(string directoryPath)
        {
            string normalized = NormalizeDirectoryKey(directoryPath);
            if (string.IsNullOrEmpty(normalized))
            {
                return true;
            }

            // Drive root such as "c:\" or "c:".
            if (normalized.Length <= 3 &&
                normalized.Length >= 2 &&
                char.IsAsciiLetter(normalized[0]) &&
                normalized[1] == ':')
            {
                return true;
            }

            if (normalized.Length < 4 ||
                !char.IsAsciiLetter(normalized[0]) ||
                normalized[1] != ':' ||
                normalized[2] != '\\')
            {
                return true;
            }

            string relative = normalized.Substring(3).TrimEnd('\\');
            string[] segments = relative.Split('\\');
            if (segments.Length == 0 || string.IsNullOrEmpty(segments[0]))
            {
                return true;
            }

            string first = segments[0];
            if (string.Equals(first, "windows", StringComparison.Ordinal))
            {
                if (segments.Length == 1)
                {
                    return true;
                }

                string second = segments[1];
                if (string.Equals(second, "system32", StringComparison.Ordinal) ||
                    string.Equals(second, "syswow64", StringComparison.Ordinal) ||
                    string.Equals(second, "winsxs", StringComparison.Ordinal) ||
                    string.Equals(second, "servicing", StringComparison.Ordinal) ||
                    string.Equals(second, "temp", StringComparison.Ordinal))
                {
                    return true;
                }
            }

            if (segments.Length == 1 &&
                (string.Equals(first, "program files", StringComparison.Ordinal) ||
                 string.Equals(first, "program files (x86)", StringComparison.Ordinal) ||
                 string.Equals(first, "programdata", StringComparison.Ordinal) ||
                 string.Equals(first, "users", StringComparison.Ordinal)))
            {
                return true;
            }

            if (segments.Length >= 1 &&
                (string.Equals(first, "temp", StringComparison.Ordinal) ||
                 string.Equals(first, "tmp", StringComparison.Ordinal) ||
                 string.Equals(first, "downloads", StringComparison.Ordinal) ||
                 string.Equals(first, "desktop", StringComparison.Ordinal)))
            {
                return true;
            }

            if (segments.Length == 2 &&
                (string.Equals(first, "program files", StringComparison.Ordinal) ||
                 string.Equals(first, "program files (x86)", StringComparison.Ordinal)) &&
                string.Equals(segments[1], "common files", StringComparison.Ordinal))
            {
                return true;
            }

            if (string.Equals(first, "users", StringComparison.Ordinal))
            {
                if (segments.Length == 2)
                {
                    return true;
                }

                if (segments.Length >= 3 && UnsafeProfileChildFolders.Contains(segments[2]))
                {
                    return true;
                }

                if (segments.Length == 3 &&
                    string.Equals(segments[2], "appdata", StringComparison.Ordinal))
                {
                    return true;
                }

                if (segments.Length == 4 &&
                    string.Equals(segments[2], "appdata", StringComparison.Ordinal) &&
                    (string.Equals(segments[3], "local", StringComparison.Ordinal) ||
                     string.Equals(segments[3], "roaming", StringComparison.Ordinal) ||
                     string.Equals(segments[3], "locallow", StringComparison.Ordinal)))
                {
                    return true;
                }

                if (segments.Length >= 5 &&
                    string.Equals(segments[2], "appdata", StringComparison.Ordinal) &&
                    string.Equals(segments[3], "local", StringComparison.Ordinal) &&
                    string.Equals(segments[4], "temp", StringComparison.Ordinal))
                {
                    return true;
                }

                if (segments.Length == 6 &&
                    string.Equals(segments[2], "appdata", StringComparison.Ordinal) &&
                    string.Equals(segments[3], "local", StringComparison.Ordinal) &&
                    string.Equals(segments[4], "microsoft", StringComparison.Ordinal) &&
                    string.Equals(segments[5], "windowsapps", StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return IsKnownEnvironmentFolder(normalized);
        }

        private static readonly Lazy<(HashSet<string> ExactFolders, (string FolderKey, string Prefix)[] RecursiveFolders)> KnownEnvironmentFolders =
            new Lazy<(HashSet<string>, (string, string)[])>(BuildKnownEnvironmentFolders);

        private static (HashSet<string> ExactFolders, (string FolderKey, string Prefix)[] RecursiveFolders) BuildKnownEnvironmentFolders()
        {
            HashSet<string> exactFolders = new HashSet<string>(StringComparer.Ordinal);
            Environment.SpecialFolder[] exactMatchFolders =
            {
                Environment.SpecialFolder.Windows,
                Environment.SpecialFolder.System,
                Environment.SpecialFolder.SystemX86,
                Environment.SpecialFolder.ProgramFiles,
                Environment.SpecialFolder.ProgramFilesX86,
                Environment.SpecialFolder.CommonProgramFiles,
                Environment.SpecialFolder.CommonProgramFilesX86,
                Environment.SpecialFolder.CommonApplicationData,
                Environment.SpecialFolder.UserProfile,
                Environment.SpecialFolder.LocalApplicationData,
                Environment.SpecialFolder.ApplicationData
            };

            for (int i = 0; i < exactMatchFolders.Length; i++)
            {
                try
                {
                    string folderPath = Environment.GetFolderPath(exactMatchFolders[i]);
                    if (!string.IsNullOrWhiteSpace(folderPath))
                    {
                        string normalized = NormalizeDirectoryKey(folderPath);
                        if (!string.IsNullOrEmpty(normalized))
                        {
                            exactFolders.Add(normalized);
                        }
                    }
                }
                catch
                {
                    // Ignore environment lookup errors.
                }
            }

            HashSet<string> recursiveKeys = new HashSet<string>(StringComparer.Ordinal);
            Environment.SpecialFolder[] recursiveMatchFolders =
            {
                Environment.SpecialFolder.DesktopDirectory,
                Environment.SpecialFolder.MyDocuments
            };

            for (int i = 0; i < recursiveMatchFolders.Length; i++)
            {
                try
                {
                    string folderPath = Environment.GetFolderPath(recursiveMatchFolders[i]);
                    if (!string.IsNullOrWhiteSpace(folderPath))
                    {
                        string normalized = NormalizeDirectoryKey(folderPath);
                        if (!string.IsNullOrEmpty(normalized))
                        {
                            recursiveKeys.Add(normalized);
                        }
                    }
                }
                catch
                {
                    // Ignore environment lookup errors.
                }
            }

            try
            {
                string tempPath = Path.GetTempPath();
                if (!string.IsNullOrWhiteSpace(tempPath))
                {
                    string normalized = NormalizeDirectoryKey(tempPath);
                    if (!string.IsNullOrEmpty(normalized))
                    {
                        recursiveKeys.Add(normalized);
                    }
                }
            }
            catch
            {
                // Ignore environment lookup errors.
            }

            (string FolderKey, string Prefix)[] recursiveFolders = new (string, string)[recursiveKeys.Count];
            int idx = 0;
            foreach (string folderKey in recursiveKeys)
            {
                string prefix = folderKey.EndsWith("\\", StringComparison.Ordinal)
                    ? folderKey
                    : folderKey + "\\";
                recursiveFolders[idx++] = (folderKey, prefix);
            }

            return (exactFolders, recursiveFolders);
        }

        private static bool IsKnownEnvironmentFolder(string normalizedDirectory)
        {
            if (string.IsNullOrEmpty(normalizedDirectory))
            {
                return false;
            }

            var (exactFolders, recursiveFolders) = KnownEnvironmentFolders.Value;
            if (exactFolders.Contains(normalizedDirectory))
            {
                return true;
            }

            for (int i = 0; i < recursiveFolders.Length; i++)
            {
                if (IsSameOrDescendantDirectory(normalizedDirectory, recursiveFolders[i].FolderKey, recursiveFolders[i].Prefix))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsSameOrDescendantDirectory(string normalizedDirectory, string folderKey, string prefix)
        {
            if (string.Equals(normalizedDirectory, folderKey, StringComparison.Ordinal))
            {
                return true;
            }

            return normalizedDirectory.StartsWith(prefix, StringComparison.Ordinal);
        }

        private static string CleanExecutableDisplayName(string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName))
            {
                return "Unknown App";
            }

            string stem = fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? fileName.Substring(0, fileName.Length - 4)
                : fileName;

            string spaced = stem.Replace('_', ' ').Replace('-', ' ').Trim();
            while (spaced.Contains("  ", StringComparison.Ordinal))
            {
                spaced = spaced.Replace("  ", " ", StringComparison.Ordinal);
            }

            if (spaced.Length == 0)
            {
                return fileName;
            }

            bool hasUppercase = false;
            for (int i = 0; i < spaced.Length; i++)
            {
                if (char.IsUpper(spaced[i]))
                {
                    hasUppercase = true;
                    break;
                }
            }

            if (hasUppercase)
            {
                return spaced;
            }

            char[] chars = spaced.ToCharArray();
            bool capitalizeNext = true;
            for (int i = 0; i < chars.Length; i++)
            {
                if (chars[i] == ' ')
                {
                    capitalizeNext = true;
                }
                else if (capitalizeNext)
                {
                    chars[i] = char.ToUpperInvariant(chars[i]);
                    capitalizeNext = false;
                }
            }

            return new string(chars);
        }
    }
}
