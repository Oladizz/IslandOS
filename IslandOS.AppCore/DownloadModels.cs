using System;
using System.Collections.Generic;
using System.Globalization;

namespace IslandOS.UI
{
    public enum DownloadSource
    {
        Browser,
        AppUpdate,
        TinyAsr
    }

    public enum DownloadVisualState
    {
        Idle,
        Active,
        Completed,
        Failed
    }

    public sealed record BrowserDownloadEntry(
        string StagingPath,
        string DisplayName,
        long BytesTransferred,
        double BytesPerSecond,
        DateTime StartedUtc,
        DateTime LastUpdatedUtc);

    public sealed record BrowserDownloadCompletion(
        string FinalPath,
        string DisplayName,
        long BytesTransferred,
        DateTime CompletedUtc);

    public sealed class DownloadsWatcherSnapshot
    {
        public static readonly DownloadsWatcherSnapshot Empty = new DownloadsWatcherSnapshot(
            Array.Empty<BrowserDownloadEntry>(),
            null,
            0);

        public DownloadsWatcherSnapshot(
            IReadOnlyList<BrowserDownloadEntry> activeDownloads,
            BrowserDownloadCompletion latestCompletion,
            long completionSequence)
        {
            ActiveDownloads = activeDownloads ?? Array.Empty<BrowserDownloadEntry>();
            LatestCompletion = latestCompletion;
            CompletionSequence = completionSequence;
        }

        public IReadOnlyList<BrowserDownloadEntry> ActiveDownloads { get; }
        public BrowserDownloadCompletion LatestCompletion { get; }
        public long CompletionSequence { get; }
    }

    public sealed record DownloadAnnouncement(
        string Message,
        bool IsAlert,
        string ActivityId);

    public sealed record UnifiedDownloadItem(
        DownloadSource Source,
        string Title,
        bool IsIndeterminate,
        int Percent,
        long BytesTransferred,
        double BytesPerSecond,
        string FinalFilePath,
        string TargetTab,
        string CompactLabel,
        string TooltipText,
        string AccessibleName,
        string ErrorMessage = null);

    public sealed class UnifiedDownloadSnapshot
    {
        public static readonly UnifiedDownloadSnapshot Idle = new UnifiedDownloadSnapshot(
            DownloadVisualState.Idle,
            null,
            0,
            null);

        public UnifiedDownloadSnapshot(
            DownloadVisualState state,
            UnifiedDownloadItem primaryDownload,
            int activeCount,
            DownloadAnnouncement announcement)
        {
            State = state;
            PrimaryDownload = primaryDownload;
            ActiveCount = activeCount;
            Announcement = announcement;
        }

        public DownloadVisualState State { get; }
        public UnifiedDownloadItem PrimaryDownload { get; }
        public int ActiveCount { get; }
        public DownloadAnnouncement Announcement { get; }

        public bool ShouldShowBadge => State != DownloadVisualState.Idle && PrimaryDownload != null;
    }

    public static class DownloadFormattingHelper
    {
        public static string FormatBytes(long bytes)
        {
            if (bytes <= 0)
            {
                return "0 B";
            }

            if (bytes < 1024)
            {
                return $"{bytes} B";
            }

            double kb = bytes / 1024.0;
            if (kb < 1024.0)
            {
                return kb >= 100
                    ? string.Create(CultureInfo.InvariantCulture, $"{kb:0} KB")
                    : string.Create(CultureInfo.InvariantCulture, $"{kb:0.0} KB");
            }

            double mb = kb / 1024.0;
            if (mb < 1024.0)
            {
                return mb >= 100
                    ? string.Create(CultureInfo.InvariantCulture, $"{mb:0} MB")
                    : string.Create(CultureInfo.InvariantCulture, $"{mb:0.0} MB");
            }

            double gb = mb / 1024.0;
            return string.Create(CultureInfo.InvariantCulture, $"{gb:0.00} GB");
        }

        public static string FormatSpeed(double bytesPerSecond)
        {
            if (bytesPerSecond <= 0 || double.IsNaN(bytesPerSecond) || double.IsInfinity(bytesPerSecond))
            {
                return string.Empty;
            }

            if (bytesPerSecond < 1024.0)
            {
                return string.Create(CultureInfo.InvariantCulture, $"{bytesPerSecond:0} B/s");
            }

            double kbPerSec = bytesPerSecond / 1024.0;
            if (kbPerSec < 1024.0)
            {
                return string.Create(CultureInfo.InvariantCulture, $"{kbPerSec:0} KB/s");
            }

            double mbPerSec = kbPerSec / 1024.0;
            return mbPerSec >= 100
                ? string.Create(CultureInfo.InvariantCulture, $"{mbPerSec:0} MB/s")
                : string.Create(CultureInfo.InvariantCulture, $"{mbPerSec:0.0} MB/s");
        }

        public static string FormatCompactBrowserProgress(long bytesTransferred, double bytesPerSecond)
        {
            if (bytesPerSecond >= 1024.0)
            {
                return FormatSpeed(bytesPerSecond);
            }

            if (bytesTransferred > 0)
            {
                return FormatBytes(bytesTransferred);
            }

            return "DL";
        }
    }
}
