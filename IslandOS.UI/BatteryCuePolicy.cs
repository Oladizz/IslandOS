using System;

namespace IslandOS.UI
{
    public enum BatteryPowerStatus
    {
        NotPresent,
        Discharging,
        Idle,
        Charging
    }

    public enum ExternalPowerSupplyStatus
    {
        NotPresent,
        Inadequate,
        Adequate
    }

    public enum BatteryEnergySaverStatus
    {
        Disabled,
        Off,
        On
    }

    public enum BatteryVisualTone
    {
        Charging,
        Normal,
        EnergySaver,
        Low,
        Critical
    }

    internal readonly record struct BatteryVisualState(
        string Label,
        string Glyph,
        int ChargePercent,
        BatteryVisualTone Tone,
        bool IsBatteryPresent,
        bool ShowLowBatteryBadge);

    internal readonly record struct BatteryChangeEvaluation(
        bool ShouldAlert,
        int? CrossedLowThreshold,
        BatteryVisualState VisualState);

    /// <summary>
    /// Pure power-state presentation and stepped low-battery escalation policy (20% / 10% / 5%)
    /// decoupled from WinRT PowerManager for deterministic unit testing.
    /// </summary>
    internal sealed class BatteryCuePolicy
    {
        public const int LowBatteryBadgeThresholdPercent = 20;
        public const int CriticalLowBatteryThresholdPercent = 10;
        public const int EmergencyLowBatteryThresholdPercent = 5;

        private bool _initialized;
        private BatteryPowerStatus _lastBatteryStatus;
        private ExternalPowerSupplyStatus _lastPowerSupplyStatus;
        private BatteryEnergySaverStatus _lastEnergySaverStatus;
        private int _lowestAlertedThreshold = 100;

        public int LowestAlertedThreshold => _lowestAlertedThreshold;

        public static bool IsBatteryPresent(int rawChargePercent, BatteryPowerStatus batteryStatus)
        {
            return batteryStatus != BatteryPowerStatus.NotPresent
                && rawChargePercent >= 0
                && rawChargePercent <= 100;
        }

        public static bool IsOnExternalPower(
            BatteryPowerStatus batteryStatus,
            ExternalPowerSupplyStatus powerSupplyStatus)
        {
            return batteryStatus == BatteryPowerStatus.Charging
                || powerSupplyStatus == ExternalPowerSupplyStatus.Adequate
                || powerSupplyStatus == ExternalPowerSupplyStatus.Inadequate;
        }

        public static BatteryVisualState ResolveVisualState(
            int rawChargePercent,
            BatteryPowerStatus batteryStatus,
            ExternalPowerSupplyStatus powerSupplyStatus,
            BatteryEnergySaverStatus energySaverStatus)
        {
            bool hasBattery = IsBatteryPresent(rawChargePercent, batteryStatus);
            int charge = (rawChargePercent < 0 || rawChargePercent > 100) ? 100 : rawChargePercent;

            if (!hasBattery)
            {
                bool pluggedIn = powerSupplyStatus == ExternalPowerSupplyStatus.Adequate
                    || powerSupplyStatus == ExternalPowerSupplyStatus.Inadequate;
                return new BatteryVisualState(
                    Label: pluggedIn ? "Plugged In" : "Battery",
                    Glyph: "\uE83F",
                    ChargePercent: charge,
                    Tone: BatteryVisualTone.Normal,
                    IsBatteryPresent: false,
                    ShowLowBatteryBadge: false);
            }

            if (batteryStatus == BatteryPowerStatus.Charging)
            {
                return new BatteryVisualState(
                    Label: "Charging",
                    Glyph: "\uE83E",
                    ChargePercent: charge,
                    Tone: BatteryVisualTone.Charging,
                    IsBatteryPresent: true,
                    ShowLowBatteryBadge: false);
            }

            bool onAcPower = powerSupplyStatus == ExternalPowerSupplyStatus.Adequate
                || powerSupplyStatus == ExternalPowerSupplyStatus.Inadequate;

            if (onAcPower && batteryStatus != BatteryPowerStatus.Discharging)
            {
                if (charge >= 100)
                {
                    return new BatteryVisualState(
                        Label: "Full",
                        Glyph: "\uE83F",
                        ChargePercent: charge,
                        Tone: BatteryVisualTone.Charging,
                        IsBatteryPresent: true,
                        ShowLowBatteryBadge: false);
                }

                return new BatteryVisualState(
                    Label: "Plugged In",
                    Glyph: "\uE83E",
                    ChargePercent: charge,
                    Tone: BatteryVisualTone.Normal,
                    IsBatteryPresent: true,
                    ShowLowBatteryBadge: false);
            }

            bool isDischarging = batteryStatus == BatteryPowerStatus.Discharging || !onAcPower;

            if (isDischarging && charge <= LowBatteryBadgeThresholdPercent)
            {
                var tone = charge <= CriticalLowBatteryThresholdPercent
                    ? BatteryVisualTone.Critical
                    : BatteryVisualTone.Low;
                return new BatteryVisualState(
                    Label: "Low Battery",
                    Glyph: "\uE850",
                    ChargePercent: charge,
                    Tone: tone,
                    IsBatteryPresent: true,
                    ShowLowBatteryBadge: true);
            }

            if (energySaverStatus == BatteryEnergySaverStatus.On)
            {
                return new BatteryVisualState(
                    Label: "Energy Saver",
                    Glyph: "\uEBA0",
                    ChargePercent: charge,
                    Tone: BatteryVisualTone.EnergySaver,
                    IsBatteryPresent: true,
                    ShowLowBatteryBadge: false);
            }

            return new BatteryVisualState(
                Label: "Battery",
                Glyph: "\uE83F",
                ChargePercent: charge,
                Tone: BatteryVisualTone.Normal,
                IsBatteryPresent: true,
                ShowLowBatteryBadge: false);
        }

