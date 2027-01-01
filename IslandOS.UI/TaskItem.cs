using System;
using System.ComponentModel;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace IslandOS.UI
{
    public partial class TaskItem : INotifyPropertyChanged
    {
        private static readonly PropertyChangedEventArgs DisplayTimeChangedArgs = new PropertyChangedEventArgs(nameof(DisplayTime));

        private static SolidColorBrush _completedTitleBrush;
        private static SolidColorBrush _incompleteTitleBrush;

        private string _lastDisplayTime;

        public static void InitializeCachedBrushes()
        {
            _completedTitleBrush ??= new SolidColorBrush(Windows.UI.Color.FromArgb(255, 100, 116, 139));
            _incompleteTitleBrush ??= new SolidColorBrush(Colors.White);
        }

        public string Id { get; set; } = Guid.NewGuid().ToString();

        private string _title;
        public string Title
        {
            get => _title;
            set
            {
                _title = value;
                Notify(nameof(Title));
                Notify(nameof(ToggleAccessibleName));
                Notify(nameof(DeleteAccessibleName));
            }
        }

        public string DueTimeText { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.Now;
        public bool Notified { get; set; }

        public string DisplayTime
        {
            get
            {
                string current = ComputeDisplayTime(DateTime.Now);
                _lastDisplayTime = current;
                return current;
            }
        }

        private string ComputeDisplayTime(DateTime now)
        {
            if (!string.IsNullOrWhiteSpace(DueTimeText)) return DueTimeText;
            TimeSpan age = now - CreatedAt;
            if (age.TotalMinutes < 1) return "now";
            if (age.TotalHours < 1) return $"{(int)age.TotalMinutes}m";
            if (age.TotalDays < 1) return $"{(int)age.TotalHours}h";
            return $"{(int)age.TotalDays}d";
        }

        private bool _isCompleted;
        public bool IsCompleted
        {
            get => _isCompleted;
            set
            {
                _isCompleted = value;
                Notify(nameof(IsCompleted));
                Notify(nameof(StrikethroughVisibility));
                Notify(nameof(IncompleteVisibility));
                Notify(nameof(TitleBrush));
                Notify(nameof(ToggleAccessibleName));
            }
        }

        public string ToggleAccessibleName
        {
            get
            {
                string taskTitle = string.IsNullOrWhiteSpace(_title) ? "task" : _title;
                return _isCompleted
                    ? $"Mark task incomplete: {taskTitle}"
                    : $"Mark task complete: {taskTitle}";
            }
        }

        public string DeleteAccessibleName => string.IsNullOrWhiteSpace(_title)
            ? "Delete task"
            : $"Delete task: {_title}";

        public Visibility StrikethroughVisibility => _isCompleted ? Visibility.Visible : Visibility.Collapsed;
        public Visibility IncompleteVisibility => _isCompleted ? Visibility.Collapsed : Visibility.Visible;
        public SolidColorBrush TitleBrush => _isCompleted
            ? (_completedTitleBrush ??= new SolidColorBrush(Windows.UI.Color.FromArgb(255, 100, 116, 139)))
            : (_incompleteTitleBrush ??= new SolidColorBrush(Colors.White));

        public void RefreshRelativeTime() => RefreshRelativeTime(DateTime.Now);

        internal void RefreshRelativeTime(DateTime now)
        {
            string current = ComputeDisplayTime(now);
            if (string.Equals(current, _lastDisplayTime, StringComparison.Ordinal))
            {
                return;
            }

            _lastDisplayTime = current;
            PropertyChanged?.Invoke(this, DisplayTimeChangedArgs);
        }

        public event PropertyChangedEventHandler PropertyChanged;
        private void Notify(string prop) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
    }
}
