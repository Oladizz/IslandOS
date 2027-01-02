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
        // 11. POMODORO / FOCUS MODULE (RING + MODE SWITCH + ETA + LIVE STEPPERS)
        // ====================================================================
        private static readonly int[] FocusPresetMinutes = { 15, 25, 45, 60 };
        private static readonly int[] BreakPresetMinutes = { 5, 10, 15, 20 };

        private int GetActivePhaseMinutes() => _isBreakPhase ? _customBreakMinutes : _customFocusMinutes;

        private void SyncFocusCountdownVisuals(bool announce = true)
        {
            int activeMins = Math.Clamp(GetActivePhaseMinutes(), 1, _isBreakPhase ? 60 : 240);
            int m = Math.Max(0, _timeRemaining) / 60;
            int s = Math.Max(0, _timeRemaining) % 60;

            if (TimerText != null) TimerText.Text = $"{m:D2}:{s:D2}";

            int total = Math.Max(1, _currentPhaseTotalSeconds > 0 ? _currentPhaseTotalSeconds : activeMins * 60);
            double pct = Math.Clamp((_timeRemaining * 100.0) / total, 0.0, 100.0);

            var accent = _isBreakPhase
                ? GetCachedBrush(255, 16, 185, 129)   // Emerald for Break
                : GetCachedBrush(255, 245, 158, 11);  // Amber for Focus
            var accentText = _isBreakPhase
                ? GetCachedBrush(255, 110, 231, 183)
                : GetCachedBrush(255, 251, 191, 36);

            if (FocusProgressRing != null)
            {
                FocusProgressRing.Value = pct;
                FocusProgressRing.Foreground = accent;
                AutomationHelper.SetProgressAccessibility(
                    FocusProgressRing,
                    _isBreakPhase ? "Break timer progress" : "Focus timer progress");
            }

            if (TimerEtaText != null)
            {
                if (_isTimerRunning && _timeRemaining > 0)
                {
                    TimerEtaText.Text = $"Ends {DateTime.Now.AddSeconds(_timeRemaining):h:mm tt}";
                }
                else if (_timeRemaining > 0 && _timeRemaining < total)
                {
                    TimerEtaText.Text = "Paused";
                }
                else
                {
                    TimerEtaText.Text = $"{activeMins} min";
                }
            }

            if (TimerStatus != null)
            {
                if (_isTimerRunning)
                {
                    TimerStatus.Text = "Running";
                    TimerStatus.Foreground = accentText;
                }
                else if (_timeRemaining > 0 && _timeRemaining < total)
                {
                    TimerStatus.Text = "Paused";
                    TimerStatus.Foreground = GetCachedBrush(255, 203, 213, 225);
                }
                else
                {
                    TimerStatus.Text = "Ready";
                    TimerStatus.Foreground = GetCachedBrush(255, 142, 149, 162);
                }

                string formattedTimerStatus = AccessibilityAnnouncementPolicy.FormatTimerStatus(
                    _isTimerRunning,
                    _isBreakPhase,
                    _timeRemaining,
                    total);
                if (!string.Equals(formattedTimerStatus, _lastAnnouncedTimerStatus, StringComparison.Ordinal))
                {
                    bool hadPrevious = _lastAnnouncedTimerStatus != null;
                    _lastAnnouncedTimerStatus = formattedTimerStatus;
                    if (announce && hadPrevious)
                    {
                        _accessibilityAnnouncer?.AnnounceStatus(
                            formattedTimerStatus,
                            "islandos-timer-status",
                            actionCompleted: true);
                    }
                }
            }

            if (PomodoroPlayPauseBtn != null)
            {
                PomodoroPlayPauseBtn.Glyph = _isTimerRunning ? "\uE769" : "\uF5B0";
                PomodoroPlayPauseBtn.Background = accent;
                AutomationHelper.UpdatePomodoroPlayPauseButton(PomodoroPlayPauseBtn, _isTimerRunning, _isBreakPhase);
            }

            if (FocusModeBtn != null)
            {
                bool active = !_isBreakPhase;
                FocusModeBtn.Background = active ? GetCachedBrush(0xFF, 0x24, 0x26, 0x2C) : GetCachedBrush(0, 0, 0, 0);
                FocusModeBtn.BorderBrush = GetCachedBrush(0, 0, 0, 0);
                FocusModeBtn.Foreground = active ? GetCachedBrush(255, 251, 191, 36) : GetCachedBrush(255, 142, 149, 162);
            }

            if (BreakModeBtn != null)
            {
                bool active = _isBreakPhase;
                BreakModeBtn.Background = active ? GetCachedBrush(0xFF, 0x24, 0x26, 0x2C) : GetCachedBrush(0, 0, 0, 0);
                BreakModeBtn.BorderBrush = GetCachedBrush(0, 0, 0, 0);
                BreakModeBtn.Foreground = active ? GetCachedBrush(255, 110, 231, 183) : GetCachedBrush(255, 142, 149, 162);
            }

            int[] presets = _isBreakPhase ? BreakPresetMinutes : FocusPresetMinutes;
            Button[] presetButtons = { FocusPresetBtn0, FocusPresetBtn1, FocusPresetBtn2, FocusPresetBtn3 };
            for (int i = 0; i < presetButtons.Length; i++)
            {
                var btn = presetButtons[i];
                if (btn == null) continue;
                int p = presets[i];
                btn.Tag = p.ToString();
                btn.Content = $"{p}m";
                bool selected = activeMins == p;
                btn.Background = selected ? GetCachedBrush(0xFF, 0x24, 0x26, 0x2C) : GetCachedBrush(0xFF, 0x1E, 0x20, 0x26);
                btn.BorderBrush = GetCachedBrush(0, 0, 0, 0);
                btn.Foreground = selected ? accentText : GetCachedBrush(255, 203, 213, 225);
            }

            if (CustomFocusMinutesBox != null
                && CustomFocusMinutesBox.FocusState == FocusState.Unfocused
                && !(_formValidationPresenter?.HasError(PomodoroFormErrorText) ?? false))
            {
                CustomFocusMinutesBox.Text = activeMins.ToString();
            }

            UpdateMoreTabsButtonVisualState(_activeTab);
        }

        private void SetCustomPhaseMinutes(int minutes, bool isBreak)
        {
            int clamped = Math.Clamp(minutes, 1, isBreak ? 60 : 240);
            if (isBreak) _customBreakMinutes = clamped;
            else _customFocusMinutes = clamped;

            _isBreakPhase = isBreak;
            _pomodoroTimer?.Stop();
            _isTimerRunning = false;
            _timeRemaining = clamped * 60;
            _currentPhaseTotalSeconds = _timeRemaining;

            _formValidationPresenter?.ClearError(PomodoroFormErrorText);
            if (CustomFocusMinutesBox != null) CustomFocusMinutesBox.Text = clamped.ToString();
            SaveSettings();
            SyncFocusCountdownVisuals();
            UpdateCollapsedState();
        }

        private void SetCustomFocusMinutes(int minutes) => SetCustomPhaseMinutes(minutes, isBreak: false);

        private void FocusModeSwitch_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && b.Tag is string tag)
            {
                bool toBreak = string.Equals(tag, "Break", StringComparison.OrdinalIgnoreCase);
                if (toBreak == _isBreakPhase && !_isTimerRunning) return;
                _pomodoroTimer?.Stop();
                _isTimerRunning = false;
                _isBreakPhase = toBreak;
                _timeRemaining = GetActivePhaseMinutes() * 60;
                _currentPhaseTotalSeconds = _timeRemaining;
                _formValidationPresenter?.ClearError(PomodoroFormErrorText);
                if (CustomFocusMinutesBox != null) CustomFocusMinutesBox.Text = GetActivePhaseMinutes().ToString();
                SyncFocusCountdownVisuals();
                UpdateCollapsedState();
            }
        }

        private void FocusPreset_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && b.Tag is string tagStr && int.TryParse(tagStr, out int mins))
            {
                SetCustomPhaseMinutes(mins, _isBreakPhase);
            }
        }

        private void AdjustFocusTime_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && b.Tag is string deltaStr && int.TryParse(deltaStr, out int delta))
            {
                if (_isTimerRunning)
                {
                    _timeRemaining = Math.Clamp(_timeRemaining + delta * 60, 60, 240 * 60);
                    _currentPhaseTotalSeconds = Math.Max(_currentPhaseTotalSeconds, _timeRemaining);
                    SyncFocusCountdownVisuals();
                    UpdateCollapsedState();
                }
                else
                {
                    SetCustomPhaseMinutes(GetActivePhaseMinutes() + delta, _isBreakPhase);
                }
            }
        }

        private void ApplyCustomFocusBoxInput(bool moveFocusOnError = true)
        {
            int maxMinutes = _isBreakPhase ? 60 : FormInputValidator.DefaultMaxPomodoroMinutes;
            ValidationResult validation = FormInputValidator.ValidatePomodoroMinutes(
                CustomFocusMinutesBox.Text,
                FormInputValidator.DefaultMinPomodoroMinutes,
                maxMinutes,
                fallbackMinutes: GetActivePhaseMinutes());

            if (!validation.IsValid)
            {
                _formValidationPresenter?.ShowError(
                    PomodoroFormErrorText,
                    validation,
                    CustomFocusMinutesBox,
                    moveFocus: moveFocusOnError);
                return;
            }

            _formValidationPresenter?.ClearError(PomodoroFormErrorText);
            SetCustomPhaseMinutes(int.Parse(validation.NormalizedValue, System.Globalization.CultureInfo.InvariantCulture), _isBreakPhase);
        }

        private void CustomFocusMinutesBox_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Enter)
            {
                e.Handled = true;
                ApplyCustomFocusBoxInput(moveFocusOnError: true);
            }
        }

        private void CustomFocusMinutesBox_LostFocus(object sender, RoutedEventArgs e)
        {
            ApplyCustomFocusBoxInput(moveFocusOnError: false);
        }

        private void CustomFocusMinutesBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            _formValidationPresenter?.ClearError(PomodoroFormErrorText);
        }

        private void StartTimer_Click(object sender, RoutedEventArgs e)
        {
            if (_isTimerRunning)
            {
                _pomodoroTimer.Stop();
                _isTimerRunning = false;
            }
            else
            {
                if (_timeRemaining <= 0)
                {
                    _timeRemaining = GetActivePhaseMinutes() * 60;
                    _currentPhaseTotalSeconds = _timeRemaining;
                }
                _pomodoroTimer.Start();
                _isTimerRunning = true;
            }
            SyncFocusCountdownVisuals();
            UpdateCollapsedState();
        }

        private void ResetTimer_Click(object sender, RoutedEventArgs e)
        {
            _pomodoroTimer.Stop();
            _isTimerRunning = false;
            _timeRemaining = GetActivePhaseMinutes() * 60;
            _currentPhaseTotalSeconds = _timeRemaining;
            SyncFocusCountdownVisuals();
            UpdateCollapsedState();
        }

        private void SkipTimer_Click(object sender, RoutedEventArgs e)
        {
            CompleteCurrentPomodoroPhase(notify: false);
        }

        private void PomodoroTimer_Tick(object sender, object e)
        {
            if (_timeRemaining > 0)
            {
                _timeRemaining--;
                SyncFocusCountdownVisuals();
                UpdateCollapsedState();
            }
            else
            {
                CompleteCurrentPomodoroPhase(notify: true);
            }
        }

        private void CompleteCurrentPomodoroPhase(bool notify)
        {
            _pomodoroTimer.Stop();
            _isTimerRunning = false;

            if (!_isBreakPhase)
            {
                _completedPomodoros = (_completedPomodoros % 4) + 1;
                UpdatePomodoroDotsUI();

                _isBreakPhase = true;
                _timeRemaining = _customBreakMinutes * 60;
                _currentPhaseTotalSeconds = _timeRemaining;

                if (notify)
                {
                    ShowNotificationBanner("FOCUS TIMER", "Focus session complete", $"Time for a {_customBreakMinutes}-minute break.", "\uE916", "Pomodoro");
                }
            }
            else
            {
                _isBreakPhase = false;
                _timeRemaining = _customFocusMinutes * 60;
                _currentPhaseTotalSeconds = _timeRemaining;

                if (notify)
                {
                    ShowNotificationBanner("FOCUS TIMER", "Break finished", $"Ready for your next {_customFocusMinutes}-minute session.", "\uE916", "Pomodoro");
                }
            }
            SyncFocusCountdownVisuals();
            UpdateCollapsedState();
        }

        private void UpdatePomodoroDotsUI()
        {
            if (PomoDot0 == null || PomoDot1 == null || PomoDot2 == null || PomoDot3 == null) return;
            Border[] dots = { PomoDot0, PomoDot1, PomoDot2, PomoDot3 };
            for (int i = 0; i < dots.Length; i++)
            {
                bool completed = i < _completedPomodoros;
                if (completed)
                {
                    dots[i].Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 245, 158, 11));
                    dots[i].BorderThickness = new Thickness(0);
                    var checkIcon = new FontIcon
                    {
                        Glyph = "\uE73E",
                        FontSize = 9,
                        Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 11, 12, 16)),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    AutomationHelper.SetDecorative(checkIcon);
                    dots[i].Child = checkIcon;
                }
                else
                {
                    dots[i].Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                    dots[i].BorderBrush = GetCachedBrush(IslandContrastTokens.PomodoroSessionRing);
                    dots[i].BorderThickness = new Thickness(1.5);
                    dots[i].Child = null;
                }
            }
        }

    }
}
