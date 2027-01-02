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
        private void EnsureAutocorrectInitialized()
        {
            if (_hardwareMonitorsDisposed || _isExiting) return;
            if (_autocorrectEngine != null)
            {
                SyncAutocorrectSettingsToEngine();
                return;
            }

            try
            {
                _spellCheckProvider = new WindowsSpellCheckProvider();
                _spellCheckProvider.Initialize();

                _autocorrectEngine = new AndroidAutocorrectEngine(_spellCheckProvider);
                _autocorrectEngine.LoadPersonalIgnoredWords(_autocorrectIgnoredWords);
                _autocorrectEngine.LoadLearnedPairs(_autocorrectLearnedPairs);
                _autocorrectEngine.SuggestionsChanged += OnAutocorrectSuggestionsChanged;
                _autocorrectEngine.LearnedDictionaryChanged += OnAutocorrectLearnedDictionaryChanged;

                _autocorrectSuggestionHideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
                _autocorrectSuggestionHideTimer.Tick += (_, _) =>
                {
                    _autocorrectSuggestionHideTimer?.Stop();
                    _autocorrectEngine?.DismissSuggestions();
                    if (_autocorrectBarVisible)
                    {
                        _autocorrectBarVisible = false;
                        UpdateCollapsedState();
                    }
                };

                _autocorrectHook = new AutocorrectKeyboardHook(
                    _autocorrectEngine,
                    _hwnd,
                    dispatchPost: action =>
                    {
                        if (_hardwareMonitorsDisposed || _isExiting) return;
                        DispatcherQueue?.TryEnqueue(() => action());
                    },
                    applyReplacementOverride: rep =>
                    {
                        if (rep == null) return;
                        AutocorrectKeyboardHook.ApplyReplacement(rep);
                        if (!rep.IsUndo && !rep.IsDoubleSpacePeriod)
                        {
                            _autocorrectFixesCount++;
                        }
                    });

                SyncAutocorrectSettingsToEngine();
                SyncAutocorrectUi();
            }
            catch (Exception ex)
            {
                UiExceptionGuard.LogException("MainWindow.EnsureAutocorrectInitialized failed", ex);
            }
        }

        private void OnAutocorrectLearnedDictionaryChanged()
        {
            if (_hardwareMonitorsDisposed || _isExiting) return;
            DispatcherQueue?.TryEnqueue(() =>
            {
                if (_hardwareMonitorsDisposed || _isExiting || _autocorrectEngine == null) return;
                _autocorrectIgnoredWords = _autocorrectEngine.GetPersonalIgnoredWords().ToList();
                _autocorrectLearnedPairs = new Dictionary<string, string>(
                    _autocorrectEngine.GetLearnedPairs(),
                    StringComparer.OrdinalIgnoreCase);
                SyncAutocorrectUi();
                SaveSettings();
            });
        }

        private void AutocorrectClearLearned_Click(object sender, RoutedEventArgs e)
        {
            PlayTactileButtonClick();
            _autocorrectIgnoredWords.Clear();
            _autocorrectLearnedPairs.Clear();
            _autocorrectEngine?.ClearLearnedData();
            SyncAutocorrectUi();
            SaveSettings();
        }

        private void SyncAutocorrectSettingsToEngine()
        {
            _autocorrectEngine?.ApplySettings(new AutocorrectSettingsSnapshot(
                Enabled: _autocorrectEnabled,
                ShowSuggestions: _autocorrectShowSuggestions,
                AutoCapitalize: _autocorrectAutoCapitalize,
                DoubleSpacePeriod: _autocorrectDoubleSpacePeriod,
                SkipCodeApps: _autocorrectSkipCodeApps));

            if (_autocorrectHook != null)
            {
                if (_autocorrectEnabled && !_hardwareMonitorsDisposed && !_isExiting)
                {
                    _autocorrectHook.Start();
                }
                else
                {
                    _autocorrectHook.Stop();
                }
            }

            if (!_autocorrectEnabled || !_autocorrectShowSuggestions)
            {
                _autocorrectBarVisible = false;
                _autocorrectSuggestionHideTimer?.Stop();
            }
        }

        private void SyncAutocorrectUi()
        {
            var onBg = GetCachedBrush(0x26, 0x38, 0xBD, 0xF8);
            var offBg = GetCachedBrush(0xFF, 0x18, 0x1A, 0x1F);
            var onFg = GetCachedBrush(0xFF, 0xE0, 0xF2, 0xFE);
            var offFg = GetCachedBrush(0xFF, 0x8E, 0x95, 0xA2);
            var transparent = GetCachedBrush(0, 0, 0, 0);

            void ApplyChip(Microsoft.UI.Xaml.Controls.Primitives.ToggleButton btn, bool active)
            {
                if (btn == null) return;
                btn.IsChecked = active;
                btn.Background = active ? onBg : offBg;
                btn.Foreground = active ? onFg : offFg;
                btn.BorderBrush = transparent;
                btn.BorderThickness = new Thickness(0);
            }

            if (AutocorrectEnabledBtn != null)
            {
                ApplyChip(AutocorrectEnabledBtn, _autocorrectEnabled);
                AutocorrectEnabledBtn.Content = _autocorrectEnabled ? "On" : "Off";
            }

            ApplyChip(AutocorrectSuggestionsChipBtn, _autocorrectShowSuggestions);
            ApplyChip(AutocorrectAutoCapChipBtn, _autocorrectAutoCapitalize);
            ApplyChip(AutocorrectDoubleSpaceChipBtn, _autocorrectDoubleSpacePeriod);
            ApplyChip(AutocorrectSkipCodeChipBtn, _autocorrectSkipCodeApps);

            int learnedCount = _autocorrectEngine != null
                ? _autocorrectEngine.LearnedWordCount
                : (_autocorrectIgnoredWords.Count + _autocorrectLearnedPairs.Count);

            if (AutocorrectClearLearnedBtn != null)
            {
                AutocorrectClearLearnedBtn.Visibility = learnedCount > 0 ? Visibility.Visible : Visibility.Collapsed;
            }

            if (AutocorrectStatusText != null)
            {
                if (!_autocorrectEnabled)
                {
                    AutocorrectStatusText.Text = "Off · live typing assistant paused";
                }
                else
                {
                    string provider = _spellCheckProvider?.IsAvailable == true
                        ? _spellCheckProvider.ProviderName
                        : "Built-in Dictionary";
                    if (learnedCount > 0 && _autocorrectFixesCount > 0)
                    {
                        AutocorrectStatusText.Text = $"On · {provider} · {learnedCount} learned · {_autocorrectFixesCount} fixed";
                    }
                    else if (learnedCount > 0)
                    {
                        AutocorrectStatusText.Text = $"On · {provider} · {learnedCount} learned";
                    }
                    else if (_autocorrectFixesCount > 0)
                    {
                        AutocorrectStatusText.Text = $"On · {provider} · {_autocorrectFixesCount} fixed";
                    }
                    else
                    {
                        AutocorrectStatusText.Text = $"On · {provider}";
                    }
                }
            }
        }

        private void OnAutocorrectSuggestionsChanged(AutocorrectSuggestionSnapshot snapshot)
        {
            if (_hardwareMonitorsDisposed || _isExiting) return;
            DispatcherQueue?.TryEnqueue(() =>
            {
                if (_hardwareMonitorsDisposed || _isExiting) return;
                bool show = snapshot != null &&
                            snapshot.Visible &&
                            _autocorrectEnabled &&
                            _autocorrectShowSuggestions &&
                            snapshot.Suggestions != null &&
                            snapshot.Suggestions.Count >= 2;

                if (!show)
                {
                    _autocorrectSuggestionHideTimer?.Stop();
                    if (_autocorrectBarVisible)
                    {
                        _autocorrectBarVisible = false;
                        UpdateCollapsedState();
                    }
                    return;
                }

                if (AutocorrectChip0Text != null) AutocorrectChip0Text.Text = $"\"{snapshot.Suggestions[0]}\"";
                if (AutocorrectChip1Text != null) AutocorrectChip1Text.Text = snapshot.Suggestions[1];
                if (AutocorrectChip2Btn != null && AutocorrectChip2Text != null)
                {
                    bool hasThird = snapshot.Suggestions.Count >= 3 && !string.IsNullOrWhiteSpace(snapshot.Suggestions[2]);
                    AutocorrectChip2Text.Text = hasThird ? snapshot.Suggestions[2] : string.Empty;
                    AutocorrectChip2Btn.Visibility = hasThird ? Visibility.Visible : Visibility.Collapsed;
                }

                int selectedIdx = (snapshot.SelectedIndex >= 0 && snapshot.SelectedIndex < snapshot.Suggestions.Count)
                    ? snapshot.SelectedIndex
                    : 1;
                var activeBg = GetCachedBrush(0x36, 0x38, 0xBD, 0xF8);
                var inactiveBg = GetCachedBrush(0x1A, 0xFF, 0xFF, 0xFF);
                var activeFg = GetCachedBrush(0xFF, 0xF8, 0xFA, 0xFC);
                var inactiveFg = GetCachedBrush(0xFF, 0xCB, 0xD5, 0xE1);
                var transparent = GetCachedBrush(0, 0, 0, 0);

                void StyleChip(Button btn, TextBlock tb, bool isSelected)
                {
                    if (btn != null)
                    {
                        btn.Background = isSelected ? activeBg : inactiveBg;
                        btn.BorderBrush = transparent;
                        btn.BorderThickness = new Thickness(0);
                    }
                    if (tb != null)
                    {
                        tb.Foreground = isSelected ? activeFg : inactiveFg;
                        tb.FontWeight = isSelected
                            ? Microsoft.UI.Text.FontWeights.SemiBold
                            : Microsoft.UI.Text.FontWeights.Normal;
                    }
                }

                StyleChip(AutocorrectChip0Btn, AutocorrectChip0Text, selectedIdx == 0);
                StyleChip(AutocorrectChip1Btn, AutocorrectChip1Text, selectedIdx == 1);
                StyleChip(AutocorrectChip2Btn, AutocorrectChip2Text, selectedIdx == 2);

                _autocorrectBarVisible = true;
                _autocorrectSuggestionHideTimer?.Stop();
                _autocorrectSuggestionHideTimer?.Start();
                UpdateCollapsedState();
            });
        }

        private void AutocorrectChip_Click(object sender, RoutedEventArgs e)
        {
            if (_autocorrectEngine == null) return;
            if (sender is not Button btn || btn.Tag is not string tagStr || !int.TryParse(tagStr, out int chipIndex))
            {
                return;
            }

            _autocorrectSuggestionHideTimer?.Stop();
            var replacement = _autocorrectEngine.ApplySuggestionChip(chipIndex);
            _autocorrectBarVisible = false;
            UpdateCollapsedState();

            if (chipIndex == 0)
            {
                SaveSettings();
                return;
            }

            if (replacement != null)
            {
                AutocorrectKeyboardHook.ApplyReplacement(replacement);
                _autocorrectFixesCount++;
                SyncAutocorrectUi();
            }
        }

        private void AutocorrectEnabled_Click(object sender, RoutedEventArgs e)
        {
            _autocorrectEnabled = !_autocorrectEnabled;
            EnsureAutocorrectInitialized();
            SyncAutocorrectSettingsToEngine();
            SyncAutocorrectUi();
            UpdateCollapsedState();
            SaveSettings();
        }

        private void AutocorrectOptionChip_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Microsoft.UI.Xaml.Controls.Primitives.ToggleButton btn || btn.Tag is not string tag)
            {
                return;
            }

            switch (tag)
            {
                case "Suggestions":
                    _autocorrectShowSuggestions = !_autocorrectShowSuggestions;
                    break;
                case "AutoCap":
                    _autocorrectAutoCapitalize = !_autocorrectAutoCapitalize;
                    break;
                case "DoubleSpace":
                    _autocorrectDoubleSpacePeriod = !_autocorrectDoubleSpacePeriod;
                    break;
                case "SkipCode":
                    _autocorrectSkipCodeApps = !_autocorrectSkipCodeApps;
                    break;
                default:
                    return;
            }

            SyncAutocorrectSettingsToEngine();
            SyncAutocorrectUi();
            UpdateCollapsedState();
            SaveSettings();
        }

    }
}
