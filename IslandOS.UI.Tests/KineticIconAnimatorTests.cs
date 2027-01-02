using System;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Xml.Linq;
using IslandOS.UI;
using Xunit;

namespace IslandOS.UI.Tests
{
    public class KineticIconAnimatorTests
    {
        private static readonly XNamespace DefaultXamlNs = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

        private static string FindRepoFile(params string[] relativeSegments)
        {
            string dir = AppContext.BaseDirectory;
            while (!string.IsNullOrEmpty(dir))
            {
                string candidate = Path.Combine(new[] { dir }.Concat(relativeSegments).ToArray());
                if (File.Exists(candidate))
                {
                    return candidate;
                }

                dir = Path.GetDirectoryName(dir);
            }

            throw new FileNotFoundException("Could not locate " + Path.Combine(relativeSegments));
        }

        [Fact]
        public void KineticIconPolicy_AllOneShotPresets_StayWithin260MsBudget()
        {
            ScaleSpringPopSpec pop = KineticIconPolicy.ResolveScaleSpringPop(animationsEnabled: true);
            Assert.True(pop.Animate);
            Assert.InRange(pop.ImpulseScale, 1.05f, 1.35f);
            Assert.InRange(pop.DampingRatio, 0.45f, 0.95f);
            Assert.InRange(pop.PeriodMs, 24, 60);

            RotationNudgeSpec rot = KineticIconPolicy.ResolveRotationNudge(animationsEnabled: true);
            Assert.True(rot.Animate);
            Assert.InRange(rot.DurationMs, 80, KineticIconPolicy.MaxOneShotDurationMs);
            Assert.True(rot.CounterDegrees < 0.0f);

            GlyphCrossfadeSpec swap = KineticIconPolicy.ResolveGlyphCrossfadeSwap(animationsEnabled: true);
            Assert.True(swap.Animate);
            Assert.InRange(swap.DurationMs, 80, KineticIconPolicy.MaxOneShotDurationMs);
            Assert.InRange(swap.StartOpacity, 0.0f, 0.5f);
            Assert.True(swap.OvershootScale > 1.0f);

            ActiveUnderlineSpec activate = KineticIconPolicy.ResolveActiveUnderlineSlide(isActive: true, animationsEnabled: true);
            Assert.True(activate.Animate);
            Assert.True(activate.IsActive);
            Assert.Equal(1.0f, activate.TargetScaleX);
            Assert.Equal(1.0f, activate.TargetOpacity);
            Assert.InRange(activate.PeriodMs, 24, 60);

            ActiveUnderlineSpec deactivate = KineticIconPolicy.ResolveActiveUnderlineSlide(isActive: false, animationsEnabled: true);
            Assert.True(deactivate.Animate);
            Assert.False(deactivate.IsActive);
            Assert.Equal(0.0f, deactivate.TargetOpacity);
            Assert.InRange(deactivate.FadeOutDurationMs, 80, KineticIconPolicy.MaxOneShotDurationMs);

            // Clamping extreme durations still respects 260ms guardrail
            Assert.Equal(KineticIconPolicy.MaxOneShotDurationMs, KineticIconPolicy.ResolveRotationNudge(true, 15f, 900).DurationMs);
            Assert.Equal(KineticIconPolicy.MaxOneShotDurationMs, KineticIconPolicy.ResolveGlyphCrossfadeSwap(true, 900).DurationMs);
        }

        [Fact]
        public void KineticIconPolicy_ReducedMotion_BypassesAllPresetsImmediately()
        {
            ScaleSpringPopSpec pop = KineticIconPolicy.ResolveScaleSpringPop(animationsEnabled: false);
            Assert.False(pop.Animate);
            Assert.Equal(1.0f, pop.ImpulseScale);
            Assert.Equal(0, pop.PeriodMs);

            RotationNudgeSpec rot = KineticIconPolicy.ResolveRotationNudge(animationsEnabled: false);
            Assert.False(rot.Animate);
            Assert.Equal(0.0f, rot.PeakDegrees);
            Assert.Equal(0, rot.DurationMs);

            GlyphCrossfadeSpec swap = KineticIconPolicy.ResolveGlyphCrossfadeSwap(animationsEnabled: false);
            Assert.False(swap.Animate);
            Assert.Equal(1.0f, swap.StartOpacity);
            Assert.Equal(1.0f, swap.StartScale);
            Assert.Equal(0, swap.DurationMs);

            ActiveUnderlineSpec active = KineticIconPolicy.ResolveActiveUnderlineSlide(isActive: true, animationsEnabled: false);
            Assert.False(active.Animate);
            Assert.Equal(1.0f, active.TargetScaleX);
            Assert.Equal(1.0f, active.TargetOpacity);

            ActiveUnderlineSpec inactive = KineticIconPolicy.ResolveActiveUnderlineSlide(isActive: false, animationsEnabled: false);
            Assert.False(inactive.Animate);
            Assert.Equal(0.0f, inactive.TargetScaleX);
            Assert.Equal(0.0f, inactive.TargetOpacity);
        }

