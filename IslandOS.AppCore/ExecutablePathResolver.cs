using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Win32;

namespace IslandOS.UI
{
    /// <summary>
    /// Resolves trusted, fully qualified executable paths for external binaries
    /// before process launch so Windows search-order hijacking (CWE-426) cannot
    /// execute planted binaries from the current working or application directory.
    /// </summary>
    public static class ExecutablePathResolver
    {
        private const string TaskManagerExecutable = "taskmgr.exe";
        private const string VlcExecutable = "vlc.exe";
        private const string VlcRegistrySubKey = @"SOFTWARE\VideoLAN\VLC";

        /// <summary>
        /// Resolves <c>taskmgr.exe</c> from <see cref="Environment.SystemDirectory"/>.
        /// </summary>
        public static bool TryResolveTaskManagerPath(out string resolvedPath)
        {
            return TryResolveSystemExecutable(
                Environment.SystemDirectory,
                TaskManagerExecutable,
                File.Exists,
                out resolvedPath);
        }

        /// <summary>
        /// Resolves <c>vlc.exe</c> from standard Program Files installation directories
        /// or the <c>HKLM\SOFTWARE\VideoLAN\VLC</c> registry key.
        /// </summary>
        public static bool TryResolveVlcPath(out string resolvedPath)
        {
            string[] programFilesRoots =
            {
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
            };

            return TryResolveVlcPath(
                programFilesRoots,
                ReadVlcRegistryCandidates(),
                File.Exists,
                out resolvedPath);
        }

        internal static bool TryResolveSystemExecutable(
            string systemDirectory,
            string executableName,
            Func<string, bool> fileExists,
            out string resolvedPath)
        {
            resolvedPath = null;

            if (fileExists == null ||
                !TryNormalizeTrustedDirectory(systemDirectory, out string normalizedSystemDir) ||
                !IsSimpleExecutableName(executableName))
            {
                return false;
            }

            try
            {
                string candidate = Path.GetFullPath(Path.Combine(normalizedSystemDir, executableName));
                StringComparison comparison = OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;

                string candidateDir = Path.GetDirectoryName(candidate);
                if (string.IsNullOrEmpty(candidateDir) ||
                    !string.Equals(
                        candidateDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                        normalizedSystemDir,
                        comparison))
                {
                    return false;
                }

                if (!string.Equals(Path.GetFileName(candidate), executableName, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                if (!fileExists(candidate))
                {
                    return false;
                }

                resolvedPath = candidate;
                return true;
            }
            catch
            {
                return false;
            }
        }

        internal static bool TryResolveVlcPath(
            IEnumerable<string> programFilesRoots,
            IEnumerable<string> registryCandidates,
            Func<string, bool> fileExists,
            out string resolvedPath)
        {
            resolvedPath = null;
            if (fileExists == null)
            {
                return false;
            }

            if (programFilesRoots != null)
            {
                foreach (string root in programFilesRoots)
                {
                    if (!TryNormalizeTrustedDirectory(root, out string normalizedRoot))
                    {
                        continue;
                    }

                    try
                    {
                        string candidate = Path.GetFullPath(Path.Combine(normalizedRoot, "VideoLAN", "VLC", VlcExecutable));
                        if (IsTrustedExecutableCandidate(candidate, VlcExecutable) && fileExists(candidate))
                        {
                            resolvedPath = candidate;
                            return true;
                        }
                    }
                    catch
                    {
                        // Ignore malformed root path and continue checking other trusted locations.
                    }
                }
            }

            if (registryCandidates != null)
            {
                foreach (string rawCandidate in registryCandidates)
                {
                    if (TryNormalizeVlcRegistryCandidate(rawCandidate, out string candidate) &&
                        fileExists(candidate))
                    {
                        resolvedPath = candidate;
                        return true;
                    }
                }
            }

            return false;
        }

        internal static bool TryNormalizeVlcRegistryCandidate(string rawCandidate, out string normalizedPath)
        {
            normalizedPath = null;
            if (string.IsNullOrWhiteSpace(rawCandidate))
            {
                return false;
            }

            string trimmed = rawCandidate.Trim().Trim('"').Trim();
            if (!IsTrustedAbsolutePath(trimmed))
            {
                return false;
            }

            try
            {
                string fullPath = Path.GetFullPath(trimmed);
                string fileName = Path.GetFileName(fullPath);

                string executablePath = string.Equals(fileName, VlcExecutable, StringComparison.OrdinalIgnoreCase)
                    ? fullPath
                    : Path.GetFullPath(Path.Combine(fullPath, VlcExecutable));

                if (!IsTrustedExecutableCandidate(executablePath, VlcExecutable))
                {
                    return false;
                }

                normalizedPath = executablePath;
                return true;
            }
            catch
            {
                return false;
            }
        }

        internal static bool IsTrustedAbsolutePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return false;
            }

            string trimmed = path.Trim();
            if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) ||
                trimmed.StartsWith("//", StringComparison.Ordinal))
            {
                return false;
            }

            return Path.IsPathFullyQualified(trimmed);
        }

        private static bool TryNormalizeTrustedDirectory(string directoryPath, out string normalizedDirectory)
        {
            normalizedDirectory = null;
            if (!IsTrustedAbsolutePath(directoryPath))
            {
                return false;
            }

            try
            {
                string fullPath = Path.GetFullPath(directoryPath.Trim());
                string root = Path.GetPathRoot(fullPath);
                if (string.Equals(fullPath, root, StringComparison.Ordinal))
                {
                    normalizedDirectory = fullPath;
                }
                else
                {
                    normalizedDirectory = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                }

                return !string.IsNullOrWhiteSpace(normalizedDirectory);
            }
            catch
            {
                return false;
            }
        }

        private static bool IsSimpleExecutableName(string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName))
            {
                return false;
            }

            if (fileName.IndexOf(Path.DirectorySeparatorChar) >= 0 ||
                fileName.IndexOf(Path.AltDirectorySeparatorChar) >= 0 ||
                fileName.IndexOf('\\') >= 0 ||
                fileName.IndexOf('/') >= 0 ||
                fileName.Contains("..", StringComparison.Ordinal))
            {
                return false;
            }

            return string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal);
        }

        private static bool IsTrustedExecutableCandidate(string candidatePath, string expectedFileName)
        {
            return IsTrustedAbsolutePath(candidatePath) &&
                   string.Equals(Path.GetFileName(candidatePath), expectedFileName, StringComparison.OrdinalIgnoreCase);
        }

        private static IReadOnlyList<string> ReadVlcRegistryCandidates()
        {
            var results = new List<string>();
            if (!OperatingSystem.IsWindows())
            {
                return results;
            }

            RegistryView[] views = { RegistryView.Registry64, RegistryView.Registry32 };
            foreach (RegistryView view in views)
            {
                try
                {
                    using RegistryKey baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                    using RegistryKey vlcKey = baseKey.OpenSubKey(VlcRegistrySubKey, writable: false);
                    if (vlcKey == null)
                    {
                        continue;
                    }

                    if (vlcKey.GetValue(null) is string defaultValue && !string.IsNullOrWhiteSpace(defaultValue))
                    {
                        results.Add(defaultValue);
                    }

                    if (vlcKey.GetValue("InstallDir") is string installDir && !string.IsNullOrWhiteSpace(installDir))
                    {
                        results.Add(installDir);
                    }
                }
                catch
                {
                    // Ignore inaccessible registry views and continue with remaining candidates.
                }
            }

            return results;
        }
    }
}
