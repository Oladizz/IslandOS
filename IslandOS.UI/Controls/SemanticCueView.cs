using System;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Windows.UI.Text;

namespace IslandOS.UI.Controls
{
    /// <summary>
    /// Reusable WinUI 3 semantic icon-first cue view that renders a semantic glyph,
    /// optional compact numeric/entity value text, optional compact level meter, and
    /// a non-color state indicator bar. All decorative visuals are hidden from the UIA
    /// Control view so screen readers receive clean semantic announcements.
    /// </summary>
    public sealed partial class SemanticCueView : UserControl
    {
        private const double MeterTrackWidthDip = 36.0;

        private readonly StackPanel _contentRow;
        private readonly FontIcon _icon;
        private readonly TextBlock _valueTextBlock;
        private readonly Border _meterTrack;
        private readonly Border _meterFill;
        private readonly Border _stateIndicator;
        private bool _isLoaded;
        private string _lastRenderedGlyph = string.Empty;
        private SemanticCueState _lastRenderedState = SemanticCueState.None;

        public static readonly DependencyProperty GlyphProperty =
            DependencyProperty.Register(
                nameof(Glyph),
                typeof(string),
                typeof(SemanticCueView),
                new PropertyMetadata(string.Empty, OnGlyphChanged));

        public static readonly DependencyProperty GlyphSizeProperty =
            DependencyProperty.Register(
                nameof(GlyphSize),
                typeof(double),
                typeof(SemanticCueView),
                new PropertyMetadata(13.0, OnGlyphSizeChanged));

        public static readonly DependencyProperty GlyphForegroundProperty =
            DependencyProperty.Register(
                nameof(GlyphForeground),
                typeof(Brush),
                typeof(SemanticCueView),
                new PropertyMetadata(null, OnGlyphForegroundChanged));

        public static readonly DependencyProperty ValueTextProperty =
            DependencyProperty.Register(
                nameof(ValueText),
                typeof(string),
                typeof(SemanticCueView),
                new PropertyMetadata(string.Empty, OnValueTextChanged));

        public static readonly DependencyProperty ValueForegroundProperty =
            DependencyProperty.Register(
                nameof(ValueForeground),
                typeof(Brush),
                typeof(SemanticCueView),
                new PropertyMetadata(null, OnValueForegroundChanged));

        public static readonly DependencyProperty ValueFontSizeProperty =
            DependencyProperty.Register(
                nameof(ValueFontSize),
                typeof(double),
                typeof(SemanticCueView),
                new PropertyMetadata(12.0, OnValueFontSizeChanged));

        public static readonly DependencyProperty ValueFontWeightProperty =
            DependencyProperty.Register(
                nameof(ValueFontWeight),
                typeof(FontWeight),
                typeof(SemanticCueView),
                new PropertyMetadata(FontWeights.Bold, OnValueFontWeightChanged));

        public static readonly DependencyProperty ValueMaxWidthProperty =
            DependencyProperty.Register(
                nameof(ValueMaxWidth),
                typeof(double),
                typeof(SemanticCueView),
                new PropertyMetadata(double.PositiveInfinity, OnValueMaxWidthChanged));

        public static readonly DependencyProperty SpacingProperty =
            DependencyProperty.Register(
                nameof(Spacing),
                typeof(double),
                typeof(SemanticCueView),
                new PropertyMetadata(4.0, OnSpacingChanged));

        public static readonly DependencyProperty MeterValueProperty =
            DependencyProperty.Register(
                nameof(MeterValue),
                typeof(double),
                typeof(SemanticCueView),
                new PropertyMetadata(-1.0, OnMeterValueChanged));

        public static readonly DependencyProperty StateIndicatorProperty =
            DependencyProperty.Register(
                nameof(StateIndicator),
                typeof(SemanticCueState),
                typeof(SemanticCueView),
                new PropertyMetadata(SemanticCueState.None, OnStateIndicatorChanged));

        public static readonly DependencyProperty IndicatorBrushProperty =
            DependencyProperty.Register(
                nameof(IndicatorBrush),
                typeof(Brush),
                typeof(SemanticCueView),
                new PropertyMetadata(null, OnIndicatorBrushChanged));

        public static readonly DependencyProperty AccessibleNameProperty =
            DependencyProperty.Register(
                nameof(AccessibleName),
                typeof(string),
                typeof(SemanticCueView),
                new PropertyMetadata(string.Empty, OnAccessibleNameChanged));

        public static readonly DependencyProperty SyncToolTipProperty =
            DependencyProperty.Register(
                nameof(SyncToolTip),
                typeof(bool),
                typeof(SemanticCueView),
                new PropertyMetadata(false, OnAccessibleNameChanged));

        public static readonly DependencyProperty AnimateChangesProperty =
            DependencyProperty.Register(
                nameof(AnimateChanges),
                typeof(bool),
                typeof(SemanticCueView),
                new PropertyMetadata(true));

