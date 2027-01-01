using System.Collections.Generic;
using Xunit;

namespace IslandOS.UI.Tests
{
    public class IslandLayoutMathTests
    {
        private static readonly DisplayMonitorInfo Primary1080p = new(
            Id: "1",
            Label: "Display 1 (1920×1080) • Primary",
            X: 0,
            Y: 0,
            Width: 1920,
            Height: 1080,
            IsPrimary: true);

        private static readonly DisplayMonitorInfo SecondaryRight1440p = new(
            Id: "2",
            Label: "Display 2 (2560×1440)",
            X: 1920,
            Y: 0,
            Width: 2560,
            Height: 1440,
            IsPrimary: false);

        private static readonly DisplayMonitorInfo SecondaryLeftNegative = new(
            Id: "3",
            Label: "Display 3 (1920×1080)",
            X: -1920,
            Y: 0,
            Width: 1920,
            Height: 1080,
            IsPrimary: false);

        [Fact]
        public void TrySelectTargetMonitor_ReturnsMatchingPreferredMonitor()
        {
            var monitors = new[] { Primary1080p, SecondaryRight1440p };

            bool ok = IslandLayoutMath.TrySelectTargetMonitor(monitors, "2", out var selected);

            Assert.True(ok);
            Assert.Equal("2", selected.Id);
            Assert.Equal(1920, selected.X);
        }

        [Fact]
        public void TrySelectTargetMonitor_FallsBackToPrimaryWhenPreferredDisconnects()
        {
            var monitors = new[] { SecondaryLeftNegative, Primary1080p };

            bool ok = IslandLayoutMath.TrySelectTargetMonitor(monitors, "99", out var selected);

            Assert.True(ok);
            Assert.Equal(Primary1080p.Id, selected.Id);
            Assert.True(selected.IsPrimary);
        }

        [Fact]
        public void TrySelectTargetMonitor_DefaultsToPrimaryWhenPreferredIsEmpty()
        {
            var monitors = new[] { SecondaryRight1440p, Primary1080p };

            bool ok = IslandLayoutMath.TrySelectTargetMonitor(monitors, string.Empty, out var selected);

            Assert.True(ok);
            Assert.Equal(Primary1080p.Id, selected.Id);
        }

        [Fact]
        public void TrySelectTargetMonitor_FallsBackToFirstWhenNoPrimaryFlag()
        {
            var monitors = new[] { SecondaryRight1440p, SecondaryLeftNegative };

            bool ok = IslandLayoutMath.TrySelectTargetMonitor(monitors, null, out var selected);

            Assert.True(ok);
            Assert.Equal(SecondaryRight1440p.Id, selected.Id);
        }

        [Fact]
        public void TrySelectTargetMonitor_ReturnsFalseForEmptyList()
        {
            bool ok = IslandLayoutMath.TrySelectTargetMonitor(new List<DisplayMonitorInfo>(), "1", out _);
            Assert.False(ok);
        }

        [Fact]
        public void ComputeClampedCanvasPlacement_ClampsVisibleCoordinatesWithoutLosingStoredOffsets()
        {
            // Suppose user saved a large right offset on an ultrawide display (customOffsetX = 1100 DIP)
            // and then undocked to a 1366x768 laptop at 125% DPI.
            var laptop = new DisplayMonitorInfo("1", "Laptop", 0, 0, 1366, 768, true);
            double savedOffsetX = 1100;
            double savedOffsetY = 900;

            var placement = IslandLayoutMath.ComputeClampedCanvasPlacement(
                laptop,
                savedOffsetX,
                savedOffsetY,
                isTopEdgeLine: false,
                dpiScale: 1.25);

            Assert.True(placement.WasClamped);
            Assert.Equal(725, placement.CanvasW); // 580 * 1.25
            Assert.Equal(600, placement.CanvasH); // 480 * 1.25

            // Clamped coordinates stay inside the laptop monitor's visible bounds
            var (minX, maxX, minY, maxY) = IslandLayoutMath.ComputeCanvasClampBounds(laptop, placement.CanvasW, placement.CanvasH, 1.25);
            Assert.InRange(placement.CanvasX, minX, maxX);
            Assert.InRange(placement.CanvasY, minY, maxY);

            // Caller's saved offsets remain untouched; when re-docked to ultrawide, original offset is restored
            var ultrawide = new DisplayMonitorInfo("2", "Ultrawide", 0, 0, 3440, 1440, false);
            var redocked = IslandLayoutMath.ComputeClampedCanvasPlacement(
                ultrawide,
                savedOffsetX,
                savedOffsetY,
                isTopEdgeLine: false,
                dpiScale: 1.0);

            Assert.False(redocked.WasClamped);
            Assert.Equal(savedOffsetX, redocked.ClampedOffsetX, precision: 2);
            Assert.Equal(savedOffsetY, redocked.ClampedOffsetY, precision: 2);
        }

