using System;
using System.IO;
using IslandOS.UI;
using Xunit;

namespace IslandOS.Tests
{
    public sealed class BatteryAndRamHysteresisTests
    {
        // ====================================================================
        // 1. Battery Visual States & Desktop (No-Battery) Edge Cases
        // ====================================================================

        [Fact]
        public void ResolveVisualState_PluggedInAt100Percent_ReturnsFull()
        {
            var state = BatteryCuePolicy.ResolveVisualState(
                rawChargePercent: 100,
                batteryStatus: BatteryPowerStatus.Idle,
                powerSupplyStatus: ExternalPowerSupplyStatus.Adequate,
                energySaverStatus: BatteryEnergySaverStatus.Off);

            Assert.Equal("Full", state.Label);
            Assert.Equal(100, state.ChargePercent);
            Assert.Equal(BatteryVisualTone.Charging, state.Tone);
            Assert.True(state.IsBatteryPresent);
            Assert.False(state.ShowLowBatteryBadge);
        }

        [Fact]
        public void ResolveVisualState_PluggedInNotChargingBelow100_ReturnsPluggedIn()
        {
            var state = BatteryCuePolicy.ResolveVisualState(
                rawChargePercent: 80,
                batteryStatus: BatteryPowerStatus.Idle,
                powerSupplyStatus: ExternalPowerSupplyStatus.Adequate,
                energySaverStatus: BatteryEnergySaverStatus.Off);

            Assert.Equal("Plugged In", state.Label);
            Assert.Equal(80, state.ChargePercent);
            Assert.True(state.IsBatteryPresent);
            Assert.False(state.ShowLowBatteryBadge);
        }

        [Fact]
        public void ResolveVisualState_Charging_ReturnsChargingAndHidesLowBatteryBadge()
        {
            var state = BatteryCuePolicy.ResolveVisualState(
                rawChargePercent: 15,
                batteryStatus: BatteryPowerStatus.Charging,
                powerSupplyStatus: ExternalPowerSupplyStatus.Adequate,
                energySaverStatus: BatteryEnergySaverStatus.Off);

            Assert.Equal("Charging", state.Label);
            Assert.Equal(15, state.ChargePercent);
            Assert.Equal(BatteryVisualTone.Charging, state.Tone);
            Assert.True(state.IsBatteryPresent);
            Assert.False(state.ShowLowBatteryBadge);
        }

        [Fact]
        public void ResolveVisualState_EnergySaverActiveAbove20_ReturnsEnergySaver()
        {
            var state = BatteryCuePolicy.ResolveVisualState(
                rawChargePercent: 45,
                batteryStatus: BatteryPowerStatus.Discharging,
                powerSupplyStatus: ExternalPowerSupplyStatus.NotPresent,
                energySaverStatus: BatteryEnergySaverStatus.On);

            Assert.Equal("Energy Saver", state.Label);
            Assert.Equal(BatteryVisualTone.EnergySaver, state.Tone);
            Assert.False(state.ShowLowBatteryBadge);
        }

        [Fact]
        public void ResolveVisualState_DischargingAtOrBelow20_ReturnsLowBatteryAndShowsBadge()
        {
            var low20 = BatteryCuePolicy.ResolveVisualState(
                rawChargePercent: 20,
                batteryStatus: BatteryPowerStatus.Discharging,
                powerSupplyStatus: ExternalPowerSupplyStatus.NotPresent,
                energySaverStatus: BatteryEnergySaverStatus.On);

            Assert.Equal("Low Battery", low20.Label);
            Assert.Equal(BatteryVisualTone.Low, low20.Tone);
            Assert.True(low20.ShowLowBatteryBadge);

            var critical10 = BatteryCuePolicy.ResolveVisualState(
                rawChargePercent: 10,
                batteryStatus: BatteryPowerStatus.Discharging,
                powerSupplyStatus: ExternalPowerSupplyStatus.NotPresent,
                energySaverStatus: BatteryEnergySaverStatus.On);

            Assert.Equal("Low Battery", critical10.Label);
            Assert.Equal(BatteryVisualTone.Critical, critical10.Tone);
            Assert.True(critical10.ShowLowBatteryBadge);
        }

