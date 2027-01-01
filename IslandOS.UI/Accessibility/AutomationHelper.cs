using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Windows.Media;
using IslandOS.UI.Controls;

namespace IslandOS.UI.Accessibility
{
    /// <summary>
    /// Centralizes UI Automation naming and AccessibilityView synchronization
    /// for dynamic controls and content images across IslandOS.
    /// </summary>
    public static class AutomationHelper
    {
        public static void SetAccessibleName(DependencyObject element, string name, bool syncToolTip = false, string helpText = null)
        {
            if (element == null) return;
            string safeName = name ?? string.Empty;

            if (element is AccessibleIconButton iconButton)
            {
                iconButton.AccessibleName = safeName;
                if (!string.IsNullOrWhiteSpace(helpText))
                {
                    AutomationProperties.SetHelpText(iconButton, helpText);
                }
                return;
            }

            if (element is AccessibleIconToggleButton iconToggleButton)
            {
                iconToggleButton.AccessibleName = safeName;
                if (!string.IsNullOrWhiteSpace(helpText))
                {
                    AutomationProperties.SetHelpText(iconToggleButton, helpText);
                }
                return;
            }

            AutomationProperties.SetName(element, safeName);
            if (!string.IsNullOrWhiteSpace(helpText))
            {
                AutomationProperties.SetHelpText(element, helpText);
            }
            if (syncToolTip)
            {
                ToolTipService.SetToolTip(element, string.IsNullOrWhiteSpace(safeName) ? null : safeName);
            }
        }

        public static void SetDecorative(DependencyObject element)
        {
            if (element == null) return;
            AutomationProperties.SetAccessibilityView(element, AccessibilityView.Raw);
            AutomationProperties.SetName(element, string.Empty);
        }

        public static void SetHeading(DependencyObject element, AutomationHeadingLevel level)
        {
            if (element == null) return;
            AutomationProperties.SetHeadingLevel(element, level);
        }

        public static void SetLandmark(
            DependencyObject element,
            AutomationLandmarkType landmarkType,
            string name = null,
            string localizedLandmarkType = null)
        {
            if (element == null) return;
            AutomationProperties.SetLandmarkType(element, landmarkType);
            if (!string.IsNullOrWhiteSpace(name))
            {
                AutomationProperties.SetName(element, name);
            }
            if (!string.IsNullOrWhiteSpace(localizedLandmarkType))
            {
                AutomationProperties.SetLocalizedLandmarkType(element, localizedLandmarkType);
            }
        }

        public static void SetImageAccessibility(Image image, string description)
        {
            if (image == null) return;

            if (image.Source != null && !string.IsNullOrWhiteSpace(description))
            {
                AutomationProperties.SetAccessibilityView(image, AccessibilityView.Content);
                AutomationProperties.SetName(image, description);
            }
            else
            {
                AutomationProperties.SetAccessibilityView(image, AccessibilityView.Raw);
                AutomationProperties.SetName(image, string.Empty);
            }
        }

        public static void SetProgressAccessibility(DependencyObject progressControl, string name, string helpText = null)
        {
            if (progressControl == null) return;

            if (string.IsNullOrWhiteSpace(name))
            {
                SetDecorative(progressControl);
                return;
            }

            AutomationProperties.SetAccessibilityView(progressControl, AccessibilityView.Control);
            SetAccessibleName(progressControl, name, syncToolTip: false, helpText: helpText);
        }

        public static void UpdateMuteButton(AccessibleIconButton button, int volumePercent, bool isMuted)
        {
            if (button == null) return;
            string name = isMuted
                ? "Unmute audio"
                : $"Mute audio (Volume {volumePercent}%)";
            button.AccessibleName = name;
        }

        public static void UpdateMediaPlayPauseButton(AccessibleIconButton button, bool isPlaying)
        {
            if (button == null) return;
            button.AccessibleName = isPlaying ? "Pause" : "Play";
        }

        public static void UpdateMediaShuffleButton(AccessibleIconButton button, bool isShuffleActive)
        {
            if (button == null) return;
            button.AccessibleName = AccessibleStateFormatter.GetMediaShuffleAccessibleName(isShuffleActive);
        }

        public static void UpdateMediaShuffleButton(AccessibleIconToggleButton button, bool isShuffleActive)
        {
            if (button == null) return;
            button.AccessibleName = AccessibleStateFormatter.GetMediaShuffleAccessibleName(isShuffleActive);
        }

