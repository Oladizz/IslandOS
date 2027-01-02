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
        // 8. TASKS MODULE
        // ====================================================================
        private async Task LoadTasksAsync()
        {
            List<PersistedTaskItem> items = null;
            try
            {
                items = await _jsonStore.ReadAsync(_tasksDataPath, IslandOSJsonContext.Default.ListPersistedTaskItem);
            }
            catch { }

            await EnqueueOnUiThreadAsync(() =>
            {
                if (items != null)
                {
                    if (!_tasksModifiedByUser)
                    {
                        _tasksList.Clear();
                        foreach (var item in items)
                        {
                            _tasksList.Add(new TaskItem
                            {
                                Id = item.Id ?? Guid.NewGuid().ToString(),
                                Title = item.Title ?? "",
                                DueTimeText = item.DueTimeText,
                                CreatedAt = item.CreatedAt == default ? DateTime.Now : item.CreatedAt,
                                IsCompleted = item.IsCompleted,
                                Notified = item.Notified
                            });
                        }
                    }
                    else
                    {
                        var existingIds = new HashSet<string>(_tasksList.Select(t => t.Id));
                        foreach (var item in items)
                        {
                            string id = item.Id ?? Guid.NewGuid().ToString();
                            if (existingIds.Add(id))
                            {
                                _tasksList.Add(new TaskItem
                                {
                                    Id = id,
                                    Title = item.Title ?? "",
                                    DueTimeText = item.DueTimeText,
                                    CreatedAt = item.CreatedAt == default ? DateTime.Now : item.CreatedAt,
                                    IsCompleted = item.IsCompleted,
                                    Notified = item.Notified
                                });
                            }
                        }
                    }
                }

                RefreshTasksEmptyState(announce: false);
                UpdateCollapsedState();
                if (_startupConfigurationComplete && !_isExpanded)
                {
                    RecalculateTargetSize();
                }
            });
        }

        private void SaveTasks()
        {
            try
            {
                _tasksModifiedByUser = true;
                var list = _tasksList.Select(t => new PersistedTaskItem
                {
                    Id = t.Id,
                    Title = t.Title,
                    DueTimeText = t.DueTimeText,
                    CreatedAt = t.CreatedAt,
                    IsCompleted = t.IsCompleted,
                    Notified = t.Notified
                }).ToList();
                _jsonStore.ScheduleSave(_tasksDataPath, list, IslandOSJsonContext.Default.ListPersistedTaskItem);
            }
            catch { }
            RefreshTasksEmptyState();
            UpdateCollapsedState();
        }

        private void RefreshTasksEmptyState(bool announce = true)
        {
            if (TasksEmptyStateText == null || TasksListView == null) return;
            bool wasVisible = TasksEmptyStateText.Visibility == Visibility.Visible;
            bool isVisible = _tasksList.Count == 0;
            TasksEmptyStateText.Visibility = isVisible ? Visibility.Visible : Visibility.Collapsed;
            TasksListView.Visibility = isVisible ? Visibility.Collapsed : Visibility.Visible;
            if (announce && isVisible && !wasVisible)
            {
                _accessibilityAnnouncer?.AnnounceStatus(TasksEmptyStateText.Text, "islandos-tasks-status");
            }
        }

        private void SyncTaskTimeToggleState()
        {
            if (TaskTimeToggleBtn == null) return;
            bool hasPendingTime = !string.IsNullOrWhiteSpace(_pendingTaskTime);
            TaskTimeToggleBtn.IsChecked = hasPendingTime;
            TaskTimeToggleBtn.GlyphForeground = hasPendingTime
                ? GetCachedBrush(255, 16, 185, 129)
                : GetCachedBrush(255, 168, 85, 247);
            AutomationHelper.UpdateTaskTimeToggleButton(TaskTimeToggleBtn, _pendingTaskTime);
        }

        private void TaskTimeToggle_Click(object sender, RoutedEventArgs e)
        {
            FocusState focusState = _focusCoordinator.ResolveFocusState(IsKeyboardFocusContext(sender));
            SyncTaskTimeToggleState();
            TaskDefaultInputGrid.Visibility = Visibility.Collapsed;
            TaskTimeSelectionGrid.Visibility = Visibility.Visible;
            TaskTimePicker.Time = DateTime.Now.TimeOfDay;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (TaskTimeSelectionGrid?.Visibility == Visibility.Visible)
                {
                    TaskTimePicker?.Focus(focusState);
                }
            });
        }

        private void TaskTimeCancel_Click(object sender, RoutedEventArgs e)
        {
            FocusState focusState = _focusCoordinator.ResolveFocusState(IsKeyboardFocusContext(sender));
            TaskTimeSelectionGrid.Visibility = Visibility.Collapsed;
            TaskDefaultInputGrid.Visibility = Visibility.Visible;
            _pendingTaskTime = null;
            SyncTaskTimeToggleState();
            DispatcherQueue.TryEnqueue(() =>
            {
                if (TaskDefaultInputGrid?.Visibility == Visibility.Visible)
                {
                    TaskTimeToggleBtn?.Focus(focusState);
                }
            });
        }

        private void TaskTimeDone_Click(object sender, RoutedEventArgs e)
        {
            FocusState focusState = _focusCoordinator.ResolveFocusState(IsKeyboardFocusContext(sender));
            TaskTimeSelectionGrid.Visibility = Visibility.Collapsed;
            TaskDefaultInputGrid.Visibility = Visibility.Visible;

            DateTime dt = DateTime.Today.Add(TaskTimePicker.Time);
            _pendingTaskTime = dt.ToString("h:mm tt");
            SyncTaskTimeToggleState();
            _formValidationPresenter?.ClearError(TasksFormErrorText);
            DispatcherQueue.TryEnqueue(() =>
            {
                if (TaskDefaultInputGrid?.Visibility == Visibility.Visible)
                {
                    TaskTimeToggleBtn?.Focus(focusState);
                }
            });
        }

        private void AddTask_Click(object sender, RoutedEventArgs e)
        {
            ValidationResult validation = FormInputValidator.ValidateTaskInput(
                TaskInputBox.Text,
                _pendingTaskTime,
                out string cleanTitle,
                out string dueTime);

            if (!validation.IsValid)
            {
                _formValidationPresenter?.ShowError(TasksFormErrorText, validation, TaskInputBox, moveFocus: true);
                return;
            }

            _formValidationPresenter?.ClearError(TasksFormErrorText);

            _tasksList.Insert(0, new TaskItem
            {
                Title = cleanTitle,
                DueTimeText = dueTime,
                CreatedAt = DateTime.Now,
                IsCompleted = false
            });

            TaskInputBox.Text = "";
            _pendingTaskTime = null;
            SyncTaskTimeToggleState();

            SaveTasks();
            RecalculateTargetSize();
        }

        private void TaskInputBox_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Enter)
            {
                e.Handled = true;
                AddTask_Click(null, null);
            }
        }

        private void TaskInputBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            _formValidationPresenter?.ClearError(TasksFormErrorText);
        }

        private void DeleteTask_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && b.Tag is string id)
            {
                var item = _tasksList.FirstOrDefault(t => t.Id == id);
                if (item != null)
                {
                    _tasksList.Remove(item);
                    SaveTasks();
                    RecalculateTargetSize();
                }
            }
        }

        private void Task_Checked(object sender, RoutedEventArgs e)
        {
            SaveTasks();
        }

    }
}
