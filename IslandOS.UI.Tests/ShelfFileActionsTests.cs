using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using System.Xml.Linq;
using IslandOS.UI;
using Xunit;

namespace IslandOS.UI.Tests
{
    public sealed class ShelfFileActionsTests : IDisposable
    {
        private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";
        private readonly string _tempDir;

        public ShelfFileActionsTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "IslandOS_ShelfActions_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_tempDir))
                {
                    Directory.Delete(_tempDir, recursive: true);
                }
            }
            catch
            {
                // Ignore temp cleanup errors.
            }
        }

        private static string LocateUiFile(params string[] relativePathParts)
        {
            string dir = AppContext.BaseDirectory;
            while (!string.IsNullOrEmpty(dir))
            {
                string[] parts = new string[relativePathParts.Length + 2];
                parts[0] = dir;
                parts[1] = "IslandOS.UI";
                Array.Copy(relativePathParts, 0, parts, 2, relativePathParts.Length);

                string candidate = Path.Combine(parts);
                if (File.Exists(candidate))
                {
                    return candidate;
                }

                dir = Path.GetDirectoryName(dir);
            }

            throw new FileNotFoundException("Could not locate IslandOS.UI file.");
        }

        [Fact]
        public void ShelfCollectionController_CanZipAll_RequiresTwoOrMoreStagedFiles()
        {
            var controller = new ShelfCollectionController<string>(p => p, () => "__ADD__");

            Assert.False(controller.CanZipAll);

            controller.AddFiles(new[] { @"C:\Shelf\one.png" });
            Assert.False(controller.CanZipAll);

            controller.AddFiles(new[] { @"C:\Shelf\two.pdf" });
            Assert.True(controller.CanZipAll);

            controller.RemoveFile(@"C:\Shelf\one.png", out _);
            Assert.False(controller.CanZipAll);

            controller.AddFiles(new[] { @"C:\Shelf\three.txt", @"C:\Shelf\four.jpg" });
            Assert.True(controller.CanZipAll);

            controller.Clear();
            Assert.False(controller.CanZipAll);
        }

        [Theory]
        [InlineData("photo.png", true)]
        [InlineData("PHOTO.JPG", true)]
        [InlineData("pic.jpeg", true)]
        [InlineData("banner.webp", true)]
        [InlineData("icon.BMP", true)]
        [InlineData("report.pdf", false)]
        [InlineData("archive.zip", false)]
        [InlineData("notes.txt", false)]
        [InlineData("no_extension", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        public void IsSupportedImageFile_MatchesOnlySupportedImageExtensions(string path, bool expected)
        {
            Assert.Equal(expected, ShelfFileActionService.IsSupportedImageFile(path));
        }

        [Fact]
        public void BuildExplorerSelectArguments_FormatsSelectFlagWithQuotedPath()
        {
            string args = ShelfFileActionService.BuildExplorerSelectArguments(@"C:\Users\Alice\My Photos\shot 1.png");
            Assert.Equal("/select,\"C:\\Users\\Alice\\My Photos\\shot 1.png\"", args);
            Assert.Equal(string.Empty, ShelfFileActionService.BuildExplorerSelectArguments("   "));
        }

        [Theory]
        [InlineData("scale:50", 1920u, 1080u, 960u, 540u)]
        [InlineData("scale:50", 1u, 1u, 1u, 1u)]
        [InlineData("width:1920", 3840u, 2160u, 1920u, 1080u)]
        [InlineData("width:1280", 2560u, 1440u, 1280u, 720u)]
        [InlineData("width:1280", 1000u, 2000u, 1280u, 2560u)]
        [InlineData("width:800", 1600u, 900u, 800u, 450u)]
        public void CalculateResizedDimensions_PreservesAspectRatioAndMinimumBounds(
            string tag,
            uint srcW,
            uint srcH,
            uint expectedW,
            uint expectedH)
        {
            Assert.True(ShelfFileActionService.TryParseResizeTag(tag, out ShelfImageResizePreset preset));
            var (w, h) = ShelfFileActionService.CalculateResizedDimensions(srcW, srcH, preset);
            Assert.Equal(expectedW, w);
            Assert.Equal(expectedH, h);
        }

        [Fact]
        public void GetUniqueOutputPath_GeneratesNonDestructiveIncrementingFilenames()
        {
            var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                Path.Combine(_tempDir, "photo_1280w.png"),
                Path.Combine(_tempDir, "photo_1280w (2).png")
            };

            string unique = ShelfFileActionService.GetUniqueOutputPath(
                _tempDir,
                "photo_1280w",
                ".png",
                p => existing.Contains(p));

            Assert.Equal(Path.Combine(_tempDir, "photo_1280w (3).png"), unique);
        }

        [Fact]
        public async Task ZipSingleFileAsync_CreatesValidArchiveNonDestructivelyWithUniqueName()
        {
            string sourcePath = Path.Combine(_tempDir, "notes.txt");
            await File.WriteAllTextAsync(sourcePath, "Hello IslandOS Shelf!");

            ShelfActionResult first = await ShelfFileActionService.ZipSingleFileAsync(sourcePath);
            Assert.True(first.Success, first.StatusMessage);
            Assert.Equal(Path.Combine(_tempDir, "notes.zip"), first.OutputPath);
            Assert.True(File.Exists(first.OutputPath));
            Assert.True(File.Exists(sourcePath));
            Assert.Equal("Hello IslandOS Shelf!", await File.ReadAllTextAsync(sourcePath));

            using (var archive = ZipFile.OpenRead(first.OutputPath))
            {
                Assert.Single(archive.Entries);
                Assert.Equal("notes.txt", archive.Entries[0].FullName);
                using var reader = new StreamReader(archive.Entries[0].Open());
                Assert.Equal("Hello IslandOS Shelf!", await reader.ReadToEndAsync());
            }

            // Second zip must not overwrite the first zip.
            ShelfActionResult second = await ShelfFileActionService.ZipSingleFileAsync(sourcePath);
            Assert.True(second.Success, second.StatusMessage);
            Assert.Equal(Path.Combine(_tempDir, "notes (2).zip"), second.OutputPath);
            Assert.True(File.Exists(first.OutputPath));
            Assert.True(File.Exists(second.OutputPath));
        }

        [Fact]
        public async Task ZipSingleFileAsync_MissingFile_ReturnsClearErrorWithoutThrowing()
        {
            string missingPath = Path.Combine(_tempDir, "does_not_exist.pdf");
            ShelfActionResult result = await ShelfFileActionService.ZipSingleFileAsync(missingPath);

            Assert.False(result.Success);
            Assert.Equal(string.Empty, result.OutputPath);
            Assert.Contains("not found", result.StatusMessage, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("does_not_exist.pdf", result.StatusMessage, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task ZipMultipleFilesAsync_CreatesTimestampedArchiveAndDeduplicatesEntryNames()
        {
            string dirA = Path.Combine(_tempDir, "folderA");
            string dirB = Path.Combine(_tempDir, "folderB");
            Directory.CreateDirectory(dirA);
            Directory.CreateDirectory(dirB);

            string file1 = Path.Combine(dirA, "readme.txt");
            string file2 = Path.Combine(dirB, "readme.txt");
            string file3 = Path.Combine(dirA, "shot.png");
            string missingFile = Path.Combine(dirA, "missing.docx");

            await File.WriteAllTextAsync(file1, "content A");
            await File.WriteAllTextAsync(file2, "content B");
            await File.WriteAllBytesAsync(file3, new byte[] { 137, 80, 78, 71 });

            var timestamp = new DateTime(2026, 12, 31, 16, 30, 45);
            ShelfActionResult result = await ShelfFileActionService.ZipMultipleFilesAsync(
                new[] { file1, file2, file3, missingFile },
                timestamp: timestamp,
                outputDirectoryOverride: _tempDir);

            Assert.True(result.Success, result.StatusMessage);
            Assert.Equal(3, result.ProcessedCount);
            Assert.Equal(1, result.SkippedCount);
            Assert.Equal(Path.Combine(_tempDir, "Shelf_Archive_20261231_163045.zip"), result.OutputPath);
            Assert.True(File.Exists(result.OutputPath));

            // Original files remain untouched.
            Assert.True(File.Exists(file1));
            Assert.True(File.Exists(file2));
            Assert.True(File.Exists(file3));

            using (var archive = ZipFile.OpenRead(result.OutputPath))
            {
                var entryNames = archive.Entries.Select(e => e.FullName).OrderBy(n => n, StringComparer.Ordinal).ToList();
                Assert.Equal(new[] { "readme (2).txt", "readme.txt", "shot.png" }, entryNames);
            }
        }

        [Fact]
        public async Task ZipMultipleFilesAsync_FewerThanTwoExistingFiles_ReturnsError()
        {
            string onlyFile = Path.Combine(_tempDir, "solo.txt");
            await File.WriteAllTextAsync(onlyFile, "solo");

            ShelfActionResult result = await ShelfFileActionService.ZipMultipleFilesAsync(
                new[] { onlyFile, Path.Combine(_tempDir, "gone.txt") });

            Assert.False(result.Success);
            Assert.Contains("at least 2", result.StatusMessage, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void MainWindowXaml_ShelfCardTemplateAndHeader_DefineContextFlyoutOverflowZipAllAndA11yNames()
        {
            var doc = XDocument.Load(LocateUiFile("MainWindow.xaml"));

            var cardTemplate = doc.Descendants()
                .FirstOrDefault(e => e.Name.LocalName == "DataTemplate" &&
                                     e.Attribute(XamlNs + "Key")?.Value == "ShelfFileCardTemplate");
            Assert.NotNull(cardTemplate);

            // Card height remains compact at 86.
            var rootGrid = cardTemplate.Elements().FirstOrDefault(e => e.Name.LocalName == "Grid");
            Assert.NotNull(rootGrid);
            Assert.Equal("86", rootGrid.Attribute("Height")?.Value);

            // ContextFlyout MenuFlyout exists with universal and image-only actions.
            var menuFlyout = rootGrid.Descendants().FirstOrDefault(e => e.Name.LocalName == "MenuFlyout");
            Assert.NotNull(menuFlyout);
            Assert.Equal("ShelfCardContextFlyout_Opening", menuFlyout.Attribute("Opening")?.Value);

            var menuItems = menuFlyout.Descendants().Where(e => e.Name.LocalName == "MenuFlyoutItem").ToList();
            var subItems = menuFlyout.Descendants().Where(e => e.Name.LocalName == "MenuFlyoutSubItem").ToList();

            Assert.Contains(menuItems, i => i.Attribute("Click")?.Value == "ShelfCardCopyPath_Click");
            Assert.Contains(menuItems, i => i.Attribute("Click")?.Value == "ShelfCardRevealInExplorer_Click");
            Assert.Contains(menuItems, i => i.Attribute("Click")?.Value == "ShelfCardZipFile_Click");
            Assert.Contains(menuItems, i => i.Attribute("Click")?.Value == "ShelfCardResizeImage_Click");
            Assert.Contains(menuItems, i => i.Attribute("Click")?.Value == "ShelfCardConvertImage_Click");

            Assert.Equal(2, subItems.Count);
            Assert.All(subItems, s =>
            {
                Assert.Equal("ImageAction", s.Attribute("Tag")?.Value);
                Assert.False(string.IsNullOrWhiteSpace(
                    s.Attributes().FirstOrDefault(a => a.Name.LocalName == "AutomationProperties.Name")?.Value));
            });
            Assert.All(menuItems, i =>
            {
                Assert.False(string.IsNullOrWhiteSpace(
                    i.Attributes().FirstOrDefault(a => a.Name.LocalName == "AutomationProperties.Name")?.Value));
            });

            // Compact overflow button exists inside ShelfFileCardTemplate with AccessibleName.
            var overflowBtn = rootGrid.Descendants()
                .FirstOrDefault(e => e.Name.LocalName == "AccessibleIconButton" &&
                                     e.Attribute("Click")?.Value == "ShelfCardOverflow_Click");
            Assert.NotNull(overflowBtn);
            Assert.False(string.IsNullOrWhiteSpace(overflowBtn.Attribute("AccessibleName")?.Value));

            // Header Zip All button exists with AccessibleName and AllowFocusWhenDisabled.
            var zipAllBtn = doc.Descendants()
                .FirstOrDefault(e => e.Attribute(XamlNs + "Name")?.Value == "ZipAllShelfBtn");
            Assert.NotNull(zipAllBtn);
            Assert.Equal("AccessibleIconButton", zipAllBtn.Name.LocalName);
            Assert.Equal("ZipAllShelf_Click", zipAllBtn.Attribute("Click")?.Value);
            Assert.False(string.IsNullOrWhiteSpace(zipAllBtn.Attribute("AccessibleName")?.Value));
            Assert.Equal("True", zipAllBtn.Attribute("AllowFocusWhenDisabled")?.Value);
        }
    }
}
