using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using IslandOS.UI;
using Xunit;

namespace IslandOS.Tests
{
    public sealed class IslandLayoutMathTests
    {
        [Fact]
        public void ShouldUpdateGdiRegion_ReturnsFalse_WhenAllFiveValuesMatch()
        {
            bool shouldUpdate = IslandLayoutMath.ShouldUpdateGdiRegion(
                left: 221, top: 0, width: 138, height: 42, cornerDiameterPx: 42,
                lastLeft: 221, lastTop: 0, lastWidth: 138, lastHeight: 42, lastCornerDiameterPx: 42);

            Assert.False(shouldUpdate);
        }

        [Fact]
        public void ShouldUpdateGdiRegion_ReturnsTrue_WhenCacheIsSentinelInitialized()
        {
            bool shouldUpdate = IslandLayoutMath.ShouldUpdateGdiRegion(
                left: 221, top: 0, width: 138, height: 42, cornerDiameterPx: 42,
                lastLeft: -1, lastTop: -1, lastWidth: -1, lastHeight: -1, lastCornerDiameterPx: -1);

            Assert.True(shouldUpdate);
        }

        [Theory]
        [InlineData(220, 0, 138, 42, 42)] // Left changed
        [InlineData(221, 1, 138, 42, 42)] // Top changed
        [InlineData(221, 0, 139, 42, 42)] // Width changed
        [InlineData(221, 0, 138, 43, 42)] // Height changed
        [InlineData(221, 0, 138, 42, 44)] // Corner diameter changed
        public void ShouldUpdateGdiRegion_ReturnsTrue_WhenAnyTupleValueDiffers(
            int left, int top, int width, int height, int cornerDiameterPx)
        {
            bool shouldUpdate = IslandLayoutMath.ShouldUpdateGdiRegion(
                left, top, width, height, cornerDiameterPx,
                lastLeft: 221, lastTop: 0, lastWidth: 138, lastHeight: 42, lastCornerDiameterPx: 42);

            Assert.True(shouldUpdate);
        }

        [Fact]
        public void ComputePillRegionBounds_SkipsUpdateForSubPixelSpringTail()
        {
            // During the final frames of spring settling, sub-pixel DIP changes round to the same physical pixels.
            var frame1 = IslandLayoutMath.ComputePillRegionBounds(
                widthDip: 500.12, heightDip: 320.08, radiusDip: 24.04, dpiScale: 1.0, canvasWidthPx: 580);
            var frame2 = IslandLayoutMath.ComputePillRegionBounds(
                widthDip: 500.02, heightDip: 320.01, radiusDip: 24.01, dpiScale: 1.0, canvasWidthPx: 580);

            Assert.Equal(frame1, frame2);
            Assert.False(IslandLayoutMath.ShouldUpdateGdiRegion(
                frame2.Left, frame2.Top, frame2.Width, frame2.Height, frame2.CornerDiameterPx,
                frame1.Left, frame1.Top, frame1.Width, frame1.Height, frame1.CornerDiameterPx));
        }

        [Fact]
        public void ComputePillRegionBounds_ScalesAndCentersCorrectlyAcrossDpi()
        {
            // At 150% DPI, canvas width = round(580 * 1.5) = 870, pill width = round(500 * 1.5) = 750.
            var bounds = IslandLayoutMath.ComputePillRegionBounds(
                widthDip: 500, heightDip: 300, radiusDip: 24, dpiScale: 1.5, canvasWidthPx: 870);

            Assert.Equal(60, bounds.Left);
            Assert.Equal(0, bounds.Top);
            Assert.Equal(750, bounds.Width);
            Assert.Equal(450, bounds.Height);
            Assert.Equal(72, bounds.CornerDiameterPx);
        }

        [Fact]
        public void ComputePillRegionBounds_ClampsDimensionsAndRadius()
        {
            var small = IslandLayoutMath.ComputePillRegionBounds(
                widthDip: 40, heightDip: 4, radiusDip: 30, dpiScale: 1.0, canvasWidthPx: 580);

            Assert.Equal(96, small.Width);
            Assert.Equal(8, small.Height);
            // Radius clamped to min(96, 8)/2 = 4 -> diameter 8
            Assert.Equal(8, small.CornerDiameterPx);

            var large = IslandLayoutMath.ComputePillRegionBounds(
                widthDip: 900, heightDip: 700, radiusDip: 1, dpiScale: 1.0, canvasWidthPx: 580);

            Assert.Equal(580, large.Width);
            Assert.Equal(480, large.Height);
            Assert.Equal(0, large.Left);
            // Radius clamped to min 4 -> diameter 8
            Assert.Equal(8, large.CornerDiameterPx);
        }

        [Fact]
        public void ComputePillRegionBounds_SupportsCrisp8pxCollapsedRectangleAndTopLine()
        {
            var collapsed = IslandLayoutMath.ComputePillRegionBounds(
                widthDip: 142, heightDip: 42, radiusDip: 8, dpiScale: 1.25, canvasWidthPx: 725);
            Assert.Equal(178, collapsed.Width);
            Assert.Equal(52, collapsed.Height);
            Assert.Equal(20, collapsed.CornerDiameterPx);

            var topLine = IslandLayoutMath.ComputePillRegionBounds(
                widthDip: 116, heightDip: 9, radiusDip: 4, dpiScale: 1.0, canvasWidthPx: 580);
            Assert.Equal(116, topLine.Width);
            Assert.Equal(9, topLine.Height);
            Assert.Equal(8, topLine.CornerDiameterPx);
        }

        [Theory]
        [InlineData(false, false, false, true)]
        [InlineData(true, false, false, false)]
        [InlineData(false, true, false, false)]
        [InlineData(false, false, true, false)]
        public void ShouldUseCompactHwnd_OnlyWhenCollapsedAndSettled(
            bool isExpanded, bool isNotificationShowing, bool isAnimating, bool expected)
        {
            Assert.Equal(expected, IslandLayoutMath.ShouldUseCompactHwnd(isExpanded, isNotificationShowing, isAnimating));
        }

        [Theory]
        [InlineData(false, true)]
        [InlineData(true, false)]
        public void ShouldUseDwmSettledHwnd_TrueOnlyWhenNotAnimating(bool isAnimating, bool expected)
        {
            Assert.Equal(expected, IslandLayoutMath.ShouldUseDwmSettledHwnd(isAnimating));
        }

        [Theory]
        [InlineData(50, 120)]    // Below minimum -> clamped to 120
        [InlineData(116, 120)]   // Boundary (116 + 4 = 120)
        [InlineData(250, 254)]   // Normal (+4 padding)
        [InlineData(451, 455)]   // Upper boundary (451 + 4 = 455)
        [InlineData(600, 455)]   // Above maximum -> clamped to 455
        public void ClampExpandedHeight_AppliesPaddingAndBounds(double inputHeight, double expected)
        {
            Assert.Equal(expected, IslandLayoutMath.ClampExpandedHeight(inputHeight));
        }

        [Theory]
        [InlineData(250.0, 250.0, false)]
        [InlineData(250.49, 250.0, false)]
        [InlineData(250.5, 250.0, false)]
        [InlineData(249.5, 250.0, false)]
        [InlineData(250.51, 250.0, true)]
        [InlineData(249.49, 250.0, true)]
        public void ShouldUpdateExpandedHeight_RespectsHalfDipThreshold(
            double newHeight, double currentTargetHeight, bool expected)
        {
            Assert.Equal(expected, IslandLayoutMath.ShouldUpdateExpandedHeight(newHeight, currentTargetHeight));
        }

        [Fact]
        public void ShouldApplyExpandedSizeChanged_IgnoresCollapsedOrHiddenState()
        {
            bool collapsedResult = IslandLayoutMath.ShouldApplyExpandedSizeChanged(
                isExpanded: false,
                isExpandedContentVisible: true,
                newContentHeight: 300,
                verticalMargin: 32,
                currentTargetHeight: 200,
                out double collapsedTarget);

            Assert.False(collapsedResult);
            Assert.Equal(200, collapsedTarget);

            bool hiddenResult = IslandLayoutMath.ShouldApplyExpandedSizeChanged(
                isExpanded: true,
                isExpandedContentVisible: false,
                newContentHeight: 300,
                verticalMargin: 32,
                currentTargetHeight: 200,
                out double hiddenTarget);

            Assert.False(hiddenResult);
            Assert.Equal(200, hiddenTarget);
        }

