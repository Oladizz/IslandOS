using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using IslandOS.UI;
using Xunit;
using Xunit.Abstractions;

namespace IslandOS.UI.Tests
{
    /// <summary>
    /// Minimal test double mirroring ClipboardItem's caching and DisplayText contract
    /// without WinUI dependencies so we can test caching/invalidation and filtering on net8.0.
    /// </summary>
    internal sealed class TestClipboardItem : INotifyPropertyChanged, IClipboardFilterable
    {
        public string Id { get; set; } = Guid.NewGuid().ToString();

        private string _text = "";
        private string _cachedOneLineText;
        public int FormatInvocationCount { get; private set; }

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
        public bool IsImage { get; set; }
        public string ImageDimensions { get; set; } = "";
        public bool IsPinned { get; set; }

        private bool _isMasked;
        public bool IsMasked
        {
            get => _isMasked;
            set
            {
                _isMasked = value;
                Notify(nameof(IsMasked));
                Notify(nameof(DisplayText));
            }
        }

        private string GetCachedOneLineText()
        {
            if (_cachedOneLineText == null)
            {
                FormatInvocationCount++;
                _cachedOneLineText = ClipboardTextFormatter.FormatStrictlyOneLine(_text);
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

        public event PropertyChangedEventHandler PropertyChanged;
        private void Notify(string prop) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
    }

    public sealed class ClipboardPerformanceTests
    {
        private readonly ITestOutputHelper _output;

        public ClipboardPerformanceTests(ITestOutputHelper output)
        {
            _output = output;
        }

        private static string LegacyFormatStrictlyOneLine(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            string s = Regex.Replace(raw, @"[\r\n\t\v\f]+", " ").Trim();
            s = Regex.Replace(s, @"\s{2,}", " ");
            if (s.Length > 140)
            {
                s = s.Substring(0, 140) + "…";
            }
            return s;
        }

        [Fact]
        public void FormatStrictlyOneLine_EmptyNullAndWhitespace()
        {
            Assert.Equal("", ClipboardTextFormatter.FormatStrictlyOneLine(null));
            Assert.Equal("", ClipboardTextFormatter.FormatStrictlyOneLine(""));
            Assert.Equal("", ClipboardTextFormatter.FormatStrictlyOneLine("   "));
            Assert.Equal("", ClipboardTextFormatter.FormatStrictlyOneLine("\r\n\t\v\f  \n\r"));
        }

        [Fact]
        public void FormatStrictlyOneLine_MultiLineWhitespaceParity()
        {
            string[] inputs =
            {
                "  hello   world  ",
                "\r\n\tfirst line\r\n\r\n   second\t\tline\v\fthird  ",
                "line1\nline2\rline3\tline4",
                "   single   ",
                "a\n\n\nb",
                "   \t  keep   one   space  \r\n "
            };

            foreach (string input in inputs)
            {
                string expected = LegacyFormatStrictlyOneLine(input);
                string actual = ClipboardTextFormatter.FormatStrictlyOneLine(input);
                Assert.Equal(expected, actual);
            }
        }

        [Fact]
        public void FormatStrictlyOneLine_140CharBoundaries()
        {
            string len139 = new string('a', 139);
            string len140 = new string('a', 140);
            string len141 = new string('a', 141);

            // Exact 139, 140, 141
            Assert.Equal(LegacyFormatStrictlyOneLine(len139), ClipboardTextFormatter.FormatStrictlyOneLine(len139));
            Assert.Equal(LegacyFormatStrictlyOneLine(len140), ClipboardTextFormatter.FormatStrictlyOneLine(len140));
            Assert.Equal(LegacyFormatStrictlyOneLine(len141), ClipboardTextFormatter.FormatStrictlyOneLine(len141));

            // 140 chars + trailing whitespace must NOT append ellipsis
            string len140TrailingWs = len140 + "   \r\n\t   ";
            string actual140Trailing = ClipboardTextFormatter.FormatStrictlyOneLine(len140TrailingWs);
            Assert.Equal(len140, actual140Trailing);
            Assert.Equal(LegacyFormatStrictlyOneLine(len140TrailingWs), actual140Trailing);

            // 140 chars + leading & trailing whitespace must NOT append ellipsis
            string len140BothWs = "\t\r\n  " + len140 + "  \r\n\t";
            Assert.Equal(len140, ClipboardTextFormatter.FormatStrictlyOneLine(len140BothWs));

            // 140 chars + whitespace + non-whitespace MUST append ellipsis
            string len140ThenMore = len140 + "   b";
            Assert.Equal(LegacyFormatStrictlyOneLine(len140ThenMore), ClipboardTextFormatter.FormatStrictlyOneLine(len140ThenMore));
            Assert.Equal(len140 + "…", ClipboardTextFormatter.FormatStrictlyOneLine(len140ThenMore));

            // 139 chars + whitespace + non-whitespace -> 139 'a' + ' ' + '…' (exact regex parity)
            string len139SpaceMore = len139 + "   b";
            Assert.Equal(LegacyFormatStrictlyOneLine(len139SpaceMore), ClipboardTextFormatter.FormatStrictlyOneLine(len139SpaceMore));

            // 139 chars + trailing whitespace only -> 139 'a' (no trailing space, no ellipsis)
            string len139TrailingWs = len139 + "   \n\t";
            Assert.Equal(len139, ClipboardTextFormatter.FormatStrictlyOneLine(len139TrailingWs));
        }

        [Fact]
        public void FormatStrictlyOneLine_MegabyteInputs()
        {
            // 1 MB of text with newlines
            var sb = new StringBuilder(1_048_576);
            while (sb.Length < 1_048_576)
            {
                sb.Append("The quick brown fox jumps over the lazy dog.\r\n");
            }
            string megabyteText = sb.ToString();

            string expected = LegacyFormatStrictlyOneLine(megabyteText);
            string actual = ClipboardTextFormatter.FormatStrictlyOneLine(megabyteText);
            Assert.Equal(expected, actual);
            Assert.Equal(141, actual.Length);

            // 1 MB of trailing whitespace after 140 chars -> no ellipsis
            string megabyteTrailingWs = new string('x', 140) + new string(' ', 1_000_000);
            Assert.Equal(new string('x', 140), ClipboardTextFormatter.FormatStrictlyOneLine(megabyteTrailingWs));

            // 1 MB of leading whitespace before short text
            string megabyteLeadingWs = new string(' ', 1_000_000) + "hello\nworld";
            Assert.Equal("hello world", ClipboardTextFormatter.FormatStrictlyOneLine(megabyteLeadingWs));
        }

        [Fact]
        public void DisplayText_CachingMaskingAndImageEdgeCases()
        {
            var item = new TestClipboardItem { Text = "hello\r\nworld" };
            Assert.Equal("hello world", item.DisplayText);
            Assert.Equal(1, item.FormatInvocationCount);

            // Repeated reads hit cache
            for (int i = 0; i < 100; i++)
            {
                Assert.Equal("hello world", item.DisplayText);
            }
            Assert.Equal(1, item.FormatInvocationCount);

            // Masking preserves bullet mask without invalidating cache
            item.IsMasked = true;
            Assert.Equal("••••••••••••••••••••", item.DisplayText);
            item.IsMasked = false;
            Assert.Equal("hello world", item.DisplayText);
            Assert.Equal(1, item.FormatInvocationCount);

            // Mutating Text clears cache and raises PropertyChanged
            var notified = new List<string>();
            item.PropertyChanged += (s, e) => notified.Add(e.PropertyName);
            item.Text = "updated\ttext";
            Assert.Contains(nameof(TestClipboardItem.Text), notified);
            Assert.Contains(nameof(TestClipboardItem.DisplayText), notified);
            Assert.Equal("updated text", item.DisplayText);
            Assert.Equal(2, item.FormatInvocationCount);

            // Image with dimensions
            var imgWithDims = new TestClipboardItem { IsImage = true, ImageDimensions = "1920×1080", Text = "ignored" };
            Assert.Equal("Copied Image (1920×1080)", imgWithDims.DisplayText);
            imgWithDims.IsMasked = true;
            Assert.Equal("••••••••••••••••••••", imgWithDims.DisplayText);

            // Image without dimensions
            var imgNoDims = new TestClipboardItem { IsImage = true, ImageDimensions = "", Text = "" };
            Assert.Equal("Copied Image", imgNoDims.DisplayText);
            var imgWithFilename = new TestClipboardItem { IsImage = true, ImageDimensions = "", Text = "  photo.png \n" };
            Assert.Equal("photo.png", imgWithFilename.DisplayText);
        }

        [Fact]
        public void ClipboardFilterHelper_TwoPassOrderingAndMatching()
        {
            var items = new List<TestClipboardItem>
            {
                new TestClipboardItem { Id = "u1", Text = "unpinned alpha", SourceApp = "Code", IsPinned = false },
                new TestClipboardItem { Id = "p1", Text = "pinned beta", SourceApp = "Chrome", IsPinned = true },
                new TestClipboardItem { Id = "u2", Text = "unpinned gamma", SourceApp = "Notepad", IsPinned = false },
                new TestClipboardItem { Id = "p2", Text = "pinned alpha", SourceApp = "Terminal", IsPinned = true },
                new TestClipboardItem { Id = "img1", Text = "Copied Image (800×600)", SourceApp = "SnippingTool", IsImage = true, IsPinned = false },
                new TestClipboardItem { Id = "img2", Text = "Copied Image (1920×1080)", SourceApp = "SnippingTool", IsImage = true, IsPinned = true }
            };

            var dest = new List<TestClipboardItem>();

            // Empty query: pinned first in stable order, then unpinned in stable order
            ClipboardFilterHelper.FilterAndOrder(items, "", dest);
            Assert.Equal("p1,p2,img2,u1,u2,img1", string.Join(",", dest.Select(x => x.Id)));

            // Text query: matches pinned before unpinned, case-insensitive
            ClipboardFilterHelper.FilterAndOrder(items, "  ALPHA  ", dest);
            Assert.Equal("p2,u1", string.Join(",", dest.Select(x => x.Id)));

            // SourceApp query
            ClipboardFilterHelper.FilterAndOrder(items, "chrome", dest);
            Assert.Equal("p1", string.Join(",", dest.Select(x => x.Id)));

            // Image keyword query
            ClipboardFilterHelper.FilterAndOrder(items, "screenshot", dest);
            Assert.Equal("img2,img1", string.Join(",", dest.Select(x => x.Id)));
        }

        [Fact]
        public void BatchObservableCollection_ReplaceAllNotifications()
        {
            var collection = new BatchObservableCollection<string>();
            var collectionEvents = new List<NotifyCollectionChangedAction>();
            var propertyEvents = new List<string>();

            collection.CollectionChanged += (s, e) => collectionEvents.Add(e.Action);
            ((INotifyPropertyChanged)collection).PropertyChanged += (s, e) => propertyEvents.Add(e.PropertyName);

            // First populate: 1 Reset event
            bool changed1 = collection.ReplaceAll(new[] { "a", "b", "c" });
            Assert.True(changed1);
            Assert.Equal(3, collection.Count);
            Assert.Single(collectionEvents);
            Assert.Equal(NotifyCollectionChangedAction.Reset, collectionEvents[0]);
            Assert.Contains("Count", propertyEvents);
            Assert.Contains("Item[]", propertyEvents);

            // Identical items: 0 events, returns false
            collectionEvents.Clear();
            propertyEvents.Clear();
            bool changed2 = collection.ReplaceAll(new[] { "a", "b", "c" });
            Assert.False(changed2);
            Assert.Empty(collectionEvents);
            Assert.Empty(propertyEvents);

            // Reordered items: 1 Reset event
            bool changed3 = collection.ReplaceAll(new[] { "c", "b", "a" });
            Assert.True(changed3);
            Assert.Single(collectionEvents);
            Assert.Equal("c,b,a", string.Join(",", collection));

            // Empty list: 1 Reset event
            collectionEvents.Clear();
            bool changed4 = collection.ReplaceAll(Array.Empty<string>());
            Assert.True(changed4);
            Assert.Empty(collection);
            Assert.Single(collectionEvents);

            // Already empty: 0 events
            collectionEvents.Clear();
            bool changed5 = collection.ReplaceAll(Array.Empty<string>());
            Assert.False(changed5);
            Assert.Empty(collectionEvents);
        }

        [Fact]
        public void PerformanceBenchmarks_StayWithin16MsFrameBudget()
        {
            // Benchmark 1: DisplayText reads on 1 MB clipboard text (simulating 50 XAML binding reads during scroll)
            var sb = new StringBuilder(1_048_576);
            while (sb.Length < 1_048_576)
            {
                sb.Append("IslandOS clipboard performance benchmark line with\twhitespace.\r\n");
            }
            string largeText = sb.ToString();

            // Warmup JIT
            _ = LegacyFormatStrictlyOneLine("warmup\ntext");
            _ = ClipboardTextFormatter.FormatStrictlyOneLine("warmup\ntext");

            const int readCount = 50;

            var sw = Stopwatch.StartNew();
            string legacySink = "";
            for (int i = 0; i < readCount; i++)
            {
                legacySink = LegacyFormatStrictlyOneLine(largeText);
            }
            sw.Stop();
            double legacyDisplayMs = sw.Elapsed.TotalMilliseconds;

            var cachedItem = new TestClipboardItem { Text = largeText };
            sw.Restart();
            string cachedSink = "";
            for (int i = 0; i < readCount; i++)
            {
                cachedSink = cachedItem.DisplayText;
            }
            sw.Stop();
            double cachedDisplayMs = sw.Elapsed.TotalMilliseconds;

            Assert.Equal(legacySink, cachedSink);
            _output.WriteLine($"[BENCH] DisplayText ({readCount} reads on 1MB text): before={legacyDisplayMs:F3}ms, after={cachedDisplayMs:F4}ms");
            Assert.True(cachedDisplayMs < 16.0, $"Cached DisplayText exceeded 16ms budget: {cachedDisplayMs:F3}ms");

            // Benchmark 2: Rapid search filtering (25 clipboard items x 10 keystrokes)
            var allItems = new List<TestClipboardItem>();
            for (int i = 0; i < 25; i++)
            {
                allItems.Add(new TestClipboardItem
                {
                    Id = $"item-{i}",
                    Text = $"Clipboard entry #{i} with sample text for searching islandos performance {i * 7}",
                    SourceApp = i % 3 == 0 ? "Code" : (i % 3 == 1 ? "Chrome" : "Terminal"),
                    IsPinned = i % 5 == 0,
                    IsImage = i % 7 == 0
                });
            }

            string[] keystrokes = { "i", "is", "isl", "isla", "islan", "island", "islando", "islandos", "islandos ", "islandos p" };

            var legacyObs = new ObservableCollection<TestClipboardItem>();
            int legacyNotificationCount = 0;
            legacyObs.CollectionChanged += (s, e) => legacyNotificationCount++;

            sw.Restart();
            foreach (string q in keystrokes)
            {
                string trimmed = q.Trim();
                legacyObs.Clear();
                IEnumerable<TestClipboardItem> src = allItems.OrderByDescending(c => c.IsPinned);
                if (!string.IsNullOrWhiteSpace(trimmed))
                {
                    src = src.Where(c =>
                        (c.Text != null && c.Text.Contains(trimmed, StringComparison.OrdinalIgnoreCase)) ||
                        (c.SourceApp != null && c.SourceApp.Contains(trimmed, StringComparison.OrdinalIgnoreCase)) ||
                        (c.IsImage && "image screenshot photo picture".Contains(trimmed, StringComparison.OrdinalIgnoreCase)));
                }
                foreach (var item in src)
                {
                    legacyObs.Add(item);
                }
            }
            sw.Stop();
            double legacySearchMs = sw.Elapsed.TotalMilliseconds;

            var batchObs = new BatchObservableCollection<TestClipboardItem>();
            var filterBuffer = new List<TestClipboardItem>(allItems.Count);
            int batchNotificationCount = 0;
            batchObs.CollectionChanged += (s, e) => batchNotificationCount++;

            sw.Restart();
            ClipboardFilterHelper.FilterAndOrder(allItems, keystrokes[^1], filterBuffer);
            batchObs.ReplaceAll(filterBuffer);
            sw.Stop();
            double newSearchMs = sw.Elapsed.TotalMilliseconds;

            Assert.Equal(
                string.Join(",", legacyObs.Select(x => x.Id)),
                string.Join(",", batchObs.Select(x => x.Id)));
            _output.WriteLine($"[BENCH] Rapid search: before={legacySearchMs:F4}ms ({legacyNotificationCount} events), after={newSearchMs:F4}ms ({batchNotificationCount} event)");
            Assert.True(newSearchMs < 16.0, $"Batched search exceeded 16ms budget: {newSearchMs:F3}ms");
            Assert.Equal(1, batchNotificationCount);

            // Stress test: 100 consecutive filter + ReplaceAll calls
            sw.Restart();
            for (int iter = 0; iter < 100; iter++)
            {
                string q = keystrokes[iter % keystrokes.Length];
                ClipboardFilterHelper.FilterAndOrder(allItems, q, filterBuffer);
                batchObs.ReplaceAll(filterBuffer);
            }
            sw.Stop();
            double stressMs = sw.Elapsed.TotalMilliseconds;
            _output.WriteLine($"[BENCH] Stress (100 consecutive filter+ReplaceAll): {stressMs:F4}ms ({stressMs / 100.0:F5}ms/call)");
            Assert.True(stressMs < 16.0, $"100 consecutive filter calls exceeded 16ms: {stressMs:F3}ms");
        }
    }
}
