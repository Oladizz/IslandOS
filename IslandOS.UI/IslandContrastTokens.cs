using System;

namespace IslandOS.UI
{
    /// <summary>
    /// Platform-neutral ARGB color value used by contrast-verified dark-mode tokens
    /// and 3D bevel rim calculations so WCAG 2.2 SC 1.4.11 checks can be unit-tested
    /// without WinRT dependencies.
    /// </summary>
    public readonly struct ContrastColor : IEquatable<ContrastColor>
    {
        public byte A { get; }
        public byte R { get; }
        public byte G { get; }
        public byte B { get; }

        public ContrastColor(byte a, byte r, byte g, byte b)
        {
            A = a;
            R = r;
            G = g;
            B = b;
        }

        public bool Equals(ContrastColor other) =>
            A == other.A && R == other.R && G == other.G && B == other.B;

        public override bool Equals(object obj) => obj is ContrastColor other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(A, R, G, B);

        public override string ToString() => $"#{A:X2}{R:X2}{G:X2}{B:X2}";

#if !ISLANDOS_NO_WINRT
        public Windows.UI.Color ToWinUiColor() => Windows.UI.Color.FromArgb(A, R, G, B);

        public static ContrastColor FromWinUiColor(Windows.UI.Color color) =>
            new ContrastColor(color.A, color.R, color.G, color.B);
#endif
    }

    /// <summary>
    /// Centralized WCAG 2.2 SC 1.4.11 (>= 3.0:1) dark-mode color tokens and bevel rim
    /// helpers shared across code-behind styling and XAML token verification tests.
    /// Values mirror <c>HighContrastDarkTokens.xaml</c>.
    /// </summary>
    public static class IslandContrastTokens
    {
        // Reference dark surfaces in IslandOS.UI
        public static readonly ContrastColor ShellBackground = new ContrastColor(0xFF, 0x00, 0x00, 0x00);
        public static readonly ContrastColor MetricCardLegacyBackground = new ContrastColor(0xFF, 0x0C, 0x0D, 0x10);
        public static readonly ContrastColor InputBackground = new ContrastColor(0xFF, 0x11, 0x13, 0x17);
        public static readonly ContrastColor PomodoroCardLegacyBackground = new ContrastColor(0xFF, 0x14, 0x11, 0x0B);
        public static readonly ContrastColor CardBackground = new ContrastColor(0xFF, 0x14, 0x16, 0x1A);
        public static readonly ContrastColor SecondaryButtonBackground = new ContrastColor(0xFF, 0x18, 0x1A, 0x1F);
        public static readonly ContrastColor DefaultButtonBackground = new ContrastColor(0xFF, 0x1E, 0x20, 0x26);
        public static readonly ContrastColor RecordingPillButtonBackground = new ContrastColor(0xFF, 0x22, 0x24, 0x29);
        public static readonly ContrastColor ActiveButtonBackground = new ContrastColor(0xFF, 0x24, 0x26, 0x2C);

        // Focus indicator tokens
        public static readonly ContrastColor FocusPrimary = new ContrastColor(0xFF, 0xFF, 0xFF, 0xFF);
        public static readonly ContrastColor FocusSecondary = new ContrastColor(0xFF, 0x00, 0x00, 0x00);

        // Shared non-text boundary tokens (neutral borders transparent for borderless dark UI)
        public static readonly ContrastColor InputBorder = new ContrastColor(0x00, 0x00, 0x00, 0x00);
        public static readonly ContrastColor InputBorderPointerOver = new ContrastColor(0x00, 0x00, 0x00, 0x00);
        public static readonly ContrastColor InputBorderFocused = new ContrastColor(0xFF, 0x38, 0xBD, 0xF8);

        public static readonly ContrastColor ControlBorder = new ContrastColor(0x00, 0x00, 0x00, 0x00);
        public static readonly ContrastColor ControlBorderActive = new ContrastColor(0x00, 0x00, 0x00, 0x00);
        public static readonly ContrastColor CardBorder = new ContrastColor(0x00, 0x00, 0x00, 0x00);

        public static readonly ContrastColor TrackBackground = new ContrastColor(0xFF, 0x6B, 0x72, 0x80);
        public static readonly ContrastColor PomodoroSessionRing = new ContrastColor(0xFF, 0xD9, 0x8A, 0x16);

        public static readonly ContrastColor UnselectedTabBackground = new ContrastColor(0xFF, 0x14, 0x16, 0x1A);
        public static readonly ContrastColor UnselectedTabBorder = new ContrastColor(0x00, 0x00, 0x00, 0x00);

        // Semantic accent border tokens
        public static readonly ContrastColor AccentEmeraldBorder = new ContrastColor(0xFF, 0x2D, 0xD4, 0x82);
        public static readonly ContrastColor AccentTealBorder = new ContrastColor(0xFF, 0x2D, 0xD4, 0xBF);
        public static readonly ContrastColor AccentCyanBorder = new ContrastColor(0xFF, 0x22, 0xD3, 0xEE);
        public static readonly ContrastColor AccentSkyBorder = new ContrastColor(0xFF, 0x38, 0xBD, 0xF8);
        public static readonly ContrastColor AccentAmberBorder = new ContrastColor(0xFF, 0xF5, 0x9E, 0x0B);
        public static readonly ContrastColor AccentRedBorder = new ContrastColor(0xFF, 0xF8, 0x71, 0x71);
        public static readonly ContrastColor AccentPinkBorder = new ContrastColor(0xFF, 0xF4, 0x72, 0xB6);