        [Fact]
        public void ShouldApplyExpandedSizeChanged_SkipsSubHalfDipDeltaAndAppliesRealGrowth()
        {
            // Initial measure: contentHeight = 200, verticalMargin = 32 -> 200 + 32 + 4 = 236
            bool subThreshold = IslandLayoutMath.ShouldApplyExpandedSizeChanged(
                isExpanded: true,
                isExpandedContentVisible: true,
                newContentHeight: 200.4,
                verticalMargin: 32,
                currentTargetHeight: 236,
                out double sameTarget);

            Assert.False(subThreshold);
            Assert.Equal(236.4, sameTarget, precision: 3);

            // Adding a task item grows content by 44 DIPs -> 244 + 32 + 4 = 280
            bool grown = IslandLayoutMath.ShouldApplyExpandedSizeChanged(
                isExpanded: true,
                isExpandedContentVisible: true,
                newContentHeight: 244,
                verticalMargin: 32,
                currentTargetHeight: 236,
                out double newTarget);

            Assert.True(grown);
            Assert.Equal(280, newTarget);
        }

        [Fact]
        public void ComputeBadgeRailWidth_SumsVisibleBadgesAndInterBadgeSpacing()
        {
            Assert.Equal(0, IslandLayoutMath.ComputeBadgeRailWidth(CollapsedStatusBadgesState.None));

            var single = new CollapsedStatusBadgesState(
                ShowRamBadge: true,
                ShowDataGuardBadge: false,
                ShowVoicePromptBadge: false,
                ShowUpdateBadge: false,
                ShowPomodoroBadge: false,
                ShowTaskBadge: false);
            Assert.Equal(IslandLayoutMath.RamBadgeWidthDip, IslandLayoutMath.ComputeBadgeRailWidth(single));

            var allSix = new CollapsedStatusBadgesState(
                ShowRamBadge: true,
                ShowDataGuardBadge: true,
                ShowVoicePromptBadge: true,
                ShowUpdateBadge: true,
                ShowPomodoroBadge: true,
                ShowTaskBadge: true);
            double expectedAllSix =
                IslandLayoutMath.RamBadgeWidthDip
                + IslandLayoutMath.DataGuardBadgeWidthDip
                + IslandLayoutMath.VoicePromptBadgeWidthDip
                + IslandLayoutMath.UpdateBadgeWidthDip
                + IslandLayoutMath.PomodoroBadgeWidthDip
                + IslandLayoutMath.TaskBadgeWidthDip
                + (5 * IslandLayoutMath.BadgeRailItemSpacingDip);

            Assert.Equal(6, allSix.VisibleCount);
            Assert.Equal(expectedAllSix, IslandLayoutMath.ComputeBadgeRailWidth(allSix));
        }

        [Fact]
        public void ComputeCollapsedDefaultWidth_FitsThreeToSixBadgesWithoutClippingWithinCanvas()
        {
            // Idle (0 badges) keeps the 142 DIP baseline.
            Assert.Equal(
                IslandLayoutMath.MinCollapsedDefaultWidthDip,
                IslandLayoutMath.ComputeCollapsedDefaultWidth(CollapsedStatusBadgesState.None));

            // 3 compact icon-first badges (RAM + Update + Pomodoro) now fit well under 318 DIP.
            var threeWide = new CollapsedStatusBadgesState(
                ShowRamBadge: true,
                ShowDataGuardBadge: false,
                ShowVoicePromptBadge: false,
                ShowUpdateBadge: true,
                ShowPomodoroBadge: true,
                ShowTaskBadge: false);
            double threeWideWidth = IslandLayoutMath.ComputeCollapsedDefaultWidth(threeWide);
            double threeWideRequired =
                IslandLayoutMath.CollapsedHorizontalPaddingDip
                + IslandLayoutMath.CollapsedIdlePrimaryWidthDip
                + IslandLayoutMath.PrimaryToBadgeRailSpacingDip
                + IslandLayoutMath.ComputeBadgeRailWidth(threeWide);

            Assert.Equal(threeWideRequired, threeWideWidth);
            Assert.True(threeWideWidth < 318);
            Assert.True(threeWideWidth <= IslandLayoutMath.DefaultCanvasLogicalWidth);

            // All 6 badges exceed the old 318 DIP cap without clipping and stay within the 580 DIP canvas.
            var allSix = new CollapsedStatusBadgesState(true, true, true, true, true, true);
            double allSixWidth = IslandLayoutMath.ComputeCollapsedDefaultWidth(allSix);
            double allSixRequired =
                IslandLayoutMath.CollapsedHorizontalPaddingDip
                + IslandLayoutMath.CollapsedIdlePrimaryWidthDip
                + IslandLayoutMath.PrimaryToBadgeRailSpacingDip
                + IslandLayoutMath.ComputeBadgeRailWidth(allSix);

            Assert.True(allSixWidth > 318);
            Assert.Equal(allSixRequired, allSixWidth);
            Assert.True(allSixWidth <= IslandLayoutMath.DefaultCanvasLogicalWidth);
        }

        [Fact]
        public void ComputeCollapsedMediaLayout_PreservesBaselineAndExpandsForBadgesWithTitleCompaction()
        {
            // Baseline media without badges.
            var mediaOnlyNoTitle = IslandLayoutMath.ComputeCollapsedMediaLayout(false, CollapsedStatusBadgesState.None);
            Assert.Equal(IslandLayoutMath.MinCollapsedMediaNoTitleWidthDip, mediaOnlyNoTitle.TargetWidthDip);
            Assert.Equal(IslandLayoutMath.DefaultMediaTrackTitleMaxWidthDip, mediaOnlyNoTitle.TrackTitleMaxWidthDip);

            var mediaOnlyWithTitle = IslandLayoutMath.ComputeCollapsedMediaLayout(true, CollapsedStatusBadgesState.None);
            Assert.Equal(IslandLayoutMath.MinCollapsedMediaWithTitleWidthDip, mediaOnlyWithTitle.TargetWidthDip);
            Assert.Equal(IslandLayoutMath.DefaultMediaTrackTitleMaxWidthDip, mediaOnlyWithTitle.TrackTitleMaxWidthDip);

            // Media + Pomodoro timer badge keeps full track title width and widens to fit both.
            var pomodoroOnly = new CollapsedStatusBadgesState(false, false, false, false, ShowPomodoroBadge: true, false);
            var mediaWithPomodoro = IslandLayoutMath.ComputeCollapsedMediaLayout(true, pomodoroOnly);
            Assert.Equal(IslandLayoutMath.DefaultMediaTrackTitleMaxWidthDip, mediaWithPomodoro.TrackTitleMaxWidthDip);
            Assert.True(mediaWithPomodoro.TargetWidthDip > mediaOnlyWithTitle.TargetWidthDip);
            Assert.True(mediaWithPomodoro.TargetWidthDip <= IslandLayoutMath.DefaultCanvasLogicalWidth);

            // Media + 2 badges compacts track title max width below default 110 DIPs.
            var twoBadges = new CollapsedStatusBadgesState(true, false, false, false, true, false);
            var mediaWithTwo = IslandLayoutMath.ComputeCollapsedMediaLayout(true, twoBadges);
            Assert.True(mediaWithTwo.TrackTitleMaxWidthDip < IslandLayoutMath.DefaultMediaTrackTitleMaxWidthDip);
            Assert.True(mediaWithTwo.TrackTitleMaxWidthDip >= IslandLayoutMath.MinMediaTrackTitleMaxWidthDip);
            Assert.True(mediaWithTwo.TargetWidthDip <= IslandLayoutMath.DefaultCanvasLogicalWidth);

            // Media + all 6 badges fits every badge and compacted title inside 580 DIPs.
            var allSix = new CollapsedStatusBadgesState(true, true, true, true, true, true);
            var mediaWithAllSix = IslandLayoutMath.ComputeCollapsedMediaLayout(true, allSix);
            double expectedTotal =
                IslandLayoutMath.CollapsedHorizontalPaddingDip
                + IslandLayoutMath.CollapsedMediaChromeWidthDip
                + mediaWithAllSix.TrackTitleMaxWidthDip
                + IslandLayoutMath.PrimaryToBadgeRailSpacingDip
                + IslandLayoutMath.ComputeBadgeRailWidth(allSix);

            Assert.Equal(expectedTotal, mediaWithAllSix.TargetWidthDip);
            Assert.True(mediaWithAllSix.TargetWidthDip <= IslandLayoutMath.DefaultCanvasLogicalWidth);

            // Tighter canvas bound forces additional title compaction so total width never exceeds canvasLogicalW.
            var tightMedia = IslandLayoutMath.ComputeCollapsedMediaLayout(true, allSix, canvasLogicalW: 420);
            Assert.True(tightMedia.TargetWidthDip <= 420);
            Assert.True(tightMedia.TrackTitleMaxWidthDip < mediaWithAllSix.TrackTitleMaxWidthDip);
        }

