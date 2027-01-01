using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using IslandOS.UI;
using Xunit;

namespace IslandOS.Tests
{
    internal sealed class TestClipboardItem
    {
        public string Id { get; set; }
        public string Text { get; set; }
        public string SourceApp { get; set; }
        public bool IsPinned { get; set; }
        public bool IsMasked { get; set; }
        public bool IsImage { get; set; }
        public string ImagePath { get; set; }
    }

    [JsonSerializable(typeof(List<TestClipboardItem>))]
    internal partial class TestClipboardJsonContext : JsonSerializerContext
    {
    }

    public class ClipboardSecurityHelperTests : IDisposable
    {
        private readonly string _tempRoot;

        public ClipboardSecurityHelperTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "IslandOS_ClipboardTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempRoot);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_tempRoot))
                    Directory.Delete(_tempRoot, recursive: true);
            }
            catch { }
        }

        private static byte[] MockProtect(byte[] data)
        {
            byte[] header = Encoding.ASCII.GetBytes("DPAPI_MOCK:");
            byte[] output = new byte[header.Length + data.Length];
            Buffer.BlockCopy(header, 0, output, 0, header.Length);
            for (int i = 0; i < data.Length; i++)
            {
                output[header.Length + i] = (byte)(data[i] ^ 0x5A);
            }
            return output;
        }

        private static byte[] MockUnprotect(byte[] data)
        {
            byte[] header = Encoding.ASCII.GetBytes("DPAPI_MOCK:");
            if (data == null || data.Length < header.Length || !data.AsSpan(0, header.Length).SequenceEqual(header))
            {
                throw new CryptographicException("Invalid protected payload.");
            }

            byte[] output = new byte[data.Length - header.Length];
            for (int i = 0; i < output.Length; i++)
            {
                output[i] = (byte)(data[header.Length + i] ^ 0x5A);
            }
            return output;
        }

        // ====================================================================
        // 1. Clipboard Exclusion Format Tests
        // ====================================================================

        [Theory]
        [InlineData("ExcludeClipboardContentFromMonitorProcessing")]
        [InlineData("Clipboard Viewer Ignore")]
        [InlineData("ExcludeClipboardRouting")]
        [InlineData("clipboard viewer ignore")]
        [InlineData("EXCLUDECLIPBOARDROUTING")]
        public async Task ShouldExclude_WhenAlwaysExcludedFormatIsPresent_ReturnsTrue(string excludedFormat)
        {
            var formats = new[] { "Text", excludedFormat };
            bool excluded = await ClipboardSecurityHelper.ShouldExcludeClipboardContentAsync(
                formats,
                _ => Task.FromResult<object>(null));

            Assert.True(excluded);
        }

        [Fact]
        public async Task ShouldExclude_WhenCanIncludeInClipboardHistoryIsZeroDword_ReturnsTrue()
        {
            var formats = new[] { "Text", "CanIncludeInClipboardHistory" };
            bool excluded = await ClipboardSecurityHelper.ShouldExcludeClipboardContentAsync(
                formats,
                _ => Task.FromResult<object>(new byte[] { 0x00, 0x00, 0x00, 0x00 }));

            Assert.True(excluded);
        }

        [Fact]
        public async Task ShouldExclude_WhenCanIncludeInClipboardHistoryIsPaddedZeroDword_ReturnsTrue()
        {
            var formats = new[] { "Text", "CanIncludeInClipboardHistory" };
            bool excluded = await ClipboardSecurityHelper.ShouldExcludeClipboardContentAsync(
                formats,
                _ => Task.FromResult<object>(new byte[] { 0x00, 0x00, 0x00, 0x00, 0xFF, 0xFF, 0xFF, 0xFF }));

            Assert.True(excluded);
        }

        [Fact]
        public async Task ShouldExclude_WhenCanIncludeInClipboardHistoryIsOneDword_ReturnsFalse()
        {
            var formats = new[] { "Text", "CanIncludeInClipboardHistory" };
            bool excluded = await ClipboardSecurityHelper.ShouldExcludeClipboardContentAsync(
                formats,
                _ => Task.FromResult<object>(new byte[] { 0x01, 0x00, 0x00, 0x00 }));

            Assert.False(excluded);
        }

        [Fact]
        public async Task ShouldExclude_WhenCanIncludeInClipboardHistoryIsPrimitiveZeroOrFalse_ReturnsTrue()
        {
            var formats = new[] { "Text", "CanIncludeInClipboardHistory" };

            Assert.True(await ClipboardSecurityHelper.ShouldExcludeClipboardContentAsync(formats, _ => Task.FromResult<object>(0)));
            Assert.True(await ClipboardSecurityHelper.ShouldExcludeClipboardContentAsync(formats, _ => Task.FromResult<object>(0u)));
            Assert.True(await ClipboardSecurityHelper.ShouldExcludeClipboardContentAsync(formats, _ => Task.FromResult<object>(false)));

            Assert.False(await ClipboardSecurityHelper.ShouldExcludeClipboardContentAsync(formats, _ => Task.FromResult<object>(1)));
            Assert.False(await ClipboardSecurityHelper.ShouldExcludeClipboardContentAsync(formats, _ => Task.FromResult<object>(1u)));
            Assert.False(await ClipboardSecurityHelper.ShouldExcludeClipboardContentAsync(formats, _ => Task.FromResult<object>(true)));
        }

        [Fact]
        public async Task ShouldExclude_WhenCanIncludeInClipboardHistoryReadThrows_FailsClosed()
        {
            var formats = new[] { "Text", "CanIncludeInClipboardHistory" };
            bool excluded = await ClipboardSecurityHelper.ShouldExcludeClipboardContentAsync(
                formats,
                _ => Task.FromException<object>(new IOException("Clipboard access denied")));

            Assert.True(excluded);
        }

        [Fact]
        public async Task ShouldExclude_WhenOnlyNormalFormatsPresent_ReturnsFalse()
        {
            var formats = new[] { "Text", "Bitmap", "HTML Format" };
            bool excluded = await ClipboardSecurityHelper.ShouldExcludeClipboardContentAsync(
                formats,
                _ => Task.FromResult<object>(null));

            Assert.False(excluded);
        }

        // ====================================================================
        // 2. DPAPI / Encrypted Storage & Legacy Migration Tests
        // ====================================================================

        [Fact]
        public void SaveAndLoadEncryptedHistory_RoundTripsAndDoesNotWritePlaintext()
        {
            string encryptedPath = Path.Combine(_tempRoot, "local", "clipboard.json");
            var original = new List<TestClipboardItem>
            {
                new TestClipboardItem { Id = "1", Text = "SuperSecretToken_98765", SourceApp = "1Password", IsMasked = true },
                new TestClipboardItem { Id = "2", Text = "Hello World", SourceApp = "Notepad", IsPinned = true }
            };

            bool saved = ClipboardSecurityHelper.SaveEncryptedJson(
                encryptedPath,
                original,
                TestClipboardJsonContext.Default.ListTestClipboardItem,
                MockProtect);
            Assert.True(saved);
            Assert.True(File.Exists(encryptedPath));

            string rawOnDisk = Encoding.UTF8.GetString(File.ReadAllBytes(encryptedPath));
            Assert.DoesNotContain("SuperSecretToken_98765", rawOnDisk);
            Assert.DoesNotContain("Hello World", rawOnDisk);

            var loaded = ClipboardSecurityHelper.LoadEncryptedHistoryWithMigration(
                encryptedPath,
                legacyPlaintextPath: null,
                TestClipboardJsonContext.Default.ListTestClipboardItem,
                MockProtect,
                MockUnprotect);

            Assert.Equal(2, loaded.Count);
            Assert.Equal("SuperSecretToken_98765", loaded[0].Text);
            Assert.True(loaded[0].IsMasked);
            Assert.Equal("Hello World", loaded[1].Text);
            Assert.True(loaded[1].IsPinned);
        }

        [Fact]
        public void LoadEncryptedHistoryWithMigration_MigratesLegacyPlaintextAndDeletesOldFile()
        {
            string legacyPath = Path.Combine(_tempRoot, "roaming", "clipboard.json");
            string encryptedPath = Path.Combine(_tempRoot, "local", "clipboard.json");
            Directory.CreateDirectory(Path.GetDirectoryName(legacyPath));

            var legacyItems = new List<TestClipboardItem>
            {
                new TestClipboardItem { Id = "legacy-1", Text = "LegacySecret123", SourceApp = "Chrome", IsMasked = true }
            };
            File.WriteAllText(
                legacyPath,
                JsonSerializer.Serialize(legacyItems, TestClipboardJsonContext.Default.ListTestClipboardItem),
                Encoding.UTF8);

            var migrated = ClipboardSecurityHelper.LoadEncryptedHistoryWithMigration(
                encryptedPath,
                legacyPath,
                TestClipboardJsonContext.Default.ListTestClipboardItem,
                MockProtect,
                MockUnprotect);

            Assert.Single(migrated);
            Assert.Equal("LegacySecret123", migrated[0].Text);
            Assert.False(File.Exists(legacyPath));
            Assert.True(File.Exists(encryptedPath));

            string rawEncrypted = Encoding.UTF8.GetString(File.ReadAllBytes(encryptedPath));
            Assert.DoesNotContain("LegacySecret123", rawEncrypted);

            var reloaded = ClipboardSecurityHelper.LoadEncryptedHistoryWithMigration(
                encryptedPath,
                legacyPath,
                TestClipboardJsonContext.Default.ListTestClipboardItem,
                MockProtect,
                MockUnprotect);

            Assert.Single(reloaded);
            Assert.Equal("LegacySecret123", reloaded[0].Text);
        }

        [Fact]
        public void LoadEncryptedHistoryWithMigration_CorruptEncryptedFile_FailsSafelyWithEmptyList()
        {
            string encryptedPath = Path.Combine(_tempRoot, "local", "clipboard.json");
            Directory.CreateDirectory(Path.GetDirectoryName(encryptedPath));
            File.WriteAllBytes(encryptedPath, Encoding.UTF8.GetBytes("not-valid-dpapi-ciphertext"));

            var loaded = ClipboardSecurityHelper.LoadEncryptedHistoryWithMigration(
                encryptedPath,
                legacyPlaintextPath: null,
                TestClipboardJsonContext.Default.ListTestClipboardItem,
                MockProtect,
                MockUnprotect);

            Assert.NotNull(loaded);
            Assert.Empty(loaded);
        }

        [Fact]
        public void SaveAndLoadEncryptedHistory_RealWindowsDpapi_RoundTripsOnWindows()
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.Throws<PlatformNotSupportedException>(() =>
                    ClipboardSecurityHelper.ProtectDpapi(Encoding.UTF8.GetBytes("test")));
                return;
            }

            string encryptedPath = Path.Combine(_tempRoot, "dpapi_local", "clipboard.json");
            var original = new List<TestClipboardItem>
            {
                new TestClipboardItem { Id = "win-1", Text = "WindowsDpapiSecret!", SourceApp = "Edge", IsMasked = true }
            };

            bool saved = ClipboardSecurityHelper.SaveEncryptedJson(
                encryptedPath,
                original,
                TestClipboardJsonContext.Default.ListTestClipboardItem);
            Assert.True(saved);

            string rawOnDisk = Encoding.UTF8.GetString(File.ReadAllBytes(encryptedPath));
            Assert.DoesNotContain("WindowsDpapiSecret!", rawOnDisk);

            var loaded = ClipboardSecurityHelper.LoadEncryptedHistoryWithMigration(
                encryptedPath,
                legacyPlaintextPath: null,
                TestClipboardJsonContext.Default.ListTestClipboardItem);

            Assert.Single(loaded);
            Assert.Equal("WindowsDpapiSecret!", loaded[0].Text);
        }

        // ====================================================================
        // 3. Masked-Item Search Exclusion Tests
        // ====================================================================

        [Fact]
        public void MatchesSearchQuery_SkipsTextForMaskedItems()
        {
            Assert.False(ClipboardSecurityHelper.MatchesSearchQuery(
                text: "MyTopSecretPassword!",
                sourceApp: "Bitwarden",
                isImage: false,
                isMasked: true,
                query: "TopSecret"));

            Assert.True(ClipboardSecurityHelper.MatchesSearchQuery(
                text: "MyTopSecretPassword!",
                sourceApp: "Bitwarden",
                isImage: false,
                isMasked: false,
                query: "TopSecret"));

            // Empty query still shows masked items
            Assert.True(ClipboardSecurityHelper.MatchesSearchQuery(
                text: "MyTopSecretPassword!",
                sourceApp: "Bitwarden",
                isImage: false,
                isMasked: true,
                query: ""));

            // SourceApp still matches without revealing text
            Assert.True(ClipboardSecurityHelper.MatchesSearchQuery(
                text: "MyTopSecretPassword!",
                sourceApp: "Bitwarden",
                isImage: false,
                isMasked: true,
                query: "Bitwarden"));
        }

        // ====================================================================
        // 4. Orphaned Clipboard Image Cleanup Tests
        // ====================================================================

        [Fact]
        public void TryDeleteOrphanedClipboardImage_Delete_RemovesUnreferencedFileInsideImagesDir()
        {
            string imagesDir = Path.Combine(_tempRoot, "clipboard_images");
            Directory.CreateDirectory(imagesDir);
            string img1 = Path.Combine(imagesDir, "clip_1.png");
            string img2 = Path.Combine(imagesDir, "clip_2.png");
            File.WriteAllBytes(img1, new byte[] { 1, 2, 3 });
            File.WriteAllBytes(img2, new byte[] { 4, 5, 6 });

            bool deleted = ClipboardSecurityHelper.TryDeleteOrphanedClipboardImage(
                img1,
                imagesDir,
                new[] { img2 });

            Assert.True(deleted);
            Assert.False(File.Exists(img1));
            Assert.True(File.Exists(img2));
        }

        [Fact]
        public void TryDeleteOrphanedClipboardImage_SharedReference_DoesNotDelete()
        {
            string imagesDir = Path.Combine(_tempRoot, "clipboard_images");
            Directory.CreateDirectory(imagesDir);
            string sharedImg = Path.Combine(imagesDir, "clip_shared.png");
            File.WriteAllBytes(sharedImg, new byte[] { 1, 2, 3 });

            bool deleted = ClipboardSecurityHelper.TryDeleteOrphanedClipboardImage(
                sharedImg,
                imagesDir,
                new[] { sharedImg });

            Assert.False(deleted);
            Assert.True(File.Exists(sharedImg));
        }

        [Fact]
        public void TryDeleteOrphanedClipboardImage_OutsideImagesDirOrSiblingPrefix_DoesNotDelete()
        {
            string imagesDir = Path.Combine(_tempRoot, "clipboard_images");
            string siblingDir = Path.Combine(_tempRoot, "clipboard_images_other");
            Directory.CreateDirectory(imagesDir);
            Directory.CreateDirectory(siblingDir);

            string outsideFile = Path.Combine(_tempRoot, "user_photo.png");
            string siblingFile = Path.Combine(siblingDir, "clip_1.png");
            string traversalPath = Path.Combine(imagesDir, "..", "user_photo.png");
            File.WriteAllBytes(outsideFile, new byte[] { 1, 2, 3 });
            File.WriteAllBytes(siblingFile, new byte[] { 4, 5, 6 });

            Assert.False(ClipboardSecurityHelper.TryDeleteOrphanedClipboardImage(outsideFile, imagesDir, Array.Empty<string>()));
            Assert.False(ClipboardSecurityHelper.TryDeleteOrphanedClipboardImage(siblingFile, imagesDir, Array.Empty<string>()));
            Assert.False(ClipboardSecurityHelper.TryDeleteOrphanedClipboardImage(traversalPath, imagesDir, Array.Empty<string>()));

            Assert.True(File.Exists(outsideFile));
            Assert.True(File.Exists(siblingFile));
        }

        [Fact]
        public void TryDeleteOrphanedClipboardImage_ClearAndEvictionFlows_RemoveOnlyOrphanedFiles()
        {
            string imagesDir = Path.Combine(_tempRoot, "clipboard_images");
            Directory.CreateDirectory(imagesDir);

            var items = new List<TestClipboardItem>();
            for (int i = 0; i < 26; i++)
            {
                string path = Path.Combine(imagesDir, $"clip_{i}.png");
                File.WriteAllBytes(path, new byte[] { (byte)i });
                items.Add(new TestClipboardItem
                {
                    Id = $"id-{i}",
                    IsImage = true,
                    IsPinned = i == 0,
                    ImagePath = path
                });
            }

            // Simulate eviction (> 25 items): removes last unpinned item (index 25)
            while (items.Count > 25)
            {
                var lastUnpinned = items.LastOrDefault(x => !x.IsPinned);
                Assert.NotNull(lastUnpinned);
                items.Remove(lastUnpinned);
                ClipboardSecurityHelper.TryDeleteOrphanedClipboardImage(
                    lastUnpinned.ImagePath,
                    imagesDir,
                    items.Where(c => c.IsImage).Select(c => c.ImagePath));
            }

            Assert.False(File.Exists(Path.Combine(imagesDir, "clip_25.png")));
            Assert.True(File.Exists(Path.Combine(imagesDir, "clip_24.png")));

            // Simulate ClearClipboard_Click: removes all unpinned items, keeps pinned item 0
            var removed = items.Where(c => !c.IsPinned).ToList();
            items.RemoveAll(c => !c.IsPinned);
            foreach (var item in removed)
            {
                ClipboardSecurityHelper.TryDeleteOrphanedClipboardImage(
                    item.ImagePath,
                    imagesDir,
                    items.Where(c => c.IsImage).Select(c => c.ImagePath));
            }

            Assert.Single(items);
            Assert.True(File.Exists(Path.Combine(imagesDir, "clip_0.png")));
            for (int i = 1; i < 26; i++)
            {
                Assert.False(File.Exists(Path.Combine(imagesDir, $"clip_{i}.png")));
            }
        }
    }
}
