using System;
using System.Collections.Generic;

namespace IslandOS.UI
{
    /// <summary>
    /// Tracks one-time TopNav styling and on-demand per-panel realization, styling,
    /// and first-visit hydration for x:Load="False" dashboard tab panels.
    /// </summary>
    internal sealed class DeferredTabPanelCoordinator
    {
        private static readonly IReadOnlyDictionary<string, string> TabTagToPanelName =
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Media"] = "MediaPanel",
                ["Calendar"] = "CalendarPanel",
                ["Tasks"] = "TasksPanel",
                ["Clipboard"] = "ClipboardPanel",
                ["Shelf"] = "ShelfPanel",
                ["Pomodoro"] = "PomodoroPanel",
                ["System"] = "SystemPanel",
                ["DataGuard"] = "DataGuardPanel",
                ["Record"] = "RecordPanel",
                ["Voice"] = "VoicePanel",
                ["Settings"] = "SettingsPanel"
            };

        private readonly HashSet<string> _realizedTabs = new(StringComparer.Ordinal);
        private readonly HashSet<string> _styledTabs = new(StringComparer.Ordinal);

        public static IReadOnlyDictionary<string, string> PanelMap => TabTagToPanelName;

        public bool IsTopNavStyled { get; private set; }

        public int RealizedCount => _realizedTabs.Count;

        public int StyledPanelCount => _styledTabs.Count;

        public static bool TryGetPanelName(string tag, out string panelName)
        {
            if (string.IsNullOrWhiteSpace(tag))
            {
                panelName = null;
                return false;
            }

            return TabTagToPanelName.TryGetValue(tag, out panelName);
        }

        public bool IsRealized(string tag)
        {
            return !string.IsNullOrWhiteSpace(tag) && _realizedTabs.Contains(tag);
        }

        public bool IsPanelStyled(string tag)
        {
            return !string.IsNullOrWhiteSpace(tag) && _styledTabs.Contains(tag);
        }

        public bool EnsureTopNavStyled(Action styleTopNav)
        {
            if (IsTopNavStyled)
            {
                return false;
            }

            IsTopNavStyled = true;
            styleTopNav?.Invoke();
            return true;
        }

        /// <summary>
        /// Realizes, styles, and hydrates a deferred tab panel at most once.
        /// Returns true on first realization; false if already realized or unknown.
        /// </summary>
        public bool EnsureTabRealizedAndStyled(
            string tag,
            Func<string, bool> realizePanel,
            Action<string> stylePanel,
            Action<string> hydratePanel)
        {
            if (!TryGetPanelName(tag, out string panelName))
            {
                return false;
            }

            if (_realizedTabs.Contains(tag))
            {
                return false;
            }

            if (realizePanel == null || !realizePanel(panelName))
            {
                return false;
            }

            _realizedTabs.Add(tag);

            if (_styledTabs.Add(tag))
            {
                stylePanel?.Invoke(tag);
            }

            hydratePanel?.Invoke(tag);
            return true;
        }
    }
}