        [Fact]
        public void ResolveVisualState_DischargingAbove20WithoutEnergySaver_ReturnsBattery()
        {
            var state = BatteryCuePolicy.ResolveVisualState(
                rawChargePercent: 64,
                batteryStatus: BatteryPowerStatus.Discharging,
                powerSupplyStatus: ExternalPowerSupplyStatus.NotPresent,
                energySaverStatus: BatteryEnergySaverStatus.Off);

            Assert.Equal("Battery", state.Label);
            Assert.Equal(BatteryVisualTone.Normal, state.Tone);
            Assert.False(state.ShowLowBatteryBadge);
        }

        [Theory]
        [InlineData(BatteryPowerStatus.NotPresent, 100)]
        [InlineData(BatteryPowerStatus.NotPresent, 12)]
        [InlineData(BatteryPowerStatus.Discharging, -1)]
        [InlineData(BatteryPowerStatus.Discharging, 255)]
        public void DesktopWithoutBattery_HidesLowBatteryBadgeAndSkipsAlerts(
            BatteryPowerStatus status,
            int rawCharge)
        {
            var policy = new BatteryCuePolicy();
            var initial = policy.Initialize(
                rawCharge,
                status,
                ExternalPowerSupplyStatus.Adequate,
                BatteryEnergySaverStatus.Disabled);

            Assert.False(initial.IsBatteryPresent);
            Assert.False(initial.ShowLowBatteryBadge);

            var eval = policy.EvaluateChange(
                rawCharge,
                status,
                ExternalPowerSupplyStatus.NotPresent,
                BatteryEnergySaverStatus.Off);

            Assert.False(eval.ShouldAlert);
            Assert.Null(eval.CrossedLowThreshold);
            Assert.False(eval.VisualState.ShowLowBatteryBadge);
        }

        // ====================================================================
        // 2. Stepped Low-Battery Escalation (20% / 10% / 5%) & AC Reset
        // ====================================================================

        [Fact]
        public void EvaluateChange_EscalatesOnDownwardCrossingsAt20_10_And_5Percent()
        {
            var policy = new BatteryCuePolicy();
            policy.Initialize(
                50,
                BatteryPowerStatus.Discharging,
                ExternalPowerSupplyStatus.NotPresent,
                BatteryEnergySaverStatus.Off);

            // Drop to 25%: no alert
            var at25 = policy.EvaluateChange(25, BatteryPowerStatus.Discharging, ExternalPowerSupplyStatus.NotPresent, BatteryEnergySaverStatus.Off);
            Assert.False(at25.ShouldAlert);
            Assert.Null(at25.CrossedLowThreshold);

            // Cross 20%: first low-battery alert
            var at20 = policy.EvaluateChange(20, BatteryPowerStatus.Discharging, ExternalPowerSupplyStatus.NotPresent, BatteryEnergySaverStatus.Off);
            Assert.True(at20.ShouldAlert);
            Assert.Equal(20, at20.CrossedLowThreshold);
            Assert.True(at20.VisualState.ShowLowBatteryBadge);

            // Stay in 11-20% band: no duplicate alert
            var at15 = policy.EvaluateChange(15, BatteryPowerStatus.Discharging, ExternalPowerSupplyStatus.NotPresent, BatteryEnergySaverStatus.Off);
            Assert.False(at15.ShouldAlert);
            Assert.Null(at15.CrossedLowThreshold);

            // Cross 10%: second escalated alert
            var at10 = policy.EvaluateChange(10, BatteryPowerStatus.Discharging, ExternalPowerSupplyStatus.NotPresent, BatteryEnergySaverStatus.Off);
            Assert.True(at10.ShouldAlert);
            Assert.Equal(10, at10.CrossedLowThreshold);

            // Stay in 6-10% band: no duplicate alert
            var at7 = policy.EvaluateChange(7, BatteryPowerStatus.Discharging, ExternalPowerSupplyStatus.NotPresent, BatteryEnergySaverStatus.Off);
            Assert.False(at7.ShouldAlert);

            // Cross 5%: third escalated alert
            var at5 = policy.EvaluateChange(5, BatteryPowerStatus.Discharging, ExternalPowerSupplyStatus.NotPresent, BatteryEnergySaverStatus.Off);
            Assert.True(at5.ShouldAlert);
            Assert.Equal(5, at5.CrossedLowThreshold);

            // Drop further to 3%: no repeat alert
            var at3 = policy.EvaluateChange(3, BatteryPowerStatus.Discharging, ExternalPowerSupplyStatus.NotPresent, BatteryEnergySaverStatus.Off);
            Assert.False(at3.ShouldAlert);
        }

