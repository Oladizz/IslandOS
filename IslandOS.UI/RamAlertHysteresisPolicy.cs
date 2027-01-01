using System;

namespace IslandOS.UI
{
    internal enum RamAlertDecision
    {
        None,
        Warning,
        Critical
    }

    /// <summary>
    /// Hysteresis-based RAM alert state machine with 5% re-arm deadband,
    /// one-shot critical (90%) escalation, and session-scoped popup snooze.
    /// </summary>
    internal sealed class RamAlertHysteresisPolicy
    {
        public const int HysteresisBandPercent = 5;
        public const int CriticalThresholdPercent = 90;

        private bool _warningArmed = true;
        private bool _criticalArmed = true;
        private bool _isSnoozedForSession;

        public bool IsWarningArmed => _warningArmed;
        public bool IsCriticalArmed => _criticalArmed;
        public bool IsSnoozedForSession => _isSnoozedForSession;

        public static int ComputeRearmThreshold(int alertThreshold)
        {
            int clamped = Math.Clamp(alertThreshold, 0, 100);
            return Math.Max(0, clamped - HysteresisBandPercent);
        }

        public static int ComputeCriticalRearmThreshold()
        {
            return Math.Max(0, CriticalThresholdPercent - HysteresisBandPercent);
        }

        public void SnoozeForSession()
        {
            _isSnoozedForSession = true;
        }

        public void ResetSnooze()
        {
            _isSnoozedForSession = false;
        }

        public void Reset()
        {
            _warningArmed = true;
            _criticalArmed = true;
            _isSnoozedForSession = false;
        }

        public RamAlertDecision Evaluate(
            int ramPercent,
            int alertThreshold,
            bool alertsEnabled,
            bool allowAlerts)
        {
            int clampedRam = Math.Clamp(ramPercent, 0, 100);
            int clampedThreshold = Math.Clamp(alertThreshold, 0, 100);
            int warningRearmThreshold = ComputeRearmThreshold(clampedThreshold);
            int criticalRearmThreshold = ComputeCriticalRearmThreshold();

            if (clampedRam <= warningRearmThreshold)
            {
                _warningArmed = true;
            }

            if (clampedRam <= criticalRearmThreshold)
            {
                _criticalArmed = true;
            }

            if (!alertsEnabled || !allowAlerts || _isSnoozedForSession)
            {
                return RamAlertDecision.None;
            }

            if (clampedRam >= CriticalThresholdPercent)
            {
                if (_criticalArmed)
                {
                    _criticalArmed = false;
                    _warningArmed = false;
                    return RamAlertDecision.Critical;
                }

                return RamAlertDecision.None;
            }

            if (clampedRam >= clampedThreshold && _warningArmed)
            {
                _warningArmed = false;
                return RamAlertDecision.Warning;
            }

            return RamAlertDecision.None;
        }
    }
}