        public static void UpdateMediaRepeatButton(AccessibleIconButton button, MediaPlaybackAutoRepeatMode repeatMode)
        {
            if (button == null) return;
            button.AccessibleName = AccessibleStateFormatter.GetMediaRepeatAccessibleName((int)repeatMode);
        }

        public static void UpdateMediaRepeatButton(AccessibleIconToggleButton button, MediaPlaybackAutoRepeatMode repeatMode)
        {
            if (button == null) return;
            button.AccessibleName = AccessibleStateFormatter.GetMediaRepeatAccessibleName((int)repeatMode);
        }

        public static void UpdateTaskTimeToggleButton(AccessibleIconToggleButton button, string pendingTaskTime)
        {
            if (button == null) return;
            button.AccessibleName = AccessibleStateFormatter.GetTaskTimeToggleAccessibleName(pendingTaskTime);
        }

        public static void UpdateRecorderPauseButton(DependencyObject button, bool isPaused, string shortcutText = "Ctrl+Shift+P")
        {
            SetAccessibleName(button, AccessibleStateFormatter.GetRecorderPauseAccessibleName(isPaused, shortcutText), syncToolTip: true);
        }

        public static void UpdateRecorderMicButton(DependencyObject button, bool micEnabled, string shortcutText = "Ctrl+Shift+M")
        {
            SetAccessibleName(button, AccessibleStateFormatter.GetRecorderMicAccessibleName(micEnabled, shortcutText), syncToolTip: true);
        }

        public static void UpdateRecorderNoiseCancellationButton(DependencyObject button, bool ncEnabled, string shortcutText = "Ctrl+Shift+N")
        {
            SetAccessibleName(button, AccessibleStateFormatter.GetRecorderNoiseCancellationAccessibleName(ncEnabled, shortcutText), syncToolTip: true);
        }

        public static void UpdateRecorderCaptionsButton(DependencyObject button, bool captionsEnabled)
        {
            SetAccessibleName(button, AccessibleStateFormatter.GetRecorderCaptionsAccessibleName(captionsEnabled), syncToolTip: true);
        }

        public static void UpdateRecorderSystemAudioButton(DependencyObject button, bool systemAudioEnabled, string shortcutText = "Ctrl+Shift+A")
        {
            SetAccessibleName(button, AccessibleStateFormatter.GetRecorderSystemAudioAccessibleName(systemAudioEnabled, shortcutText), syncToolTip: true);
        }

        public static void UpdateRecorderCameraButton(DependencyObject button, bool cameraEnabled, string shortcutText = "Ctrl+Shift+C")
        {
            SetAccessibleName(button, AccessibleStateFormatter.GetRecorderCameraAccessibleName(cameraEnabled, shortcutText), syncToolTip: true);
        }

        public static void UpdateVoiceNoiseCancellationButton(DependencyObject button, bool ncEnabled)
        {
            SetAccessibleName(button, AccessibleStateFormatter.GetVoiceNoiseCancellationAccessibleName(ncEnabled), syncToolTip: true);
        }

        public static void UpdatePomodoroPlayPauseButton(AccessibleIconButton button, bool isRunning, bool isBreakPhase)
        {
            if (button == null) return;
            button.AccessibleName = (isRunning, isBreakPhase) switch
            {
                (true, true) => "Pause break timer",
                (false, true) => "Start break timer",
                (true, false) => "Pause focus timer",
                (false, false) => "Start focus timer"
            };
        }

        public static void UpdateAlbumArt(Image albumArtImage, string title, string artist)
        {
            if (albumArtImage == null) return;

            if (albumArtImage.Source == null || string.IsNullOrWhiteSpace(title) || title == "Unknown Track")
            {
                SetImageAccessibility(albumArtImage, string.Empty);
                return;
            }

            string description = !string.IsNullOrWhiteSpace(artist) && artist != "Unknown Artist"
                ? $"Album artwork for {title} by {artist}"
                : $"Album artwork for {title}";
            SetImageAccessibility(albumArtImage, description);
        }

        public static void UpdateShelfPreviewImage(Image previewImage, string fileName)
        {
            if (previewImage == null) return;
            string description = string.IsNullOrWhiteSpace(fileName)
                ? string.Empty
                : $"Preview of {fileName}";
            SetImageAccessibility(previewImage, description);
        }
    }
}
