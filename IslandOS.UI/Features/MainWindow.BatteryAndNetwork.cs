using System;
using System.IO;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using IslandOS.UI.Accessibility;
using IslandOS.UI.Controls;
using WinRT.Interop;
using Windows.ApplicationModel.DataTransfer;
using Windows.Media.Control;
using Windows.Storage;
using Windows.Storage.FileProperties;
using Windows.Storage.Pickers;
using Windows.System;

namespace IslandOS.UI
{
    public sealed partial class MainWindow
    {
        // ====================================================================
        // 7. BATTERY & NETWORK MONITORS (EVENT-DRIVEN WINRT PUSH SUBSCRIPTIONS)
        // ====================================================================
        private static BatteryPowerStatus MapBatteryStatus(Windows.System.Power.BatteryStatus status) => status switch
        {
            Windows.System.Power.BatteryStatus.NotPresent => BatteryPowerStatus.NotPresent,
            Windows.System.Power.BatteryStatus.Discharging => BatteryPowerStatus.Discharging,
            Windows.System.Power.BatteryStatus.Idle => BatteryPowerStatus.Idle,
            Windows.System.Power.BatteryStatus.Charging => BatteryPowerStatus.Charging,
            _ => BatteryPowerStatus.Idle
        };

        private static ExternalPowerSupplyStatus MapPowerSupplyStatus(Windows.System.Power.PowerSupplyStatus status) => status switch
        {
            Windows.System.Power.PowerSupplyStatus.NotPresent => ExternalPowerSupplyStatus.NotPresent,
            Windows.System.Power.PowerSupplyStatus.Inadequate => ExternalPowerSupplyStatus.Inadequate,
            Windows.System.Power.PowerSupplyStatus.Adequate => ExternalPowerSupplyStatus.Adequate,
            _ => ExternalPowerSupplyStatus.NotPresent
        };

        private static BatteryEnergySaverStatus MapEnergySaverStatus(Windows.System.Power.EnergySaverStatus status) => status switch
        {
            Windows.System.Power.EnergySaverStatus.Disabled => BatteryEnergySaverStatus.Disabled,
            Windows.System.Power.EnergySaverStatus.Off => BatteryEnergySaverStatus.Off,
            Windows.System.Power.EnergySaverStatus.On => BatteryEnergySaverStatus.On,
            _ => BatteryEnergySaverStatus.Off
        };

        private void SetupBatteryMonitor()
        {
            try
            {
                int initialCharge = Windows.System.Power.PowerManager.RemainingChargePercent;
                var initialBatteryStatus = Windows.System.Power.PowerManager.BatteryStatus;
                var initialPowerSupply = Windows.System.Power.PowerManager.PowerSupplyStatus;
                var initialEnergySaver = Windows.System.Power.PowerManager.EnergySaverStatus;

                _batteryCuePolicy.Initialize(
                    initialCharge,
                    MapBatteryStatus(initialBatteryStatus),
                    MapPowerSupplyStatus(initialPowerSupply),
                    MapEnergySaverStatus(initialEnergySaver));

                _batteryStatusChangedHandler = (s, e) => DispatcherQueue.TryEnqueue(OnBatteryChanged);
                _batteryChargeChangedHandler = (s, e) => DispatcherQueue.TryEnqueue(OnBatteryChanged);
                _powerSupplyStatusChangedHandler = (s, e) => DispatcherQueue.TryEnqueue(OnBatteryChanged);
                _energySaverStatusChangedHandler = (s, e) => DispatcherQueue.TryEnqueue(OnBatteryChanged);

                Windows.System.Power.PowerManager.BatteryStatusChanged += _batteryStatusChangedHandler;
                Windows.System.Power.PowerManager.RemainingChargePercentChanged += _batteryChargeChangedHandler;
                Windows.System.Power.PowerManager.PowerSupplyStatusChanged += _powerSupplyStatusChangedHandler;
                Windows.System.Power.PowerManager.EnergySaverStatusChanged += _energySaverStatusChangedHandler;

                UpdateBatteryVisuals();
            }
            catch { }
        }

