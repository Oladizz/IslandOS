using System;
using System.Collections.Generic;

namespace IslandOS.UI
{
    public readonly struct OverflowModuleMetadata
    {
        public string Tag { get; }
        public string ShortLabel { get; }
        public string AccessibleLabel { get; }
        public string Glyph { get; }

        public OverflowModuleMetadata(string tag, string shortLabel, string accessibleLabel, string glyph)
        {
            Tag = tag;
            ShortLabel = shortLabel;
            AccessibleLabel = accessibleLabel;
            Glyph = glyph;
        }
    }

    public readonly struct ScreenRect
    {
        public int Left { get; }
        public int Top { get; }
        public int Right { get; }
        public int Bottom { get; }

        public ScreenRect(int left, int top, int right, int bottom)
        {
            Left = left;
            Top = top;
            Right = right;
            Bottom = bottom;
        }

        public bool Contains(int x, int y)
        {
            return x >= Left && x <= Right && y >= Top && y <= Bottom;
        }

        public ScreenRect Inflate(int padding)
        {
            return new ScreenRect(Left - padding, Top - padding, Right + padding, Bottom + padding);
        }
    }

    /// <summary>
    /// Pure helper for Focus UI overflow tab metadata, background-activity indicator state,
    /// accessible labeling, and flyout/bridge hit-testing for MoreTabsButton.
    /// </summary>
    public static class MoreTabsStateHelper
    {
        public const string DefaultMoreGlyph = "\uE712";
        public const string ActiveOverflowChevronGlyph = "\uE70D";

        public static bool IsOverflowTabTag(string tag)
        {
            return TryGetOverflowModuleMetadata(tag, out _);
        }

        public static bool TryGetOverflowModuleMetadata(string tag, out OverflowModuleMetadata metadata)
        {
            switch (tag)
            {
                case "Calendar":
                    metadata = new OverflowModuleMetadata("Calendar", "Calendar", "Calendar", "\uE787");
                    return true;
                case "Tasks":
                    metadata = new OverflowModuleMetadata("Tasks", "Tasks", "Tasks", "\uE73A");
                    return true;
                case "Clipboard":
                    metadata = new OverflowModuleMetadata("Clipboard", "Clipboard", "Clipboard", "\uE8C8");
                    return true;
                case "Shelf":
                    metadata = new OverflowModuleMetadata("Shelf", "Shelf", "Shelf", "\uE8F1");
                    return true;
                case "Pomodoro":
                    metadata = new OverflowModuleMetadata("Pomodoro", "Focus", "Focus Timer", "\uE916");
                    return true;
                default:
                    metadata = default;
                    return false;
            }
        }

        public static bool ShouldShowBackgroundActivityDot(bool focusUiMode, bool isTimerRunning, string activeTab)
        {
            return focusUiMode &&
                   isTimerRunning &&
                   !string.Equals(activeTab, "Pomodoro", StringComparison.Ordinal);
        }

        public static string GetAccessibleName(bool isOverflowActive, string activeModuleAccessibleLabel, bool showActivityDot)
        {
            if (isOverflowActive && !string.IsNullOrWhiteSpace(activeModuleAccessibleLabel))
            {
                return showActivityDot
                    ? $"{activeModuleAccessibleLabel} (More modules, Focus Timer running)"
                    : $"{activeModuleAccessibleLabel} (More modules)";
            }

            return showActivityDot
                ? "More modules (Focus Timer running)"
                : "More modules";
        }

        public static string GetToolTip(bool isOverflowActive, string activeModuleAccessibleLabel, bool showActivityDot)
        {
            if (isOverflowActive && !string.IsNullOrWhiteSpace(activeModuleAccessibleLabel))
            {
                return showActivityDot
                    ? $"{activeModuleAccessibleLabel} — More modules (Focus Timer running)"
                    : $"{activeModuleAccessibleLabel} — More modules";
            }

            return showActivityDot
                ? "More modules — Focus Timer running"
                : "More modules";
        }

        /// <summary>
        /// Checks whether a screen-space cursor point is inside MoreTabsButton, inside any open
        /// popup, or inside the narrow vertical bridge directly between MoreTabsButton and an open popup.
        /// </summary>
        public static bool IsPointOverMoreTabsOrFlyout(
            int ptX,
            int ptY,
            ScreenRect buttonRect,
            IReadOnlyList<ScreenRect> popupRects,
            double dpiScale)
        {
            double scale = dpiScale > 0 ? dpiScale : 1.0;
            int buttonPad = (int)Math.Round(2 * scale);
            ScreenRect paddedButton = buttonRect.Inflate(buttonPad);
            if (paddedButton.Contains(ptX, ptY))
            {
                return true;
            }

            if (popupRects == null || popupRects.Count == 0)
            {
                return false;
            }

            int popupPad = (int)Math.Round(6 * scale);
            for (int i = 0; i < popupRects.Count; i++)
            {
                ScreenRect popup = popupRects[i];
                ScreenRect paddedPopup = popup.Inflate(popupPad);
                if (paddedPopup.Contains(ptX, ptY))
                {
                    return true;
                }

                // Narrow vertical bridge between the button bottom edge and the popup top edge
                if (popup.Top >= buttonRect.Bottom)
                {
                    int bridgeLeft = Math.Max(paddedButton.Left, paddedPopup.Left);
                    int bridgeRight = Math.Min(paddedButton.Right, paddedPopup.Right);
                    if (bridgeLeft > bridgeRight)
                    {
                        bridgeLeft = paddedButton.Left;
                        bridgeRight = paddedButton.Right;
                    }

                    var bridge = new ScreenRect(bridgeLeft, buttonRect.Bottom, bridgeRight, popup.Top);
                    if (bridge.Contains(ptX, ptY))
                    {
                        return true;
                    }
                }
            }

            return false;
        }
    }
}