        [Fact]
        public void KineticIconPolicy_ComputeCenterPoint_CentersActualAndFallbackDimensions()
        {
            Assert.Equal(new Vector3(12.0f, 8.0f, 0.0f), KineticIconPolicy.ComputeCenterPoint(24.0, 16.0));
            Assert.Equal(new Vector3(7.0f, 7.0f, 0.0f), KineticIconPolicy.ComputeCenterPoint(0.0, 0.0, 14.0, 14.0));
            Assert.Equal(Vector3.Zero, KineticIconPolicy.ComputeCenterPoint(0.0, 0.0, double.NaN, double.NaN));
        }

        [Fact]
        public void KineticIconPolicy_HydrationAndGlyphGuards_SkipInitialLoadAndUnchangedValues()
        {
            // Skip before load
            Assert.False(KineticIconPolicy.ShouldAnimateGlyphSwap("\uE768", "\uE769", isLoaded: false, animationsEnabled: true));
            // Skip when glyph unchanged
            Assert.False(KineticIconPolicy.ShouldAnimateGlyphSwap("\uE768", "\uE768", isLoaded: true, animationsEnabled: true));
            // Skip when animations disabled
            Assert.False(KineticIconPolicy.ShouldAnimateGlyphSwap("\uE768", "\uE769", isLoaded: true, animationsEnabled: false));
            // Animate when loaded, enabled, and glyph actually changed
            Assert.True(KineticIconPolicy.ShouldAnimateGlyphSwap("\uE768", "\uE769", isLoaded: true, animationsEnabled: true));

            // State-change guard skips initial hydration
            Assert.False(KineticIconPolicy.ShouldAnimateStateChange(wasInitialized: false, previousValue: false, nextValue: true, isLoaded: true, animationsEnabled: true));
            Assert.False(KineticIconPolicy.ShouldAnimateStateChange(wasInitialized: true, previousValue: true, nextValue: true, isLoaded: true, animationsEnabled: true));
            Assert.False(KineticIconPolicy.ShouldAnimateStateChange(wasInitialized: true, previousValue: false, nextValue: true, isLoaded: false, animationsEnabled: true));
            Assert.True(KineticIconPolicy.ShouldAnimateStateChange(wasInitialized: true, previousValue: false, nextValue: true, isLoaded: true, animationsEnabled: true));
        }

        [Fact]
        public void KineticIconPolicy_VersionGuard_PreventsStaleIndicatorCollapseOnRapidToggle()
        {
            int version = 0;
            int deactivate1 = ++version;
            int activate2 = ++version;

            Assert.False(KineticIconPolicy.ShouldExecuteCompletion(version, deactivate1));
            Assert.True(KineticIconPolicy.ShouldExecuteCompletion(version, activate2));
        }

        [Fact]
        public void IslandOSUiProject_AddsZeroNewNuGetPackages()
        {
            string csprojPath = FindRepoFile("IslandOS.UI", "IslandOS.UI.csproj");
            XDocument doc = XDocument.Load(csprojPath);

            var packages = doc.Descendants("PackageReference")
                .Select(e => e.Attribute("Include")?.Value)
                .Where(v => !string.IsNullOrEmpty(v))
                .OrderBy(v => v, StringComparer.Ordinal)
                .ToArray();

            Assert.Equal(
                new[]
                {
                    "H.NotifyIcon.WinUI",
                    "Microsoft.Windows.SDK.BuildTools",
                    "Microsoft.WindowsAppSDK",
                    "System.Security.Cryptography.ProtectedData"
                },
                packages);
        }

        [Fact]
        public void AppXaml_InteractiveTemplates_DefineScalarAndBrushTransitions()
        {
            string appXamlPath = FindRepoFile("IslandOS.UI", "App.xaml");
            XDocument doc = XDocument.Load(appXamlPath);

            var scalarTransitions = doc.Descendants(DefaultXamlNs + "ScalarTransition").ToList();
            var brushTransitions = doc.Descendants(DefaultXamlNs + "BrushTransition").ToList();

            // 6 RootBorder OpacityTransitions = 6 ScalarTransitions (indicator bars removed for borderless flat UI)
            Assert.True(scalarTransitions.Count >= 6, $"Expected >= 6 ScalarTransition elements, found {scalarTransitions.Count}");
            // 6 RootBorder BackgroundTransitions = 6 BrushTransitions
            Assert.True(brushTransitions.Count >= 6, $"Expected >= 6 BrushTransition elements, found {brushTransitions.Count}");
        }

