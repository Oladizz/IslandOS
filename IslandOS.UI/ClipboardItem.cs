using System;
using System.ComponentModel;
#if !ISLANDOS_NO_WINRT
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
#endif

namespace IslandOS.UI
{
    public partial class ClipboardItem : INotifyPropertyChanged, IClipboardFilterable
    {
        public string Id { get; set; } = Guid.NewGuid().ToString();

        private string _text = "";
        private string _cachedOneLineText;
        internal int FormatInvocationCount { get; private set; }

        public string Text
        {
            get => _text;
            set
            {
                if (_text != value)
                {
                    _text = value;
                    _cachedOneLineText = null;
                    Notify(nameof(Text));
                    Notify(nameof(DisplayText));
                }
            }
        }
        public string SourceApp { get; set; } = "";
        public string TimeString { get; set; } = "";
        public bool IsImage { get; set; } = false;
        public string ImagePath { get; set; } = "";
        public string ImageDimensions { get; set; } = "";
#if !ISLANDOS_NO_WINRT
        public BitmapImage ImagePreviewSource { get; set; }

        public Visibility HasSourceAppVisibility => string.IsNullOrWhiteSpace(SourceApp) ? Visibility.Collapsed : Visibility.Visible;
        public Visibility ImageThumbnailVisibility => (IsImage && !IsMasked) ? Visibility.Visible : Visibility.Collapsed;
        public Visibility TextBadgeVisibility => (IsImage && !IsMasked) ? Visibility.Collapsed : Visibility.Visible;
#endif

        private bool _isPinned;
        public bool IsPinned
        {
            get => _isPinned;
            set
            {
                _isPinned = value;
                Notify(nameof(IsPinned));
#if !ISLANDOS_NO_WINRT
                Notify(nameof(PinBackground));
                Notify(nameof(PinForeground));
#endif
                Notify(nameof(PinAccessibleName));
            }
        }

        private bool _isMasked;
        public bool IsMasked
        {
            get => _isMasked;
            set
            {
                _isMasked = value;
                Notify(nameof(IsMasked));
                Notify(nameof(DisplayText));
#if !ISLANDOS_NO_WINRT
                Notify(nameof(ImageThumbnailVisibility));
                Notify(nameof(TextBadgeVisibility));
#endif
                Notify(nameof(MaskAccessibleName));
                Notify(nameof(PinAccessibleName));
                Notify(nameof(DeleteAccessibleName));
#if !ISLANDOS_NO_WINRT
                Notify(nameof(ThumbnailAccessibleName));
                Notify(nameof(ThumbnailAccessibilityView));
#endif
            }
        }

        private string AccessibleItemSummary
        {
            get
            {
                if (_isMasked) return "masked clipboard item";
                string summary = DisplayText;
                if (string.IsNullOrWhiteSpace(summary)) return "clipboard item";
                return summary.Length > 48 ? summary.Substring(0, 48) + "…" : summary;
            }
        }

        public string MaskAccessibleName => _isMasked
            ? "Unmask clipboard item"
            : $"Mask clipboard item: {AccessibleItemSummary}";

        public string PinAccessibleName => _isPinned
            ? $"Unpin clipboard item: {AccessibleItemSummary}"
            : $"Pin clipboard item: {AccessibleItemSummary}";

        public string DeleteAccessibleName => $"Delete clipboard item: {AccessibleItemSummary}";

#if !ISLANDOS_NO_WINRT
        public string ThumbnailAccessibleName => (IsImage && !_isMasked && ImagePreviewSource != null)
            ? $"Clipboard image preview: {DisplayText}"
            : string.Empty;

        public AccessibilityView ThumbnailAccessibilityView => (IsImage && !_isMasked && ImagePreviewSource != null)
            ? AccessibilityView.Content
            : AccessibilityView.Raw;
#endif

        private static string FormatStrictlyOneLine(string raw)
        {
            return ClipboardTextFormatter.FormatStrictlyOneLine(raw);
        }

