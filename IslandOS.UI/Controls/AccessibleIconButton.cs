using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace IslandOS.UI.Controls
{
    /// <summary>
    /// Reusable icon-only WinUI 3 button that enforces an accessible UI Automation name,
    /// synchronizes its tooltip, and hides its inner decorative glyph from the UIA Control view.
    /// </summary>
    public sealed partial class AccessibleIconButton : Button
    {
        private readonly FontIcon _icon;
        private bool _isLoaded;

        public static readonly DependencyProperty AccessibleNameProperty =
            DependencyProperty.Register(
                nameof(AccessibleName),
                typeof(string),
                typeof(AccessibleIconButton),
                new PropertyMetadata(string.Empty, OnAccessibleNameChanged));

        public static readonly DependencyProperty GlyphProperty =
            DependencyProperty.Register(
                nameof(Glyph),
                typeof(string),
                typeof(AccessibleIconButton),
                new PropertyMetadata(string.Empty, OnGlyphChanged));

        public static readonly DependencyProperty GlyphSizeProperty =
            DependencyProperty.Register(
                nameof(GlyphSize),
                typeof(double),
                typeof(AccessibleIconButton),
                new PropertyMetadata(14.0, OnGlyphSizeChanged));

        public static readonly DependencyProperty GlyphForegroundProperty =
            DependencyProperty.Register(
                nameof(GlyphForeground),
                typeof(Brush),
                typeof(AccessibleIconButton),
                new PropertyMetadata(null, OnGlyphForegroundChanged));

        public AccessibleIconButton()
        {
            UseLayoutRounding = true;
            _icon = new FontIcon
            {
                FontSize = 14.0,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                UseLayoutRounding = true
            };
            AutomationProperties.SetAccessibilityView(_icon, AccessibilityView.Raw);
            Content = _icon;
            KineticIconAnimator.AttachCenteredPivot(_icon);
            Loaded += (_, _) => _isLoaded = true;
            Unloaded += (_, _) => _isLoaded = false;
        }

        public string AccessibleName
        {
            get => (string)GetValue(AccessibleNameProperty);
            set => SetValue(AccessibleNameProperty, value);
        }

        public string Glyph
        {
            get => (string)GetValue(GlyphProperty);
            set => SetValue(GlyphProperty, value);
        }

        public double GlyphSize
        {
            get => (double)GetValue(GlyphSizeProperty);
            set => SetValue(GlyphSizeProperty, value);
        }

        public Brush GlyphForeground
        {
            get => (Brush)GetValue(GlyphForegroundProperty);
            set => SetValue(GlyphForegroundProperty, value);
        }

        private static void OnAccessibleNameChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is AccessibleIconButton button)
            {
                string name = e.NewValue as string ?? string.Empty;
                AutomationProperties.SetName(button, name);
                ToolTipService.SetToolTip(button, string.IsNullOrWhiteSpace(name) ? null : name);
            }
        }

        private static void OnGlyphChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is AccessibleIconButton button)
            {
                string oldGlyph = e.OldValue as string ?? string.Empty;
                string newGlyph = e.NewValue as string ?? string.Empty;
                if (KineticIconPolicy.ShouldAnimateGlyphSwap(oldGlyph, newGlyph, button._isLoaded && button.IsLoaded, animationsEnabled: true))
                {
                    KineticIconAnimator.PlayGlyphCrossfadeSwap(button._icon, newGlyph);
                }
                else
                {
                    button._icon.Glyph = newGlyph;
                }
            }
        }

        private static void OnGlyphSizeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is AccessibleIconButton button && e.NewValue is double size && size > 0)
            {
                button._icon.FontSize = System.Math.Round(size);
            }
        }

        private static void OnGlyphForegroundChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is AccessibleIconButton button)
            {
                if (e.NewValue is Brush brush)
                {
                    button._icon.Foreground = brush;
                }
                else
                {
                    button._icon.ClearValue(IconElement.ForegroundProperty);
                }
            }
        }
    }
}
