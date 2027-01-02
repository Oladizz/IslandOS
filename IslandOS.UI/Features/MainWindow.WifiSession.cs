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
        // 11B. WI-FI SESSION DATA USAGE (CURRENT & LAST SESSION + TOP APPS)
        // ====================================================================
        private async Task LoadWifiSessionAsync()
        {
            try
            {
                if (string.IsNullOrWhiteSpace(_wifiSessionDataPath)) return;
                var persisted = await _jsonStore.ReadAsync(_wifiSessionDataPath, IslandOSJsonContext.Default.PersistedWifiSessionState);
                if (persisted?.LastSession != null)
                {
                    _wifiSessionTracker.LoadPersistedState(persisted);
                    await EnqueueOnUiThreadAsync(() =>
                    {
                        if (_shutdownResourcesDisposed) return;
                        RenderWifiSessionSnapshot(_wifiSessionTracker.GetSnapshot());
                    });
                }
            }
            catch { }
        }

        private void SaveWifiSessionState()
        {
            try
            {
                if (string.IsNullOrWhiteSpace(_wifiSessionDataPath)) return;
                _jsonStore.ScheduleSave(
                    _wifiSessionDataPath,
                    _wifiSessionTracker.ExportPersistedState(),
                    IslandOSJsonContext.Default.PersistedWifiSessionState);
            }
            catch { }
        }

        private void SampleAndRenderWifiSession(bool refreshApps)
        {
            if (_shutdownResourcesDisposed) return;

            if (_isSamplingWifiSession)
            {
                _wifiSessionSamplePending = true;
                _wifiSessionPendingRefreshApps |= refreshApps;
                return;
            }

            _isSamplingWifiSession = true;
            bool isWifiConnected = _wasWifiConnected;
            string lastWifiSsid = _lastWifiSsid;

            _ = Task.Run(() =>
            {
                WifiSessionSnapshot snap = null;
                try
                {
                    snap = _wifiSessionTracker.SampleNow(isWifiConnected, lastWifiSsid);
                }
                catch { }

                var dispatcher = DispatcherQueue;
                if (dispatcher == null || _shutdownResourcesDisposed)
                {
                    _isSamplingWifiSession = false;
                    _wifiSessionSamplePending = false;
                    _wifiSessionPendingRefreshApps = false;
                    return;
                }

                bool enqueued = dispatcher.TryEnqueue(() =>
                {
                    _isSamplingWifiSession = false;
                    bool runPending = _wifiSessionSamplePending;
                    bool pendingRefreshApps = _wifiSessionPendingRefreshApps;
                    _wifiSessionSamplePending = false;
                    _wifiSessionPendingRefreshApps = false;

                    if (_shutdownResourcesDisposed) return;

                    if (snap != null)
                    {
                        try
                        {
                            if (snap.SessionJustFinalized)
                            {
                                SaveWifiSessionState();
                            }

                            RenderWifiSessionSnapshot(snap);

                            if (refreshApps)
                            {
                                _ = RefreshWifiSessionAppsAsync(force: snap.SessionJustFinalized);
                            }
                        }
                        catch { }
                    }

                    if (runPending)
                    {
                        SampleAndRenderWifiSession(pendingRefreshApps);
                    }
                });

                if (!enqueued)
                {
                    _isSamplingWifiSession = false;
                    _wifiSessionSamplePending = false;
                    _wifiSessionPendingRefreshApps = false;
                }
            });
        }

        private async Task RefreshWifiSessionAppsAsync(bool force)
        {
            try
            {
                var updated = await _wifiSessionTracker.RefreshPerAppUsageAsync(force);
                if (!updated.IsConnected && updated.LastSession != null)
                {
                    SaveWifiSessionState();
                }
                DispatcherQueue?.TryEnqueue(() =>
                {
                    if (_shutdownResourcesDisposed) return;
                    RenderWifiSessionSnapshot(updated);
                });
            }
            catch { }
        }

        private void RenderWifiSessionSnapshot(WifiSessionSnapshot snap)
        {
            if (snap == null) return;
            var rec = snap.ActiveRecord;
            string totalStr = rec != null ? WifiSessionFormatter.FormatBytes(rec.TotalBytes) : "0 B";
            string miniPrefix = snap.IsConnected ? "Wi-Fi" : "Last";

            if (SysWifiSessionSummaryText != null)
            {
                SysWifiSessionSummaryText.Text = rec != null
                    ? $"{(snap.IsConnected ? "Session" : "Last")}: {totalStr}"
                    : "Session: 0 B";
            }

            if (DataGuardSessionMiniText != null)
            {
                DataGuardSessionMiniText.Text = rec != null
                    ? $"{miniPrefix}: {totalStr}"
                    : "Wi-Fi: 0 B";
            }

            if (WifiSessionBadgeText != null && WifiSessionBadge != null)
            {
                if (snap.IsConnected)
                {
                    WifiSessionBadgeText.Text = "CURRENT";
                    WifiSessionBadgeText.Foreground = GetCachedBrush(255, 52, 211, 153);
                    WifiSessionBadge.Background = GetCachedBrush(0x26, 0x10, 0xB9, 0x81);
                }
                else
                {
                    WifiSessionBadgeText.Text = "LAST SESSION";
                    WifiSessionBadgeText.Foreground = GetCachedBrush(255, 251, 191, 36);
                    WifiSessionBadge.Background = GetCachedBrush(0x26, 0xF5, 0x9E, 0x0B);
                }
            }

            bool showMetered = snap.IsConnected && snap.IsMetered;
            _isCurrentWifiMetered = showMetered;
            _currentWifiMeteredSsid = snap.IsConnected ? (rec?.Ssid ?? "") : "";
            if (!showMetered)
            {
                _notifiedMeteredSsid = "";
            }

            if (WifiMeteredBadge != null)
            {
                WifiMeteredBadge.Visibility = showMetered ? Visibility.Visible : Visibility.Collapsed;
            }
            UpdateDataGuardMeteredBannerUI();

            if (snap.MeteredJustDetected && showMetered && _dataGuardController?.CurrentStatus.IsEnabled != true)
            {
                string ssidKey = _currentWifiMeteredSsid ?? "";
                if (!string.Equals(_notifiedMeteredSsid, ssidKey, StringComparison.OrdinalIgnoreCase))
                {
                    _notifiedMeteredSsid = ssidKey;
                    ShowNotificationBanner(
                        "METERED WI-FI",
                        string.IsNullOrWhiteSpace(ssidKey) ? "Metered network detected" : $"Metered: {ssidKey}",
                        "Open Data Guard to turn on protection and save data",
                        "\uE701",
                        "DataGuard");
                }
            }

            if (WifiSessionResetBtn != null)
            {
                WifiSessionResetBtn.Visibility = snap.IsConnected ? Visibility.Visible : Visibility.Collapsed;
            }

            if (rec == null)
            {
                if (WifiSessionSsidText != null) WifiSessionSsidText.Text = "Not connected";
                if (WifiSessionDurationText != null) WifiSessionDurationText.Text = "";
                if (WifiSessionTotalText != null) WifiSessionTotalText.Text = "0 B";
                if (WifiSessionBreakdownText != null) WifiSessionBreakdownText.Text = "Connect to Wi-Fi to start tracking your session";
                WifiSessionFormatter.SyncAppsCollection(_wifiSessionApps, null);
                if (WifiSessionAppsEmptyText != null)
                {
                    WifiSessionAppsEmptyText.Text = "No Wi-Fi session recorded yet.";
                    WifiSessionAppsEmptyText.Visibility = Visibility.Visible;
                }
                return;
            }

            DateTime endTime = snap.IsConnected ? DateTime.UtcNow : (rec.EndedAtUtc ?? DateTime.UtcNow);
            string durStr = WifiSessionFormatter.FormatDuration(endTime - rec.ConnectedAtUtc);

            if (WifiSessionSsidText != null) WifiSessionSsidText.Text = string.IsNullOrWhiteSpace(rec.Ssid) ? "Wi-Fi" : rec.Ssid;
            if (WifiSessionDurationText != null) WifiSessionDurationText.Text = $"• {durStr}";
            if (WifiSessionTotalText != null) WifiSessionTotalText.Text = totalStr;
            if (WifiSessionBreakdownText != null)
            {
                WifiSessionBreakdownText.Text = $"↓ {WifiSessionFormatter.FormatBytes(rec.BytesReceived)}  •  ↑ {WifiSessionFormatter.FormatBytes(rec.BytesSent)}";
            }

            WifiSessionFormatter.SyncAppsCollection(_wifiSessionApps, rec.TopApps);

            SyncWifiSessionAppsDataGuardState();

            if (WifiSessionAppsEmptyText != null)
            {
                WifiSessionAppsEmptyText.Visibility = _wifiSessionApps.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                if (_wifiSessionApps.Count == 0)
                {
                    WifiSessionAppsEmptyText.Text = "No app data yet";
                }
            }
        }

        private void SyncWifiSessionAppsDataGuardState()
        {
            foreach (var app in _wifiSessionApps)
            {
                if (app == null) continue;
                var match = DataGuardAppResolver.FindMatchingAppEntry(app.AppName, app.AttributionId, _dataGuardAllApps);
                app.IsAllowedInDataGuard = match?.IsAllowed ?? false;
                app.MatchedExecutablePath = match?.ExecutablePath ?? "";
            }
        }

        private void WifiSessionAppAction_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(WifiSessionAppAction_Click), async () =>
            {
                if (sender is not FrameworkElement el || el.DataContext is not WifiSessionAppUsage usage || _dataGuardController == null)
                {
                    return;
                }

                try
                {
                    if (_dataGuardAllApps.Count == 0)
                    {
                        await RefreshDataGuardAppsAsync();
                    }

                    var match = DataGuardAppResolver.FindMatchingAppEntry(usage.AppName, usage.AttributionId, _dataGuardAllApps);
                    if (match == null)
                    {
                        await AddDataGuardAppFromPickerAsync();
                        SyncWifiSessionAppsDataGuardState();
                        return;
                    }

                    bool targetAllowed = !match.IsAllowed;
                    var prevSaved = CloneSavedApps(_dataGuardSettings.AllowedApps);
                    var prevAllowed = SnapshotAllowedStates(_dataGuardAllApps);

                    match.IsAllowed = targetAllowed;
                    _dataGuardSettings.AllowedApps ??= new List<DataGuardSavedApp>();
                    string pathKey = DataGuardAppResolver.NormalizePathKey(match.ExecutablePath);
                    var saved = _dataGuardSettings.AllowedApps.FirstOrDefault(s =>
                        string.Equals(DataGuardAppResolver.NormalizePathKey(s.ExecutablePath), pathKey, StringComparison.Ordinal));

                    if (saved != null)
                    {
                        saved.IsAllowed = targetAllowed;
                        saved.DisplayName = match.DisplayName;
                    }
                    else if (targetAllowed)
                    {
                        _dataGuardSettings.AllowedApps.Add(new DataGuardSavedApp
                        {
                            DisplayName = match.DisplayName,
                            ExecutablePath = match.ExecutablePath,
                            IsAllowed = true,
                            IsUserAdded = match.IsUserAdded
                        });
                    }

                    SaveDataGuardSettings();
                    SyncWifiSessionAppsDataGuardState();
                    UpdateDataGuardStatusUI(_dataGuardController.CurrentStatus);

                    if (_dataGuardController.CurrentStatus.IsEnabled)
                    {
                        bool synced = await _dataGuardController.SyncAllowedAppsAsync(SnapshotDataGuardApps(), _dataGuardSettings.AutoAllowEssentials);
                        if (!synced)
                        {
                            RestoreDataGuardState(prevSaved, prevAllowed);
                            return;
                        }
                        UpdateDataGuardStatusUI(_dataGuardController.CurrentStatus);
                        if (targetAllowed)
                        {
                            RemoveBlockedFeedEntriesForPath(match.ExecutablePath);
                        }
                    }
                }
                catch (Exception ex)
                {
                    ShowDataGuardError($"Could not update app rule: {ex.Message}");
                }
            });
        }

        private void SetDataGuardSubView(bool showWifiUsage, bool triggerSample = true)
        {
            _isDataGuardWifiView = showWifiUsage;

            if (DataGuardAppsView != null) DataGuardAppsView.Visibility = showWifiUsage ? Visibility.Collapsed : Visibility.Visible;
            if (DataGuardAppsToolbar != null) DataGuardAppsToolbar.Visibility = showWifiUsage ? Visibility.Collapsed : Visibility.Visible;
            if (showWifiUsage && DataGuardSearchContainer != null && DataGuardSearchContainer.Visibility == Visibility.Visible)
            {
                SetDataGuardSearchOpen(false);
            }
            if (DataGuardWifiUsageView != null) DataGuardWifiUsageView.Visibility = showWifiUsage ? Visibility.Visible : Visibility.Collapsed;

            if (DataGuardAppsViewBtn != null) DataGuardAppsViewBtn.IsChecked = !showWifiUsage;
            if (DataGuardUsageViewBtn != null) DataGuardUsageViewBtn.IsChecked = showWifiUsage;

            if (showWifiUsage && triggerSample)
            {
                SampleAndRenderWifiSession(refreshApps: true);
            }
            else if (_dataGuardController?.CurrentStatus.IsEnabled == true && _isExpanded && _activeTab == "DataGuard")
            {
                _ = RefreshDataGuardBlockedEventsAsync();
            }

            SyncActiveTimers();

            if (_isExpanded && _activeTab == "DataGuard")
            {
                RecalculateTargetSize();
            }
        }

        private void DataGuardSwitchView_Click(object sender, RoutedEventArgs e)
        {
            if (sender is RadioButton btn && btn.Tag is string tag)
            {
                SetDataGuardSubView(string.Equals(tag, "Usage", StringComparison.OrdinalIgnoreCase));
            }
        }

        private void SystemNetworkCard_Click(object sender, RoutedEventArgs e)
        {
            SetDataGuardSubView(showWifiUsage: true, triggerSample: false);
            if (_isExpanded)
            {
                SwitchExpandedTab("DataGuard");
            }
            else
            {
                ExpandIsland("DataGuard");
            }
        }

        private void WifiSessionRefresh_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(WifiSessionRefresh_Click), async () =>
            {
                SampleAndRenderWifiSession(refreshApps: false);
                await RefreshWifiSessionAppsAsync(force: true);
            });
        }

        private void WifiSessionReset_Click(object sender, RoutedEventArgs e)
        {
            var snap = _wifiSessionTracker.ResetCurrentSession();
            RenderWifiSessionSnapshot(snap);
        }
    }
}