        [Fact]
        public void ComputeClampedCanvasPlacement_HandlesNegativeOriginMonitorAndTopEdgeLine()
        {
            var placement = IslandLayoutMath.ComputeClampedCanvasPlacement(
                SecondaryLeftNegative,
                customOffsetX: 0,
                customOffsetY: 8,
                isTopEdgeLine: true,
                dpiScale: 1.0);

            Assert.Equal(-1920 + (1920 - 580) / 2, placement.CanvasX);
            Assert.Equal(0, placement.CanvasY);
            Assert.False(placement.WasClamped);
        }

        [Fact]
        public void ComputeClampedCanvasPlacement_DoesNotThrowOnVeryNarrowDisplay()
        {
            var tiny = new DisplayMonitorInfo("9", "Tiny", 0, 0, 120, 120, true);
            var placement = IslandLayoutMath.ComputeClampedCanvasPlacement(
                tiny,
                customOffsetX: 0,
                customOffsetY: 8,
                isTopEdgeLine: false,
                dpiScale: 2.0);

            Assert.Equal(1160, placement.CanvasW);
            Assert.Equal(960, placement.CanvasH);
            Assert.True(placement.CanvasY >= 0);
        }

        [Fact]
        public void ComputeCrossMonitorDrag_TransfersToRightMonitorAndComputesRelativeOffsets()
        {
            var monitors = new[] { Primary1080p, SecondaryRight1440p };
            int canvasW = 580;
            int canvasH = 480;

            // Cursor moved onto secondary right monitor at X=2900, Y=40
            int proposedCanvasX = 2900 - canvasW / 2; // 2610
            int proposedCanvasY = 24;

            var drag = IslandLayoutMath.ComputeCrossMonitorDrag(
                monitors,
                Primary1080p,
                cursorX: 2900,
                cursorY: 40,
                proposedCanvasX: proposedCanvasX,
                proposedCanvasY: proposedCanvasY,
                canvasW: canvasW,
                canvasH: canvasH,
                dpiScale: 1.0);

            Assert.Equal(SecondaryRight1440p.Id, drag.ActiveMonitor.Id);
            Assert.Equal(proposedCanvasX, drag.CanvasX);
            Assert.Equal(24, drag.CanvasY);
            int expectedCenterX = SecondaryRight1440p.X + (SecondaryRight1440p.Width - canvasW) / 2;
            Assert.Equal(proposedCanvasX - expectedCenterX, drag.OffsetX, precision: 3);
            Assert.Equal(24, drag.OffsetY, precision: 3);
        }

        [Fact]
        public void ComputeCrossMonitorDrag_TransfersToNegativeOriginLeftMonitorAndClampsWithinIt()
        {
            var monitors = new[] { SecondaryLeftNegative, Primary1080p };
            int canvasW = 580;
            int canvasH = 480;

            // Drag far above the top edge on the left monitor
            var drag = IslandLayoutMath.ComputeCrossMonitorDrag(
                monitors,
                Primary1080p,
                cursorX: -1000,
                cursorY: 10,
                proposedCanvasX: -1290,
                proposedCanvasY: -50,
                canvasW: canvasW,
                canvasH: canvasH,
                dpiScale: 1.0);

            Assert.Equal(SecondaryLeftNegative.Id, drag.ActiveMonitor.Id);
            Assert.Equal(0, drag.CanvasY);
            Assert.Equal(0, drag.OffsetY, precision: 3);
        }

