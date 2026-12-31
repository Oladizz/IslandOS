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

        public static string BuildScreenshotFilePath(string directory, DateTime timestamp)
        {
            string dir = string.IsNullOrWhiteSpace(directory)
                ? GetDefaultScreenshotsDirectory()
                : directory;
            string fileName = $"Screenshot_{timestamp:yyyy-MM-dd_HH-mm-ss}.png";
            return Path.Combine(dir, fileName);
        }
    }
}