        public BatteryVisualState Initialize(
            int rawChargePercent,
            BatteryPowerStatus batteryStatus,
            ExternalPowerSupplyStatus powerSupplyStatus,
            BatteryEnergySaverStatus energySaverStatus)
        {
            var visual = ResolveVisualState(rawChargePercent, batteryStatus, powerSupplyStatus, energySaverStatus);
            _initialized = true;
            _lastBatteryStatus = batteryStatus;
            _lastPowerSupplyStatus = powerSupplyStatus;
            _lastEnergySaverStatus = energySaverStatus;

            if (!visual.IsBatteryPresent || IsOnExternalPower(batteryStatus, powerSupplyStatus))
            {
                _lowestAlertedThreshold = 100;
            }
            else if (visual.ChargePercent <= EmergencyLowBatteryThresholdPercent)
            {
                _lowestAlertedThreshold = EmergencyLowBatteryThresholdPercent;
            }
            else if (visual.ChargePercent <= CriticalLowBatteryThresholdPercent)
            {
                _lowestAlertedThreshold = CriticalLowBatteryThresholdPercent;
            }
            else if (visual.ChargePercent <= LowBatteryBadgeThresholdPercent)
            {
                _lowestAlertedThreshold = LowBatteryBadgeThresholdPercent;
            }
            else
            {
                _lowestAlertedThreshold = 100;
            }

            return visual;
        }

        public BatteryChangeEvaluation EvaluateChange(
            int rawChargePercent,
            BatteryPowerStatus batteryStatus,
            ExternalPowerSupplyStatus powerSupplyStatus,
            BatteryEnergySaverStatus energySaverStatus)
        {
            var visual = ResolveVisualState(rawChargePercent, batteryStatus, powerSupplyStatus, energySaverStatus);

            if (!_initialized)
            {
                Initialize(rawChargePercent, batteryStatus, powerSupplyStatus, energySaverStatus);
                return new BatteryChangeEvaluation(false, null, visual);
            }

            bool statusChanged = batteryStatus != _lastBatteryStatus;
            bool powerSupplyChanged = powerSupplyStatus != _lastPowerSupplyStatus;
            bool energySaverChanged = energySaverStatus != _lastEnergySaverStatus;

            _lastBatteryStatus = batteryStatus;
            _lastPowerSupplyStatus = powerSupplyStatus;
            _lastEnergySaverStatus = energySaverStatus;

            if (!visual.IsBatteryPresent)
            {
                _lowestAlertedThreshold = 100;
                return new BatteryChangeEvaluation(false, null, visual);
            }

            if (IsOnExternalPower(batteryStatus, powerSupplyStatus))
            {
                _lowestAlertedThreshold = 100;
                bool shouldAlertOnAc = statusChanged || powerSupplyChanged || energySaverChanged;
                return new BatteryChangeEvaluation(shouldAlertOnAc, null, visual);
            }

            // Re-arm crossed thresholds as charge rises while discharging (or after brief bounce)
            int charge = visual.ChargePercent;
            if (charge > LowBatteryBadgeThresholdPercent)
            {
                _lowestAlertedThreshold = 100;
            }
            else if (charge > CriticalLowBatteryThresholdPercent && _lowestAlertedThreshold <= CriticalLowBatteryThresholdPercent)
            {
                _lowestAlertedThreshold = LowBatteryBadgeThresholdPercent;
            }
            else if (charge > EmergencyLowBatteryThresholdPercent && _lowestAlertedThreshold <= EmergencyLowBatteryThresholdPercent)
            {
                _lowestAlertedThreshold = CriticalLowBatteryThresholdPercent;
            }

            int? crossedThreshold = null;
            if (charge <= EmergencyLowBatteryThresholdPercent && _lowestAlertedThreshold > EmergencyLowBatteryThresholdPercent)
            {
                _lowestAlertedThreshold = EmergencyLowBatteryThresholdPercent;
                crossedThreshold = EmergencyLowBatteryThresholdPercent;
            }
            else if (charge <= CriticalLowBatteryThresholdPercent && _lowestAlertedThreshold > CriticalLowBatteryThresholdPercent)
            {
                _lowestAlertedThreshold = CriticalLowBatteryThresholdPercent;
                crossedThreshold = CriticalLowBatteryThresholdPercent;
            }
            else if (charge <= LowBatteryBadgeThresholdPercent && _lowestAlertedThreshold > LowBatteryBadgeThresholdPercent)
            {
                _lowestAlertedThreshold = LowBatteryBadgeThresholdPercent;
                crossedThreshold = LowBatteryBadgeThresholdPercent;
            }

            bool shouldAlert = statusChanged || powerSupplyChanged || energySaverChanged || crossedThreshold.HasValue;
            return new BatteryChangeEvaluation(shouldAlert, crossedThreshold, visual);
        }
    }
}