        [Fact]
        public void ShouldUseCollapsedTopLine_ReturnsTrueOnlyWhenTopEdgeLineIsIdle()
        {
            Assert.True(IslandLayoutMath.ShouldUseCollapsedTopLine(
                isTopEdgeLineStyle: true,
                isExpanded: false,
                isNotificationShowing: false,
                isRecordingActive: false,
                isVoiceListeningActive: false,
                isOsdHudActive: false,
                isDeviceAlertActive: false,
                isBatteryAlertActive: false,
                isTimerRunning: false,
                isHighRamWarningActive: false,
                isDataGuardActive: false,
                isUpdateReadyToInstall: false,
                isMediaPlaying: false));

            // FloatingPill mode never activates TopEdgeLine.
            Assert.False(IslandLayoutMath.ShouldUseCollapsedTopLine(
                isTopEdgeLineStyle: false,
                isExpanded: false,
                isNotificationShowing: false,
                isRecordingActive: false,
                isVoiceListeningActive: false,
                isOsdHudActive: false,
                isDeviceAlertActive: false,
                isBatteryAlertActive: false,
                isTimerRunning: false,
                isHighRamWarningActive: false,
                isDataGuardActive: false,
                isUpdateReadyToInstall: false,
                isMediaPlaying: false));

            // Active clipboard confirmation chip must promote out of TopEdgeLine for dark pill contrast.
            Assert.False(IslandLayoutMath.ShouldUseCollapsedTopLine(
                isTopEdgeLineStyle: true,
                isExpanded: false,
                isNotificationShowing: false,
                isRecordingActive: false,
                isVoiceListeningActive: false,
                isOsdHudActive: false,
                isDeviceAlertActive: false,
                isBatteryAlertActive: false,
                isTimerRunning: false,
                isHighRamWarningActive: false,
                isDataGuardActive: false,
                isUpdateReadyToInstall: false,
                isMediaPlaying: false,
                isClipboardChipActive: true));
        }

        [Theory]
        [InlineData(true, false, false, false, false, false, false, false, false, false, false, false)] // Expanded
        [InlineData(false, true, false, false, false, false, false, false, false, false, false, false)] // Notification
        [InlineData(false, false, true, false, false, false, false, false, false, false, false, false)] // Recording
        [InlineData(false, false, false, true, false, false, false, false, false, false, false, false)] // Voice listening
        [InlineData(false, false, false, false, true, false, false, false, false, false, false, false)] // OSD HUD
        [InlineData(false, false, false, false, false, true, false, false, false, false, false, false)] // Device alert
        [InlineData(false, false, false, false, false, false, true, false, false, false, false, false)] // Battery alert
        [InlineData(false, false, false, false, false, false, false, true, false, false, false, false)] // Timer running
        [InlineData(false, false, false, false, false, false, false, false, true, false, false, false)] // High RAM warning
        [InlineData(false, false, false, false, false, false, false, false, false, true, false, false)] // Data Guard active
        [InlineData(false, false, false, false, false, false, false, false, false, false, true, false)] // Update ready
        [InlineData(false, false, false, false, false, false, false, false, false, false, false, true)] // Media playing
        public void ShouldUseCollapsedTopLine_PromotesToPill_WhenAnyUrgentBadgeMediaOrOverlayIsActive(
            bool isExpanded,
            bool isNotificationShowing,
            bool isRecordingActive,
            bool isVoiceListeningActive,
            bool isOsdHudActive,
            bool isDeviceAlertActive,
            bool isBatteryAlertActive,
            bool isTimerRunning,
            bool isHighRamWarningActive,
            bool isDataGuardActive,
            bool isUpdateReadyToInstall,
            bool isMediaPlaying)
        {
            Assert.False(IslandLayoutMath.ShouldUseCollapsedTopLine(
                isTopEdgeLineStyle: true,
                isExpanded,
                isNotificationShowing,
                isRecordingActive,
                isVoiceListeningActive,
                isOsdHudActive,
                isDeviceAlertActive,
                isBatteryAlertActive,
                isTimerRunning,
                isHighRamWarningActive,
                isDataGuardActive,
                isUpdateReadyToInstall,
                isMediaPlaying));
        }

        [Fact]
        public void MainWindowXaml_DecouplesPersistentBadgesIntoSharedCollapsedStatusBadgeRail()
        {
            string repoRoot = FindRepoRoot();
            XDocument doc = XDocument.Load(Path.Combine(repoRoot, "IslandOS.UI", "MainWindow.xaml"));
            XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";

            XElement collapsedContent = doc.Descendants().First(e => e.Attribute(x + "Name")?.Value == "CollapsedContent");
            XElement defaultState = collapsedContent.Descendants().First(e => e.Attribute(x + "Name")?.Value == "CollapsedDefaultState");
            XElement badgeRail = collapsedContent.Descendants().First(e => e.Attribute(x + "Name")?.Value == "CollapsedStatusBadgeRail");

            string[] expectedBadges =
            {
                "CollapsedRamIndicator",
                "CollapsedDataGuardIndicator",
                "CollapsedVoicePromptBtn",
                "CollapsedUpdateIndicator",
                "CollapsedPomodoroIndicator",
                "CollapsedTaskIndicator"
            };

            foreach (string badgeName in expectedBadges)
            {
                Assert.Contains(badgeRail.Elements(), e => e.Attribute(x + "Name")?.Value == badgeName);
                Assert.DoesNotContain(defaultState.Descendants(), e => e.Attribute(x + "Name")?.Value == badgeName);
            }

            // CollapsedExpandButton must precede the badge rail in CollapsedContent so interactive badge buttons retain hit-test/focus precedence.
            var orderedNames = collapsedContent.Descendants()
                .Select(e => e.Attribute(x + "Name")?.Value)
                .Where(n => n != null)
                .ToList();
            int expandIdx = orderedNames.IndexOf("CollapsedExpandButton");
            int railIdx = orderedNames.IndexOf("CollapsedStatusBadgeRail");
            Assert.True(expandIdx >= 0 && railIdx > expandIdx);
        }

