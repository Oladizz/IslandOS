using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace IslandOS.UI
{
    public enum ColorFormatMode
    {
        Hex = 0,
        Rgb = 1,
        Hsl = 2
    }

    public readonly record struct RgbColor(byte R, byte G, byte B);

    public readonly record struct HslColor(int H, int S, int L);

    public readonly record struct VirtualDesktopBounds(int X, int Y, int Width, int Height)
    {
        public int Right => X + Width;
        public int Bottom => Y + Height;
        public bool IsValid => Width > 0 && Height > 0;
    }

    /// <summary>
    /// Pure color math and formatting helpers for the frozen-frame pixel loupe.
    /// </summary>
    public static class ColorPickerColorMath
    {
        private static readonly Regex HexRegex = new Regex(
            @"^#([0-9A-Fa-f]{6})$",
            RegexOptions.Compiled);

        private static readonly Regex RgbRegex = new Regex(
            @"^rgb\(\s*(\d{1,3})\s*,\s*(\d{1,3})\s*,\s*(\d{1,3})\s*\)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex HslRegex = new Regex(
            @"^hsl\(\s*(\d{1,3})\s*,\s*(\d{1,3})%\s*,\s*(\d{1,3})%\s*\)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static string ToHex(RgbColor color) =>
            $"#{color.R:X2}{color.G:X2}{color.B:X2}";

        public static string ToRgbString(RgbColor color) =>
            $"rgb({color.R}, {color.G}, {color.B})";

        public static HslColor ToHsl(RgbColor color)
        {
            double r = color.R / 255.0;
            double g = color.G / 255.0;
            double b = color.B / 255.0;

            double max = Math.Max(r, Math.Max(g, b));
            double min = Math.Min(r, Math.Min(g, b));
            double delta = max - min;

            double l = (max + min) / 2.0;
            double h = 0.0;
            double s = 0.0;

            if (delta > 1e-9)
            {
                s = l > 0.5
                    ? delta / (2.0 - max - min)
                    : delta / (max + min);

                if (Math.Abs(max - r) < 1e-9)
                {
                    h = ((g - b) / delta) + (g < b ? 6.0 : 0.0);
                }
                else if (Math.Abs(max - g) < 1e-9)
                {
                    h = ((b - r) / delta) + 2.0;
                }
                else
                {
                    h = ((r - g) / delta) + 4.0;
                }

                h *= 60.0;
            }

            int hDeg = (int)Math.Round(h, MidpointRounding.AwayFromZero) % 360;
            if (hDeg < 0) hDeg += 360;
            int sPct = Math.Clamp((int)Math.Round(s * 100.0, MidpointRounding.AwayFromZero), 0, 100);
            int lPct = Math.Clamp((int)Math.Round(l * 100.0, MidpointRounding.AwayFromZero), 0, 100);
            return new HslColor(hDeg, sPct, lPct);
        }

        public static string ToHslString(RgbColor color)
        {
            HslColor hsl = ToHsl(color);
            return $"hsl({hsl.H}, {hsl.S}%, {hsl.L}%)";
        }

        public static string FormatColor(RgbColor color, ColorFormatMode format) => format switch
        {
            ColorFormatMode.Rgb => ToRgbString(color),
            ColorFormatMode.Hsl => ToHslString(color),
            _ => ToHex(color)
        };

        public static string GetFormatLabel(ColorFormatMode format) => format switch
        {
            ColorFormatMode.Rgb => "RGB",
            ColorFormatMode.Hsl => "HSL",
            _ => "HEX"
        };

        public static ColorFormatMode NextFormat(ColorFormatMode format) => format switch
        {
            ColorFormatMode.Hex => ColorFormatMode.Rgb,
            ColorFormatMode.Rgb => ColorFormatMode.Hsl,
            _ => ColorFormatMode.Hex
        };

        public static ColorFormatMode PreviousFormat(ColorFormatMode format) => format switch
        {
            ColorFormatMode.Hex => ColorFormatMode.Hsl,
            ColorFormatMode.Rgb => ColorFormatMode.Hex,
            _ => ColorFormatMode.Rgb
        };

        public static bool TryParseColorString(string text, out RgbColor color)
        {
            color = default;
            if (string.IsNullOrWhiteSpace(text)) return false;

            string trimmed = text.Trim();

            var hexMatch = HexRegex.Match(trimmed);
            if (hexMatch.Success)
            {
                string hex = hexMatch.Groups[1].Value;
                byte r = Convert.ToByte(hex.Substring(0, 2), 16);
                byte g = Convert.ToByte(hex.Substring(2, 2), 16);
                byte b = Convert.ToByte(hex.Substring(4, 2), 16);
                color = new RgbColor(r, g, b);
                return true;
            }

            var rgbMatch = RgbRegex.Match(trimmed);
            if (rgbMatch.Success)
            {
                if (int.TryParse(rgbMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int r) &&
                    int.TryParse(rgbMatch.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int g) &&
                    int.TryParse(rgbMatch.Groups[3].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int b) &&
                    r is >= 0 and <= 255 && g is >= 0 and <= 255 && b is >= 0 and <= 255)
                {
                    color = new RgbColor((byte)r, (byte)g, (byte)b);
                    return true;
                }
                return false;
            }

            var hslMatch = HslRegex.Match(trimmed);
            if (hslMatch.Success)
            {
                if (int.TryParse(hslMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int h) &&
                    int.TryParse(hslMatch.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int s) &&
                    int.TryParse(hslMatch.Groups[3].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int l) &&
                    h is >= 0 and <= 360 && s is >= 0 and <= 100 && l is >= 0 and <= 100)
                {
                    color = FromHsl(h % 360, s, l);
                    return true;
                }
                return false;
            }

            return false;
        }

        public static RgbColor FromHsl(int hDegrees, int sPercent, int lPercent)
        {
            double h = ((hDegrees % 360) + 360) % 360;
            double s = Math.Clamp(sPercent, 0, 100) / 100.0;
            double l = Math.Clamp(lPercent, 0, 100) / 100.0;

            double c = (1.0 - Math.Abs(2.0 * l - 1.0)) * s;
            double x = c * (1.0 - Math.Abs(((h / 60.0) % 2.0) - 1.0));
            double m = l - c / 2.0;

            double r1, g1, b1;
            if (h < 60) { r1 = c; g1 = x; b1 = 0; }
            else if (h < 120) { r1 = x; g1 = c; b1 = 0; }
            else if (h < 180) { r1 = 0; g1 = c; b1 = x; }
            else if (h < 240) { r1 = 0; g1 = x; b1 = c; }
            else if (h < 300) { r1 = x; g1 = 0; b1 = c; }
            else { r1 = c; g1 = 0; b1 = x; }

            byte r = (byte)Math.Clamp((int)Math.Round((r1 + m) * 255.0, MidpointRounding.AwayFromZero), 0, 255);
            byte g = (byte)Math.Clamp((int)Math.Round((g1 + m) * 255.0, MidpointRounding.AwayFromZero), 0, 255);
            byte b = (byte)Math.Clamp((int)Math.Round((b1 + m) * 255.0, MidpointRounding.AwayFromZero), 0, 255);
            return new RgbColor(r, g, b);
        }
    }

    /// <summary>
    /// Owns a frozen virtual-desktop BGRA8 snapshot buffer and supports O(1) pixel sampling,
    /// per-monitor slice extraction, magnified loupe rendering, and immediate buffer disposal.
    /// </summary>
    public sealed partial class ColorPickerSnapshot : IDisposable
    {
        private byte[] _bgraPixels;
        private bool _disposed;

        public int OriginX { get; }
        public int OriginY { get; }
        public int Width { get; }
        public int Height { get; }
        public bool IsDisposed => _disposed;
        public long RetainedByteCount => _disposed || _bgraPixels == null ? 0L : _bgraPixels.LongLength;

        public ColorPickerSnapshot(int originX, int originY, int width, int height, byte[] bgraPixels)
        {
            if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
            if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));
            if (bgraPixels == null) throw new ArgumentNullException(nameof(bgraPixels));

            long expectedBytes = (long)width * height * 4L;
            if (bgraPixels.LongLength < expectedBytes)
            {
                throw new ArgumentException($"Expected at least {expectedBytes} BGRA bytes, got {bgraPixels.LongLength}.", nameof(bgraPixels));
            }

            OriginX = originX;
            OriginY = originY;
            Width = width;
            Height = height;
            _bgraPixels = bgraPixels;
        }

        public bool TrySamplePixel(int screenX, int screenY, out RgbColor color)
        {
            color = default;
            if (_disposed || _bgraPixels == null) return false;

            int localX = Math.Clamp(screenX - OriginX, 0, Width - 1);
            int localY = Math.Clamp(screenY - OriginY, 0, Height - 1);
            int idx = (localY * Width + localX) * 4;

            byte b = _bgraPixels[idx];
            byte g = _bgraPixels[idx + 1];
            byte r = _bgraPixels[idx + 2];
            color = new RgbColor(r, g, b);
            return true;
        }

        /// <summary>
        /// Copies a rectangular monitor slice from the virtual-desktop BGRA buffer into destination,
        /// clamping out-of-bounds pixels to black with full alpha.
        /// </summary>
        public bool CopyRegionBgra(int regionX, int regionY, int regionW, int regionH, byte[] destination)
        {
            if (_disposed || _bgraPixels == null || regionW <= 0 || regionH <= 0 || destination == null)
            {
                return false;
            }

            long neededBytes = (long)regionW * regionH * 4L;
            if (destination.LongLength < neededBytes)
            {
                return false;
            }

            int srcStride = Width * 4;
            int dstStride = regionW * 4;

            for (int row = 0; row < regionH; row++)
            {
                int srcY = regionY + row - OriginY;
                int dstRowOffset = row * dstStride;

                if (srcY < 0 || srcY >= Height)
                {
                    Array.Clear(destination, dstRowOffset, dstStride);
                    for (int col = 0; col < regionW; col++)
                    {
                        destination[dstRowOffset + col * 4 + 3] = 255;
                    }
                    continue;
                }

                int srcXStart = regionX - OriginX;
                if (srcXStart >= 0 && srcXStart + regionW <= Width)
                {
                    int srcOffset = srcY * srcStride + srcXStart * 4;
                    Buffer.BlockCopy(_bgraPixels, srcOffset, destination, dstRowOffset, dstStride);
                    // Force opaque alpha so frozen desktop never shows transparency artifacts.
                    for (int col = 0; col < regionW; col++)
                    {
                        destination[dstRowOffset + col * 4 + 3] = 255;
                    }
                }
                else
                {
                    for (int col = 0; col < regionW; col++)
                    {
                        int srcX = srcXStart + col;
                        int dstIdx = dstRowOffset + col * 4;
                        if (srcX >= 0 && srcX < Width)
                        {
                            int srcIdx = srcY * srcStride + srcX * 4;
                            destination[dstIdx] = _bgraPixels[srcIdx];
                            destination[dstIdx + 1] = _bgraPixels[srcIdx + 1];
                            destination[dstIdx + 2] = _bgraPixels[srcIdx + 2];
                            destination[dstIdx + 3] = 255;
                        }
                        else
                        {
                            destination[dstIdx] = 0;
                            destination[dstIdx + 1] = 0;
                            destination[dstIdx + 2] = 0;
                            destination[dstIdx + 3] = 255;
                        }
                    }
                }
            }

            return true;
        }

        /// <summary>
        /// Renders a nearest-neighbor magnified pixel grid (gridCells x gridCells, each cellPixels x cellPixels)
        /// centered on (centerScreenX, centerScreenY) into destination BGRA buffer with grid lines
        /// and a dual-contrast center pixel highlight box.
        /// </summary>
        public bool RenderMagnifiedLoupeBgra(
            int centerScreenX,
            int centerScreenY,
            int gridCells,
            int cellPixels,
            byte[] destination)
        {
            if (_disposed || _bgraPixels == null || gridCells <= 0 || cellPixels <= 1 || destination == null)
            {
                return false;
            }

            int outSize = gridCells * cellPixels;
            long requiredBytes = (long)outSize * outSize * 4L;
            if (destination.LongLength < requiredBytes)
            {
                return false;
            }

            int half = gridCells / 2;

            for (int gy = 0; gy < gridCells; gy++)
            {
                int sampleY = centerScreenY + (gy - half);
                int srcY = sampleY - OriginY;
                bool yInBounds = srcY >= 0 && srcY < Height;

                for (int gx = 0; gx < gridCells; gx++)
                {
                    int sampleX = centerScreenX + (gx - half);
                    int srcX = sampleX - OriginX;

                    byte r = 12, g = 14, b = 18;
                    if (yInBounds && srcX >= 0 && srcX < Width)
                    {
                        int srcIdx = (srcY * Width + srcX) * 4;
                        b = _bgraPixels[srcIdx];
                        g = _bgraPixels[srcIdx + 1];
                        r = _bgraPixels[srcIdx + 2];
                    }

                    bool isCenter = gx == half && gy == half;
                    int cellTop = gy * cellPixels;
                    int cellLeft = gx * cellPixels;

                    for (int py = 0; py < cellPixels; py++)
                    {
                        int outY = cellTop + py;
                        int rowOffset = outY * outSize * 4;

                        for (int px = 0; px < cellPixels; px++)
                        {
                            int outX = cellLeft + px;
                            int dstIdx = rowOffset + outX * 4;

                            byte pr = r, pg = g, pb = b;

                            if (isCenter)
                            {
                                bool isOuterEdge = px == 0 || py == 0 || px == cellPixels - 1 || py == cellPixels - 1;
                                bool isInnerEdge = px == 1 || py == 1 || px == cellPixels - 2 || py == cellPixels - 2;
                                if (isOuterEdge)
                                {
                                    pr = 0; pg = 0; pb = 0;
                                }
                                else if (isInnerEdge)
                                {
                                    pr = 255; pg = 255; pb = 255;
                                }
                            }
                            else if (px == 0 || py == 0)
                            {
                                // Subtle grid line blended toward dark slate so it remains legible on both light & dark pixels.
                                pr = (byte)((r * 3 + 24) / 4);
                                pg = (byte)((g * 3 + 28) / 4);
                                pb = (byte)((b * 3 + 36) / 4);
                            }

                            destination[dstIdx] = pb;
                            destination[dstIdx + 1] = pg;
                            destination[dstIdx + 2] = pr;
                            destination[dstIdx + 3] = 255;
                        }
                    }
                }
            }

            return true;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _bgraPixels = null;
        }
    }

    /// <summary>
    /// Multi-monitor virtual desktop bounds, clamping, keyboard nudging,
    /// per-monitor DPI coordinate mapping, and loupe edge-flipping math.
    /// </summary>
    internal static class ColorPickerGeometry
    {
        public static VirtualDesktopBounds ComputeVirtualDesktopBounds(IReadOnlyList<DisplayMonitorInfo> monitors)
        {
            if (monitors == null || monitors.Count == 0)
            {
                return new VirtualDesktopBounds(0, 0, 0, 0);
            }

            int minX = int.MaxValue;
            int minY = int.MaxValue;
            int maxRight = int.MinValue;
            int maxBottom = int.MinValue;

            for (int i = 0; i < monitors.Count; i++)
            {
                DisplayMonitorInfo mon = monitors[i];
                if (mon.Width <= 0 || mon.Height <= 0) continue;

                if (mon.X < minX) minX = mon.X;
                if (mon.Y < minY) minY = mon.Y;
                if (mon.Right > maxRight) maxRight = mon.Right;
                if (mon.Bottom > maxBottom) maxBottom = mon.Bottom;
            }

            if (minX == int.MaxValue || maxRight <= minX || maxBottom <= minY)
            {
                return new VirtualDesktopBounds(0, 0, 0, 0);
            }

            return new VirtualDesktopBounds(minX, minY, maxRight - minX, maxBottom - minY);
        }

        /// <summary>
        /// Clamps a physical screen coordinate to the nearest valid pixel inside any connected monitor.
        /// Properly handles negative coordinates and L-shaped / non-rectangular monitor topologies.
        /// </summary>
        public static (int X, int Y) ClampToMonitors(
            int screenX,
            int screenY,
            IReadOnlyList<DisplayMonitorInfo> monitors)
        {
            if (monitors == null || monitors.Count == 0)
            {
                return (screenX, screenY);
            }

            for (int i = 0; i < monitors.Count; i++)
            {
                DisplayMonitorInfo m = monitors[i];
                if (m.Width <= 0 || m.Height <= 0) continue;
                if (m.ContainsPoint(screenX, screenY))
                {
                    return (screenX, screenY);
                }
            }

            long bestDistSq = long.MaxValue;
            int bestX = screenX;
            int bestY = screenY;

            for (int i = 0; i < monitors.Count; i++)
            {
                DisplayMonitorInfo m = monitors[i];
                if (m.Width <= 0 || m.Height <= 0) continue;

                int cx = Math.Clamp(screenX, m.X, m.Right - 1);
                int cy = Math.Clamp(screenY, m.Y, m.Bottom - 1);
                long dx = (long)screenX - cx;
                long dy = (long)screenY - cy;
                long distSq = dx * dx + dy * dy;

                if (distSq < bestDistSq)
                {
                    bestDistSq = distSq;
                    bestX = cx;
                    bestY = cy;
                }
            }

            return (bestX, bestY);
        }

        public static (int X, int Y) NudgePixel(
            int screenX,
            int screenY,
            int dx,
            int dy,
            IReadOnlyList<DisplayMonitorInfo> monitors)
        {
            return ClampToMonitors(screenX + dx, screenY + dy, monitors);
        }

        public static (double DipX, double DipY) PhysicalToMonitorDip(
            int screenX,
            int screenY,
            DisplayMonitorInfo monitor,
            double dpiScale)
        {
            double scale = IslandLayoutMath.NormalizeDpiScale(dpiScale);
            double localPhysX = Math.Clamp(screenX - monitor.X, 0, Math.Max(0, monitor.Width - 1));
            double localPhysY = Math.Clamp(screenY - monitor.Y, 0, Math.Max(0, monitor.Height - 1));
            return (localPhysX / scale, localPhysY / scale);
        }

        public static (double LeftDip, double TopDip) ComputeLoupePositionDip(
            double cursorDipX,
            double cursorDipY,
            double monitorDipW,
            double monitorDipH,
            double loupeDipW,
            double loupeDipH,
            double offsetDip = 22.0,
            double marginDip = 10.0)
        {
            double left = cursorDipX + offsetDip;
            if (left + loupeDipW + marginDip > monitorDipW)
            {
                left = cursorDipX - offsetDip - loupeDipW;
            }

            double top = cursorDipY + offsetDip;
            if (top + loupeDipH + marginDip > monitorDipH)
            {
                top = cursorDipY - offsetDip - loupeDipH;
            }

            double maxLeft = Math.Max(marginDip, monitorDipW - loupeDipW - marginDip);
            double maxTop = Math.Max(marginDip, monitorDipH - loupeDipH - marginDip);

            left = Math.Clamp(left, marginDip, maxLeft);
            top = Math.Clamp(top, marginDip, maxTop);
            return (left, top);
        }
    }
}
