using System;
using System.Collections.Generic;
using IslandOS.UI;
using Xunit;

namespace IslandOS.Tests
{
    public sealed class ColorPickerTests
    {
        [Theory]
        [InlineData(0, 0, 0, "#000000", "rgb(0, 0, 0)", "hsl(0, 0%, 0%)")]
        [InlineData(255, 255, 255, "#FFFFFF", "rgb(255, 255, 255)", "hsl(0, 0%, 100%)")]
        [InlineData(255, 0, 0, "#FF0000", "rgb(255, 0, 0)", "hsl(0, 100%, 50%)")]
        [InlineData(0, 255, 0, "#00FF00", "rgb(0, 255, 0)", "hsl(120, 100%, 50%)")]
        [InlineData(0, 0, 255, "#0000FF", "rgb(0, 0, 255)", "hsl(240, 100%, 50%)")]
        [InlineData(56, 189, 248, "#38BDF8", "rgb(56, 189, 248)", "hsl(198, 93%, 60%)")]
        [InlineData(128, 128, 128, "#808080", "rgb(128, 128, 128)", "hsl(0, 0%, 50%)")]
        [InlineData(245, 158, 11, "#F59E0B", "rgb(245, 158, 11)", "hsl(38, 92%, 50%)")]
        public void ColorPickerColorMath_FormatsHexRgbAndHslAccurately(
            byte r, byte g, byte b,
            string expectedHex,
            string expectedRgb,
            string expectedHsl)
        {
            var color = new RgbColor(r, g, b);

            Assert.Equal(expectedHex, ColorPickerColorMath.ToHex(color));
            Assert.Equal(expectedRgb, ColorPickerColorMath.ToRgbString(color));
            Assert.Equal(expectedHsl, ColorPickerColorMath.ToHslString(color));

            Assert.Equal(expectedHex, ColorPickerColorMath.FormatColor(color, ColorFormatMode.Hex));
            Assert.Equal(expectedRgb, ColorPickerColorMath.FormatColor(color, ColorFormatMode.Rgb));
            Assert.Equal(expectedHsl, ColorPickerColorMath.FormatColor(color, ColorFormatMode.Hsl));
        }

        [Fact]
        public void ColorPickerColorMath_CyclesFormatsForwardAndBackward()
        {
            Assert.Equal(ColorFormatMode.Rgb, ColorPickerColorMath.NextFormat(ColorFormatMode.Hex));
            Assert.Equal(ColorFormatMode.Hsl, ColorPickerColorMath.NextFormat(ColorFormatMode.Rgb));
            Assert.Equal(ColorFormatMode.Hex, ColorPickerColorMath.NextFormat(ColorFormatMode.Hsl));

            Assert.Equal(ColorFormatMode.Hsl, ColorPickerColorMath.PreviousFormat(ColorFormatMode.Hex));
            Assert.Equal(ColorFormatMode.Hex, ColorPickerColorMath.PreviousFormat(ColorFormatMode.Rgb));
            Assert.Equal(ColorFormatMode.Rgb, ColorPickerColorMath.PreviousFormat(ColorFormatMode.Hsl));

            Assert.Equal("HEX", ColorPickerColorMath.GetFormatLabel(ColorFormatMode.Hex));
            Assert.Equal("RGB", ColorPickerColorMath.GetFormatLabel(ColorFormatMode.Rgb));
            Assert.Equal("HSL", ColorPickerColorMath.GetFormatLabel(ColorFormatMode.Hsl));
        }

        [Theory]
        [InlineData("#38BDF8", 56, 189, 248)]
        [InlineData("#38bdf8", 56, 189, 248)]
        [InlineData("rgb(56, 189, 248)", 56, 189, 248)]
        [InlineData("RGB( 0 , 255 , 128 )", 0, 255, 128)]
        [InlineData("hsl(0, 100%, 50%)", 255, 0, 0)]
        [InlineData("hsl(120, 100%, 50%)", 0, 255, 0)]
        [InlineData("hsl(240, 100%, 50%)", 0, 0, 255)]
        public void ColorPickerColorMath_TryParseColorString_ParsesHexRgbAndHsl(
            string input, byte expectedR, byte expectedG, byte expectedB)
        {
            Assert.True(ColorPickerColorMath.TryParseColorString(input, out RgbColor parsed));
            Assert.Equal(new RgbColor(expectedR, expectedG, expectedB), parsed);
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("#FFF")]
        [InlineData("#GGGGGG")]
        [InlineData("rgb(256, 0, 0)")]
        [InlineData("hsl(400, 50%, 50%)")]
        [InlineData("not a color")]
        public void ColorPickerColorMath_TryParseColorString_RejectsInvalidStrings(string input)
        {
            Assert.False(ColorPickerColorMath.TryParseColorString(input, out _));
        }