        private void UpdateBatteryVisuals()
        {
            try
            {
                int rawCharge = Windows.System.Power.PowerManager.RemainingChargePercent;
                var status = Windows.System.Power.PowerManager.BatteryStatus;
                var powerSupply = Windows.System.Power.PowerManager.PowerSupplyStatus;
                var energySaver = Windows.System.Power.PowerManager.EnergySaverStatus;

                var visual = BatteryCuePolicy.ResolveVisualState(
                    rawCharge,
                    MapBatteryStatus(status),
                    MapPowerSupplyStatus(powerSupply),
                    MapEnergySaverStatus(energySaver));

                bool badgeChanged = _isLowBatteryBadgeVisible != visual.ShowLowBatteryBadge
                    || (visual.ShowLowBatteryBadge && _latestBatteryPercent != visual.ChargePercent);

                _latestBatteryPercent = visual.ChargePercent;
                _isLowBatteryBadgeVisible = visual.ShowLowBatteryBadge;

                if (_batteryVisualsInitialized
                    && visual.ChargePercent == _lastRenderedBatteryPercent
                    && status == _lastRenderedBatteryStatus
                    && powerSupply == _lastRenderedPowerSupplyStatus
                    && energySaver == _lastRenderedEnergySaverStatus)
                {
                    if (badgeChanged)
                    {
                        UpdateCollapsedState();
                    }
                    return;
                }

                bool wasInitialized = _batteryVisualsInitialized;
                var prevStatus = _lastRenderedBatteryStatus;
                _batteryVisualsInitialized = true;
                _lastRenderedBatteryPercent = visual.ChargePercent;
                _lastRenderedBatteryStatus = status;
                _lastRenderedPowerSupplyStatus = powerSupply;
                _lastRenderedEnergySaverStatus = energySaver;

                _lastBatteryStateLabel = visual.Label;
                _lastBatteryPercentText = $"{visual.ChargePercent}%";
                BatterySlideText.Text = _lastBatteryPercentText;

                string nextGlyph = visual.Glyph;
                SolidColorBrush nextBrush = visual.Tone switch
                {
                    BatteryVisualTone.Charging => _brushBatteryCharging,
                    BatteryVisualTone.Critical => _brushRamCritical,
                    BatteryVisualTone.Low => _brushBatteryLow,
                    BatteryVisualTone.EnergySaver => _brushStatusConnectedGreen,
                    _ => _brushSkyBlue
                };
                SemanticCueState batteryCueState = visual.Tone switch
                {
                    BatteryVisualTone.Charging => SemanticCueState.Active,
                    BatteryVisualTone.EnergySaver => SemanticCueState.Active,
                    BatteryVisualTone.Low => SemanticCueState.Warning,
                    BatteryVisualTone.Critical => SemanticCueState.Critical,
                    _ => SemanticCueState.None
                };

                if (CollapsedBatteryCue != null)
                {
                    bool statusChanged = wasInitialized && prevStatus != status;
                    bool glyphChanged = !string.Equals(CollapsedBatteryCue.Glyph, nextGlyph, StringComparison.Ordinal);
                    CollapsedBatteryCue.ValueText = _lastBatteryPercentText;
                    CollapsedBatteryCue.Glyph = nextGlyph;
                    CollapsedBatteryCue.GlyphForeground = nextBrush;
                    CollapsedBatteryCue.ValueForeground = nextBrush;
                    CollapsedBatteryCue.StateIndicator = batteryCueState;
                    if (statusChanged && !glyphChanged)
                    {
                        CollapsedBatteryCue.TriggerAttentionPop();
                    }
                }

                if (wasInitialized)
                {
                    bool statusChanged = prevStatus != status;
                    if (!string.Equals(BatterySlideIcon.Glyph, nextGlyph, StringComparison.Ordinal))
                    {
                        KineticIconAnimator.PlayGlyphCrossfadeSwap(BatterySlideIcon, nextGlyph);
                    }
                    else if (statusChanged && BatterySlideIcon.IsLoaded)
                    {
                        KineticIconAnimator.PlayScaleSpringPop(BatterySlideIcon);
                    }
                }
                else
                {
                    BatterySlideIcon.Glyph = nextGlyph;
                }

                BatterySlideIcon.Foreground = nextBrush;
                UpdateSystemBatteryChip();

                if (badgeChanged)
                {
                    UpdateCollapsedState();
                }
            }
            catch { }
        }

