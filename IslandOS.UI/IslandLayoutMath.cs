using System;

namespace IslandOS.UI
{
    /// <summary>
    /// Physical pixel bounds for the rounded pill inside the fixed canvas window (used for hit-testing).
    /// </summary>
    internal readonly record struct PillRegionBounds(
        int Left,
        int Top,
        int Width,
        int Height,
        int CornerDiameterPx);

    /// <summary>
    /// Visibility flags for persistent collapsed pill status badges rendered inside CollapsedStatusBadgeRail.
    /// </summary>
    internal readonly record struct CollapsedStatusBadgesState(
        bool ShowRamBadge,
        bool ShowDataGuardBadge,
        bool ShowVoicePromptBadge,
        bool ShowUpdateBadge,
        bool ShowPomodoroBadge,
        bool ShowTaskBadge)
    {
        public static CollapsedStatusBadgesState None => default;

        public int VisibleCount =>
            (ShowRamBadge ? 1 : 0)
            + (ShowDataGuardBadge ? 1 : 0)
            + (ShowVoicePromptBadge ? 1 : 0)
            + (ShowUpdateBadge ? 1 : 0)
            + (ShowPomodoroBadge ? 1 : 0)
            + (ShowTaskBadge ? 1 : 0);

        public bool HasAnyVisible => VisibleCount > 0;
    }

    /// <summary>
    /// Computed logical width and media track title max width for the collapsed pill.
    /// </summary>
    internal readonly record struct CollapsedPillLayout(
        double TargetWidthDip,
        double TrackTitleMaxWidthDip);

    /// <summary>
    /// Logical DIP bounds for the GPU-composited rounded pill clip geometry inside the fixed canvas window.
    /// </summary>
    internal readonly record struct PillClipBounds(
        float LeftDip,
        float TopDip,
        float WidthDip,
        float HeightDip,
        float CornerRadiusDip);

    /// <summary>
    /// Pure layout, GPU clip geometry, and hit-test math helpers decoupled from WinUI / Win32 APIs for testability.
    /// </summary>
    internal static class IslandLayoutMath
    {
        public const double MinPillWidthDip = 96;
        public const double MinPillHeightDip = 8;
        public const double MinPillRadiusDip = 4;
        public const double DefaultCanvasLogicalWidth = 580;
        public const double DefaultCanvasLogicalHeight = 480;
        public const float ClipDirtyEpsilonDip = 0.01f;

        public const double CollapsedHorizontalPaddingDip = 28; // CollapsedContent Padding="14,0"
        public const double PrimaryToBadgeRailSpacingDip = 8;
        public const double BadgeRailItemSpacingDip = 6;

        public const double CollapsedIdlePrimaryWidthDip = 96; // IdleCarousel Width="96"
        public const double MinCollapsedDefaultWidthDip = 142;

        public const double CollapsedMediaChromeWidthDip = 74; // 28 art + 2*10 spacing + 21 waveform + 5 safety buffer
        public const double DefaultMediaTrackTitleMaxWidthDip = 110;
        public const double MinMediaTrackTitleMaxWidthDip = 48;
        public const double MinCollapsedMediaNoTitleWidthDip = 165;
        public const double MinCollapsedMediaWithTitleWidthDip = 225;

        public const double RamBadgeWidthDip = 80;
        public const double DataGuardBadgeWidthDip = 22;
        public const double VoicePromptBadgeWidthDip = 22;
        public const double UpdateBadgeWidthDip = 68;
        public const double PomodoroBadgeWidthDip = 52;
        public const double TaskBadgeWidthDip = 46;

        public const double ExpandedHeightPaddingDip = 4;
        public const double MinExpandedHeightDip = 120;
        public const double MaxExpandedHeightDip = 455;
        public const double ExpandedHeightDeltaThresholdDip = 0.5;

        public const double SpringDimensionSettleThresholdDip = 0.25;
        public const double SpringRadiusSettleThresholdDip = 0.2;
        public const double SpringVelocitySettleThresholdDipPerSecond = 2.5;

        public static bool IsSpringSettled(
            double currentWidth,
            double targetWidth,
            double velocityWidth,
            double currentHeight,
            double targetHeight,
            double velocityHeight,
            double currentRadius,
            double targetRadius,
            double velocityRadius)
        {
            return Math.Abs(targetWidth - currentWidth) < SpringDimensionSettleThresholdDip
                && Math.Abs(velocityWidth) < SpringVelocitySettleThresholdDipPerSecond
                && Math.Abs(targetHeight - currentHeight) < SpringDimensionSettleThresholdDip
                && Math.Abs(velocityHeight) < SpringVelocitySettleThresholdDipPerSecond
                && Math.Abs(targetRadius - currentRadius) < SpringRadiusSettleThresholdDip
                && Math.Abs(velocityRadius) < SpringVelocitySettleThresholdDipPerSecond;
        }

