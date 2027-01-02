using System;
using System.IO;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using IslandOS.UI.Accessibility;
using IslandOS.UI.Controls;
using WinRT.Interop;
using Windows.ApplicationModel.DataTransfer;
using Windows.Media.Control;
using Windows.Storage;
using Windows.Storage.FileProperties;
using Windows.Storage.Pickers;
using Windows.System;

namespace IslandOS.UI
{
    public sealed partial class MainWindow
    {
        // ====================================================================
        // 6. MEDIA / SPOTIFY MODULE (CIRCULAR ALBUM ART IN COLLAPSED PILL)
        // ====================================================================
        private void SetupMediaSync()
        {
            RunUiAction(nameof(SetupMediaSync), async () =>
            {
                _smtcManager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
                if (_smtcManager != null)
                {
                    _smtcManager.CurrentSessionChanged += SmtcManager_CurrentSessionChanged;
                    AttachSession(_smtcManager.GetCurrentSession());
                }
            });
        }

        private void SmtcManager_CurrentSessionChanged(GlobalSystemMediaTransportControlsSessionManager sender, CurrentSessionChangedEventArgs args)
        {
            DispatcherQueue.TryEnqueue(() => AttachSession(sender.GetCurrentSession()));
        }

        private void CurrentSession_MediaPropertiesChanged(GlobalSystemMediaTransportControlsSession sender, MediaPropertiesChangedEventArgs args)
        {
            DispatcherQueue.TryEnqueue(() => { if (sender == _currentSession) UpdateMedia(sender); });
        }

        private void CurrentSession_PlaybackInfoChanged(GlobalSystemMediaTransportControlsSession sender, PlaybackInfoChangedEventArgs args)
        {
            DispatcherQueue.TryEnqueue(() => { if (sender == _currentSession) UpdateMedia(sender); });
        }

