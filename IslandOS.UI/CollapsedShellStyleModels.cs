using System;
using System.Threading;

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

        /// <summary>
        /// Extracts up to three pixels from a 1-row 32bpp BGRA buffer at the given 0-based X pixel offsets
        /// and computes their average luminance using <see cref="ComputeAverageLuminance(ReadOnlySpan{ValueTuple{byte, byte, byte}})"/>.
        /// Returns false when the buffer is empty or no offset falls within the row.
        /// </summary>
        public static bool TryComputeRowAverageLuminanceBgra(
            ReadOnlySpan<byte> bgraRow,
            int offset0,
            int offset1,
            int offset2,
            out double averageLuminance)
        {
            int pixelCount = bgraRow.Length / 4;
            if (pixelCount <= 0)
            {
                averageLuminance = 0.0;
                return false;
            }

            Span<(byte R, byte G, byte B)> samples = stackalloc (byte R, byte G, byte B)[3];
            Span<int> offsets = stackalloc int[3] { offset0, offset1, offset2 };
            int sampleCount = 0;

            for (int i = 0; i < offsets.Length; i++)
            {
                int px = offsets[i];
                if ((uint)px >= (uint)pixelCount) continue;
                int byteIndex = px * 4;
                byte b = bgraRow[byteIndex];
                byte g = bgraRow[byteIndex + 1];
                byte r = bgraRow[byteIndex + 2];
                samples[sampleCount++] = (r, g, b);
            }

            if (sampleCount == 0)
            {
                averageLuminance = 0.0;
                return false;
            }

            averageLuminance = ComputeAverageLuminance(samples.Slice(0, sampleCount));
            return true;
        }
    }

    /// <summary>
    /// Thread-safe single-flight and generation gate for asynchronous Top Edge Line contrast sampling.
    /// Ensures overlapping requests coalesce to one in-flight worker and stale results from prior
    /// shell states (expanded, hidden, shell-style switch, or disposal) are discarded.
    /// </summary>
    public sealed class TopLineContrastSampleGate
    {
        private int _inFlight;
        private long _generation;

        public bool IsInFlight => Volatile.Read(ref _inFlight) != 0;

        public long CurrentGeneration => Interlocked.Read(ref _generation);

        public bool TryBeginSample(out long generation)
        {
            if (Interlocked.CompareExchange(ref _inFlight, 1, 0) != 0)
            {
                generation = 0;
                return false;
            }

            generation = Interlocked.Read(ref _generation);
            return true;
        }

        public void CompleteSample()
        {
            Interlocked.Exchange(ref _inFlight, 0);
        }

        public long Invalidate()
        {
            return Interlocked.Increment(ref _generation);
        }

        public bool ShouldApplyResult(
            long sampleGeneration,
            bool isDisposed,
            bool isHidden,
            bool isCollapsedTopLineActive)
        {
            if (isDisposed || isHidden || !isCollapsedTopLineActive)
            {
                return false;
            }

            return sampleGeneration == Interlocked.Read(ref _generation);
        }
    }
}