        [Fact]
        public void EvaluateChange_ResetsLowBatteryThresholdsWhenAcPowerConnects()
        {
            var policy = new BatteryCuePolicy();
            policy.Initialize(
                30,
                BatteryPowerStatus.Discharging,
                ExternalPowerSupplyStatus.NotPresent,
                BatteryEnergySaverStatus.Off);

            // Drop to 10%
            var at10 = policy.EvaluateChange(10, BatteryPowerStatus.Discharging, ExternalPowerSupplyStatus.NotPresent, BatteryEnergySaverStatus.Off);
            Assert.True(at10.ShouldAlert);
            Assert.Equal(10, at10.CrossedLowThreshold);

            // Connect AC power -> alerts for power transition and resets thresholds
            var pluggedIn = policy.EvaluateChange(10, BatteryPowerStatus.Charging, ExternalPowerSupplyStatus.Adequate, BatteryEnergySaverStatus.Off);
            Assert.True(pluggedIn.ShouldAlert);
            Assert.Equal("Charging", pluggedIn.VisualState.Label);
            Assert.False(pluggedIn.VisualState.ShowLowBatteryBadge);
            Assert.Equal(100, policy.LowestAlertedThreshold);

            // Charge up to 25% and unplug -> later crossing 20% alerts again
            policy.EvaluateChange(25, BatteryPowerStatus.Charging, ExternalPowerSupplyStatus.Adequate, BatteryEnergySaverStatus.Off);
            policy.EvaluateChange(25, BatteryPowerStatus.Discharging, ExternalPowerSupplyStatus.NotPresent, BatteryEnergySaverStatus.Off);

            var second20 = policy.EvaluateChange(20, BatteryPowerStatus.Discharging, ExternalPowerSupplyStatus.NotPresent, BatteryEnergySaverStatus.Off);
            Assert.True(second20.ShouldAlert);
            Assert.Equal(20, second20.CrossedLowThreshold);
        }

        [Fact]
        public void EvaluateChange_ReArmsThresholdWhenChargeRisesAboveIt()
        {
            var policy = new BatteryCuePolicy();
            policy.Initialize(
                25,
                BatteryPowerStatus.Discharging,
                ExternalPowerSupplyStatus.NotPresent,
                BatteryEnergySaverStatus.Off);

            var crossed10 = policy.EvaluateChange(10, BatteryPowerStatus.Discharging, ExternalPowerSupplyStatus.NotPresent, BatteryEnergySaverStatus.Off);
            Assert.True(crossed10.ShouldAlert);
            Assert.Equal(10, crossed10.CrossedLowThreshold);

            // Charge rises above 10% (e.g. battery gauge recalibrates to 12%)
            var roseTo12 = policy.EvaluateChange(12, BatteryPowerStatus.Discharging, ExternalPowerSupplyStatus.NotPresent, BatteryEnergySaverStatus.Off);
            Assert.False(roseTo12.ShouldAlert);
            Assert.Equal(20, policy.LowestAlertedThreshold);

            // Drops back to 10% -> re-armed 10% threshold fires again
            var crossed10Again = policy.EvaluateChange(10, BatteryPowerStatus.Discharging, ExternalPowerSupplyStatus.NotPresent, BatteryEnergySaverStatus.Off);
            Assert.True(crossed10Again.ShouldAlert);
            Assert.Equal(10, crossed10Again.CrossedLowThreshold);
        }

        // ====================================================================
        // 3. RAM Alert Hysteresis, Critical Escalation & Session Snooze
        // ====================================================================

