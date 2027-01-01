using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace IslandOS.UI.Controls
{
    /// <summary>
    /// Reusable icon-only WinUI 3 ToggleButton that exposes native UI Automation TogglePattern,
    /// enforces an accessible name and tooltip, supports checked/unchecked/indeterminate glyphs,
    /// hides decorative visuals from the UIA Control view, and renders a built-in non-color active indicator.
    /// </summary>
    public sealed partial class AccessibleIconToggleButton : ToggleButton
    {
        private readonly FontIcon _icon;
        private readonly Border _activeIndicator;
        private bool _isLoaded;
        private bool? _lastRenderedState;
        private string _lastRenderedGlyph = string.Empty;

        public static readonly DependencyProperty AccessibleNameProperty =
            DependencyProperty.Register(
                nameof(AccessibleName),
                typeof(string),
                typeof(AccessibleIconToggleButton),
                new PropertyMetadata(string.Empty, OnAccessibleNameChanged));

        public static readonly DependencyProperty GlyphProperty =
            DependencyProperty.Register(
                nameof(Glyph),
                typeof(string),
                typeof(AccessibleIconToggleButton),
                new PropertyMetadata(string.Empty, OnVisualPropertyChanged));

        public static readonly DependencyProperty CheckedGlyphProperty =
            DependencyProperty.Register(
                nameof(CheckedGlyph),
                typeof(string),
                typeof(AccessibleIconToggleButton),
                new PropertyMetadata(string.Empty, OnVisualPropertyChanged));

        public static readonly DependencyProperty UncheckedGlyphProperty =
            DependencyProperty.Register(
                nameof(UncheckedGlyph),
                typeof(string),
                typeof(AccessibleIconToggleButton),
                new PropertyMetadata(string.Empty, OnVisualPropertyChanged));

        public static readonly DependencyProperty IndeterminateGlyphProperty =
            DependencyProperty.Register(
                nameof(IndeterminateGlyph),
                typeof(string),
                typeof(AccessibleIconToggleButton),
                new PropertyMetadata(string.Empty, OnVisualPropertyChanged));

        public static readonly DependencyProperty GlyphSizeProperty =
            DependencyProperty.Register(
                nameof(GlyphSize),
                typeof(double),
                typeof(AccessibleIconToggleButton),
                new PropertyMetadata(14.0, OnGlyphSizeChanged));

        public static readonly DependencyProperty GlyphForegroundProperty =
            DependencyProperty.Register(
                nameof(GlyphForeground),
                typeof(Brush),
                typeof(AccessibleIconToggleButton),
                new PropertyMetadata(null, OnGlyphForegroundChanged));

        public static readonly DependencyProperty IndicatorBrushProperty =
            DependencyProperty.Register(
                nameof(IndicatorBrush),
                typeof(Brush),
                typeof(AccessibleIconToggleButton),
                new PropertyMetadata(null, OnIndicatorBrushChanged));

        public AccessibleIconToggleButton()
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

            _activeIndicator = new Border
            {
                Width = 10,
                Height = 2,
                CornerRadius = new CornerRadius(1),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 0, 2),
                IsHitTestVisible = false,
                Visibility = Visibility.Collapsed,
                UseLayoutRounding = true
            };
            AutomationProperties.SetAccessibilityView(_activeIndicator, AccessibilityView.Raw);

            var rootGrid = new Grid
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                UseLayoutRounding = true
            };
            rootGrid.Children.Add(_icon);
            rootGrid.Children.Add(_activeIndicator);
            Content = rootGrid;

            RegisterPropertyChangedCallback(IsCheckedProperty, OnIsCheckedChanged);
            RegisterPropertyChangedCallback(ForegroundProperty, OnForegroundChanged);
            KineticIconAnimator.AttachCenteredPivot(_icon);
            KineticIconAnimator.AttachCenteredPivot(_activeIndicator);
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
            UpdateVisualState(allowAnimation: false);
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

        public string CheckedGlyph
        {
            get => (string)GetValue(CheckedGlyphProperty);
            set => SetValue(CheckedGlyphProperty, value);
        }

        public string UncheckedGlyph
        {
            get => (string)GetValue(UncheckedGlyphProperty);
            set => SetValue(UncheckedGlyphProperty, value);
        }

        public string IndeterminateGlyph
        {
            get => (string)GetValue(IndeterminateGlyphProperty);
            set => SetValue(IndeterminateGlyphProperty, value);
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

        public Brush IndicatorBrush
        {
            get => (Brush)GetValue(IndicatorBrushProperty);
            set => SetValue(IndicatorBrushProperty, value);
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            _isLoaded = true;
            UpdateVisualState(allowAnimation: false);
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            _isLoaded = false;
        }

        private void OnIsCheckedChanged(DependencyObject sender, DependencyProperty dp)
        {
            UpdateVisualState(allowAnimation: true);
        }

        private void OnForegroundChanged(DependencyObject sender, DependencyProperty dp)
        {
            SyncIndicatorBrush();
        }

        private void UpdateVisualState(bool allowAnimation)
        {
            bool? state = IsChecked;
            string resolvedGlyph;
            if (state == true)
            {
                resolvedGlyph = !string.IsNullOrEmpty(CheckedGlyph) ? CheckedGlyph : Glyph;
            }
            else if (state == null)
            {
                resolvedGlyph = !string.IsNullOrEmpty(IndeterminateGlyph)
                    ? IndeterminateGlyph
                    : (!string.IsNullOrEmpty(CheckedGlyph) ? CheckedGlyph : Glyph);
            }
            else
            {
                resolvedGlyph = !string.IsNullOrEmpty(UncheckedGlyph) ? UncheckedGlyph : Glyph;
            }

            string nextGlyph = resolvedGlyph ?? string.Empty;
            bool stateChanged = state != _lastRenderedState;
            bool glyphChanged = !string.Equals(_lastRenderedGlyph, nextGlyph, System.StringComparison.Ordinal);
            bool shouldAnimate = allowAnimation && _isLoaded && IsLoaded && (stateChanged || glyphChanged);

            if (shouldAnimate)
            {
                if (glyphChanged)
                {
                    KineticIconAnimator.PlayGlyphCrossfadeSwap(_icon, nextGlyph);
                }
                else
                {
                    _icon.Glyph = nextGlyph;
                    KineticIconAnimator.PlayScaleSpringPop(_icon);
                }

                KineticIconAnimator.PlayRotationNudge(_icon, state != false ? 10.0f : -10.0f);
            }
            else
            {
                _icon.Glyph = nextGlyph;
            }

            KineticIconAnimator.AnimateActiveIndicator(_activeIndicator, isActive: state != false, animate: shouldAnimate);
            _lastRenderedState = state;
            _lastRenderedGlyph = nextGlyph;
            SyncIndicatorBrush();
        }

        private void SyncIndicatorBrush()
        {
            Brush brush = IndicatorBrush ?? GlyphForeground ?? Foreground;
            if (brush != null)
            {
                _activeIndicator.Background = brush;
            }
            else
            {
                _activeIndicator.ClearValue(Border.BackgroundProperty);
            }
        }

        private static void OnAccessibleNameChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is AccessibleIconToggleButton button)
            {
                string name = e.NewValue as string ?? string.Empty;
                AutomationProperties.SetName(button, name);
                ToolTipService.SetToolTip(button, string.IsNullOrWhiteSpace(name) ? null : name);
            }
        }

        private static void OnVisualPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is AccessibleIconToggleButton button)
            {
                button.UpdateVisualState(allowAnimation: false);
            }
        }

        private static void OnGlyphSizeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is AccessibleIconToggleButton button && e.NewValue is double size && size > 0)
            {
                button._icon.FontSize = System.Math.Round(size);
            }
        }

        private static void OnGlyphForegroundChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is AccessibleIconToggleButton button)
            {
                if (e.NewValue is Brush brush)
                {
                    button._icon.Foreground = brush;
                }
                else
                {
                    button._icon.ClearValue(IconElement.ForegroundProperty);
                }
                button.SyncIndicatorBrush();
            }
        }

        private static void OnIndicatorBrushChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is AccessibleIconToggleButton button)
            {
                button.SyncIndicatorBrush();
            }
        }
    }
}
