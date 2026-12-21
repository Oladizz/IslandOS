using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;

namespace IslandOS.UI
{
    /// <summary>
    /// Atomic JSON persistence for Data Guard allowlist preferences.
    /// </summary>
    public class DataGuardStore
    {
        private const long MaxSettingsFileBytes = 1024 * 1024;

        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true
        };

        public DataGuardStore() : this(GetDefaultFilePath())
        {
        }

        public DataGuardStore(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                throw new ArgumentException("Settings file path must not be empty.", nameof(filePath));
            }

            FilePath = filePath;
        }

        public string FilePath { get; }

        public static string GetDefaultFilePath()
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (string.IsNullOrWhiteSpace(appData))
            {
                appData = AppContext.BaseDirectory;
            }

            return Path.Combine(appData, "IslandOS", "dataguard.json");
        }

        public DataGuardSettings Load()
        {
            try
            {
                if (!File.Exists(FilePath))
                {
                    return new DataGuardSettings();
                }

                FileInfo info = new FileInfo(FilePath);
                if (info.Length == 0 || info.Length > MaxSettingsFileBytes)
                {
                    return new DataGuardSettings();
                }

                string json = File.ReadAllText(FilePath, Utf8NoBom);
                if (string.IsNullOrWhiteSpace(json))
                {
                    return new DataGuardSettings();
                }

                DataGuardSettings loaded = JsonSerializer.Deserialize<DataGuardSettings>(json, JsonOptions);
                if (loaded == null)
                {
                    return new DataGuardSettings();
                }

                loaded.AllowedApps = Deduplicate(loaded.AllowedApps);
                return loaded;
            }
            catch (Exception ex) when (
                ex is IOException ||
                ex is UnauthorizedAccessException ||
                ex is JsonException ||
                ex is NotSupportedException ||
                ex is ArgumentException)
            {
                return new DataGuardSettings();
            }
        }

        public void Save(DataGuardSettings settings)
        {
            DataGuardSettings source = settings ?? new DataGuardSettings();
            DataGuardSettings toWrite = new DataGuardSettings
            {
                AllowedApps = Deduplicate(source.AllowedApps),
                AutoAllowEssentials = source.AutoAllowEssentials
            };

            string directory = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            string tempPath = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                string json = JsonSerializer.Serialize(toWrite, JsonOptions);
                File.WriteAllText(tempPath, json, Utf8NoBom);
                File.Move(tempPath, FilePath, overwrite: true);
            }
            catch
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch
                {
                    // Best-effort cleanup of staging file.
                }

                throw;
            }
        }

        public static List<DataGuardSavedApp> Deduplicate(IEnumerable<DataGuardSavedApp> apps)
        {
            List<DataGuardSavedApp> result = new List<DataGuardSavedApp>();
            if (apps == null)
            {
                return result;
            }

            HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (DataGuardSavedApp app in apps)
            {
                if (app == null || !DataGuardAppResolver.IsValidWindowsExecutablePath(app.ExecutablePath, out _))
                {
                    continue;
                }

                string key = DataGuardAppResolver.NormalizePathKey(app.ExecutablePath);
                if (!seen.Add(key))
                {
                    continue;
                }

                result.Add(new DataGuardSavedApp
                {
                    DisplayName = string.IsNullOrWhiteSpace(app.DisplayName)
                        ? DataGuardAppResolver.GetFriendlyAppName(app.ExecutablePath)
                        : app.DisplayName.Trim(),
                    ExecutablePath = app.ExecutablePath,
                    IsAllowed = app.IsAllowed,
                    IsUserAdded = app.IsUserAdded
                });
            }

            return result;
        }
    }
}
