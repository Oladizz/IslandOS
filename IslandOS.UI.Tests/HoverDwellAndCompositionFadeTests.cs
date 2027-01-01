using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using IslandOS.UI;
using Xunit;

namespace IslandOS.UI.Tests
{
    public class HoverDwellAndCompositionFadeTests
    {
        private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";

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
        public void HoverIntentCoordinator_DefaultsTo150msDwellAndConfigurableClamping()
        {
            var coordinator = new HoverIntentCoordinator();
            Assert.Equal(150, coordinator.DwellDelayMs);
            Assert.False(coordinator.IsDwellActive);
            Assert.False(coordinator.IsHoverSwellActive);

            coordinator.DwellDelayMs = 240;
            Assert.Equal(240, coordinator.DwellDelayMs);

            coordinator.DwellDelayMs = -50;
            Assert.Equal(HoverIntentCoordinator.MinDwellDelayMs, coordinator.DwellDelayMs);

            coordinator.DwellDelayMs = 9999;
            Assert.Equal(HoverIntentCoordinator.MaxDwellDelayMs, coordinator.DwellDelayMs);
        }

        [Fact]
        public void HoverIntentCoordinator_IntentionalHover_AppliesImmediateSwellAndExpandsAfterDwell()
        {
            var coordinator = new HoverIntentCoordinator();

            bool swellChanged = coordinator.OnPointerEntered(500.0, 20.0, nowMs: 1000, animationsEnabled: true);
            Assert.True(swellChanged);
            Assert.True(coordinator.IsDwellActive);
            Assert.True(coordinator.IsHoverSwellActive);

            var (swelledW, swelledH) = coordinator.GetTargetSizeWithSwell(138.0, 42.0);
            Assert.Equal(144.0, swelledW);
            Assert.Equal(44.0, swelledH);

            // Slight settling movement well below velocity threshold
            coordinator.OnPointerMoved(502.0, 21.0, nowMs: 1050);

            HoverDwellDecision decision = coordinator.EvaluateDwellElapsed(
                xDip: 502.0,
                yDip: 21.0,
                nowMs: 1150,
                isPointerStillInside: true);

            Assert.Equal(HoverDwellDecision.Expand, decision);
            Assert.False(coordinator.IsDwellActive);
            Assert.False(coordinator.IsHoverSwellActive);
        }

        [Fact]
        public void HoverIntentCoordinator_FastSweepExitingEarly_CancelsDwellAndRevertsSwell()
        {
            var coordinator = new HoverIntentCoordinator();

            Assert.True(coordinator.OnPointerEntered(480.0, 18.0, nowMs: 2000, animationsEnabled: true));
            coordinator.OnPointerMoved(540.0, 16.0, nowMs: 2030);

            // Pointer exits before 150ms dwell completes
            bool hadSwell = coordinator.Cancel();
            Assert.True(hadSwell);
            Assert.False(coordinator.IsDwellActive);
            Assert.False(coordinator.IsHoverSwellActive);

            var (baseW, baseH) = coordinator.GetTargetSizeWithSwell(138.0, 42.0);
            Assert.Equal(138.0, baseW);
            Assert.Equal(42.0, baseH);

            // Stale dwell timer tick after exit must be ignored
            HoverDwellDecision decision = coordinator.EvaluateDwellElapsed(600.0, 14.0, nowMs: 2150, isPointerStillInside: false);
            Assert.Equal(HoverDwellDecision.Ignore, decision);
        }