        private string GetCachedOneLineText()
        {
            if (_cachedOneLineText == null)
            {
                FormatInvocationCount++;
                _cachedOneLineText = FormatStrictlyOneLine(_text);
            }
            return _cachedOneLineText;
        }

        public string DisplayText
        {
            get
            {
                if (_isMasked) return "••••••••••••••••••••";
                if (IsImage)
                {
                    return !string.IsNullOrWhiteSpace(ImageDimensions)
                        ? $"Copied Image ({ImageDimensions})"
                        : (string.IsNullOrWhiteSpace(Text) ? "Copied Image" : GetCachedOneLineText());
                }
                return GetCachedOneLineText();
            }
        }

        public string BadgeGlyph { get; set; } = "\uE8C8";

#if !ISLANDOS_NO_WINRT
        private static readonly SolidColorBrush PinBgActive = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 245, 158, 11));
        private static readonly SolidColorBrush PinBgIdle = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 30, 41, 59));
        private static readonly SolidColorBrush PinFgActive = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 11, 12, 16));
        private static readonly SolidColorBrush PinFgIdle = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 148, 163, 184));
        private static readonly SolidColorBrush BadgeImage = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 6, 182, 212));
        private static readonly SolidColorBrush BadgeUrl = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 37, 99, 235));
        private static readonly SolidColorBrush BadgeCode = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 147, 51, 234));
        private static readonly SolidColorBrush BadgeText = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 8, 145, 178));

        public SolidColorBrush PinBackground => _isPinned ? PinBgActive : PinBgIdle;
        public SolidColorBrush PinForeground => _isPinned ? PinFgActive : PinFgIdle;

        public SolidColorBrush BadgeBrush { get; set; } = BadgeImage;

        public void EnsureImagePreviewLoaded(bool imageFileVerified = false)
        {
            if (!IsImage || _isMasked || ImagePreviewSource != null) return;
            try
            {
                if (!string.IsNullOrWhiteSpace(ImagePath) && (imageFileVerified || File.Exists(ImagePath)))
                {
                    var bmp = new BitmapImage { DecodePixelHeight = 56 };
                    bmp.UriSource = new Uri(ImagePath);
                    ImagePreviewSource = bmp;
                    Notify(nameof(ImagePreviewSource));
                    Notify(nameof(ThumbnailAccessibleName));
                    Notify(nameof(ThumbnailAccessibilityView));
                }
            }
            catch { }
        }

        public void ReleaseImagePreview()
        {
            if (!IsImage || ImagePreviewSource == null) return;
            ImagePreviewSource = null;
            Notify(nameof(ImagePreviewSource));
            Notify(nameof(ThumbnailAccessibleName));
            Notify(nameof(ThumbnailAccessibilityView));
        }

        public void ComputeVisuals(bool imageFileVerified = false, bool loadThumbnail = false)
        {
            if (IsImage)
            {
                BadgeBrush = BadgeImage;
                BadgeGlyph = "\uEB9F";
                if (loadThumbnail)
                {
                    EnsureImagePreviewLoaded(imageFileVerified);
                }
                return;
            }

            string t = Text?.Trim() ?? "";
            var hexMatch = Regex.Match(t, @"^#([0-9A-Fa-f]{6})$");
            if (hexMatch.Success)
            {
                string hex = hexMatch.Groups[1].Value;
                byte r = Convert.ToByte(hex.Substring(0, 2), 16);
                byte g = Convert.ToByte(hex.Substring(2, 2), 16);
                byte b = Convert.ToByte(hex.Substring(4, 2), 16);
                BadgeBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, r, g, b));
                BadgeGlyph = "";
                return;
            }

            if (t.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || t.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                BadgeBrush = BadgeUrl;
                BadgeGlyph = "\uE71B";
                return;
            }

            if (t.Contains("=") || t.Contains("{") || t.Contains("function") || t.Contains("public "))
            {
                BadgeBrush = BadgeCode;
                BadgeGlyph = "\uE943";
                return;
            }

            BadgeBrush = BadgeText;
            BadgeGlyph = "\uE8C8";
        }
#endif

        public event PropertyChangedEventHandler PropertyChanged;
        private void Notify(string prop) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
    }
}
