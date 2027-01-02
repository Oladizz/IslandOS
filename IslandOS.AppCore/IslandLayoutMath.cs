using System;
using System.Collections.Generic;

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
    /// Window-relative physical pixel rectangle passed to InputNonClientPointerSource.SetRegionRects
    /// for NonClientRegionKind.Passthrough.
    /// </summary>
    internal readonly record struct PassthroughRegionRect(
        int X,
        int Y,
        int Width,
        int Height);

    /// <summary>
    /// Visibility flags for persistent collapsed pill status badges rendered inside CollapsedStatusBadgeRail.
    /// </summary>
    internal readonly record struct CollapsedStatusBadgesState(
        bool ShowRamBadge,
        bool ShowDataGuardBadge,
        bool ShowVoicePromptBadge,
        bool ShowUpdateBadge,
        bool ShowPomodoroBadge,
        bool ShowTaskBadge,
        bool ShowMeetingBadge = false,
        bool ShowKeepAwakeBadge = false,
        bool ShowMicMutedBadge = false,
        bool ShowMicPrivacyBadge = false,
        bool ShowCameraPrivacyBadge = false,
        bool ShowLowBatteryBadge = false,
        bool ShowDownloadBadge = false)
    {
        public static CollapsedStatusBadgesState None => default;

        public int VisibleCount =>
            (ShowRamBadge ? 1 : 0)
            + (ShowDataGuardBadge ? 1 : 0)
            + (ShowVoicePromptBadge ? 1 : 0)
            + (ShowUpdateBadge ? 1 : 0)
            + (ShowPomodoroBadge ? 1 : 0)
            + (ShowTaskBadge ? 1 : 0)
            + (ShowMeetingBadge ? 1 : 0)
            + (ShowKeepAwakeBadge ? 1 : 0)
            + (ShowMicMutedBadge ? 1 : 0)
            + (ShowMicPrivacyBadge ? 1 : 0)
            + (ShowCameraPrivacyBadge ? 1 : 0)
            + (ShowLowBatteryBadge ? 1 : 0)
            + (ShowDownloadBadge ? 1 : 0);

        public bool HasAnyVisible => VisibleCount > 0;
    }

    /// <summary>
    /// Computed logical width and media track title max width for the collapsed pill.
    /// </summary>
    internal readonly record struct CollapsedPillLayout(
        double TargetWidthDip,
        double TrackTitleMaxWidthDip);

    /// <summary>
    /// Immutable physical-pixel bounds and identity of a connected display monitor.
    /// </summary>
    internal readonly record struct DisplayMonitorInfo(
        string Id,
        string Label,
        int X,
        int Y,
        int Width,
        int Height,
        bool IsPrimary)
    {
        public int Right => X + Width;
        public int Bottom => Y + Height;

        public bool ContainsPoint(int px, int py)
        {
            return px >= X && px < Right && py >= Y && py < Bottom;
        }
    }

    /// <summary>
    /// Result of computing clamped physical canvas bounds without mutating stored logical offsets.
    /// </summary>
    internal readonly record struct CanvasPlacementResult(
        int CanvasX,
        int CanvasY,
        int CanvasW,
        int CanvasH,
        double ClampedOffsetX,
        double ClampedOffsetY,
        bool WasClamped);

    /// <summary>
    /// Result of dragging the island across one or more connected monitors.
    /// </summary>
    internal readonly record struct CrossMonitorDragResult(
        DisplayMonitorInfo ActiveMonitor,
        int CanvasX,
        int CanvasY,
        double OffsetX,
        double OffsetY);

    /// <summary>
    /// Inclusive physical-pixel screen rectangle for cursor hit-testing.
    /// </summary>
    internal readonly record struct LayoutScreenRect(
        int Left,
        int Top,
        int Right,
        int Bottom)
    {
        public bool Contains(int x, int y)
        {
            return x >= Left && x <= Right && y >= Top && y <= Bottom;
        }
    }

    /// <summary>
    /// Logical DIP bounds for the GPU-composited rounded pill or bezel-notch clip geometry inside the fixed canvas window.
    /// </summary>
    internal readonly record struct PillClipBounds(
        float LeftDip,
        float TopDip,
        float WidthDip,
        float HeightDip,
        float CornerRadiusDip,
        bool FlatTopCorners = false);

    /// <summary>
    /// Pure local-space path coordinates (0..WidthDip, 0..HeightDip) for a top-bezel-fused notch
    /// with flat 90-degree top corners and smooth cubic-Bezier rounded bottom corners.
    /// </summary>
    internal readonly record struct BezelNotchPathGeometryData(
        float WidthDip,
        float HeightDip,
        float BottomRadiusDip,
        float RightEdgeEndY,
        float BottomRightCp1X,
        float BottomRightCp1Y,
        float BottomRightCp2X,
        float BottomRightCp2Y,
        float BottomRightEndX,
        float BottomRightEndY,
        float BottomLeftStartX,
        float BottomLeftStartY,
        float BottomLeftCp1X,
        float BottomLeftCp1Y,
        float BottomLeftCp2X,
        float BottomLeftCp2Y,
        float BottomLeftEndX,
        float BottomLeftEndY);

    /// <summary>
    /// Deterministic expanded-shell width tier, minimum TopNav bar width, resolved shell width,
    /// and whether secondary tabs must fold into MoreTabsButton to avoid crowding or clipping.
    /// </summary>
    internal readonly record struct ExpandedTabLayoutSpec(
        double TierWidthDip,
        double MinTopNavWidthDip,
        double ResolvedWidthDip,
        bool FoldOverflowTabs);

    /// <summary>
    /// Pure transition specification for crossfading outgoing and incoming expanded module panels
    /// over 140ms with a subtle 4px horizontal slide.
    /// </summary>
    internal readonly record struct TabCrossfadeSpec(
        bool Animate,
        int DurationMs,
        float IncomingStartOffsetXDip,
        float OutgoingEndOffsetXDip);

    /// <summary>
    /// Pure layout, multi-monitor clamping, cross-monitor drag, DPI scaling, GPU clip geometry, and hit-test math helpers
    /// decoupled from WinUI / Win32 APIs for unit testability.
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
        public const double MinCollapsedMediaNoTitleWidthDip = 166;
        public const double MinCollapsedMediaWithTitleWidthDip = 226;

        public const double RamBadgeWidthDip = 54;
        public const double DataGuardBadgeWidthDip = 22;
        public const double VoicePromptBadgeWidthDip = 22;
        public const double UpdateBadgeWidthDip = 22;
        public const double PomodoroBadgeWidthDip = 64;
        public const double TaskBadgeWidthDip = 46;
        public const double MeetingBadgeWidthDip = 58;
        public const double KeepAwakeBadgeWidthDip = 58;
        public const double MicMutedBadgeWidthDip = 22;
        public const double PrivacyDotBadgeWidthDip = 12;
        public const double LowBatteryBadgeWidthDip = 54;
        public const double DownloadBadgeWidthDip = 64;

        public const double ExpandedCompactTabLogicalWidthDip = 392;
        public const double ExpandedMediumTabLogicalWidthDip = 456;
        public const double ExpandedWideTabLogicalWidthDip = 516;
        public const double ExpandedTabLogicalWidthDip = ExpandedWideTabLogicalWidthDip;

        public const double ExpandedContentHorizontalMarginDip = 28; // ExpandedContent Margin="14,12,14,14"
        public const double TopNavTabButtonWidthDip = 30;
        public const double TopNavSelectedTabExtraWidthDip = 56; // Extra width for the active tab's text label + horizontal padding
        public const double TopNavTabSpacingDip = 4;
        public const double TopNavGroupDividerWidthDip = 9; // 1px hairline + 2px left/right margins + 4px stack spacing
        public const int TopNavPrimaryTabCount = 5;
        public const int TopNavAllTabCount = 10;
        public const double TopNavMoreButtonCollapsedWidthDip = 30;
        public const double TopNavMoreButtonActiveMaxWidthDip = 112;
        public const double TopNavRightControlsBaseWidthDip = 73; // 8 left margin + 30 Settings + 5 spacing + 30 Close
        public const double TopNavCommandToggleExtraWidthDip = 33; // 28 command toggle + 5 spacing (hidden when Move badge shown)
        public const double TopNavDragUnlockBadgeExtraWidthDip = 69; // 64 Move badge + 5 spacing
        public const double TopNavSafetyBufferDip = 8;

        public const int TabCrossfadeDurationMs = 140;
        public const float TabCrossfadeSlideDistanceDip = 4.0f;

        public const double CollapsedInitialWidthDip = 138;
        public const double CollapsedDefaultHeightDip = 42;
        public const double CollapsedPillCornerRadiusDip = 8;
        public const double NotificationCornerRadiusDip = 14;
        public const double ExpandedCardCornerRadiusDip = 16;
        public const double TopEdgeLineCornerRadiusDip = 4;
        public const double DefaultPillCornerRadiusDip = CollapsedPillCornerRadiusDip;
        public const double MaxShadowTopInsetDip = 8;
        public const double ExpandedHeightPaddingDip = 4;
        public const double MinExpandedHeightDip = 120;
        public const double MaxExpandedHeightDip = 455;
        public const double DefaultExpandedEstimateHeightDip = 290;
        public const double DefaultNotificationBannerHeightDip = 84;
        public const double MinNotificationBannerHeightDip = 72;
        public const double MaxNotificationBannerHeightDip = 115;
        public const double ExpandedHeightDeltaThresholdDip = 0.5;

        private const float QuarterCircleBezierKappa = 0.55228475f;

        public static double GetExpandedTabLogicalWidth(string activeTab)
        {
            return activeTab switch
            {
                "Media" or "Pomodoro" or "Voice" => ExpandedCompactTabLogicalWidthDip,
                "Clipboard" or "Tasks" or "Record" => ExpandedMediumTabLogicalWidthDip,
                "System" or "Calendar" or "DataGuard" or "Shelf" or "Settings" => ExpandedWideTabLogicalWidthDip,
                _ => ExpandedWideTabLogicalWidthDip
            };
        }

        public static double ComputeTopNavMinLogicalWidth(
            bool foldOverflowTabs,
            bool isOverflowTabActive,
            bool isPositionUnlocked,
            bool hasSelectedNavTabLabel = true)
        {
            double selectedTabExtraWidth = (!isOverflowTabActive && hasSelectedNavTabLabel)
                ? TopNavSelectedTabExtraWidthDip
                : 0;

            double navStackWidth;
            if (foldOverflowTabs)
            {
                double moreButtonWidth = isOverflowTabActive
                    ? TopNavMoreButtonActiveMaxWidthDip
                    : TopNavMoreButtonCollapsedWidthDip;
                navStackWidth = (TopNavPrimaryTabCount * TopNavTabButtonWidthDip)
                    + selectedTabExtraWidth
                    + (TopNavPrimaryTabCount * TopNavTabSpacingDip)
                    + moreButtonWidth;
            }
            else
            {
                navStackWidth = (TopNavAllTabCount * TopNavTabButtonWidthDip)
                    + selectedTabExtraWidth
                    + ((TopNavAllTabCount - 1) * TopNavTabSpacingDip)
                    + TopNavGroupDividerWidthDip;
            }

            double rightControlsWidth = TopNavRightControlsBaseWidthDip
                + (isPositionUnlocked ? TopNavDragUnlockBadgeExtraWidthDip : TopNavCommandToggleExtraWidthDip);

            return ExpandedContentHorizontalMarginDip
                + navStackWidth
                + TopNavSafetyBufferDip
                + rightControlsWidth;
        }

        public static ExpandedTabLayoutSpec ResolveExpandedTabLayout(
            string activeTab,
            bool focusUiMode,
            bool isPositionUnlocked)
        {
            double tierWidth = GetExpandedTabLogicalWidth(activeTab);
            bool hasSelectedNavTabLabel = !string.Equals(activeTab, "Settings", StringComparison.Ordinal);

            bool foldOverflowTabs = focusUiMode;
            bool isOverflowTabActive = foldOverflowTabs && MoreTabsStateHelper.IsOverflowTabTag(activeTab);
            double minTopNavWidth = ComputeTopNavMinLogicalWidth(
                foldOverflowTabs,
                isOverflowTabActive,
                isPositionUnlocked,
                hasSelectedNavTabLabel: hasSelectedNavTabLabel && !isOverflowTabActive);

            double resolvedWidth = Math.Clamp(
                Math.Max(tierWidth, minTopNavWidth),
                MinPillWidthDip,
                DefaultCanvasLogicalWidth);

            return new ExpandedTabLayoutSpec(
                TierWidthDip: tierWidth,
                MinTopNavWidthDip: minTopNavWidth,
                ResolvedWidthDip: resolvedWidth,
                FoldOverflowTabs: foldOverflowTabs);
        }

        public static int GetModuleTabOrderIndex(string tag)
        {
            return tag switch
            {
                "Media" => 0,
                "System" => 1,
                "DataGuard" => 2,
                "Record" => 3,
                "Voice" => 4,
                "Calendar" => 5,
                "Tasks" => 6,
                "Clipboard" => 7,
                "Shelf" => 8,
                "Pomodoro" => 9,
                "Settings" => 10,
                _ => -1
            };
        }

        public static TabCrossfadeSpec ResolveTabCrossfade(
            string outgoingTab,
            string incomingTab,
            bool isExpanded,
            bool animationsEnabled)
        {
            if (!isExpanded
                || !animationsEnabled
                || string.IsNullOrWhiteSpace(outgoingTab)
                || string.IsNullOrWhiteSpace(incomingTab)
                || string.Equals(outgoingTab, incomingTab, StringComparison.Ordinal))
            {
                return new TabCrossfadeSpec(
                    Animate: false,
                    DurationMs: 0,
                    IncomingStartOffsetXDip: 0f,
                    OutgoingEndOffsetXDip: 0f);
            }

            int outgoingIndex = GetModuleTabOrderIndex(outgoingTab);
            int incomingIndex = GetModuleTabOrderIndex(incomingTab);
            bool movingForward = outgoingIndex < 0 || incomingIndex < 0 || incomingIndex >= outgoingIndex;
            float incomingStartX = movingForward ? TabCrossfadeSlideDistanceDip : -TabCrossfadeSlideDistanceDip;
            float outgoingEndX = -incomingStartX;

            return new TabCrossfadeSpec(
                Animate: true,
                DurationMs: TabCrossfadeDurationMs,
                IncomingStartOffsetXDip: incomingStartX,
                OutgoingEndOffsetXDip: outgoingEndX);
        }

        public static double ComputeFallbackNavIndicatorOffsetX(int visibleButtonIndex)
        {
            int safeIndex = Math.Max(0, visibleButtonIndex);
            return safeIndex * (TopNavTabButtonWidthDip + TopNavTabSpacingDip);
        }

        public static double ComputeAdaptiveCornerRadius(
            bool isExpanded,
            bool isNotificationShowing,
            bool isCollapsedTopLineActive,
            double targetHeightDip)
        {
            if (isExpanded)
            {
                return ExpandedCardCornerRadiusDip;
            }

            if (isNotificationShowing)
            {
                return NotificationCornerRadiusDip;
            }

            if (isCollapsedTopLineActive)
            {
                return TopEdgeLineCornerRadiusDip;
            }

            double maxRadius = Math.Max(MinPillRadiusDip, targetHeightDip / 2.0);
            return Math.Clamp(CollapsedPillCornerRadiusDip, MinPillRadiusDip, maxRadius);
        }

        public static double ComputeEffectiveShellOffsetY(CollapsedShellStyle style, double customOffsetY)
        {
            if (style == CollapsedShellStyle.TopBezelNotch)
            {
                return 0;
            }

            if (style == CollapsedShellStyle.TopEdgeLine && Math.Abs(customOffsetY - 8) < 2)
            {
                return 0;
            }

            return customOffsetY;
        }

        public static double ComputeShellTopInsetDip(CollapsedShellStyle style, double customOffsetY)
        {
            if (style == CollapsedShellStyle.TopBezelNotch || style == CollapsedShellStyle.TopEdgeLine)
            {
                return 0;
            }

            return Math.Clamp(customOffsetY, 0, MaxShadowTopInsetDip);
        }

        public static BezelNotchPathGeometryData ComputeBezelNotchPathGeometry(
            float widthDip,
            float heightDip,
            float bottomRadiusDip)
        {
            float w = MathF.Max(1f, widthDip);
            float h = MathF.Max(1f, heightDip);
            float r = Math.Clamp(bottomRadiusDip, 0f, MathF.Min(w / 2f, h));
            float k = r * QuarterCircleBezierKappa;

            return new BezelNotchPathGeometryData(
                WidthDip: w,
                HeightDip: h,
                BottomRadiusDip: r,
                RightEdgeEndY: h - r,
                BottomRightCp1X: w,
                BottomRightCp1Y: h - r + k,
                BottomRightCp2X: w - r + k,
                BottomRightCp2Y: h,
                BottomRightEndX: w - r,
                BottomRightEndY: h,
                BottomLeftStartX: r,
                BottomLeftStartY: h,
                BottomLeftCp1X: r - k,
                BottomLeftCp1Y: h,
                BottomLeftCp2X: 0f,
                BottomLeftCp2Y: h - r + k,
                BottomLeftEndX: 0f,
                BottomLeftEndY: h - r);
        }

        public const double BaseHoverMarginDip = 16.0;
        public const double BaseDragThresholdDip = 3.0;
        public const double BaseClickThresholdDip = 4.0;
        public const double MoreTabsButtonPaddingDip = 10.0;
        public const double FlyoutPopupPaddingDip = 12.0;
        public const double FallbackMenuLeftOffsetDip = 185.0;
        public const double FallbackMenuRightPadDip = 12.0;
        public const double FallbackMenuBottomExtendDip = 210.0;

        public static double NormalizeDpiScale(double dpiScale)
        {
            return dpiScale > 0 && !double.IsNaN(dpiScale) && !double.IsInfinity(dpiScale)
                ? dpiScale
                : 1.0;
        }

        public static double DpiToScale(uint dpi)
        {
            return dpi > 0 ? dpi / 96.0 : 1.0;
        }

        public static int GetScaledHoverMarginPx(double dpiScale)
        {
            double scale = NormalizeDpiScale(dpiScale);
            return Math.Max(1, (int)Math.Round(BaseHoverMarginDip * scale));
        }

        public static double GetScaledDragThresholdPx(double dpiScale)
        {
            double scale = NormalizeDpiScale(dpiScale);
            return Math.Max(1.0, BaseDragThresholdDip * scale);
        }

        public static double GetScaledClickThresholdPx(double dpiScale)
        {
            double scale = NormalizeDpiScale(dpiScale);
            return Math.Max(1.0, BaseClickThresholdDip * scale);
        }

        public static (int OriginX, int OriginY) GetActiveWindowOrigin(
            bool isCompactHwndActive,
            int compactHwndX,
            int compactHwndY,
            int canvasX,
            int canvasY)
        {
            return isCompactHwndActive
                ? (compactHwndX, compactHwndY)
                : (canvasX, canvasY);
        }

        public static LayoutScreenRect ComputePaddedScreenRect(
            int originX,
            int originY,
            double dipX,
            double dipY,
            double dipWidth,
            double dipHeight,
            double padDip,
            double dpiScale)
        {
            double scale = NormalizeDpiScale(dpiScale);
            int padPx = Math.Max(0, (int)Math.Round(padDip * scale));
            int xPx = originX + (int)Math.Round(dipX * scale);
            int yPx = originY + (int)Math.Round(dipY * scale);
            int wPx = Math.Max(0, (int)Math.Round(dipWidth * scale));
            int hPx = Math.Max(0, (int)Math.Round(dipHeight * scale));

            return new LayoutScreenRect(
                Left: xPx - padPx,
                Top: yPx - padPx,
                Right: xPx + wPx + padPx,
                Bottom: yPx + hPx + padPx);
        }

        public static bool IsPointInMoreTabsOrFlyout(
            int cursorX,
            int cursorY,
            int originX,
            int originY,
            double buttonDipX,
            double buttonDipY,
            double buttonDipWidth,
            double buttonDipHeight,
            IReadOnlyList<(double X, double Y, double Width, double Height)> openPopupBoundsDip,
            double dpiScale)
        {
            double scale = NormalizeDpiScale(dpiScale);

            LayoutScreenRect buttonRect = ComputePaddedScreenRect(
                originX,
                originY,
                buttonDipX,
                buttonDipY,
                buttonDipWidth,
                buttonDipHeight,
                MoreTabsButtonPaddingDip,
                scale);

            if (buttonRect.Contains(cursorX, cursorY))
            {
                return true;
            }

            if (openPopupBoundsDip != null)
            {
                for (int i = 0; i < openPopupBoundsDip.Count; i++)
                {
                    var pop = openPopupBoundsDip[i];
                    if (pop.Width <= 0 || pop.Height <= 0) continue;

                    LayoutScreenRect popupRect = ComputePaddedScreenRect(
                        originX,
                        originY,
                        pop.X,
                        pop.Y,
                        pop.Width,
                        pop.Height,
                        FlyoutPopupPaddingDip,
                        scale);

                    if (popupRect.Contains(cursorX, cursorY))
                    {
                        return true;
                    }
                }
            }

            // Fallback bridge directly below MoreTabsButton
            int menuLeft = buttonRect.Right - (int)Math.Round(FallbackMenuLeftOffsetDip * scale);
            int menuRight = buttonRect.Right + (int)Math.Round(FallbackMenuRightPadDip * scale);
            int menuTop = buttonRect.Top;
            int menuBottom = buttonRect.Bottom + (int)Math.Round(FallbackMenuBottomExtendDip * scale);
            var fallbackBridge = new LayoutScreenRect(menuLeft, menuTop, menuRight, menuBottom);
            return fallbackBridge.Contains(cursorX, cursorY);
        }

        public static bool TrySelectTargetMonitor(
            IReadOnlyList<DisplayMonitorInfo> monitors,
            string preferredMonitorId,
            out DisplayMonitorInfo selected)
        {
            if (monitors == null || monitors.Count == 0)
            {
                selected = default;
                return false;
            }

            if (!string.IsNullOrWhiteSpace(preferredMonitorId))
            {
                for (int i = 0; i < monitors.Count; i++)
                {
                    if (string.Equals(monitors[i].Id, preferredMonitorId, StringComparison.OrdinalIgnoreCase))
                    {
                        selected = monitors[i];
                        return true;
                    }
                }
            }

            for (int i = 0; i < monitors.Count; i++)
            {
                if (monitors[i].IsPrimary)
                {
                    selected = monitors[i];
                    return true;
                }
            }

            selected = monitors[0];
            return true;
        }

        public static DisplayMonitorInfo FindMonitorForPoint(
            IReadOnlyList<DisplayMonitorInfo> monitors,
            int x,
            int y,
            DisplayMonitorInfo fallback)
        {
            if (monitors == null || monitors.Count == 0)
            {
                return fallback;
            }

            for (int i = 0; i < monitors.Count; i++)
            {
                if (monitors[i].ContainsPoint(x, y))
                {
                    return monitors[i];
                }
            }

            // Nearest monitor by squared distance to monitor rectangle
            DisplayMonitorInfo nearest = monitors[0];
            long bestDistSq = long.MaxValue;
            for (int i = 0; i < monitors.Count; i++)
            {
                var m = monitors[i];
                int maxX = Math.Max(m.X, m.Right - 1);
                int maxY = Math.Max(m.Y, m.Bottom - 1);
                int clampedX = Math.Clamp(x, m.X, maxX);
                int clampedY = Math.Clamp(y, m.Y, maxY);
                long dx = (long)x - clampedX;
                long dy = (long)y - clampedY;
                long distSq = dx * dx + dy * dy;
                if (distSq < bestDistSq)
                {
                    bestDistSq = distSq;
                    nearest = m;
                }
            }

            return nearest;
        }

        public static (int MinX, int MaxX, int MinY, int MaxY) ComputeCanvasClampBounds(
            DisplayMonitorInfo monitor,
            int canvasW,
            int canvasH,
            double dpiScale)
        {
            double scale = NormalizeDpiScale(dpiScale);
            int halfSlackX = (canvasW - (int)Math.Round(160 * scale)) / 2;
            int rawMinX = monitor.X - halfSlackX;
            int rawMaxX = monitor.X + monitor.Width - canvasW + halfSlackX;
            int minX = Math.Min(rawMinX, rawMaxX);
            int maxX = Math.Max(rawMinX, rawMaxX);

            int minY = monitor.Y;
            int maxY = Math.Max(monitor.Y, monitor.Y + monitor.Height - (int)Math.Round(60 * scale));
            return (minX, maxX, minY, maxY);
        }

        public static CanvasPlacementResult ComputeClampedCanvasPlacement(
            DisplayMonitorInfo monitor,
            double customOffsetX,
            double customOffsetY,
            bool isTopEdgeLine,
            double dpiScale,
            double canvasLogicalW = DefaultCanvasLogicalWidth,
            double canvasLogicalH = DefaultCanvasLogicalHeight)
        {
            double scale = NormalizeDpiScale(dpiScale);
            int canvasW = (int)Math.Round(canvasLogicalW * scale);
            int canvasH = (int)Math.Round(canvasLogicalH * scale);

            int baseCenterX = monitor.X + (monitor.Width - canvasW) / 2;
            int desiredX = baseCenterX + (int)Math.Round(customOffsetX * scale);
            double effectiveOffsetY = (isTopEdgeLine && Math.Abs(customOffsetY - 8) < 2)
                ? 0
                : customOffsetY;
            int desiredY = monitor.Y + (int)Math.Round(effectiveOffsetY * scale);

            var (minX, maxX, minY, maxY) = ComputeCanvasClampBounds(monitor, canvasW, canvasH, scale);
            int canvasX = Math.Clamp(desiredX, minX, maxX);
            int canvasY = Math.Clamp(desiredY, minY, maxY);

            double clampedOffsetX = (canvasX - baseCenterX) / scale;
            double clampedOffsetY = (canvasY - monitor.Y) / scale;
            bool wasClamped = canvasX != desiredX || canvasY != desiredY;

            return new CanvasPlacementResult(
                canvasX,
                canvasY,
                canvasW,
                canvasH,
                clampedOffsetX,
                clampedOffsetY,
                wasClamped);
        }

        public static CrossMonitorDragResult ComputeCrossMonitorDrag(
            IReadOnlyList<DisplayMonitorInfo> monitors,
            DisplayMonitorInfo fallbackMonitor,
            int cursorX,
            int cursorY,
            int proposedCanvasX,
            int proposedCanvasY,
            int canvasW,
            int canvasH,
            double dpiScale)
        {
            double scale = NormalizeDpiScale(dpiScale);
            DisplayMonitorInfo activeMonitor = FindMonitorForPoint(monitors, cursorX, cursorY, fallbackMonitor);
            var (minX, maxX, minY, maxY) = ComputeCanvasClampBounds(activeMonitor, canvasW, canvasH, scale);

            int canvasX = Math.Clamp(proposedCanvasX, minX, maxX);
            int canvasY = Math.Clamp(proposedCanvasY, minY, maxY);

            int baseCenterX = activeMonitor.X + (activeMonitor.Width - canvasW) / 2;
            double offsetX = (canvasX - baseCenterX) / scale;
            double offsetY = (canvasY - activeMonitor.Y) / scale;

            return new CrossMonitorDragResult(activeMonitor, canvasX, canvasY, offsetX, offsetY);
        }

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
            bool isMediaPlaying,
            bool isClipboardChipActive = false)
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
                && !isMediaPlaying
                && !isClipboardChipActive;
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
            if (badges.ShowMeetingBadge) width += MeetingBadgeWidthDip;
            if (badges.ShowKeepAwakeBadge) width += KeepAwakeBadgeWidthDip;
            if (badges.ShowMicMutedBadge) width += MicMutedBadgeWidthDip;
            if (badges.ShowMicPrivacyBadge) width += PrivacyDotBadgeWidthDip;
            if (badges.ShowCameraPrivacyBadge) width += PrivacyDotBadgeWidthDip;
            if (badges.ShowLowBatteryBadge) width += LowBatteryBadgeWidthDip;
            if (badges.ShowDownloadBadge) width += DownloadBadgeWidthDip;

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
            double canvasLogicalH = DefaultCanvasLogicalHeight,
            double topInsetDip = 0,
            bool flatTopCorners = false)
        {
            double safeTopInset = Math.Clamp(topInsetDip, 0, Math.Max(0, canvasLogicalH - MinPillHeightDip));
            double maxHeight = Math.Max(MinPillHeightDip, canvasLogicalH - safeTopInset);
            double wDip = Math.Clamp(widthDip, MinPillWidthDip, canvasLogicalW);
            double hDip = Math.Clamp(heightDip, MinPillHeightDip, maxHeight);
            double maxRadius = flatTopCorners ? Math.Min(wDip / 2.0, hDip) : Math.Min(wDip, hDip) / 2.0;
            double rDip = Math.Clamp(radiusDip, MinPillRadiusDip, Math.Max(MinPillRadiusDip, maxRadius));
            double leftDip = (canvasLogicalW - wDip) / 2.0;

            return new PillClipBounds(
                (float)leftDip,
                (float)safeTopInset,
                (float)wDip,
                (float)hDip,
                (float)rDip,
                flatTopCorners);
        }

        public static bool ShouldUpdatePillClip(
            PillClipBounds current,
            PillClipBounds previous,
            float epsilon = ClipDirtyEpsilonDip)
        {
            return current.FlatTopCorners != previous.FlatTopCorners
                || MathF.Abs(current.LeftDip - previous.LeftDip) > epsilon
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
            double canvasLogicalH = DefaultCanvasLogicalHeight,
            double topInsetDip = 0)
        {
            double scale = dpiScale > 0 ? dpiScale : 1.0;
            double safeTopInset = Math.Clamp(topInsetDip, 0, Math.Max(0, canvasLogicalH - MinPillHeightDip));
            double maxHeight = Math.Max(MinPillHeightDip, canvasLogicalH - safeTopInset);
            double wDip = Math.Clamp(widthDip, MinPillWidthDip, canvasLogicalW);
            double hDip = Math.Clamp(heightDip, MinPillHeightDip, maxHeight);
            double rDip = Math.Clamp(radiusDip, MinPillRadiusDip, Math.Min(wDip, hDip) / 2.0);

            int pillW = Math.Max(80, (int)Math.Round(wDip * scale));
            int pillH = Math.Max(6, (int)Math.Round(hDip * scale));
            int rPx = Math.Max(4, (int)Math.Round(rDip * 2 * scale));

            int leftInCanvas = (canvasWidthPx - pillW) / 2;
            int topInCanvas = Math.Max(0, (int)Math.Round(safeTopInset * scale));

            return new PillRegionBounds(leftInCanvas, topInCanvas, pillW, pillH, rPx);
        }

        /// <summary>
        /// Computes non-overlapping window-relative physical pixel rectangles covering all canvas space
        /// outside the active pill rectangle for InputNonClientPointerSource NonClientRegionKind.Passthrough.
        /// Returns an empty array when passthrough is disabled (dragging or open popups) or when the active
        /// region covers the entire canvas.
        /// </summary>
        public static PassthroughRegionRect[] ComputePassthroughRects(
            int canvasWidthPx,
            int canvasHeightPx,
            int activeLeftPx,
            int activeTopPx,
            int activeWidthPx,
            int activeHeightPx,
            bool allowPassthrough = true)
        {
            if (!allowPassthrough || canvasWidthPx <= 0 || canvasHeightPx <= 0)
            {
                return Array.Empty<PassthroughRegionRect>();
            }

            if (activeWidthPx <= 0 || activeHeightPx <= 0)
            {
                return new[] { new PassthroughRegionRect(0, 0, canvasWidthPx, canvasHeightPx) };
            }

            int left = Math.Clamp(activeLeftPx, 0, canvasWidthPx);
            int right = Math.Clamp(activeLeftPx + activeWidthPx, left, canvasWidthPx);
            int top = Math.Clamp(activeTopPx, 0, canvasHeightPx);
            int bottom = Math.Clamp(activeTopPx + activeHeightPx, top, canvasHeightPx);

            if (right <= left || bottom <= top)
            {
                return new[] { new PassthroughRegionRect(0, 0, canvasWidthPx, canvasHeightPx) };
            }

            var rects = new List<PassthroughRegionRect>(4);

            // Top strip above the active pill
            if (top > 0)
            {
                rects.Add(new PassthroughRegionRect(0, 0, canvasWidthPx, top));
            }

            // Bottom strip below the active pill
            if (bottom < canvasHeightPx)
            {
                rects.Add(new PassthroughRegionRect(0, bottom, canvasWidthPx, canvasHeightPx - bottom));
            }

            // Left strip beside the active pill
            int bandHeight = bottom - top;
            if (left > 0 && bandHeight > 0)
            {
                rects.Add(new PassthroughRegionRect(0, top, left, bandHeight));
            }

            // Right strip beside the active pill
            if (right < canvasWidthPx && bandHeight > 0)
            {
                rects.Add(new PassthroughRegionRect(right, top, canvasWidthPx - right, bandHeight));
            }

            return rects.Count == 0 ? Array.Empty<PassthroughRegionRect>() : rects.ToArray();
        }

        public static bool ArePassthroughRectsEqual(PassthroughRegionRect[] a, PassthroughRegionRect[] b)
        {
            if (ReferenceEquals(a, b))
            {
                return true;
            }

            if (a == null || b == null || a.Length != b.Length)
            {
                return false;
            }

            for (int i = 0; i < a.Length; i++)
            {
                if (a[i] != b[i])
                {
                    return false;
                }
            }

            return true;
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

        public static double ResolveNonMeasuringExpandedHeight(
            double measuredActiveContentHeight,
            double cachedTabHeight,
            double currentTargetHeight,
            bool isCurrentlyExpanded)
        {
            if (measuredActiveContentHeight > 0
                && !double.IsNaN(measuredActiveContentHeight)
                && !double.IsInfinity(measuredActiveContentHeight))
            {
                return ClampExpandedHeight(Math.Ceiling(measuredActiveContentHeight));
            }

            if (cachedTabHeight > 0
                && !double.IsNaN(cachedTabHeight)
                && !double.IsInfinity(cachedTabHeight))
            {
                return Math.Clamp(Math.Ceiling(cachedTabHeight), MinExpandedHeightDip, MaxExpandedHeightDip);
            }

            if (isCurrentlyExpanded
                && currentTargetHeight >= MinExpandedHeightDip
                && !double.IsNaN(currentTargetHeight)
                && !double.IsInfinity(currentTargetHeight))
            {
                return Math.Clamp(Math.Ceiling(currentTargetHeight), MinExpandedHeightDip, MaxExpandedHeightDip);
            }

            return DefaultExpandedEstimateHeightDip;
        }

        public static double ComputeNotificationBannerHeight(double actualBannerHeight)
        {
            if (actualBannerHeight > 0
                && !double.IsNaN(actualBannerHeight)
                && !double.IsInfinity(actualBannerHeight))
            {
                return Math.Clamp(
                    Math.Ceiling(actualBannerHeight) + ExpandedHeightPaddingDip,
                    MinNotificationBannerHeightDip,
                    MaxNotificationBannerHeightDip);
            }

            return DefaultNotificationBannerHeightDip;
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