        [Fact]
        public void HoverIntentCoordinator_FastSweepStillMovingAtDwellTick_DefersExpansionUntilSettled()
        {
            var coordinator = new HoverIntentCoordinator();

            coordinator.OnPointerEntered(400.0, 20.0, nowMs: 3000, animationsEnabled: true);
            // Sweeping at ~1000 DIPs/sec across a wide collapsed pill
            coordinator.OnPointerMoved(520.0, 20.0, nowMs: 3120);
            coordinator.OnPointerMoved(545.0, 20.0, nowMs: 3145);

            // At 150ms, cursor is still flying fast -> must NOT expand yet
            HoverDwellDecision fastDecision = coordinator.EvaluateDwellElapsed(
                xDip: 552.0,
                yDip: 20.0,
                nowMs: 3150,
                isPointerStillInside: true);

            Assert.Equal(HoverDwellDecision.RetryDwell, fastDecision);
            Assert.True(coordinator.IsDwellActive);

            // Cursor now settles on the pill for the retry dwell window -> expands
            HoverDwellDecision settledDecision = coordinator.EvaluateDwellElapsed(
                xDip: 553.0,
                yDip: 20.0,
                nowMs: 3300,
                isPointerStillInside: true);

            Assert.Equal(HoverDwellDecision.Expand, settledDecision);
            Assert.False(coordinator.IsDwellActive);
            Assert.False(coordinator.IsHoverSwellActive);
        }

        [Fact]
        public void HoverIntentCoordinator_FastApproachThenStopOnPill_ExpandsAtDwellCompletion()
        {
            var coordinator = new HoverIntentCoordinator();

            coordinator.OnPointerEntered(450.0, 20.0, nowMs: 4000, animationsEnabled: true);
            // User enters briskly then immediately brakes and rests at t=4040ms
            coordinator.OnPointerMoved(490.0, 20.0, nowMs: 4030);
            coordinator.OnPointerMoved(494.0, 20.0, nowMs: 4040);

            // By t=4150ms, cursor has rested for 110ms (>= StationarySettleWindowMs)
            HoverDwellDecision decision = coordinator.EvaluateDwellElapsed(
                xDip: 494.0,
                yDip: 20.0,
                nowMs: 4150,
                isPointerStillInside: true);

            Assert.Equal(HoverDwellDecision.Expand, decision);
        }

        [Fact]
        public void HoverIntentCoordinator_ReducedMotion_SuppressesHoverSwellWhilePreservingDwell()
        {
            var coordinator = new HoverIntentCoordinator();

            bool swellChanged = coordinator.OnPointerEntered(500.0, 20.0, nowMs: 5000, animationsEnabled: false);
            Assert.False(swellChanged);
            Assert.True(coordinator.IsDwellActive);
            Assert.False(coordinator.IsHoverSwellActive);

            var (w, h) = coordinator.GetTargetSizeWithSwell(138.0, 42.0);
            Assert.Equal(138.0, w);
            Assert.Equal(42.0, h);

            HoverDwellDecision decision = coordinator.EvaluateDwellElapsed(500.0, 20.0, nowMs: 5150, isPointerStillInside: true);
            Assert.Equal(HoverDwellDecision.Expand, decision);
        }

        [Fact]
        public void ContentFadePolicy_ColdStartShow_SeedsInitialVisualStateAndAppliesDelay()
        {
            ContentFadeSpec spec = ContentFadePolicy.ResolveFadeSpec(
                show: true,
                wasVisible: false,
                durationMs: 210,
                delayMs: 35,
                coldStartOffsetY: ContentFadePolicy.DefaultExpandedColdStartOffsetY,
                animationsEnabled: true);

            Assert.True(spec.Animate);
            Assert.True(spec.ApplyInitialState);
            Assert.Equal(0.0f, spec.InitialOpacity);
            Assert.Equal(-6.0f, spec.InitialOffsetY);
            Assert.Equal(1.0f, spec.TargetOpacity);
            Assert.Equal(0.0f, spec.TargetOffsetY);
            Assert.Equal(210, spec.DurationMs);
            Assert.Equal(35, spec.EffectiveDelayMs);
        }

        [Fact]
        public void ContentFadePolicy_MidFlightShowReversal_PreservesLiveCompositorStateWithZeroDelay()
        {
            ContentFadeSpec spec = ContentFadePolicy.ResolveFadeSpec(
                show: true,
                wasVisible: true,
                durationMs: 210,
                delayMs: 35,
                coldStartOffsetY: ContentFadePolicy.DefaultExpandedColdStartOffsetY,
                animationsEnabled: true);

            Assert.True(spec.Animate);
            Assert.False(spec.ApplyInitialState);
            Assert.Equal(1.0f, spec.TargetOpacity);
            Assert.Equal(0.0f, spec.TargetOffsetY);
            Assert.Equal(0, spec.EffectiveDelayMs);
        }

