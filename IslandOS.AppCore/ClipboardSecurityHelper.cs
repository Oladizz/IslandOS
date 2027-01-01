using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Tasks;

namespace IslandOS.UI
{
    public static class ClipboardSecurityHelper
    {
        public static readonly string[] AlwaysExcludedFormats =
        {
            "ExcludeClipboardContentFromMonitorProcessing",
            "Clipboard Viewer Ignore",
            "ExcludeClipboardRouting"
        };

        public const string CanIncludeInClipboardHistoryFormat = "CanIncludeInClipboardHistory";

        public static bool HasAlwaysExcludedFormat(IEnumerable<string> availableFormats)
        {
            if (availableFormats == null) return false;

            foreach (string format in availableFormats)
            {
                if (string.IsNullOrWhiteSpace(format)) continue;
                foreach (string excluded in AlwaysExcludedFormats)
                {
                    if (string.Equals(format, excluded, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }

            return false;
        }

        public static bool IsCanIncludeInHistoryZero(byte[] rawBytes)
        {
            if (rawBytes == null || rawBytes.Length < 4) return false;
            return BinaryPrimitives.ReadUInt32LittleEndian(rawBytes.AsSpan(0, 4)) == 0;
        }

        public static bool IsCanIncludeInHistoryDisabledValue(object value)
        {
            return value switch
            {
                byte[] bytes => IsCanIncludeInHistoryZero(bytes),
                int i => i == 0,
                uint u => u == 0,
                long l => l == 0,
                ulong ul => ul == 0,
                bool b => !b,
                _ => false
            };
        }

        public static async Task<bool> ShouldExcludeClipboardContentAsync(
            IEnumerable<string> availableFormats,
            Func<string, Task<object>> getFormatDataAsync)
        {
            if (availableFormats == null) return false;

            var formats = availableFormats as IList<string> ?? availableFormats.ToList();
            if (HasAlwaysExcludedFormat(formats))
                return true;

            string historyFormat = formats.FirstOrDefault(
                f => string.Equals(f, CanIncludeInClipboardHistoryFormat, StringComparison.OrdinalIgnoreCase));

            if (historyFormat != null && getFormatDataAsync != null)
            {
                try
                {
                    object data = await getFormatDataAsync(historyFormat);
                    if (IsCanIncludeInHistoryDisabledValue(data))
                        return true;
                }
                catch
                {
                    // Fail closed if the exclusion flag format is present but cannot be read.
                    return true;
                }
            }

            return false;
        }

        public static byte[] ProtectDpapi(byte[] plaintext)
        {
            if (!OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException("Windows DPAPI is only supported on Windows.");

            return ProtectedData.Protect(plaintext ?? Array.Empty<byte>(), null, DataProtectionScope.CurrentUser);
        }

        public static byte[] UnprotectDpapi(byte[] ciphertext)
        {
            if (!OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException("Windows DPAPI is only supported on Windows.");

            return ProtectedData.Unprotect(ciphertext ?? Array.Empty<byte>(), null, DataProtectionScope.CurrentUser);
        }

        public static bool SaveEncryptedJson<T>(
            string targetPath,
            T value,
            Func<byte[], byte[]> protectFunc = null)
        {
            JsonTypeInfo<T> typeInfo = IslandOSJsonContext.GetRequiredTypeInfo<T>();
            return SaveEncryptedJson(targetPath, value, typeInfo, protectFunc);
        }

        public static bool SaveEncryptedJson<T>(
            string targetPath,
            T value,
            JsonTypeInfo<T> jsonTypeInfo,
            Func<byte[], byte[]> protectFunc = null)
        {
            ArgumentNullException.ThrowIfNull(jsonTypeInfo);
            if (string.IsNullOrWhiteSpace(targetPath)) return false;

            try
            {
                Func<byte[], byte[]> protect = protectFunc ?? ProtectDpapi;
                byte[] plainBytes = JsonSerializer.SerializeToUtf8Bytes(value, jsonTypeInfo);
                byte[] protectedBytes = protect(plainBytes);

                string dir = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                string tempPath = targetPath + ".tmp";
                File.WriteAllBytes(tempPath, protectedBytes);
                File.Move(tempPath, targetPath, overwrite: true);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static List<T> LoadEncryptedHistoryWithMigration<T>(
            string encryptedPath,
            string legacyPlaintextPath,
            Func<byte[], byte[]> protectFunc = null,
            Func<byte[], byte[]> unprotectFunc = null)
        {
            JsonTypeInfo<List<T>> typeInfo = IslandOSJsonContext.GetRequiredTypeInfo<List<T>>();
            return LoadEncryptedHistoryWithMigration(
                encryptedPath,
                legacyPlaintextPath,
                typeInfo,
                protectFunc,
                unprotectFunc);
        }

        public static List<T> LoadEncryptedHistoryWithMigration<T>(
            string encryptedPath,
            string legacyPlaintextPath,
            JsonTypeInfo<List<T>> jsonTypeInfo,
            Func<byte[], byte[]> protectFunc = null,
            Func<byte[], byte[]> unprotectFunc = null)
        {
            ArgumentNullException.ThrowIfNull(jsonTypeInfo);

            try
            {
                if (!string.IsNullOrWhiteSpace(encryptedPath) && File.Exists(encryptedPath))
                {
                    Func<byte[], byte[]> unprotect = unprotectFunc ?? UnprotectDpapi;
                    byte[] protectedBytes = File.ReadAllBytes(encryptedPath);
                    byte[] plainBytes = unprotect(protectedBytes);
                    var items = JsonSerializer.Deserialize(plainBytes, jsonTypeInfo);
                    return items ?? new List<T>();
                }

                if (!string.IsNullOrWhiteSpace(legacyPlaintextPath) && File.Exists(legacyPlaintextPath))
                {
                    string json = File.ReadAllText(legacyPlaintextPath, Encoding.UTF8);
                    var migrated = JsonSerializer.Deserialize(json, jsonTypeInfo);
                    if (migrated != null)
                    {
                        if (SaveEncryptedJson(encryptedPath, migrated, jsonTypeInfo, protectFunc))
                        {
                            try { File.Delete(legacyPlaintextPath); } catch { }
                        }
                        return migrated;
                    }
                }
            }
            catch
            {
                // Fail safely with an empty history on corrupt or undecryptable files.
            }

            return new List<T>();
        }

        public static bool MatchesSearchQuery(
            string text,
            string sourceApp,
            bool isImage,
            bool isMasked,
            string query)
        {
            if (string.IsNullOrWhiteSpace(query)) return true;

            return (!isMasked && text != null && text.Contains(query, StringComparison.OrdinalIgnoreCase))
                || (sourceApp != null && sourceApp.Contains(query, StringComparison.OrdinalIgnoreCase))
                || (isImage && "image screenshot photo picture".Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        public static bool IsPathInsideDirectory(string filePath, string directoryPath)
        {
            if (string.IsNullOrWhiteSpace(filePath) || string.IsNullOrWhiteSpace(directoryPath))
                return false;

            try
            {
                string fullFile = Path.GetFullPath(filePath);
                string fullDir = Path.GetFullPath(directoryPath)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;

                StringComparison comparison = OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;

                return fullFile.StartsWith(fullDir, comparison);
            }
            catch
            {
                return false;
            }
        }

        public static bool TryDeleteOrphanedClipboardImage(
            string imagePath,
            string clipboardImagesDir,
            IEnumerable<string> remainingImagePaths)
        {
            if (string.IsNullOrWhiteSpace(imagePath)) return false;
            if (!IsPathInsideDirectory(imagePath, clipboardImagesDir)) return false;

            try
            {
                string fullTarget = Path.GetFullPath(imagePath);
                StringComparison comparison = OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;

                if (remainingImagePaths != null)
                {
                    foreach (string remaining in remainingImagePaths)
                    {
                        if (string.IsNullOrWhiteSpace(remaining)) continue;
                        try
                        {
                            if (string.Equals(Path.GetFullPath(remaining), fullTarget, comparison))
                                return false;
                        }
                        catch { }
                    }
                }

                if (File.Exists(fullTarget))
                {
                    File.Delete(fullTarget);
                    return true;
                }
            }
            catch { }

            return false;
        }
    }
}