        [Fact]
        public void FindMonitorForPoint_SelectsNearestMonitorWhenCursorIsInDeadZone()
        {
            // Two monitors with a vertical dead zone below the shorter primary (0..1920, 0..1080)
            // next to the taller secondary (1920..4480, 0..1440).
            var monitors = new[] { Primary1080p, SecondaryRight1440p };

            // (1500, 1150) is 71px below Primary vs 420px left of Secondary -> Primary
            var nearPrimary = IslandLayoutMath.FindMonitorForPoint(monitors, 1500, 1150, SecondaryRight1440p);
            Assert.Equal(Primary1080p.Id, nearPrimary.Id);

            // (1880, 1300) is 40px left of Secondary vs 221px below Primary -> Secondary
            var nearSecondary = IslandLayoutMath.FindMonitorForPoint(monitors, 1880, 1300, Primary1080p);
            Assert.Equal(SecondaryRight1440p.Id, nearSecondary.Id);
        }

        [Theory]
        [InlineData(1.0, 16, 3.0, 4.0)]
        [InlineData(1.25, 20, 3.75, 5.0)]
        [InlineData(1.5, 24, 4.5, 6.0)]
        [InlineData(2.0, 32, 6.0, 8.0)]
        [InlineData(2.5, 40, 7.5, 10.0)]
        public void ScaledThresholds_ScaleLinearlyAcrossDpiRange(
            double dpiScale,
            int expectedHoverMarginPx,
            double expectedDragThresholdPx,
            double expectedClickThresholdPx)
        {
            Assert.Equal(expectedHoverMarginPx, IslandLayoutMath.GetScaledHoverMarginPx(dpiScale));
            Assert.Equal(expectedDragThresholdPx, IslandLayoutMath.GetScaledDragThresholdPx(dpiScale), precision: 3);
            Assert.Equal(expectedClickThresholdPx, IslandLayoutMath.GetScaledClickThresholdPx(dpiScale), precision: 3);
        }

        [Theory]
        [InlineData(96u, 1.0)]
        [InlineData(120u, 1.25)]
        [InlineData(144u, 1.5)]
        [InlineData(192u, 2.0)]
        [InlineData(240u, 2.5)]
        [InlineData(0u, 1.0)]
        public void DpiToScale_ConvertsCorrectly(uint dpi, double expectedScale)
        {
            Assert.Equal(expectedScale, IslandLayoutMath.DpiToScale(dpi), precision: 4);
        }

        [Fact]
        public void GetActiveWindowOrigin_UsesCompactOrCanvasOriginCorrectly()
        {
            Assert.Equal((500, 12), IslandLayoutMath.GetActiveWindowOrigin(true, 500, 12, 300, 12));
            Assert.Equal((300, 12), IslandLayoutMath.GetActiveWindowOrigin(false, 500, 12, 300, 12));
        }

        [Theory]
        [InlineData(1.0)]
        [InlineData(1.5)]
        [InlineData(2.0)]
        [InlineData(2.5)]
        public void ComputePaddedScreenRect_DoesNotDoubleCountRightAndBottomPadding(double dpiScale)
        {
            int originX = 1000;
            int originY = 20;
            double dipX = 40;
            double dipY = 10;
            double dipW = 30;
            double dipH = 24;
            double padDip = 10;

            LayoutScreenRect rect = IslandLayoutMath.ComputePaddedScreenRect(
                originX, originY, dipX, dipY, dipW, dipH, padDip, dpiScale);

            int padPx = (int)System.Math.Round(padDip * dpiScale);
            int xPx = originX + (int)System.Math.Round(dipX * dpiScale);
            int yPx = originY + (int)System.Math.Round(dipY * dpiScale);
            int wPx = (int)System.Math.Round(dipW * dpiScale);
            int hPx = (int)System.Math.Round(dipH * dpiScale);

            Assert.Equal(xPx - padPx, rect.Left);
            Assert.Equal(yPx - padPx, rect.Top);
            Assert.Equal(xPx + wPx + padPx, rect.Right);
            Assert.Equal(yPx + hPx + padPx, rect.Bottom);

            // Total width must equal wPx + 2*padPx (not wPx + 3*padPx)
            Assert.Equal(wPx + 2 * padPx, rect.Right - rect.Left);
            Assert.Equal(hPx + 2 * padPx, rect.Bottom - rect.Top);
        }

