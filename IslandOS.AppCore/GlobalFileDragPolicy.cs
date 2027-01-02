using System;

namespace IslandOS.UI
{
    public enum ExternalDragAction
    {
        None,
        ExpandToShelf,
        SwitchToShelf,
    }

    public enum ExternalDragEndAction
    {
        None,
        CollapseIsland,
        RestorePreviousTab,
    }

    /// <summary>
    /// Pure state policy for proactive system-wide file-drag detection and automatic Shelf reveal/restore.
    /// No WinUI or Win32 dependencies.
    /// </summary>
    public sealed class GlobalFileDragPolicy
    {
        public const string DragImageWindowClassName = "SysDragImage";
        public const string ShelfTabName = "Shelf";

        public bool IsDragActive { get; private set; }
        public bool DidAutoExpand { get; private set; }
        public bool DidAutoSwitchTab { get; private set; }
        public bool DroppedOnShelf { get; private set; }
        public string PreviousTab { get; private set; }

        public static bool IsDragImageClassName(string className)
        {
            return string.Equals(className, DragImageWindowClassName, StringComparison.Ordinal);
        }

        public ExternalDragAction OnExternalDragStarted(
            bool isExpanded,
            string activeTab,
            bool isHidden,
            bool isDraggingFromShelf,
            bool isDraggingWindow,
            bool isRecordingActive,
            bool isVoiceListeningActive,
            bool hasOpenPopups)
        {
            if (IsDragActive)
            {
                return ExternalDragAction.None;
            }

            if (isHidden
                || isDraggingFromShelf
                || isDraggingWindow
                || isRecordingActive
                || isVoiceListeningActive
                || hasOpenPopups)
            {
                return ExternalDragAction.None;
            }

            IsDragActive = true;
            DroppedOnShelf = false;
            DidAutoExpand = false;
            DidAutoSwitchTab = false;
            PreviousTab = activeTab;

            if (!isExpanded)
            {
                DidAutoExpand = true;
                return ExternalDragAction.ExpandToShelf;
            }

            if (!string.Equals(activeTab, ShelfTabName, StringComparison.Ordinal))
            {
                DidAutoSwitchTab = true;
                return ExternalDragAction.SwitchToShelf;
            }

            return ExternalDragAction.None;
        }

        public void NotifyDroppedOnShelf()
        {
            DroppedOnShelf = true;
        }

        public ExternalDragEndAction OnExternalDragEnded(
            bool isExpanded,
            string activeTab,
            bool isPointerInsideIsland)
        {
            if (!IsDragActive)
            {
                return ExternalDragEndAction.None;
            }

            bool didAutoExpand = DidAutoExpand;
            bool didAutoSwitchTab = DidAutoSwitchTab;
            bool droppedOnShelf = DroppedOnShelf;
            string previousTab = PreviousTab;

            Reset();

            if (droppedOnShelf || isPointerInsideIsland)
            {
                return ExternalDragEndAction.None;
            }

            if (!isExpanded || !string.Equals(activeTab, ShelfTabName, StringComparison.Ordinal))
            {
                return ExternalDragEndAction.None;
            }

            if (didAutoExpand)
            {
                return ExternalDragEndAction.CollapseIsland;
            }

            if (didAutoSwitchTab
                && !string.IsNullOrWhiteSpace(previousTab)
                && !string.Equals(previousTab, ShelfTabName, StringComparison.Ordinal))
            {
                return ExternalDragEndAction.RestorePreviousTab;
            }

            return ExternalDragEndAction.None;
        }

        public void Reset()
        {
            IsDragActive = false;
            DidAutoExpand = false;
            DidAutoSwitchTab = false;
            DroppedOnShelf = false;
            PreviousTab = null;
        }
    }
}
