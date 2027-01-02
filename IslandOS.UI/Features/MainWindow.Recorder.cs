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
        // 10B. SCREEN RECORDER MODULE (PHASE 1: PILL CONTROLS, RNNOISE, CAMERA, COMMANDS)
        // ====================================================================
        private void InitializeScreenRecorder()
        {
            try
            {
                _recorderController = new ScreenRecorderController();
                _recorderTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
                _recorderTimer.Tick += RecorderTimer_Tick;

                var recController = _recorderController;
                _ = Task.Run(() => recController.StartCommandPipeServer(commandText =>
                    ScreenRecorderController.DispatchPipeCommandAsync(
                        action => DispatcherQueue != null && DispatcherQueue.TryEnqueue(() => action()),
                        () => ExecuteRecorderCommandAsync(commandText))));

                SyncRecorderToggleVisuals();
            }
            catch { }
        }

        private void HandleRecorderHotkey(int hotkeyId)
        {
            switch (hotkeyId)
            {
                case 2: // Ctrl+Shift+R
                    if (_isRecordingActive) RunUiAction(nameof(HandleRecorderHotkey), () => StopScreenRecordingAsync());
                    else RunUiAction(nameof(StartScreenRecordingAsync), StartScreenRecordingAsync);
                    break;
                case 3: // Ctrl+Shift+P
                    if (_isRecordingActive) ToggleRecorderPause();
                    break;
                case 4: // Ctrl+Shift+M
                    ToggleRecorderMic();
                    break;
                case 5: // Ctrl+Shift+N
                    ToggleRecorderNoiseCancellation();
                    break;
                case 6: // Ctrl+Shift+C
                    _ = ToggleRecorderCameraAsync();
                    break;
                case 7: // Ctrl+Shift+A
                    ToggleRecorderSystemAudio();
                    break;
            }
        }

        private void CancelCapturableWindowsRefresh()
        {
            _capturableWindowsRefreshVersion++;
            CancellationTokenSource cts = _capturableWindowsRefreshCts;
            _capturableWindowsRefreshCts = null;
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

        private async Task RefreshCapturableWindowsAsync()
        {
            var controller = _recorderController;
            if (controller == null || RecordWindowCombo == null || _isExiting) return;

            CancelCapturableWindowsRefresh();
            long refreshVersion = _capturableWindowsRefreshVersion;
            CancellationTokenSource cts = new CancellationTokenSource();
            _capturableWindowsRefreshCts = cts;
            CancellationToken cancellationToken = cts.Token;

            try
            {
                var windows = await controller.EnumerateCapturableWindowsAsync(_hwnd, cancellationToken) ?? new List<CapturableWindowInfo>();
                if (_isExiting ||
                    _recorderController == null ||
                    RecordWindowCombo == null ||
                    cancellationToken.IsCancellationRequested ||
                    refreshVersion != _capturableWindowsRefreshVersion ||
                    _recorderController.State.CaptureMode != RecorderCaptureMode.Window)
                {
                    return;
                }

                _capturableWindows = windows;
                RecordWindowCombo.ItemsSource = _capturableWindows;
                if (_capturableWindows.Count > 0)
                {
                    int existingIdx = _capturableWindows.FindIndex(w => w.Hwnd == _selectedCaptureHwnd);
                    RecordWindowCombo.SelectedIndex = existingIdx >= 0 ? existingIdx : 0;
                    _selectedCaptureHwnd = _capturableWindows[RecordWindowCombo.SelectedIndex].Hwnd;
                }
                else
                {
                    _selectedCaptureHwnd = IntPtr.Zero;
                }
            }
            catch (OperationCanceledException)
            {
                // Superseded by a newer refresh, capture mode switch, or window shutdown.
            }
            catch
            {
                // Ignore transient enumeration errors to keep the UI responsive.
            }
            finally
            {
                if (ReferenceEquals(_capturableWindowsRefreshCts, cts))
                {
                    _capturableWindowsRefreshCts = null;
                    cts.Dispose();
                }
            }
        }

        private async Task StartScreenRecordingAsync()
        {
            if (_recorderController == null || _isStartingRecording) return;

            if (!ScreenRecorderController.TryValidateStartPreconditions(_isRecordingActive, _isMicTestRunning, out string blockedReason))
            {
                _recorderController.State.StatusMessage = blockedReason;
                if (RecordStatusText != null) RecordStatusText.Text = blockedReason;
                return;
            }

            _isStartingRecording = true;
            try
            {
                IntPtr targetHwnd = IntPtr.Zero;
                if (_recorderController.State.CaptureMode == RecorderCaptureMode.Window)
                {
                    if (_selectedCaptureHwnd == IntPtr.Zero)
                    {
                        await RefreshCapturableWindowsAsync();
                    }

                    if (_isExiting || _recorderController == null || _isRecordingActive)
                    {
                        return;
                    }

                    if (_recorderController.State.CaptureMode == RecorderCaptureMode.Window)
                    {
                        if (_selectedCaptureHwnd == IntPtr.Zero)
                        {
                            if (RecordStatusText != null) RecordStatusText.Text = "No open window found — switched to Full Screen.";
                            _recorderController.State.CaptureMode = RecorderCaptureMode.FullScreen;
                        }
                        else
                        {
                            targetHwnd = _selectedCaptureHwnd;
                        }
                    }
                }

                // Hide IslandOS from the video capture so the compact Recording Pill stays usable on screen without appearing in the MP4.
                ScreenRecorderController.SetExcludeFromCapture(_hwnd, true);

                var (ok, outputPath, error) = _recorderController.StartRecording(targetHwnd, fps: 30);
                if (!ok)
                {
                    ScreenRecorderController.SetExcludeFromCapture(_hwnd, false);
                    if (RecordStatusText != null) RecordStatusText.Text = string.IsNullOrWhiteSpace(error) ? "Could not start recording." : error;
                    return;
                }

                _isRecordingActive = true;
                _hotkeyManager.SetRecordingSessionActive(true);
                RefreshHotkeySettingsUi();
                _recDotPulseOn = true;
                if (RecPillTimerText != null)
                {
                    RecPillTimerText.Text = "00:00";
                    AutomationProperties.SetName(RecPillTimerText, "Recording elapsed time 00:00");
                }

                bool startedByKeyboard = IsKeyboardFocusContext(RecordStartBtn);

                // Collapse dashboard into the compact Recording Controls Pill (pill will not expand while recording).
                if (_isExpanded)
                {
                    CollapseIsland(preserveFocusInRecordingPill: startedByKeyboard);
                }
                else if (startedByKeyboard && _focusCoordinator.IsIslandForeground(_hwnd))
                {
                    DispatcherQueue.TryEnqueue(() => FocusRecordingPillPrimaryControl(isKeyboardOverride: true));
                }

                UpdateWindowSwitcherVisibility(_isExpanded);
                SyncRecorderToggleVisuals();
                UpdateCollapsedState();
                _recorderTimer?.Start();
            }
            finally
            {
                _isStartingRecording = false;
            }
        }

        private void StopScreenRecording(string unexpectedNativeError = null)
        {
            RunUiAction(nameof(StopScreenRecording), () => StopScreenRecordingAsync(unexpectedNativeError));
        }

        private async Task StopScreenRecordingAsync(string unexpectedNativeError = null)
        {
            var controller = _recorderController;
            if (controller == null || !_isRecordingActive || _isStoppingRecording) return;

            bool pillHadFocus = IsFocusInsideRecordingPill();
            FocusState restoreFocusState = _focusCoordinator.ResolveFocusState(
                GetFocusedControlFocusState() == FocusState.Keyboard || _focusCoordinator.IsKeyboardInitiated);

            _isStoppingRecording = true;
            _hotkeyManager.SetRecordingSessionActive(false);
            _recorderTimer?.Stop();

            (bool ok, string outputPath, string error) stopResult;
            try
            {
                stopResult = await controller.StopRecordingAsync();
            }
            finally
            {
                _isRecordingActive = false;
                _isStoppingRecording = false;
            }

            if (_hardwareMonitorsDisposed)
            {
                TryClearRecordingCaptionAudio();
                return;
            }

            RefreshHotkeySettingsUi();
            var (ok, outputPath, error) = stopResult;

            // Close front camera bubble if it was open or starting for the recording
            _cameraOverlayCoordinator.InvalidateAndDispose();
            controller.State.CameraEnabled = false;

            ScreenRecorderController.SetExcludeFromCapture(_hwnd, false);

            UpdateWindowSwitcherVisibility(_isExpanded);
            SyncRecorderToggleVisuals();
            UpdateCollapsedState();

            bool startedCaptionGeneration = false;
            if (unexpectedNativeError != null)
            {
                string errText = !string.IsNullOrWhiteSpace(unexpectedNativeError)
                    ? unexpectedNativeError
                    : (!string.IsNullOrWhiteSpace(error) ? error : "Recording stopped unexpectedly.");
                if (RecordLastFileCard != null) RecordLastFileCard.Visibility = Visibility.Collapsed;
                if (RecordStatusText != null)
                {
                    RecordStatusText.Text = $"Recording error: {errText}";
                }
                ShowNotificationBanner("RECORDING ERROR", "Recording stopped unexpectedly", errText, "\uE783", "Record");
            }
            else if (ok && !string.IsNullOrWhiteSpace(outputPath) && File.Exists(outputPath))
            {
                bool generateCaptions = RecordingInteractionPolicy.ShouldGenerateCaptionsAfterStop(
                    _recorderController.State.HadCaptionAudioThisSession,
                    hasOutputFile: true,
                    unexpectedNativeError: null);
                if (RecordLastFileNameText != null) RecordLastFileNameText.Text = Path.GetFileName(outputPath);
                if (RecordLastFileCard != null) RecordLastFileCard.Visibility = Visibility.Visible;
                if (RecordStatusText != null) RecordStatusText.Text = generateCaptions
                    ? $"Saved MP4: {Path.GetFileName(outputPath)} — generating TinyASR .srt captions..."
                    : $"Saved MP4: {Path.GetFileName(outputPath)}";
                ShowNotificationBanner("RECORDING SAVED", Path.GetFileName(outputPath),
                    generateCaptions ? "Generating offline TinyASR captions (.srt)..." : "Saved to Videos\\IslandOS",
                    "\uE7C8", "Record");

                if (generateCaptions)
                {
                    startedCaptionGeneration = true;
                    _ = GenerateCaptionsForRecordingAsync(outputPath);
                }
            }
            else
            {
                if (RecordLastFileCard != null) RecordLastFileCard.Visibility = Visibility.Collapsed;
                if (RecordStatusText != null)
                {
                    RecordStatusText.Text = !ok
                        ? (!string.IsNullOrWhiteSpace(error) ? $"Recording error: {error}" : "Recording failed to save.")
                        : (string.IsNullOrWhiteSpace(error) ? "Recording stopped." : error);
                }
            }

            if (!startedCaptionGeneration)
            {
                TryClearRecordingCaptionAudio();
            }

            if (pillHadFocus)
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_isExpanded) return;
                    if (NotificationBanner?.Visibility == Visibility.Visible && NotificationBannerActionButton != null)
                    {
                        NotificationBannerActionButton.Focus(restoreFocusState);
                    }
                    else if (CollapsedContent?.Visibility == Visibility.Visible && !_isRecordingActive)
                    {
                        CollapsedExpandButton?.Focus(restoreFocusState);
                    }
                });
            }
        }

        private static void TryClearRecordingCaptionAudio()
        {
            try { NativeInterop.islandos_asr_clear_recording_caption_audio(); } catch { }
        }

        private async Task GenerateCaptionsForRecordingAsync(string mp4Path)
        {
            if (_tinyAsrService == null)
            {
                TryClearRecordingCaptionAudio();
                return;
            }
            try
            {
                var (ok, srtPath, msg) = await _tinyAsrService.GenerateRecordingCaptionsAsync(mp4Path);
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (RecordStatusText != null)
                    {
                        RecordStatusText.Text = ok
                            ? $"Captions saved: {Path.GetFileName(srtPath)}"
                            : $"Captions note: {msg}";
                    }
                    if (ok && !string.IsNullOrWhiteSpace(srtPath))
                    {
                        ShowNotificationBanner("CAPTIONS READY", Path.GetFileName(srtPath), "Offline TinyASR subtitles saved beside MP4", "\uED1E", "Record");
                    }
                });
            }
            catch (Exception ex)
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (RecordStatusText != null) RecordStatusText.Text = $"Caption error: {ex.Message}";
                });
            }
            finally
            {
                if (_tinyAsrService?.IsLoaded == true)
                {
                    TouchVoiceModelActivity();
                }
            }
        }

        private void SetRecordStatusText(string text, bool isError = false, bool announce = true)
        {
            if (RecordStatusText != null)
            {
                RecordStatusText.Text = text ?? string.Empty;
            }

            if (announce && !string.IsNullOrWhiteSpace(text))
            {
                if (isError)
                {
                    _accessibilityAnnouncer?.AnnounceAlert(text, "islandos-recorder-status");
                }
                else
                {
                    _accessibilityAnnouncer?.AnnounceStatus(text, "islandos-recorder-status");
                }
            }
        }

        private void ToggleRecorderPause()
        {
            if (_recorderController == null || !_isRecordingActive) return;
            bool nextPaused = !_recorderController.State.IsPaused;
            _recorderController.SetPaused(nextPaused);
            SyncRecorderToggleVisuals();
            _accessibilityAnnouncer?.AnnounceStatus(
                nextPaused ? "Recording paused" : "Recording resumed",
                "islandos-recorder-status",
                actionCompleted: true);
        }

        private void ToggleRecorderMic()
        {
            if (_recorderController == null) return;
            _recorderController.SetMicEnabled(!_recorderController.State.MicEnabled);
            SyncRecorderToggleVisuals();
        }

        private void ToggleRecorderNoiseCancellation()
        {
            if (_recorderController == null) return;
            _recorderController.SetNoiseCancellationEnabled(!_recorderController.State.NoiseCancellationEnabled);
            SyncRecorderToggleVisuals();
        }

        private void ToggleRecorderSystemAudio()
        {
            if (_recorderController == null) return;
            _recorderController.SetSystemAudioEnabled(!_recorderController.State.SystemAudioEnabled);
            SyncRecorderToggleVisuals();
        }

        private void ToggleRecorderCaptions()
        {
            if (_recorderController == null) return;
            bool next = !_recorderController.State.CaptionsEnabled;
            _recorderController.SetCaptionsEnabled(next);
            SyncRecorderToggleVisuals();
            if (RecordStatusText != null)
            {
                SetRecordStatusText(next
                    ? "Captions (CC) ON — TinyASR will save .srt subtitles beside your MP4."
                    : "Captions (CC) OFF.");
            }
        }

        private async Task<string> SetRecorderCameraAsync(bool enable)
        {
            if (_recorderController == null) return "Recorder unavailable.";

            var result = await _cameraOverlayCoordinator.SetEnabledAsync(
                enable,
                () => new CameraOverlayWindow());

            if (result.WasSuperseded)
            {
                return _recorderController.State.CameraEnabled ? "Camera ON" : "Camera OFF";
            }

            _recorderController.State.CameraEnabled = result.Enabled;
            if (!result.Ok && !string.IsNullOrWhiteSpace(result.Message) && RecordStatusText != null)
            {
                RecordStatusText.Text = result.Message;
            }

            SyncRecorderToggleVisuals();
            return result.Message;
        }

        private Task<string> ToggleRecorderCameraAsync()
        {
            bool next = !(_recorderController?.State.CameraEnabled ?? false);
            return SetRecorderCameraAsync(next);
        }

        private void RecorderTimer_Tick(object sender, object e)
        {
            if (!_isRecordingActive || _recorderController == null)
            {
                _recorderTimer?.Stop();
                return;
            }

            var (nativeRecording, nativeError) = _recorderController.PollNativeStatus();
            if (!nativeRecording)
            {
                _recorderTimer?.Stop();
                StopScreenRecording(unexpectedNativeError: nativeError ?? "");
                return;
            }

            var elapsed = _recorderController.RefreshElapsed();
            RecordingPillCueVisual recCue = SemanticCuePolicy.ResolveRecordingCue(elapsed, _recorderController.State.IsPaused);
            if (RecPillTimerText != null)
            {
                RecPillTimerText.Text = recCue.TimerText;
                AutomationProperties.SetName(RecPillTimerText, recCue.AccessibleTimerName);
            }

            if (RecPillStatusIcon != null)
            {
                if (!string.Equals(RecPillStatusIcon.Glyph, recCue.Glyph, StringComparison.Ordinal))
                {
                    KineticIconAnimator.PlayGlyphCrossfadeSwap(RecPillStatusIcon, recCue.Glyph);
                }

                if (_recorderController.State.IsPaused)
                {
                    RecPillStatusIcon.Foreground = GetCachedBrush(255, 245, 158, 11); // Amber when paused
                    RecPillStatusIcon.Opacity = 1.0;
                }
                else
                {
                    RecPillStatusIcon.Foreground = GetCachedBrush(255, 239, 68, 68);
                    if (KineticIconAnimator.IsAnimationsEnabled())
                    {
                        _recDotPulseOn = !_recDotPulseOn;
                        RecPillStatusIcon.Opacity = _recDotPulseOn ? 1.0 : 0.45;
                    }
                    else
                    {
                        RecPillStatusIcon.Opacity = 1.0;
                    }
                }
            }
        }

        private void SyncRecorderToggleVisuals()
        {
            if (_recorderController == null) return;
            var s = _recorderController.State;
            bool wasInitialized = _recorderVisualsInitialized;

            string pauseShortcut = _hotkeyManager.GetActiveShortcutDisplay(HotkeyAction.RecordPauseResume);
            string micShortcut = _hotkeyManager.GetActiveShortcutDisplay(HotkeyAction.RecordToggleMic);
            string ncShortcut = _hotkeyManager.GetActiveShortcutDisplay(HotkeyAction.RecordToggleNoiseCancellation);
            string sysAudioShortcut = _hotkeyManager.GetActiveShortcutDisplay(HotkeyAction.RecordToggleSystemAudio);
            string camShortcut = _hotkeyManager.GetActiveShortcutDisplay(HotkeyAction.RecordToggleCamera);

            // Pause button on Recording Pill
            if (RecPillPauseBtn != null)
            {
                RecPillPauseBtn.IsChecked = s.IsPaused;
                RecPillPauseBtn.GlyphForeground = s.IsPaused
                    ? GetCachedBrush(255, 251, 191, 36)
                    : GetCachedBrush(255, 255, 255, 255);
                AutomationHelper.UpdateRecorderPauseButton(RecPillPauseBtn, s.IsPaused, pauseShortcut);
            }

            // Mic (Pill + Panel)
            if (RecPillMicBtn != null)
            {
                RecPillMicBtn.IsChecked = s.MicEnabled;
                RecPillMicBtn.Background = s.MicEnabled ? GetCachedBrush(0x26, 0x10, 0xB9, 0x81) : GetCachedBrush(0x26, 0xEF, 0x44, 0x44);
                RecPillMicBtn.GlyphForeground = s.MicEnabled ? GetCachedBrush(255, 52, 211, 153) : GetCachedBrush(255, 248, 113, 113);
                AutomationHelper.UpdateRecorderMicButton(RecPillMicBtn, s.MicEnabled, micShortcut);
            }
            if (RecPillMicMeter != null)
            {
                RecPillMicMeter.Visibility = s.MicEnabled ? Visibility.Visible : Visibility.Collapsed;
            }
            if (RecordOptMicGroup != null)
            {
                RecordOptMicGroup.Background = s.MicEnabled ? GetCachedBrush(0x22, 0x10, 0xB9, 0x81) : GetCachedBrush(0xFF, 0x18, 0x1A, 0x1F);
                RecordOptMicGroup.BorderBrush = GetCachedBrush(0, 0, 0, 0);
            }
            if (RecordOptMicBtn != null)
            {
                RecordOptMicBtn.IsChecked = s.MicEnabled;
                AutomationHelper.UpdateRecorderMicButton(RecordOptMicBtn, s.MicEnabled, micShortcut);
            }
            if (RecordOptMicIcon != null)
            {
                string nextMicGlyph = s.MicEnabled ? "\uE720" : "\uEC54";
                if (KineticIconPolicy.ShouldAnimateStateChange(wasInitialized, _lastRecMicEnabled, s.MicEnabled, RecordOptMicIcon.IsLoaded, animationsEnabled: true))
                {
                    KineticIconAnimator.PlayGlyphCrossfadeSwap(RecordOptMicIcon, nextMicGlyph);
                    KineticIconAnimator.PlayRotationNudge(RecordOptMicIcon, s.MicEnabled ? 10.0f : -10.0f);
                }
                else
                {
                    RecordOptMicIcon.Glyph = nextMicGlyph;
                }
                RecordOptMicIcon.Foreground = s.MicEnabled ? GetCachedBrush(255, 52, 211, 153) : GetCachedBrush(255, 142, 149, 162);
            }

            // Noise Cancellation (Pill + Panel)
            if (RecPillNcBtn != null)
            {
                RecPillNcBtn.IsChecked = s.NoiseCancellationEnabled;
                RecPillNcBtn.Background = s.NoiseCancellationEnabled ? GetCachedBrush(0x26, 0x06, 0xB6, 0xD4) : GetCachedBrush(0x1F, 0xFF, 0xFF, 0xFF);
                RecPillNcBtn.GlyphForeground = s.NoiseCancellationEnabled ? GetCachedBrush(255, 34, 211, 238) : GetCachedBrush(255, 148, 163, 184);
                AutomationHelper.UpdateRecorderNoiseCancellationButton(RecPillNcBtn, s.NoiseCancellationEnabled, ncShortcut);
            }
            if (RecordOptNcBtn != null && RecordOptNcIcon != null && RecordOptNcText != null)
            {
                RecordOptNcBtn.IsChecked = s.NoiseCancellationEnabled;
                RecordOptNcBtn.Background = s.NoiseCancellationEnabled ? GetCachedBrush(0x22, 0x06, 0xB6, 0xD4) : GetCachedBrush(0xFF, 0x18, 0x1A, 0x1F);
                RecordOptNcBtn.BorderBrush = GetCachedBrush(0, 0, 0, 0);
                RecordOptNcIcon.Foreground = s.NoiseCancellationEnabled ? GetCachedBrush(255, 34, 211, 238) : GetCachedBrush(255, 142, 149, 162);
                if (KineticIconPolicy.ShouldAnimateStateChange(wasInitialized, _lastRecNcEnabled, s.NoiseCancellationEnabled, RecordOptNcIcon.IsLoaded, animationsEnabled: true))
                {
                    KineticIconAnimator.PlayScaleSpringPop(RecordOptNcIcon);
                }
                RecordOptNcText.Text = "NC";
                RecordOptNcText.Foreground = s.NoiseCancellationEnabled ? GetCachedBrush(255, 244, 244, 246) : GetCachedBrush(255, 142, 149, 162);
                AutomationHelper.UpdateRecorderNoiseCancellationButton(RecordOptNcBtn, s.NoiseCancellationEnabled, ncShortcut);
            }

            // System Audio (Pill + Panel)
            if (RecPillSysAudioBtn != null)
            {
                RecPillSysAudioBtn.IsChecked = s.SystemAudioEnabled;
                RecPillSysAudioBtn.Background = s.SystemAudioEnabled ? GetCachedBrush(0x26, 0x38, 0xBD, 0xF8) : GetCachedBrush(0x1F, 0xFF, 0xFF, 0xFF);
                RecPillSysAudioBtn.GlyphForeground = s.SystemAudioEnabled ? GetCachedBrush(255, 56, 189, 248) : GetCachedBrush(255, 148, 163, 184);
                AutomationHelper.UpdateRecorderSystemAudioButton(RecPillSysAudioBtn, s.SystemAudioEnabled, sysAudioShortcut);
            }
            if (RecordOptSysAudioBtn != null && RecordOptSysAudioIcon != null)
            {
                RecordOptSysAudioBtn.IsChecked = s.SystemAudioEnabled;
                RecordOptSysAudioBtn.Background = s.SystemAudioEnabled ? GetCachedBrush(0x22, 0x38, 0xBD, 0xF8) : GetCachedBrush(0xFF, 0x18, 0x1A, 0x1F);
                RecordOptSysAudioBtn.BorderBrush = GetCachedBrush(0, 0, 0, 0);
                string nextSysAudioGlyph = s.SystemAudioEnabled ? "\uE767" : "\uE74F";
                if (KineticIconPolicy.ShouldAnimateStateChange(wasInitialized, _lastRecSysAudioEnabled, s.SystemAudioEnabled, RecordOptSysAudioIcon.IsLoaded, animationsEnabled: true))
                {
                    KineticIconAnimator.PlayGlyphCrossfadeSwap(RecordOptSysAudioIcon, nextSysAudioGlyph);
                }
                else
                {
                    RecordOptSysAudioIcon.Glyph = nextSysAudioGlyph;
                }
                RecordOptSysAudioIcon.Foreground = s.SystemAudioEnabled ? GetCachedBrush(255, 56, 189, 248) : GetCachedBrush(255, 142, 149, 162);
                AutomationHelper.UpdateRecorderSystemAudioButton(RecordOptSysAudioBtn, s.SystemAudioEnabled, sysAudioShortcut);
            }

            // Camera (Pill + Panel)
            if (RecPillCamBtn != null)
            {
                RecPillCamBtn.IsChecked = s.CameraEnabled;
                RecPillCamBtn.Background = s.CameraEnabled ? GetCachedBrush(0x26, 0xEC, 0x48, 0x99) : GetCachedBrush(0x1F, 0xFF, 0xFF, 0xFF);
                RecPillCamBtn.GlyphForeground = s.CameraEnabled ? GetCachedBrush(255, 244, 114, 182) : GetCachedBrush(255, 148, 163, 184);
                AutomationHelper.UpdateRecorderCameraButton(RecPillCamBtn, s.CameraEnabled, camShortcut);
            }
            if (RecordOptCamBtn != null && RecordOptCamIcon != null)
            {
                RecordOptCamBtn.IsChecked = s.CameraEnabled;
                RecordOptCamBtn.Background = s.CameraEnabled ? GetCachedBrush(0x22, 0xEC, 0x48, 0x99) : GetCachedBrush(0xFF, 0x18, 0x1A, 0x1F);
                RecordOptCamBtn.BorderBrush = GetCachedBrush(0, 0, 0, 0);
                RecordOptCamIcon.Foreground = s.CameraEnabled ? GetCachedBrush(255, 244, 114, 182) : GetCachedBrush(255, 142, 149, 162);
                if (KineticIconPolicy.ShouldAnimateStateChange(wasInitialized, _lastRecCamEnabled, s.CameraEnabled, RecordOptCamIcon.IsLoaded, animationsEnabled: true))
                {
                    KineticIconAnimator.PlayScaleSpringPop(RecordOptCamIcon);
                }
                AutomationHelper.UpdateRecorderCameraButton(RecordOptCamBtn, s.CameraEnabled, camShortcut);
            }
            if (CameraPositionNudgeRow != null)
            {
                bool showCameraNudge = s.CameraEnabled && _cameraOverlay != null && _cameraOverlay.IsOpen;
                var nextVisibility = showCameraNudge ? Visibility.Visible : Visibility.Collapsed;
                if (CameraPositionNudgeRow.Visibility != nextVisibility)
                {
                    CameraPositionNudgeRow.Visibility = nextVisibility;
                    if (_isExpanded && _activeTab == "Record")
                    {
                        RecalculateTargetSize();
                    }
                }
            }

            // Captions (CC) via Telegram TinyASR (Pill + Panel)
            if (RecPillCcBtn != null)
            {
                RecPillCcBtn.IsChecked = s.CaptionsEnabled;
                RecPillCcBtn.Background = s.CaptionsEnabled ? GetCachedBrush(0x26, 0x22, 0xD3, 0xEE) : GetCachedBrush(0x1F, 0xFF, 0xFF, 0xFF);
                RecPillCcBtn.GlyphForeground = s.CaptionsEnabled ? GetCachedBrush(255, 103, 232, 249) : GetCachedBrush(255, 148, 163, 184);
                AutomationHelper.UpdateRecorderCaptionsButton(RecPillCcBtn, s.CaptionsEnabled);
            }
            if (RecordOptCcBtn != null && RecordOptCcIcon != null)
            {
                RecordOptCcBtn.IsChecked = s.CaptionsEnabled;
                RecordOptCcBtn.Background = s.CaptionsEnabled ? GetCachedBrush(0x22, 0x22, 0xD3, 0xEE) : GetCachedBrush(0xFF, 0x18, 0x1A, 0x1F);
                RecordOptCcBtn.BorderBrush = GetCachedBrush(0, 0, 0, 0);
                RecordOptCcIcon.Foreground = s.CaptionsEnabled ? GetCachedBrush(255, 103, 232, 249) : GetCachedBrush(255, 142, 149, 162);
                if (KineticIconPolicy.ShouldAnimateStateChange(wasInitialized, _lastRecCcEnabled, s.CaptionsEnabled, RecordOptCcIcon.IsLoaded, animationsEnabled: true))
                {
                    KineticIconAnimator.PlayScaleSpringPop(RecordOptCcIcon);
                }
                AutomationHelper.UpdateRecorderCaptionsButton(RecordOptCcBtn, s.CaptionsEnabled);
            }

            _recorderVisualsInitialized = true;
            _lastRecMicEnabled = s.MicEnabled;
            _lastRecNcEnabled = s.NoiseCancellationEnabled;
            _lastRecSysAudioEnabled = s.SystemAudioEnabled;
            _lastRecCamEnabled = s.CameraEnabled;
            _lastRecCcEnabled = s.CaptionsEnabled;

            // Audio Mode Dropdown Checkmarks (Both / System Only / Mic Only / Silent)
            var audioMode = _recorderController.GetCurrentAudioMode();
            if (RecordAudioMenuBoth != null) RecordAudioMenuBoth.IsChecked = audioMode == RecorderAudioMode.Both;
            if (RecordAudioMenuSysOnly != null) RecordAudioMenuSysOnly.IsChecked = audioMode == RecorderAudioMode.SystemOnly;
            if (RecordAudioMenuMicOnly != null) RecordAudioMenuMicOnly.IsChecked = audioMode == RecorderAudioMode.MicOnly;
            if (RecordAudioMenuSilent != null) RecordAudioMenuSilent.IsChecked = audioMode == RecorderAudioMode.Silent;
        }

        private void NudgeCameraPosition_Click(object sender, RoutedEventArgs e)
        {
            if (_cameraOverlay == null || !_cameraOverlay.IsOpen) return;
            if (sender is Button btn && btn.Tag is string tag)
            {
                var parts = tag.Split(',');
                if (parts.Length == 2 &&
                    int.TryParse(parts[0], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int dx) &&
                    int.TryParse(parts[1], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int dy))
                {
                    _cameraOverlay.NudgePosition(dx, dy);
                }
            }
        }

        private void ResetCameraPosition_Click(object sender, RoutedEventArgs e)
        {
            if (_cameraOverlay == null || !_cameraOverlay.IsOpen) return;
            _cameraOverlay.ResetPosition();
        }

        private bool _isMicTestRunning;

        private void RecordAudioMode_Click(object sender, RoutedEventArgs e)
        {
            if (_recorderController == null) return;
            if (sender is Button btn && btn.Tag is string tag &&
                Enum.TryParse<RecorderAudioMode>(tag, ignoreCase: true, out var mode))
            {
                _recorderController.SetAudioMode(mode);
                SyncRecorderToggleVisuals();
                if (RecordStatusText != null)
                {
                    RecordStatusText.Text = FormatAudioModeStatus(mode);
                }
            }
        }

        private static string FormatAudioModeStatus(RecorderAudioMode mode) => mode switch
        {
            RecorderAudioMode.Both => "Audio: System Sound + Mic (Both)",
            RecorderAudioMode.SystemOnly => "Audio: System Sound Only (no outside/mic sound)",
            RecorderAudioMode.MicOnly => "Audio: Mic Only (no PC system sound)",
            RecorderAudioMode.Silent => "Audio: Silent (no sound)",
            _ => "Audio updated."
        };

        private void RecordTestNc_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(RecordTestNc_Click), () => RunMicNoiseTestFromUiAsync());
        }

        private async Task<string> RunMicNoiseTestFromUiAsync()
        {
            if (_recorderController == null) return "Recorder not initialized.";
            if (_isRecordingActive)
            {
                string msg = "Stop recording before running the 4-second mic test.";
                if (RecordStatusText != null) RecordStatusText.Text = msg;
                return msg;
            }
            if (_isMicTestRunning) return "Mic test already running...";

            _isMicTestRunning = true;
            bool ncOn = _recorderController.State.NoiseCancellationEnabled;
            string modeLabel = ncOn ? "NC ON" : "NC OFF";
            bool restoreNcButtonKeyboardFocus = RecordTestNcBtn != null &&
                (RecordTestNcBtn.FocusState == FocusState.Keyboard ||
                 (_focusCoordinator.IsKeyboardInitiated && IsFocusInsideElement(RecordTestNcBtn)));
            try
            {
                try { PlaySoundFile(null, IntPtr.Zero, 0); } catch { }

                // Stage 1: Recording (4s) with live animated mic bars + countdown
                _isMicTestRecording = true;
                _micTestDeadlineUtc = DateTime.UtcNow.AddMilliseconds(4000);
                if (RecordTestNcBtn != null)
                {
                    RecordTestNcBtn.IsEnabled = false;
                    RecordTestNcBtn.Content = "Recording...";
                }
                _micTestBannerDismissTimer?.Stop();
                if (RecordMicTestBanner != null)
                {
                    ResetContentVisualImmediate(RecordMicTestBanner, 1.0f, 0.0f);
                    RecordMicTestBanner.Visibility = Visibility.Visible;
                }
                if (RecordMicWaveBars != null) RecordMicWaveBars.Visibility = Visibility.Visible;
                if (RecordOpenMicSettingsBtn != null) RecordOpenMicSettingsBtn.Visibility = Visibility.Collapsed;
                if (RecordMicTestDot != null)
                {
                    RecordMicTestDot.Glyph = SemanticCuePolicy.MicOnGlyph;
                    RecordMicTestDot.Foreground = GetCachedBrush(255, 239, 68, 68);
                }
                if (RecordMicTestStageText != null) RecordMicTestStageText.Text = $"Recording ({modeLabel}) — 4.0s left, speak now...";
                if (RecordStatusText != null) RecordStatusText.Text = $"Recording 4s mic test ({modeLabel}) — speak now...";
                RecalculateTargetSize();
                SyncVoiceAndTopLineTimers();

                var result = await _recorderController.RunMicNoiseTestAsync(4000);
                _isMicTestRecording = false;
                SyncVoiceAndTopLineTimers();

                if (!result.Ok)
                {
                    if (RecordMicTestDot != null)
                    {
                        RecordMicTestDot.Glyph = SemanticCuePolicy.WarningGlyph;
                        RecordMicTestDot.Foreground = GetCachedBrush(255, 245, 158, 11);
                    }
                    if (RecordMicWaveBars != null) RecordMicWaveBars.Visibility = Visibility.Collapsed;
                    if (RecordMicTestStageText != null) RecordMicTestStageText.Text = result.Error;
                    if (RecordOpenMicSettingsBtn != null) RecordOpenMicSettingsBtn.Visibility = Visibility.Visible;
                    if (RecordStatusText != null) RecordStatusText.Text = result.Error;
                    ScheduleMicTestBannerDismiss(4500);
                    return result.Error;
                }

                float peak = 0f;
                try { peak = NativeInterop.islandos_recorder_get_last_test_peak(); } catch { }
                int peakPct = (int)Math.Round(Math.Clamp(peak, 0f, 1f) * 100f);

                // Stage 2: Playing back synchronously on background thread via Win32 PlaySoundW
                if (RecordTestNcBtn != null) RecordTestNcBtn.Content = "Playing...";
                if (RecordMicTestDot != null)
                {
                    RecordMicTestDot.Glyph = "\uF5B0";
                    RecordMicTestDot.Foreground = GetCachedBrush(255, 16, 185, 129);
                }
                if (RecordMicWaveBars != null) RecordMicWaveBars.Visibility = Visibility.Collapsed;
                if (RecordMicTestStageText != null) RecordMicTestStageText.Text = $"Playing back ({modeLabel} • Peak {peakPct}%)...";
                if (RecordStatusText != null) RecordStatusText.Text = $"Playing back 4s test ({modeLabel})...";

                bool played = await Task.Run(() =>
                {
                    try { return PlaySoundFile(result.WavPath, IntPtr.Zero, SND_FILENAME | SND_SYNC); }
                    catch { return false; }
                });

                // Stage 3: Finished — report exact peak or warn if mic captured 0% silence
                if (peak < 0.01f)
                {
                    string diag = NativeInterop.GetLastMicDiagnostic();
                    bool activeMicMuted = _cachedMicDevices.Any(d =>
                        (!string.IsNullOrEmpty(_selectedMicDeviceId)
                            ? string.Equals(d.Id, _selectedMicDeviceId, StringComparison.OrdinalIgnoreCase)
                            : d.IsDefault) && d.IsMuted);
                    string muteHint = activeMicMuted
                        ? " Selected microphone is muted in Windows."
                        : " Try switching Microphone above or check Windows Mic Privacy.";
                    string warn = string.IsNullOrWhiteSpace(diag)
                        ? $"No mic sound detected (0%).{muteHint}"
                        : $"No mic sound (0%).{muteHint} [{diag}]";
                    if (RecordMicTestDot != null)
                    {
                        RecordMicTestDot.Glyph = SemanticCuePolicy.WarningGlyph;
                        RecordMicTestDot.Foreground = GetCachedBrush(255, 245, 158, 11);
                    }
                    if (RecordMicTestStageText != null) RecordMicTestStageText.Text = string.IsNullOrWhiteSpace(diag)
                        ? "No mic audio detected (0%)"
                        : $"0% audio · {diag}";
                    if (RecordOpenMicSettingsBtn != null) RecordOpenMicSettingsBtn.Visibility = Visibility.Visible;
                    if (RecordStatusText != null) RecordStatusText.Text = warn;
                    ScheduleMicTestBannerDismiss(4500);
                    return warn;
                }

                string doneMsg = played
                    ? $"Finished playing ({modeLabel} • Peak {peakPct}%). Toggle NC to compare."
                    : $"Recorded ({modeLabel} • Peak {peakPct}%), playback failed.";
                if (RecordMicTestDot != null)
                {
                    RecordMicTestDot.Glyph = SemanticCuePolicy.CheckMarkGlyph;
                    RecordMicTestDot.Foreground = GetCachedBrush(255, 52, 211, 153);
                }
                if (RecordMicTestStageText != null) RecordMicTestStageText.Text = played
                    ? $"Finished playing • Peak {peakPct}% ({modeLabel})"
                    : $"Recorded (Peak {peakPct}%) — playback unavailable";
                if (RecordStatusText != null) RecordStatusText.Text = doneMsg;
                ScheduleMicTestBannerDismiss(2600);
                return doneMsg;
            }
            finally
            {
                _isMicTestRecording = false;
                _isMicTestRunning = false;
                SyncVoiceAndTopLineTimers();
                if (RecordTestNcBtn != null)
                {
                    RecordTestNcBtn.Content = "Test NC";
                    RecordTestNcBtn.IsEnabled = true;
                    if (restoreNcButtonKeyboardFocus && _isExpanded && RecordPanel?.Visibility == Visibility.Visible)
                    {
                        RecordTestNcBtn.Focus(FocusState.Keyboard);
                    }
                }
            }
        }

        private void ScheduleMicTestBannerDismiss(int delayMs)
        {
            if (RecordMicTestBanner == null) return;
            if (_micTestBannerDismissTimer == null)
            {
                _micTestBannerDismissTimer = new DispatcherTimer();
                _micTestBannerDismissTimer.Tick += (_, _) =>
                {
                    _micTestBannerDismissTimer.Stop();
                    if (_isMicTestRunning || RecordMicTestBanner == null || RecordMicTestBanner.Visibility != Visibility.Visible) return;
                    int fadeVer = _contentTransitionVersion;
                    AnimateContentFade(
                        RecordMicTestBanner,
                        show: false,
                        wasVisible: true,
                        durationMs: 150,
                        delayMs: 0,
                        coldStartOffsetY: 0,
                        transitionVersion: fadeVer,
                        onCompleted: () =>
                        {
                            if (!_isMicTestRunning && RecordMicTestBanner != null)
                            {
                                RecordMicTestBanner.Visibility = Visibility.Collapsed;
                                if (_isExpanded && RecordPanel?.Visibility == Visibility.Visible)
                                {
                                    RecalculateTargetSize();
                                }
                            }
                        });
                };
            }
            _micTestBannerDismissTimer.Stop();
            _micTestBannerDismissTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(500, delayMs));
            _micTestBannerDismissTimer.Start();
        }

        private void OpenMicPrivacySettings_Click(object sender, RoutedEventArgs e)
        {
            ProcessLauncher.TryStartShell("ms-settings:privacy-microphone");
        }

        private async Task<string> ExecuteRecorderCommandAsync(string input)
        {
            var cmd = ScreenRecorderCommandParser.Parse(input);
            if (!cmd.IsValid)
            {
                if (RecordStatusText != null) RecordStatusText.Text = cmd.ErrorMessage;
                return cmd.ErrorMessage;
            }

            if (_recorderController == null) return "Recorder not initialized.";

            string feedback;
            switch (cmd.Action)
            {
                case RecorderCommandAction.Start:
                    if (cmd.CaptureMode.HasValue)
                    {
                        SetRecorderCaptureMode(cmd.CaptureMode.Value);
                    }
                    await StartScreenRecordingAsync();
                    feedback = _isRecordingActive ? "Recording started." : _recorderController.State.StatusMessage;
                    break;

                case RecorderCommandAction.Stop:
                    await StopScreenRecordingAsync();
                    feedback = _recorderController?.State.StatusMessage ?? "Recording stopped.";
                    break;

                case RecorderCommandAction.ToggleStartStop:
                    if (_isRecordingActive) await StopScreenRecordingAsync();
                    else await StartScreenRecordingAsync();
                    feedback = _isRecordingActive ? "Recording started." : (_recorderController?.State.StatusMessage ?? "Recording stopped.");
                    break;

                case RecorderCommandAction.Pause:
                    if (_isRecordingActive) _recorderController.SetPaused(true);
                    SyncRecorderToggleVisuals();
                    feedback = _isRecordingActive ? "Recording paused." : "Not currently recording.";
                    break;

                case RecorderCommandAction.Resume:
                    if (_isRecordingActive) _recorderController.SetPaused(false);
                    SyncRecorderToggleVisuals();
                    feedback = _isRecordingActive ? "Recording resumed." : "Not currently recording.";
                    break;

                case RecorderCommandAction.TogglePause:
                    ToggleRecorderPause();
                    feedback = _isRecordingActive
                        ? (_recorderController.State.IsPaused ? "Recording paused." : "Recording resumed.")
                        : "Not currently recording.";
                    break;

                case RecorderCommandAction.SetMic:
                    _recorderController.SetMicEnabled(cmd.BoolValue ?? true);
                    SyncRecorderToggleVisuals();
                    feedback = _recorderController.State.MicEnabled ? "Mic ON" : "Mic OFF";
                    break;

                case RecorderCommandAction.ToggleMic:
                    ToggleRecorderMic();
                    feedback = _recorderController.State.MicEnabled ? "Mic ON" : "Mic OFF";
                    break;

                case RecorderCommandAction.SetNoiseCancellation:
                    _recorderController.SetNoiseCancellationEnabled(cmd.BoolValue ?? true);
                    SyncRecorderToggleVisuals();
                    feedback = _recorderController.State.NoiseCancellationEnabled ? "Noise Cancellation ON" : "Noise Cancellation OFF";
                    break;

                case RecorderCommandAction.ToggleNoiseCancellation:
                    ToggleRecorderNoiseCancellation();
                    feedback = _recorderController.State.NoiseCancellationEnabled ? "Noise Cancellation ON" : "Noise Cancellation OFF";
                    break;

                case RecorderCommandAction.SetSystemAudio:
                    _recorderController.SetSystemAudioEnabled(cmd.BoolValue ?? true);
                    SyncRecorderToggleVisuals();
                    feedback = _recorderController.State.SystemAudioEnabled ? "System Audio ON" : "System Audio OFF";
                    break;

                case RecorderCommandAction.ToggleSystemAudio:
                    ToggleRecorderSystemAudio();
                    feedback = _recorderController.State.SystemAudioEnabled ? "System Audio ON" : "System Audio OFF";
                    break;

                case RecorderCommandAction.SetAudioMode:
                {
                    var mode = cmd.AudioMode ?? RecorderAudioMode.Both;
                    _recorderController.SetAudioMode(mode);
                    SyncRecorderToggleVisuals();
                    feedback = FormatAudioModeStatus(mode);
                    break;
                }

                case RecorderCommandAction.TestMic:
                    feedback = await RunMicNoiseTestFromUiAsync();
                    break;

                case RecorderCommandAction.SetCamera:
                    feedback = await SetRecorderCameraAsync(cmd.BoolValue ?? true);
                    break;

                case RecorderCommandAction.ToggleCamera:
                    feedback = await ToggleRecorderCameraAsync();
                    break;

                case RecorderCommandAction.SetCaptions:
                    _recorderController.SetCaptionsEnabled(cmd.BoolValue ?? true);
                    SyncRecorderToggleVisuals();
                    feedback = _recorderController.State.CaptionsEnabled ? "Captions (CC) ON" : "Captions (CC) OFF";
                    break;

                case RecorderCommandAction.ToggleCaptions:
                    ToggleRecorderCaptions();
                    feedback = _recorderController.State.CaptionsEnabled ? "Captions (CC) ON" : "Captions (CC) OFF";
                    break;

                case RecorderCommandAction.OpenFolder:
                    OpenRecordingsFolder();
                    feedback = "Opened Videos\\IslandOS.";
                    break;

                case RecorderCommandAction.Status:
                {
                    var st = _recorderController.State;
                    feedback = st.IsRecording
                        ? $"Recording ({ScreenRecorderPathHelper.FormatDuration(st.Elapsed)}) | Paused={st.IsPaused} | Mic={st.MicEnabled} | NC={st.NoiseCancellationEnabled} | Audio={st.SystemAudioEnabled} | Cam={st.CameraEnabled} | CC={st.CaptionsEnabled}"
                        : $"Idle | Mic={st.MicEnabled} | NC={st.NoiseCancellationEnabled} | Audio={st.SystemAudioEnabled} | Cam={st.CameraEnabled} | CC={st.CaptionsEnabled}";
                    break;
                }

                case RecorderCommandAction.Help:
                    feedback = "Commands: start [screen|window], stop, pause, resume, both, system only, mic only, silent, nc on/off, test nc, cam on/off, cc on/off, folder, status";
                    break;

                default:
                    feedback = "Unknown command.";
                    break;
            }

            if (RecordStatusText != null) RecordStatusText.Text = feedback;
            return feedback;
        }

        private void SetRecorderCaptureMode(RecorderCaptureMode mode)
        {
            if (_recorderController == null) return;
            _recorderController.State.CaptureMode = mode;
            bool isWindow = mode == RecorderCaptureMode.Window;

            if (RecordModeMenuScreen != null) RecordModeMenuScreen.IsChecked = !isWindow;
            if (RecordModeMenuWindow != null) RecordModeMenuWindow.IsChecked = isWindow;
            if (RecordWindowPickerRow != null) RecordWindowPickerRow.Visibility = isWindow ? Visibility.Visible : Visibility.Collapsed;
            if (RecordStartBtn != null)
            {
                string recordShortcut = _hotkeyManager.GetActiveShortcutDisplay(HotkeyAction.RecordStartStop);
                ToolTipService.SetToolTip(
                    RecordStartBtn,
                    AccessibleStateFormatter.FormatLabelWithShortcut(isWindow ? "Record window" : "Record screen", recordShortcut));
            }

            if (isWindow)
            {
                RunUiAction(nameof(RefreshCapturableWindowsAsync), RefreshCapturableWindowsAsync);
            }
            else
            {
                CancelCapturableWindowsRefresh();
            }
        }

        private void OpenRecordingsFolder()
        {
            try
            {
                string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "IslandOS");
                Directory.CreateDirectory(folder);
                ProcessLauncher.TryStartShell(folder);
            }
            catch { }
        }

        private void RecordStart_Click(object sender, RoutedEventArgs e) => RunUiAction(nameof(RecordStart_Click), StartScreenRecordingAsync);
        private void RecPillStop_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(RecPillStop_Click), () => StopScreenRecordingAsync());
        }
        private void RecPillPause_Click(object sender, RoutedEventArgs e) => ToggleRecorderPause();
        private void RecPillMic_Click(object sender, RoutedEventArgs e) => ToggleRecorderMic();
        private void RecPillNc_Click(object sender, RoutedEventArgs e) => ToggleRecorderNoiseCancellation();
        private void RecPillSysAudio_Click(object sender, RoutedEventArgs e) => ToggleRecorderSystemAudio();
        private void RecPillCam_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(RecPillCam_Click), () => ToggleRecorderCameraAsync());
        }
        private void RecPillCc_Click(object sender, RoutedEventArgs e) => ToggleRecorderCaptions();

        private void RecordModeMenu_Click(object sender, RoutedEventArgs e)
        {
            if (sender is ToggleMenuFlyoutItem item && item.Tag is string tag)
            {
                var mode = string.Equals(tag, "Window", StringComparison.OrdinalIgnoreCase)
                    ? RecorderCaptureMode.Window
                    : RecorderCaptureMode.FullScreen;
                SetRecorderCaptureMode(mode);
            }
        }

        private void RecordAudioModeMenu_Click(object sender, RoutedEventArgs e)
        {
            if (_recorderController == null) return;
            if (sender is ToggleMenuFlyoutItem item && item.Tag is string tag &&
                Enum.TryParse<RecorderAudioMode>(tag, ignoreCase: true, out var mode))
            {
                _recorderController.SetAudioMode(mode);
                SyncRecorderToggleVisuals();
                if (RecordStatusText != null)
                {
                    RecordStatusText.Text = FormatAudioModeStatus(mode);
                }
            }
        }

        private void RecordModeScreen_Click(object sender, RoutedEventArgs e) => SetRecorderCaptureMode(RecorderCaptureMode.FullScreen);
        private void RecordModeWindow_Click(object sender, RoutedEventArgs e) => SetRecorderCaptureMode(RecorderCaptureMode.Window);
        private void RecordRefreshWindows_Click(object sender, RoutedEventArgs e) => RunUiAction(nameof(RecordRefreshWindows_Click), RefreshCapturableWindowsAsync);

        private void RecordWindowCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (RecordWindowCombo?.SelectedItem is CapturableWindowInfo info)
            {
                _selectedCaptureHwnd = info.Hwnd;
                if (_recorderController != null)
                {
                    _recorderController.State.TargetWindowTitle = info.Title;
                }
            }
        }

        private void RecordOpenLastVideo_Click(object sender, RoutedEventArgs e)
        {
            string path = _recorderController?.State.LastOutputPath;
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                ProcessLauncher.TryStartShell(path);
            }
        }

        private void RecordOpenFolder_Click(object sender, RoutedEventArgs e) => OpenRecordingsFolder();

        private void RecordAddToShelf_Click(object sender, RoutedEventArgs e)
        {
            string path = _recorderController?.State.LastOutputPath;
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
            if (!_storeHydration.IsHydrated(SecondaryStoreKind.Shelf))
            {
                _ = AddRecordingToShelfAfterHydrationAsync(path);
                return;
            }

            try
            {
                EnsureShelfHydrated();
                var added = _shelfController.AddFiles(new[] { path });
                if (added.Count > 0)
                {
                    SaveShelf();
                    UpdateShelfHeaderAndSize();
                    if (RecordStatusText != null) RecordStatusText.Text = "Added recording to Shelf!";
                }
            }
            catch { }
        }

        private async Task AddRecordingToShelfAfterHydrationAsync(string path)
        {
            try
            {
                await EnsureShelfStoreHydratedAsync();
                await EnqueueOnUiThreadAsync(() =>
                {
                    if (_shutdownResourcesDisposed || string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
                    EnsureShelfHydrated();
                    var added = _shelfController.AddFiles(new[] { path });
                    if (added.Count > 0)
                    {
                        SaveShelf();
                        UpdateShelfHeaderAndSize();
                        if (RecordStatusText != null) RecordStatusText.Text = "Added recording to Shelf!";
                    }
                });
            }
            catch { }
        }

        private void RecordDeleteLastVideo_Click(object sender, RoutedEventArgs e)
        {
            if (_recorderController == null) return;
            string path = _recorderController.State.LastOutputPath;
            if (string.IsNullOrWhiteSpace(path))
            {
                if (RecordLastFileCard != null) RecordLastFileCard.Visibility = Visibility.Collapsed;
                return;
            }

            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }

                string fileName = Path.GetFileName(path);
                _recorderController.State.LastOutputPath = "";
                if (RecordLastFileNameText != null) RecordLastFileNameText.Text = "";
                if (RecordLastFileCard != null) RecordLastFileCard.Visibility = Visibility.Collapsed;
                if (RecordStatusText != null) RecordStatusText.Text = $"Deleted {fileName}.";
            }
            catch (Exception ex)
            {
                if (RecordStatusText != null) RecordStatusText.Text = $"Could not delete recording: {ex.Message}";
            }
        }

    }
}
