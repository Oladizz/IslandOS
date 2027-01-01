using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Windows.UI.ViewManagement;

namespace IslandOS.UI
{
    /// <summary>
    /// Zero-dependency, GPU-composited Microsoft.UI.Composition animator for kinetic icon
    /// micro-animations. Reuses Compositor instances, tracks centered pivots on resize,
    /// cancels/replaces in-flight animations cleanly on rapid input, and honors Windows
    /// reduced motion (UISettings.AnimationsEnabled).
    /// </summary>
    internal static class KineticIconAnimator
    {
        private sealed class ElementAnimationState
        {
            public bool PivotHooked;
            public int IndicatorVersion;
        }

        private sealed class CachedCompositorEasings
        {
            public readonly CubicBezierEasingFunction EaseOut;
            public readonly CubicBezierEasingFunction EaseOutBack;

            public CachedCompositorEasings(Compositor compositor)
            {
                EaseOut = compositor.CreateCubicBezierEasingFunction(
                    new Vector2(0.22f, 1.0f),
                    new Vector2(0.36f, 1.0f));
                EaseOutBack = compositor.CreateCubicBezierEasingFunction(
                    new Vector2(0.18f, 0.89f),
                    new Vector2(0.32f, 1.15f));
            }
        }

        private static readonly UISettings s_uiSettings = TryCreateUISettings();
        private static readonly ConditionalWeakTable<FrameworkElement, ElementAnimationState> s_elementStates = new();
        private static readonly ConditionalWeakTable<Compositor, CachedCompositorEasings> s_compositorEasings = new();

        private static UISettings TryCreateUISettings()
        {
            try
            {
                return new UISettings();
            }
            catch (Exception ex)
            {
                UiExceptionGuard.LogException("KineticIconAnimator.TryCreateUISettings failed", ex);
                return null;
            }
        }

        public static bool IsAnimationsEnabled()
        {
            try
            {
                return s_uiSettings?.AnimationsEnabled ?? true;
            }
            catch (Exception ex)
            {
                UiExceptionGuard.LogException("KineticIconAnimator.IsAnimationsEnabled failed", ex);
                return true;
            }
        }

        /// <summary>
        /// Keeps the visual's CenterPoint centered on the element across layout and size changes.
        /// Idempotent per FrameworkElement and GC-safe via ConditionalWeakTable.
        /// </summary>
        public static void AttachCenteredPivot(FrameworkElement element)
        {
            if (element == null) return;

            ElementAnimationState state = s_elementStates.GetOrCreateValue(element);
            if (!state.PivotHooked)
            {
                state.PivotHooked = true;
                element.SizeChanged += OnElementSizeChanged;
            }

            UpdateCenterPoint(element);
        }

        private static void OnElementSizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (sender is FrameworkElement element)
            {
                UpdateCenterPoint(element, e.NewSize.Width, e.NewSize.Height);
            }
        }

        private static void UpdateCenterPoint(FrameworkElement element, double overrideWidth = 0.0, double overrideHeight = 0.0)
        {
            if (element == null) return;
            try
            {
                Visual visual = ElementCompositionPreview.GetElementVisual(element);
                if (visual == null) return;

                double w = overrideWidth > 0.0 ? overrideWidth : element.ActualWidth;
                double h = overrideHeight > 0.0 ? overrideHeight : element.ActualHeight;
                double fallbackW = element.Width;
                double fallbackH = element.Height;
                if ((double.IsNaN(fallbackW) || fallbackW <= 0.0) && element is FontIcon fi && fi.FontSize > 0.0)
                {
                    fallbackW = fi.FontSize;
                    fallbackH = fi.FontSize;
                }

                visual.CenterPoint = KineticIconPolicy.ComputeCenterPoint(w, h, fallbackW, fallbackH);
            }
            catch (Exception ex)
            {
                UiExceptionGuard.LogException("KineticIconAnimator.UpdateCenterPoint failed", ex);
            }
        }

        private static bool TryPrepareVisual(FrameworkElement element, out Visual visual, out Compositor compositor)
        {
            visual = null;
            compositor = null;
            if (element == null) return false;

            try
            {
                AttachCenteredPivot(element);
                visual = ElementCompositionPreview.GetElementVisual(element);
                compositor = visual?.Compositor;
                return visual != null && compositor != null;
            }
            catch (Exception ex)
            {
                UiExceptionGuard.LogException("KineticIconAnimator.TryPrepareVisual failed", ex);
                visual = null;
                compositor = null;
                return false;
            }
        }

        private static CachedCompositorEasings GetEasings(Compositor compositor)
        {
            return s_compositorEasings.GetValue(compositor, c => new CachedCompositorEasings(c));
        }

        private static void StopScaleAnimations(Visual visual)
        {
            visual.StopAnimation("Scale");
            visual.StopAnimation("Scale.X");
            visual.StopAnimation("Scale.Y");
        }