        [Theory]
        [InlineData(1.0)]
        [InlineData(1.5)]
        [InlineData(2.0)]
        [InlineData(2.5)]
        public void IsPointInMoreTabsOrFlyout_MatchesScaledButtonAndPopupBounds(double dpiScale)
        {
            int originX = 640;
            int originY = 16;
            double btnX = 400;
            double btnY = 8;
            double btnW = 28;
            double btnH = 28;
            var popups = new List<(double X, double Y, double Width, double Height)>
            {
                (300, 42, 160, 140)
            };

            LayoutScreenRect expectedBtn = IslandLayoutMath.ComputePaddedScreenRect(
                originX, originY, btnX, btnY, btnW, btnH, IslandLayoutMath.MoreTabsButtonPaddingDip, dpiScale);
            LayoutScreenRect expectedPopup = IslandLayoutMath.ComputePaddedScreenRect(
                originX, originY, 300, 42, 160, 140, IslandLayoutMath.FlyoutPopupPaddingDip, dpiScale);

            // Inside button padded right edge -> true
            Assert.True(IslandLayoutMath.IsPointInMoreTabsOrFlyout(
                expectedBtn.Right, expectedBtn.Top, originX, originY, btnX, btnY, btnW, btnH, popups, dpiScale));

            // Inside popup padded bottom-left edge -> true
            Assert.True(IslandLayoutMath.IsPointInMoreTabsOrFlyout(
                expectedPopup.Left, expectedPopup.Bottom, originX, originY, btnX, btnY, btnW, btnH, popups, dpiScale));

            // Far outside button, popup, and fallback bridge -> false
            Assert.False(IslandLayoutMath.IsPointInMoreTabsOrFlyout(
                originX - 50, originY + 500, originX, originY, btnX, btnY, btnW, btnH, popups, dpiScale));
        }

        private static bool ContainsPointInPassthrough(PassthroughRegionRect[] rects, int x, int y)
        {
            for (int i = 0; i < rects.Length; i++)
            {
                PassthroughRegionRect r = rects[i];
                if (x >= r.X && x < r.X + r.Width && y >= r.Y && y < r.Y + r.Height)
                {
                    return true;
                }
            }
            return false;
        }

        [Theory]
        [InlineData(1.0)]
        [InlineData(1.25)]
        [InlineData(1.5)]
        [InlineData(2.0)]
        public void ComputePassthroughRects_PartitionsCanvasOutsideCollapsedPillExactlyAcrossDpiScales(double dpiScale)
        {
            const double canvasLogicalW = 600;
            const double canvasLogicalH = 520;
            const double pillW = 142;
            const double pillH = 42;
            const double topInset = 8;

            int canvasW = (int)System.Math.Round(canvasLogicalW * dpiScale);
            int canvasH = (int)System.Math.Round(canvasLogicalH * dpiScale);

            PillRegionBounds pill = IslandLayoutMath.ComputePillRegionBounds(
                pillW,
                pillH,
                IslandLayoutMath.CollapsedPillCornerRadiusDip,
                dpiScale,
                canvasW,
                canvasLogicalW,
                canvasLogicalH,
                topInset);

            PassthroughRegionRect[] rects = IslandLayoutMath.ComputePassthroughRects(
                canvasW,
                canvasH,
                pill.Left,
                pill.Top,
                pill.Width,
                pill.Height,
                allowPassthrough: true);

            // Top inset > 0 and centered pill -> 4 non-overlapping strips (Top, Bottom, Left, Right)
            Assert.Equal(4, rects.Length);

            long passthroughArea = 0;
            for (int i = 0; i < rects.Length; i++)
            {
                Assert.True(rects[i].Width > 0);
                Assert.True(rects[i].Height > 0);
                Assert.InRange(rects[i].X, 0, canvasW);
                Assert.InRange(rects[i].Y, 0, canvasH);
                Assert.True(rects[i].X + rects[i].Width <= canvasW);
                Assert.True(rects[i].Y + rects[i].Height <= canvasH);
                passthroughArea += (long)rects[i].Width * rects[i].Height;

                // Pairwise disjoint check
                for (int j = i + 1; j < rects.Length; j++)
                {
                    bool overlapsX = rects[i].X < rects[j].X + rects[j].Width && rects[j].X < rects[i].X + rects[i].Width;
                    bool overlapsY = rects[i].Y < rects[j].Y + rects[j].Height && rects[j].Y < rects[i].Y + rects[i].Height;
                    Assert.False(overlapsX && overlapsY);
                }
            }

            long expectedArea = (long)canvasW * canvasH - (long)pill.Width * pill.Height;
            Assert.Equal(expectedArea, passthroughArea);

            // Points 1-2px outside each pill edge must be in passthrough
            Assert.True(ContainsPointInPassthrough(rects, pill.Left - 1, pill.Top + pill.Height / 2));
            Assert.True(ContainsPointInPassthrough(rects, pill.Left - 2, pill.Top + pill.Height / 2));
            Assert.True(ContainsPointInPassthrough(rects, pill.Left + pill.Width, pill.Top + pill.Height / 2));
            Assert.True(ContainsPointInPassthrough(rects, pill.Left + pill.Width + 1, pill.Top + pill.Height / 2));
            Assert.True(ContainsPointInPassthrough(rects, pill.Left + pill.Width / 2, pill.Top - 1));
            Assert.True(ContainsPointInPassthrough(rects, pill.Left + pill.Width / 2, pill.Top + pill.Height));
            Assert.True(ContainsPointInPassthrough(rects, pill.Left + pill.Width / 2, pill.Top + pill.Height + 1));

            // Points inside the pill must NOT be in passthrough
            Assert.False(ContainsPointInPassthrough(rects, pill.Left, pill.Top));
            Assert.False(ContainsPointInPassthrough(rects, pill.Left + pill.Width / 2, pill.Top + pill.Height / 2));
            Assert.False(ContainsPointInPassthrough(rects, pill.Left + pill.Width - 1, pill.Top + pill.Height - 1));
        }