        [Fact]
        public void RamAlertHysteresis_ArmsAtThreshold_DoesNotRepeatUntil5PercentDrop()
        {
            var policy = new RamAlertHysteresisPolicy();

            // Below threshold -> no alert
            Assert.Equal(RamAlertDecision.None, policy.Evaluate(79, alertThreshold: 80, alertsEnabled: true, allowAlerts: true));

            // Cross 80% -> warning alert fires once
            Assert.Equal(RamAlertDecision.Warning, policy.Evaluate(80, alertThreshold: 80, alertsEnabled: true, allowAlerts: true));
            Assert.False(policy.IsWarningArmed);

            // Stays at or above 80% -> no repeated alerts
            Assert.Equal(RamAlertDecision.None, policy.Evaluate(82, alertThreshold: 80, alertsEnabled: true, allowAlerts: true));
            Assert.Equal(RamAlertDecision.None, policy.Evaluate(85, alertThreshold: 80, alertsEnabled: true, allowAlerts: true));

            // Dips to 76% (less than 5% below 80%) -> still disarmed
            Assert.Equal(RamAlertDecision.None, policy.Evaluate(76, alertThreshold: 80, alertsEnabled: true, allowAlerts: true));
            Assert.False(policy.IsWarningArmed);
            Assert.Equal(RamAlertDecision.None, policy.Evaluate(81, alertThreshold: 80, alertsEnabled: true, allowAlerts: true));

            // Drops to 75% (5% below 80%) -> re-arms!
            Assert.Equal(RamAlertDecision.None, policy.Evaluate(75, alertThreshold: 80, alertsEnabled: true, allowAlerts: true));
            Assert.True(policy.IsWarningArmed);

            // Crosses 80% again -> fires warning again
            Assert.Equal(RamAlertDecision.Warning, policy.Evaluate(80, alertThreshold: 80, alertsEnabled: true, allowAlerts: true));
        }

        [Fact]
        public void RamAlertHysteresis_AllowsOneCriticalEscalationAt90Percent()
        {
            var policy = new RamAlertHysteresisPolicy();

            // Initial warning at 82%
            Assert.Equal(RamAlertDecision.Warning, policy.Evaluate(82, alertThreshold: 80, alertsEnabled: true, allowAlerts: true));

            // Escalates to 90% -> critical fires once
            Assert.Equal(RamAlertDecision.Critical, policy.Evaluate(90, alertThreshold: 80, alertsEnabled: true, allowAlerts: true));
            Assert.False(policy.IsCriticalArmed);

            // Stays at 92% or dips to 86% -> no repeat critical alert
            Assert.Equal(RamAlertDecision.None, policy.Evaluate(92, alertThreshold: 80, alertsEnabled: true, allowAlerts: true));
            Assert.Equal(RamAlertDecision.None, policy.Evaluate(86, alertThreshold: 80, alertsEnabled: true, allowAlerts: true));
            Assert.Equal(RamAlertDecision.None, policy.Evaluate(91, alertThreshold: 80, alertsEnabled: true, allowAlerts: true));

            // Drops to 85% (5% below 90%) -> re-arms critical
            Assert.Equal(RamAlertDecision.None, policy.Evaluate(85, alertThreshold: 80, alertsEnabled: true, allowAlerts: true));
            Assert.True(policy.IsCriticalArmed);

            // Crosses 90% again -> critical fires again
            Assert.Equal(RamAlertDecision.Critical, policy.Evaluate(90, alertThreshold: 80, alertsEnabled: true, allowAlerts: true));
        }

        [Fact]
        public void RamAlertHysteresis_SessionSnoozeSuppressesPopupsUntilReset()
        {
            var policy = new RamAlertHysteresisPolicy();
            policy.SnoozeForSession();
            Assert.True(policy.IsSnoozedForSession);

            // Both warning and critical popups are suppressed while snoozed
            Assert.Equal(RamAlertDecision.None, policy.Evaluate(82, alertThreshold: 80, alertsEnabled: true, allowAlerts: true));
            Assert.Equal(RamAlertDecision.None, policy.Evaluate(95, alertThreshold: 80, alertsEnabled: true, allowAlerts: true));

            // After resetting snooze, alerts can fire again
            policy.ResetSnooze();
            Assert.False(policy.IsSnoozedForSession);
            Assert.Equal(RamAlertDecision.Critical, policy.Evaluate(95, alertThreshold: 80, alertsEnabled: true, allowAlerts: true));
        }

