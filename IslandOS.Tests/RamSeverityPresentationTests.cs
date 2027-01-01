using System;
using System.Collections.Generic;
using IslandOS.UI.Accessibility;
using Xunit;

namespace IslandOS.Tests
{
    public sealed class RamSeverityPresentationTests
    {
        [Theory]
        [InlineData(0, 80, RamSeverityTier.Normal)]
        [InlineData(79, 80, RamSeverityTier.Normal)]
        [InlineData(80, 80, RamSeverityTier.Warning)]
        [InlineData(89, 80, RamSeverityTier.Warning)]
        [InlineData(90, 80, RamSeverityTier.Critical)]
        [InlineData(100, 80, RamSeverityTier.Critical)]
        [InlineData(74, 75, RamSeverityTier.Normal)]
        [InlineData(75, 75, RamSeverityTier.Warning)]
        [InlineData(84, 85, RamSeverityTier.Normal)]
        [InlineData(85, 85, RamSeverityTier.Warning)]
        [InlineData(89, 90, RamSeverityTier.Normal)]
        [InlineData(90, 90, RamSeverityTier.Critical)]
        [InlineData(-5, 80, RamSeverityTier.Normal)]
        [InlineData(120, 80, RamSeverityTier.Critical)]
        public void Classify_MapsPercentageAndThresholdToExpectedTier(int ramPercent, int warningThreshold, RamSeverityTier expected)
        {
            Assert.Equal(expected, RamSeverityPresentation.Classify(ramPercent, warningThreshold));
        }

        [Fact]
        public void Resolve_ReturnsDistinctNonColorCuesAcrossAllThreeTiers()
        {
            var normal = RamSeverityPresentation.Resolve(64, 80);
            var warning = RamSeverityPresentation.Resolve(84, 80);
            var critical = RamSeverityPresentation.Resolve(92, 80);

            Assert.Equal(RamSeverityTier.Normal, normal.Tier);
            Assert.Equal(RamSeverityTier.Warning, warning.Tier);
            Assert.Equal(RamSeverityTier.Critical, critical.Tier);

            // SysRamCard badge visibility and text
            Assert.False(normal.ShowCardBadge);
            Assert.Equal(string.Empty, normal.CardBadgeText);
            Assert.True(warning.ShowCardBadge);
            Assert.Equal("Warning", warning.CardBadgeText);
            Assert.True(critical.ShowCardBadge);
            Assert.Equal("Critical", critical.CardBadgeText);

            // Compact pill and idle ticker labels
            Assert.Equal("RAM 64%", normal.CollapsedPillText);
            Assert.Equal("RAM 84% WARN", warning.CollapsedPillText);
            Assert.Equal("RAM 92% CRIT", critical.CollapsedPillText);
            Assert.Equal("RAM 64%", normal.MetricsSlideText);
            Assert.Equal("RAM 84% WARN", warning.MetricsSlideText);
            Assert.Equal("RAM 92% CRIT", critical.MetricsSlideText);

            // Distinct Segoe Fluent icon glyphs across Normal, Warning, Critical on every surface
            var cardGlyphs = new HashSet<string> { normal.CardIconGlyph, warning.CardIconGlyph, critical.CardIconGlyph };
            var tickerGlyphs = new HashSet<string> { normal.MetricsSlideIconGlyph, warning.MetricsSlideIconGlyph, critical.MetricsSlideIconGlyph };
            var pillGlyphs = new HashSet<string> { normal.CollapsedPillIconGlyph, warning.CollapsedPillIconGlyph, critical.CollapsedPillIconGlyph };
            Assert.Equal(3, cardGlyphs.Count);
            Assert.Equal(3, tickerGlyphs.Count);
            Assert.Equal(3, pillGlyphs.Count);

            // Distinct UIA names for SysRamBar and CollapsedRamIndicator
            Assert.Equal("RAM usage", normal.GaugeAccessibleName);
            Assert.Equal("RAM usage, Warning", warning.GaugeAccessibleName);
            Assert.Equal("RAM usage, Critical", critical.GaugeAccessibleName);

            Assert.Contains("warning", warning.CollapsedPillAccessibleName, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("84%", warning.CollapsedPillAccessibleName, StringComparison.Ordinal);
            Assert.Contains("critical", critical.CollapsedPillAccessibleName, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("92%", critical.CollapsedPillAccessibleName, StringComparison.Ordinal);
            Assert.NotEqual(warning.CollapsedPillAccessibleName, critical.CollapsedPillAccessibleName);
        }

        [Fact]
        public void Resolve_IncludesSnoozeStatusInCollapsedAccessibleNameAndToolTip()
        {
            var warningSnoozed = RamSeverityPresentation.Resolve(85, 80, isSnoozed: true);
            var criticalSnoozed = RamSeverityPresentation.Resolve(95, 80, isSnoozed: true);

            Assert.Contains("popups snoozed", warningSnoozed.CollapsedPillAccessibleName, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("popups snoozed", warningSnoozed.CollapsedPillToolTip, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("popups snoozed", criticalSnoozed.CollapsedPillAccessibleName, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("popups snoozed", criticalSnoozed.CollapsedPillToolTip, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("critical", criticalSnoozed.CollapsedPillToolTip, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void Resolve_ClampsOutOfRangePercentages_AndKeepsCollapsedPillTextCompact()
        {
            var low = RamSeverityPresentation.Resolve(-10, 80);
            var high = RamSeverityPresentation.Resolve(140, 80);

            Assert.Equal(0, low.RamPercent);
            Assert.Equal("RAM 0%", low.CollapsedPillText);
            Assert.Equal(100, high.RamPercent);
            Assert.Equal("RAM 100% CRIT", high.CollapsedPillText);
            Assert.True(high.CollapsedPillText.Length <= 16, $"Collapsed pill text '{high.CollapsedPillText}' is too wide for collapsed shell.");
        }
    }
}
