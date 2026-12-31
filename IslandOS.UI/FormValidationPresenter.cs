using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace IslandOS.UI
{
    /// <summary>
    /// Shared inline form error presenter that manages high-contrast error messages,
    /// invalid field border highlighting, focus movement, UIA live-region announcements,
    /// and Dynamic Island height recalculation across panels.
    /// </summary>
    internal sealed class FormValidationPresenter
    {
        private SolidColorBrush _errorBorderBrush;
        private SolidColorBrush _fallbackDefaultBorderBrush;

        private readonly Action _onLayoutChanged;
        private readonly Dictionary<TextBlock, Control> _activeErrorControls = new();
        private readonly Dictionary<Control, Brush> _originalBorderBrushes = new();

        public FormValidationPresenter(Action onLayoutChanged)
        {
            _onLayoutChanged = onLayoutChanged;
        }

        private SolidColorBrush GetErrorBorderBrush()
        {
            return _errorBorderBrush ??= new SolidColorBrush(Color.FromArgb(0xFF, 0xF8, 0x71, 0x71));
        }

        private SolidColorBrush GetFallbackDefaultBorderBrush()
        {
            return _fallbackDefaultBorderBrush ??= new SolidColorBrush(IslandContrastTokens.InputBorder.ToWinUiColor());
        }

        public bool HasError(TextBlock errorTextBlock)
        {
            return errorTextBlock != null && _activeErrorControls.ContainsKey(errorTextBlock);
        }

        public void ShowError(
            TextBlock errorTextBlock,
            ValidationResult result,
            Control targetControl = null,
            bool moveFocus = true)
        {
            if (errorTextBlock == null || result == null || result.IsValid)
            {
                return;
            }

            if (_activeErrorControls.TryGetValue(errorTextBlock, out Control previousControl)
                && previousControl != null
                && !ReferenceEquals(previousControl, targetControl))
            {
                RestoreBorderBrush(previousControl);
            }

            string formatted = FormInputValidator.FormatErrorText(result);
            AutomationProperties.SetLiveSetting(errorTextBlock, AutomationLiveSetting.Assertive);
            errorTextBlock.Text = formatted;
            errorTextBlock.Visibility = Visibility.Visible;

            if (targetControl != null)
            {
                if (!_originalBorderBrushes.ContainsKey(targetControl))
                {
                    _originalBorderBrushes[targetControl] = targetControl.BorderBrush ?? GetFallbackDefaultBorderBrush();
                }

                targetControl.BorderBrush = GetErrorBorderBrush();
            }

            _activeErrorControls[errorTextBlock] = targetControl;

            if (targetControl != null && moveFocus)
            {
                targetControl.Focus(FocusState.Programmatic);
            }

            RaiseLiveRegionChanged(errorTextBlock);
            _onLayoutChanged?.Invoke();
        }

        public void ClearError(TextBlock errorTextBlock)
        {
            if (errorTextBlock == null)
            {
                return;
            }

            bool wasActive = _activeErrorControls.Remove(errorTextBlock, out Control highlightedControl);
            bool wasVisible = errorTextBlock.Visibility == Visibility.Visible || !string.IsNullOrEmpty(errorTextBlock.Text);

            if (highlightedControl != null)
            {
                RestoreBorderBrush(highlightedControl);
            }

            if (!wasActive && !wasVisible)
            {
                return;
            }

            errorTextBlock.Text = string.Empty;
            errorTextBlock.Visibility = Visibility.Collapsed;
            _onLayoutChanged?.Invoke();
        }

        public void ClearAll()
        {
            if (_activeErrorControls.Count == 0)
            {
                return;
            }

            var snapshot = new List<KeyValuePair<TextBlock, Control>>(_activeErrorControls);
            _activeErrorControls.Clear();

            foreach (var entry in snapshot)
            {
                if (entry.Value != null)
                {
                    RestoreBorderBrush(entry.Value);
                }

                if (entry.Key != null)
                {
                    entry.Key.Text = string.Empty;
                    entry.Key.Visibility = Visibility.Collapsed;
                }
            }

            _onLayoutChanged?.Invoke();
        }

        private void RestoreBorderBrush(Control control)
        {
            if (control == null)
            {
                return;
            }

            if (_originalBorderBrushes.TryGetValue(control, out Brush originalBrush))
            {
                control.BorderBrush = originalBrush;
            }
            else
            {
                control.BorderBrush = GetFallbackDefaultBorderBrush();
            }
        }

        private static void RaiseLiveRegionChanged(FrameworkElement element)
        {
            if (element == null)
            {
                return;
            }

            try
            {
                AutomationPeer peer = FrameworkElementAutomationPeer.FromElement(element)
                                   ?? FrameworkElementAutomationPeer.CreatePeerForElement(element);
                peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
            }
            catch
            {
                // Ignore UIA peer errors when the element is not yet in the live visual tree.
            }
        }
    }
}
