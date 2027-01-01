using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace IslandOS.UI
{
    [JsonSourceGenerationOptions(
        WriteIndented = true,
        PropertyNameCaseInsensitive = true)]
    [JsonSerializable(typeof(DataGuardSettings))]
    internal partial class DataGuardStoreJsonContext : JsonSerializerContext
    {
    }

    /// <summary>
    /// Atomic JSON persistence for Data Guard allowlist preferences.
    /// </summary>
    public class DataGuardStore
    {
        private const long MaxSettingsFileBytes = 1024 * 1024;

        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        private readonly AsyncJsonStore _jsonStore;

        public DataGuardStore() : this(GetDefaultFilePath(), null)
        {
        }

        public DataGuardStore(string filePath) : this(filePath, null)
        {
        }

        public DataGuardStore(string filePath, AsyncJsonStore jsonStore)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                throw new ArgumentException("Settings file path must not be empty.", nameof(filePath));
            }

            FilePath = filePath;
            _jsonStore = jsonStore;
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

                DataGuardSettings loaded = JsonSerializer.Deserialize(json, DataGuardStoreJsonContext.Default.DataGuardSettings);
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

        public async Task<DataGuardSettings> LoadAsync(CancellationToken cancellationToken = default)
        {
            if (_jsonStore == null)
            {
                return await Task.Run(Load, cancellationToken).ConfigureAwait(false);
            }

            DataGuardSettings loaded = await _jsonStore.ReadAsync(
                FilePath,
                DataGuardStoreJsonContext.Default.DataGuardSettings,
                cancellationToken: cancellationToken,
                maxBytes: MaxSettingsFileBytes).ConfigureAwait(false);

            if (loaded == null)
            {
                return new DataGuardSettings();
            }

            loaded.AllowedApps = Deduplicate(loaded.AllowedApps);
            return loaded;
        }

        public void ScheduleSave(DataGuardSettings settings, TimeSpan? debounceDelay = null)
        {
            DataGuardSettings snapshot = CreateSnapshot(settings);

            if (_jsonStore == null)
            {
                Save(snapshot);
                return;
            }

            _jsonStore.ScheduleSave(
                FilePath,
                snapshot,
                DataGuardStoreJsonContext.Default.DataGuardSettings,
                debounceDelay);
        }

        public void Save(DataGuardSettings settings)
        {
            DataGuardSettings toWrite = CreateSnapshot(settings);

            string directory = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            string tempPath = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                string json = JsonSerializer.Serialize(toWrite, DataGuardStoreJsonContext.Default.DataGuardSettings);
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

        private static DataGuardSettings CreateSnapshot(DataGuardSettings settings)
        {
            DataGuardSettings source = settings ?? new DataGuardSettings();
            return new DataGuardSettings
            {
                AllowedApps = Deduplicate(source.AllowedApps),
                AutoAllowEssentials = source.AutoAllowEssentials
            };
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
