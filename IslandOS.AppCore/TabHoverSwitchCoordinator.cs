using System;

namespace IslandOS.UI
{
    /// <summary>
    /// Coordinates hover-to-switch dwell timing and post-switch cooldown for expanded module tabs.
    /// Prevents accidental rapid switching when moving the cursor across tabs or when the selected
    /// tab's label/width shifts underneath a stationary pointer, while keeping explicit clicks immediate.
    /// </summary>
    public sealed class TabHoverSwitchCoordinator
    {
        public const int DefaultDwellDelayMs = 260;
        public const int MinDwellDelayMs = 150;
        public const int MaxDwellDelayMs = 1000;
        public const int DefaultPostSwitchCooldownMs = 180;

        private readonly int _dwellDelayMs;
        private readonly int _postSwitchCooldownMs;
        private string _pendingTabTag;
        private long _lastSwitchMs = long.MinValue;

        public TabHoverSwitchCoordinator(
            int dwellDelayMs = DefaultDwellDelayMs,
            int postSwitchCooldownMs = DefaultPostSwitchCooldownMs)
        {
            _dwellDelayMs = Math.Clamp(dwellDelayMs, MinDwellDelayMs, MaxDwellDelayMs);
            _postSwitchCooldownMs = Math.Max(0, postSwitchCooldownMs);
        }

        public int DwellDelayMs => _dwellDelayMs;

        public int PostSwitchCooldownMs => _postSwitchCooldownMs;

        public string PendingTabTag => _pendingTabTag;

        public bool HasPendingSwitch => !string.IsNullOrEmpty(_pendingTabTag);

        /// <summary>
        /// Schedules a delayed hover tab switch when the pointer enters a tab.
        /// Returns true when the caller should (re)start its dwell timer with <paramref name="effectiveDelayMs"/>.
        /// </summary>
        public bool TryScheduleHoverSwitch(
            string tabTag,
            string activeTab,
            bool switchTabsOnHover,
            bool isExpanded,
            bool isKeyboardNavigatingTopNav,
            long nowMs,
            out int effectiveDelayMs)
        {
            effectiveDelayMs = 0;

            if (!switchTabsOnHover || !isExpanded || isKeyboardNavigatingTopNav)
            {
                Cancel();
                return false;
            }

            if (string.IsNullOrWhiteSpace(tabTag) || string.Equals(activeTab, tabTag, StringComparison.Ordinal))
            {
                Cancel();
                return false;
            }

            _pendingTabTag = tabTag;
            effectiveDelayMs = ComputeEffectiveDelayMs(nowMs);
            return true;
        }

        /// <summary>
        /// Cancels any pending hover switch matching <paramref name="tagFilter"/>, or any pending switch when null.
        /// Returns true if a pending switch was cancelled.
        /// </summary>
        public bool Cancel(string tagFilter = null)
        {
            if (_pendingTabTag == null)
            {
                return false;
            }

            if (tagFilter == null || string.Equals(_pendingTabTag, tagFilter, StringComparison.Ordinal))
            {
                _pendingTabTag = null;
                return true;
            }

            return false;
        }

        /// <summary>
        /// Records an immediate explicit tab switch (click or keyboard) and cancels any pending hover switch.
        /// </summary>
        public void RecordExplicitSwitch(long nowMs)
        {
            _pendingTabTag = null;
            _lastSwitchMs = nowMs;
        }

        /// <summary>
        /// Evaluates a completed dwell timer tick and returns the target tab tag if the switch should proceed.
        /// </summary>
        public bool TryConsumeElapsedSwitch(
            string activeTab,
            bool switchTabsOnHover,
            bool isExpanded,
            bool isKeyboardNavigatingTopNav,
            long nowMs,
            out string targetTabTag)
        {
            targetTabTag = _pendingTabTag;
            _pendingTabTag = null;

            if (string.IsNullOrWhiteSpace(targetTabTag) || string.Equals(activeTab, targetTabTag, StringComparison.Ordinal))
            {
                targetTabTag = null;
                return false;
            }

            if (!switchTabsOnHover || !isExpanded || isKeyboardNavigatingTopNav)
            {
                targetTabTag = null;
                return false;
            }

            _lastSwitchMs = nowMs;
            return true;
        }

        private int ComputeEffectiveDelayMs(long nowMs)
        {
            if (_lastSwitchMs == long.MinValue || _postSwitchCooldownMs <= 0)
            {
                return _dwellDelayMs;
            }

            long elapsedSinceSwitch = nowMs - _lastSwitchMs;
            if (elapsedSinceSwitch < 0 || elapsedSinceSwitch >= _postSwitchCooldownMs)
            {
                return _dwellDelayMs;
            }

            long remainingCooldown = _postSwitchCooldownMs - elapsedSinceSwitch;
            return (int)Math.Min(MaxDwellDelayMs, _dwellDelayMs + remainingCooldown);
        }
    }
}