        [Fact]
        public void ContentFadePolicy_FadeOut_AnimatesFromLiveStateToHiddenTarget()
        {
            ContentFadeSpec spec = ContentFadePolicy.ResolveFadeSpec(
                show: false,
                wasVisible: true,
                durationMs: 115,
                delayMs: 0,
                coldStartOffsetY: ContentFadePolicy.DefaultExpandedColdStartOffsetY,
                animationsEnabled: true);

            Assert.True(spec.Animate);
            Assert.False(spec.ApplyInitialState);
            Assert.Equal(0.0f, spec.TargetOpacity);
            Assert.Equal(-5.0f, spec.TargetOffsetY);
            Assert.Equal(115, spec.DurationMs);
            Assert.Equal(0, spec.EffectiveDelayMs);
        }

        [Fact]
        public void ContentFadePolicy_ReducedMotion_ReturnsInstantFinalState()
        {
            ContentFadeSpec showSpec = ContentFadePolicy.ResolveFadeSpec(
                show: true,
                wasVisible: false,
                durationMs: 210,
                delayMs: 35,
                coldStartOffsetY: -6.0f,
                animationsEnabled: false);

            Assert.False(showSpec.Animate);
            Assert.Equal(1.0f, showSpec.TargetOpacity);
            Assert.Equal(0.0f, showSpec.TargetOffsetY);
            Assert.Equal(0, showSpec.DurationMs);

            ContentFadeSpec hideSpec = ContentFadePolicy.ResolveFadeSpec(
                show: false,
                wasVisible: true,
                durationMs: 115,
                delayMs: 0,
                coldStartOffsetY: -6.0f,
                animationsEnabled: false);

            Assert.False(hideSpec.Animate);
            Assert.Equal(0.0f, hideSpec.TargetOpacity);
            Assert.Equal(-5.0f, hideSpec.TargetOffsetY);
        }

        [Fact]
        public void ContentFadePolicy_VersionGuard_IgnoresStaleCompletionEventsDuringRapidToggles()
        {
            int version = 0;
            int expand1 = ++version;
            int collapse1 = ++version;
            int expand2 = ++version;
            int collapse2 = ++version;
            int expand3 = ++version;

            Assert.False(ContentFadePolicy.ShouldExecuteCompletion(version, expand1));
            Assert.False(ContentFadePolicy.ShouldExecuteCompletion(version, collapse1));
            Assert.False(ContentFadePolicy.ShouldExecuteCompletion(version, expand2));
            Assert.False(ContentFadePolicy.ShouldExecuteCompletion(version, collapse2));
            Assert.True(ContentFadePolicy.ShouldExecuteCompletion(version, expand3));
        }

        [Fact]
        public void MainWindowXaml_RetiresContentTranslateTransformsAndWiresPointerMoved()
        {
            string xamlPath = FindRepoFile("IslandOS.UI", "MainWindow.xaml");
            XDocument doc = XDocument.Load(xamlPath);

            var namedElements = doc.Descendants()
                .Select(e => e.Attribute(XamlNs + "Name")?.Value)
                .Where(n => !string.IsNullOrEmpty(n))
                .ToHashSet(StringComparer.Ordinal);

            Assert.DoesNotContain("ExpandedContentTransform", namedElements);
            Assert.DoesNotContain("CollapsedContentTransform", namedElements);

            XElement rootLayout = doc.Descendants()
                .FirstOrDefault(e => e.Attribute(XamlNs + "Name")?.Value == "RootLayout");
            Assert.NotNull(rootLayout);
            Assert.Equal("Island_PointerEntered", rootLayout.Attribute("PointerEntered")?.Value);
            Assert.Equal("Island_PointerMoved", rootLayout.Attribute("PointerMoved")?.Value);
            Assert.Equal("Island_PointerExited", rootLayout.Attribute("PointerExited")?.Value);
        }

