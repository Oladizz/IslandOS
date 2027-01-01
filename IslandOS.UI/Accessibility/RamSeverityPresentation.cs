using System;

namespace IslandOS.UI.Accessibility
{
    public enum RamSeverityTier
    {
        Normal = 0,
        Warning = 1,
        Critical = 2
    }

    /// <summary>
    /// Non-color visual and UI Automation presentation metadata for a RAM usage tier.
    /// </summary>
    public readonly struct RamSeverityInfo
    {
        public RamSeverityInfo(
            RamSeverityTier tier,
            int ramPercent,
            bool showCardBadge,
            string cardBadgeText,
            string collapsedPillText,
            string metricsSlideText,
            string cardIconGlyph,
            string metricsSlideIconGlyph,
            string collapsedPillIconGlyph,
            string gaugeAccessibleName,
            string collapsedPillAccessibleName,
            string collapsedPillToolTip)
        {
            Tier = tier;
            RamPercent = ramPercent;
            ShowCardBadge = showCardBadge;
            CardBadgeText = cardBadgeText;
            CollapsedPillText = collapsedPillText;
            MetricsSlideText = metricsSlideText;
            CardIconGlyph = cardIconGlyph;
            MetricsSlideIconGlyph = metricsSlideIconGlyph;
            CollapsedPillIconGlyph = collapsedPillIconGlyph;
            GaugeAccessibleName = gaugeAccessibleName;
            CollapsedPillAccessibleName = collapsedPillAccessibleName;
            CollapsedPillToolTip = collapsedPillToolTip;
        }

        public RamSeverityTier Tier { get; }
        public int RamPercent { get; }
        public bool ShowCardBadge { get; }
        public string CardBadgeText { get; }
        public string CollapsedPillText { get; }
        public string MetricsSlideText { get; }
        public string CardIconGlyph { get; }
        public string MetricsSlideIconGlyph { get; }
        public string CollapsedPillIconGlyph { get; }
        public string GaugeAccessibleName { get; }
        public string CollapsedPillAccessibleName { get; }
        public string CollapsedPillToolTip { get; }
    }

    /// <summary>
    /// Pure, WinRT-free helper that maps RAM usage and warning threshold to Normal, Warning,
    /// or Critical tiers along with distinct non-color labels, Segoe Fluent icon glyphs,
    /// and UI Automation names across SysRamCard, CollapsedRamIndicator, and MetricsSlide.
    /// </summary>
    public static class RamSeverityPresentation
    {
        public const int CriticalThresholdPercent = 90;

        // Distinct Segoe Fluent / MDL2 icon glyphs per tier
        public const string NormalCardGlyph = "\uE964";      // Memory / Component
        public const string NormalTickerGlyph = "\uE9D9";    // Diagnostic
        public const string WarningGlyph = "\uE7BA";         // Warning triangle
        public const string CriticalGlyph = "\uEA39";        // ErrorBadge

        public static RamSeverityTier Classify(int ramPercent, int warningThreshold)
        {
            int clampedRam = Math.Clamp(ramPercent, 0, 100);
            int clampedWarning = Math.Clamp(warningThreshold, 0, 100);

            if (clampedRam >= CriticalThresholdPercent)
            {
                return RamSeverityTier.Critical;
            }

            if (clampedRam >= clampedWarning)
            {
                return RamSeverityTier.Warning;
            }

            return RamSeverityTier.Normal;
        }

        public static RamSeverityInfo Resolve(int ramPercent, int warningThreshold, bool isSnoozed = false)
        {
            int clampedRam = Math.Clamp(ramPercent, 0, 100);
            RamSeverityTier tier = Classify(clampedRam, warningThreshold);
            string snoozeSuffix = isSnoozed ? " (popups snoozed)" : string.Empty;

            return tier switch
            {
                RamSeverityTier.Critical => new RamSeverityInfo(
                    tier: RamSeverityTier.Critical,
                    ramPercent: clampedRam,
                    showCardBadge: true,
                    cardBadgeText: "Critical",
                    collapsedPillText: $"RAM {clampedRam}% CRIT",
                    metricsSlideText: $"RAM {clampedRam}% CRIT",
                    cardIconGlyph: CriticalGlyph,
                    metricsSlideIconGlyph: CriticalGlyph,
                    collapsedPillIconGlyph: CriticalGlyph,
                    gaugeAccessibleName: "RAM usage, Critical",
                    collapsedPillAccessibleName: $"RAM critical: {clampedRam}% used{snoozeSuffix}. Open System module",
                    collapsedPillToolTip: isSnoozed
                        ? "RAM critical (popups snoozed this session) — click to open System, right-click to resume"
                        : "RAM critical — click to open System, right-click to snooze popups"),

                RamSeverityTier.Warning => new RamSeverityInfo(
                    tier: RamSeverityTier.Warning,
                    ramPercent: clampedRam,
                    showCardBadge: true,
                    cardBadgeText: "Warning",
                    collapsedPillText: $"RAM {clampedRam}% WARN",
                    metricsSlideText: $"RAM {clampedRam}% WARN",
                    cardIconGlyph: WarningGlyph,
                    metricsSlideIconGlyph: WarningGlyph,
                    collapsedPillIconGlyph: WarningGlyph,
                    gaugeAccessibleName: "RAM usage, Warning",
                    collapsedPillAccessibleName: $"RAM warning: {clampedRam}% used{snoozeSuffix}. Open System module",
                    collapsedPillToolTip: isSnoozed
                        ? "High RAM warning (popups snoozed this session) — click to open System, right-click to resume"
                        : "High RAM warning — click to open System, right-click to snooze popups"),

                _ => new RamSeverityInfo(
                    tier: RamSeverityTier.Normal,
                    ramPercent: clampedRam,
                    showCardBadge: false,
                    cardBadgeText: string.Empty,
                    collapsedPillText: $"RAM {clampedRam}%",
                    metricsSlideText: $"RAM {clampedRam}%",
                    cardIconGlyph: NormalCardGlyph,
                    metricsSlideIconGlyph: NormalTickerGlyph,
                    collapsedPillIconGlyph: NormalCardGlyph,
                    gaugeAccessibleName: "RAM usage",
                    collapsedPillAccessibleName: $"RAM usage: {clampedRam}% used{snoozeSuffix}. Open System module",
                    collapsedPillToolTip: isSnoozed
                        ? "RAM usage (popups snoozed this session) — click to open System, right-click to resume"
                        : "RAM usage — click to open System, right-click to snooze popups")
            };
        }
    }
}