        [Fact]
        public void RamAlertHysteresis_ClampsRearmThresholdToZeroForLowThresholds()
        {
            Assert.Equal(0, RamAlertHysteresisPolicy.ComputeRearmThreshold(3));
            Assert.Equal(0, RamAlertHysteresisPolicy.ComputeRearmThreshold(5));
            Assert.Equal(75, RamAlertHysteresisPolicy.ComputeRearmThreshold(80));

            var policy = new RamAlertHysteresisPolicy();
            Assert.Equal(RamAlertDecision.Warning, policy.Evaluate(4, alertThreshold: 3, alertsEnabled: true, allowAlerts: true));
            Assert.Equal(RamAlertDecision.None, policy.Evaluate(1, alertThreshold: 3, alertsEnabled: true, allowAlerts: true));
            Assert.False(policy.IsWarningArmed);
            Assert.Equal(RamAlertDecision.None, policy.Evaluate(0, alertThreshold: 3, alertsEnabled: true, allowAlerts: true));
            Assert.True(policy.IsWarningArmed);
        }

        // ====================================================================
        // 4. CollapsedStatusBadgesState & ComputeBadgeRailWidth
        // ====================================================================

        [Fact]
        public void ComputeBadgeRailWidth_IncludesLowBatteryBadgeWidthAndSpacing()
        {
            var lowBatteryOnly = CollapsedStatusBadgesState.None with { ShowLowBatteryBadge = true };
            Assert.Equal(1, lowBatteryOnly.VisibleCount);
            Assert.True(lowBatteryOnly.HasAnyVisible);
            Assert.Equal(
                IslandLayoutMath.LowBatteryBadgeWidthDip,
                IslandLayoutMath.ComputeBadgeRailWidth(lowBatteryOnly));

            var ramAndLowBattery = CollapsedStatusBadgesState.None with
            {
                ShowRamBadge = true,
                ShowLowBatteryBadge = true
            };
            Assert.Equal(2, ramAndLowBattery.VisibleCount);
            Assert.Equal(
                IslandLayoutMath.RamBadgeWidthDip
                + IslandLayoutMath.LowBatteryBadgeWidthDip
                + IslandLayoutMath.BadgeRailItemSpacingDip,
                IslandLayoutMath.ComputeBadgeRailWidth(ramAndLowBattery));
        }

        // ====================================================================
        // 5. Source Regression Guards
        // ====================================================================

        [Fact]
        public void MainWindowSource_GuardsBatteryAlertsSubscribesPowerEventsAndRemoves45sRamLoop()
        {
            string repoRoot = RepoTestHelper.GetRepoRoot();
            string mainWindowCs = File.ReadAllText(Path.Combine(repoRoot, "IslandOS.UI", "MainWindow.xaml.cs"));
            string mainWindowXaml = File.ReadAllText(Path.Combine(repoRoot, "IslandOS.UI", "MainWindow.xaml"));

            Assert.Contains("if (_hardwareMonitorsDisposed || !_showSystemHuds || _isExpanded || _isHidden)", mainWindowCs);
            Assert.Contains("PowerManager.PowerSupplyStatusChanged += _powerSupplyStatusChangedHandler;", mainWindowCs);
            Assert.Contains("PowerManager.EnergySaverStatusChanged += _energySaverStatusChangedHandler;", mainWindowCs);
            Assert.Contains("PowerManager.PowerSupplyStatusChanged -= _powerSupplyStatusChangedHandler;", mainWindowCs);
            Assert.Contains("PowerManager.EnergySaverStatusChanged -= _energySaverStatusChangedHandler;", mainWindowCs);
            Assert.DoesNotContain("_lastHighRamAlertTick", mainWindowCs);
            Assert.Contains("_ramAlertHysteresisPolicy.Evaluate(", mainWindowCs);
            Assert.Contains("x:Name=\"CollapsedLowBatteryIndicator\"", mainWindowXaml);
            Assert.Contains("Click=\"CollapsedLowBatteryIndicator_Click\"", mainWindowXaml);
        }
    }
}