        [Fact]
        public void MainWindowCodeBehind_UsesCompositionFadesHoverCoordinatorAndPreservesGuardrails()
        {
            string csPath = FindRepoFile("IslandOS.UI", "MainWindow.xaml.cs");
            string source = File.ReadAllText(csPath);

            // Composition animations & scoped batch guarded by _contentTransitionVersion
            Assert.Contains("ElementCompositionPreview.SetIsTranslationEnabled", source);
            Assert.Contains("CreateScalarKeyFrameAnimation()", source);
            Assert.Contains("CreateScopedBatch(CompositionBatchTypes.Animation)", source);
            Assert.Contains("visual.StartAnimation(\"Opacity\"", source);
            Assert.Contains("visual.StartAnimation(\"Translation.Y\"", source);
            Assert.Contains("ContentFadePolicy.ShouldExecuteCompletion(_contentTransitionVersion", source);

            // Retired XAML TranslateTransforms must not be referenced
            Assert.DoesNotContain("ExpandedContentTransform", source);
            Assert.DoesNotContain("CollapsedContentTransform", source);

            // Hover dwell & reduced motion
            Assert.Contains("HoverIntentCoordinator", source);
            Assert.Contains("_hoverExpandDwellTimer", source);
            Assert.Contains("AnimationsEnabled", source);

            // Guardrails: _expandOnClick default remains true and ApplyTargetContainerLayout defers RootGrid shrink
            Assert.Contains("private bool _expandOnClick = true;", source);
            Assert.Contains("bool deferGridShrink = !forceCollapsedSync && ExpandedContent.Visibility == Visibility.Visible;", source);
        }

        private static string ExtractMethodBody(string source, string signature)
        {
            int start = source.IndexOf(signature, StringComparison.Ordinal);
            Assert.True(start >= 0, $"Method signature not found: {signature}");

            int braceStart = source.IndexOf('{', start);
            Assert.True(braceStart >= 0, $"Opening brace not found for: {signature}");

            int depth = 0;
            for (int i = braceStart; i < source.Length; i++)
            {
                if (source[i] == '{')
                {
                    depth++;
                }
                else if (source[i] == '}')
                {
                    depth--;
                    if (depth == 0)
                    {
                        return source.Substring(braceStart, i - braceStart + 1);
                    }
                }
            }

            throw new InvalidOperationException($"Closing brace not found for: {signature}");
        }

        [Fact]
        public void Popups_FilterPassiveToolTipsAndResumeHoverCollapseOnClose()
        {
            string csPath = FindRepoFile("IslandOS.UI", "MainWindow.xaml.cs");
            string source = File.ReadAllText(csPath);

            string isInteractivePopup = ExtractMethodBody(source, "private static bool IsInteractivePopup(");
            Assert.Contains("popup.Child is ToolTip", isInteractivePopup);

            string hasOpenPopups = ExtractMethodBody(source, "private bool HasOpenPopups()");
            Assert.Contains("IsInteractivePopup(popups[i])", hasOpenPopups);

            string moreTabsHitTest = ExtractMethodBody(source, "private bool IsCursorOverMoreTabsOrFlyout(");
            Assert.Contains("IsInteractivePopup(popups[i])", moreTabsHitTest);

            string popupClosed = ExtractMethodBody(source, "private void WindowPopup_Closed(");
            Assert.Contains("ScheduleHoverCollapseIfCursorOutside();", popupClosed);

            string scheduleCollapse = ExtractMethodBody(source, "private void ScheduleHoverCollapseIfCursorOutside()");
            Assert.Contains("_hoverCollapseDelayTimer.Start();", scheduleCollapse);
            Assert.Contains("UiExceptionGuard.LogException(\"MainWindow.ScheduleHoverCollapseIfCursorOutside failed\"", scheduleCollapse);
        }