        [Fact]
        public void KineticIconAnimator_UsesZeroDependencyCompositionApisWithoutTimersOrStoryboards()
        {
            string animatorPath = FindRepoFile("IslandOS.UI", "KineticIconAnimator.cs");
            string source = File.ReadAllText(animatorPath);

            Assert.Contains("ElementCompositionPreview.GetElementVisual", source);
            // KineticIconAnimator only animates Scale, RotationAngleInDegrees, and Opacity —
            // it must not call SetIsTranslationEnabled, which conflicts with UIElement.Translation on styled buttons.
            Assert.DoesNotContain("ElementCompositionPreview.SetIsTranslationEnabled", source);
            Assert.Contains("CreateSpringVector3Animation()", source);
            Assert.Contains("CreateScalarKeyFrameAnimation()", source);
            Assert.Contains("RotationAngleInDegrees", source);
            Assert.Contains("visual.CenterPoint", source);
            Assert.Contains("AnimationsEnabled", source);

            // Guardrails: zero background timers and zero XAML Storyboards
            Assert.DoesNotContain("DispatcherTimer", source);
            Assert.DoesNotContain("Storyboard", source);
        }

        [Fact]
        public void CustomControlsAndMainWindow_WireAllCoreKineticSurfacesAndPreserveAccessibility()
        {
            string buttonSource = File.ReadAllText(FindRepoFile("IslandOS.UI", "Controls", "AccessibleIconButton.cs"));
            Assert.Contains("KineticIconAnimator.AttachCenteredPivot", buttonSource);
            Assert.Contains("KineticIconAnimator.PlayGlyphCrossfadeSwap", buttonSource);
            Assert.Contains("AccessibilityView.Raw", buttonSource);
            Assert.Contains("AutomationProperties.SetName", buttonSource);

            string toggleSource = File.ReadAllText(FindRepoFile("IslandOS.UI", "Controls", "AccessibleIconToggleButton.cs"));
            Assert.Contains("KineticIconAnimator.AttachCenteredPivot", toggleSource);
            Assert.Contains("KineticIconAnimator.AnimateActiveIndicator", toggleSource);
            Assert.Contains("KineticIconAnimator.PlayGlyphCrossfadeSwap", toggleSource);
            Assert.Contains("KineticIconAnimator.PlayScaleSpringPop", toggleSource);
            Assert.Contains("KineticIconAnimator.PlayRotationNudge", toggleSource);
            Assert.Contains("AccessibilityView.Raw", toggleSource);
            Assert.Contains("AutomationProperties.SetName", toggleSource);

            string cueSource = File.ReadAllText(FindRepoFile("IslandOS.UI", "Controls", "SemanticCueView.cs"));
            Assert.Contains("KineticIconAnimator.AttachCenteredPivot", cueSource);
            Assert.Contains("KineticIconAnimator.AnimateActiveIndicator", cueSource);
            Assert.Contains("KineticIconAnimator.PlayGlyphCrossfadeSwap", cueSource);
            Assert.Contains("KineticIconAnimator.PlayScaleSpringPop", cueSource);
            Assert.Contains("AccessibilityView.Raw", cueSource);
            Assert.Contains("AutomationProperties.SetName", cueSource);

            string mainSource = File.ReadAllText(FindRepoFile("IslandOS.UI", "MainWindow.xaml.cs"));
            Assert.Contains("KineticIconAnimator.PlayScaleSpringPop(icon)", mainSource);
            Assert.Contains("KineticIconAnimator.PlayRotationNudge(DeviceAlertIcon", mainSource);
            Assert.Contains("KineticIconAnimator.PlayScaleSpringPop(SysBtIcon)", mainSource);
            Assert.Contains("KineticIconAnimator.PlayRotationNudge(SysMuteBtn", mainSource);
            Assert.Contains("KineticIconAnimator.PlayGlyphCrossfadeSwap(OsdHudIcon", mainSource);
            Assert.Contains("KineticIconAnimator.PlayGlyphCrossfadeSwap(DeviceAlertIcon", mainSource);
            Assert.Contains("KineticIconAnimator.PlayGlyphCrossfadeSwap(SysMicMuteIcon", mainSource);
            Assert.Contains("KineticIconAnimator.PlayScaleSpringPop(ClipboardChipIcon)", mainSource);
            Assert.Contains("CollapsedBatteryCue.Glyph =", mainSource);
            Assert.Contains("KineticIconAnimator.PlayGlyphCrossfadeSwap(BatterySlideIcon", mainSource);
            Assert.Contains("KineticIconAnimator.PlayGlyphCrossfadeSwap(RecordOptMicIcon", mainSource);
            Assert.Contains("KineticIconAnimator.PlayGlyphCrossfadeSwap(RecordOptSysAudioIcon", mainSource);
        }
    }
}