        private void OnBatteryChanged()
        {
            if (_hardwareMonitorsDisposed) return;

            try
            {
                int rawCharge = Windows.System.Power.PowerManager.RemainingChargePercent;
                var status = Windows.System.Power.PowerManager.BatteryStatus;
                var powerSupply = Windows.System.Power.PowerManager.PowerSupplyStatus;
                var energySaver = Windows.System.Power.PowerManager.EnergySaverStatus;

                UpdateBatteryVisuals();

                var evaluation = _batteryCuePolicy.EvaluateChange(
                    rawCharge,
                    MapBatteryStatus(status),
                    MapPowerSupplyStatus(powerSupply),
                    MapEnergySaverStatus(energySaver));

                if (evaluation.ShouldAlert)
                {
                    TriggerBatteryPillAlert();
                }
            }
            catch { }
        }

        private void TriggerBatteryPillAlert()
        {
            if (_hardwareMonitorsDisposed || !_showSystemHuds || _isExpanded || _isHidden)
            {
                return;
            }

            if (_cueCoordinator == null) return;

            bool isCritical = _isLowBatteryBadgeVisible;

            _cueCoordinator.Submit(new EphemeralCueRequest(
                Kind: EphemeralCueKind.BatteryAlert,
                Priority: isCritical ? EphemeralCuePriority.CriticalBattery : EphemeralCuePriority.BatteryAlert,
                CoalesceKey: "battery",
                DurationMs: isCritical ? 2800 : 2200,
                Payload: new BatteryCuePayload(_lastBatteryStateLabel, _lastBatteryPercentText),
                IsPassive: true,
                IsCritical: isCritical,
                RequeueOnPreempt: true));
        }

        private async Task SetupWifiMonitorAsync()
        {
            try
            {
                if (_hardwareMonitorsDisposed) return;

                // 1. Run the initial baseline WinRT network probe off the UI thread BEFORE subscribing
                // to NetworkStatusChanged so early network events cannot fire a false startup alert.
                WifiConnectionSnapshot? baselineSnapshot = await Task.Run(() =>
                {
                    if (_hardwareMonitorsDisposed) return (WifiConnectionSnapshot?)null;
                    try
                    {
                        return ProbeWifiConnectionStatus();
                    }
                    catch
                    {
                        return null;
                    }
                });

                if (_hardwareMonitorsDisposed) return;

                var baselineApplied = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                if (!DispatcherQueue.TryEnqueue(() =>
                {
                    try
                    {
                        if (!_hardwareMonitorsDisposed && baselineSnapshot.HasValue)
                        {
                            ApplyWifiConnectionSnapshot(baselineSnapshot.Value, allowAlert: false);
                        }
                        _wifiStatusDebouncer.MarkBaselineCompleted();
                    }
                    finally
                    {
                        baselineApplied.TrySetResult(true);
                    }
                }))
                {
                    return;
                }

                await baselineApplied.Task;
                if (_hardwareMonitorsDisposed) return;

                // 2. Subscribe to NetworkStatusChanged off the UI thread and debounce bursts onto Task.Run.
                await Task.Run(() =>
                {
                    if (_hardwareMonitorsDisposed) return;
                    try
                    {
                        _networkStatusChangedHandler = (s) =>
                        {
                            if (_hardwareMonitorsDisposed) return;
                            ScheduleDebouncedWifiStatusProbe(allowAlert: true);
                        };
                        Windows.Networking.Connectivity.NetworkInformation.NetworkStatusChanged += _networkStatusChangedHandler;
                        if (_hardwareMonitorsDisposed && _networkStatusChangedHandler != null)
                        {
                            Windows.Networking.Connectivity.NetworkInformation.NetworkStatusChanged -= _networkStatusChangedHandler;
                            _networkStatusChangedHandler = null;
                        }
                    }
                    catch { }
                });
            }
            catch { }
        }

