using System;

namespace IslandOS.UI
{
    public enum CollapsedShellStyle
    {
        FloatingPill = 0,
        TopEdgeLine = 1,
        TopBezelNotch = 2
    }

    /// <summary>
    /// Pure luminance & adaptive contrast helper for Top Edge Line mode
    /// (white line over dark backgrounds, black line over light backgrounds, with hysteresis).
    /// </summary>
    public static class TopLineContrastHelper
    {
        public const double DarkThreshold = 118.0;
        public const double LightThreshold = 138.0;

        public static double ComputeLuminance(byte r, byte g, byte b)
        {
            return 0.299 * r + 0.587 * g + 0.114 * b;
        }

        /// <summary>
        /// Returns true when the top line should be rendered in WHITE (because the pixels under it are dark),
        /// or false when the top line should be rendered in BLACK (because the pixels under it are light).
        /// Uses hysteresis between 118 and 138 so gray surfaces never flicker.
        /// </summary>
        public static bool ShouldUseWhiteLine(double averageLuminance, bool currentlyWhite)
        {
            if (currentlyWhite)
            {
                return averageLuminance < LightThreshold;
            }
            return averageLuminance <= DarkThreshold;
        }

        public static double ComputeAverageLuminance(ReadOnlySpan<(byte R, byte G, byte B)> samples)
        {
            if (samples.IsEmpty) return 0.0;
            double total = 0.0;
            for (int i = 0; i < samples.Length; i++)
            {
                total += ComputeLuminance(samples[i].R, samples[i].G, samples[i].B);
            }
            return total / samples.Length;
        }

        public static double ComputeAverageLuminance(params (byte R, byte G, byte B)[] samples)
        {
            if (samples == null || samples.Length == 0) return 0.0;
            return ComputeAverageLuminance(samples.AsSpan());
        }
    }
}
