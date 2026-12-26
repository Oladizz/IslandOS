using Microsoft.UI.Xaml;

namespace IslandOS.UI
{
    public static class IslandStyling
    {
        public static readonly DependencyProperty SkipDepthStylingProperty =
            DependencyProperty.RegisterAttached(
                "SkipDepthStyling",
                typeof(bool),
                typeof(IslandStyling),
                new PropertyMetadata(false));

        public static bool GetSkipDepthStyling(DependencyObject obj) =>
            obj != null && (bool)obj.GetValue(SkipDepthStylingProperty);

        public static void SetSkipDepthStyling(DependencyObject obj, bool value) =>
            obj?.SetValue(SkipDepthStylingProperty, value);
    }
}
