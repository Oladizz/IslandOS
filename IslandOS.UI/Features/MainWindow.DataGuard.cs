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
        // 11. DATA GUARD MODULE (SIMPLE APP ALLOWLIST FIREWALL)
        // ====================================================================
        private void InitializeDataGuard()
        {
            try
            {
                string storePath = Path.Combine(_appDataDir, "dataguard.json");
                _dataGuardStore = new DataGuardStore(storePath, _jsonStore);
                _dataGuardController = new DataGuardController();
                _dataGuardController.StatusChanged += OnDataGuardStatusChanged;
                _dataGuardController.BlockedAppDetected += OnDataGuardBlockedAppDetected;
                _dataGuardController.BlockedEventReceived += OnDataGuardBlockedEventReceived;

                // Never auto-enable Data Guard on startup (avoid surprise UAC or silently cutting off internet).
                UpdateDataGuardStatusUI(_dataGuardController.CurrentStatus);
            }
            catch (Exception ex)
            {
                App.WriteCrashLog("InitializeDataGuard failed", ex);
            }
        }

        private async Task LoadDataGuardSettingsAsync()
        {
            DataGuardSettings loaded = null;
            try
            {
                var store = _dataGuardStore;
                if (store == null) return;
                loaded = await store.LoadAsync();
            }
            catch (Exception ex)
            {
                App.WriteCrashLog("LoadDataGuardSettingsAsync failed", ex);
                return;
            }

            loaded ??= new DataGuardSettings();
            loaded.AllowedApps ??= new List<DataGuardSavedApp>();

            DispatcherQueue.TryEnqueue(() =>
            {
                if (_dataGuardSettingsModifiedByUser) return;

                _dataGuardSettings = loaded;
                if (_dataGuardController != null)
                {
                    UpdateDataGuardStatusUI(_dataGuardController.CurrentStatus);
                }

                if (_isExpanded && _activeTab == "DataGuard")
                {
                    _ = RefreshDataGuardAppsAsync();
                }
            });
        }

        private void OnDataGuardStatusChanged(DataGuardStatus status)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                status ??= new DataGuardStatus();
                bool unexpectedStop = _wasDataGuardEnabled && !status.IsEnabled && !string.IsNullOrWhiteSpace(status.LastError);
                _wasDataGuardEnabled = status.IsEnabled;

                if (!status.IsEnabled && _dataGuardBlockedApps.Count > 0)
                {
                    _dataGuardBlockedApps.Clear();
                    UpdateDataGuardBlockedSectionVisibility();
                }

                UpdateDataGuardStatusUI(status);
                UpdateCollapsedState();
                SyncActiveTimers();

                if (status.IsEnabled && _isExpanded && _activeTab == "DataGuard" && !_isDataGuardWifiView)
                {
                    _ = RefreshDataGuardBlockedEventsAsync();
                }

                if (unexpectedStop)
                {
                    ShowNotificationBanner(
                        "DATA GUARD",
                        "Data Guard stopped unexpectedly",
                        status.LastError,
                        "\uE7BA",
                        "DataGuard");
                }
            });
        }

        private void OnDataGuardBlockedEventReceived(DataGuardBlockedEvent blockedEvent)
        {
            if (blockedEvent == null || string.IsNullOrWhiteSpace(blockedEvent.ExecutablePath) || _hardwareMonitorsDisposed)
            {
                return;
            }

            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isExiting || _dataGuardController == null || !_dataGuardController.CurrentStatus.IsEnabled)
                {
                    return;
                }

                string pathKey = DataGuardAppResolver.NormalizePathKey(blockedEvent.ExecutablePath);
                if (string.IsNullOrEmpty(pathKey))
                {
                    return;
                }

                bool isAllowed = _dataGuardAllApps.Any(a =>
                    a != null && a.IsAllowed && !string.IsNullOrWhiteSpace(a.ExecutablePath) &&
                    string.Equals(DataGuardAppResolver.NormalizePathKey(a.ExecutablePath), pathKey, StringComparison.Ordinal));
                if (isAllowed)
                {
                    return;
                }

                for (int i = 0; i < _dataGuardBlockedApps.Count; i++)
                {
                    var existing = _dataGuardBlockedApps[i];
                    if (existing != null &&
                        string.Equals(DataGuardAppResolver.NormalizePathKey(existing.ExecutablePath), pathKey, StringComparison.Ordinal))
                    {
                        _dataGuardBlockedApps.RemoveAt(i);
                        break;
                    }
                }

                _dataGuardBlockedApps.Insert(0, blockedEvent);
                while (_dataGuardBlockedApps.Count > DataGuardPipeProtocol.MaxBlockedEvents)
                {
                    _dataGuardBlockedApps.RemoveAt(_dataGuardBlockedApps.Count - 1);
                }

                UpdateDataGuardBlockedSectionVisibility();
            });
        }

        private void OnDataGuardBlockedAppDetected(DataGuardBlockedEvent blockedEvent)
        {
            if (blockedEvent == null || string.IsNullOrWhiteSpace(blockedEvent.ExecutablePath))
            {
                return;
            }

            if (!_dataGuardBannerRateLimiter.TryRecord(blockedEvent.ExecutablePath, DateTime.UtcNow, out DataGuardBlockedEvent coalesced))
            {
                return;
            }

            string appName = !string.IsNullOrWhiteSpace(blockedEvent.DisplayName)
                ? blockedEvent.DisplayName
                : coalesced.DisplayName;
            string exePath = blockedEvent.ExecutablePath;

            ShowNotificationBanner(
                "DATA GUARD",
                $"{appName} blocked",
                "Network access blocked · Click to open Data Guard",
                "\uE83D",
                targetTab: "DataGuard",
                source: NotificationSource.Internal,
                action: NotificationBannerAction.ForDataGuardBlock(exePath, appName),
                isPassive: true);
        }

        private async Task AllowDataGuardBlockedAppAsync(string executablePath, string displayName)
        {
            if (_dataGuardController == null || !DataGuardAppResolver.IsValidWindowsExecutablePath(executablePath, out _))
            {
                return;
            }

            try
            {
                _dataGuardSettings ??= new DataGuardSettings();
                _dataGuardSettings.AllowedApps ??= new List<DataGuardSavedApp>();
                string pathKey = DataGuardAppResolver.NormalizePathKey(executablePath);
                string resolvedName = string.IsNullOrWhiteSpace(displayName)
                    ? DataGuardBlockedEventBuffer.DeriveDisplayName(executablePath)
                    : displayName;

                var existingSaved = _dataGuardSettings.AllowedApps.FirstOrDefault(s =>
                    s != null && string.Equals(DataGuardAppResolver.NormalizePathKey(s.ExecutablePath), pathKey, StringComparison.Ordinal));
                if (existingSaved != null)
                {
                    existingSaved.IsAllowed = true;
                    existingSaved.IsUserAdded = true;
                    if (string.IsNullOrWhiteSpace(existingSaved.DisplayName))
                    {
                        existingSaved.DisplayName = resolvedName;
                    }
                }
                else
                {
                    _dataGuardSettings.AllowedApps.Add(new DataGuardSavedApp
                    {
                        DisplayName = resolvedName,
                        ExecutablePath = executablePath,
                        IsAllowed = true,
                        IsUserAdded = true
                    });
                }

                var existingEntry = _dataGuardAllApps.FirstOrDefault(a =>
                    string.Equals(DataGuardAppResolver.NormalizePathKey(a.ExecutablePath), pathKey, StringComparison.Ordinal));
                if (existingEntry != null)
                {
                    existingEntry.IsAllowed = true;
                }
                else
                {
                    _dataGuardAllApps.Add(new DataGuardAppEntry
                    {
                        Id = pathKey,
                        DisplayName = resolvedName,
                        ExecutablePath = executablePath,
                        ProcessName = Path.GetFileNameWithoutExtension(executablePath),
                        IsAllowed = true,
                        IsUserAdded = true,
                        ResolvedExecutablePaths = new List<string> { executablePath }
                    });
                }

                SaveDataGuardSettings();
                ApplyDataGuardFilter();
                UpdateDataGuardStatusUI(_dataGuardController.CurrentStatus);

                if (_dataGuardController.CurrentStatus.IsEnabled)
                {
                    await _dataGuardController.SyncAllowedAppsAsync(SnapshotDataGuardApps(), _dataGuardSettings.AutoAllowEssentials);
                    UpdateDataGuardStatusUI(_dataGuardController.CurrentStatus);
                }
            }
            catch (Exception ex)
            {
                ShowDataGuardError($"Could not allow app: {ex.Message}");
            }
        }

        private List<DataGuardAppEntry> SnapshotDataGuardApps()
        {
            return DataGuardController.SnapshotAppEntries(_dataGuardAllApps);
        }

        private static List<DataGuardSavedApp> CloneSavedApps(List<DataGuardSavedApp> source)
        {
            if (source == null) return new List<DataGuardSavedApp>();
            return source
                .Where(s => s != null)
                .Select(s => new DataGuardSavedApp
                {
                    DisplayName = s.DisplayName,
                    ExecutablePath = s.ExecutablePath,
                    IsAllowed = s.IsAllowed,
                    IsUserAdded = s.IsUserAdded
                })
                .ToList();
        }

        private static Dictionary<string, bool> SnapshotAllowedStates(IEnumerable<DataGuardAppEntry> entries)
        {
            var map = new Dictionary<string, bool>(StringComparer.Ordinal);
            if (entries == null) return map;
            foreach (var entry in entries)
            {
                if (entry == null || string.IsNullOrWhiteSpace(entry.ExecutablePath)) continue;
                string key = DataGuardAppResolver.NormalizePathKey(entry.ExecutablePath);
                if (!string.IsNullOrEmpty(key))
                {
                    map[key] = entry.IsAllowed;
                }
            }
            return map;
        }

        private void RestoreDataGuardState(List<DataGuardSavedApp> savedSnapshot, Dictionary<string, bool> allowedSnapshot)
        {
            _dataGuardSettings ??= new DataGuardSettings();
            _dataGuardSettings.AllowedApps = savedSnapshot ?? new List<DataGuardSavedApp>();

            if (allowedSnapshot != null)
            {
                foreach (var entry in _dataGuardAllApps)
                {
                    if (entry == null || string.IsNullOrWhiteSpace(entry.ExecutablePath)) continue;
                    string key = DataGuardAppResolver.NormalizePathKey(entry.ExecutablePath);
                    if (allowedSnapshot.TryGetValue(key, out bool prevAllowed))
                    {
                        entry.IsAllowed = prevAllowed;
                    }
                }
            }

            SaveDataGuardSettings();
            ApplyDataGuardFilter();
            SyncWifiSessionAppsDataGuardState();
            if (_dataGuardController != null)
            {
                UpdateDataGuardStatusUI(_dataGuardController.CurrentStatus);
            }
        }

        private void SaveDataGuardSettings()
        {
            try
            {
                _dataGuardSettingsModifiedByUser = true;
                if (_dataGuardStore == null) return;
                _dataGuardSettings ??= new DataGuardSettings();
                _dataGuardSettings.AllowedApps ??= new List<DataGuardSavedApp>();
                _dataGuardStore.ScheduleSave(_dataGuardSettings);
            }
            catch { }
        }

        private void CancelDataGuardRefresh()
        {
            _dataGuardRefreshSequence++;
            CancellationTokenSource cts = _dataGuardRefreshCts;
            _dataGuardRefreshCts = null;
            if (cts != null)
            {
                try
                {
                    cts.Cancel();
                }
                catch { }
                cts.Dispose();
            }
        }

        private async Task RefreshDataGuardAppsAsync()
        {
            var controller = _dataGuardController;
            if (controller == null || _isExiting) return;

            CancelDataGuardRefresh();
            long refreshSequence = _dataGuardRefreshSequence;
            CancellationTokenSource cts = new CancellationTokenSource();
            _dataGuardRefreshCts = cts;
            CancellationToken cancellationToken = cts.Token;

            try
            {
                _dataGuardSettings ??= new DataGuardSettings();
                _dataGuardSettings.AllowedApps ??= new List<DataGuardSavedApp>();
                var savedSnapshot = _dataGuardSettings.AllowedApps
                    .Where(s => s != null)
                    .Select(s => new DataGuardSavedApp
                    {
                        DisplayName = s.DisplayName,
                        ExecutablePath = s.ExecutablePath,
                        IsAllowed = s.IsAllowed,
                        IsUserAdded = s.IsUserAdded
                    })
                    .ToList();

                var apps = await controller.RefreshAppsAsync(savedSnapshot, cancellationToken) ?? new List<DataGuardAppEntry>();
                if (_isExiting ||
                    _dataGuardController == null ||
                    cancellationToken.IsCancellationRequested ||
                    refreshSequence != _dataGuardRefreshSequence)
                {
                    return;
                }

                _dataGuardAllApps = apps;
                ApplyDataGuardFilter(announce: false);
                SyncWifiSessionAppsDataGuardState();
                UpdateDataGuardStatusUI(controller.CurrentStatus, announce: false);

                if (_isExpanded && _activeTab == "DataGuard")
                {
                    RecalculateTargetSize();
                }
            }
            catch (OperationCanceledException)
            {
                // Superseded by a newer refresh or window shutdown.
            }
            catch (Exception ex)
            {
                if (_isExiting ||
                    cancellationToken.IsCancellationRequested ||
                    refreshSequence != _dataGuardRefreshSequence)
                {
                    return;
                }

                ShowDataGuardError($"Could not refresh apps: {ex.Message}");
            }
            finally
            {
                if (ReferenceEquals(_dataGuardRefreshCts, cts))
                {
                    _dataGuardRefreshCts = null;
                    cts.Dispose();
                }
            }
        }

        private void ApplyDataGuardFilter(bool announce = true)
        {
            if (_dataGuardVisibleApps == null) return;

            bool restoreListFocus = _pendingDataGuardFocusIndex.HasValue;
            int previousIndex = _pendingDataGuardFocusIndex ?? 0;
            bool preferRemoveButton = _pendingDataGuardFocusRemoveButton;
            FocusState restoreFocusState = _pendingDataGuardFocusState ?? _focusCoordinator.ResolveFocusState();
            string focusedAppId = null;

            _pendingDataGuardFocusIndex = null;
            _pendingDataGuardFocusState = null;
            _pendingDataGuardFocusRemoveButton = false;

            if (!restoreListFocus && DataGuardAppsListView != null && IsFocusInsideElement(DataGuardAppsListView))
            {
                restoreListFocus = true;
                var xamlRoot = RootLayout?.XamlRoot ?? this.Content?.XamlRoot;
                var focusedObj = xamlRoot != null ? FocusManager.GetFocusedElement(xamlRoot) : null;
                if (focusedObj is FrameworkElement focusedEl)
                {
                    if (focusedEl is Button focusedBtn)
                    {
                        focusedAppId = focusedBtn.Tag as string;
                        string accName = AutomationProperties.GetName(focusedBtn) ?? string.Empty;
                        preferRemoveButton = accName.Contains("Remove", StringComparison.OrdinalIgnoreCase);
                    }
                    if (string.IsNullOrEmpty(focusedAppId) && focusedEl.DataContext is DataGuardAppEntry focusedEntry)
                    {
                        focusedAppId = focusedEntry.Id;
                    }
                }

                if (!string.IsNullOrEmpty(focusedAppId))
                {
                    for (int i = 0; i < _dataGuardVisibleApps.Count; i++)
                    {
                        if (string.Equals(_dataGuardVisibleApps[i].Id, focusedAppId, StringComparison.Ordinal))
                        {
                            previousIndex = i;
                            break;
                        }
                    }
                }

                bool isKeyboard = (focusedObj is Control fc && fc.FocusState == FocusState.Keyboard) || _focusCoordinator.IsKeyboardInitiated;
                restoreFocusState = _focusCoordinator.ResolveFocusState(isKeyboard);
            }

            string query = DataGuardSearchBox?.Text?.Trim() ?? "";
            IEnumerable<DataGuardAppEntry> filtered = _dataGuardAllApps;
            if (!string.IsNullOrEmpty(query))
            {
                filtered = filtered.Where(a =>
                    (!string.IsNullOrEmpty(a.DisplayName) && a.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrEmpty(a.ProcessName) && a.ProcessName.Contains(query, StringComparison.OrdinalIgnoreCase)));
            }

            _dataGuardVisibleApps.Clear();
            foreach (var app in filtered)
            {
                _dataGuardVisibleApps.Add(app);
            }

            if (DataGuardEmptyText != null)
            {
                bool wasVisible = DataGuardEmptyText.Visibility == Visibility.Visible;
                bool isVisible = _dataGuardVisibleApps.Count == 0;
                DataGuardEmptyText.Visibility = isVisible ? Visibility.Visible : Visibility.Collapsed;
                if (announce && isVisible && !wasVisible)
                {
                    _accessibilityAnnouncer?.AnnounceStatus(DataGuardEmptyText.Text, "islandos-dataguard-status");
                }
            }

            if (restoreListFocus)
            {
                int targetIndex = -1;
                if (!string.IsNullOrEmpty(focusedAppId))
                {
                    for (int i = 0; i < _dataGuardVisibleApps.Count; i++)
                    {
                        if (string.Equals(_dataGuardVisibleApps[i].Id, focusedAppId, StringComparison.Ordinal))
                        {
                            targetIndex = i;
                            break;
                        }
                    }
                }

                if (targetIndex < 0 && _dataGuardVisibleApps.Count > 0)
                {
                    targetIndex = Math.Clamp(previousIndex, 0, _dataGuardVisibleApps.Count - 1);
                }

                DispatcherQueue.TryEnqueue(() => RestoreDataGuardListFocus(targetIndex, preferRemoveButton, restoreFocusState));
            }
        }

        private void RestoreDataGuardListFocus(int targetIndex, bool preferRemoveButton, FocusState focusState)
        {
            if (!_isExpanded || DataGuardPanel?.Visibility != Visibility.Visible)
            {
                return;
            }

            if (DataGuardAppsListView != null &&
                DataGuardAppsListView.IsLoaded &&
                DataGuardAppsListView.XamlRoot != null &&
                targetIndex >= 0 &&
                targetIndex < _dataGuardVisibleApps.Count)
            {
                if (DataGuardAppsListView.ContainerFromIndex(targetIndex) is DependencyObject container)
                {
                    var targetButton = FindFocusableButtonInRow(container, preferRemoveButton);
                    if (targetButton != null && targetButton.Focus(focusState))
                    {
                        return;
                    }

                    if (container is Control containerCtrl && containerCtrl.Focus(focusState))
                    {
                        return;
                    }
                }
            }

            if (DataGuardSearchContainer?.Visibility == Visibility.Visible && DataGuardSearchBox != null)
            {
                DataGuardSearchBox.Focus(focusState);
                return;
            }

            if (DataGuardSearchToggleBtn != null && DataGuardSearchToggleBtn.Visibility == Visibility.Visible)
            {
                DataGuardSearchToggleBtn.Focus(focusState);
                return;
            }

            DataGuardMasterToggle?.Focus(focusState);
        }

        private void RestoreDataGuardMasterToggleFocusIfNeeded()
        {
            if (!_dataGuardMasterTogglePendingFocus.HasValue)
            {
                return;
            }

            FocusState state = _dataGuardMasterTogglePendingFocus.Value;
            _dataGuardMasterTogglePendingFocus = null;

            if (_isExpanded && DataGuardPanel?.Visibility == Visibility.Visible && DataGuardMasterToggle != null && DataGuardMasterToggle.IsEnabled)
            {
                DataGuardMasterToggle.Focus(state);
            }
        }

        private void ShowDataGuardError(string errorMessage)
        {
            if (DataGuardErrorIcon != null)
            {
                DataGuardErrorIcon.Visibility = Visibility.Visible;
            }

            if (DataGuardStatusBadge != null && DataGuardStatusBadgeText != null)
            {
                DataGuardStatusBadge.Visibility = Visibility.Visible;
                if (_brushDataGuardErrorBg != null) DataGuardStatusBadge.Background = _brushDataGuardErrorBg;
                if (_brushDataGuardErrorText != null) DataGuardStatusBadgeText.Foreground = _brushDataGuardErrorText;
                DataGuardStatusBadgeText.Text = AccessibleStateFormatter.DataGuardErrorBadgeText;
            }

            if (DataGuardStatusText != null)
            {
                string formatted = AccessibleStateFormatter.FormatDataGuardErrorText(errorMessage);
                DataGuardStatusText.Text = formatted;
                ToolTipService.SetToolTip(DataGuardStatusText, formatted);
                if (_brushDataGuardErrorText != null)
                {
                    DataGuardStatusText.Foreground = _brushDataGuardErrorText;
                }
                if (!string.Equals(formatted, _lastAnnouncedDataGuardStatus, StringComparison.Ordinal))
                {
                    _lastAnnouncedDataGuardStatus = formatted;
                    _accessibilityAnnouncer?.AnnounceAlert($"Data Guard: {formatted}", "islandos-dataguard-status");
                }
            }
        }

        private void UpdateDataGuardStatusUI(DataGuardStatus status, bool announce = true)
        {
            if (DataGuardStatusBadge == null || DataGuardStatusBadgeText == null ||
                DataGuardStatusText == null || DataGuardMasterToggle == null)
            {
                return;
            }

            status ??= new DataGuardStatus();
            int allowedAppsCount = _dataGuardAllApps.Count(a => a.IsAllowed);

            if (status.IsBusy)
            {
                if (DataGuardErrorIcon != null) DataGuardErrorIcon.Visibility = Visibility.Collapsed;
                DataGuardStatusBadge.Visibility = Visibility.Visible;
                DataGuardStatusBadge.Background = _brushDataGuardBusyBg;
                DataGuardStatusBadgeText.Foreground = _brushDataGuardBusyText;
                DataGuardStatusBadgeText.Text = "BUSY";
                string busyText = DataGuardStatusFormatter.FormatStatusText(status, allowedAppsCount);
                DataGuardStatusText.Text = busyText;
                ToolTipService.SetToolTip(DataGuardStatusText, busyText);
                DataGuardStatusText.Foreground = _brushDataGuardBusyText;
                if (DataGuardMasterToggle.FocusState != FocusState.Unfocused || IsFocusInsideElement(DataGuardMasterToggle))
                {
                    bool isKeyboard = DataGuardMasterToggle.FocusState == FocusState.Keyboard || _focusCoordinator.IsKeyboardInitiated;
                    _dataGuardMasterTogglePendingFocus = _focusCoordinator.ResolveFocusState(isKeyboard);
                }
                DataGuardMasterToggle.IsEnabled = false;
                AnnounceDataGuardStatusIfChanged(busyText, announce);
                UpdateDataGuardMeteredBannerUI();
                return;
            }

            DataGuardMasterToggle.IsEnabled = true;
            RestoreDataGuardMasterToggleFocusIfNeeded();

            _isUpdatingDataGuardToggle = true;
            try
            {
                if (DataGuardMasterToggle.IsOn != status.IsEnabled)
                {
                    DataGuardMasterToggle.IsOn = status.IsEnabled;
                }
            }
            finally
            {
                _isUpdatingDataGuardToggle = false;
            }

            if (!string.IsNullOrWhiteSpace(status.LastError))
            {
                ShowDataGuardError(status.LastError);
                UpdateDataGuardMeteredBannerUI();
                return;
            }

            if (DataGuardErrorIcon != null) DataGuardErrorIcon.Visibility = Visibility.Collapsed;

            string statusText = DataGuardStatusFormatter.FormatStatusText(status, allowedAppsCount);
            DataGuardStatusText.Text = statusText;
            ToolTipService.SetToolTip(DataGuardStatusText, statusText);

            if (status.IsEnabled)
            {
                DataGuardStatusBadge.Visibility = Visibility.Visible;
                DataGuardStatusBadge.Background = _brushDataGuardOnBg;
                DataGuardStatusBadgeText.Foreground = _brushDataGuardOnText;
                DataGuardStatusBadgeText.Text = "ON";

                if (allowedAppsCount == 0 && status.AllowedAppCount == 0)
                {
                    DataGuardStatusText.Foreground = _brushDataGuardBusyText;
                }
                else
                {
                    DataGuardStatusText.Foreground = _brushDataGuardStatusOn;
                }
            }
            else
            {
                DataGuardStatusBadge.Visibility = Visibility.Collapsed;
                DataGuardStatusText.Foreground = _brushDataGuardOffText;
            }

            UpdateDataGuardMeteredBannerUI();
            AnnounceDataGuardStatusIfChanged($"Data Guard: {statusText}", announce);
        }

        private void AnnounceDataGuardStatusIfChanged(string text, bool announce)
        {
            if (string.Equals(text, _lastAnnouncedDataGuardStatus, StringComparison.Ordinal))
            {
                return;
            }

            bool hadPrevious = _lastAnnouncedDataGuardStatus != null;
            _lastAnnouncedDataGuardStatus = text;
            if (announce && hadPrevious)
            {
                _accessibilityAnnouncer?.AnnounceStatus(text, "islandos-dataguard-status");
            }
        }

        private void DataGuardMasterToggle_Toggled(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(DataGuardMasterToggle_Toggled), async () =>
            {
                if (_isUpdatingDataGuardToggle || !_isUiInitialized || _dataGuardController == null)
                {
                    return;
                }

                bool wantEnabled = DataGuardMasterToggle.IsOn;
                try
                {
                    if (wantEnabled)
                    {
                        if (_dataGuardAllApps.Count == 0)
                        {
                            await RefreshDataGuardAppsAsync();
                        }

                        bool enabled = await _dataGuardController.EnableAsync(SnapshotDataGuardApps(), _dataGuardSettings.AutoAllowEssentials);
                        if (!enabled)
                        {
                            _isUpdatingDataGuardToggle = true;
                            try
                            {
                                DataGuardMasterToggle.IsOn = false;
                            }
                            finally
                            {
                                _isUpdatingDataGuardToggle = false;
                            }
                        }
                    }
                    else
                    {
                        await _dataGuardController.DisableAsync();
                    }

                    UpdateDataGuardStatusUI(_dataGuardController.CurrentStatus);
                    UpdateCollapsedState();
                }
                catch (Exception ex)
                {
                    _isUpdatingDataGuardToggle = true;
                    try
                    {
                        DataGuardMasterToggle.IsOn = _dataGuardController.CurrentStatus.IsEnabled;
                    }
                    finally
                    {
                        _isUpdatingDataGuardToggle = false;
                    }

                    DataGuardMasterToggle.IsEnabled = true;
                    RestoreDataGuardMasterToggleFocusIfNeeded();
                    ShowDataGuardError($"Data Guard error: {ex.Message}");
                    UpdateCollapsedState();
                }
            });
        }

        private void DataGuardAppCheckBox_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(DataGuardAppCheckBox_Click), async () =>
            {
                if (sender is not FrameworkElement el || _dataGuardController == null)
                {
                    return;
                }

                try
                {
                    DataGuardAppEntry entry = el.DataContext as DataGuardAppEntry;
                    if (entry == null && el.Tag is string id)
                    {
                        entry = _dataGuardAllApps.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.Ordinal));
                    }

                    if (entry == null)
                    {
                        return;
                    }

                    bool isAllowed = !entry.IsAllowed;
                    var prevSaved = CloneSavedApps(_dataGuardSettings.AllowedApps);
                    var prevAllowed = SnapshotAllowedStates(_dataGuardAllApps);

                    entry.IsAllowed = isAllowed;

                    _dataGuardSettings.AllowedApps ??= new List<DataGuardSavedApp>();
                    string pathKey = DataGuardAppResolver.NormalizePathKey(entry.ExecutablePath);
                    var saved = _dataGuardSettings.AllowedApps.FirstOrDefault(s =>
                        string.Equals(DataGuardAppResolver.NormalizePathKey(s.ExecutablePath), pathKey, StringComparison.Ordinal));

                    if (saved != null)
                    {
                        saved.IsAllowed = isAllowed;
                        saved.DisplayName = entry.DisplayName;
                    }
                    else if (isAllowed)
                    {
                        _dataGuardSettings.AllowedApps.Add(new DataGuardSavedApp
                        {
                            DisplayName = entry.DisplayName,
                            ExecutablePath = entry.ExecutablePath,
                            IsAllowed = true,
                            IsUserAdded = entry.IsUserAdded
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
                        if (isAllowed)
                        {
                            RemoveBlockedFeedEntriesForPath(entry.ExecutablePath);
                        }
                    }
                }
                catch (Exception ex)
                {
                    ShowDataGuardError($"Could not update app rule: {ex.Message}");
                }
            });
        }

        private async Task AddDataGuardAppFromPickerAsync()
        {
            if (_dataGuardController == null) return;

            var picker = new FileOpenPicker();
            InitializeWithWindow.Initialize(picker, _hwnd);
            picker.FileTypeFilter.Add(".exe");
            var file = await picker.PickSingleFileAsync();
            if (file == null)
            {
                return;
            }

            if (!DataGuardAppResolver.IsValidWindowsExecutablePath(file.Path, out string validationError))
            {
                ShowDataGuardError(string.IsNullOrWhiteSpace(validationError)
                    ? "Please select a valid Windows .exe file."
                    : validationError);
                return;
            }

            _dataGuardSettings.AllowedApps ??= new List<DataGuardSavedApp>();
            var prevSaved = CloneSavedApps(_dataGuardSettings.AllowedApps);
            var prevAllowed = SnapshotAllowedStates(_dataGuardAllApps);

            string pathKey = DataGuardAppResolver.NormalizePathKey(file.Path);
            var existing = _dataGuardSettings.AllowedApps.FirstOrDefault(s =>
                string.Equals(DataGuardAppResolver.NormalizePathKey(s.ExecutablePath), pathKey, StringComparison.Ordinal));

            if (existing != null)
            {
                existing.IsAllowed = true;
                existing.IsUserAdded = true;
            }
            else
            {
                _dataGuardSettings.AllowedApps.Add(new DataGuardSavedApp
                {
                    DisplayName = DataGuardAppResolver.GetFriendlyAppName(file.Path),
                    ExecutablePath = file.Path,
                    IsAllowed = true,
                    IsUserAdded = true
                });
            }

            SaveDataGuardSettings();
            await RefreshDataGuardAppsAsync();

            if (_dataGuardController.CurrentStatus.IsEnabled)
            {
                bool synced = await _dataGuardController.SyncAllowedAppsAsync(SnapshotDataGuardApps(), _dataGuardSettings.AutoAllowEssentials);
                if (!synced)
                {
                    RestoreDataGuardState(prevSaved, prevAllowed);
                    await RefreshDataGuardAppsAsync();
                    return;
                }
                UpdateDataGuardStatusUI(_dataGuardController.CurrentStatus);
                RemoveBlockedFeedEntriesForPath(file.Path);
            }
        }

        private void DataGuardAddApp_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(DataGuardAddApp_Click), async () =>
            {
                if (_dataGuardController == null) return;

                try
                {
                    await AddDataGuardAppFromPickerAsync();
                }
                catch (Exception ex)
                {
                    ShowDataGuardError($"Could not add app: {ex.Message}");
                }
            });
        }

        private void DataGuardRemoveApp_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(DataGuardRemoveApp_Click), async () =>
            {
                if (sender is not Button btn || btn.Tag is not string id || _dataGuardController == null)
                {
                    return;
                }

                try
                {
                    var entry = _dataGuardAllApps.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.Ordinal));
                    if (entry == null)
                    {
                        return;
                    }

                    if (btn.FocusState != FocusState.Unfocused || _focusCoordinator.IsKeyboardInitiated)
                    {
                        int rowIndex = 0;
                        for (int i = 0; i < _dataGuardVisibleApps.Count; i++)
                        {
                            if (string.Equals(_dataGuardVisibleApps[i].Id, id, StringComparison.Ordinal))
                            {
                                rowIndex = i;
                                break;
                            }
                        }

                        _pendingDataGuardFocusIndex = rowIndex;
                        _pendingDataGuardFocusRemoveButton = true;
                        _pendingDataGuardFocusState = _focusCoordinator.ResolveFocusState(IsKeyboardFocusContext(btn));
                    }

                    _dataGuardSettings.AllowedApps ??= new List<DataGuardSavedApp>();
                    var prevSaved = CloneSavedApps(_dataGuardSettings.AllowedApps);
                    var prevAllowed = SnapshotAllowedStates(_dataGuardAllApps);

                    string pathKey = DataGuardAppResolver.NormalizePathKey(entry.ExecutablePath);
                    _dataGuardSettings.AllowedApps.RemoveAll(s =>
                        string.Equals(DataGuardAppResolver.NormalizePathKey(s.ExecutablePath), pathKey, StringComparison.Ordinal));

                    SaveDataGuardSettings();
                    await RefreshDataGuardAppsAsync();

                    if (_dataGuardController.CurrentStatus.IsEnabled)
                    {
                        bool synced = await _dataGuardController.SyncAllowedAppsAsync(SnapshotDataGuardApps(), _dataGuardSettings.AutoAllowEssentials);
                        if (!synced)
                        {
                            RestoreDataGuardState(prevSaved, prevAllowed);
                            await RefreshDataGuardAppsAsync();
                            return;
                        }
                        UpdateDataGuardStatusUI(_dataGuardController.CurrentStatus);
                    }
                }
                catch (Exception ex)
                {
                    ShowDataGuardError($"Could not remove app: {ex.Message}");
                }
            });
        }

        private void DataGuardRefresh_Click(object sender, RoutedEventArgs e)
        {
            _ = RefreshDataGuardAppsAsync();
            if (_dataGuardController?.CurrentStatus.IsEnabled == true)
            {
                _ = RefreshDataGuardBlockedEventsAsync();
            }
        }

        private void DataGuardClearAllowed_Click(object sender, RoutedEventArgs e)
        {
            if (_dataGuardController == null) return;

            int allowedCount = _dataGuardAllApps.Count(a => a.IsAllowed);
            if (allowedCount == 0)
            {
                allowedCount = _dataGuardSettings?.AllowedApps?.Count(s => s != null && s.IsAllowed) ?? 0;
            }

            if (allowedCount == 0)
            {
                if (DataGuardClearConfirmBar != null) DataGuardClearConfirmBar.Visibility = Visibility.Collapsed;
                return;
            }

            if (DataGuardClearConfirmText != null)
            {
                DataGuardClearConfirmText.Text = _dataGuardController.CurrentStatus.IsEnabled
                    ? $"Clear {allowedCount} allowed {(allowedCount == 1 ? "app" : "apps")}? Non-essential traffic will be blocked."
                    : $"Clear {allowedCount} allowed {(allowedCount == 1 ? "app" : "apps")}?";
            }

            if (DataGuardClearConfirmBar != null)
            {
                DataGuardClearConfirmBar.Visibility = Visibility.Visible;
                if (_isExpanded && _activeTab == "DataGuard")
                {
                    RecalculateTargetSize();
                }
            }
        }

        private void DataGuardClearCancel_Click(object sender, RoutedEventArgs e)
        {
            if (DataGuardClearConfirmBar != null)
            {
                DataGuardClearConfirmBar.Visibility = Visibility.Collapsed;
                if (_isExpanded && _activeTab == "DataGuard")
                {
                    RecalculateTargetSize();
                }
            }
        }

        private void DataGuardClearConfirm_Click(object sender, RoutedEventArgs e)
        {
            if (DataGuardClearConfirmBar != null)
            {
                DataGuardClearConfirmBar.Visibility = Visibility.Collapsed;
            }

            RunUiAction(nameof(DataGuardClearConfirm_Click), async () =>
            {
                if (_dataGuardController == null) return;

                try
                {
                    _dataGuardSettings.AllowedApps ??= new List<DataGuardSavedApp>();
                    var prevSaved = CloneSavedApps(_dataGuardSettings.AllowedApps);
                    var prevAllowed = SnapshotAllowedStates(_dataGuardAllApps);

                    foreach (var saved in _dataGuardSettings.AllowedApps)
                    {
                        saved.IsAllowed = false;
                    }

                    foreach (var entry in _dataGuardAllApps)
                    {
                        entry.IsAllowed = false;
                    }

                    SaveDataGuardSettings();
                    await RefreshDataGuardAppsAsync();

                    if (_dataGuardController.CurrentStatus.IsEnabled)
                    {
                        bool synced = await _dataGuardController.SyncAllowedAppsAsync(SnapshotDataGuardApps(), _dataGuardSettings.AutoAllowEssentials);
                        if (!synced)
                        {
                            RestoreDataGuardState(prevSaved, prevAllowed);
                            await RefreshDataGuardAppsAsync();
                            return;
                        }
                    }

                    UpdateDataGuardStatusUI(_dataGuardController.CurrentStatus);
                }
                catch (Exception ex)
                {
                    ShowDataGuardError($"Could not clear apps: {ex.Message}");
                }
            });
        }

        private void UpdateDataGuardBlockedSectionVisibility()
        {
            if (DataGuardBlockedSection == null) return;

            bool shouldShow = _dataGuardController?.CurrentStatus.IsEnabled == true && _dataGuardBlockedApps.Count > 0;
            Visibility target = shouldShow ? Visibility.Visible : Visibility.Collapsed;
            bool changed = DataGuardBlockedSection.Visibility != target;
            DataGuardBlockedSection.Visibility = target;

            if (DataGuardBlockedCountText != null)
            {
                DataGuardBlockedCountText.Text = _dataGuardBlockedApps.Count.ToString();
            }

            if (changed && _isExpanded && _activeTab == "DataGuard")
            {
                RecalculateTargetSize();
            }
        }

        private void RemoveBlockedFeedEntriesForPath(string executablePath)
        {
            string key = DataGuardAppResolver.NormalizePathKey(executablePath);
            if (string.IsNullOrEmpty(key)) return;

            bool removed = false;
            for (int i = _dataGuardBlockedApps.Count - 1; i >= 0; i--)
            {
                if (string.Equals(DataGuardAppResolver.NormalizePathKey(_dataGuardBlockedApps[i].ExecutablePath), key, StringComparison.Ordinal))
                {
                    _dataGuardBlockedApps.RemoveAt(i);
                    removed = true;
                }
            }

            if (removed)
            {
                UpdateDataGuardBlockedSectionVisibility();
            }
        }

        private async Task RefreshDataGuardBlockedEventsAsync()
        {
            var controller = _dataGuardController;
            if (controller == null || _isExiting || _isPollingDataGuardBlocked || !controller.CurrentStatus.IsEnabled)
            {
                return;
            }

            _isPollingDataGuardBlocked = true;
            try
            {
                var events = await controller.GetBlockedEventsAsync();
                if (_isExiting || _dataGuardController == null || !controller.CurrentStatus.IsEnabled)
                {
                    return;
                }

                var allowedKeys = new HashSet<string>(
                    _dataGuardAllApps
                        .Where(a => a != null && a.IsAllowed && !string.IsNullOrWhiteSpace(a.ExecutablePath))
                        .Select(a => DataGuardAppResolver.NormalizePathKey(a.ExecutablePath)),
                    StringComparer.Ordinal);

                var filtered = (events ?? new List<DataGuardBlockedEvent>())
                    .Where(e => e != null && !string.IsNullOrWhiteSpace(e.ExecutablePath))
                    .Where(e => !allowedKeys.Contains(DataGuardAppResolver.NormalizePathKey(e.ExecutablePath)))
                    .ToList();

                _dataGuardBlockedApps.Clear();
                foreach (var item in filtered)
                {
                    _dataGuardBlockedApps.Add(item);
                }

                UpdateDataGuardBlockedSectionVisibility();
            }
            catch { }
            finally
            {
                _isPollingDataGuardBlocked = false;
            }
        }

        private void DataGuardAllowBlockedApp_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(DataGuardAllowBlockedApp_Click), async () =>
            {
                if (sender is not FrameworkElement el || _dataGuardController == null) return;

                string exePath = el.Tag as string;
                if (string.IsNullOrWhiteSpace(exePath) && el.DataContext is DataGuardBlockedEvent ev)
                {
                    exePath = ev.ExecutablePath;
                }

                if (string.IsNullOrWhiteSpace(exePath) ||
                    !DataGuardAppResolver.IsValidWindowsExecutablePath(exePath, out _))
                {
                    return;
                }

                try
                {
                    _dataGuardSettings.AllowedApps ??= new List<DataGuardSavedApp>();
                    var prevSaved = CloneSavedApps(_dataGuardSettings.AllowedApps);
                    var prevAllowed = SnapshotAllowedStates(_dataGuardAllApps);

                    string pathKey = DataGuardAppResolver.NormalizePathKey(exePath);
                    string friendly = DataGuardAppResolver.GetFriendlyAppName(exePath);

                    var existingEntry = _dataGuardAllApps.FirstOrDefault(a =>
                        string.Equals(DataGuardAppResolver.NormalizePathKey(a.ExecutablePath), pathKey, StringComparison.Ordinal));
                    if (existingEntry != null)
                    {
                        existingEntry.IsAllowed = true;
                    }

                    var saved = _dataGuardSettings.AllowedApps.FirstOrDefault(s =>
                        string.Equals(DataGuardAppResolver.NormalizePathKey(s.ExecutablePath), pathKey, StringComparison.Ordinal));
                    if (saved != null)
                    {
                        saved.IsAllowed = true;
                        saved.DisplayName = friendly;
                    }
                    else
                    {
                        _dataGuardSettings.AllowedApps.Add(new DataGuardSavedApp
                        {
                            DisplayName = friendly,
                            ExecutablePath = exePath,
                            IsAllowed = true,
                            IsUserAdded = true
                        });
                    }

                    SaveDataGuardSettings();
                    await RefreshDataGuardAppsAsync();

                    if (_dataGuardController.CurrentStatus.IsEnabled)
                    {
                        bool synced = await _dataGuardController.SyncAllowedAppsAsync(SnapshotDataGuardApps(), _dataGuardSettings.AutoAllowEssentials);
                        if (!synced)
                        {
                            RestoreDataGuardState(prevSaved, prevAllowed);
                            await RefreshDataGuardAppsAsync();
                            return;
                        }
                        UpdateDataGuardStatusUI(_dataGuardController.CurrentStatus);
                    }

                    RemoveBlockedFeedEntriesForPath(exePath);
                }
                catch (Exception ex)
                {
                    ShowDataGuardError($"Could not allow app: {ex.Message}");
                }
            });
        }

        private void UpdateDataGuardMeteredBannerUI()
        {
            if (DataGuardMeteredBadge != null)
            {
                DataGuardMeteredBadge.Visibility = _isCurrentWifiMetered ? Visibility.Visible : Visibility.Collapsed;
            }

            if (DataGuardMeteredBanner == null) return;

            bool isGuardOn = _dataGuardController?.CurrentStatus.IsEnabled == true;
            bool isDismissed = !string.IsNullOrEmpty(_currentWifiMeteredSsid) &&
                string.Equals(_dismissedMeteredSsid, _currentWifiMeteredSsid, StringComparison.OrdinalIgnoreCase);

            bool showBanner = _isCurrentWifiMetered && !isGuardOn && !isDismissed;
            Visibility target = showBanner ? Visibility.Visible : Visibility.Collapsed;
            bool changed = DataGuardMeteredBanner.Visibility != target;
            DataGuardMeteredBanner.Visibility = target;

            if (showBanner && DataGuardMeteredBannerText != null)
            {
                DataGuardMeteredBannerText.Text = string.IsNullOrWhiteSpace(_currentWifiMeteredSsid)
                    ? "Metered Wi-Fi detected"
                    : $"Metered: {_currentWifiMeteredSsid}";
            }

            if (changed && _isExpanded && _activeTab == "DataGuard")
            {
                RecalculateTargetSize();
            }
        }

        private void DataGuardMeteredEnable_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(DataGuardMeteredEnable_Click), async () =>
            {
                if (_dataGuardController == null || _dataGuardController.CurrentStatus.IsEnabled)
                {
                    return;
                }

                try
                {
                    if (_dataGuardAllApps.Count == 0)
                    {
                        await RefreshDataGuardAppsAsync();
                    }

                    await _dataGuardController.EnableAsync(SnapshotDataGuardApps(), _dataGuardSettings.AutoAllowEssentials);
                    UpdateDataGuardStatusUI(_dataGuardController.CurrentStatus);
                    UpdateCollapsedState();
                }
                catch (Exception ex)
                {
                    ShowDataGuardError($"Data Guard error: {ex.Message}");
                }
            });
        }

        private void DataGuardMeteredDismiss_Click(object sender, RoutedEventArgs e)
        {
            _dismissedMeteredSsid = _currentWifiMeteredSsid;
            UpdateDataGuardMeteredBannerUI();
        }

        private void SetDataGuardSearchOpen(bool open)
        {
            if (DataGuardSearchContainer != null) DataGuardSearchContainer.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            if (DataGuardSearchToggleBtn != null)
            {
                DataGuardSearchToggleBtn.Background = open ? GetCachedBrush(0xFF, 0x24, 0x26, 0x2C) : GetCachedBrush(0xFF, 0x18, 0x1A, 0x1F);
                DataGuardSearchToggleBtn.BorderBrush = GetCachedBrush(0, 0, 0, 0);
            }
            if (open)
            {
                PromoteInputFocusForTextInput(DataGuardSearchBox);
            }
            else if (DataGuardSearchBox != null && !string.IsNullOrEmpty(DataGuardSearchBox.Text))
            {
                DataGuardSearchBox.Text = "";
                ApplyDataGuardFilter();
            }
            if (_isExpanded && _activeTab == "DataGuard")
            {
                RecalculateTargetSize();
            }
        }

        private void DataGuardSearchToggle_Click(object sender, RoutedEventArgs e)
        {
            bool isOpen = DataGuardSearchContainer?.Visibility == Visibility.Visible;
            SetDataGuardSearchOpen(!isOpen);
        }

        private void DataGuardSearchBox_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Escape)
            {
                e.Handled = true;
                _suppressTextInputBlurDemote = true;
                SetDataGuardSearchOpen(false);
                DataGuardSearchToggleBtn?.Focus(FocusState.Programmatic);
            }
        }

        private void DataGuardSearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            ApplyDataGuardFilter();
        }

    }
}