        public static bool ShouldUseCollapsedTopLine(
            bool isTopEdgeLineStyle,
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
            return isTopEdgeLineStyle
                && !isExpanded
                && !isNotificationShowing
                && !isRecordingActive
                && !isVoiceListeningActive
                && !isOsdHudActive
                && !isDeviceAlertActive
                && !isBatteryAlertActive
                && !isTimerRunning
                && !isHighRamWarningActive
                && !isDataGuardActive
                && !isUpdateReadyToInstall
                && !isMediaPlaying;
        }

        public static double ComputeBadgeRailWidth(CollapsedStatusBadgesState badges)
        {
            int count = badges.VisibleCount;
            if (count == 0)
            {
                return 0;
            }

            double width = 0;
            if (badges.ShowRamBadge) width += RamBadgeWidthDip;
            if (badges.ShowDataGuardBadge) width += DataGuardBadgeWidthDip;
            if (badges.ShowVoicePromptBadge) width += VoicePromptBadgeWidthDip;
            if (badges.ShowUpdateBadge) width += UpdateBadgeWidthDip;
            if (badges.ShowPomodoroBadge) width += PomodoroBadgeWidthDip;
            if (badges.ShowTaskBadge) width += TaskBadgeWidthDip;

            width += (count - 1) * BadgeRailItemSpacingDip;
            return width;
        }

        public static double ComputeCollapsedMediaTrackTitleMaxWidth(
            CollapsedStatusBadgesState badges,
            double canvasLogicalW = DefaultCanvasLogicalWidth)
        {
            int count = badges.VisibleCount;
            double preferredTitleWidth = count switch
            {
                <= 1 => DefaultMediaTrackTitleMaxWidthDip,
                2 => 96,
                3 => 84,
                _ => 72
            };

            double badgeRailWidth = ComputeBadgeRailWidth(badges);
            double availableForTitle = canvasLogicalW
                - CollapsedHorizontalPaddingDip
                - CollapsedMediaChromeWidthDip
                - (count > 0 ? PrimaryToBadgeRailSpacingDip + badgeRailWidth : 0);

            if (availableForTitle <= 0)
            {
                return 0;
            }

            double boundedMax = Math.Min(preferredTitleWidth, availableForTitle);
            if (availableForTitle >= MinMediaTrackTitleMaxWidthDip)
            {
                return Math.Clamp(boundedMax, MinMediaTrackTitleMaxWidthDip, DefaultMediaTrackTitleMaxWidthDip);
            }

            return Math.Clamp(boundedMax, 0, DefaultMediaTrackTitleMaxWidthDip);
        }

        public static double ComputeCollapsedDefaultWidth(
            CollapsedStatusBadgesState badges,
            double canvasLogicalW = DefaultCanvasLogicalWidth)
        {
            double badgeRailWidth = ComputeBadgeRailWidth(badges);
            double contentWidth = CollapsedHorizontalPaddingDip
                + CollapsedIdlePrimaryWidthDip
                + (badges.HasAnyVisible ? PrimaryToBadgeRailSpacingDip + badgeRailWidth : 0);

            return Math.Clamp(
                Math.Max(MinCollapsedDefaultWidthDip, contentWidth),
                MinPillWidthDip,
                canvasLogicalW);
        }

        public static CollapsedPillLayout ComputeCollapsedMediaLayout(
            bool hasTrackTitle,
            CollapsedStatusBadgesState badges,
            double canvasLogicalW = DefaultCanvasLogicalWidth)
        {
            double trackTitleMaxWidth = ComputeCollapsedMediaTrackTitleMaxWidth(badges, canvasLogicalW);
            double badgeRailWidth = ComputeBadgeRailWidth(badges);
            double primaryWidth = hasTrackTitle
                ? CollapsedMediaChromeWidthDip + trackTitleMaxWidth
                : CollapsedMediaChromeWidthDip;
            double minWidth = hasTrackTitle
                ? MinCollapsedMediaWithTitleWidthDip
                : MinCollapsedMediaNoTitleWidthDip;

            double contentWidth = CollapsedHorizontalPaddingDip
                + primaryWidth
                + (badges.HasAnyVisible ? PrimaryToBadgeRailSpacingDip + badgeRailWidth : 0);

            double targetWidth = Math.Clamp(
                Math.Max(minWidth, contentWidth),
                MinPillWidthDip,
                canvasLogicalW);

            return new CollapsedPillLayout(targetWidth, trackTitleMaxWidth);
        }

        public static bool ShouldUseCompactHwnd(bool isExpanded, bool isNotificationShowing, bool isAnimating)
        {
            return !isExpanded && !isNotificationShowing && !isAnimating;
        }