        [Fact]
        public void WinEventCallbacksRenderLoopAndHoverHandlers_HaveExceptionBoundariesAndAsyncForegroundCollapse()
        {
            string mainWindowPath = FindRepoFile("IslandOS.UI", "MainWindow.xaml.cs");
            string mainWindowSource = File.ReadAllText(mainWindowPath);

            string expandedFgHook = ExtractMethodBody(mainWindowSource, "private void OnExpandedForegroundWinEvent(");
            Assert.Contains("try", expandedFgHook);
            Assert.Contains("catch (Exception ex)", expandedFgHook);
            Assert.Contains("DispatcherQueue?.TryEnqueue(", expandedFgHook);
            Assert.Contains("UiExceptionGuard.LogException(\"MainWindow.OnExpandedForegroundWinEvent failed\"", expandedFgHook);

            string[] mainWindowGuardedMethods =
            {
                "private void OnTopMostForegroundWinEvent(",
                "private void OnTopLineWinEvent(",
                "private void OnCompositionRendering(",
                "private void ApplyPillRegionAndVisuals(",
                "private void AnimateLayer(",
                "private void Island_PointerEntered(",
                "private void Island_PointerMoved(",
                "private void HoverExpandDwellTimer_Tick(",
                "private void Island_PointerExited(",
                "private void HoverCollapseDelayTimer_Tick(",
                "private void HoverTabSwitchTimer_Tick(",
                "private void MoreTabsHoverOpenTimer_Tick(",
                "private void MoreTabsHoverCloseTimer_Tick(",
                "private void DragExpandDwellTimer_Tick("
            };

            foreach (string signature in mainWindowGuardedMethods)
            {
                string body = ExtractMethodBody(mainWindowSource, signature);
                Assert.True(body.Contains("try", StringComparison.Ordinal) && body.Contains("catch (Exception ex)", StringComparison.Ordinal),
                    $"Expected try/catch (Exception ex) boundary in {signature}");
            }

            string onRendering = ExtractMethodBody(mainWindowSource, "private void OnCompositionRendering(");
            Assert.Contains("StopSpringAnimation();", onRendering);

            string trayMonitorPath = FindRepoFile("IslandOS.UI", "BackgroundTrayTransitionMonitor.cs");
            string trayMonitorSource = File.ReadAllText(trayMonitorPath);
            string trayOnWinEvent = ExtractMethodBody(trayMonitorSource, "private void OnWinEvent(");
            Assert.Contains("try", trayOnWinEvent);
            Assert.Contains("catch (Exception ex)", trayOnWinEvent);
            Assert.Contains("UiExceptionGuard.LogException(\"BackgroundTrayTransitionMonitor.OnWinEvent failed\"", trayOnWinEvent);
        }

        [Fact]
        public void CaptionAndActivePillHoverTracking_AndPartialMonitorsAreConfigured()
        {
            string mainWindowPath = FindRepoFile("IslandOS.UI", "MainWindow.xaml.cs");
            string mainWindowSource = File.ReadAllText(mainWindowPath);

            string ensureNc = ExtractMethodBody(mainWindowSource, "private void EnsureNonClientInputSource()");
            Assert.Contains("ClearRegionRects(NonClientRegionKind.Caption);", ensureNc);

            string updatePassthrough = ExtractMethodBody(mainWindowSource, "private void UpdateCompositorPassthroughRegions(");
            Assert.Contains("ClearRegionRects(NonClientRegionKind.Caption);", updatePassthrough);

            string pointerEntered = ExtractMethodBody(mainWindowSource, "private void Island_PointerEntered(");
            Assert.Contains("if (!IsCursorInsideActivePill()) return;", pointerEntered);

            string pointerMoved = ExtractMethodBody(mainWindowSource, "private void Island_PointerMoved(");
            Assert.Contains("IsCursorInsideActivePill()", pointerMoved);
            Assert.Contains("Island_PointerEntered(sender, e);", pointerMoved);
            Assert.Contains("CancelPendingHoverExpand(recalculateSize: true);", pointerMoved);
            Assert.Contains("ScheduleHoverCollapseIfCursorOutside();", pointerMoved);

            string trayMonitorSource = File.ReadAllText(FindRepoFile("IslandOS.UI", "BackgroundTrayTransitionMonitor.cs"));
            Assert.Contains("public sealed partial class BackgroundTrayTransitionMonitor : IDisposable", trayMonitorSource);

            string screenshotMonitorSource = File.ReadAllText(FindRepoFile("IslandOS.UI", "ScreenshotCueMonitor.cs"));
            Assert.Contains("public sealed partial class ScreenshotCueMonitor : IDisposable", screenshotMonitorSource);
        }
    }
}