        // Neutral top-lit bevel stops (opaque; 3.70:1 to 6.33:1 vs #24262C, 5.13:1 to 8.79:1 vs #000000)
        public static readonly ContrastColor NeutralBevelTop = new ContrastColor(0xFF, 0xA0, 0xA8, 0xB8);
        public static readonly ContrastColor NeutralBevelMid = new ContrastColor(0xFF, 0x85, 0x8E, 0x9E);
        public static readonly ContrastColor NeutralBevelBottom = new ContrastColor(0xFF, 0x75, 0x7E, 0x8E);

        /// <summary>
        /// Computes top, middle, and bottom gradient stops for 3D bevel button and tab borders.
        /// Every returned stop is opaque and guaranteed to achieve at least 3.0:1 WCAG 2.2
        /// contrast against dark control surfaces up to <see cref="ActiveButtonBackground"/> (#24262C)
        /// and <see cref="ShellBackground"/> (#000000).
        /// </summary>
        public static (ContrastColor TopRim, ContrastColor MidRim, ContrastColor BottomRim) ComputeBevelRimStops(
            ContrastColor? accentTint = null)
        {
            if (!accentTint.HasValue)
            {
                return (NeutralBevelTop, NeutralBevelMid, NeutralBevelBottom);
            }

            ContrastColor accent = new ContrastColor(0xFF, accentTint.Value.R, accentTint.Value.G, accentTint.Value.B);

            // Preserve top-lit 3D hierarchy while ensuring all three stops exceed 3.0:1 on dark surfaces.
            ContrastColor topCandidate = LerpColor(accent, FocusPrimary, 0.32);
            ContrastColor midCandidate = LerpColor(accent, NeutralBevelMid, 0.18);
            ContrastColor botCandidate = LerpColor(accent, NeutralBevelBottom, 0.35);

            ContrastColor topRim = EnsureMinContrast(topCandidate, ActiveButtonBackground, 3.6);
            ContrastColor midRim = EnsureMinContrast(midCandidate, ActiveButtonBackground, 3.3);
            ContrastColor botRim = EnsureMinContrast(botCandidate, ActiveButtonBackground, 3.1);

            return (topRim, midRim, botRim);
        }

        public static double ComputeRelativeLuminance(byte r, byte g, byte b)
        {
            static double ToLinear(byte channel)
            {
                double s = channel / 255.0;
                return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
            }

            return 0.2126 * ToLinear(r) + 0.7152 * ToLinear(g) + 0.0722 * ToLinear(b);
        }

        public static ContrastColor AlphaBlendOver(ContrastColor foreground, ContrastColor background)
        {
            if (foreground.A == 255)
            {
                return foreground;
            }

            double alpha = foreground.A / 255.0;
            byte r = (byte)Math.Round(foreground.R * alpha + background.R * (1.0 - alpha));
            byte g = (byte)Math.Round(foreground.G * alpha + background.G * (1.0 - alpha));
            byte b = (byte)Math.Round(foreground.B * alpha + background.B * (1.0 - alpha));
            return new ContrastColor(255, r, g, b);
        }

        public static double ComputeContrastRatio(ContrastColor foreground, ContrastColor background)
        {
            ContrastColor blended = AlphaBlendOver(foreground, background);
            double l1 = ComputeRelativeLuminance(blended.R, blended.G, blended.B);
            double l2 = ComputeRelativeLuminance(background.R, background.G, background.B);
            double lighter = Math.Max(l1, l2);
            double darker = Math.Min(l1, l2);
            return (lighter + 0.05) / (darker + 0.05);
        }

        private static ContrastColor LerpColor(ContrastColor from, ContrastColor to, double t)
        {
            byte r = (byte)Math.Clamp(Math.Round(from.R + (to.R - from.R) * t), 0, 255);
            byte g = (byte)Math.Clamp(Math.Round(from.G + (to.G - from.G) * t), 0, 255);
            byte b = (byte)Math.Clamp(Math.Round(from.B + (to.B - from.B) * t), 0, 255);
            return new ContrastColor(255, r, g, b);
        }

        private static ContrastColor EnsureMinContrast(
            ContrastColor color,
            ContrastColor background,
            double minContrastRatio)
        {
            if (ComputeContrastRatio(color, background) >= minContrastRatio)
            {
                return color;
            }

            double low = 0.0;
            double high = 1.0;
            ContrastColor best = FocusPrimary;

            for (int i = 0; i < 12; i++)
            {
                double mid = (low + high) * 0.5;
                ContrastColor candidate = LerpColor(color, FocusPrimary, mid);
                if (ComputeContrastRatio(candidate, background) >= minContrastRatio)
                {
                    best = candidate;
                    high = mid;
                }
                else
                {
                    low = mid;
                }
            }

            return best;
        }
    }
}