        public static bool ShouldUseDwmSettledHwnd(bool isAnimating)
        {
            return !isAnimating;
        }

        public static PillClipBounds ComputePillClipBounds(
            double widthDip,
            double heightDip,
            double radiusDip,
            double canvasLogicalW = DefaultCanvasLogicalWidth,
            double canvasLogicalH = DefaultCanvasLogicalHeight)
        {
            double wDip = Math.Clamp(widthDip, MinPillWidthDip, canvasLogicalW);
            double hDip = Math.Clamp(heightDip, MinPillHeightDip, canvasLogicalH);
            double rDip = Math.Clamp(radiusDip, MinPillRadiusDip, Math.Min(wDip, hDip) / 2.0);
            double leftDip = (canvasLogicalW - wDip) / 2.0;

            return new PillClipBounds(
                (float)leftDip,
                0f,
                (float)wDip,
                (float)hDip,
                (float)rDip);
        }

        public static bool ShouldUpdatePillClip(
            PillClipBounds current,
            PillClipBounds previous,
            float epsilon = ClipDirtyEpsilonDip)
        {
            return MathF.Abs(current.LeftDip - previous.LeftDip) > epsilon
                || MathF.Abs(current.TopDip - previous.TopDip) > epsilon
                || MathF.Abs(current.WidthDip - previous.WidthDip) > epsilon
                || MathF.Abs(current.HeightDip - previous.HeightDip) > epsilon
                || MathF.Abs(current.CornerRadiusDip - previous.CornerRadiusDip) > epsilon;
        }

        public static bool IsPointInsidePillBounds(
            int pointX,
            int pointY,
            int pillLeft,
            int pillTop,
            int pillWidth,
            int pillHeight)
        {
            if (pillWidth <= 0 || pillHeight <= 0)
            {
                return false;
            }

            return pointX >= pillLeft
                && pointX < pillLeft + pillWidth
                && pointY >= pillTop
                && pointY < pillTop + pillHeight;
        }

        public static PillRegionBounds ComputePillRegionBounds(
            double widthDip,
            double heightDip,
            double radiusDip,
            double dpiScale,
            int canvasWidthPx,
            double canvasLogicalW = DefaultCanvasLogicalWidth,
            double canvasLogicalH = DefaultCanvasLogicalHeight)
        {
            double scale = dpiScale > 0 ? dpiScale : 1.0;
            double wDip = Math.Clamp(widthDip, MinPillWidthDip, canvasLogicalW);
            double hDip = Math.Clamp(heightDip, MinPillHeightDip, canvasLogicalH);
            double rDip = Math.Clamp(radiusDip, MinPillRadiusDip, Math.Min(wDip, hDip) / 2.0);

            int pillW = Math.Max(80, (int)Math.Round(wDip * scale));
            int pillH = Math.Max(6, (int)Math.Round(hDip * scale));
            int rPx = Math.Max(4, (int)Math.Round(rDip * 2 * scale));

            int leftInCanvas = (canvasWidthPx - pillW) / 2;
            int topInCanvas = 0;

            return new PillRegionBounds(leftInCanvas, topInCanvas, pillW, pillH, rPx);
        }

        public static bool ShouldUpdateGdiRegion(
            int left,
            int top,
            int width,
            int height,
            int cornerDiameterPx,
            int lastLeft,
            int lastTop,
            int lastWidth,
            int lastHeight,
            int lastCornerDiameterPx)
        {
            return left != lastLeft
                || top != lastTop
                || width != lastWidth
                || height != lastHeight
                || cornerDiameterPx != lastCornerDiameterPx;
        }

        public static double ClampExpandedHeight(double contentHeightWithMargin)
        {
            return Math.Clamp(
                contentHeightWithMargin + ExpandedHeightPaddingDip,
                MinExpandedHeightDip,
                MaxExpandedHeightDip);
        }

        public static bool ShouldUpdateExpandedHeight(
            double newHeight,
            double currentTargetHeight,
            double threshold = ExpandedHeightDeltaThresholdDip)
        {
            return Math.Abs(newHeight - currentTargetHeight) > threshold;
        }

        public static bool ShouldApplyExpandedSizeChanged(
            bool isExpanded,
            bool isExpandedContentVisible,
            double newContentHeight,
            double verticalMargin,
            double currentTargetHeight,
            out double clampedTargetHeight)
        {
            if (!isExpanded || !isExpandedContentVisible)
            {
                clampedTargetHeight = currentTargetHeight;
                return false;
            }

            clampedTargetHeight = ClampExpandedHeight(newContentHeight + verticalMargin);
            return ShouldUpdateExpandedHeight(clampedTargetHeight, currentTargetHeight);
        }
    }
}
