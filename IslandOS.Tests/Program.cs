using System;
using System.Collections.Generic;
using System.ComponentModel;
using IslandOS.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace IslandOS.Tests
{
    internal static class Program
    {
        private static int _passed;
        private static int _failed;

        private static int Main()
        {
            RunTest(nameof(RefreshRelativeTime_EmitsOnlyWhenDisplayTimeChanges), RefreshRelativeTime_EmitsOnlyWhenDisplayTimeChanges);
            RunTest(nameof(RefreshRelativeTime_ReusesStaticPropertyChangedEventArgs), RefreshRelativeTime_ReusesStaticPropertyChangedEventArgs);
            RunTest(nameof(RefreshRelativeTime_DueTimeTaskDoesNotEmitRepeatedly), RefreshRelativeTime_DueTimeTaskDoesNotEmitRepeatedly);
            RunTest(nameof(TitleBrush_ReturnsCachedInstancesWithoutAllocating), TitleBrush_ReturnsCachedInstancesWithoutAllocating);

            Console.WriteLine($"Tests finished: {_passed} passed, {_failed} failed.");
            return _failed == 0 ? 0 : 1;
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
                Console.Error.WriteLine($"[FAIL] {name}: {ex.Message}");
            }
        }

        private static void Assert(bool condition, string message)
        {
            if (!condition)
            {
                throw new InvalidOperationException(message);
            }
        }

        private static void RefreshRelativeTime_EmitsOnlyWhenDisplayTimeChanges()
        {
            var createdAt = new DateTime(2026, 12, 11, 10, 0, 0);
            var task = new TaskItem { Title = "Check idle CPU", CreatedAt = createdAt };
            var events = new List<PropertyChangedEventArgs>();
            task.PropertyChanged += (_, e) => events.Add(e);

            // First refresh establishes "now"
            task.RefreshRelativeTime(createdAt.AddSeconds(5));
            Assert(events.Count == 1, $"Expected 1 initial notification, got {events.Count}.");
            Assert(events[0].PropertyName == nameof(TaskItem.DisplayTime), "Expected DisplayTime property name.");

            // Repeated ticks within the first minute should emit 0 events
            for (int sec = 6; sec < 60; sec++)
            {
                task.RefreshRelativeTime(createdAt.AddSeconds(sec));
            }
            Assert(events.Count == 1, $"Expected 0 additional notifications within same minute, got {events.Count - 1}.");

            // Crossing the 1-minute boundary ("now" -> "1m") emits exactly 1 event
            task.RefreshRelativeTime(createdAt.AddSeconds(60));
            Assert(events.Count == 2, $"Expected 2 total notifications at 1m boundary, got {events.Count}.");

            // Repeated ticks within minute 1 should emit 0 events
            for (int sec = 61; sec < 120; sec++)
            {
                task.RefreshRelativeTime(createdAt.AddSeconds(sec));
            }
            Assert(events.Count == 2, $"Expected 0 additional notifications during 1m, got {events.Count - 2}.");

            // Crossing the 1-hour boundary ("1m" -> "1h") emits exactly 1 event
            task.RefreshRelativeTime(createdAt.AddHours(1));
            Assert(events.Count == 3, $"Expected 3 total notifications at 1h boundary, got {events.Count}.");

            // Crossing the 1-day boundary ("1h" -> "1d") emits exactly 1 event
            task.RefreshRelativeTime(createdAt.AddDays(1));
            Assert(events.Count == 4, $"Expected 4 total notifications at 1d boundary, got {events.Count}.");
        }

        private static void RefreshRelativeTime_ReusesStaticPropertyChangedEventArgs()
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

            Assert(args1 != null && args2 != null, "Expected PropertyChangedEventArgs on both tasks.");
            Assert(ReferenceEquals(args1, args2), "Expected DisplayTime PropertyChangedEventArgs to be a shared static instance.");
        }

        private static void RefreshRelativeTime_DueTimeTaskDoesNotEmitRepeatedly()
        {
            var createdAt = new DateTime(2026, 12, 11, 10, 0, 0);
            var task = new TaskItem { Title = "Standup", DueTimeText = "10:30 AM", CreatedAt = createdAt };

            // Reading DisplayTime caches "10:30 AM"
            Assert(task.DisplayTime == "10:30 AM", $"Expected '10:30 AM', got '{task.DisplayTime}'.");

            int notifications = 0;
            task.PropertyChanged += (_, _) => notifications++;

            for (int min = 0; min < 120; min++)
            {
                task.RefreshRelativeTime(createdAt.AddMinutes(min));
            }

            Assert(notifications == 0, $"Expected 0 notifications for fixed DueTimeText task, got {notifications}.");
        }

        private static void TitleBrush_ReturnsCachedInstancesWithoutAllocating()
        {
            SolidColorBrush.ResetAllocationCount();
            TaskItem.InitializeCachedBrushes();
            int afterInitAllocations = SolidColorBrush.AllocationCount;
            Assert(afterInitAllocations <= 2, $"Expected at most 2 brush allocations on init, got {afterInitAllocations}.");

            var taskA = new TaskItem { Title = "Active task", IsCompleted = false };
            var taskB = new TaskItem { Title = "Completed task", IsCompleted = true };

            SolidColorBrush active1 = taskA.TitleBrush;
            SolidColorBrush completed1 = taskB.TitleBrush;

            Assert(active1.Color.R == 255 && active1.Color.G == 255 && active1.Color.B == 255, "Expected white brush for incomplete task.");
            Assert(completed1.Color.A == 255 && completed1.Color.R == 100 && completed1.Color.G == 116 && completed1.Color.B == 139, "Expected slate brush for completed task.");
            Assert(taskA.IncompleteVisibility == Visibility.Visible && taskA.StrikethroughVisibility == Visibility.Collapsed, "Expected incomplete visibility flags.");
            Assert(taskB.IncompleteVisibility == Visibility.Collapsed && taskB.StrikethroughVisibility == Visibility.Visible, "Expected completed visibility flags.");

            // Repeated accesses and state toggles must allocate zero new brushes
            int beforeReads = SolidColorBrush.AllocationCount;
            for (int i = 0; i < 100; i++)
            {
                Assert(ReferenceEquals(active1, taskA.TitleBrush), "Expected cached active TitleBrush instance.");
                Assert(ReferenceEquals(completed1, taskB.TitleBrush), "Expected cached completed TitleBrush instance.");
                taskA.IsCompleted = true;
                Assert(ReferenceEquals(completed1, taskA.TitleBrush), "Expected cached completed TitleBrush after toggle.");
                taskA.IsCompleted = false;
                Assert(ReferenceEquals(active1, taskA.TitleBrush), "Expected cached active TitleBrush after untoggle.");
            }

            int afterReads = SolidColorBrush.AllocationCount;
            Assert(afterReads == beforeReads, $"Expected 0 SolidColorBrush allocations during reads/toggles, got {afterReads - beforeReads}.");
        }
    }
}
