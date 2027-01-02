using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace IslandOS.UI
{
    public sealed record LiveTextWord(
        int Index,
        int LineIndex,
        int WordIndexInLine,
        string Text,
        double X,
        double Y,
        double Width,
        double Height)
    {
        public double Right => X + Width;
        public double Bottom => Y + Height;
        public double CenterX => X + (Width * 0.5);
        public double CenterY => Y + (Height * 0.5);
    }

    public sealed record LiveTextLine(
        int LineIndex,
        string Text,
        double X,
        double Y,
        double Width,
        double Height,
        IReadOnlyList<LiveTextWord> Words)
    {
        public double Right => X + Width;
        public double Bottom => Y + Height;
    }

    public sealed record LiveTextDocument(
        int MonitorOriginX,
        int MonitorOriginY,
        int PixelWidth,
        int PixelHeight,
        IReadOnlyList<LiveTextLine> Lines,
        IReadOnlyList<LiveTextWord> FlatWords)
    {
        public bool HasText => FlatWords != null && FlatWords.Count > 0;

        public static LiveTextDocument Empty(int monitorOriginX = 0, int monitorOriginY = 0, int pixelWidth = 0, int pixelHeight = 0) =>
            new LiveTextDocument(
                monitorOriginX,
                monitorOriginY,
                pixelWidth,
                pixelHeight,
                Array.Empty<LiveTextLine>(),
                Array.Empty<LiveTextWord>());
    }

    /// <summary>
    /// Cross-platform geometry, hit-testing, reading-order/box selection, formatting,
    /// and image-path validation logic for iPhone-style Live Text OCR.
    /// Zero Win32/WinUI dependencies so it is fully unit-testable on Linux.
    /// </summary>
    public static class LiveTextSelectionEngine
    {
        public const string OcrImageCliFlag = "--ocr-image";
        public const long MaxOcrImageFileBytes = 50L * 1024L * 1024L;

        private static readonly HashSet<string> AllowedImageExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif", ".tif", ".tiff", ".jfif"
        };

        public static int HitTestWord(LiveTextDocument doc, double px, double py, double paddingPx = 4.0)
        {
            if (doc == null || !doc.HasText) return -1;

            int bestIdx = -1;
            double bestDistSq = double.MaxValue;
            double pad = Math.Max(0.0, paddingPx);

            for (int i = 0; i < doc.FlatWords.Count; i++)
            {
                LiveTextWord w = doc.FlatWords[i];
                if (px >= w.X - pad && px <= w.Right + pad &&
                    py >= w.Y - pad && py <= w.Bottom + pad)
                {
                    double dx = px - w.CenterX;
                    double dy = py - w.CenterY;
                    double distSq = (dx * dx) + (dy * dy);
                    if (distSq < bestDistSq)
                    {
                        bestDistSq = distSq;
                        bestIdx = w.Index;
                    }
                }
            }

            return bestIdx;
        }

        public static int HitTestLine(LiveTextDocument doc, double px, double py, double paddingPx = 6.0)
        {
            if (doc == null || doc.Lines == null || doc.Lines.Count == 0) return -1;

            int bestLine = -1;
            double bestDy = double.MaxValue;
            double pad = Math.Max(0.0, paddingPx);

            for (int i = 0; i < doc.Lines.Count; i++)
            {
                LiveTextLine line = doc.Lines[i];
                if (px >= line.X - pad && px <= line.Right + pad &&
                    py >= line.Y - pad && py <= line.Bottom + pad)
                {
                    double centerY = line.Y + (line.Height * 0.5);
                    double dy = Math.Abs(py - centerY);
                    if (dy < bestDy)
                    {
                        bestDy = dy;
                        bestLine = line.LineIndex;
                    }
                }
            }

            return bestLine;
        }

        public static IReadOnlyList<int> SelectWordsForDrag(
            LiveTextDocument doc,
            double startPx,
            double startPy,
            double endPx,
            double endPy,
            double dragThresholdPx = 4.0)
        {
            if (doc == null || !doc.HasText) return Array.Empty<int>();

            double dx = endPx - startPx;
            double dy = endPy - startPy;
            double distance = Math.Sqrt((dx * dx) + (dy * dy));

            if (distance < Math.Max(0.0, dragThresholdPx))
            {
                int clicked = HitTestWord(doc, endPx, endPy, 4.0);
                return clicked >= 0 ? new[] { clicked } : Array.Empty<int>();
            }

            // Reading-order mode when dragging from a detected word (iPhone Live Text feel).
            int startIdx = HitTestWord(doc, startPx, startPy, 10.0);
            if (startIdx >= 0)
            {
                int endIdx = HitTestWord(doc, endPx, endPy, 12.0);
                if (endIdx < 0)
                {
                    endIdx = FindNearestWordIndexForDragEnd(doc, endPx, endPy, maxVerticalDeltaPx: 48.0);
                }

                if (endIdx < 0)
                {
                    return new[] { startIdx };
                }

                int from = Math.Min(startIdx, endIdx);
                int to = Math.Max(startIdx, endIdx);
                var range = new List<int>(to - from + 1);
                for (int idx = from; idx <= to; idx++)
                {
                    range.Add(idx);
                }
                return range;
            }

            // Smart box-selection mode when dragging across empty background.
            double minX = Math.Min(startPx, endPx);
            double maxX = Math.Max(startPx, endPx);
            double minY = Math.Min(startPy, endPy);
            double maxY = Math.Max(startPy, endPy);

            var selected = new List<int>();
            for (int i = 0; i < doc.FlatWords.Count; i++)
            {
                LiveTextWord w = doc.FlatWords[i];
                bool centerInside = w.CenterX >= minX && w.CenterX <= maxX &&
                                    w.CenterY >= minY && w.CenterY <= maxY;
                if (centerInside)
                {
                    selected.Add(w.Index);
                    continue;
                }

                double wordArea = Math.Max(1.0, w.Width * w.Height);
                double interW = Math.Max(0.0, Math.Min(maxX, w.Right) - Math.Max(minX, w.X));
                double interH = Math.Max(0.0, Math.Min(maxY, w.Bottom) - Math.Max(minY, w.Y));
                double interArea = interW * interH;
                if (interArea >= wordArea * 0.25)
                {
                    selected.Add(w.Index);
                }
            }

            return selected;
        }

        private static int FindNearestWordIndexForDragEnd(
            LiveTextDocument doc,
            double endPx,
            double endPy,
            double maxVerticalDeltaPx)
        {
            int bestIdx = -1;
            double bestScore = double.MaxValue;

            for (int i = 0; i < doc.FlatWords.Count; i++)
            {
                LiveTextWord w = doc.FlatWords[i];
                double vy = 0.0;
                if (endPy < w.Y) vy = w.Y - endPy;
                else if (endPy > w.Bottom) vy = endPy - w.Bottom;

                if (vy > maxVerticalDeltaPx) continue;

                double hx = 0.0;
                if (endPx < w.X) hx = w.X - endPx;
                else if (endPx > w.Right) hx = endPx - w.Right;

                // Strongly prefer words on the same horizontal band as the cursor.
                double score = (vy * 4.0) + hx;
                if (score < bestScore)
                {
                    bestScore = score;
                    bestIdx = w.Index;
                }
            }

            return bestIdx;
        }

        public static IReadOnlyList<int> SelectLine(LiveTextDocument doc, int lineIndex)
        {
            if (doc == null || doc.Lines == null || lineIndex < 0) return Array.Empty<int>();
            for (int i = 0; i < doc.Lines.Count; i++)
            {
                LiveTextLine line = doc.Lines[i];
                if (line.LineIndex == lineIndex)
                {
                    var indices = new List<int>(line.Words.Count);
                    for (int j = 0; j < line.Words.Count; j++)
                    {
                        indices.Add(line.Words[j].Index);
                    }
                    return indices;
                }
            }
            return Array.Empty<int>();
        }

        public static string FormatSelectedText(LiveTextDocument doc, IReadOnlyCollection<int> selectedIndices)
        {
            if (doc == null || !doc.HasText || selectedIndices == null || selectedIndices.Count == 0)
            {
                return string.Empty;
            }

            var indexSet = new HashSet<int>(selectedIndices);
            var orderedWords = doc.FlatWords
                .Where(w => indexSet.Contains(w.Index) && !string.IsNullOrWhiteSpace(w.Text))
                .OrderBy(w => w.LineIndex)
                .ThenBy(w => w.WordIndexInLine)
                .ToList();

            if (orderedWords.Count == 0)
            {
                return string.Empty;
            }

            var sb = new StringBuilder();
            int currentLine = orderedWords[0].LineIndex;
            bool firstWordInLine = true;

            for (int i = 0; i < orderedWords.Count; i++)
            {
                LiveTextWord w = orderedWords[i];
                if (w.LineIndex != currentLine)
                {
                    sb.Append(Environment.NewLine);
                    currentLine = w.LineIndex;
                    firstWordInLine = true;
                }

                if (!firstWordInLine)
                {
                    sb.Append(' ');
                }
                sb.Append(w.Text.Trim());
                firstWordInLine = false;
            }

            return sb.ToString();
        }

        public static string FormatAllText(LiveTextDocument doc)
        {
            if (doc == null || doc.Lines == null || doc.Lines.Count == 0)
            {
                return string.Empty;
            }

            var lines = new List<string>(doc.Lines.Count);
            for (int i = 0; i < doc.Lines.Count; i++)
            {
                string lineText = (doc.Lines[i].Text ?? string.Empty).Trim();
                if (lineText.Length > 0)
                {
                    lines.Add(lineText);
                }
            }

            return string.Join(Environment.NewLine, lines);
        }

        public static bool TryValidateOcrImagePath(string rawPath, out string normalizedPath, out string error)
        {
            normalizedPath = string.Empty;
            error = string.Empty;

            if (string.IsNullOrWhiteSpace(rawPath))
            {
                error = "Image path is empty.";
                return false;
            }

            string trimmed = rawPath.Trim().Trim('"').Trim();
            if (trimmed.Length == 0 || trimmed.IndexOf('\0') >= 0)
            {
                error = "Image path is invalid.";
                return false;
            }

            if (!IsAbsolutePlatformAgnosticPath(trimmed))
            {
                error = "Image path must be absolute.";
                return false;
            }

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(trimmed);
            }
            catch
            {
                error = "Image path could not be resolved.";
                return false;
            }

            // Guard against path traversal remnants after normalization (cross-platform safe).
            if (trimmed.Contains("..\\", StringComparison.Ordinal) ||
                trimmed.Contains("../", StringComparison.Ordinal))
            {
                error = "Path traversal is not allowed.";
                return false;
            }

            string ext = Path.GetExtension(fullPath);
            if (string.IsNullOrEmpty(ext) || !AllowedImageExtensions.Contains(ext))
            {
                error = $"Unsupported image format: '{ext}'.";
                return false;
            }

            if (!File.Exists(fullPath))
            {
                error = "Image file does not exist.";
                return false;
            }

            try
            {
                var info = new FileInfo(fullPath);
                if (info.Length <= 0)
                {
                    error = "Image file is empty.";
                    return false;
                }
                if (info.Length > MaxOcrImageFileBytes)
                {
                    error = "Image file exceeds the 50 MB OCR limit.";
                    return false;
                }
            }
            catch
            {
                error = "Unable to inspect image file.";
                return false;
            }

            normalizedPath = fullPath;
            return true;
        }

        private static bool IsAbsolutePlatformAgnosticPath(string path)
        {
            if (Path.IsPathFullyQualified(path))
            {
                return true;
            }

            // Allow validating Windows drive-letter paths (e.g., C:\foo.png) inside Linux unit tests if needed.
            if (path.Length >= 3 &&
                char.IsLetter(path[0]) &&
                path[1] == ':' &&
                (path[2] == '\\' || path[2] == '/'))
            {
                return true;
            }

            return false;
        }
    }
}
