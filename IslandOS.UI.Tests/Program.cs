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

    internal static class Program
    {
        private static int _passed;
        private static int _failed;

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

        private static void AssertEqual<T>(T expected, T actual, string message)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual))
            {
                throw new Exception($"{message}\n  Expected: [{expected}]\n  Actual:   [{actual}]");
            }
        }

        private static void AssertTrue(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }

        private static void RunTest(string name, Action test)
        {
            try
            {
                test();
                _passed++;
                Console.WriteLine($"[PASS] {name}");
            }
            catch (Exception ex)
            {
                _failed++;
                Console.WriteLine($"[FAIL] {name}: {ex.Message}");
            }
        }

        public static int Main()
        {
            Console.WriteLine("=== IslandOS Clipboard Performance Unit Tests ===\n");

            RunTest("FormatStrictlyOneLine_EmptyNullAndWhitespace", () =>
            {
                AssertEqual("", ClipboardTextFormatter.FormatStrictlyOneLine(null), "null");
                AssertEqual("", ClipboardTextFormatter.FormatStrictlyOneLine(""), "empty");
                AssertEqual("", ClipboardTextFormatter.FormatStrictlyOneLine("   "), "spaces");
                AssertEqual("", ClipboardTextFormatter.FormatStrictlyOneLine("\r\n\t\v\f  \n\r"), "mixed whitespace");
            });

            RunTest("FormatStrictlyOneLine_MultiLineWhitespaceParity", () =>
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
                    AssertEqual(expected, actual, $"Parity mismatch for input: {input.Replace("\r", "\\r").Replace("\n", "\\n")}");
                }
            });

            RunTest("FormatStrictlyOneLine_140CharBoundaries", () =>
            {
                string len139 = new string('a', 139);
                string len140 = new string('a', 140);
                string len141 = new string('a', 141);

                // Exact 139, 140, 141
                AssertEqual(LegacyFormatStrictlyOneLine(len139), ClipboardTextFormatter.FormatStrictlyOneLine(len139), "139 chars");
                AssertEqual(LegacyFormatStrictlyOneLine(len140), ClipboardTextFormatter.FormatStrictlyOneLine(len140), "140 chars");
                AssertEqual(LegacyFormatStrictlyOneLine(len141), ClipboardTextFormatter.FormatStrictlyOneLine(len141), "141 chars");

                // 140 chars + trailing whitespace must NOT append ellipsis
                string len140TrailingWs = len140 + "   \r\n\t   ";
                string actual140Trailing = ClipboardTextFormatter.FormatStrictlyOneLine(len140TrailingWs);
                AssertEqual(len140, actual140Trailing, "140 chars + trailing whitespace should not truncate");
                AssertEqual(LegacyFormatStrictlyOneLine(len140TrailingWs), actual140Trailing, "140 + trailing ws parity");

                // 140 chars + leading & trailing whitespace must NOT append ellipsis
                string len140BothWs = "\t\r\n  " + len140 + "  \r\n\t";
                AssertEqual(len140, ClipboardTextFormatter.FormatStrictlyOneLine(len140BothWs), "140 + leading/trailing ws");

                // 140 chars + whitespace + non-whitespace MUST append ellipsis
                string len140ThenMore = len140 + "   b";
                AssertEqual(LegacyFormatStrictlyOneLine(len140ThenMore), ClipboardTextFormatter.FormatStrictlyOneLine(len140ThenMore), "140 + ws + b");
                AssertEqual(len140 + "…", ClipboardTextFormatter.FormatStrictlyOneLine(len140ThenMore), "140 + ws + b exact");

                // 139 chars + whitespace + non-whitespace -> 139 'a' + ' ' + '…' (exact regex parity)
                string len139SpaceMore = len139 + "   b";
                AssertEqual(LegacyFormatStrictlyOneLine(len139SpaceMore), ClipboardTextFormatter.FormatStrictlyOneLine(len139SpaceMore), "139 + ws + b parity");

                // 139 chars + trailing whitespace only -> 139 'a' (no trailing space, no ellipsis)
                string len139TrailingWs = len139 + "   \n\t";
                AssertEqual(len139, ClipboardTextFormatter.FormatStrictlyOneLine(len139TrailingWs), "139 + trailing ws");
            });

            RunTest("FormatStrictlyOneLine_MegabyteInputs", () =>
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
                AssertEqual(expected, actual, "1MB multiline text parity");
                AssertEqual(141, actual.Length, "1MB truncated length (140 + ellipsis)");

                // 1 MB of trailing whitespace after 140 chars -> no ellipsis
                string megabyteTrailingWs = new string('x', 140) + new string(' ', 1_000_000);
                AssertEqual(new string('x', 140), ClipboardTextFormatter.FormatStrictlyOneLine(megabyteTrailingWs), "1MB trailing whitespace");

                // 1 MB of leading whitespace before short text
                string megabyteLeadingWs = new string(' ', 1_000_000) + "hello\nworld";
                AssertEqual("hello world", ClipboardTextFormatter.FormatStrictlyOneLine(megabyteLeadingWs), "1MB leading whitespace");
            });

            RunTest("DisplayText_CachingMaskingAndImageEdgeCases", () =>
            {
                var item = new TestClipboardItem { Text = "hello\r\nworld" };
                AssertEqual("hello world", item.DisplayText, "first read");
                AssertEqual(1, item.FormatInvocationCount, "formatted once");

                // Repeated reads hit cache
                for (int i = 0; i < 100; i++)
                {
                    AssertEqual("hello world", item.DisplayText, "cached read");
                }
                AssertEqual(1, item.FormatInvocationCount, "still formatted only once");

                // Masking preserves bullet mask without invalidating cache
                item.IsMasked = true;
                AssertEqual("••••••••••••••••••••", item.DisplayText, "masked display text");
                item.IsMasked = false;
                AssertEqual("hello world", item.DisplayText, "unmasked display text");
                AssertEqual(1, item.FormatInvocationCount, "cache preserved across mask toggle");

                // Mutating Text clears cache and raises PropertyChanged
                var notified = new List<string>();
                item.PropertyChanged += (s, e) => notified.Add(e.PropertyName);
                item.Text = "updated\ttext";
                AssertTrue(notified.Contains(nameof(TestClipboardItem.Text)), "Text notified");
                AssertTrue(notified.Contains(nameof(TestClipboardItem.DisplayText)), "DisplayText notified");
                AssertEqual("updated text", item.DisplayText, "updated display text");
                AssertEqual(2, item.FormatInvocationCount, "reformatted after Text change");

                // Image with dimensions
                var imgWithDims = new TestClipboardItem { IsImage = true, ImageDimensions = "1920×1080", Text = "ignored" };
                AssertEqual("Copied Image (1920×1080)", imgWithDims.DisplayText, "image with dimensions");
                imgWithDims.IsMasked = true;
                AssertEqual("••••••••••••••••••••", imgWithDims.DisplayText, "masked image");

                // Image without dimensions
                var imgNoDims = new TestClipboardItem { IsImage = true, ImageDimensions = "", Text = "" };
                AssertEqual("Copied Image", imgNoDims.DisplayText, "image without dimensions or text");
                var imgWithFilename = new TestClipboardItem { IsImage = true, ImageDimensions = "", Text = "  photo.png \n" };
                AssertEqual("photo.png", imgWithFilename.DisplayText, "image without dimensions with text");
            });

            RunTest("ClipboardFilterHelper_TwoPassOrderingAndMatching", () =>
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
                string emptyOrder = string.Join(",", dest.Select(x => x.Id));
                AssertEqual("p1,p2,img2,u1,u2,img1", emptyOrder, "empty query ordering");

                // Text query: matches pinned before unpinned, case-insensitive
                ClipboardFilterHelper.FilterAndOrder(items, "  ALPHA  ", dest);
                AssertEqual("p2,u1", string.Join(",", dest.Select(x => x.Id)), "text query");

                // SourceApp query
                ClipboardFilterHelper.FilterAndOrder(items, "chrome", dest);
                AssertEqual("p1", string.Join(",", dest.Select(x => x.Id)), "sourceApp query");

                // Image keyword query
                ClipboardFilterHelper.FilterAndOrder(items, "screenshot", dest);
                AssertEqual("img2,img1", string.Join(",", dest.Select(x => x.Id)), "image keyword query");
            });

            RunTest("BatchObservableCollection_ReplaceAllNotifications", () =>
            {
                var collection = new BatchObservableCollection<string>();
                var collectionEvents = new List<NotifyCollectionChangedAction>();
                var propertyEvents = new List<string>();

                collection.CollectionChanged += (s, e) => collectionEvents.Add(e.Action);
                ((INotifyPropertyChanged)collection).PropertyChanged += (s, e) => propertyEvents.Add(e.PropertyName);

                // First populate: 1 Reset event
                bool changed1 = collection.ReplaceAll(new[] { "a", "b", "c" });
                AssertTrue(changed1, "first ReplaceAll should return true");
                AssertEqual(3, collection.Count, "count after first ReplaceAll");
                AssertEqual(1, collectionEvents.Count, "single CollectionChanged event");
                AssertEqual(NotifyCollectionChangedAction.Reset, collectionEvents[0], "Reset action");
                AssertTrue(propertyEvents.Contains("Count"), "Count property changed");
                AssertTrue(propertyEvents.Contains("Item[]"), "Item[] property changed");

                // Identical items: 0 events, returns false
                collectionEvents.Clear();
                propertyEvents.Clear();
                bool changed2 = collection.ReplaceAll(new[] { "a", "b", "c" });
                AssertTrue(!changed2, "identical ReplaceAll should return false");
                AssertEqual(0, collectionEvents.Count, "zero CollectionChanged events when unchanged");
                AssertEqual(0, propertyEvents.Count, "zero PropertyChanged events when unchanged");

                // Reordered items: 1 Reset event
                bool changed3 = collection.ReplaceAll(new[] { "c", "b", "a" });
                AssertTrue(changed3, "reordered ReplaceAll should return true");
                AssertEqual(1, collectionEvents.Count, "single Reset event on reorder");
                AssertEqual("c,b,a", string.Join(",", collection), "reordered contents");

                // Empty list: 1 Reset event
                collectionEvents.Clear();
                bool changed4 = collection.ReplaceAll(Array.Empty<string>());
                AssertTrue(changed4, "clearing via ReplaceAll should return true");
                AssertEqual(0, collection.Count, "count after empty ReplaceAll");
                AssertEqual(1, collectionEvents.Count, "single Reset event on clear");

                // Already empty: 0 events
                collectionEvents.Clear();
                bool changed5 = collection.ReplaceAll(Array.Empty<string>());
                AssertTrue(!changed5, "empty->empty should return false");
                AssertEqual(0, collectionEvents.Count, "zero events for empty->empty");
            });

            Console.WriteLine($"\nUnit Tests Summary: {_passed} passed, {_failed} failed.\n");
            if (_failed > 0) return 1;

            // === Performance Benchmarks ===
            Console.WriteLine("=== Performance Benchmarks (Target: < 16ms UI-thread budget) ===\n");
            RunBenchmarks();

            return _failed > 0 ? 1 : 0;
        }

        private static void RunBenchmarks()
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

            AssertEqual(legacySink, cachedSink, "Benchmark 1 output parity");
            Console.WriteLine($"[BENCH] DisplayText ({readCount} reads on 1MB text):");
            Console.WriteLine($"        Before (uncached Regex): {legacyDisplayMs:F3} ms");
            Console.WriteLine($"        After  (cached single-pass): {cachedDisplayMs:F4} ms");
            Console.WriteLine($"        Speedup: {(cachedDisplayMs > 0 ? legacyDisplayMs / cachedDisplayMs : double.PositiveInfinity):F1}x");
            AssertTrue(cachedDisplayMs < 16.0, $"Cached DisplayText exceeded 16ms budget: {cachedDisplayMs:F3}ms");

            // Benchmark 2: Rapid search filtering (25 clipboard items x 10 keystrokes, comparing legacy per-keystroke
            // OrderByDescending + Clear/Add vs debounced 1-shot two-pass FilterAndOrder + BatchObservableCollection.ReplaceAll)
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

            // Legacy: runs on every keystroke with OrderByDescending + Clear + per-item Add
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

            // New: debounced (1 final filter pass for rapid typing) + two-pass linear filter + BatchObservableCollection.ReplaceAll
            var batchObs = new BatchObservableCollection<TestClipboardItem>();
            var filterBuffer = new List<TestClipboardItem>(allItems.Count);
            int batchNotificationCount = 0;
            batchObs.CollectionChanged += (s, e) => batchNotificationCount++;

            sw.Restart();
            ClipboardFilterHelper.FilterAndOrder(allItems, keystrokes[^1], filterBuffer);
            batchObs.ReplaceAll(filterBuffer);
            sw.Stop();
            double newSearchMs = sw.Elapsed.TotalMilliseconds;

            AssertEqual(
                string.Join(",", legacyObs.Select(x => x.Id)),
                string.Join(",", batchObs.Select(x => x.Id)),
                "Benchmark 2 final search result parity");

            Console.WriteLine($"\n[BENCH] Rapid search typing ({keystrokes.Length} keystrokes over {allItems.Count} items):");
            Console.WriteLine($"        Before (every keystroke, LINQ sort + Clear/Add): {legacySearchMs:F4} ms ({legacyNotificationCount} CollectionChanged events)");
            Console.WriteLine($"        After  (debounced, 2-pass + ReplaceAll Reset):   {newSearchMs:F4} ms ({batchNotificationCount} CollectionChanged event)");
            AssertTrue(newSearchMs < 16.0, $"Batched search exceeded 16ms budget: {newSearchMs:F3}ms");
            AssertEqual(1, batchNotificationCount, "Expected exactly 1 Reset CollectionChanged event");

            // Also test 100 consecutive filter calls (stress test without debounce) to ensure even un-debounced calls are << 16ms
            sw.Restart();
            for (int iter = 0; iter < 100; iter++)
            {
                string q = keystrokes[iter % keystrokes.Length];
                ClipboardFilterHelper.FilterAndOrder(allItems, q, filterBuffer);
                batchObs.ReplaceAll(filterBuffer);
            }
            sw.Stop();
            double stressMs = sw.Elapsed.TotalMilliseconds;
            Console.WriteLine($"        Stress (100 consecutive filter+ReplaceAll):      {stressMs:F4} ms ({stressMs / 100.0:F5} ms/call)");
            AssertTrue(stressMs < 16.0, $"100 consecutive filter calls exceeded 16ms: {stressMs:F3}ms");

            Console.WriteLine("\nAll benchmarks verified well within the < 16ms frame budget!");
        }
    }
}
