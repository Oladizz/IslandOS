using System;

namespace IslandOS.UI
{
    public class PersistedSettings
    {
        public bool ExpandOnClick { get; set; } = true;
        public bool SwitchTabsOnHover { get; set; } = false;
        public bool AlwaysShowInAltTab { get; set; } = false;
        public bool AutoNotification { get; set; } = true;
        public bool MuteStatusAnnouncements { get; set; } = false;
        public bool InternalAlertsEnabled { get; set; } = true;
        public int CustomFocusMinutes { get; set; } = 25;
        public int CustomBreakMinutes { get; set; } = 5;
        public bool IsPositionLocked { get; set; } = true;
        public double CustomOffsetX { get; set; } = 0;
        public double CustomOffsetY { get; set; } = 8;
        public string TargetMonitorId { get; set; } = string.Empty;
        public bool RamAlertEnabled { get; set; } = true;
        public int RamAlertThreshold { get; set; } = 80;
        public bool ShowSystemHuds { get; set; } = true;
        public bool ShowIdleMetrics { get; set; } = true;
        public bool AutoUpdateEnabled { get; set; } = true;
        public bool WatchDownloadsFolder { get; set; } = true;
        public string PreferredMusicApp { get; set; } = "Spotify";
        public string CollapsedShellStyle { get; set; } = "FloatingPill";
        public bool FocusUiMode { get; set; } = false;
        public string VoiceTriggerMode { get; set; } = "HotkeyOnly";
        public bool VoiceNoiseCancellationEnabled { get; set; } = true;
        public string SelectedMicDeviceId { get; set; } = string.Empty;
        public bool AutocorrectEnabled { get; set; } = true;
        public bool AutocorrectShowSuggestions { get; set; } = true;
        public bool AutocorrectAutoCapitalize { get; set; } = true;
        public bool AutocorrectDoubleSpacePeriod { get; set; } = true;
        public bool AutocorrectSkipCodeApps { get; set; } = true;
        public System.Collections.Generic.List<string> AutocorrectIgnoredWords { get; set; } = new System.Collections.Generic.List<string>();
        public System.Collections.Generic.Dictionary<string, string> AutocorrectLearnedPairs { get; set; } = new System.Collections.Generic.Dictionary<string, string>();
        public PersistedHotkeySettings Hotkeys { get; set; }
        public System.Collections.Generic.List<string> MutedBackgroundTrayApps { get; set; } = new System.Collections.Generic.List<string>();
    }

    public class MediaHistoryItem
    {
        public string Title { get; set; } = "";
        public string Artist { get; set; } = "";
        public string AppName { get; set; } = "Spotify";
        public string ThumbnailPath { get; set; } = "";
        public DateTime PlayedAtUtc { get; set; } = DateTime.UtcNow;
    }

    public class PersistedTaskItem
    {
        public string Id { get; set; }
        public string Title { get; set; }
        public string DueTimeText { get; set; }
        public DateTime CreatedAt { get; set; }
        public bool IsCompleted { get; set; }
        public bool Notified { get; set; }
    }

    public class PersistedClipboardItem
    {
        public string Id { get; set; }
        public string Text { get; set; }
        public string SourceApp { get; set; }
        public string TimeString { get; set; }
        public bool IsPinned { get; set; }
        public bool IsMasked { get; set; }
        public bool IsImage { get; set; }
        public string ImagePath { get; set; }
        public string ImageDimensions { get; set; }
    }

    public class PersistedCalendarEvent
    {
        public string Id { get; set; }
        public DateTime Date { get; set; }
        public string Title { get; set; }
        public string TimeText { get; set; }
        public string MeetingUrl { get; set; }
    }
}
