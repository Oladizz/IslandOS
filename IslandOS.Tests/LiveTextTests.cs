using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using IslandOS.UI;
using Xunit;

namespace IslandOS.Tests
{
    public sealed class LiveTextTests
    {
        private static LiveTextDocument CreateSampleDocument()
        {
            var w0 = new LiveTextWord(0, 0, 0, "Hello", 10, 10, 60, 24);
            var w1 = new LiveTextWord(1, 0, 1, "world", 80, 10, 60, 24);
            var w2 = new LiveTextWord(2, 1, 0, "IslandOS", 10, 50, 90, 24);
            var w3 = new LiveTextWord(3, 1, 1, "Live", 110, 50, 48, 24);
            var w4 = new LiveTextWord(4, 1, 2, "Text", 168, 50, 48, 24);

            var line0 = new LiveTextLine(0, "Hello world", 10, 10, 130, 24, new[] { w0, w1 });
            var line1 = new LiveTextLine(1, "IslandOS Live Text", 10, 50, 206, 24, new[] { w2, w3, w4 });

            return new LiveTextDocument(0, 0, 1920, 1080, new[] { line0, line1 }, new[] { w0, w1, w2, w3, w4 });
        }

        private static string FindRepoRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "installer.iss")) &&
                    Directory.Exists(Path.Combine(dir.FullName, "IslandOS.UI")))
                {
                    return dir.FullName;
                }
                dir = dir.Parent;
            }
            throw new DirectoryNotFoundException("Could not locate IslandOS repository root.");
        }

        [Fact]
        public void HitTestWordAndLine_MatchesInsideWithPaddingAndMissesOutside()
        {
            var doc = CreateSampleDocument();

            Assert.Equal(0, LiveTextSelectionEngine.HitTestWord(doc, 30, 20, paddingPx: 0));
            Assert.Equal(1, LiveTextSelectionEngine.HitTestWord(doc, 142, 20, paddingPx: 4));
            Assert.Equal(-1, LiveTextSelectionEngine.HitTestWord(doc, 500, 500, paddingPx: 4));

            Assert.Equal(0, LiveTextSelectionEngine.HitTestLine(doc, 75, 22, paddingPx: 0));
            Assert.Equal(1, LiveTextSelectionEngine.HitTestLine(doc, 220, 62, paddingPx: 6));
            Assert.Equal(-1, LiveTextSelectionEngine.HitTestLine(doc, 220, 200, paddingPx: 6));
        }

        [Fact]
        public void SelectWordsForDrag_SupportsClickReadingOrderAndBoxSelection()
        {
            var doc = CreateSampleDocument();

            // Single click selects 1 word.
            var clicked = LiveTextSelectionEngine.SelectWordsForDrag(doc, 30, 20, 31, 21);
            Assert.Equal(new[] { 0 }, clicked);

            // Forward multi-line drag starting on word 1 ("world") to word 3 ("Live").
            var forward = LiveTextSelectionEngine.SelectWordsForDrag(doc, 90, 20, 125, 62);
            Assert.Equal(new[] { 1, 2, 3 }, forward);
            Assert.Equal("world" + Environment.NewLine + "IslandOS Live", LiveTextSelectionEngine.FormatSelectedText(doc, forward));

            // Backward multi-line drag starting on word 3 ("Live") to word 1 ("world").
            var backward = LiveTextSelectionEngine.SelectWordsForDrag(doc, 125, 62, 90, 20);
            Assert.Equal(new[] { 1, 2, 3 }, backward);

            // Smart box selection starting on empty background covers only words inside the box.
            var box = LiveTextSelectionEngine.SelectWordsForDrag(doc, 0, 100, 75, 0);
            Assert.Equal(new[] { 0, 2 }, box);
            Assert.Equal("Hello" + Environment.NewLine + "IslandOS", LiveTextSelectionEngine.FormatSelectedText(doc, box));
        }

        [Fact]
        public void SelectLineAndFormatAllText_PreservesLineOrder()
        {
            var doc = CreateSampleDocument();

            var line1Words = LiveTextSelectionEngine.SelectLine(doc, 1);
            Assert.Equal(new[] { 2, 3, 4 }, line1Words);
            Assert.Equal("IslandOS Live Text", LiveTextSelectionEngine.FormatSelectedText(doc, line1Words));
            Assert.Equal("Hello world" + Environment.NewLine + "IslandOS Live Text", LiveTextSelectionEngine.FormatAllText(doc));
        }

        [Fact]
        public void TryValidateOcrImagePath_EnforcesSecurityAndAcceptsValidPng()
        {
            Assert.False(LiveTextSelectionEngine.TryValidateOcrImagePath("", out _, out _));
            Assert.False(LiveTextSelectionEngine.TryValidateOcrImagePath("relative/image.png", out _, out _));
            Assert.False(LiveTextSelectionEngine.TryValidateOcrImagePath("/tmp/bad\0.png", out _, out _));
            Assert.False(LiveTextSelectionEngine.TryValidateOcrImagePath("/tmp/../etc/passwd.png", out _, out _));
            Assert.False(LiveTextSelectionEngine.TryValidateOcrImagePath("/tmp/definitely_missing_islandos_ocr.png", out _, out _));

            string tempDir = Path.Combine(Path.GetTempPath(), "IslandOS_LiveTextTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                string txtPath = Path.Combine(tempDir, "notes.txt");
                File.WriteAllText(txtPath, "hello");
                Assert.False(LiveTextSelectionEngine.TryValidateOcrImagePath(txtPath, out _, out _));

                string emptyPng = Path.Combine(tempDir, "empty.png");
                File.WriteAllBytes(emptyPng, Array.Empty<byte>());
                Assert.False(LiveTextSelectionEngine.TryValidateOcrImagePath(emptyPng, out _, out _));

                string validPng = Path.Combine(tempDir, "valid.png");
                File.WriteAllBytes(validPng, new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });
                Assert.True(LiveTextSelectionEngine.TryValidateOcrImagePath($"\"{validPng}\"", out string normalized, out string err));
                Assert.Equal(Path.GetFullPath(validPng), normalized);
                Assert.Equal(string.Empty, err);
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void AppLaunchPolicy_RoutesOcrImageCliArgumentHeadlessly()
        {
            var plan = AppLaunchPolicy.ResolveStartupRoute(new[] { "--ocr-image", @"C:\Pictures\demo.png" });
            Assert.Equal(StartupRouteKind.OcrImageCli, plan.Route);
            Assert.Equal(@"C:\Pictures\demo.png", plan.CliCommandText);
        }

        [Theory]
        [InlineData("live text")]
        [InlineData("copy text from image")]
        [InlineData("copy text from screen")]
        [InlineData("extract text")]
        [InlineData("ocr")]
        public void VoiceIntentParser_MatchesLiveTextCommands(string phrase)
        {
            var intent = VoiceIntentParser.Parse(phrase);
            Assert.True(intent.IsMatched);
            Assert.Equal(VoiceIntentKind.LiveTextCopy, intent.Kind);
        }

        [Fact]
        public void GlobalHotkeyManager_ConfiguresLiveTextCopyAsWinShiftTAlways()
        {
            var meta = GlobalHotkeyManager.GetMetadata(HotkeyAction.LiveTextCopy);
            Assert.Equal(HotkeyAction.LiveTextCopy, meta.Action);
            Assert.Equal(HotkeyScope.Always, meta.Scope);
            Assert.Equal(HotkeyModifiers.Win | HotkeyModifiers.Shift, meta.DefaultModifiers);
            Assert.Equal(0x54u, meta.DefaultVirtualKey);
            Assert.Equal("Win+Shift+T", GlobalHotkeyManager.FormatShortcut(meta.DefaultModifiers, meta.DefaultVirtualKey));
        }

        [Fact]
        public void InstallerIss_RegistersHkcuExplorerContextMenuWithUninstallCleanup()
        {
            string issPath = Path.Combine(FindRepoRoot(), "installer.iss");
            string content = File.ReadAllText(issPath);

            Assert.Contains("HKCU", content, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(@"Software\Classes\SystemFileAssociations\image\shell\IslandOSCopyText", content, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Copy Text from Image", content, StringComparison.Ordinal);
            Assert.Contains("--ocr-image \"\"%1\"\"", content, StringComparison.Ordinal);
            Assert.Contains("uninsdeletekey", content, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void MainWindowXaml_ContainsBorderlessIntegerDipLiveTextButtons()
        {
            string xamlPath = Path.Combine(FindRepoRoot(), "IslandOS.UI", "MainWindow.xaml");
            var doc = XDocument.Load(xamlPath);
            XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";

            var screenshotOcrBtn = doc.Descendants()
                .FirstOrDefault(e => (string)e.Attribute(x + "Name") == "ScreenshotCueOcrBtn");
            Assert.NotNull(screenshotOcrBtn);
            Assert.Equal("0", (string)screenshotOcrBtn.Attribute("BorderThickness"));
            Assert.Equal("Transparent", (string)screenshotOcrBtn.Attribute("BorderBrush"));
            Assert.True(int.TryParse((string)screenshotOcrBtn.Attribute("Width"), out _));
            Assert.True(int.TryParse((string)screenshotOcrBtn.Attribute("Height"), out _));
            Assert.True(int.TryParse((string)screenshotOcrBtn.Attribute("CornerRadius"), out _));
            var icon = screenshotOcrBtn.Descendants().FirstOrDefault(e => e.Name.LocalName == "FontIcon");
            Assert.NotNull(icon);
            Assert.True(int.TryParse((string)icon.Attribute("FontSize"), out _));

            var clipboardLiveTextBtn = doc.Descendants()
                .FirstOrDefault(e => (string)e.Attribute(x + "Name") == "ClipboardLiveTextBtn");
            Assert.NotNull(clipboardLiveTextBtn);
            Assert.Equal("0", (string)clipboardLiveTextBtn.Attribute("BorderThickness"));
        }
    }
}