        public SemanticCueView()
        {
            UseLayoutRounding = true;
            _icon = new FontIcon
            {
                FontSize = 13.0,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                UseLayoutRounding = true
            };
            AutomationProperties.SetAccessibilityView(_icon, AccessibilityView.Raw);

            _valueTextBlock = new TextBlock
            {
                FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI"),
                FontSize = 12.0,
                FontWeight = FontWeights.Bold,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1,
                Visibility = Visibility.Collapsed
            };

            _meterFill = new Border
            {
                Width = 0,
                Height = 4,
                CornerRadius = new CornerRadius(2),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
                UseLayoutRounding = true
            };
            AutomationProperties.SetAccessibilityView(_meterFill, AccessibilityView.Raw);

            _meterTrack = new Border
            {
                Width = MeterTrackWidthDip,
                Height = 4,
                CornerRadius = new CornerRadius(2),
                Background = new SolidColorBrush(Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF)),
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = Visibility.Collapsed,
                IsHitTestVisible = false,
                UseLayoutRounding = true,
                Child = _meterFill
            };
            AutomationProperties.SetAccessibilityView(_meterTrack, AccessibilityView.Raw);

            _contentRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4.0,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            _contentRow.Children.Add(_icon);
            _contentRow.Children.Add(_valueTextBlock);
            _contentRow.Children.Add(_meterTrack);

            _stateIndicator = new Border
            {
                Width = 10,
                Height = 2,
                CornerRadius = new CornerRadius(1),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 1, 0, 0),
                IsHitTestVisible = false,
                Visibility = Visibility.Collapsed,
                UseLayoutRounding = true
            };
            AutomationProperties.SetAccessibilityView(_stateIndicator, AccessibilityView.Raw);

