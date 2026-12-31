using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace IslandOS.UI.Controls
{
    /// <summary>
    /// Reusable dark-themed settings card pairing a title and subtitle with an accessible ToggleSwitch
    /// (wired via AutomationProperties.LabeledBy and AutomationProperties.FullDescription)
    /// and optional footer content.
    /// </summary>
    public sealed partial class SettingsToggleCard : UserControl
    {
        public static readonly DependencyProperty TitleProperty =
            DependencyProperty.Register(
                nameof(Title),
                typeof(string),
                typeof(SettingsToggleCard),
                new PropertyMetadata(string.Empty));

        public static readonly DependencyProperty SubtitleProperty =
            DependencyProperty.Register(
                nameof(Subtitle),
                typeof(string),
                typeof(SettingsToggleCard),
                new PropertyMetadata(string.Empty, OnSubtitleChanged));

        public static readonly DependencyProperty IsOnProperty =
            DependencyProperty.Register(
                nameof(IsOn),
                typeof(bool),
                typeof(SettingsToggleCard),
                new PropertyMetadata(false, OnIsOnChanged));

        public static readonly DependencyProperty CardBorderBrushProperty =
            DependencyProperty.Register(
                nameof(CardBorderBrush),
                typeof(Brush),
                typeof(SettingsToggleCard),
                new PropertyMetadata(null, OnCardBorderBrushChanged));

        public static readonly DependencyProperty CardPaddingProperty =
            DependencyProperty.Register(
                nameof(CardPadding),
                typeof(Thickness),
                typeof(SettingsToggleCard),
                new PropertyMetadata(new Thickness(14, 8, 14, 8), OnCardPaddingChanged));

        public static readonly DependencyProperty FooterContentProperty =
            DependencyProperty.Register(
                nameof(FooterContent),
                typeof(object),
                typeof(SettingsToggleCard),
                new PropertyMetadata(null, OnFooterContentChanged));

        public static readonly DependencyProperty HeadingLevelProperty =
            DependencyProperty.Register(
                nameof(HeadingLevel),
                typeof(AutomationHeadingLevel),
                typeof(SettingsToggleCard),
                new PropertyMetadata(AutomationHeadingLevel.Level3));

        public event RoutedEventHandler Toggled;

        public SettingsToggleCard()
        {
            InitializeComponent();
            UpdateSubtitleVisibility();
        }

        public string Title
        {
            get => (string)GetValue(TitleProperty);
            set => SetValue(TitleProperty, value);
        }

        public string Subtitle
        {
            get => (string)GetValue(SubtitleProperty);
            set => SetValue(SubtitleProperty, value);
        }

        public bool IsOn
        {
            get => (bool)GetValue(IsOnProperty);
            set => SetValue(IsOnProperty, value);
        }

        public Brush CardBorderBrush
        {
            get => (Brush)GetValue(CardBorderBrushProperty);
            set => SetValue(CardBorderBrushProperty, value);
        }

        public Thickness CardPadding
        {
            get => (Thickness)GetValue(CardPaddingProperty);
            set => SetValue(CardPaddingProperty, value);
        }

        public object FooterContent
        {
            get => GetValue(FooterContentProperty);
            set => SetValue(FooterContentProperty, value);
        }

        public AutomationHeadingLevel HeadingLevel
        {
            get => (AutomationHeadingLevel)GetValue(HeadingLevelProperty);
            set => SetValue(HeadingLevelProperty, value);
        }

        private static void OnIsOnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is SettingsToggleCard card && card.CardToggleSwitch != null && e.NewValue is bool isOn)
            {
                if (card.CardToggleSwitch.IsOn != isOn)
                {
                    card.CardToggleSwitch.IsOn = isOn;
                }
            }
        }

        private static void OnCardBorderBrushChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is SettingsToggleCard card && card.CardBorder != null && e.NewValue is Brush brush)
            {
                card.CardBorder.BorderBrush = brush;
            }
        }

        private static void OnCardPaddingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is SettingsToggleCard card && card.CardBorder != null && e.NewValue is Thickness padding)
            {
                card.CardBorder.Padding = padding;
            }
        }

        private static void OnFooterContentChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is SettingsToggleCard card && card.FooterPresenter != null)
            {
                card.FooterPresenter.Content = e.NewValue;
                card.FooterPresenter.Visibility = e.NewValue != null ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        private static void OnSubtitleChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is SettingsToggleCard card)
            {
                card.UpdateSubtitleVisibility();
            }
        }

        private void UpdateSubtitleVisibility()
        {
            if (SubtitleTextBlock != null)
            {
                SubtitleTextBlock.Visibility = string.IsNullOrWhiteSpace(Subtitle)
                    ? Visibility.Collapsed
                    : Visibility.Visible;
            }
        }

        private void CardToggleSwitch_Toggled(object sender, RoutedEventArgs e)
        {
            if (CardToggleSwitch != null && IsOn != CardToggleSwitch.IsOn)
            {
                IsOn = CardToggleSwitch.IsOn;
            }
            Toggled?.Invoke(this, e);
        }
    }
}