        [Fact]
        public void ColorPickerSnapshot_SamplesPixelsAcrossNegativeVirtualOriginAndDisposesImmediately()
        {
            // 4x3 virtual desktop starting at (-1920, -100)
            const int originX = -1920;
            const int originY = -100;
            const int width = 4;
            const int height = 3;
            byte[] bgra = new byte[width * height * 4];

            // Set pixel (localX=2, localY=1) => screen (-1918, -99) to RGB(56, 189, 248) => BGRA(248, 189, 56, 255)
            int idx = (1 * width + 2) * 4;
            bgra[idx] = 248;
            bgra[idx + 1] = 189;
            bgra[idx + 2] = 56;
            bgra[idx + 3] = 255;

            var snapshot = new ColorPickerSnapshot(originX, originY, width, height, bgra);
            Assert.False(snapshot.IsDisposed);
            Assert.Equal(bgra.LongLength, snapshot.RetainedByteCount);

            Assert.True(snapshot.TrySamplePixel(-1918, -99, out RgbColor sampled));
            Assert.Equal(new RgbColor(56, 189, 248), sampled);
            Assert.Equal("#38BDF8", ColorPickerColorMath.ToHex(sampled));

            // Out-of-bounds coordinates clamp cleanly without throwing
            Assert.True(snapshot.TrySamplePixel(-5000, -5000, out _));
            Assert.True(snapshot.TrySamplePixel(5000, 5000, out _));

            // Loupe grid rendering succeeds and draws dual-contrast center highlight
            const int gridCells = 5;
            const int cellPixels = 6;
            byte[] loupeDst = new byte[gridCells * cellPixels * gridCells * cellPixels * 4];
            Assert.True(snapshot.RenderMagnifiedLoupeBgra(-1918, -99, gridCells, cellPixels, loupeDst));

            int outSize = gridCells * cellPixels;
            int centerCellOrigin = (gridCells / 2) * cellPixels;
            // Center interior pixel should match sampled RGB(56, 189, 248)
            int centerInteriorIdx = ((centerCellOrigin + 3) * outSize + (centerCellOrigin + 3)) * 4;
            Assert.Equal(248, loupeDst[centerInteriorIdx]);
            Assert.Equal(189, loupeDst[centerInteriorIdx + 1]);
            Assert.Equal(56, loupeDst[centerInteriorIdx + 2]);
            Assert.Equal(255, loupeDst[centerInteriorIdx + 3]);

            // Center outer border pixel should be black (0, 0, 0) and inner border white (255, 255, 255)
            int outerBorderIdx = (centerCellOrigin * outSize + centerCellOrigin) * 4;
            Assert.Equal(0, loupeDst[outerBorderIdx]);
            Assert.Equal(0, loupeDst[outerBorderIdx + 1]);
            Assert.Equal(0, loupeDst[outerBorderIdx + 2]);

            int innerBorderIdx = ((centerCellOrigin + 1) * outSize + (centerCellOrigin + 1)) * 4;
            Assert.Equal(255, loupeDst[innerBorderIdx]);
            Assert.Equal(255, loupeDst[innerBorderIdx + 1]);
            Assert.Equal(255, loupeDst[innerBorderIdx + 2]);

            // Dispose immediately clears retained buffer memory
            snapshot.Dispose();
            Assert.True(snapshot.IsDisposed);
            Assert.Equal(0L, snapshot.RetainedByteCount);
            Assert.False(snapshot.TrySamplePixel(-1918, -99, out _));
            Assert.False(snapshot.RenderMagnifiedLoupeBgra(-1918, -99, gridCells, cellPixels, loupeDst));
        }

