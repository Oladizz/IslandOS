using System;
using System.IO;
using System.Text.Json;

namespace IslandOS.UI
{
    /// <summary>
    /// Single-pass startup cache for <c>settings.json</c> so pre-UI pending-update checks
    /// and Wave 1 <c>LoadSettingsAsync</c> never parse the settings file twice during launch.
    /// </summary>
    public static class StartupSettingsCache
    {
        private static readonly object Sync = new object();
        private static string _cachedPath;
        private static PersistedSettings _cachedSettings;
        private static bool _hasCachedEntry;

        /// <summary>
        /// Reads and deserializes <c>settings.json</c> synchronously once and caches the result
        /// for Wave 1 consumption via <see cref="TryConsumeCached"/>.
        /// Returns null if the file does not exist or cannot be parsed.
        /// </summary>
        public static PersistedSettings ReadAndCacheSync(string settingsPath)
        {
            if (string.IsNullOrWhiteSpace(settingsPath))
            {
                return null;
            }

            string normalizedPath = NormalizePath(settingsPath);
            PersistedSettings parsed = null;
            bool fileExists = false;

            try
            {
                if (File.Exists(normalizedPath))
                {
                    fileExists = true;
                    using var stream = new FileStream(normalizedPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    parsed = JsonSerializer.Deserialize(stream, IslandOSJsonContext.Default.PersistedSettings);
                }
            }
            catch
            {
                parsed = null;
            }

            if (fileExists && parsed != null)
            {
                lock (Sync)
                {
                    _cachedPath = normalizedPath;
                    _cachedSettings = parsed;
                    _hasCachedEntry = true;
                }
            }

            return parsed;
        }

        /// <summary>
        /// Atomically consumes and removes the cached startup <see cref="PersistedSettings"/>
        /// for <paramref name="settingsPath"/> if one was preloaded during pre-UI launch checks.
        /// </summary>
        public static bool TryConsumeCached(string settingsPath, out PersistedSettings settings)
        {
            settings = null;
            if (string.IsNullOrWhiteSpace(settingsPath))
            {
                return false;
            }

            string normalizedPath = NormalizePath(settingsPath);
            lock (Sync)
            {
                if (_hasCachedEntry && string.Equals(_cachedPath, normalizedPath, StringComparison.OrdinalIgnoreCase))
                {
                    settings = _cachedSettings;
                    _cachedPath = null;
                    _cachedSettings = null;
                    _hasCachedEntry = false;
                    return true;
                }
            }

            return false;
        }

        internal static void ResetForTest()
        {
            lock (Sync)
            {
                _cachedPath = null;
                _cachedSettings = null;
                _hasCachedEntry = false;
            }
        }

        private static string NormalizePath(string path)
        {
            try
            {
                return Path.GetFullPath(path);
            }
            catch
            {
                return path;
            }
        }
    }
}
