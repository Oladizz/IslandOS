using System;
using System.Numerics;

namespace IslandOS.UI
{
    public enum KineticIconPreset
    {
        None = 0,
        ScaleSpringPop = 1,
        RotationNudge = 2,
        GlyphCrossfadeSwap = 3,
        ActiveUnderlineSlide = 4
    }

    public readonly record struct ScaleSpringPopSpec(
        bool Animate,
        float ImpulseScale,
        float DampingRatio,
        int PeriodMs);

    public readonly record struct RotationNudgeSpec(
        bool Animate,
        float PeakDegrees,
        float CounterDegrees,
        int DurationMs);

    public readonly record struct GlyphCrossfadeSpec(
        bool Animate,
        float StartOpacity,
        float StartScale,
        float OvershootScale,
        int DurationMs);

    public readonly record struct ActiveUnderlineSpec(
        bool Animate,
        bool IsActive,
        float StartScaleX,
        float TargetScaleX,
        float TargetOpacity,
        float DampingRatio,
        int PeriodMs,
        int FadeOutDurationMs);

    /// <summary>
    /// Pure timing, physics, and reduced-motion policy for GPU-composited kinetic icon animations.
    /// All one-shot presets are bounded to finish within 260ms and collapse to instant updates
    /// when Windows animations are disabled or during initial control hydration.
    /// </summary>
    public static class KineticIconPolicy
    {
        public const int MaxOneShotDurationMs = 260;

        public const float DefaultPopImpulseScale = 1.18f;
        public const float DefaultPopDampingRatio = 0.58f;
        public const int DefaultPopPeriodMs = 42;

        public const float DefaultRotationPeakDegrees = 12.0f;
        public const float DefaultRotationCounterFactor = -0.25f;
        public const int DefaultRotationDurationMs = 200;

        public const float DefaultCrossfadeStartOpacity = 0.25f;
        public const float DefaultCrossfadeStartScale = 0.80f;
        public const float DefaultCrossfadeOvershootScale = 1.08f;
        public const int DefaultCrossfadeDurationMs = 180;

        public const float DefaultUnderlineDampingRatio = 0.65f;
        public const int DefaultUnderlinePeriodMs = 38;
        public const int DefaultUnderlineFadeOutMs = 120;

        public static bool ShouldAnimate(bool animationsEnabled, bool isLoaded)
        {
            return animationsEnabled && isLoaded;
        }

        public static bool ShouldAnimateGlyphSwap(string oldGlyph, string newGlyph, bool isLoaded, bool animationsEnabled)
        {
            if (!ShouldAnimate(animationsEnabled, isLoaded))
            {
                return false;
            }

            return !string.Equals(oldGlyph ?? string.Empty, newGlyph ?? string.Empty, StringComparison.Ordinal);
        }

        public static bool ShouldAnimateStateChange<T>(bool wasInitialized, T previousValue, T nextValue, bool isLoaded, bool animationsEnabled)
        {
            if (!wasInitialized || !ShouldAnimate(animationsEnabled, isLoaded))
            {
                return false;
            }

            return !Equals(previousValue, nextValue);
        }

        public static bool ShouldExecuteCompletion(int currentVersion, int capturedVersion)
        {
            return currentVersion == capturedVersion;
        }

        public static Vector3 ComputeCenterPoint(double actualWidth, double actualHeight, double fallbackWidth = 0.0, double fallbackHeight = 0.0)
        {
            double w = actualWidth > 0.0 ? actualWidth : (fallbackWidth > 0.0 && !double.IsNaN(fallbackWidth) ? fallbackWidth : 0.0);
            double h = actualHeight > 0.0 ? actualHeight : (fallbackHeight > 0.0 && !double.IsNaN(fallbackHeight) ? fallbackHeight : 0.0);
            return new Vector3((float)(w * 0.5), (float)(h * 0.5), 0.0f);
        }

        public static ScaleSpringPopSpec ResolveScaleSpringPop(
            bool animationsEnabled,
            float impulseScale = DefaultPopImpulseScale,
            float dampingRatio = DefaultPopDampingRatio,
            int periodMs = DefaultPopPeriodMs)
        {
            if (!animationsEnabled)
            {
                return new ScaleSpringPopSpec(false, 1.0f, 1.0f, 0);
            }

            float clampedScale = Math.Clamp(impulseScale, 0.75f, 1.35f);
            float clampedDamping = Math.Clamp(dampingRatio, 0.45f, 0.95f);
            int clampedPeriod = Math.Clamp(periodMs, 24, 60);
            return new ScaleSpringPopSpec(true, clampedScale, clampedDamping, clampedPeriod);
        }

        public static RotationNudgeSpec ResolveRotationNudge(
            bool animationsEnabled,
            float peakDegrees = DefaultRotationPeakDegrees,
            int durationMs = DefaultRotationDurationMs)
        {
            if (!animationsEnabled || MathF.Abs(peakDegrees) < 0.1f)
            {
                return new RotationNudgeSpec(false, 0.0f, 0.0f, 0);
            }

            float clampedPeak = Math.Clamp(peakDegrees, -24.0f, 24.0f);
            int clampedDuration = Math.Clamp(durationMs, 80, MaxOneShotDurationMs);
            return new RotationNudgeSpec(
                Animate: true,
                PeakDegrees: clampedPeak,
                CounterDegrees: clampedPeak * DefaultRotationCounterFactor,
                DurationMs: clampedDuration);
        }

        public static GlyphCrossfadeSpec ResolveGlyphCrossfadeSwap(
            bool animationsEnabled,
            int durationMs = DefaultCrossfadeDurationMs)
        {
            if (!animationsEnabled)
            {
                return new GlyphCrossfadeSpec(false, 1.0f, 1.0f, 1.0f, 0);
            }

            int clampedDuration = Math.Clamp(durationMs, 80, MaxOneShotDurationMs);
            return new GlyphCrossfadeSpec(
                Animate: true,
                StartOpacity: DefaultCrossfadeStartOpacity,
                StartScale: DefaultCrossfadeStartScale,
                OvershootScale: DefaultCrossfadeOvershootScale,
                DurationMs: clampedDuration);
        }

        public static ActiveUnderlineSpec ResolveActiveUnderlineSlide(
            bool isActive,
            bool animationsEnabled)
        {
            if (!animationsEnabled)
            {
                return new ActiveUnderlineSpec(
                    Animate: false,
                    IsActive: isActive,
                    StartScaleX: isActive ? 1.0f : 0.0f,
                    TargetScaleX: isActive ? 1.0f : 0.0f,
                    TargetOpacity: isActive ? 1.0f : 0.0f,
                    DampingRatio: 1.0f,
                    PeriodMs: 0,
                    FadeOutDurationMs: 0);
            }

            if (isActive)
            {
                return new ActiveUnderlineSpec(
                    Animate: true,
                    IsActive: true,
                    StartScaleX: 0.05f,
                    TargetScaleX: 1.0f,
                    TargetOpacity: 1.0f,
                    DampingRatio: DefaultUnderlineDampingRatio,
                    PeriodMs: DefaultUnderlinePeriodMs,
                    FadeOutDurationMs: 0);
            }

            return new ActiveUnderlineSpec(
                Animate: true,
                IsActive: false,
                StartScaleX: 1.0f,
                TargetScaleX: 0.01f,
                TargetOpacity: 0.0f,
                DampingRatio: 0.85f,
                PeriodMs: 28,
                FadeOutDurationMs: DefaultUnderlineFadeOutMs);
        }
    }
}