        [Fact]
        public void ComputePassthroughRects_TopDockedPillProducesThreeStrips()
        {
            PassthroughRegionRect[] rects = IslandLayoutMath.ComputePassthroughRects(
                canvasWidthPx: 600,
                canvasHeightPx: 520,
                activeLeftPx: 229,
                activeTopPx: 0,
                activeWidthPx: 142,
                activeHeightPx: 42,
                allowPassthrough: true);

            Assert.Equal(3, rects.Length);
            Assert.Contains(new PassthroughRegionRect(0, 42, 600, 478), rects);
            Assert.Contains(new PassthroughRegionRect(0, 0, 229, 42), rects);
            Assert.Contains(new PassthroughRegionRect(371, 0, 229, 42), rects);
        }

        [Fact]
        public void ComputePassthroughRects_ReturnsEmptyWhenPassthroughDisabledForDragOrPopup()
        {
            PassthroughRegionRect[] rects = IslandLayoutMath.ComputePassthroughRects(
                canvasWidthPx: 600,
                canvasHeightPx: 520,
                activeLeftPx: 229,
                activeTopPx: 8,
                activeWidthPx: 142,
                activeHeightPx: 42,
                allowPassthrough: false);

            Assert.Empty(rects);
        }

        [Fact]
        public void ComputePassthroughRects_ReturnsEmptyWhenActiveCoversFullCanvas()
        {
            PassthroughRegionRect[] rects = IslandLayoutMath.ComputePassthroughRects(
                canvasWidthPx: 600,
                canvasHeightPx: 520,
                activeLeftPx: 0,
                activeTopPx: 0,
                activeWidthPx: 600,
                activeHeightPx: 520,
                allowPassthrough: true);

            Assert.Empty(rects);
        }

        [Fact]
        public void ArePassthroughRectsEqual_DetectsIdenticalAndModifiedRectSets()
        {
            var a = new[]
            {
                new PassthroughRegionRect(0, 0, 600, 8),
                new PassthroughRegionRect(0, 50, 600, 470)
            };
            var b = new[]
            {
                new PassthroughRegionRect(0, 0, 600, 8),
                new PassthroughRegionRect(0, 50, 600, 470)
            };
            var c = new[]
            {
                new PassthroughRegionRect(0, 0, 600, 8),
                new PassthroughRegionRect(0, 51, 600, 469)
            };

            Assert.True(IslandLayoutMath.ArePassthroughRectsEqual(a, b));
            Assert.False(IslandLayoutMath.ArePassthroughRectsEqual(a, c));
            Assert.False(IslandLayoutMath.ArePassthroughRectsEqual(a, System.Array.Empty<PassthroughRegionRect>()));
            Assert.False(IslandLayoutMath.ArePassthroughRectsEqual(a, null));
        }
    }
}
