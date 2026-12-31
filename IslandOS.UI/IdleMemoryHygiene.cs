using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;

namespace IslandOS.UI
{
    /// <summary>
    /// Tracks processed object instances by reference identity using weak references
    /// so unloaded UI controls are reclaimed automatically without hash collisions.
    /// </summary>
    public sealed class WeakObjectTracker<T> where T : class
    {
        private static readonly object Sentinel = new object();
        private readonly ConditionalWeakTable<T, object> _table = new ConditionalWeakTable<T, object>();

        public bool TryMark(T instance)
        {
            if (instance == null)
            {
                return false;
            }

            if (_table.TryGetValue(instance, out _))
            {
                return false;
            }

            _table.AddOrUpdate(instance, Sentinel);
            return true;
        }

        public bool IsMarked(T instance)
        {
            return instance != null && _table.TryGetValue(instance, out _);
        }
    }

    /// <summary>
    /// Bounded tracking and disk-cache pruning helpers used during idle maintenance
    /// and media art caching to prevent unbounded memory and disk growth.
    /// </summary>
    public static class IdleMemoryHygiene
    {
        public const int DefaultMediaArtMaxFiles = 100;
        public const long DefaultMediaArtMaxBytes = 20L * 1024 * 1024;

        private readonly struct CachedFileEntry
        {
            public CachedFileEntry(string fullName, long length, DateTime lastWriteTimeUtc)
            {
                FullName = fullName;
                Length = length;
                LastWriteTimeUtc = lastWriteTimeUtc;
            }

            public string FullName { get; }
            public long Length { get; }
            public DateTime LastWriteTimeUtc { get; }
        }

        /// <summary>
        /// Reconciles the seen system toast ID set against the currently active toast IDs
        /// so dismissed toast IDs are evicted on each poll cycle.
        /// Returns the number of dismissed IDs removed.
        /// </summary>
        public static int PruneDismissedNotificationIds(HashSet<uint> seenIds, IReadOnlyCollection<uint> activeIds)
        {
            if (seenIds == null || activeIds == null)
            {
                return 0;
            }

            int before = seenIds.Count;
            seenIds.IntersectWith(activeIds);
            return before - seenIds.Count;
        }

        /// <summary>
        /// Prunes oldest files by last-write time from the media art directory until both
        /// the file-count and total-size caps are satisfied, while skipping the active track's file
        /// and tolerating per-file I/O errors (such as locked or already-deleted files).
        /// </summary>
        public static int PruneMediaArtDirectory(
            string directoryPath,
            string activeFilePath = null,
            int maxFiles = DefaultMediaArtMaxFiles,
            long maxTotalBytes = DefaultMediaArtMaxBytes,
            Action<string> deleteFile = null)
        {
            if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
            {
                return 0;
            }

            if (maxFiles < 0) maxFiles = 0;
            if (maxTotalBytes < 0) maxTotalBytes = 0;

            string normalizedActivePath = NormalizePathBestEffort(activeFilePath);
            var entries = new List<CachedFileEntry>();
            long totalBytes = 0;

            try
            {
                foreach (string filePath in Directory.EnumerateFiles(directoryPath))
                {
                    try
                    {
                        var info = new FileInfo(filePath);
                        if (!info.Exists)
                        {
                            continue;
                        }

                        long len = info.Length;
                        entries.Add(new CachedFileEntry(info.FullName, len, info.LastWriteTimeUtc));
                        totalBytes += len;
                    }
                    catch (IOException)
                    {
                        // Skip files that disappeared or cannot be stat'd concurrently.
                    }
                    catch (UnauthorizedAccessException)
                    {
                        // Skip inaccessible files.
                    }
                }
            }
            catch (IOException)
            {
                return 0;
            }
            catch (UnauthorizedAccessException)
            {
                return 0;
            }

            int remainingFiles = entries.Count;
            if (remainingFiles <= maxFiles && totalBytes <= maxTotalBytes)
            {
                return 0;
            }

            entries.Sort((a, b) =>
            {
                int cmp = a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc);
                return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.FullName, b.FullName);
            });

            Action<string> remover = deleteFile ?? File.Delete;
            int deletedCount = 0;

            for (int i = 0; i < entries.Count && (remainingFiles > maxFiles || totalBytes > maxTotalBytes); i++)
            {
                var entry = entries[i];
                if (!string.IsNullOrEmpty(normalizedActivePath) &&
                    StringComparer.OrdinalIgnoreCase.Equals(NormalizePathBestEffort(entry.FullName), normalizedActivePath))
                {
                    continue;
                }

                try
                {
                    remover(entry.FullName);
                    deletedCount++;
                    remainingFiles--;
                    totalBytes -= entry.Length;
                }
                catch (FileNotFoundException)
                {
                    // File was already removed concurrently; update accounting and keep pruning.
                    remainingFiles--;
                    totalBytes -= entry.Length;
                }
                catch (IOException)
                {
                    // Locked or busy file; skip it and continue pruning remaining entries.
                }
                catch (UnauthorizedAccessException)
                {
                    // Protected file; skip it and continue pruning remaining entries.
                }
            }

            return deletedCount;
        }

        private static string NormalizePathBestEffort(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return string.Empty;
            }

            try
            {
                return Path.GetFullPath(path.Trim());
            }
            catch
            {
                return path.Trim();
            }
        }
    }
}
