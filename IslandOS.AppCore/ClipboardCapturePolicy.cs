using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace IslandOS.UI
{
    /// <summary>
    /// Tracks clipboard sequence numbers to suppress self-capture after IslandOS writes
    /// to the clipboard and to deduplicate redundant notifications for the same sequence.
    /// </summary>
    public sealed class ClipboardSequenceTracker
    {
        public uint LastObservedSequence { get; private set; }
        public uint? SuppressedSequence { get; private set; }

        public void MarkObserved(uint sequenceNumber)
        {
            LastObservedSequence = sequenceNumber;
        }

        public void MarkSuppressed(uint sequenceNumber)
        {
            if (sequenceNumber != 0)
            {
                SuppressedSequence = sequenceNumber;
                LastObservedSequence = sequenceNumber;
            }
        }

        public bool IsSuppressed(uint sequenceNumber)
        {
            return sequenceNumber != 0
                && SuppressedSequence.HasValue
                && SuppressedSequence.Value == sequenceNumber;
        }

        /// <summary>
        /// Evaluates whether a clipboard capture for <paramref name="currentSequence"/> should be skipped.
        /// Keeps self-write suppression active across duplicate notifications (e.g., WM_CLIPBOARDUPDATE
        /// and WinRT Clipboard.ContentChanged) until a different sequence number is observed.
        /// </summary>
        public bool ShouldSkipCapture(uint currentSequence)
        {
            if (currentSequence != 0)
            {
                if (SuppressedSequence.HasValue)
                {
                    if (SuppressedSequence.Value == currentSequence)
                    {
                        LastObservedSequence = currentSequence;
                        return true;
                    }

                    // A new external clipboard change occurred; clear prior suppression.
                    SuppressedSequence = null;
                }

                if (currentSequence == LastObservedSequence)
                {
                    return true;
                }

                LastObservedSequence = currentSequence;
            }

            return false;
        }
    }

    /// <summary>
    /// Pure policy helpers for Smart Clipboard history capping, tracked image deduplication,
    /// and click-to-paste focus validation.
    /// </summary>
    public static class ClipboardCapturePolicy
    {
        public const int MaxUnpinnedItems = 25;
        public const int MaxCapturedTextLength = 16_384;

        /// <summary>
        /// Truncates captured clipboard text to <paramref name="maxLength"/> UTF-16 code units
        /// without splitting a UTF-16 surrogate pair at the boundary.
        /// </summary>
        public static string TruncateCapturedText(string text, int maxLength = MaxCapturedTextLength)
        {
            if (maxLength <= 0)
            {
                return string.Empty;
            }

            if (string.IsNullOrEmpty(text) || text.Length <= maxLength)
            {
                return text;
            }

            int cutLength = maxLength;
            if (char.IsHighSurrogate(text[cutLength - 1]))
            {
                cutLength--;
            }

            return text.Substring(0, cutLength);
        }

        /// <summary>
        /// Computes a deterministic 32-bit FNV-1a hash over UTF-16 characters so cache filenames
        /// remain stable across process restarts.
        /// </summary>
        internal static uint ComputeFnv1a32(string text)
        {
            const uint fnvOffsetBasis = 2166136261u;
            const uint fnvPrime = 16777619u;

            uint hash = fnvOffsetBasis;
            if (!string.IsNullOrEmpty(text))
            {
                for (int i = 0; i < text.Length; i++)
                {
                    char c = text[i];
                    hash ^= (byte)(c & 0xFF);
                    hash *= fnvPrime;
                    hash ^= (byte)(c >> 8);
                    hash *= fnvPrime;
                }
            }

            return hash;
        }

        /// <summary>
        /// Computes the deterministic local cache path used for an Explorer-copied image file.
        /// </summary>
        public static string ComputeExplorerImageDestPath(string sourcePath, string clipboardImagesDir)
        {
            if (string.IsNullOrWhiteSpace(sourcePath) || string.IsNullOrWhiteSpace(clipboardImagesDir))
            {
                return null;
            }

            string fileName = Path.GetFileName(sourcePath);
            if (string.IsNullOrWhiteSpace(fileName))
            {
                return null;
            }

            string normalizedPath = (SafeGetFullPath(sourcePath) ?? sourcePath)
                .Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
            if (OperatingSystem.IsWindows())
            {
                normalizedPath = normalizedPath.ToUpperInvariant();
            }

            uint hash = ComputeFnv1a32(normalizedPath);
            string destName = $"file_{hash:X8}_{fileName}";
            return Path.Combine(clipboardImagesDir, destName);
        }

        /// <summary>
        /// Checks whether any incoming StorageItems path matches an existing tracked image path
        /// (either directly or via its deterministic Explorer cache path) before a new Bitmap
        /// clip_&lt;hash&gt;.png file is generated.
        /// </summary>
        public static bool TryMatchTrackedImagePath(
            IEnumerable<string> candidatePaths,
            string clipboardImagesDir,
            IEnumerable<string> trackedImagePaths,
            out string matchedTrackedPath)
        {
            matchedTrackedPath = null;
            if (candidatePaths == null || trackedImagePaths == null)
            {
                return false;
            }

            StringComparison comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            StringComparer comparer = OperatingSystem.IsWindows()
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal;

            var normalizedTracked = new Dictionary<string, string>(comparer);
            foreach (string tracked in trackedImagePaths)
            {
                if (string.IsNullOrWhiteSpace(tracked)) continue;
                string full = SafeGetFullPath(tracked);
                if (!string.IsNullOrEmpty(full) && !normalizedTracked.ContainsKey(full))
                {
                    normalizedTracked[full] = tracked;
                }
            }

            if (normalizedTracked.Count == 0)
            {
                return false;
            }

            foreach (string candidate in candidatePaths)
            {
                if (string.IsNullOrWhiteSpace(candidate)) continue;

                string fullCandidate = SafeGetFullPath(candidate);
                if (!string.IsNullOrEmpty(fullCandidate) && normalizedTracked.TryGetValue(fullCandidate, out string directMatch))
                {
                    matchedTrackedPath = directMatch;
                    return true;
                }

                string derivedDest = ComputeExplorerImageDestPath(candidate, clipboardImagesDir);
                string fullDerived = SafeGetFullPath(derivedDest);
                if (!string.IsNullOrEmpty(fullDerived) && normalizedTracked.TryGetValue(fullDerived, out string derivedMatch))
                {
                    matchedTrackedPath = derivedMatch;
                    return true;
                }

                // Fallback case-insensitive comparison if path normalization was not possible.
                foreach (string tracked in trackedImagePaths)
                {
                    if (!string.IsNullOrWhiteSpace(tracked) &&
                        (string.Equals(candidate, tracked, comparison) ||
                         (!string.IsNullOrEmpty(derivedDest) && string.Equals(derivedDest, tracked, comparison))))
                    {
                        matchedTrackedPath = tracked;
                        return true;
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// Returns true when the computed image path already matches a tracked clipboard entry.
        /// </summary>
        public static bool IsTrackedImagePath(string imagePath, IEnumerable<string> trackedImagePaths)
        {
            if (string.IsNullOrWhiteSpace(imagePath) || trackedImagePaths == null)
            {
                return false;
            }

            StringComparison comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            string fullTarget = SafeGetFullPath(imagePath);

            foreach (string tracked in trackedImagePaths)
            {
                if (string.IsNullOrWhiteSpace(tracked)) continue;
                string fullTracked = SafeGetFullPath(tracked);
                if (!string.IsNullOrEmpty(fullTarget) && !string.IsNullOrEmpty(fullTracked))
                {
                    if (string.Equals(fullTarget, fullTracked, comparison))
                    {
                        return true;
                    }
                }
                else if (string.Equals(imagePath, tracked, comparison))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Enforces the unpinned clipboard item cap without counting or evicting pinned items.
        /// Returns any evicted unpinned items so callers can clean up orphaned image files.
        /// </summary>
        public static List<T> EvictExcessUnpinned<T>(
            IList<T> items,
            Func<T, bool> isPinnedSelector,
            int maxUnpinned = MaxUnpinnedItems)
        {
            var evicted = new List<T>();
            if (items == null || isPinnedSelector == null)
            {
                return evicted;
            }

            int cap = Math.Max(0, maxUnpinned);
            int unpinnedCount = 0;
            for (int i = 0; i < items.Count; i++)
            {
                if (!isPinnedSelector(items[i]))
                {
                    unpinnedCount++;
                }
            }

            for (int i = items.Count - 1; i >= 0 && unpinnedCount > cap; i--)
            {
                T candidate = items[i];
                if (!isPinnedSelector(candidate))
                {
                    items.RemoveAt(i);
                    evicted.Add(candidate);
                    unpinnedCount--;
                }
            }

            return evicted;
        }

        /// <summary>
        /// Determines whether Ctrl+V keyboard injection is safe to execute after collapsing the island.
        /// Never injects if focus restoration failed, if no foreground window exists, or if IslandOS
        /// still holds foreground focus.
        /// </summary>
        public static bool ShouldInjectPaste(
            bool focusRestored,
            IntPtr currentForegroundHwnd,
            IntPtr islandHwnd)
        {
            return focusRestored
                && currentForegroundHwnd != IntPtr.Zero
                && currentForegroundHwnd != islandHwnd;
        }

        private static string SafeGetFullPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            try
            {
                return Path.GetFullPath(path);
            }
            catch
            {
                return null;
            }
        }
    }
}