            var rootStack = new StackPanel
            {
                Orientation = Orientation.Vertical,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            rootStack.Children.Add(_contentRow);
            rootStack.Children.Add(_stateIndicator);

            Content = rootStack;

            KineticIconAnimator.AttachCenteredPivot(_icon);
            KineticIconAnimator.AttachCenteredPivot(_stateIndicator);
            RegisterPropertyChangedCallback(ForegroundProperty, OnForegroundChanged);
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
            SyncIndicatorVisual(allowAnimation: false);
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

        public string ValueText
        {
            get => (string)GetValue(ValueTextProperty);
            set => SetValue(ValueTextProperty, value);
        }

        public Brush ValueForeground
        {
            get => (Brush)GetValue(ValueForegroundProperty);
            set => SetValue(ValueForegroundProperty, value);
        }

        public double ValueFontSize
        {
            get => (double)GetValue(ValueFontSizeProperty);
            set => SetValue(ValueFontSizeProperty, value);
        }

        public FontWeight ValueFontWeight
        {
            get => (FontWeight)GetValue(ValueFontWeightProperty);
            set => SetValue(ValueFontWeightProperty, value);
        }

        public double ValueMaxWidth
        {
            get => (double)GetValue(ValueMaxWidthProperty);
            set => SetValue(ValueMaxWidthProperty, value);
        }

        public double Spacing
        {
            get => (double)GetValue(SpacingProperty);
            set => SetValue(SpacingProperty, value);
        }

        public double MeterValue
        {
            get => (double)GetValue(MeterValueProperty);
            set => SetValue(MeterValueProperty, value);
        }

        public SemanticCueState StateIndicator
        {
            get => (SemanticCueState)GetValue(StateIndicatorProperty);
            set => SetValue(StateIndicatorProperty, value);
        }

        public Brush IndicatorBrush
        {
            get => (Brush)GetValue(IndicatorBrushProperty);
            set => SetValue(IndicatorBrushProperty, value);
        }

        public string AccessibleName
        {
            get => (string)GetValue(AccessibleNameProperty);
            set => SetValue(AccessibleNameProperty, value);
        }

        public bool SyncToolTip
        {
            get => (bool)GetValue(SyncToolTipProperty);
            set => SetValue(SyncToolTipProperty, value);
        }

        public bool AnimateChanges
        {
            get => (bool)GetValue(AnimateChangesProperty);
            set => SetValue(AnimateChangesProperty, value);
        }

        public void TriggerAttentionPop()
        {
            if (AnimateChanges && _isLoaded && IsLoaded)
            {
                KineticIconAnimator.PlayScaleSpringPop(_icon);
            }
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            _isLoaded = true;
            SyncIndicatorVisual(allowAnimation: false);
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            _isLoaded = false;
        }

        private void OnForegroundChanged(DependencyObject sender, DependencyProperty dp)
        {
            SyncBrushes();
        }

        private void SyncBrushes()
        {
            Brush iconBrush = GlyphForeground ?? Foreground;
            if (iconBrush != null)
            {
                _icon.Foreground = iconBrush;
            }
            else
            {
                _icon.ClearValue(IconElement.ForegroundProperty);
            }

            Brush valueBrush = ValueForeground ?? GlyphForeground ?? Foreground;
            if (valueBrush != null)
            {
                _valueTextBlock.Foreground = valueBrush;
            }
            else
            {
                _valueTextBlock.ClearValue(TextBlock.ForegroundProperty);
            }

            Brush indicatorBrush = IndicatorBrush ?? GlyphForeground ?? Foreground;
            if (indicatorBrush != null)
            {
                _stateIndicator.Background = indicatorBrush;
                _meterFill.Background = indicatorBrush;
            }
            else
            {
                _stateIndicator.ClearValue(Border.BackgroundProperty);
                _meterFill.ClearValue(Border.BackgroundProperty);
            }
        }

        private void SyncIndicatorVisual(bool allowAnimation)
        {
            SemanticCueState state = StateIndicator;
            bool isVisible = state == SemanticCueState.Active
                || state == SemanticCueState.Warning
                || state == SemanticCueState.Critical
                || state == SemanticCueState.Paused;

            switch (state)
            {
                case SemanticCueState.Critical:
                    _stateIndicator.Width = 14;
                    _stateIndicator.Height = 2;
                    _stateIndicator.Opacity = 1.0;
                    break;
                case SemanticCueState.Warning:
                    _stateIndicator.Width = 12;
                    _stateIndicator.Height = 2;
                    _stateIndicator.Opacity = 0.95;
                    break;
                case SemanticCueState.Paused:
                    _stateIndicator.Width = 8;
                    _stateIndicator.Height = 2;
                    _stateIndicator.Opacity = 0.85;
                    break;
                default:
                    _stateIndicator.Width = 10;
                    _stateIndicator.Height = 2;
                    _stateIndicator.Opacity = 1.0;
                    break;
            }

            bool stateChanged = state != _lastRenderedState;
            bool shouldAnimate = allowAnimation && AnimateChanges && _isLoaded && IsLoaded && stateChanged;
            KineticIconAnimator.AnimateActiveIndicator(_stateIndicator, isActive: isVisible, animate: shouldAnimate);
            _lastRenderedState = state;
            SyncBrushes();
        }

        private static void OnGlyphChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is SemanticCueView cue)
            {
                string nextGlyph = e.NewValue as string ?? string.Empty;
                bool glyphChanged = !string.Equals(cue._lastRenderedGlyph, nextGlyph, StringComparison.Ordinal);
                if (cue.AnimateChanges && cue._isLoaded && cue.IsLoaded && glyphChanged && !string.IsNullOrEmpty(cue._lastRenderedGlyph))
                {
                    KineticIconAnimator.PlayGlyphCrossfadeSwap(cue._icon, nextGlyph);
                }
                else
                {
                    cue._icon.Glyph = nextGlyph;
                }

                cue._lastRenderedGlyph = nextGlyph;
            }
        }

        private static void OnGlyphSizeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is SemanticCueView cue && e.NewValue is double size && size > 0)
            {
                cue._icon.FontSize = Math.Round(size);
            }
        }

        private static void OnGlyphForegroundChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is SemanticCueView cue)
            {
                cue.SyncBrushes();
            }
        }

        private static void OnValueTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is SemanticCueView cue)
            {
                string value = e.NewValue as string ?? string.Empty;
                bool hasValue = !string.IsNullOrWhiteSpace(value);
                cue._valueTextBlock.Text = value;
                cue._valueTextBlock.Visibility = hasValue ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        private static void OnValueForegroundChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is SemanticCueView cue)
            {
                cue.SyncBrushes();
            }
        }

        private static void OnValueFontSizeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is SemanticCueView cue && e.NewValue is double size && size > 0)
            {
                cue._valueTextBlock.FontSize = Math.Round(size);
            }
        }

        private static void OnValueFontWeightChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is SemanticCueView cue && e.NewValue is FontWeight weight)
            {
                cue._valueTextBlock.FontWeight = weight;
            }
        }

        private static void OnValueMaxWidthChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is SemanticCueView cue && e.NewValue is double maxW && maxW > 0)
            {
                cue._valueTextBlock.MaxWidth = maxW;
            }
        }

        private static void OnSpacingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is SemanticCueView cue && e.NewValue is double spacing && spacing >= 0)
            {
                cue._contentRow.Spacing = spacing;
            }
        }

        private static void OnMeterValueChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is SemanticCueView cue && e.NewValue is double raw)
            {
                if (double.IsNaN(raw) || raw < 0)
                {
                    cue._meterTrack.Visibility = Visibility.Collapsed;
                    cue._meterFill.Width = 0;
                    return;
                }

                double clamped = Math.Clamp(raw, 0.0, 100.0);
                cue._meterTrack.Visibility = Visibility.Visible;
                cue._meterFill.Width = Math.Round((clamped / 100.0) * MeterTrackWidthDip);
            }
        }

        private static void OnStateIndicatorChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is SemanticCueView cue)
            {
                cue.SyncIndicatorVisual(allowAnimation: true);
            }
        }

        private static void OnIndicatorBrushChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is SemanticCueView cue)
            {
                cue.SyncBrushes();
            }
        }

        private static void OnAccessibleNameChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is SemanticCueView cue)
            {
                string name = cue.AccessibleName ?? string.Empty;
                AutomationProperties.SetName(cue, name);
                if (cue.SyncToolTip)
                {
                    ToolTipService.SetToolTip(cue, string.IsNullOrWhiteSpace(name) ? null : name);
                }
            }
        }
    }
}