        private static string FindRepoRoot()
        {
            DirectoryInfo dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "IslandOS.UI", "MainWindow.xaml")))
                {
                    return dir.FullName;
                }
                dir = dir.Parent;
            }
            throw new DirectoryNotFoundException("Could not locate IslandOS repository root.");
        }

        [Fact]
        public void ComputePillClipBounds_CentersAcrossPillStates()
        {
            var collapsed = IslandLayoutMath.ComputePillClipBounds(widthDip: 142, heightDip: 42, radiusDip: 8);
            Assert.Equal(219f, collapsed.LeftDip, precision: 3);
            Assert.Equal(0f, collapsed.TopDip, precision: 3);
            Assert.Equal(142f, collapsed.WidthDip, precision: 3);
            Assert.Equal(42f, collapsed.HeightDip, precision: 3);
            Assert.Equal(8f, collapsed.CornerRadiusDip, precision: 3);

            var topLine = IslandLayoutMath.ComputePillClipBounds(widthDip: 116, heightDip: 9, radiusDip: 4);
            Assert.Equal(232f, topLine.LeftDip, precision: 3);
            Assert.Equal(0f, topLine.TopDip, precision: 3);
            Assert.Equal(116f, topLine.WidthDip, precision: 3);
            Assert.Equal(9f, topLine.HeightDip, precision: 3);
            Assert.Equal(4f, topLine.CornerRadiusDip, precision: 3);

            var notification = IslandLayoutMath.ComputePillClipBounds(widthDip: 410, heightDip: 84, radiusDip: 8);
            Assert.Equal(85f, notification.LeftDip, precision: 3);
            Assert.Equal(410f, notification.WidthDip, precision: 3);
            Assert.Equal(84f, notification.HeightDip, precision: 3);
            Assert.Equal(8f, notification.CornerRadiusDip, precision: 3);

            var expanded = IslandLayoutMath.ComputePillClipBounds(widthDip: 516, heightDip: 340, radiusDip: 8);
            Assert.Equal(32f, expanded.LeftDip, precision: 3);
            Assert.Equal(516f, expanded.WidthDip, precision: 3);
            Assert.Equal(340f, expanded.HeightDip, precision: 3);
            Assert.Equal(8f, expanded.CornerRadiusDip, precision: 3);
        }

        [Fact]
        public void ComputePillClipBounds_ClampsDimensionsAndCornerRadius()
        {
            var small = IslandLayoutMath.ComputePillClipBounds(widthDip: 40, heightDip: 4, radiusDip: 30);
            Assert.Equal(242f, small.LeftDip, precision: 3);
            Assert.Equal(96f, small.WidthDip, precision: 3);
            Assert.Equal(8f, small.HeightDip, precision: 3);
            Assert.Equal(4f, small.CornerRadiusDip, precision: 3);

            var large = IslandLayoutMath.ComputePillClipBounds(widthDip: 900, heightDip: 700, radiusDip: 1);
            Assert.Equal(0f, large.LeftDip, precision: 3);
            Assert.Equal(580f, large.WidthDip, precision: 3);
            Assert.Equal(480f, large.HeightDip, precision: 3);
            Assert.Equal(4f, large.CornerRadiusDip, precision: 3);
        }

        [Fact]
        public void ShouldUpdatePillClip_SkipsSubEpsilonDeltasAndDetectsRealChanges()
        {
            var baseClip = new PillClipBounds(219f, 0f, 142f, 42f, 8f);
            var subEpsilon = new PillClipBounds(219.004f, 0f, 141.996f, 42.005f, 8.004f);

            Assert.False(IslandLayoutMath.ShouldUpdatePillClip(baseClip, baseClip));
            Assert.False(IslandLayoutMath.ShouldUpdatePillClip(subEpsilon, baseClip));

            Assert.True(IslandLayoutMath.ShouldUpdatePillClip(baseClip with { LeftDip = 219.1f }, baseClip));
            Assert.True(IslandLayoutMath.ShouldUpdatePillClip(baseClip with { TopDip = 0.1f }, baseClip));
            Assert.True(IslandLayoutMath.ShouldUpdatePillClip(baseClip with { WidthDip = 142.1f }, baseClip));
            Assert.True(IslandLayoutMath.ShouldUpdatePillClip(baseClip with { HeightDip = 42.1f }, baseClip));
            Assert.True(IslandLayoutMath.ShouldUpdatePillClip(baseClip with { CornerRadiusDip = 8.1f }, baseClip));
        }

        [Theory]
        [InlineData(1.0, 580, 219, 0, 142, 42)]
        [InlineData(1.25, 725, 273, 0, 178, 52)]
        [InlineData(1.5, 870, 328, 0, 213, 63)]
        public void IsPointInsidePillBounds_MatchesDpiScaledHitRect(
            double dpiScale,
            int canvasWidthPx,
            int expectedLeft,
            int expectedTop,
            int expectedWidth,
            int expectedHeight)
        {
            var bounds = IslandLayoutMath.ComputePillRegionBounds(
                widthDip: 142, heightDip: 42, radiusDip: 8, dpiScale: dpiScale, canvasWidthPx: canvasWidthPx);

            Assert.Equal(expectedLeft, bounds.Left);
            Assert.Equal(expectedTop, bounds.Top);
            Assert.Equal(expectedWidth, bounds.Width);
            Assert.Equal(expectedHeight, bounds.Height);

            const int canvasX = 500;
            const int canvasY = 12;
            int pillLeft = canvasX + bounds.Left;
            int pillTop = canvasY + bounds.Top;

            Assert.True(IslandLayoutMath.IsPointInsidePillBounds(pillLeft, pillTop, pillLeft, pillTop, bounds.Width, bounds.Height));
            Assert.True(IslandLayoutMath.IsPointInsidePillBounds(pillLeft + bounds.Width - 1, pillTop + bounds.Height - 1, pillLeft, pillTop, bounds.Width, bounds.Height));
            Assert.False(IslandLayoutMath.IsPointInsidePillBounds(pillLeft - 1, pillTop, pillLeft, pillTop, bounds.Width, bounds.Height));
            Assert.False(IslandLayoutMath.IsPointInsidePillBounds(pillLeft + bounds.Width, pillTop, pillLeft, pillTop, bounds.Width, bounds.Height));
            Assert.False(IslandLayoutMath.IsPointInsidePillBounds(pillLeft, pillTop - 1, pillLeft, pillTop, bounds.Width, bounds.Height));
            Assert.False(IslandLayoutMath.IsPointInsidePillBounds(pillLeft, pillTop + bounds.Height, pillLeft, pillTop, bounds.Width, bounds.Height));
            Assert.False(IslandLayoutMath.IsPointInsidePillBounds(pillLeft, pillTop, pillLeft, pillTop, 0, bounds.Height));
        }

        [Fact]
        public void IsSpringSettled_ReturnsTrue_WhenDimensionsMatchTargetsWithZeroVelocity()
        {
            bool settled = IslandLayoutMath.IsSpringSettled(
                currentWidth: 142, targetWidth: 142, velocityWidth: 0,
                currentHeight: 42, targetHeight: 42, velocityHeight: 0,
                currentRadius: 8, targetRadius: 8, velocityRadius: 0);

            Assert.True(settled);
        }

        [Theory]
        [InlineData(0.24, 0.0, 0.24, 0.0, 0.19, 0.0)]
        [InlineData(-0.24, 0.0, -0.24, 0.0, -0.19, 0.0)]
        [InlineData(0.1, 2.49, -0.1, -2.49, 0.05, 2.49)]
        [InlineData(0.0, -2.49, 0.0, 2.49, 0.0, -2.49)]
        public void IsSpringSettled_ReturnsTrue_WhenDeltasAndVelocitiesAreBelowThresholds(
            double dw, double vw, double dh, double vh, double dr, double vr)
        {
            bool settled = IslandLayoutMath.IsSpringSettled(
                currentWidth: 252 + dw, targetWidth: 252, velocityWidth: vw,
                currentHeight: 42 + dh, targetHeight: 42, velocityHeight: vh,
                currentRadius: 8 + dr, targetRadius: 8, velocityRadius: vr);

            Assert.True(settled);
        }

        [Theory]
        [InlineData(0.25, 0.0, 0.0, 0.0, 0.0, 0.0)]   // Width at boundary
        [InlineData(-0.25, 0.0, 0.0, 0.0, 0.0, 0.0)]  // Negative width at boundary
        [InlineData(1.0, 0.0, 0.0, 0.0, 0.0, 0.0)]    // Width above threshold
        [InlineData(0.0, 0.0, 0.25, 0.0, 0.0, 0.0)]   // Height at boundary
        [InlineData(0.0, 0.0, -0.25, 0.0, 0.0, 0.0)]  // Negative height at boundary
        [InlineData(0.0, 0.0, 1.0, 0.0, 0.0, 0.0)]    // Height above threshold
        [InlineData(0.0, 0.0, 0.0, 0.0, 0.2, 0.0)]    // Radius at boundary
        [InlineData(0.0, 0.0, 0.0, 0.0, -0.2, 0.0)]   // Negative radius at boundary
        [InlineData(0.0, 0.0, 0.0, 0.0, 0.5, 0.0)]    // Radius above threshold
        [InlineData(0.0, 2.5, 0.0, 0.0, 0.0, 0.0)]    // Width velocity at boundary
        [InlineData(0.0, -2.5, 0.0, 0.0, 0.0, 0.0)]   // Negative width velocity at boundary
        [InlineData(0.0, 0.0, 0.0, 2.5, 0.0, 0.0)]    // Height velocity at boundary
        [InlineData(0.0, 0.0, 0.0, -2.5, 0.0, 0.0)]   // Negative height velocity at boundary
        [InlineData(0.0, 0.0, 0.0, 0.0, 0.0, 2.5)]    // Radius velocity at boundary
        [InlineData(0.0, 0.0, 0.0, 0.0, 0.0, -2.5)]   // Negative radius velocity at boundary
        public void IsSpringSettled_ReturnsFalse_WhenAnyDeltaOrVelocityMeetsOrExceedsThreshold(
            double dw, double vw, double dh, double vh, double dr, double vr)
        {
            bool settled = IslandLayoutMath.IsSpringSettled(
                currentWidth: 252 + dw, targetWidth: 252, velocityWidth: vw,
                currentHeight: 42 + dh, targetHeight: 42, velocityHeight: vh,
                currentRadius: dr, targetRadius: 0, velocityRadius: vr);

            Assert.False(settled);
        }

        [Fact]
        public void ComputeAdaptiveCornerRadius_MatchesCollapsedSquareNotificationExpandedAndTopLineStates()
        {
            // 42px collapsed shell -> crisp 8px corner radius (NOT a 21px capsule pill)
            double collapsedRadius = IslandLayoutMath.ComputeAdaptiveCornerRadius(
                isExpanded: false, isNotificationShowing: false, isCollapsedTopLineActive: false, targetHeightDip: 42);
            Assert.Equal(8.0, collapsedRadius);
            Assert.True(collapsedRadius < 42.0 / 2.0, "Collapsed state must use crisp 8px corners, not a full-capsule pill.");

            // Hover-swelled collapsed height (e.g. 44px) stays crisp 8px, never expanding into a pill
            Assert.Equal(8.0, IslandLayoutMath.ComputeAdaptiveCornerRadius(
                isExpanded: false, isNotificationShowing: false, isCollapsedTopLineActive: false, targetHeightDip: 44));

            // Notification banner -> 14px
            Assert.Equal(14.0, IslandLayoutMath.ComputeAdaptiveCornerRadius(
                isExpanded: false, isNotificationShowing: true, isCollapsedTopLineActive: false, targetHeightDip: 84));

            // Expanded card -> 16px
            Assert.Equal(16.0, IslandLayoutMath.ComputeAdaptiveCornerRadius(
                isExpanded: true, isNotificationShowing: false, isCollapsedTopLineActive: false, targetHeightDip: 340));

            // TopEdgeLine -> 4px
            Assert.Equal(4.0, IslandLayoutMath.ComputeAdaptiveCornerRadius(
                isExpanded: false, isNotificationShowing: false, isCollapsedTopLineActive: true, targetHeightDip: 9));
        }

        [Fact]
        public void CollapsedShape_EnforcesOriginalSquareCorneredGeometryAndAspectRatioNotPill()
        {
            // Original pre-PR#79 / v1.0.160 collapsed geometry: 138x42 initial / 142x42 runtime idle with 8px corner radius
            Assert.Equal(138.0, IslandLayoutMath.CollapsedInitialWidthDip);
            Assert.Equal(42.0, IslandLayoutMath.CollapsedDefaultHeightDip);
            Assert.Equal(142.0, IslandLayoutMath.MinCollapsedDefaultWidthDip);
            Assert.Equal(8.0, IslandLayoutMath.CollapsedPillCornerRadiusDip);
            Assert.Equal(8.0, IslandLayoutMath.DefaultPillCornerRadiusDip);

            double defaultWidth = IslandLayoutMath.ComputeCollapsedDefaultWidth(CollapsedStatusBadgesState.None);
            double defaultHeight = IslandLayoutMath.CollapsedDefaultHeightDip;
            double radius = IslandLayoutMath.ComputeAdaptiveCornerRadius(
                isExpanded: false,
                isNotificationShowing: false,
                isCollapsedTopLineActive: false,
                targetHeightDip: defaultHeight);

            Assert.Equal(142.0, defaultWidth);
            Assert.Equal(42.0, defaultHeight);
            Assert.Equal(8.0, radius);

            // Enforce exact original aspect ratio (142:42 runtime idle, 138:42 initial shell)
            Assert.Equal(142.0 / 42.0, defaultWidth / defaultHeight, precision: 6);
            Assert.Equal(138.0 / 42.0, IslandLayoutMath.CollapsedInitialWidthDip / defaultHeight, precision: 6);

            // Corner radius must remain strictly below half-height so the collapsed shape cannot regress into a pill
            double capsulePillRadius = defaultHeight / 2.0;
            Assert.True(radius < capsulePillRadius, $"Expected collapsed corner radius ({radius}) to be less than pill radius ({capsulePillRadius}).");

            var clip = IslandLayoutMath.ComputePillClipBounds(defaultWidth, defaultHeight, radius);
            Assert.Equal(142f, clip.WidthDip, precision: 3);
            Assert.Equal(42f, clip.HeightDip, precision: 3);
            Assert.Equal(8f, clip.CornerRadiusDip, precision: 3);
            Assert.True(clip.CornerRadiusDip < clip.HeightDip / 2f);
        }

        [Fact]
        public void PixelAlignment_SettledCollapsedWidthsAndExpandedHeightAvoidHalfPixelClipOffsets()
        {
            double[] settledCollapsedWidths =
            {
                IslandLayoutMath.CollapsedInitialWidthDip,
                IslandLayoutMath.MinCollapsedDefaultWidthDip,
                IslandLayoutMath.MinCollapsedMediaNoTitleWidthDip,
                IslandLayoutMath.MinCollapsedMediaWithTitleWidthDip,
                IslandLayoutMath.ComputeCollapsedDefaultWidth(CollapsedStatusBadgesState.None),
                IslandLayoutMath.ComputeCollapsedMediaLayout(hasTrackTitle: false, CollapsedStatusBadgesState.None).TargetWidthDip,
                IslandLayoutMath.ComputeCollapsedMediaLayout(hasTrackTitle: true, CollapsedStatusBadgesState.None).TargetWidthDip
            };

            foreach (double width in settledCollapsedWidths)
            {
                Assert.Equal(0.0, width % 2.0);
                var clip = IslandLayoutMath.ComputePillClipBounds(
                    width,
                    IslandLayoutMath.CollapsedDefaultHeightDip,
                    IslandLayoutMath.CollapsedPillCornerRadiusDip);
                Assert.Equal(MathF.Truncate(clip.LeftDip), clip.LeftDip);
                Assert.Equal(MathF.Truncate(clip.TopDip), clip.TopDip);
                Assert.Equal(MathF.Truncate(clip.WidthDip), clip.WidthDip);
                Assert.Equal(MathF.Truncate(clip.HeightDip), clip.HeightDip);
            }

            // Hover-swelled collapsed dimensions (even width +6, height +2) maintain exact integer centered clip bounds
            double swelledW = IslandLayoutMath.MinCollapsedDefaultWidthDip + 6.0;
            double swelledH = IslandLayoutMath.CollapsedDefaultHeightDip + 2.0;
            Assert.Equal(0.0, swelledW % 2.0);
            Assert.Equal(0.0, swelledH % 2.0);
            var swelledClip = IslandLayoutMath.ComputePillClipBounds(
                swelledW,
                swelledH,
                IslandLayoutMath.ComputeAdaptiveCornerRadius(false, false, false, swelledH));
            Assert.Equal(MathF.Truncate(swelledClip.LeftDip), swelledClip.LeftDip);
            Assert.Equal(8f, swelledClip.CornerRadiusDip);
        }

        [Fact]
        public void ShellOffsetAndTopInset_DockTopBezelNotchAtZeroAndReserveFloatingPillShadowInset()
        {
            // TopBezelNotch always docks flush with top edge (0 offset, 0 top inset) even if customOffsetY was 8 or 24
            Assert.Equal(0.0, IslandLayoutMath.ComputeEffectiveShellOffsetY(CollapsedShellStyle.TopBezelNotch, 8));
            Assert.Equal(0.0, IslandLayoutMath.ComputeEffectiveShellOffsetY(CollapsedShellStyle.TopBezelNotch, 24));
            Assert.Equal(0.0, IslandLayoutMath.ComputeShellTopInsetDip(CollapsedShellStyle.TopBezelNotch, 8));

            // TopEdgeLine docks at 0 near default offset and has 0 top inset
            Assert.Equal(0.0, IslandLayoutMath.ComputeEffectiveShellOffsetY(CollapsedShellStyle.TopEdgeLine, 8));
            Assert.Equal(0.0, IslandLayoutMath.ComputeShellTopInsetDip(CollapsedShellStyle.TopEdgeLine, 0));

            // FloatingPill preserves customOffsetY and reserves up to MaxShadowTopInsetDip (8 DIPs) above pill for shadow
            Assert.Equal(8.0, IslandLayoutMath.ComputeEffectiveShellOffsetY(CollapsedShellStyle.FloatingPill, 8));
            Assert.Equal(8.0, IslandLayoutMath.ComputeShellTopInsetDip(CollapsedShellStyle.FloatingPill, 8));
            Assert.Equal(8.0, IslandLayoutMath.ComputeShellTopInsetDip(CollapsedShellStyle.FloatingPill, 40));
            Assert.Equal(4.0, IslandLayoutMath.ComputeShellTopInsetDip(CollapsedShellStyle.FloatingPill, 4));
            Assert.Equal(0.0, IslandLayoutMath.ComputeShellTopInsetDip(CollapsedShellStyle.FloatingPill, 0));
        }

        [Fact]
        public void ComputePillClipAndRegionBounds_ExcludeShadowMarginFromHitTestAndTrackFlatTopCorners()
        {
            var floatingClip = IslandLayoutMath.ComputePillClipBounds(
                widthDip: 142, heightDip: 42, radiusDip: 21,
                canvasLogicalW: 600, canvasLogicalH: 520,
                topInsetDip: 8, flatTopCorners: false);
            Assert.Equal(229f, floatingClip.LeftDip, precision: 3);
            Assert.Equal(8f, floatingClip.TopDip, precision: 3);
            Assert.Equal(142f, floatingClip.WidthDip, precision: 3);
            Assert.Equal(42f, floatingClip.HeightDip, precision: 3);
            Assert.Equal(21f, floatingClip.CornerRadiusDip, precision: 3);
            Assert.False(floatingClip.FlatTopCorners);

            var notchClip = IslandLayoutMath.ComputePillClipBounds(
                widthDip: 142, heightDip: 42, radiusDip: 21,
                canvasLogicalW: 600, canvasLogicalH: 520,
                topInsetDip: 0, flatTopCorners: true);
            Assert.Equal(0f, notchClip.TopDip, precision: 3);
            Assert.True(notchClip.FlatTopCorners);

            // FlatTopCorners change triggers clip update even when dimensions match
            Assert.True(IslandLayoutMath.ShouldUpdatePillClip(
                floatingClip with { FlatTopCorners = true },
                floatingClip));

            // Hit-test region includes topInsetDip so outer shadow padding above/around pill stays click-through
            var region = IslandLayoutMath.ComputePillRegionBounds(
                widthDip: 142, heightDip: 42, radiusDip: 21,
                dpiScale: 1.5, canvasWidthPx: 900,
                canvasLogicalW: 600, canvasLogicalH: 520,
                topInsetDip: 8);
            Assert.Equal(343, region.Left);
            Assert.Equal(12, region.Top); // 8 * 1.5
            Assert.Equal(213, region.Width);
            Assert.Equal(63, region.Height);
            Assert.False(IslandLayoutMath.IsPointInsidePillBounds(350, 6, region.Left, region.Top, region.Width, region.Height));
            Assert.True(IslandLayoutMath.IsPointInsidePillBounds(350, 12, region.Left, region.Top, region.Width, region.Height));
        }

        [Fact]
        public void ComputeBezelNotchPathGeometry_ProducesFlatTopCornersAndRoundedBottomCorners()
        {
            var notch = IslandLayoutMath.ComputeBezelNotchPathGeometry(widthDip: 142f, heightDip: 42f, bottomRadiusDip: 21f);
            Assert.Equal(142f, notch.WidthDip, precision: 3);
            Assert.Equal(42f, notch.HeightDip, precision: 3);
            Assert.Equal(21f, notch.BottomRadiusDip, precision: 3);
            Assert.Equal(21f, notch.RightEdgeEndY, precision: 3);
            Assert.Equal(121f, notch.BottomRightEndX, precision: 3);
            Assert.Equal(42f, notch.BottomRightEndY, precision: 3);
            Assert.Equal(21f, notch.BottomLeftStartX, precision: 3);
            Assert.Equal(42f, notch.BottomLeftStartY, precision: 3);
            Assert.Equal(0f, notch.BottomLeftEndX, precision: 3);
            Assert.Equal(21f, notch.BottomLeftEndY, precision: 3);
        }

        [Theory]
        [InlineData("Media", 392)]
        [InlineData("Pomodoro", 392)]
        [InlineData("Voice", 392)]
        [InlineData("Clipboard", 456)]
        [InlineData("Tasks", 456)]
        [InlineData("Record", 456)]
        [InlineData("System", 516)]
        [InlineData("Calendar", 516)]
        [InlineData("DataGuard", 516)]
        [InlineData("Shelf", 516)]
        [InlineData("Settings", 516)]
        [InlineData("UnknownModule", 516)]
        [InlineData("", 516)]
        [InlineData(null, 516)]
        public void GetExpandedTabLogicalWidth_ReturnsExpectedTierForEachModule(string activeTab, double expectedWidthDip)
        {
            Assert.Equal(expectedWidthDip, IslandLayoutMath.GetExpandedTabLogicalWidth(activeTab));
        }

        [Theory]
        [InlineData("Media", 392)]
        [InlineData("Pomodoro", 392)]
        [InlineData("Voice", 392)]
        [InlineData("Clipboard", 456)]
        [InlineData("Tasks", 456)]
        [InlineData("Record", 456)]
        [InlineData("System", 516)]
        [InlineData("Calendar", 516)]
        [InlineData("DataGuard", 516)]
        [InlineData("Shelf", 516)]
        [InlineData("Settings", 516)]
        public void ResolveExpandedTabLayout_FocusUiOn_UsesExactModuleWidthTiers(string activeTab, double expectedWidthDip)
        {
            var layout = IslandLayoutMath.ResolveExpandedTabLayout(activeTab, focusUiMode: true, isPositionUnlocked: false);

            Assert.True(layout.FoldOverflowTabs);
            Assert.Equal(expectedWidthDip, layout.TierWidthDip);
            Assert.Equal(Math.Max(expectedWidthDip, layout.MinTopNavWidthDip), layout.ResolvedWidthDip);
            Assert.True(layout.ResolvedWidthDip >= layout.MinTopNavWidthDip);
            Assert.True(layout.ResolvedWidthDip <= IslandLayoutMath.DefaultCanvasLogicalWidth);
        }

        [Theory]
        [InlineData("Media", false)]
        [InlineData("Pomodoro", false)]
        [InlineData("Voice", false)]
        [InlineData("Clipboard", false)]
        [InlineData("Tasks", false)]
        [InlineData("Record", false)]
        [InlineData("System", false)]
        [InlineData("Calendar", false)]
        [InlineData("DataGuard", false)]
        [InlineData("Shelf", false)]
        [InlineData("Settings", false)]
        [InlineData("Media", true)]
        [InlineData("System", true)]
        [InlineData("Settings", true)]
        public void ResolveExpandedTabLayout_FocusUiOff_KeepsAllTenModulesVisibleWithinCanvas(
            string activeTab,
            bool isPositionUnlocked)
        {
            var layout = IslandLayoutMath.ResolveExpandedTabLayout(activeTab, focusUiMode: false, isPositionUnlocked: isPositionUnlocked);

            Assert.False(layout.FoldOverflowTabs);
            Assert.True(layout.ResolvedWidthDip >= layout.MinTopNavWidthDip);
            Assert.True(layout.ResolvedWidthDip <= IslandLayoutMath.DefaultCanvasLogicalWidth);
        }

        [Fact]
        public void ComputeTopNavMinLogicalWidth_AccountsForSelectedTabTextLabel()
        {
            double iconOnlyWidth = IslandLayoutMath.ComputeTopNavMinLogicalWidth(
                foldOverflowTabs: true,
                isOverflowTabActive: false,
                isPositionUnlocked: false,
                hasSelectedNavTabLabel: false);

            double withSelectedLabelWidth = IslandLayoutMath.ComputeTopNavMinLogicalWidth(
                foldOverflowTabs: true,
                isOverflowTabActive: false,
                isPositionUnlocked: false,
                hasSelectedNavTabLabel: true);

            Assert.Equal(IslandLayoutMath.TopNavSelectedTabExtraWidthDip, withSelectedLabelWidth - iconOnlyWidth);
        }

        [Fact]
        public void MainWindowXamlAndCodeBehind_ShowSelectedTabLabelAndRemoveOutlineStrokes()
        {
            string repoRoot = FindRepoRoot();
            XDocument doc = XDocument.Load(Path.Combine(repoRoot, "IslandOS.UI", "MainWindow.xaml"));
            XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";

            XElement rootBorder = doc.Descendants().First(e => e.Attribute(x + "Name")?.Value == "RootBorder");
            Assert.Equal("0", rootBorder.Attribute("BorderThickness")?.Value);
            Assert.Equal("Transparent", rootBorder.Attribute("BorderBrush")?.Value);

            XElement indicator = doc.Descendants().First(e => e.Attribute(x + "Name")?.Value == "NavSelectionIndicator");
            Assert.Equal("0", indicator.Attribute("BorderThickness")?.Value);
            Assert.Equal("Transparent", indicator.Attribute("BorderBrush")?.Value);

            foreach (string tabName in new[]
            {
                "SpotifyTab", "SystemTab", "DataGuardTab", "RecordTab", "VoiceTab",
                "CalendarTab", "TasksTab", "ClipboardTab", "ShelfTab", "PomodoroTab",
                "MoreTabsButton", "SettingsButton", "CloseButton"
            })
            {
                XElement btn = doc.Descendants().First(e => e.Attribute(x + "Name")?.Value == tabName);
                Assert.Equal("0", btn.Attribute("BorderThickness")?.Value);
                Assert.Equal("Transparent", btn.Attribute("BorderBrush")?.Value);
            }

            // Default active tab (Media) shows its text label in XAML
            XElement spotifyTabText = doc.Descendants().First(e => e.Attribute(x + "Name")?.Value == "SpotifyTabText");
            Assert.Equal("Visible", spotifyTabText.Attribute("Visibility")?.Value);

            // IslandTabButtonStyle removes border stroke while preserving keyboard focus visuals
            XDocument appDoc = XDocument.Load(Path.Combine(repoRoot, "IslandOS.UI", "App.xaml"));
            XElement tabStyle = appDoc.Descendants().First(e => e.Attribute(x + "Key")?.Value == "IslandTabButtonStyle");
            var setters = tabStyle.Elements().Where(e => e.Name.LocalName == "Setter").ToList();
            Assert.Contains(setters, s => s.Attribute("Property")?.Value == "BorderThickness" && s.Attribute("Value")?.Value == "0");
            Assert.Contains(setters, s => s.Attribute("Property")?.Value == "BorderBrush" && s.Attribute("Value")?.Value == "Transparent");
            Assert.Contains(setters, s => s.Attribute("Property")?.Value == "UseSystemFocusVisuals" && s.Attribute("Value")?.Value == "True");

            // SelectTabUI shows text label on selected tab and collapses it on unselected tabs
            string codeBehind = RepoTestHelper.ReadAllMainWindowSources();
            Assert.Contains("tb.Visibility = isSelected ? Visibility.Visible : Visibility.Collapsed;", codeBehind);
            Assert.Contains("tab.Padding = isSelected ? new Thickness(8, 0, 8, 0) : new Thickness(0);", codeBehind);
            Assert.Contains("tab.BorderThickness = new Thickness(0);", codeBehind);
        }

        [Fact]
        public void ResolveExpandedTabLayout_ClampsToMinTopNavWidthWhenPositionUnlockedAndOverflowActive()
        {
            // When position is unlocked (Move badge visible) and Pomodoro is active inside MoreTabsButton,
            // the 392 DIP compact tier clamps up to fit the visible TopNav bar without clipping.
            var layout = IslandLayoutMath.ResolveExpandedTabLayout("Pomodoro", focusUiMode: true, isPositionUnlocked: true);

            Assert.True(layout.FoldOverflowTabs);
            Assert.Equal(392, layout.TierWidthDip);
            Assert.True(layout.MinTopNavWidthDip > 392);
            Assert.Equal(layout.MinTopNavWidthDip, layout.ResolvedWidthDip);
            Assert.True(layout.ResolvedWidthDip <= IslandLayoutMath.DefaultCanvasLogicalWidth);
        }

        [Fact]
        public void ResolveTabCrossfade_Uses140msAnd4pxDirectionalSlide()
        {
            var forward = IslandLayoutMath.ResolveTabCrossfade("Media", "System", isExpanded: true, animationsEnabled: true);
            Assert.True(forward.Animate);
            Assert.Equal(140, forward.DurationMs);
            Assert.Equal(4.0f, forward.IncomingStartOffsetXDip);
            Assert.Equal(-4.0f, forward.OutgoingEndOffsetXDip);

            var backward = IslandLayoutMath.ResolveTabCrossfade("Settings", "Media", isExpanded: true, animationsEnabled: true);
            Assert.True(backward.Animate);
            Assert.Equal(140, backward.DurationMs);
            Assert.Equal(-4.0f, backward.IncomingStartOffsetXDip);
            Assert.Equal(4.0f, backward.OutgoingEndOffsetXDip);

            // Collapsed, same-tab, or reduced-motion switches skip crossfade animation.
            Assert.False(IslandLayoutMath.ResolveTabCrossfade("Media", "System", isExpanded: false, animationsEnabled: true).Animate);
            Assert.False(IslandLayoutMath.ResolveTabCrossfade("Media", "Media", isExpanded: true, animationsEnabled: true).Animate);
            Assert.False(IslandLayoutMath.ResolveTabCrossfade("Media", "System", isExpanded: true, animationsEnabled: false).Animate);
        }

        [Fact]
        public void ComputeFallbackNavIndicatorOffsetX_ComputesDeterministicTabSlots()
        {
            Assert.Equal(0, IslandLayoutMath.ComputeFallbackNavIndicatorOffsetX(0));
            Assert.Equal(34, IslandLayoutMath.ComputeFallbackNavIndicatorOffsetX(1));
            Assert.Equal(170, IslandLayoutMath.ComputeFallbackNavIndicatorOffsetX(5));
            Assert.Equal(0, IslandLayoutMath.ComputeFallbackNavIndicatorOffsetX(-2));
        }

        [Fact]
        public void MainWindowXamlAndCodeBehind_HostSlidingNavIndicatorAndCompactTextTrimming()
        {
            string repoRoot = FindRepoRoot();
            XDocument doc = XDocument.Load(Path.Combine(repoRoot, "IslandOS.UI", "MainWindow.xaml"));
            XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";

            XElement navHost = doc.Descendants().First(e => e.Attribute(x + "Name")?.Value == "NavHost");
            var hostChildren = navHost.Elements().Select(e => e.Attribute(x + "Name")?.Value).ToList();
            int indicatorIdx = hostChildren.IndexOf("NavSelectionIndicator");
            int navStackIdx = hostChildren.IndexOf("NavStack");
            Assert.True(indicatorIdx >= 0 && navStackIdx > indicatorIdx, "NavSelectionIndicator must sit behind NavStack inside NavHost.");

            // Compact module TextBlocks trim gracefully with CharacterEllipsis at 392 DIPs.
            foreach (string textBlockName in new[]
            {
                "MediaTitleText",
                "MediaArtistText",
                "MediaSourceStatusText",
                "PreferredMusicAppText",
                "TimerStatus",
                "TimerEtaText",
                "VoiceStatusText",
                "VoiceLiveMeterLabel",
                "VoicePersonalizeMetaText"
            })
            {
                XElement tb = doc.Descendants().FirstOrDefault(e => e.Attribute(x + "Name")?.Value == textBlockName);
                Assert.NotNull(tb);
                Assert.Equal("CharacterEllipsis", tb.Attribute("TextTrimming")?.Value);
            }

            string codeBehind = RepoTestHelper.ReadAllMainWindowSources();
            Assert.Contains("EnsureTabPanelRealized(tag);", codeBehind);
            Assert.Contains("IslandLayoutMath.ResolveExpandedTabLayout(", codeBehind);
            Assert.Contains("TransitionModulePanels(previousTab, tag);", codeBehind);
            Assert.Contains("UpdateNavSelectionIndicator(", codeBehind);
            Assert.Contains("ScheduleNavIndicatorResync(", codeBehind);
            Assert.DoesNotContain("NavHost.UpdateLayout();", codeBehind);
            Assert.DoesNotContain("NavStack_SizeChanged", codeBehind);
            Assert.DoesNotContain("tab.Padding = new Thickness(10, 0, 10, 0);", codeBehind);
        }

        [Fact]
        public void ResolveNonMeasuringExpandedHeight_PrefersLiveThenCachedThenCurrentThenDefault()
        {
            // Live height takes precedence and is clamped with ExpandedHeightPaddingDip.
            Assert.Equal(324, IslandLayoutMath.ResolveNonMeasuringExpandedHeight(319.2, 250, 280, isCurrentlyExpanded: true));
            Assert.Equal(IslandLayoutMath.MaxExpandedHeightDip, IslandLayoutMath.ResolveNonMeasuringExpandedHeight(600, 250, 280, isCurrentlyExpanded: true));
            Assert.Equal(IslandLayoutMath.MinExpandedHeightDip, IslandLayoutMath.ResolveNonMeasuringExpandedHeight(40, 250, 280, isCurrentlyExpanded: true));

            // Cached tab height is used when live height is unavailable (0 / NaN / Infinity).
            Assert.Equal(250, IslandLayoutMath.ResolveNonMeasuringExpandedHeight(0, 249.2, 280, isCurrentlyExpanded: true));
            Assert.Equal(250, IslandLayoutMath.ResolveNonMeasuringExpandedHeight(double.NaN, 250, 280, isCurrentlyExpanded: true));
            Assert.Equal(250, IslandLayoutMath.ResolveNonMeasuringExpandedHeight(double.PositiveInfinity, 250, 280, isCurrentlyExpanded: true));

            // Current expanded target height is preserved on first visit before layout settles.
            Assert.Equal(280, IslandLayoutMath.ResolveNonMeasuringExpandedHeight(0, 0, 279.1, isCurrentlyExpanded: true));

            // Cold-start default estimate is used when not yet expanded and no height is known.
            Assert.Equal(IslandLayoutMath.DefaultExpandedEstimateHeightDip, IslandLayoutMath.ResolveNonMeasuringExpandedHeight(0, 0, 42, isCurrentlyExpanded: false));
            Assert.Equal(IslandLayoutMath.DefaultExpandedEstimateHeightDip, IslandLayoutMath.ResolveNonMeasuringExpandedHeight(0, double.NaN, double.PositiveInfinity, isCurrentlyExpanded: true));
        }

        [Fact]
        public void ComputeNotificationBannerHeight_ClampsAndFallsBackSafely()
        {
            Assert.Equal(IslandLayoutMath.DefaultNotificationBannerHeightDip, IslandLayoutMath.ComputeNotificationBannerHeight(0));
            Assert.Equal(IslandLayoutMath.DefaultNotificationBannerHeightDip, IslandLayoutMath.ComputeNotificationBannerHeight(double.NaN));
            Assert.Equal(IslandLayoutMath.DefaultNotificationBannerHeightDip, IslandLayoutMath.ComputeNotificationBannerHeight(double.PositiveInfinity));
            Assert.Equal(IslandLayoutMath.MinNotificationBannerHeightDip, IslandLayoutMath.ComputeNotificationBannerHeight(20));
            Assert.Equal(94, IslandLayoutMath.ComputeNotificationBannerHeight(89.2));
            Assert.Equal(IslandLayoutMath.MaxNotificationBannerHeightDip, IslandLayoutMath.ComputeNotificationBannerHeight(180));
        }

        [Fact]
        public void MainWindowCodeBehind_AvoidsImperativeMeasureAndUpdateLayoutCalls()
        {
            string repoRoot = FindRepoRoot();
            string codeBehind = RepoTestHelper.ReadAllMainWindowSources();

            Assert.DoesNotContain(".Measure(", codeBehind);
            Assert.DoesNotContain(".UpdateLayout()", codeBehind);
            Assert.Contains("SchedulePostLayoutExpandedHeightSync(", codeBehind);
            Assert.Contains("ScheduleNavIndicatorResync(", codeBehind);
            Assert.Contains("_isSwitchingTab", codeBehind);
        }

        [Fact]
        public void MainWindowAndAppXaml_PreventInvisibleOverlayTracesAndStretchedTabHighlight()
        {
            string repoRoot = FindRepoRoot();
            string codeBehind = RepoTestHelper.ReadAllMainWindowSources();
            string appXaml = File.ReadAllText(Path.Combine(repoRoot, "IslandOS.UI", "App.xaml"));

            // Invisible 600x520 overlay DWM trace & click-through fixes
            Assert.DoesNotContain("this.ExtendsContentIntoTitleBar = true;", codeBehind);
            Assert.Contains("WM_NCCALCSIZE", codeBehind);
            Assert.Contains("WM_ERASEBKGND", codeBehind);
            Assert.Contains("DWMWA_TRANSITIONS_FORCEDISABLED", codeBehind);
            Assert.Contains("DWMWA_CAPTION_COLOR", codeBehind);
            Assert.Contains("SetWindowRgn", codeBehind);
            Assert.Contains("CreateRectRgn", codeBehind);

            // Post-layout NavSelectionIndicator sync + HoverOverlay hidden when Checked
            Assert.Contains("NavStack.LayoutUpdated += OnNavStackLayoutUpdated;", codeBehind);
            Assert.Contains("UnhookNavIndicatorLayoutUpdated();", codeBehind);
            Assert.Contains("OnNavTabSizeChanged", codeBehind);
            Assert.Contains("_navIndicatorAnimVersion", codeBehind);
            Assert.DoesNotContain("visual.StartAnimation(\"Scale.X\", widthSpring)", codeBehind);
            Assert.Contains("x:Name=\"HoverOverlay\"", appXaml);
            Assert.Contains("Target=\"HoverOverlay.Visibility\" Value=\"Collapsed\"", appXaml);
            Assert.Contains("Target=\"HoverOverlay.Opacity\" Value=\"0\"", appXaml);

            XDocument mainDoc = XDocument.Load(Path.Combine(repoRoot, "IslandOS.UI", "MainWindow.xaml"));
            XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
            XElement rootLayout = mainDoc.Descendants().First(e => e.Attribute(x + "Name")?.Value == "RootLayout");
            Assert.Equal("Hidden", rootLayout.Attribute("KeyboardAcceleratorPlacementMode")?.Value);
            XElement moreTabsBtn = mainDoc.Descendants().First(e => e.Attribute(x + "Name")?.Value == "MoreTabsButton");
            Assert.Equal("{StaticResource IslandInteractiveSurfaceButtonStyle}", moreTabsBtn.Attribute("Style")?.Value);
        }
    }
}