        private void ScheduleDebouncedWifiStatusProbe(bool allowAlert)
        {
            if (_hardwareMonitorsDisposed) return;

            _wifiStatusDebouncer.Schedule(
                allowAlert,
                probeOnBackground: (token) =>
                {
                    if (token.IsCancellationRequested || _hardwareMonitorsDisposed) return null;
                    return ProbeWifiConnectionStatus();
                },
                onSnapshotReady: (snapshot, effectiveAllowAlert, sequence, token) =>
                {
                    if (token.IsCancellationRequested || _hardwareMonitorsDisposed || !_wifiStatusDebouncer.IsCurrent(sequence))
                    {
                        return;
                    }

                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (_hardwareMonitorsDisposed || token.IsCancellationRequested || !_wifiStatusDebouncer.IsCurrent(sequence))
                        {
                            return;
                        }

                        ApplyWifiConnectionSnapshot(snapshot, allowAlert: effectiveAllowAlert);
                    });
                });
        }

        private static WifiConnectionSnapshot ProbeWifiConnectionStatus()
        {
            var internetProfile = Windows.Networking.Connectivity.NetworkInformation.GetInternetConnectionProfile();
            bool wifiConnected = internetProfile != null &&
                                 internetProfile.IsWlanConnectionProfile &&
                                 internetProfile.GetNetworkConnectivityLevel() != Windows.Networking.Connectivity.NetworkConnectivityLevel.None;

            string ssid = "";
            if (wifiConnected && internetProfile != null)
            {
                if (internetProfile.WlanConnectionProfileDetails != null)
                {
                    ssid = internetProfile.WlanConnectionProfileDetails.GetConnectedSsid();
                }
                if (string.IsNullOrWhiteSpace(ssid))
                {
                    ssid = internetProfile.ProfileName ?? "Wi-Fi";
                }
            }

            // Also detect Ethernet connect/disconnect via WinRT ConnectionProfiles (IANA type 6 = ethernetCsmacd)
            bool ethConnected = false;
            string ethName = "";
            long ethSpeedMbps = 0;

            var profiles = new List<Windows.Networking.Connectivity.ConnectionProfile>();
            if (internetProfile != null) profiles.Add(internetProfile);
            try
            {
                var allProfiles = Windows.Networking.Connectivity.NetworkInformation.GetConnectionProfiles();
                if (allProfiles != null) profiles.AddRange(allProfiles);
            }
            catch { }

            foreach (var p in profiles)
            {
                if (p == null) continue;
                if (p.GetNetworkConnectivityLevel() == Windows.Networking.Connectivity.NetworkConnectivityLevel.None)
                    continue;

                if (p.IsWlanConnectionProfile)
                {
                    if (!wifiConnected)
                    {
                        wifiConnected = true;
                        try { ssid = p.WlanConnectionProfileDetails?.GetConnectedSsid() ?? ""; } catch { }
                        if (string.IsNullOrWhiteSpace(ssid)) ssid = p.ProfileName ?? "Wi-Fi";
                    }
                    continue;
                }

                if (!p.IsWwanConnectionProfile && p.NetworkAdapter != null && p.NetworkAdapter.IanaInterfaceType == 6)
                {
                    ethConnected = true;
                    ethName = p.ProfileName ?? "Ethernet";
                    ulong bps = p.NetworkAdapter.InboundMaxBitsPerSecond;
                    ethSpeedMbps = bps > 0 ? (long)(bps / 1_000_000UL) : 0;
                    break;
                }
            }

            return new WifiConnectionSnapshot
            {
                IsWifiConnected = wifiConnected,
                WifiSsid = ssid ?? "",
                IsEthernetConnected = ethConnected,
                EthernetName = ethName ?? "",
                EthernetSpeedMbps = ethSpeedMbps
            };
        }

        private void ApplyWifiConnectionSnapshot(WifiConnectionSnapshot snapshot, bool allowAlert)
        {
            if (_hardwareMonitorsDisposed) return;

            try
            {
                bool wifiConnected = snapshot.IsWifiConnected;
                string ssid = snapshot.WifiSsid ?? "";
                bool ethConnected = snapshot.IsEthernetConnected;
                string ethName = snapshot.EthernetName ?? "";
                long ethSpeedMbps = snapshot.EthernetSpeedMbps;

                bool newlyWifiConnected = wifiConnected && (!_wasWifiConnected || (!string.IsNullOrWhiteSpace(ssid) && ssid != _lastWifiSsid));
                bool newlyWifiDisconnected = !wifiConnected && _wasWifiConnected;

                bool ethChanged = ethConnected != _wasEthernetConnected;

                _wasWifiConnected = wifiConnected;
                if (wifiConnected) _lastWifiSsid = ssid;

                _wasEthernetConnected = ethConnected;
                _lastEthernetName = ethName;
                _lastEthernetSpeedMbps = ethSpeedMbps;

                SampleAndRenderWifiSession(refreshApps: newlyWifiConnected || newlyWifiDisconnected);

                if (IsSystemPanelVisible && SysWifiStatusText != null)
                {
                    SysWifiStatusText.Text = wifiConnected
                        ? (string.IsNullOrWhiteSpace(_lastWifiSsid) ? "Wi-Fi On" : _lastWifiSsid)
                        : "Wi-Fi Off";
                    SysWifiIcon.Foreground = wifiConnected
                        ? GetCachedBrush(255, 52, 211, 153)
                        : GetCachedBrush(255, 100, 116, 139);

                    SysEthernetStatusText.Text = ethConnected
                        ? (ethSpeedMbps > 0 ? $"Eth {ethSpeedMbps}M" : "Ethernet On")
                        : "Ethernet Off";
                    SysEthIcon.Foreground = ethConnected
                        ? GetCachedBrush(255, 56, 189, 248)
                        : GetCachedBrush(255, 100, 116, 139);
                }

                if (allowAlert && _showSystemHuds && !_isExpanded && !_isHidden)
                {
                    if (ethChanged)
                    {
                        string ethLabel = ethConnected
                            ? (ethSpeedMbps > 0 ? $"{ethSpeedMbps} Mbps" : "Connected")
                            : "Disconnected";
                        ShowDeviceAlert(
                            "Ethernet",
                            ethLabel,
                            "\uE839",
                            ethConnected
                                ? Windows.UI.Color.FromArgb(255, 56, 189, 248)
                                : Windows.UI.Color.FromArgb(255, 248, 113, 113),
                            "System",
                            2200);
                    }
                    else if (newlyWifiConnected)
                    {
                        ShowDeviceAlert("Wi-Fi", string.IsNullOrWhiteSpace(ssid) ? "Connected" : ssid, "\uE701", Windows.UI.Color.FromArgb(255, 52, 211, 153), "System", 2200);
                    }
                    else if (newlyWifiDisconnected)
                    {
                        ShowDeviceAlert("Wi-Fi", "Disconnected", "\uE701", Windows.UI.Color.FromArgb(255, 248, 113, 113), "System", 2000);
                    }
                }
            }
            catch { }
        }

    }
}