        /// <summary>
        /// Preset 1: One-shot GPU-composited scale spring pop using SpringVector3NaturalMotionAnimation.
        /// </summary>
        public static void PlayScaleSpringPop(
            FrameworkElement element,
            float impulseScale = KineticIconPolicy.DefaultPopImpulseScale,
            float dampingRatio = KineticIconPolicy.DefaultPopDampingRatio,
            int periodMs = KineticIconPolicy.DefaultPopPeriodMs)
        {
            if (element == null) return;

            bool animationsEnabled = IsAnimationsEnabled();
            ScaleSpringPopSpec spec = KineticIconPolicy.ResolveScaleSpringPop(
                animationsEnabled,
                impulseScale,
                dampingRatio,
                periodMs);

            if (!TryPrepareVisual(element, out Visual visual, out Compositor compositor))
            {
                return;
            }

            StopScaleAnimations(visual);

            if (!spec.Animate)
            {
                visual.Scale = Vector3.One;
                return;
            }

            try
            {
                SpringVector3NaturalMotionAnimation spring = compositor.CreateSpringVector3Animation();
                spring.InitialValue = new Vector3(spec.ImpulseScale, spec.ImpulseScale, 1.0f);
                spring.FinalValue = Vector3.One;
                spring.DampingRatio = spec.DampingRatio;
                spring.Period = TimeSpan.FromMilliseconds(spec.PeriodMs);

                visual.StartAnimation("Scale", spring);
            }
            catch (Exception ex)
            {
                UiExceptionGuard.LogException("KineticIconAnimator.PlayScaleSpringPop failed", ex);
                visual.Scale = Vector3.One;
            }
        }

        /// <summary>
        /// Preset 2: One-shot subtle rotation nudge using ScalarKeyFrameAnimation on RotationAngleInDegrees.
        /// </summary>
        public static void PlayRotationNudge(
            FrameworkElement element,
            float peakDegrees = KineticIconPolicy.DefaultRotationPeakDegrees,
            int durationMs = KineticIconPolicy.DefaultRotationDurationMs)
        {
            if (element == null) return;

            bool animationsEnabled = IsAnimationsEnabled();
            RotationNudgeSpec spec = KineticIconPolicy.ResolveRotationNudge(
                animationsEnabled,
                peakDegrees,
                durationMs);

            if (!TryPrepareVisual(element, out Visual visual, out Compositor compositor))
            {
                return;
            }

            visual.StopAnimation("RotationAngleInDegrees");

            if (!spec.Animate)
            {
                visual.RotationAngleInDegrees = 0.0f;
                return;
            }

            try
            {
                CachedCompositorEasings easings = GetEasings(compositor);
                ScalarKeyFrameAnimation rotAnim = compositor.CreateScalarKeyFrameAnimation();
                rotAnim.InsertKeyFrame(0.0f, 0.0f);
                rotAnim.InsertKeyFrame(0.35f, spec.PeakDegrees, easings.EaseOut);
                rotAnim.InsertKeyFrame(0.75f, spec.CounterDegrees, easings.EaseOut);
                rotAnim.InsertKeyFrame(1.0f, 0.0f, easings.EaseOut);
                rotAnim.Duration = TimeSpan.FromMilliseconds(spec.DurationMs);

                visual.StartAnimation("RotationAngleInDegrees", rotAnim);
            }
            catch (Exception ex)
            {
                UiExceptionGuard.LogException("KineticIconAnimator.PlayRotationNudge failed", ex);
                visual.RotationAngleInDegrees = 0.0f;
            }
        }

        /// <summary>
        /// Preset 3: One-shot glyph crossfade swap using ScalarKeyFrameAnimation on Opacity and Scale.
        /// Applies the new glyph deterministically before animating in so rapid clicks never leave
        /// stale glyphs or stuck opacity.
        /// </summary>
        public static void PlayGlyphCrossfadeSwap(
            FontIcon icon,
            string newGlyph,
            int durationMs = KineticIconPolicy.DefaultCrossfadeDurationMs)
        {
            if (icon == null) return;

            string safeGlyph = newGlyph ?? string.Empty;
            icon.Glyph = safeGlyph;

            bool animationsEnabled = IsAnimationsEnabled();
            GlyphCrossfadeSpec spec = KineticIconPolicy.ResolveGlyphCrossfadeSwap(animationsEnabled, durationMs);

            if (!TryPrepareVisual(icon, out Visual visual, out Compositor compositor))
            {
                return;
            }

            visual.StopAnimation("Opacity");
            StopScaleAnimations(visual);

            if (!spec.Animate)
            {
                visual.Opacity = 1.0f;
                visual.Scale = Vector3.One;
                return;
            }

            try
            {
                CachedCompositorEasings easings = GetEasings(compositor);
                TimeSpan duration = TimeSpan.FromMilliseconds(spec.DurationMs);

                ScalarKeyFrameAnimation opacityAnim = compositor.CreateScalarKeyFrameAnimation();
                opacityAnim.InsertKeyFrame(0.0f, spec.StartOpacity);
                opacityAnim.InsertKeyFrame(1.0f, 1.0f, easings.EaseOut);
                opacityAnim.Duration = duration;

                ScalarKeyFrameAnimation scaleAnim = compositor.CreateScalarKeyFrameAnimation();
                scaleAnim.InsertKeyFrame(0.0f, spec.StartScale);
                scaleAnim.InsertKeyFrame(0.58f, spec.OvershootScale, easings.EaseOutBack);
                scaleAnim.InsertKeyFrame(1.0f, 1.0f, easings.EaseOut);
                scaleAnim.Duration = duration;

                visual.StartAnimation("Opacity", opacityAnim);
                visual.StartAnimation("Scale.X", scaleAnim);
                visual.StartAnimation("Scale.Y", scaleAnim);
            }
            catch (Exception ex)
            {
                UiExceptionGuard.LogException("KineticIconAnimator.PlayGlyphCrossfadeSwap failed", ex);
                visual.Opacity = 1.0f;
                visual.Scale = Vector3.One;
            }
        }

