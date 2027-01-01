using System;

namespace IslandOS.UI
{
    public readonly record struct ContentFadeSpec(
        bool Animate,
        bool ApplyInitialState,
        float InitialOpacity,
        float InitialOffsetY,
        float TargetOpacity,
        float TargetOffsetY,
        int DurationMs,
        int EffectiveDelayMs);

    /// <summary>
    /// Pure transition policy for Composition-driven content opacity and Translation.Y fades.
    /// Guarantees mid-flight reversals animate from live compositor values without snapping,
    /// and respects system reduced-motion preferences.
    /// </summary>
    public static class ContentFadePolicy
    {
        public const float DefaultExpandedColdStartOffsetY = -6.0f;
        public const float DefaultCollapsedColdStartOffsetY = -4.0f;
        public const float DefaultHideTargetOffsetY = -5.0f;

        public static ContentFadeSpec ResolveFadeSpec(
            bool show,
            bool wasVisible,
            int durationMs,
            int delayMs,
            float coldStartOffsetY,
            bool animationsEnabled,
            float hideTargetOffsetY = DefaultHideTargetOffsetY)
        {
            float targetOpacity = show ? 1.0f : 0.0f;
            float targetOffsetY = show ? 0.0f : hideTargetOffsetY;

            if (!animationsEnabled || durationMs <= 0)
            {
                return new ContentFadeSpec(
                    Animate: false,
                    ApplyInitialState: false,
                    InitialOpacity: targetOpacity,
                    InitialOffsetY: targetOffsetY,
                    TargetOpacity: targetOpacity,
                    TargetOffsetY: targetOffsetY,
                    DurationMs: 0,
                    EffectiveDelayMs: 0);
            }

            if (show && !wasVisible)
            {
                // Cold start from Visibility.Collapsed: seed initial Composition values before showing.
                return new ContentFadeSpec(
                    Animate: true,
                    ApplyInitialState: true,
                    InitialOpacity: 0.0f,
                    InitialOffsetY: coldStartOffsetY,
                    TargetOpacity: 1.0f,
                    TargetOffsetY: 0.0f,
                    DurationMs: durationMs,
                    EffectiveDelayMs: Math.Max(0, delayMs));
            }

            // Mid-flight reversal (already visible) or fade-out:
            // Do NOT overwrite initial Composition values so the GPU animates smoothly from live values.
            int effectiveDelay = show ? 0 : Math.Max(0, delayMs);
            return new ContentFadeSpec(
                Animate: true,
                ApplyInitialState: false,
                InitialOpacity: targetOpacity,
                InitialOffsetY: targetOffsetY,
                TargetOpacity: targetOpacity,
                TargetOffsetY: targetOffsetY,
                DurationMs: durationMs,
                EffectiveDelayMs: effectiveDelay);
        }

        public static bool ShouldExecuteCompletion(int currentTransitionVersion, int capturedTransitionVersion)
        {
            return currentTransitionVersion == capturedTransitionVersion;
        }
    }
}