        private void CurrentSession_TimelinePropertiesChanged(GlobalSystemMediaTransportControlsSession sender, TimelinePropertiesChangedEventArgs args)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (sender == _currentSession && IsMediaPanelVisible) UpdateTimeline(sender);
            });
        }

        private void AttachSession(GlobalSystemMediaTransportControlsSession session)
        {
            if (ReferenceEquals(session, _currentSession) && session != null)
            {
                return;
            }

            if (_currentSession != null)
            {
                try
                {
                    _currentSession.MediaPropertiesChanged -= CurrentSession_MediaPropertiesChanged;
                    _currentSession.PlaybackInfoChanged -= CurrentSession_PlaybackInfoChanged;
                    _currentSession.TimelinePropertiesChanged -= CurrentSession_TimelinePropertiesChanged;
                }
                catch { }
            }

            _currentSession = session;
            _loadedArtTrackKey = "";

            if (session != null)
            {
                session.MediaPropertiesChanged += CurrentSession_MediaPropertiesChanged;
                session.PlaybackInfoChanged += CurrentSession_PlaybackInfoChanged;
                session.TimelinePropertiesChanged += CurrentSession_TimelinePropertiesChanged;
            }
            UpdateMedia(session);
            if (IsMediaPanelVisible)
            {
                UpdateTimeline(session);
            }
        }

        private void UpdateMedia(GlobalSystemMediaTransportControlsSession session)
        {
            RunUiAction(nameof(UpdateMedia), async () =>
            {
                int updateVersion = ++_mediaUpdateVersion;

                if (session == null)
                {
                    _isMediaActive = false;
                    _isMediaPlaying = false;
                    _loadedArtTrackKey = "";
                    CollapsedTrackTitle.Text = "";
                    CollapsedAlbumArtBrush.ImageSource = null;
                    CollapsedAlbumArtEllipse.Visibility = Visibility.Collapsed;
                    if (MediaPlayPauseBtn != null)
                    {
                        MediaPlayPauseBtn.Glyph = "\uF5B0";
                        AutomationHelper.UpdateMediaPlayPauseButton(MediaPlayPauseBtn, false);
                    }
                    if (MediaShuffleBtn != null)
                    {
                        MediaShuffleBtn.IsChecked = false;
                        MediaShuffleBtn.GlyphForeground = GetCachedBrush(255, 148, 163, 184);
                        AutomationHelper.UpdateMediaShuffleButton(MediaShuffleBtn, false);
                    }
                    if (MediaRepeatBtn != null)
                    {
                        MediaRepeatBtn.IsChecked = false;
                        MediaRepeatBtn.GlyphForeground = GetCachedBrush(255, 148, 163, 184);
                        AutomationHelper.UpdateMediaRepeatButton(MediaRepeatBtn, Windows.Media.MediaPlaybackAutoRepeatMode.None);
                    }
                    ApplyIdleMediaFallback();
                    UpdatePreferredMusicAppButtonVisibility();
                    UpdateCollapsedState();
                    SyncAudioWaveformState();
                    return;
                }

                try
                {
                    var info = await session.TryGetMediaPropertiesAsync();
                    if (updateVersion != _mediaUpdateVersion || session != _currentSession) return;

                    var playbackInfo = session.GetPlaybackInfo();
                    string appName = GetFriendlyMediaAppName(session.SourceAppUserModelId);

                    string title = info != null && !string.IsNullOrWhiteSpace(info.Title) ? info.Title : "Unknown Track";
                    string artist = info != null && !string.IsNullOrWhiteSpace(info.Artist) ? info.Artist : "Unknown Artist";

                    MediaTitleText.Text = title;
                    MediaArtistText.Text = artist;
                    CollapsedTrackTitle.Text = title;

                    if (playbackInfo != null)
                    {
                        var status = playbackInfo.PlaybackStatus;
                        _isMediaPlaying = status == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                        _isMediaActive = _isMediaPlaying || status == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused;

                        MediaPlayPauseBtn.Glyph = _isMediaPlaying ? "\uE769" : "\uF5B0";
                        AutomationHelper.UpdateMediaPlayPauseButton(MediaPlayPauseBtn, _isMediaPlaying);

                        MediaSourceStatusText.Text = appName;
                        MediaSourceStatusText.Visibility = Visibility.Visible;
                        MediaSourceDot.Visibility = Visibility.Visible;
                        MediaSourceDot.Foreground = _isMediaPlaying
                            ? GetCachedBrush(255, 29, 185, 84)
                            : GetCachedBrush(255, 100, 116, 139);

                        bool shuffle = playbackInfo.IsShuffleActive ?? false;
                        MediaShuffleBtn.IsChecked = shuffle;
                        MediaShuffleBtn.GlyphForeground = shuffle
                            ? GetCachedBrush(255, 29, 185, 84)
                            : GetCachedBrush(255, 148, 163, 184);
                        AutomationHelper.UpdateMediaShuffleButton(MediaShuffleBtn, shuffle);

                        var repeat = playbackInfo.AutoRepeatMode ?? Windows.Media.MediaPlaybackAutoRepeatMode.None;
                        MediaRepeatBtn.IsChecked = AccessibleStateFormatter.GetMediaRepeatToggleState((int)repeat);
                        MediaRepeatBtn.GlyphForeground = repeat != Windows.Media.MediaPlaybackAutoRepeatMode.None
                            ? GetCachedBrush(255, 29, 185, 84)
                            : GetCachedBrush(255, 148, 163, 184);
                        AutomationHelper.UpdateMediaRepeatButton(MediaRepeatBtn, repeat);
                    }
                    else
                    {
                        _isMediaActive = false;
                        _isMediaPlaying = false;
                        MediaPlayPauseBtn.Glyph = "\uF5B0";
                        AutomationHelper.UpdateMediaPlayPauseButton(MediaPlayPauseBtn, false);
                        MediaSourceStatusText.Text = appName;
                        MediaSourceStatusText.Visibility = Visibility.Visible;
                        MediaSourceDot.Visibility = Visibility.Collapsed;
                    }

                    UpdatePreferredMusicAppButtonVisibility();
                    SyncAudioWaveformState();

                    string trackKey = $"{title}|{artist}";
                    bool trackChanged = !string.Equals(_lastMediaTrackKey, trackKey, StringComparison.Ordinal);
                    if (_isMediaPlaying && !string.IsNullOrEmpty(_lastMediaTrackKey) && trackChanged && !_isExpanded)
                    {
                        ShowNotificationBanner("NOW PLAYING", title, artist, "\uE189", "Media");
                    }
                    if (_isMediaActive) _lastMediaTrackKey = trackKey;
                    if (trackChanged && _isExpanded && _activeTab == "Media")
                    {
                        RefreshMediaHistoryUI(recalculateSize: false);
                    }

                    UpdateCollapsedState();

                    if (trackKey == _loadedArtTrackKey && AlbumArtImage.Source != null)
                    {
                        return;
                    }

                    string cachedThumbPath = "";
                    if (info?.Thumbnail != null)
                    {
                        using var stream = await info.Thumbnail.OpenReadAsync();
                        if (updateVersion != _mediaUpdateVersion || session != _currentSession) return;

                        var bmp = new BitmapImage
                        {
                            DecodePixelWidth = 72,
                            DecodePixelType = DecodePixelType.Logical
                        };
                        await bmp.SetSourceAsync(stream);
                        if (updateVersion != _mediaUpdateVersion || session != _currentSession) return;

                        AlbumArtImage.Source = bmp;
                        AutomationHelper.UpdateAlbumArt(AlbumArtImage, title, artist);
                        CollapsedAlbumArtBrush.ImageSource = bmp;
                        CollapsedAlbumArtEllipse.Visibility = Visibility.Visible;
                        _loadedArtTrackKey = trackKey;

                        bool isDedicatedMusic = IsDedicatedMusicApp(session.SourceAppUserModelId, appName);
                        try
                        {
                            if (isDedicatedMusic && !string.IsNullOrEmpty(_mediaArtDir) && title != "Unknown Track")
                            {
                                Directory.CreateDirectory(_mediaArtDir);
                                string safeHash = Math.Abs(trackKey.GetHashCode()).ToString("X8");
                                cachedThumbPath = Path.Combine(_mediaArtDir, $"{safeHash}.img");
                                _activeMediaArtPath = cachedThumbPath;
                                if (!File.Exists(cachedThumbPath))
                                {
                                    stream.Seek(0);
                                    using (var netStream = stream.AsStreamForRead())
                                    using (var fs = File.Create(cachedThumbPath))
                                    {
                                        await netStream.CopyToAsync(fs);
                                    }
                                    ScheduleMediaArtPrune(cachedThumbPath);
                                    if (updateVersion != _mediaUpdateVersion || session != _currentSession) return;
                                }
                            }
                        }
                        catch { cachedThumbPath = ""; }
                    }
                    else
                    {
                        _loadedArtTrackKey = "";
                        _activeMediaArtPath = "";
                        AlbumArtImage.Source = null;
                        AutomationHelper.UpdateAlbumArt(AlbumArtImage, null, null);
                        CollapsedAlbumArtBrush.ImageSource = null;
                        CollapsedAlbumArtEllipse.Visibility = Visibility.Collapsed;
                    }

                    if (_isMediaActive && title != "Unknown Track" && IsDedicatedMusicApp(session.SourceAppUserModelId, appName))
                    {
                        RecordMediaHistory(title, artist, appName, cachedThumbPath);
                    }
                }
                catch
                {
                    if (updateVersion == _mediaUpdateVersion)
                    {
                        UpdateCollapsedState();
                    }
                }
            });
        }

        private void ScheduleMediaArtPrune(string activeFilePath = null)
        {
            string artDir = _mediaArtDir;
            if (string.IsNullOrWhiteSpace(artDir))
            {
                return;
            }

            if (Interlocked.Exchange(ref _mediaArtPruneInFlight, 1) != 0)
            {
                return;
            }

            string protectedPath = string.IsNullOrWhiteSpace(activeFilePath) ? _activeMediaArtPath : activeFilePath;
            _ = Task.Run(() =>
            {
                try
                {
                    IdleMemoryHygiene.PruneMediaArtDirectory(artDir, protectedPath);
                }
                catch { }
                finally
                {
                    Volatile.Write(ref _mediaArtPruneInFlight, 0);
                }
            });
        }

        private bool IsDedicatedMusicApp(string appId, string friendlyName)
        {
            string idLower = (appId ?? "").ToLowerInvariant();
            string nameLower = (friendlyName ?? "").ToLowerInvariant();

            // Explicitly exclude web browsers so random X/Facebook/Instagram/website audio never enters history
            if (idLower.Contains("chrome") || idLower.Contains("msedge") || idLower.Contains("firefox") ||
                idLower.Contains("brave") || idLower.Contains("opera") || idLower.Contains("vivaldi") ||
                idLower.Contains("waterfox") || idLower.Contains("arc.exe") ||
                nameLower == "chrome" || nameLower == "edge" || nameLower == "firefox" || nameLower == "brave")
            {
                return false;
            }

            // Whitelist dedicated music players
            return nameLower == "spotify" ||
                   nameLower == "apple music" ||
                   nameLower == "youtube music" ||
                   nameLower == "vlc" ||
                   nameLower == "foobar2000" ||
                   nameLower == "tidal" ||
                   nameLower == "deezer" ||
                   nameLower == "amazon music" ||
                   nameLower == "musicbee" ||
                   nameLower == "aimp" ||
                   nameLower == "winamp" ||
                   nameLower == "media player" ||
                   idLower.Contains("spotify") ||
                   idLower.Contains("applemusic") ||
                   idLower.Contains("itunes") ||
                   idLower.Contains("zunemusic") ||
                   idLower.Contains("tidal") ||
                   idLower.Contains("deezer") ||
                   idLower.Contains("amazonmusic") ||
                   idLower.Contains("musicbee") ||
                   idLower.Contains("foobar") ||
                   idLower.Contains("vlc");
        }

        private string GetFriendlyMediaAppName(string appId)
        {
            if (string.IsNullOrWhiteSpace(appId)) return "Media";
            string lower = appId.ToLowerInvariant();
            if (lower.Contains("spotify")) return "Spotify";
            if (lower.Contains("applemusic") || lower.Contains("itunes") || lower.Contains("music.ui")) return "Apple Music";
            if (lower.Contains("youtubemusic") || lower.Contains("youtube music")) return "YouTube Music";
            if (lower.Contains("soundcloud")) return "SoundCloud";
            if (lower.Contains("chrome")) return "Chrome";
            if (lower.Contains("msedge") || lower.Contains("microsoftedge") || lower.Contains("edge")) return "Edge";
            if (lower.Contains("firefox") || lower.Contains("308046b0af4a39cb")) return "Firefox";
            if (lower.Contains("brave")) return "Brave";
            if (lower.Contains("opera")) return "Opera";
            if (lower.Contains("vivaldi")) return "Vivaldi";
            if (lower.Contains("arc.exe") || lower.Contains("thebrowser.arc")) return "Arc";
            if (lower.Contains("vlc")) return "VLC";
            if (lower.Contains("foobar")) return "foobar2000";
            if (lower.Contains("tidal")) return "TIDAL";
            if (lower.Contains("deezer")) return "Deezer";
            if (lower.Contains("amazonmusic")) return "Amazon Music";
            if (lower.Contains("musicbee")) return "MusicBee";
            if (lower.Contains("aimp")) return "AIMP";
            if (lower.Contains("winamp")) return "Winamp";
            if (lower.Contains("zunemusic") || lower.Contains("wmplayer") || lower.Contains("mediaplayer")) return "Media Player";
            if (lower.Contains("zunevideo")) return "Movies & TV";
            if (lower.Contains("potplayer")) return "PotPlayer";
            if (lower.Contains("mpc-hc") || lower.Contains("mpc-be")) return "MPC";
            if (lower.Contains("mpv")) return "mpv";
            if (lower.Contains("discord")) return "Discord";
            if (lower.Contains("telegram")) return "Telegram";
            if (lower.Contains("whatsapp")) return "WhatsApp";
            if (lower.Contains("plex")) return "Plex";
            if (lower.Contains("jellyfin")) return "Jellyfin";
            if (lower.Contains("netflix")) return "Netflix";
            if (lower.Contains("primevideo")) return "Prime Video";

            int bang = appId.IndexOf('!');
            string clean = bang > 0 ? appId.Substring(0, bang) : appId;
            clean = Path.GetFileNameWithoutExtension(clean);
            int underscore = clean.IndexOf('_');
            if (underscore > 0 && clean.Length - underscore >= 10)
            {
                clean = clean.Substring(0, underscore);
            }
            int lastDot = clean.LastIndexOf('.');
            if (lastDot >= 0 && lastDot < clean.Length - 1)
            {
                clean = clean.Substring(lastDot + 1);
            }
            return string.IsNullOrWhiteSpace(clean) ? "Media" : clean;
        }

        private void UpdatePreferredMusicAppButtonVisibility()
        {
            if (PreferredMusicAppBtn == null) return;
            // Keep source name ONLY on the left when media is active or when the left source label already names the app.
            bool hideForActiveMedia = _currentSession != null || _isMediaActive;
            bool leftLabelPopulated = !string.IsNullOrWhiteSpace(MediaSourceStatusText?.Text);
            if (hideForActiveMedia)
            {
                PreferredMusicAppBtn.Visibility = Visibility.Collapsed;
            }
            else
            {
                PreferredMusicAppBtn.Visibility = Visibility.Visible;
                if (PreferredMusicAppText != null)
                {
                    PreferredMusicAppText.Text = _preferredMusicApp;
                    PreferredMusicAppText.Visibility = leftLabelPopulated ? Visibility.Collapsed : Visibility.Visible;
                }
            }
        }

        private async Task LoadMediaHistoryAsync()
        {
            List<MediaHistoryItem> filtered = null;
            try
            {
                if (!string.IsNullOrEmpty(_mediaHistoryPath))
                {
                    var items = await _jsonStore.ReadAsync(_mediaHistoryPath, IslandOSJsonContext.Default.ListMediaHistoryItem);
                    if (items != null)
                    {
                        filtered = items.Where(i => IsDedicatedMusicApp("", i.AppName)).Take(8).ToList();
                    }
                }
            }
            catch { }

            await EnqueueOnUiThreadAsync(() =>
            {
                if (filtered != null)
                {
                    if (!_mediaHistoryModifiedByUser)
                    {
                        _mediaHistory.Clear();
                        _mediaHistory.AddRange(filtered);
                    }
                    else
                    {
                        foreach (var item in filtered)
                        {
                            if (_mediaHistory.Count >= 8) break;
                            bool exists = _mediaHistory.Any(x =>
                                string.Equals(x.Title, item.Title, StringComparison.OrdinalIgnoreCase) &&
                                string.Equals(x.Artist, item.Artist, StringComparison.OrdinalIgnoreCase));
                            if (!exists)
                            {
                                _mediaHistory.Add(item);
                            }
                        }
                    }
                }

                RefreshMediaHistoryUI();
                if (_currentSession == null)
                {
                    ApplyIdleMediaFallback();
                }
            });
        }

        private void SaveMediaHistory()
        {
            try
            {
                if (!string.IsNullOrEmpty(_mediaHistoryPath))
                {
                    _mediaHistoryModifiedByUser = true;
                    var snapshot = _mediaHistory.Select(m => new MediaHistoryItem
                    {
                        Title = m.Title,
                        Artist = m.Artist,
                        AppName = m.AppName,
                        ThumbnailPath = m.ThumbnailPath,
                        PlayedAtUtc = m.PlayedAtUtc
                    }).ToList();
                    _jsonStore.ScheduleSave(_mediaHistoryPath, snapshot, IslandOSJsonContext.Default.ListMediaHistoryItem);
                }
            }
            catch { }
        }

        private void RecordMediaHistory(string title, string artist, string appName, string thumbnailPath)
        {
            if (!_storeHydration.IsHydrated(SecondaryStoreKind.MediaHistory))
            {
                _ = RecordMediaHistoryAfterHydrationAsync(title, artist, appName, thumbnailPath);
                return;
            }

            RecordMediaHistoryCore(title, artist, appName, thumbnailPath);
        }

        private async Task RecordMediaHistoryAfterHydrationAsync(string title, string artist, string appName, string thumbnailPath)
        {
            try
            {
                await EnsureMediaHistoryStoreHydratedAsync();
                await EnqueueOnUiThreadAsync(() => RecordMediaHistoryCore(title, artist, appName, thumbnailPath));
            }
            catch { }
        }

        private void RecordMediaHistoryCore(string title, string artist, string appName, string thumbnailPath)
        {
            try
            {
                string resolvedAppName = string.IsNullOrWhiteSpace(appName) ? _preferredMusicApp : appName;
                var existing = _mediaHistory.FirstOrDefault(x =>
                    string.Equals(x.Title, title, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(x.Artist, artist, StringComparison.OrdinalIgnoreCase));

                string thumbToKeep = !string.IsNullOrEmpty(thumbnailPath) ? thumbnailPath : (existing?.ThumbnailPath ?? "");
                if (_mediaHistory.Count > 0)
                {
                    var top = _mediaHistory[0];
                    if (string.Equals(top.Title, title, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(top.Artist, artist, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(top.AppName, resolvedAppName, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(top.ThumbnailPath ?? "", thumbToKeep, StringComparison.OrdinalIgnoreCase))
                    {
                        return;
                    }
                }

                if (existing != null) _mediaHistory.Remove(existing);

                _mediaHistory.Insert(0, new MediaHistoryItem
                {
                    Title = title,
                    Artist = artist,
                    AppName = resolvedAppName,
                    ThumbnailPath = thumbToKeep,
                    PlayedAtUtc = DateTime.UtcNow
                });

                if (_mediaHistory.Count > 8)
                {
                    _mediaHistory.RemoveRange(8, _mediaHistory.Count - 8);
                }

                SaveMediaHistory();
                RefreshMediaHistoryUI();
            }
            catch { }
        }

        private void ApplyIdleMediaFallback()
        {
            if (MediaTitleText == null || MediaArtistText == null || MediaSourceStatusText == null || MediaSourceDot == null || AlbumArtImage == null)
            {
                return;
            }
            try
            {
                if (_mediaHistory.Count > 0)
                {
                    var last = _mediaHistory[0];
                    MediaTitleText.Text = last.Title;
                    MediaArtistText.Text = last.Artist;
                    MediaSourceStatusText.Text = last.AppName;
                    MediaSourceDot.Visibility = Visibility.Collapsed;

                    if (!string.IsNullOrEmpty(last.ThumbnailPath) && File.Exists(last.ThumbnailPath))
                    {
                        var bmp = new BitmapImage
                        {
                            DecodePixelWidth = 72,
                            DecodePixelType = DecodePixelType.Logical
                        };
                        bmp.UriSource = new Uri(last.ThumbnailPath);
                        AlbumArtImage.Source = bmp;
                        AutomationHelper.UpdateAlbumArt(AlbumArtImage, last.Title, last.Artist);
                    }
                    else
                    {
                        AlbumArtImage.Source = null;
                        AutomationHelper.UpdateAlbumArt(AlbumArtImage, null, null);
                    }
                }
                else
                {
                    MediaTitleText.Text = "No Track";
                    MediaArtistText.Text = "";
                    MediaSourceStatusText.Text = "";
                    MediaSourceDot.Visibility = Visibility.Collapsed;
                    AlbumArtImage.Source = null;
                    AutomationHelper.UpdateAlbumArt(AlbumArtImage, null, null);
                }
                UpdatePreferredMusicAppButtonVisibility();
            }
            catch { }
        }

        private void RefreshMediaHistoryUI(bool recalculateSize = true)
        {
            if (MediaHistoryPanel == null || MediaHistorySection == null) return;
            if (!(_isExpanded && _activeTab == "Media"))
            {
                _mediaHistoryUiDirty = true;
                return;
            }
            _mediaHistoryUiDirty = false;
            int renderGeneration = ++_mediaHistoryRenderGeneration;
            try
            {
                MediaHistoryPanel.Children.Clear();
                string shownTitle = MediaTitleText?.Text ?? "";
                string shownArtist = MediaArtistText?.Text ?? "";
                string activeAppLabel = MediaSourceStatusText?.Text ?? "";

                var items = _mediaHistory
                    .Where(x => !(string.Equals(x.Title, shownTitle, StringComparison.OrdinalIgnoreCase) &&
                                  string.Equals(x.Artist, shownArtist, StringComparison.OrdinalIgnoreCase)))
                    .Take(1)
                    .ToList();
                if (items.Count == 0)
                {
                    MediaHistorySection.Visibility = Visibility.Collapsed;
                    return;
                }

                MediaHistorySection.Visibility = Visibility.Visible;
                List<(Border ArtBorder, string ThumbnailPath)> pendingThumbnails = null;
                for (int i = 0; i < items.Count; i++)
                {
                    var item = items[i];
                    bool isMostRecent = (i == 0);

                    var rowGrid = new Grid { ColumnSpacing = 8 };
                    rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                    var artBorder = new Border
                    {
                        Width = 28,
                        Height = 28,
                        CornerRadius = new CornerRadius(7),
                        Background = GetCachedBrush(255, 22, 27, 38)
                    };
                    var fallbackIcon = new FontIcon
                    {
                        Glyph = "\uE189",
                        FontSize = 12,
                        Foreground = GetCachedBrush(255, 29, 185, 84),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    AutomationHelper.SetDecorative(fallbackIcon);
                    artBorder.Child = fallbackIcon;

                    if (!string.IsNullOrEmpty(item.ThumbnailPath))
                    {
                        pendingThumbnails ??= new List<(Border ArtBorder, string ThumbnailPath)>(items.Count);
                        pendingThumbnails.Add((artBorder, item.ThumbnailPath));
                    }
                    Grid.SetColumn(artBorder, 0);
                    rowGrid.Children.Add(artBorder);

                    bool showAppSuffix = !string.IsNullOrWhiteSpace(item.AppName) &&
                        !string.Equals(item.AppName, activeAppLabel, StringComparison.OrdinalIgnoreCase);
                    string subtitleText = showAppSuffix
                        ? (string.IsNullOrWhiteSpace(item.Artist) ? item.AppName : $"{item.Artist} • {item.AppName}")
                        : (item.Artist ?? "");

                    var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 0 };
                    textStack.Children.Add(new TextBlock
                    {
                        Text = item.Title,
                        Foreground = GetCachedBrush(255, 241, 245, 249),
                        FontSize = 11.5,
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        MaxLines = 1
                    });
                    textStack.Children.Add(new TextBlock
                    {
                        Text = subtitleText,
                        Foreground = GetCachedBrush(255, 148, 163, 184),
                        FontSize = 10,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        MaxLines = 1
                    });
                    Grid.SetColumn(textStack, 1);
                    rowGrid.Children.Add(textStack);

                    var playIcon = new FontIcon
                    {
                        Glyph = "\uF5B0",
                        FontSize = 11,
                        Foreground = new SolidColorBrush(isMostRecent
                            ? Windows.UI.Color.FromArgb(255, 29, 185, 84)
                            : Windows.UI.Color.FromArgb(255, 148, 163, 184)),
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    AutomationHelper.SetDecorative(playIcon);
                    Grid.SetColumn(playIcon, 2);
                    rowGrid.Children.Add(playIcon);

                    var rowButton = new Button
                    {
                        Style = Application.Current.Resources["IslandCardButtonStyle"] as Style,
                        Background = GetCachedBrush(18, 255, 255, 255),
                        CornerRadius = new CornerRadius(8),
                        Padding = new Thickness(7, 5, 10, 5),
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        HorizontalContentAlignment = HorizontalAlignment.Stretch,
                        Content = rowGrid
                    };
                    IslandStyling.SetSkipDepthStyling(rowButton, true);
                    string trackLabel = string.IsNullOrWhiteSpace(item.Artist)
                        ? (item.Title ?? "Play track")
                        : $"{item.Title} by {item.Artist}";
                    AutomationProperties.SetName(rowButton, trackLabel);

                    var capturedItem = item;
                    bool capturedIsTop = isMostRecent;
                    rowButton.PointerEntered += (s, ev) =>
                    {
                        rowButton.Background = GetCachedBrush(34, 29, 185, 84);
                    };
                    rowButton.PointerExited += (s, ev) =>
                    {
                        rowButton.Background = GetCachedBrush(18, 255, 255, 255);
                    };
                    rowButton.Click += (s, ev) => RunUiAction("MediaHistoryRow_Click", async () =>
                    {
                        if (capturedIsTop && _currentSession != null)
                        {
                            try { await _currentSession.TryPlayAsync(); } catch { }
                        }
                        else if (capturedIsTop)
                        {
                            await LaunchAndPlayPreferredMusicAppAsync(targetAppOverride: capturedItem.AppName);
                        }
                        else
                        {
                            string query = $"{capturedItem.Title} {capturedItem.Artist}".Trim();
                            await LaunchAndPlayPreferredMusicAppAsync(searchQuery: query, targetAppOverride: capturedItem.AppName);
                        }
                    });

                    MediaHistoryPanel.Children.Add(rowButton);
                }

                if (recalculateSize && _isExpanded && _activeTab == "Media")
                {
                    RecalculateTargetSize();
                }

                if (pendingThumbnails != null && pendingThumbnails.Count > 0)
                {
                    HydrateMediaHistoryThumbnailsAsync(renderGeneration, pendingThumbnails);
                }
            }
            catch { }
        }

        private void HydrateMediaHistoryThumbnailsAsync(
            int renderGeneration,
            List<(Border ArtBorder, string ThumbnailPath)> pendingThumbnails)
        {
            var pathsToCheck = new string[pendingThumbnails.Count];
            for (int i = 0; i < pendingThumbnails.Count; i++)
            {
                pathsToCheck[i] = pendingThumbnails[i].ThumbnailPath;
            }

            _ = Task.Run(() =>
            {
                var existsFlags = new bool[pathsToCheck.Length];
                bool anyExists = false;
                for (int i = 0; i < pathsToCheck.Length; i++)
                {
                    try
                    {
                        if (File.Exists(pathsToCheck[i]))
                        {
                            existsFlags[i] = true;
                            anyExists = true;
                        }
                    }
                    catch
                    {
                        existsFlags[i] = false;
                    }
                }

                if (!anyExists) return;

                DispatcherQueue?.TryEnqueue(() =>
                {
                    if (renderGeneration != _mediaHistoryRenderGeneration)
                    {
                        return;
                    }

                    if (!_isExpanded || _activeTab != "Media")
                    {
                        _mediaHistoryUiDirty = true;
                        return;
                    }

                    for (int i = 0; i < pendingThumbnails.Count; i++)
                    {
                        if (!existsFlags[i]) continue;
                        try
                        {
                            var (artBorder, thumbPath) = pendingThumbnails[i];
                            var bmp = new BitmapImage
                            {
                                DecodePixelWidth = 28,
                                DecodePixelType = DecodePixelType.Logical
                            };
                            bmp.UriSource = new Uri(thumbPath);
                            var thumbImage = new Image
                            {
                                Source = bmp,
                                Stretch = Stretch.UniformToFill
                            };
                            AutomationHelper.SetDecorative(thumbImage);
                            artBorder.Child = thumbImage;
                        }
                        catch { }
                    }
                });
            });
        }

        private void PreferredMusicApp_Click(object sender, RoutedEventArgs e)
        {
            string[] apps = { "Spotify", "YouTube Music", "Apple Music", "VLC" };
            int idx = Array.IndexOf(apps, _preferredMusicApp);
            _preferredMusicApp = apps[(idx + 1) % apps.Length];
            if (PreferredMusicAppText != null) PreferredMusicAppText.Text = _preferredMusicApp;
            SaveSettings();
            if (_currentSession == null) ApplyIdleMediaFallback();
            UpdatePreferredMusicAppButtonVisibility();
        }

        private async Task LaunchAndPlayPreferredMusicAppAsync(string searchQuery = null, string targetAppOverride = null)
        {
            if (_isLaunchingMusicApp) return;
            _isLaunchingMusicApp = true;
            try
            {
                string app = !string.IsNullOrWhiteSpace(targetAppOverride) &&
                             (targetAppOverride == "Spotify" || targetAppOverride == "Apple Music" || targetAppOverride == "YouTube Music" || targetAppOverride == "VLC")
                    ? targetAppOverride
                    : _preferredMusicApp;

                if (MediaSourceStatusText != null) MediaSourceStatusText.Text = app;
                if (MediaSourceDot != null)
                {
                    MediaSourceDot.Visibility = Visibility.Visible;
                    MediaSourceDot.Foreground = GetCachedBrush(255, 56, 189, 248);
                }

                bool launched = false;
                if (app == "Spotify")
                {
                    if (!string.IsNullOrWhiteSpace(searchQuery))
                    {
                        string uri = "spotify:search:" + Uri.EscapeDataString(searchQuery);
                        launched = ProcessLauncher.TryStartShell(uri);
                    }
                    else
                    {
                        string localSpotify = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Spotify", "Spotify.exe");
                        if (File.Exists(localSpotify))
                        {
                            launched = ProcessLauncher.TryStartShell(localSpotify);
                        }
                        if (!launched)
                        {
                            launched = ProcessLauncher.TryStartShell("spotify:");
                        }
                    }
                }
                else if (app == "YouTube Music")
                {
                    string url = !string.IsNullOrWhiteSpace(searchQuery)
                        ? "https://music.youtube.com/search?q=" + Uri.EscapeDataString(searchQuery)
                        : "https://music.youtube.com";
                    launched = ProcessLauncher.TryStartShell(url);
                }
                else if (app == "Apple Music")
                {
                    launched = ProcessLauncher.TryStartShell("music:");
                }
                else if (app == "VLC")
                {
                    if (ExecutablePathResolver.TryResolveVlcPath(out string vlcPath))
                    {
                        launched = ProcessLauncher.TryStart(new ProcessStartInfo
                        {
                            FileName = vlcPath,
                            UseShellExecute = false
                        });
                    }
                }

                // Wait for SMTC session to attach and automatically trigger playback
                if (string.IsNullOrWhiteSpace(searchQuery))
                {
                    bool played = false;
                    for (int attempt = 0; attempt < 16; attempt++)
                    {
                        await Task.Delay(450);
                        try
                        {
                            var sess = _smtcManager?.GetCurrentSession();
                            if (sess != null)
                            {
                                if (sess != _currentSession) AttachSession(sess);
                                var pb = sess.GetPlaybackInfo();
                                if (pb?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                                {
                                    played = true;
                                    break;
                                }
                                bool ok = await sess.TryPlayAsync();
                                if (ok)
                                {
                                    played = true;
                                    break;
                                }
                            }
                        }
                        catch { }
                    }

                    if (!played && launched)
                    {
                        AudioVolumeController.SendMediaPlayPauseKey();
                    }
                }
            }
            catch { }
            finally
            {
                _isLaunchingMusicApp = false;
                if (_currentSession == null) ApplyIdleMediaFallback();
            }
        }

        private void UpdateTimeline(GlobalSystemMediaTransportControlsSession session)
        {
            if (session == null || MediaProgressBar == null || MediaPositionText == null || MediaDurationText == null) return;
            try
            {
                var tl = session.GetTimelineProperties();
                if (tl != null)
                {
                    double totalSec = Math.Max(1, tl.EndTime.TotalSeconds);
                    double posSec = tl.Position.TotalSeconds;

                    if (_isMediaPlaying && tl.LastUpdatedTime != DateTimeOffset.MinValue)
                    {
                        double elapsed = (DateTimeOffset.UtcNow - tl.LastUpdatedTime).TotalSeconds;
                        if (elapsed > 0 && elapsed < 3600)
                            posSec = Math.Min(totalSec, posSec + elapsed);
                    }

                    MediaProgressBar.Maximum = totalSec;
                    MediaProgressBar.Value = Math.Clamp(posSec, 0, totalSec);

                    TimeSpan pos = TimeSpan.FromSeconds(posSec);
                    TimeSpan dur = TimeSpan.FromSeconds(tl.EndTime.TotalSeconds);
                    MediaPositionText.Text = $"{(int)pos.TotalMinutes}:{pos.Seconds:D2}";
                    MediaDurationText.Text = $"{(int)dur.TotalMinutes}:{dur.Seconds:D2}";
                }
            }
            catch { }
        }

        private void MediaPlayPause_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(MediaPlayPause_Click), async () =>
            {
                if (_currentSession != null)
                {
                    var pb = _currentSession.GetPlaybackInfo();
                    bool isPlaying = pb?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                    string appName = GetFriendlyMediaAppName(_currentSession.SourceAppUserModelId);
                    bool isMusicApp = IsDedicatedMusicApp(_currentSession.SourceAppUserModelId, appName);

                    // If something is actively playing (even a browser video), allow pausing it.
                    // If it's a dedicated music app (playing or paused), toggle play/pause normally.
                    if (isPlaying || isMusicApp)
                    {
                        await _currentSession.TryTogglePlayPauseAsync();
                        return;
                    }

                    // Otherwise current session is a paused browser/website reel — don't resume it!
                    // Look for any open dedicated music app session first, else launch preferred music app.
                    var musicSession = _smtcManager?.GetSessions()?.FirstOrDefault(s =>
                        IsDedicatedMusicApp(s.SourceAppUserModelId, GetFriendlyMediaAppName(s.SourceAppUserModelId)));
                    if (musicSession != null)
                    {
                        AttachSession(musicSession);
                        await musicSession.TryPlayAsync();
                        return;
                    }
                }

                await LaunchAndPlayPreferredMusicAppAsync();
            });
        }

        private void MediaPrev_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(MediaPrev_Click), async () =>
            {
                if (_currentSession != null) await _currentSession.TrySkipPreviousAsync();
            });
        }

        private void MediaNext_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(MediaNext_Click), async () =>
            {
                if (_currentSession != null) await _currentSession.TrySkipNextAsync();
            });
        }

        private void MediaShuffle_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(MediaShuffle_Click), async () =>
            {
                if (_currentSession != null)
                {
                    bool current = _currentSession.GetPlaybackInfo()?.IsShuffleActive ?? false;
                    bool next = !current;
                    MediaShuffleBtn.IsChecked = next;
                    AutomationHelper.UpdateMediaShuffleButton(MediaShuffleBtn, next);
                    await _currentSession.TryChangeShuffleActiveAsync(next);
                }
                else
                {
                    MediaShuffleBtn.IsChecked = false;
                    AutomationHelper.UpdateMediaShuffleButton(MediaShuffleBtn, false);
                }
            });
        }

        private void MediaRepeat_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(MediaRepeat_Click), async () =>
            {
                if (_currentSession != null)
                {
                    var current = _currentSession.GetPlaybackInfo()?.AutoRepeatMode ?? Windows.Media.MediaPlaybackAutoRepeatMode.None;
                    var next = current switch
                    {
                        Windows.Media.MediaPlaybackAutoRepeatMode.None => Windows.Media.MediaPlaybackAutoRepeatMode.List,
                        Windows.Media.MediaPlaybackAutoRepeatMode.List => Windows.Media.MediaPlaybackAutoRepeatMode.Track,
                        _ => Windows.Media.MediaPlaybackAutoRepeatMode.None
                    };
                    MediaRepeatBtn.IsChecked = AccessibleStateFormatter.GetMediaRepeatToggleState((int)next);
                    AutomationHelper.UpdateMediaRepeatButton(MediaRepeatBtn, next);
                    await _currentSession.TryChangeAutoRepeatModeAsync(next);
                }
                else
                {
                    MediaRepeatBtn.IsChecked = false;
                    AutomationHelper.UpdateMediaRepeatButton(MediaRepeatBtn, Windows.Media.MediaPlaybackAutoRepeatMode.None);
                }
            });
        }

        private sealed class WaveBarAnimator
        {
            public ScaleTransform Target { get; }
            public Storyboard Storyboard { get; }
            public DoubleAnimation Animation { get; }
            public SineEase Easing { get; }
            public WaveformGroup Group { get; }
            public int Generation { get; set; }

            public WaveBarAnimator(ScaleTransform target, WaveformGroup group)
            {
                Target = target;
                Group = group;
                Easing = new SineEase { EasingMode = EasingMode.EaseInOut };
                Animation = new DoubleAnimation
                {
                    EasingFunction = Easing
                };
                Storyboard = new Storyboard();
                Storyboard.SetTarget(Animation, Target);
                Storyboard.SetTargetProperty(Animation, "ScaleY");
                Storyboard.Children.Add(Animation);
            }
        }

        private WaveformGroup DetermineActiveWaveformGroup()
        {
            return WaveformVisibilitySelector.DetermineActiveWaveformGroup(
                isMediaPlaying: _isMediaPlaying,
                isHidden: _isHidden,
                isExpanded: _isExpanded,
                isNotificationShowing: _isNotificationShowing,
                isOsdHudActive: _isOsdHudActive,
                isDeviceAlertActive: _isDeviceAlertActive,
                isBatteryAlertActive: _isBatteryAlertActive,
                isMediaActive: _isMediaActive,
                activeTab: _activeTab);
        }

        private void EnsureWaveBarAnimatorsInitialized()
        {
            if (_collapsedWaveAnimators == null &&
                Wave1 != null && Wave2 != null && Wave3 != null && Wave4 != null)
            {
                _collapsedWaveAnimators = new[]
                {
                    CreateWaveBarAnimator(Wave1, WaveformGroup.Collapsed),
                    CreateWaveBarAnimator(Wave2, WaveformGroup.Collapsed),
                    CreateWaveBarAnimator(Wave3, WaveformGroup.Collapsed),
                    CreateWaveBarAnimator(Wave4, WaveformGroup.Collapsed)
                };
            }

            if (_expandedWaveAnimators == null &&
                PanelWave1 != null && PanelWave2 != null && PanelWave3 != null && PanelWave4 != null)
            {
                _expandedWaveAnimators = new[]
                {
                    CreateWaveBarAnimator(PanelWave1, WaveformGroup.Expanded),
                    CreateWaveBarAnimator(PanelWave2, WaveformGroup.Expanded),
                    CreateWaveBarAnimator(PanelWave3, WaveformGroup.Expanded),
                    CreateWaveBarAnimator(PanelWave4, WaveformGroup.Expanded)
                };
            }
        }

        private WaveBarAnimator CreateWaveBarAnimator(ScaleTransform target, WaveformGroup group)
        {
            var animator = new WaveBarAnimator(target, group);
            animator.Storyboard.Completed += (s, e) => OnWaveBarCompleted(animator);
            return animator;
        }

        private void SyncAudioWaveformState()
        {
            WaveformGroup targetGroup = DetermineActiveWaveformGroup();
            if (targetGroup == _activeWaveformGroup)
            {
                return;
            }

            EnsureWaveBarAnimatorsInitialized();
            if ((targetGroup == WaveformGroup.Collapsed && _collapsedWaveAnimators == null) ||
                (targetGroup == WaveformGroup.Expanded && _expandedWaveAnimators == null))
            {
                return;
            }

            _waveformGeneration++;
            StopWaveformGroup(_activeWaveformGroup);
            _activeWaveformGroup = targetGroup;
            StartWaveformGroup(targetGroup, _waveformGeneration);
        }

        private void StopWaveformGroup(WaveformGroup group)
        {
            WaveBarAnimator[] animators = group switch
            {
                WaveformGroup.Collapsed => _collapsedWaveAnimators,
                WaveformGroup.Expanded => _expandedWaveAnimators,
                _ => null
            };

            if (animators == null) return;

            for (int i = 0; i < animators.Length; i++)
            {
                animators[i].Storyboard.Stop();
                animators[i].Target.ScaleY = 0.25;
            }
        }

        private void StartWaveformGroup(WaveformGroup group, int generation)
        {
            WaveBarAnimator[] animators = group switch
            {
                WaveformGroup.Collapsed => _collapsedWaveAnimators,
                WaveformGroup.Expanded => _expandedWaveAnimators,
                _ => null
            };

            if (animators == null) return;

            for (int i = 0; i < animators.Length; i++)
            {
                StartWaveBarCycle(animators[i], generation);
            }
        }

        private void StartWaveBarCycle(WaveBarAnimator animator, int generation)
        {
            animator.Generation = generation;
            animator.Animation.To = _rnd.NextDouble() * 0.78 + 0.22;
            animator.Animation.Duration = new Duration(TimeSpan.FromMilliseconds(_rnd.Next(150, 270)));
            animator.Storyboard.Begin();
        }

        private void OnWaveBarCompleted(WaveBarAnimator animator)
        {
            if (animator.Generation != _waveformGeneration ||
                _activeWaveformGroup != animator.Group ||
                !_isMediaPlaying)
            {
                return;
            }

            StartWaveBarCycle(animator, _waveformGeneration);
        }

    }
}
