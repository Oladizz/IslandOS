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
        // 10. CALENDAR MODULE (SINGLE-MONTH GRID + COLORFUL AGENDA)
        // ====================================================================
        private async Task LoadCalendarDataAsync()
        {
            List<PersistedCalendarEvent> loaded = null;
            try
            {
                loaded = await _jsonStore.ReadAsync(_calendarDataPath, IslandOSJsonContext.Default.ListPersistedCalendarEvent);
                if (loaded != null)
                {
                    foreach (var ev in loaded)
                    {
                        if (ev != null)
                        {
                            ev.MeetingUrl = CalendarMeetingHelper.SanitizeMeetingUrl(ev.MeetingUrl);
                        }
                    }
                }
            }
            catch { }

            await EnqueueOnUiThreadAsync(() =>
            {
                if (loaded != null)
                {
                    if (!_calendarModifiedByUser)
                    {
                        _allCalendarEvents = loaded;
                    }
                    else
                    {
                        var existingIds = new HashSet<string>(_allCalendarEvents.Select(e => e.Id));
                        foreach (var ev in loaded)
                        {
                            if (existingIds.Add(ev.Id))
                            {
                                _allCalendarEvents.Add(ev);
                            }
                        }
                    }
                }
                RebuildCalendarEventDatesIndex();
                if (_isExpanded && _activeTab == "Calendar")
                {
                    RenderCalendarSnapshot(_selectedCalendarDate, announce: false);
                }
            });
        }

        private void RebuildCalendarEventDatesIndex()
        {
            CalendarCachePolicy.RebuildEventDateIndex(_allCalendarEvents.Select(ev => ev.Date), _calendarEventDates);
        }

        private void SaveCalendarData()
        {
            try
            {
                _calendarModifiedByUser = true;
                var snapshot = _allCalendarEvents.Select(e => new PersistedCalendarEvent
                {
                    Id = e.Id,
                    Date = e.Date,
                    Title = e.Title,
                    TimeText = e.TimeText,
                    MeetingUrl = e.MeetingUrl
                }).ToList();
                _jsonStore.ScheduleSave(_calendarDataPath, snapshot, IslandOSJsonContext.Default.ListPersistedCalendarEvent);
            }
            catch { }
        }

        private void RenderCalendarSnapshot(DateTime targetDate, bool announce = true)
        {
            if (CalendarPanel == null || CalendarDateText == null) return;

            DateTime normalizedDate = targetDate.Date;
            CalendarDateText.Text = targetDate.ToString("dddd, d MMMM").ToUpperInvariant();

            var dayEvents = new List<CalendarEventItem>();
            int colorIdx = 0;

            foreach (var ev in _allCalendarEvents
                .Where(e => e.Date.Date == normalizedDate)
                .OrderBy(e => e.TimeText))
            {
                string meetingUrl = CalendarMeetingHelper.SanitizeMeetingUrl(ev.MeetingUrl);
                string tag = ExtractMeetingPlatformTag(meetingUrl);
                var c = CalendarEventPalette[colorIdx++ % CalendarEventPalette.Length];
                dayEvents.Add(new CalendarEventItem
                {
                    Id = ev.Id,
                    Title = ev.Title,
                    TimeText = string.IsNullOrWhiteSpace(ev.TimeText) ? "All day" : ev.TimeText,
                    MeetingUrl = meetingUrl,
                    TagText = tag,
                    ColorBrush = GetCachedBrush(c.A, c.R, c.G, c.B)
                });
            }

            if (_calendarAppointmentCache.TryGetAny(normalizedDate, out var cachedWinRt) && cachedWinRt != null)
            {
                foreach (var a in cachedWinRt)
                {
                    var c = CalendarEventPalette[colorIdx++ % CalendarEventPalette.Length];
                    dayEvents.Add(new CalendarEventItem
                    {
                        Id = "",
                        Title = a.Subject,
                        TimeText = a.TimeText,
                        MeetingUrl = a.MeetingUrl,
                        TagText = a.TagText,
                        ColorBrush = GetCachedBrush(c.A, c.R, c.G, c.B)
                    });
                }
            }

            _calendarList.Clear();
            foreach (var item in dayEvents) _calendarList.Add(item);

            if (CalendarEmptyStateText != null)
            {
                bool wasVisible = CalendarEmptyStateText.Visibility == Visibility.Visible;
                bool isVisible = _calendarList.Count == 0;
                CalendarEmptyStateText.Visibility = isVisible ? Visibility.Visible : Visibility.Collapsed;
                if (announce && isVisible && !wasVisible)
                {
                    _accessibilityAnnouncer?.AnnounceStatus(CalendarEmptyStateText.Text, "islandos-calendar-status");
                }
            }
            if (CalendarListView != null) CalendarListView.Visibility = _calendarList.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

            if (_isCalendarGridView)
            {
                GenerateSingleMonthGrid();
            }

            if (_isExpanded && _activeTab == "Calendar")
            {
                RecalculateTargetSize();
            }
        }

        private void RefreshCalendarUI(bool announce = true)
        {
            if (CalendarPanel == null || CalendarDateText == null) return;

            DateTime targetDate = _selectedCalendarDate;
            DateTime normalizedDate = targetDate.Date;
            DateTime nowUtc = DateTime.UtcNow;

            // Render local persisted events and any cached WinRT appointments synchronously first
            RenderCalendarSnapshot(targetDate, announce);

            // Bump request version so any in-flight WinRT query for an older date/state is discarded
            long requestVersion = ++_calendarRefreshVersion;

            // Skip WinRT IPC when the selected date already has a fresh cache entry
            if (_calendarAppointmentCache.TryGetFresh(normalizedDate, nowUtc, out _))
            {
                return;
            }

            // Respect retry backoff when AppointmentStore acquisition previously failed
            if (_cachedAppointmentStore == null &&
                !CalendarCachePolicy.ShouldRetryStoreRequest(_calendarStoreLastFailureUtc, nowUtc, CalendarCachePolicy.DefaultStoreRetryBackoff))
            {
                return;
            }

            RunUiAction(nameof(RefreshCalendarUI), async () =>
            {
                try
                {
                    var store = _cachedAppointmentStore;
                    if (store == null)
                    {
                        store = await Windows.ApplicationModel.Appointments.AppointmentManager.RequestStoreAsync(
                            Windows.ApplicationModel.Appointments.AppointmentStoreAccessType.AllCalendarsReadOnly);
                        if (store == null)
                        {
                            _calendarStoreLastFailureUtc = DateTime.UtcNow;
                            return;
                        }

                        _cachedAppointmentStore = store;
                        _calendarStoreLastFailureUtc = null;
                    }

                    var appts = await store.FindAppointmentsAsync(normalizedDate, TimeSpan.FromDays(1));
                    var fetched = new List<CachedWinRtAppointment>(appts?.Count ?? 0);
                    if (appts != null)
                    {
                        List<ScheduledMeetingEntry> todayCache = normalizedDate == DateTime.Today
                            ? new List<ScheduledMeetingEntry>()
                            : null;
                        foreach (var a in appts)
                        {
                            string combined = $"{a.Subject} {a.Location} {a.Details}";
                            string url = ExtractUrl(combined);
                            string tag = ExtractMeetingPlatformTag(url);
                            fetched.Add(new CachedWinRtAppointment(
                                a.Subject,
                                a.AllDay ? "All day" : a.StartTime.ToString("HH:mm"),
                                url,
                                tag));

                            todayCache?.Add(new ScheduledMeetingEntry(
                                Id: a.LocalId ?? "",
                                Date: normalizedDate,
                                Title: a.Subject ?? "",
                                TimeText: a.AllDay ? "All day" : a.StartTime.LocalDateTime.ToString("HH:mm"),
                                MeetingUrl: url,
                                IsAllDay: a.AllDay,
                                ExplicitStartTime: a.AllDay ? null : a.StartTime.LocalDateTime));
                        }

                        if (todayCache != null)
                        {
                            _cachedWindowsAppointments = todayCache;
                            _cachedWindowsAppointmentsDate = DateTime.Today;
                            _lastWindowsAppointmentsFetchTick = Environment.TickCount64;
                        }
                    }

                    _calendarAppointmentCache.Set(normalizedDate, fetched, DateTime.UtcNow);

                    if (!CalendarCachePolicy.IsResponseCurrent(
                        requestVersion,
                        _calendarRefreshVersion,
                        normalizedDate,
                        _selectedCalendarDate))
                    {
                        return;
                    }

                    RenderCalendarSnapshot(_selectedCalendarDate, announce);
                }
                catch
                {
                    _cachedAppointmentStore = null;
                    _calendarStoreLastFailureUtc = DateTime.UtcNow;
                }
            });
        }

        private string ExtractUrl(string text)
        {
            return CalendarCachePolicy.ExtractUrl(text);
        }

        private string ExtractMeetingPlatformTag(string url)
        {
            return CalendarMeetingHelper.ExtractMeetingPlatformTag(url);
        }

        private void AddCalendarEvent_Click(object sender, RoutedEventArgs e)
        {
            ValidationResult titleValidation = FormInputValidator.ValidateCalendarTitle(CalendarEventTitleBox.Text);
            if (!titleValidation.IsValid)
            {
                _formValidationPresenter?.ShowError(
                    CalendarFormErrorText,
                    titleValidation,
                    CalendarEventTitleBox,
                    moveFocus: true);
                return;
            }

            ValidationResult timeValidation = FormInputValidator.ValidateCalendarTime(CalendarEventTimeBox.Text);
            if (!timeValidation.IsValid)
            {
                _formValidationPresenter?.ShowError(
                    CalendarFormErrorText,
                    timeValidation,
                    CalendarEventTimeBox,
                    moveFocus: true);
                return;
            }

            _formValidationPresenter?.ClearError(CalendarFormErrorText);

            string rawTitle = titleValidation.NormalizedValue;
            string url = ExtractUrl(rawTitle);
            string cleanTitle = rawTitle;
            if (!string.IsNullOrEmpty(url) && rawTitle.Length > url.Length)
            {
                cleanTitle = rawTitle.Replace(url, "").Trim();
            }

            string timeStr = timeValidation.NormalizedValue;

            _allCalendarEvents.Add(new PersistedCalendarEvent
            {
                Id = Guid.NewGuid().ToString(),
                Date = _selectedCalendarDate.Date,
                Title = cleanTitle,
                TimeText = timeStr,
                MeetingUrl = url
            });
            _calendarEventDates.Add(_selectedCalendarDate.Date);

            CalendarEventTitleBox.Text = "";
            CalendarEventTimeBox.Text = "";
            SaveCalendarData();
            RefreshCalendarUI();
        }

        private void CalendarEventInput_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Enter)
            {
                e.Handled = true;
                AddCalendarEvent_Click(null, null);
            }
        }

        private void CalendarEventInput_TextChanged(object sender, TextChangedEventArgs e)
        {
            _formValidationPresenter?.ClearError(CalendarFormErrorText);
        }

        private void DeleteCalendarEvent_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && b.Tag is string id && !string.IsNullOrEmpty(id))
            {
                _allCalendarEvents.RemoveAll(ev => ev.Id == id);
                RebuildCalendarEventDatesIndex();
                SaveCalendarData();
                RefreshCalendarUI();
            }
        }

        private void JoinMeeting_Click(object sender, RoutedEventArgs e)
        {
            RunUiAction(nameof(JoinMeeting_Click), async () =>
            {
                string url = (sender as Button)?.Tag as string;
                ValidationResult urlValidation = FormInputValidator.ValidateMeetingUrl(url);
                if (!urlValidation.IsValid || !CalendarMeetingHelper.TryParseAllowedMeetingUri(urlValidation.NormalizedValue, out Uri uri))
                {
                    _formValidationPresenter?.ShowError(
                        CalendarFormErrorText,
                        urlValidation.IsValid
                            ? ValidationResult.Failure(
                                "Meeting link",
                                "Meeting link is not a valid https:// URL.",
                                "Check that the URL starts with https:// and try again.")
                            : urlValidation,
                        targetControl: sender as Control,
                        moveFocus: false);
                    return;
                }

                _formValidationPresenter?.ClearError(CalendarFormErrorText);
                try
                {
                    bool launched = await Launcher.LaunchUriAsync(uri);
                    if (!launched)
                    {
                        _formValidationPresenter?.ShowError(
                            CalendarFormErrorText,
                            ValidationResult.Failure(
                                "Meeting link",
                                "Could not open the meeting link.",
                                "Check that the https:// URL is valid and a browser is available."),
                            targetControl: sender as Control,
                            moveFocus: false);
                    }
                }
                catch
                {
                    _formValidationPresenter?.ShowError(
                        CalendarFormErrorText,
                        ValidationResult.Failure(
                            "Meeting link",
                            "Could not open the meeting link.",
                            "Check that the https:// URL is valid and try again."),
                        targetControl: sender as Control,
                        moveFocus: false);
                }
            });
        }

        private void SyncCalendarViewButtonsUI()
        {
            if (CalendarListViewBtn != null) CalendarListViewBtn.IsChecked = !_isCalendarGridView;
            if (CalendarGridViewBtn != null) CalendarGridViewBtn.IsChecked = _isCalendarGridView;
        }

        private void CalendarViewToggle_Click(object sender, RoutedEventArgs e)
        {
            if (sender is RadioButton b && b.Tag is string tag)
            {
                _isCalendarGridView = tag == "Grid";

                CalendarAgendaContainer.Visibility = _isCalendarGridView ? Visibility.Collapsed : Visibility.Visible;
                CalendarGridView.Visibility = _isCalendarGridView ? Visibility.Visible : Visibility.Collapsed;
                SyncCalendarViewButtonsUI();

                if (_isCalendarGridView)
                {
                    GenerateSingleMonthGrid();
                }
                RecalculateTargetSize();
            }
        }

        private void CalendarPrev_Click(object sender, RoutedEventArgs e)
        {
            if (_isCalendarGridView)
            {
                _currentGridMonth = _currentGridMonth.AddMonths(-1);
                GenerateSingleMonthGrid();
            }
            else
            {
                _selectedCalendarDate = _selectedCalendarDate.AddDays(-1);
                _currentGridMonth = new DateTime(_selectedCalendarDate.Year, _selectedCalendarDate.Month, 1);
                RefreshCalendarUI();
            }
        }

        private void CalendarNext_Click(object sender, RoutedEventArgs e)
        {
            if (_isCalendarGridView)
            {
                _currentGridMonth = _currentGridMonth.AddMonths(1);
                GenerateSingleMonthGrid();
            }
            else
            {
                _selectedCalendarDate = _selectedCalendarDate.AddDays(1);
                _currentGridMonth = new DateTime(_selectedCalendarDate.Year, _selectedCalendarDate.Month, 1);
                RefreshCalendarUI();
            }
        }

        private void CalendarToday_Click(object sender, RoutedEventArgs e)
        {
            _selectedCalendarDate = DateTime.Today;
            _currentGridMonth = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
            RefreshCalendarUI();
        }

        private static readonly Thickness MonthGridCellMargin = new Thickness(0, 2, 0, 2);
        private static readonly Thickness MonthGridZeroPadding = new Thickness(0);
        private static readonly Thickness MonthGridDayTextWithDotMargin = new Thickness(0, 0, 0, 4);
        private static readonly Thickness MonthGridDayTextNoDotMargin = new Thickness(0);
        private static readonly Thickness MonthGridDotMargin = new Thickness(0, 0, 0, 3);
        private static readonly CornerRadius MonthGridCellCornerRadius = new CornerRadius(9);

        private void EnsureMonthGridInitialized()
        {
            if (SingleMonthGrid == null) return;
            if (_monthGridCells != null && SingleMonthGrid.Children.Count > 0) return;

            for (int i = 0; i < CalendarCachePolicy.MonthGridColumns; i++)
                SingleMonthGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            for (int i = 0; i < CalendarCachePolicy.MonthGridTotalRows; i++)
                SingleMonthGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var headerBrush = GetCachedBrush(255, 56, 189, 248);
            var cellStyle = Application.Current.Resources["IslandCardButtonStyle"] as Style;
            var transparentBrush = GetCachedBrush(0, 0, 0, 0);
            var whiteBrush = GetCachedBrush(255, 255, 255, 255);

            for (int i = 0; i < CalendarCachePolicy.WeekdayHeaders.Length; i++)
            {
                var header = new TextBlock
                {
                    Text = CalendarCachePolicy.WeekdayHeaders[i],
                    Foreground = headerBrush,
                    FontSize = 12,
                    FontWeight = Microsoft.UI.Text.FontWeights.Bold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 0, 0, 8)
                };
                Grid.SetColumn(header, i);
                Grid.SetRow(header, 0);
                SingleMonthGrid.Children.Add(header);
            }

            _monthGridCells = new MonthGridCell[CalendarCachePolicy.MonthGridCellCount];
            int idx = 0;
            for (int r = 1; r < CalendarCachePolicy.MonthGridTotalRows; r++)
            {
                for (int c = 0; c < CalendarCachePolicy.MonthGridColumns; c++)
                {
                    var dayText = new TextBlock
                    {
                        FontSize = 13,
                        FontWeight = Microsoft.UI.Text.FontWeights.Normal,
                        Foreground = whiteBrush,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = MonthGridDayTextNoDotMargin
                    };

                    var dot = new Microsoft.UI.Xaml.Shapes.Ellipse
                    {
                        Width = 4,
                        Height = 4,
                        Fill = headerBrush,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Bottom,
                        Margin = MonthGridDotMargin,
                        Visibility = Visibility.Collapsed
                    };

                    var inner = new Grid();
                    inner.Children.Add(dayText);
                    inner.Children.Add(dot);

                    var cellButton = new Button
                    {
                        Style = cellStyle,
                        CornerRadius = MonthGridCellCornerRadius,
                        Width = 36,
                        Height = 30,
                        Margin = MonthGridCellMargin,
                        Padding = MonthGridZeroPadding,
                        Background = transparentBrush,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        HorizontalContentAlignment = HorizontalAlignment.Stretch,
                        VerticalContentAlignment = VerticalAlignment.Stretch,
                        Content = inner
                    };
                    IslandStyling.SetSkipDepthStyling(cellButton, true);
                    cellButton.Click += CalendarGridCell_Click;

                    Grid.SetRow(cellButton, r);
                    Grid.SetColumn(cellButton, c);
                    SingleMonthGrid.Children.Add(cellButton);

                    _monthGridCells[idx++] = new MonthGridCell
                    {
                        Button = cellButton,
                        DayText = dayText,
                        EventDot = dot
                    };
                }
            }
        }

        private void CalendarGridCell_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button cellButton && cellButton.Tag is DateTime cellDate)
            {
                _selectedCalendarDate = cellDate;
                _isCalendarGridView = false;
                CalendarAgendaContainer.Visibility = Visibility.Visible;
                CalendarGridView.Visibility = Visibility.Collapsed;
                SyncCalendarViewButtonsUI();
                RefreshCalendarUI();
            }
        }

        private void GenerateSingleMonthGrid()
        {
            if (SingleMonthGrid == null || SingleMonthText == null) return;

            EnsureMonthGridInitialized();
            if (_monthGridCells == null) return;

            SingleMonthText.Text = _currentGridMonth.ToString("MMMM yyyy");

            CalendarCachePolicy.GenerateMonthGridDates(_currentGridMonth, _monthGridDatesBuffer);
            DateTime today = DateTime.Today;
            DateTime selectedDate = _selectedCalendarDate.Date;
            int currentMonth = _currentGridMonth.Month;

            var brushTodayBg = GetCachedBrush(255, 2, 132, 199);
            var brushSelectedBg = GetCachedBrush(55, 56, 189, 248);
            var brushTransparent = GetCachedBrush(0, 0, 0, 0);
            var brushWhite = GetCachedBrush(255, 255, 255, 255);
            var brushMutedDay = GetCachedBrush(255, 71, 85, 105);
            var brushEventDot = GetCachedBrush(255, 56, 189, 248);

            for (int i = 0; i < CalendarCachePolicy.MonthGridCellCount; i++)
            {
                DateTime cellDate = _monthGridDatesBuffer[i];
                bool isCurrentMonth = cellDate.Month == currentMonth;
                bool isToday = cellDate == today;
                bool isSelected = cellDate == selectedDate;
                bool hasEvent = _calendarEventDates.Contains(cellDate);

                MonthGridCell cell = _monthGridCells[i];
                cell.Button.Tag = cellDate;
                cell.Button.Background = isToday
                    ? brushTodayBg
                    : (isSelected ? brushSelectedBg : brushTransparent);
                AutomationProperties.SetName(cell.Button, cellDate.ToString("D"));
                AutomationProperties.SetHelpText(cell.Button, hasEvent ? "Has scheduled events" : "No scheduled events");

                cell.DayText.Text = CalendarCachePolicy.FormatDayNumber(cellDate.Day);
                cell.DayText.FontWeight = (isToday || isSelected)
                    ? Microsoft.UI.Text.FontWeights.Bold
                    : Microsoft.UI.Text.FontWeights.Normal;
                cell.DayText.Foreground = (isToday || isCurrentMonth)
                    ? brushWhite
                    : brushMutedDay;
                cell.DayText.Margin = hasEvent ? MonthGridDayTextWithDotMargin : MonthGridDayTextNoDotMargin;

                cell.EventDot.Visibility = hasEvent ? Visibility.Visible : Visibility.Collapsed;
                if (hasEvent)
                {
                    cell.EventDot.Fill = isToday ? brushWhite : brushEventDot;
                }
            }
        }

    }
}