        /// <summary>
        /// Preset 4: Active underline scale slide using SpringVector3NaturalMotionAnimation on Scale.X.
        /// Version-guarded against rapid toggles so collapsing never hides an active indicator.
        /// </summary>
        public static void AnimateActiveIndicator(FrameworkElement indicator, bool isActive, bool animate)
        {
            if (indicator == null) return;

            ElementAnimationState state = s_elementStates.GetOrCreateValue(indicator);
            int version = ++state.IndicatorVersion;

            bool effectiveAnimate = animate && IsAnimationsEnabled();
            ActiveUnderlineSpec spec = KineticIconPolicy.ResolveActiveUnderlineSlide(isActive, effectiveAnimate);

            if (!TryPrepareVisual(indicator, out Visual visual, out Compositor compositor) || !spec.Animate)
            {
                if (visual != null)
                {
                    StopScaleAnimations(visual);
                    visual.StopAnimation("Opacity");
                    visual.Scale = Vector3.One;
                    visual.Opacity = 1.0f;
                }

                indicator.Visibility = isActive ? Visibility.Visible : Visibility.Collapsed;
                return;
            }

            StopScaleAnimations(visual);
            visual.StopAnimation("Opacity");

            if (spec.IsActive)
            {
                if (indicator.Visibility != Visibility.Visible)
                {
                    indicator.Visibility = Visibility.Visible;
                }

                UpdateCenterPoint(indicator);

                try
                {
                    visual.Opacity = 1.0f;
                    SpringVector3NaturalMotionAnimation scaleSpring = compositor.CreateSpringVector3Animation();
                    scaleSpring.InitialValue = new Vector3(spec.StartScaleX, 1.0f, 1.0f);
                    scaleSpring.FinalValue = new Vector3(spec.TargetScaleX, 1.0f, 1.0f);
                    scaleSpring.DampingRatio = spec.DampingRatio;
                    scaleSpring.Period = TimeSpan.FromMilliseconds(spec.PeriodMs);

                    visual.StartAnimation("Scale", scaleSpring);
                }
                catch (Exception ex)
                {
                    UiExceptionGuard.LogException("KineticIconAnimator.AnimateActiveIndicator(show) failed", ex);
                    visual.Scale = Vector3.One;
                    visual.Opacity = 1.0f;
                }

                return;
            }

            if (indicator.Visibility != Visibility.Visible)
            {
                visual.Scale = Vector3.One;
                visual.Opacity = 1.0f;
                return;
            }

            try
            {
                CachedCompositorEasings easings = GetEasings(compositor);
                CompositionScopedBatch batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);

                SpringVector3NaturalMotionAnimation scaleOut = compositor.CreateSpringVector3Animation();
                scaleOut.FinalValue = new Vector3(spec.TargetScaleX, 1.0f, 1.0f);
                scaleOut.DampingRatio = spec.DampingRatio;
                scaleOut.Period = TimeSpan.FromMilliseconds(spec.PeriodMs);

                ScalarKeyFrameAnimation fadeOut = compositor.CreateScalarKeyFrameAnimation();
                fadeOut.InsertKeyFrame(1.0f, spec.TargetOpacity, easings.EaseOut);
                fadeOut.Duration = TimeSpan.FromMilliseconds(spec.FadeOutDurationMs);

                visual.StartAnimation("Scale", scaleOut);
                visual.StartAnimation("Opacity", fadeOut);

                batch.Completed += (_, _) =>
                {
                    if (!KineticIconPolicy.ShouldExecuteCompletion(state.IndicatorVersion, version))
                    {
                        return;
                    }

                    indicator.Visibility = Visibility.Collapsed;
                    visual.Scale = Vector3.One;
                    visual.Opacity = 1.0f;
                };
                batch.End();
            }
            catch (Exception ex)
            {
                UiExceptionGuard.LogException("KineticIconAnimator.AnimateActiveIndicator(hide) failed", ex);
                indicator.Visibility = Visibility.Collapsed;
                visual.Scale = Vector3.One;
                visual.Opacity = 1.0f;
            }
        }
    }
}
