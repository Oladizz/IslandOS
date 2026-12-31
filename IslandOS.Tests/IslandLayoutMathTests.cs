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
    }
}
