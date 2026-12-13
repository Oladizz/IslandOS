using System;
using System.Collections.Generic;
using System.ComponentModel;
using IslandOS.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Xunit;

namespace IslandOS.Tests
{
    public sealed class TaskItemTests
    {
        [Fact]
        public void RefreshRelativeTime_EmitsOnlyWhenDisplayTimeChanges()
        {
            var createdAt = new DateTime(2026, 12, 11, 10, 0, 0);
            var task = new TaskItem { Title = "Check idle CPU", CreatedAt = createdAt };
            var events = new List<PropertyChangedEventArgs>();
            task.PropertyChanged += (_, e) => events.Add(e);

            // First refresh establishes "now"
            task.RefreshRelativeTime(createdAt.AddSeconds(5));
            Assert.Single(events);
            Assert.Equal(nameof(TaskItem.DisplayTime), events[0].PropertyName);

            // Repeated ticks within the first minute should emit 0 events
            for (int sec = 6; sec < 60; sec++)
            {
                task.RefreshRelativeTime(createdAt.AddSeconds(sec));
            }
            Assert.Single(events);

            // Crossing the 1-minute boundary ("now" -> "1m") emits exactly 1 event
            task.RefreshRelativeTime(createdAt.AddSeconds(60));
            Assert.Equal(2, events.Count);

            // Repeated ticks within minute 1 should emit 0 events
            for (int sec = 61; sec < 120; sec++)
            {
                task.RefreshRelativeTime(createdAt.AddSeconds(sec));
            }
            Assert.Equal(2, events.Count);

            // Crossing the 1-hour boundary ("1m" -> "1h") emits exactly 1 event
            task.RefreshRelativeTime(createdAt.AddHours(1));
            Assert.Equal(3, events.Count);

            // Crossing the 1-day boundary ("1h" -> "1d") emits exactly 1 event
            task.RefreshRelativeTime(createdAt.AddDays(1));
            Assert.Equal(4, events.Count);
        }

        [Fact]
        public void RefreshRelativeTime_ReusesStaticPropertyChangedEventArgs()
        {
            var createdAt = new DateTime(2026, 12, 11, 10, 0, 0);
            var task1 = new TaskItem { Title = "Task 1", CreatedAt = createdAt };
            var task2 = new TaskItem { Title = "Task 2", CreatedAt = createdAt };

            PropertyChangedEventArgs args1 = null;
            PropertyChangedEventArgs args2 = null;
            task1.PropertyChanged += (_, e) => args1 = e;
            task2.PropertyChanged += (_, e) => args2 = e;

            task1.RefreshRelativeTime(createdAt.AddMinutes(1));
            task2.RefreshRelativeTime(createdAt.AddMinutes(2));

            Assert.NotNull(args1);
            Assert.NotNull(args2);
            Assert.Same(args1, args2);
        }

        [Fact]
        public void RefreshRelativeTime_DueTimeTaskDoesNotEmitRepeatedly()
        {
            var createdAt = new DateTime(2026, 12, 11, 10, 0, 0);
            var task = new TaskItem { Title = "Standup", DueTimeText = "10:30 AM", CreatedAt = createdAt };

            // Reading DisplayTime caches "10:30 AM"
            Assert.Equal("10:30 AM", task.DisplayTime);

            int notifications = 0;
            task.PropertyChanged += (_, _) => notifications++;

            for (int min = 0; min < 120; min++)
            {
                task.RefreshRelativeTime(createdAt.AddMinutes(min));
            }

            Assert.Equal(0, notifications);
        }

        [Fact]
        public void TitleBrush_ReturnsCachedInstancesWithoutAllocating()
        {
            SolidColorBrush.ResetAllocationCount();
            TaskItem.InitializeCachedBrushes();
            int afterInitAllocations = SolidColorBrush.AllocationCount;
            Assert.True(afterInitAllocations <= 2, $"Expected at most 2 brush allocations on init, got {afterInitAllocations}.");

            var taskA = new TaskItem { Title = "Active task", IsCompleted = false };
            var taskB = new TaskItem { Title = "Completed task", IsCompleted = true };

            SolidColorBrush active1 = taskA.TitleBrush;
            SolidColorBrush completed1 = taskB.TitleBrush;

            Assert.Equal(255, active1.Color.R);
            Assert.Equal(255, active1.Color.G);
            Assert.Equal(255, active1.Color.B);
            Assert.Equal(255, completed1.Color.A);
            Assert.Equal(100, completed1.Color.R);
            Assert.Equal(116, completed1.Color.G);
            Assert.Equal(139, completed1.Color.B);
            Assert.Equal(Visibility.Visible, taskA.IncompleteVisibility);
            Assert.Equal(Visibility.Collapsed, taskA.StrikethroughVisibility);
            Assert.Equal(Visibility.Collapsed, taskB.IncompleteVisibility);
            Assert.Equal(Visibility.Visible, taskB.StrikethroughVisibility);

            // Repeated accesses and state toggles must allocate zero new brushes
            int beforeReads = SolidColorBrush.AllocationCount;
            for (int i = 0; i < 100; i++)
            {
                Assert.Same(active1, taskA.TitleBrush);
                Assert.Same(completed1, taskB.TitleBrush);
                taskA.IsCompleted = true;
                Assert.Same(completed1, taskA.TitleBrush);
                taskA.IsCompleted = false;
                Assert.Same(active1, taskA.TitleBrush);
            }

            int afterReads = SolidColorBrush.AllocationCount;
            Assert.Equal(beforeReads, afterReads);
        }
    }
}