        [Fact]
        public void ColorPickerGeometry_ComputesMultiMonitorBoundsClampsAndNudgesAccurately()
        {
            // Left secondary monitor at (-1920, 0, 1920x1080) and primary 4K monitor at (0, 0, 3840x2160)
            var monitors = new List<DisplayMonitorInfo>
            {
                new DisplayMonitorInfo("left", "Display 2", -1920, 0, 1920, 1080, false),
                new DisplayMonitorInfo("primary", "Display 1", 0, 0, 3840, 2160, true)
            };

            VirtualDesktopBounds bounds = ColorPickerGeometry.ComputeVirtualDesktopBounds(monitors);
            Assert.True(bounds.IsValid);
            Assert.Equal(-1920, bounds.X);
            Assert.Equal(0, bounds.Y);
            Assert.Equal(5760, bounds.Width);
            Assert.Equal(2160, bounds.Height);

            // Point inside left monitor stays unchanged
            Assert.Equal((-100, 500), ColorPickerGeometry.ClampToMonitors(-100, 500, monitors));

            // Point in dead zone below left monitor (-1000, 1500) clamps to bottom edge of left monitor (-1000, 1079)
            Assert.Equal((-1000, 1079), ColorPickerGeometry.ClampToMonitors(-1000, 1500, monitors));

            // Point beyond far right clamps to right edge of primary monitor (3839, 1000)
            Assert.Equal((3839, 1000), ColorPickerGeometry.ClampToMonitors(4500, 1000, monitors));

            // Single-pixel nudging crosses monitor seam seamlessly (-1, 500) -> (0, 500)
            Assert.Equal((0, 500), ColorPickerGeometry.NudgePixel(-1, 500, +1, 0, monitors));
            Assert.Equal((-1, 500), ColorPickerGeometry.NudgePixel(0, 500, -1, 0, monitors));

            // Single-pixel nudging at outer edge clamps safely
            Assert.Equal((-1920, 0), ColorPickerGeometry.NudgePixel(-1920, 0, -1, 0, monitors));
            Assert.Equal((-1920, 0), ColorPickerGeometry.NudgePixel(-1920, 0, 0, -1, monitors));
        }

        [Fact]
        public void ColorPickerGeometry_MapsPerMonitorDpiAndFlipsLoupeNearEdges()
        {
            var highDpiMonitor = new DisplayMonitorInfo("primary", "Display 1", 1920, 0, 3840, 2160, true);

            // At 150% DPI (1.5x), physical (2220, 300) is local (300, 300) => DIP (200, 200)
            var (dipX, dipY) = ColorPickerGeometry.PhysicalToMonitorDip(2220, 300, highDpiMonitor, 1.5);
            Assert.Equal(200.0, dipX, precision: 4);
            Assert.Equal(200.0, dipY, precision: 4);

            // Near top-left: loupe sits bottom-right of cursor
            var (left1, top1) = ColorPickerGeometry.ComputeLoupePositionDip(
                cursorDipX: 100, cursorDipY: 100,
                monitorDipW: 1920, monitorDipH: 1080,
                loupeDipW: 186, loupeDipH: 236);
            Assert.True(left1 > 100);
            Assert.True(top1 > 100);

            // Near bottom-right corner: loupe flips above and left of cursor without overflowing
            var (left2, top2) = ColorPickerGeometry.ComputeLoupePositionDip(
                cursorDipX: 1890, cursorDipY: 1050,
                monitorDipW: 1920, monitorDipH: 1080,
                loupeDipW: 186, loupeDipH: 236);
            Assert.True(left2 + 186 <= 1920 - 10);
            Assert.True(top2 + 236 <= 1080 - 10);
            Assert.True(left2 < 1890);
            Assert.True(top2 < 1050);
        }

        [Theory]
        [InlineData("pick color")]
        [InlineData("pick a color")]
        [InlineData("Hey Lola, pick screen color")]
        [InlineData("color picker")]
        [InlineData("open color picker")]
        [InlineData("eyedropper")]
        [InlineData("open eyedropper")]
        [InlineData("please sample color")]
        [InlineData("sample pixel")]
        [InlineData("grab color")]
        [InlineData("what color is this?")]
        public void VoiceIntentParser_ParsesPickColorCommands(string input)
        {
            var intent = VoiceIntentParser.Parse(input);
            Assert.True(intent.IsMatched);
            Assert.Equal(VoiceIntentKind.PickColor, intent.Kind);
        }

        [Fact]
        public void GlobalHotkeyManager_ExposesPickColorWithDefaultCtrlAltShiftC()
        {
            var meta = GlobalHotkeyManager.GetMetadata(HotkeyAction.PickColor);
            Assert.Equal(HotkeyAction.PickColor, meta.Action);
            Assert.Equal(HotkeyScope.Always, meta.Scope);
            Assert.Equal(HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.Shift, meta.DefaultModifiers);
            Assert.Equal(0x43u, meta.DefaultVirtualKey);
            Assert.Equal("Ctrl+Alt+Shift+C", GlobalHotkeyManager.FormatShortcut(meta.DefaultModifiers, meta.DefaultVirtualKey));
        }
    }
}
