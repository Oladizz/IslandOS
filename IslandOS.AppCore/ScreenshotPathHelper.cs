using System;
using System.IO;

namespace IslandOS.UI
{
    /// <summary>
    /// Cross-platform path helpers for IslandOS screenshots.
    /// </summary>
    public static class ScreenshotPathHelper
    {
        public static string GetDefaultScreenshotsDirectory()
        {
            string pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
            if (!string.IsNullOrWhiteSpace(pictures))
            {
                return Path.Combine(pictures, "IslandOS Screenshots");
            }

            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(localAppData, "IslandOS", "Screenshots");
        }

        public const int MaxCollisionAttempts = 1000;

        public static string BuildScreenshotFilePath(string directory, DateTime timestamp, int collisionIndex = 0)
        {
            string dir = string.IsNullOrWhiteSpace(directory)
                ? GetDefaultScreenshotsDirectory()
                : directory;
            string suffix = collisionIndex > 0 ? $"_{collisionIndex}" : string.Empty;
            string fileName = $"Screenshot_{timestamp:yyyy-MM-dd_HH-mm-ss-fff}{suffix}.png";
            return Path.Combine(dir, fileName);
        }

        /// <summary>
        /// Opens a newly created screenshot file with <see cref="FileMode.CreateNew"/>,
        /// retrying with incrementing collision-safe suffixes if a file with the same timestamp already exists.
        /// </summary>
        public static FileStream CreateUniqueScreenshotFile(string directory, DateTime timestamp, out string filePath)
        {
            string dir = string.IsNullOrWhiteSpace(directory)
                ? GetDefaultScreenshotsDirectory()
                : directory;
            Directory.CreateDirectory(dir);

            for (int attempt = 0; attempt < MaxCollisionAttempts; attempt++)
            {
                string candidate = BuildScreenshotFilePath(dir, timestamp, attempt);
                try
                {
                    var stream = new FileStream(candidate, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
                    filePath = candidate;
                    return stream;
                }
                catch (IOException) when (File.Exists(candidate))
                {
                    // File already exists at this millisecond/suffix; retry with next suffix.
                }
            }

            string fallbackPath = Path.Combine(
                dir,
                $"Screenshot_{timestamp:yyyy-MM-dd_HH-mm-ss-fff}_{Guid.NewGuid():N}.png");
            var fallbackStream = new FileStream(fallbackPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            filePath = fallbackPath;
            return fallbackStream;
        }
    }
}
