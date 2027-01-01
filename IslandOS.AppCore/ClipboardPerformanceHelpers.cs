using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace IslandOS.UI
{
    public interface IClipboardFilterable
    {
        bool IsPinned { get; }
        string Text { get; }
        string SourceApp { get; }
        bool IsImage { get; }
    }

    public static class ClipboardTextFormatter
    {
        public const int MaxPreviewLength = 140;

        public static string FormatStrictlyOneLine(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";

            Span<char> buffer = stackalloc char[MaxPreviewLength + 1];
            int outLen = 0;
            bool pendingSpace = false;
            bool truncated = false;

            for (int i = 0; i < raw.Length; i++)
            {
                char c = raw[i];
                if (char.IsWhiteSpace(c))
                {
                    if (outLen > 0)
                    {
                        pendingSpace = true;
                    }
                    continue;
                }

                if (pendingSpace)
                {
                    if (outLen == MaxPreviewLength)
                    {
                        truncated = true;
                        break;
                    }

                    buffer[outLen++] = ' ';
                    pendingSpace = false;
                }

                if (outLen == MaxPreviewLength)
                {
                    truncated = true;
                    break;
                }

                buffer[outLen++] = c;
            }

            if (outLen == 0) return "";
            if (truncated)
            {
                buffer[outLen++] = '…';
            }

            return new string(buffer.Slice(0, outLen));
        }
    }

    public static class ClipboardFilterHelper
    {
        private const string ImageKeywords = "image screenshot photo picture";

        public static void FilterAndOrder<T>(IReadOnlyList<T> source, string query, List<T> destination)
            where T : IClipboardFilterable
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            if (destination == null) throw new ArgumentNullException(nameof(destination));

            destination.Clear();

            string trimmedQuery = query?.Trim() ?? "";
            bool hasQuery = !string.IsNullOrWhiteSpace(trimmedQuery);
            bool queryMatchesImageKeyword = hasQuery &&
                ImageKeywords.Contains(trimmedQuery, StringComparison.OrdinalIgnoreCase);

            // Pass 1: matching pinned items (preserves original relative order)
            for (int i = 0; i < source.Count; i++)
            {
                T item = source[i];
                if (item.IsPinned && MatchesQuery(item, trimmedQuery, hasQuery, queryMatchesImageKeyword))
                {
                    destination.Add(item);
                }
            }

            // Pass 2: matching unpinned items (preserves original relative order)
            for (int i = 0; i < source.Count; i++)
            {
                T item = source[i];
                if (!item.IsPinned && MatchesQuery(item, trimmedQuery, hasQuery, queryMatchesImageKeyword))
                {
                    destination.Add(item);
                }
            }
        }

        private static bool MatchesQuery<T>(T item, string query, bool hasQuery, bool queryMatchesImageKeyword)
            where T : IClipboardFilterable
        {
            if (!hasQuery) return true;

            return (item.Text != null && item.Text.Contains(query, StringComparison.OrdinalIgnoreCase)) ||
                   (item.SourceApp != null && item.SourceApp.Contains(query, StringComparison.OrdinalIgnoreCase)) ||
                   (item.IsImage && queryMatchesImageKeyword);
        }
    }

    public partial class BatchObservableCollection<T> : ObservableCollection<T>
    {
        public bool ReplaceAll(IReadOnlyList<T> items)
        {
            if (items == null) throw new ArgumentNullException(nameof(items));

            if (Count == items.Count)
            {
                bool identical = true;
                var comparer = EqualityComparer<T>.Default;
                for (int i = 0; i < Count; i++)
                {
                    if (!comparer.Equals(Items[i], items[i]))
                    {
                        identical = false;
                        break;
                    }
                }

                if (identical) return false;
            }

            CheckReentrancy();
            Items.Clear();
            for (int i = 0; i < items.Count; i++)
            {
                Items.Add(items[i]);
            }

            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
            return true;
        }
    }
}
