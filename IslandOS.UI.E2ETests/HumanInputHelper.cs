using System;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Conditions;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using FlaUI.UIA3;

namespace IslandOS.UI.E2ETests
{
    /// <summary>
    /// Human-like Win32 mouse/keyboard input and WinUI 3 UIA3 element lookup helpers.
    /// Moves the cursor smoothly along an eased path so interactions mirror real human usage
    /// and produce clear, readable CI video recordings.
    /// </summary>
    internal static class HumanInputHelper
    {
        public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);
        public static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);

        private const int SM_XVIRTUALSCREEN = 76;
        private const int SM_YVIRTUALSCREEN = 77;
        private const int SM_CXVIRTUALSCREEN = 78;
        private const int SM_CYVIRTUALSCREEN = 79;

        private const uint INPUT_MOUSE = 0;
        private const uint MOUSEEVENTF_MOVE = 0x0001;
        private const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;
        private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int nIndex);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT
        {
            public uint type;
            public InputUnion U;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct InputUnion
        {
            [FieldOffset(0)]
            public MOUSEINPUT mi;
            [FieldOffset(0)]
            public KEYBDINPUT ki;
            [FieldOffset(0)]
            public HARDWAREINPUT hi;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT
        {
            public int dx;
            public int dy;
            public uint mouseData;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KEYBDINPUT
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HARDWAREINPUT
        {
            public uint uMsg;
            public ushort wParamL;
            public ushort wParamH;
        }

        private static void MoveCursorWithSendInput(int x, int y)
        {
            int vLeft = GetSystemMetrics(SM_XVIRTUALSCREEN);
            int vTop = GetSystemMetrics(SM_YVIRTUALSCREEN);
            int vWidth = GetSystemMetrics(SM_CXVIRTUALSCREEN);
            int vHeight = GetSystemMetrics(SM_CYVIRTUALSCREEN);
            if (vWidth <= 0) vWidth = 1024;
            if (vHeight <= 0) vHeight = 768;

            int dx = Math.Clamp((int)Math.Round(((x - vLeft) * 65535.0) / Math.Max(1, vWidth - 1)), 0, 65535);
            int dy = Math.Clamp((int)Math.Round(((y - vTop) * 65535.0) / Math.Max(1, vHeight - 1)), 0, 65535);

            var inputs = new[]
            {
                new INPUT
                {
                    type = INPUT_MOUSE,
                    U = new InputUnion
                    {
                        mi = new MOUSEINPUT
                        {
                            dx = dx,
                            dy = dy,
                            mouseData = 0,
                            dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK,
                            time = 0,
                            dwExtraInfo = IntPtr.Zero
                        }
                    }
                }
            };

            if (SendInput(1, inputs, Marshal.SizeOf<INPUT>()) == 0)
            {
                Mouse.Position = new Point(x, y);
            }
        }

        public static void SmoothMoveTo(Point target, int totalDurationMs = 135)
        {
            Point start = Mouse.Position;
            int prevX = start.X;
            int prevY = start.Y;
            int durationMs = Math.Max(20, totalDurationMs);
            var sw = Stopwatch.StartNew();

            while (true)
            {
                double t = Math.Min(1.0, sw.Elapsed.TotalMilliseconds / durationMs);
                // Smoothstep easing for natural cursor acceleration/deceleration
                double eased = t * t * (3.0 - 2.0 * t);
                int x = (int)Math.Round(start.X + (target.X - start.X) * eased);
                int y = (int)Math.Round(start.Y + (target.Y - start.Y) * eased);
                if (x != prevX || y != prevY)
                {
                    MoveCursorWithSendInput(x, y);
                    prevX = x;
                    prevY = y;
                }

                if (t >= 1.0)
                {
                    break;
                }

                Thread.Sleep(10);
            }

            MoveCursorWithSendInput(target.X, target.Y);
            Thread.Sleep(20);
        }

        public static Point GetClickableCenter(AutomationElement element)
        {
            if (element == null)
            {
                throw new ArgumentNullException(nameof(element));
            }

            if (element.TryGetClickablePoint(out Point clickable) && clickable.X > 0 && clickable.Y > 0)
            {
                return clickable;
            }

            Rectangle rect = element.BoundingRectangle;
            if (rect.Width <= 0 || rect.Height <= 0)
            {
                throw new InvalidOperationException(
                    $"Element '{Describe(element)}' has an empty bounding rectangle ({rect}).");
            }

            return new Point(rect.Left + rect.Width / 2, rect.Top + rect.Height / 2);
        }

        public static void ClickAt(Point target, int hoverBeforeClickMs = 45, int holdMs = 45, int settleAfterMs = 0)
        {
            MoveCursorWithSendInput(target.X, target.Y);
            if (hoverBeforeClickMs > 0)
            {
                Thread.Sleep(hoverBeforeClickMs);
            }

            Mouse.Down(MouseButton.Left);
            if (holdMs > 0)
            {
                Thread.Sleep(holdMs);
            }
            Mouse.Up(MouseButton.Left);

            if (settleAfterMs > 0)
            {
                Thread.Sleep(settleAfterMs);
            }
        }

        public static void HumanClick(AutomationElement element, int settleAfterMs = 260, int moveDurationMs = 135)
        {
            EnsureElementInView(element);
            Point target = GetClickableCenter(element);
            SmoothMoveTo(target, moveDurationMs);
            ClickAt(target, hoverBeforeClickMs: 45, holdMs: 45, settleAfterMs: settleAfterMs);
        }

        public static bool TryActivateElementViaUia(AutomationElement element)
        {
            if (element == null)
            {
                return false;
            }

            try
            {
                if (element.Patterns.Invoke.IsSupported)
                {
                    element.Patterns.Invoke.Pattern.Invoke();
                    return true;
                }
            }
            catch
            {
                // Fall through to TogglePattern if Invoke fails.
            }

            try
            {
                if (element.Patterns.Toggle.IsSupported)
                {
                    element.Patterns.Toggle.Pattern.Toggle();
                    return true;
                }
            }
            catch
            {
                // Element may have already closed or been invalidated.
            }

            return false;
        }

        public static void HumanTypeInto(AutomationElement textBox, string text, bool clearExisting = true, int perCharDelayMs = 25)
        {
            HumanClick(textBox, settleAfterMs: 180);

            if (clearExisting)
            {
                using (Keyboard.Pressing(VirtualKeyShort.CONTROL))
                {
                    Keyboard.Press(VirtualKeyShort.KEY_A);
                }
                Thread.Sleep(60);
                Keyboard.Press(VirtualKeyShort.BACK);
                Thread.Sleep(60);
            }

            foreach (char ch in text)
            {
                Keyboard.Type(ch);
                if (perCharDelayMs > 0)
                {
                    Thread.Sleep(perCharDelayMs);
                }
            }

            Thread.Sleep(180);
        }

        public static void ClearTextBox(AutomationElement textBox, int settleAfterMs = 200)
        {
            HumanClick(textBox, settleAfterMs: 120);
            using (Keyboard.Pressing(VirtualKeyShort.CONTROL))
            {
                Keyboard.Press(VirtualKeyShort.KEY_A);
            }
            Thread.Sleep(60);
            Keyboard.Press(VirtualKeyShort.BACK);
            if (settleAfterMs > 0)
            {
                Thread.Sleep(settleAfterMs);
            }
        }

        public static void PressKey(VirtualKeyShort key, int settleAfterMs = 220)
        {
            Keyboard.Press(key);
            if (settleAfterMs > 0)
            {
                Thread.Sleep(settleAfterMs);
            }
        }

        public static void EnsureElementInView(AutomationElement element)
        {
            try
            {
                if (element.Patterns.ScrollItem.IsSupported)
                {
                    element.Patterns.ScrollItem.Pattern.ScrollIntoView();
                    Thread.Sleep(120);
                }
            }
            catch
            {
                // Best-effort scroll into view; continue with bounding rect check.
            }
        }

        public static bool IsVisibleOnScreen(AutomationElement element)
        {
            if (element == null)
            {
                return false;
            }

            try
            {
                if (element.Properties.IsOffscreen.TryGetValue(out bool isOffscreen) && isOffscreen)
                {
                    return false;
                }

                Rectangle rect = element.BoundingRectangle;
                return rect.Width > 1 && rect.Height > 1;
            }
            catch
            {
                return false;
            }
        }

        public static AutomationElement FindByAutomationId(
            UIA3Automation automation,
            Window mainWindow,
            int processId,
            string automationId,
            bool requireVisible = true)
        {
            Func<ConditionFactory, ConditionBase> condition = cf => cf.ByAutomationId(automationId);
            return FindElementInWindowOrProcessPopups(automation, mainWindow, processId, condition, requireVisible);
        }

        public static AutomationElement FindByName(
            UIA3Automation automation,
            Window mainWindow,
            int processId,
            string name,
            ControlType? controlType = null,
            bool requireVisible = true)
        {
            Func<ConditionFactory, ConditionBase> condition = cf =>
                controlType.HasValue
                    ? cf.ByName(name).And(cf.ByControlType(controlType.Value))
                    : cf.ByName(name);
            return FindElementInWindowOrProcessPopups(automation, mainWindow, processId, condition, requireVisible);
        }

        public static AutomationElement WaitForAutomationId(
            UIA3Automation automation,
            Window mainWindow,
            int processId,
            string automationId,
            TimeSpan? timeout = null,
            bool requireVisible = true)
        {
            TimeSpan limit = timeout ?? DefaultTimeout;
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < limit)
            {
                AutomationElement found = FindByAutomationId(automation, mainWindow, processId, automationId, requireVisible);
                if (found != null)
                {
                    return found;
                }

                Thread.Sleep(PollInterval);
            }

            AutomationElement hiddenMatch = requireVisible
                ? FindByAutomationId(automation, mainWindow, processId, automationId, requireVisible: false)
                : null;
            string diagnostics = BuildTimeoutDiagnostics(automation, mainWindow, processId, hiddenMatch);

            throw new TimeoutException(
                $"Timed out after {limit.TotalSeconds:F1}s waiting for element with AutomationId '{automationId}' (requireVisible={requireVisible}). {diagnostics}");
        }

        public static AutomationElement WaitForName(
            UIA3Automation automation,
            Window mainWindow,
            int processId,
            string name,
            ControlType? controlType = null,
            TimeSpan? timeout = null,
            bool requireVisible = true)
        {
            TimeSpan limit = timeout ?? DefaultTimeout;
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < limit)
            {
                AutomationElement found = FindByName(automation, mainWindow, processId, name, controlType, requireVisible);
                if (found != null)
                {
                    return found;
                }

                Thread.Sleep(PollInterval);
            }

            AutomationElement hiddenMatch = requireVisible
                ? FindByName(automation, mainWindow, processId, name, controlType, requireVisible: false)
                : null;
            string diagnostics = BuildTimeoutDiagnostics(automation, mainWindow, processId, hiddenMatch);

            throw new TimeoutException(
                $"Timed out after {limit.TotalSeconds:F1}s waiting for element with Name '{name}' (controlType={controlType}, requireVisible={requireVisible}). {diagnostics}");
        }

        public static bool WaitUntil(Func<bool> predicate, TimeSpan? timeout = null)
        {
            TimeSpan limit = timeout ?? DefaultTimeout;
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < limit)
            {
                try
                {
                    if (predicate())
                    {
                        return true;
                    }
                }
                catch
                {
                    // Retry while UIA tree is transitioning.
                }

                Thread.Sleep(PollInterval);
            }

            return false;
        }

        public static void AssertProcessResponsive(Process process, string stepDescription)
        {
            if (process == null)
            {
                throw new InvalidOperationException($"Process handle is null during '{stepDescription}'.");
            }

            process.Refresh();
            if (process.HasExited)
            {
                throw new InvalidOperationException(
                    $"IslandOS.exe exited unexpectedly with code {process.ExitCode} during '{stepDescription}'.");
            }

            if (!process.Responding)
            {
                // Give a brief grace window in case a heavy layout pass is finishing.
                bool recovered = WaitUntil(() =>
                {
                    process.Refresh();
                    return !process.HasExited && process.Responding;
                }, TimeSpan.FromSeconds(5));

                if (!recovered)
                {
                    throw new InvalidOperationException(
                        $"IslandOS.exe stopped responding during '{stepDescription}'.");
                }
            }
        }

        public static string GetElementText(AutomationElement element)
        {
            if (element == null)
            {
                return string.Empty;
            }

            try
            {
                if (element.Patterns.Value.IsSupported)
                {
                    return element.Patterns.Value.Pattern.Value.Value ?? string.Empty;
                }
            }
            catch
            {
                // Fallback to Name property below.
            }

            try
            {
                return element.Name ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static AutomationElement FindElementInWindowOrProcessPopups(
            UIA3Automation automation,
            Window mainWindow,
            int processId,
            Func<ConditionFactory, ConditionBase> conditionFactory,
            bool requireVisible)
        {
            try
            {
                AutomationElement inMain = mainWindow.FindFirstDescendant(conditionFactory);
                if (inMain != null && (!requireVisible || IsVisibleOnScreen(inMain)))
                {
                    return inMain;
                }
            }
            catch
            {
                // UIA tree may be mid-transition; check popups below.
            }

            // WinUI 3 MenuFlyout / ComboBox popups may live in sibling top-level windows belonging to the same process.
            try
            {
                AutomationElement desktop = automation.GetDesktop();
                AutomationElement[] processWindows = desktop.FindAllChildren(cf => cf.ByProcessId(processId));
                foreach (AutomationElement topWindow in processWindows)
                {
                    try
                    {
                        AutomationElement inPopup = topWindow.FindFirstDescendant(conditionFactory);
                        if (inPopup != null && (!requireVisible || IsVisibleOnScreen(inPopup)))
                        {
                            return inPopup;
                        }
                    }
                    catch
                    {
                        // Skip transient popup handles.
                    }
                }
            }
            catch
            {
                // Ignore transient desktop enumeration failures.
            }

            return null;
        }

        public static string DescribeUiState(UIA3Automation automation, Window mainWindow, int processId)
        {
            return BuildTimeoutDiagnostics(automation, mainWindow, processId, hiddenMatch: null);
        }

        private static string BuildTimeoutDiagnostics(
            UIA3Automation automation,
            Window mainWindow,
            int processId,
            AutomationElement hiddenMatch)
        {
            var parts = new System.Collections.Generic.List<string>();

            try
            {
                parts.Add($"Cursor={Mouse.Position}");
            }
            catch { }

            try
            {
                parts.Add($"MainWindowRect={mainWindow.BoundingRectangle}");
            }
            catch { }

            if (hiddenMatch != null)
            {
                try
                {
                    bool hasOffscreen = hiddenMatch.Properties.IsOffscreen.TryGetValue(out bool isOffscreen);
                    bool hasEnabled = hiddenMatch.Properties.IsEnabled.TryGetValue(out bool isEnabled);
                    Rectangle rect = hiddenMatch.BoundingRectangle;
                    parts.Add(
                        $"HiddenMatch=Found({Describe(hiddenMatch)}, Rect={rect}, IsOffscreen={(hasOffscreen ? isOffscreen.ToString() : "unknown")}, IsEnabled={(hasEnabled ? isEnabled.ToString() : "unknown")})");
                }
                catch
                {
                    parts.Add("HiddenMatch=Found(<properties unavailable>)");
                }
            }
            else
            {
                parts.Add("HiddenMatch=None");
            }

            try
            {
                string[] tabLabelIds =
                {
                    "SpotifyTabText", "SystemTabText", "DataGuardTabText",
                    "RecordTabText", "VoiceTabText", "MoreTabsActiveLabel"
                };
                var activeLabels = new System.Collections.Generic.List<string>();
                foreach (string labelId in tabLabelIds)
                {
                    AutomationElement el = FindByAutomationId(automation, mainWindow, processId, labelId, requireVisible: true);
                    if (el != null)
                    {
                        activeLabels.Add($"{labelId}='{GetElementText(el).Trim()}'");
                    }
                }
                parts.Add($"VisibleTabLabels=[{string.Join(", ", activeLabels)}]");
            }
            catch { }

            try
            {
                string[] probeIds =
                {
                    "MediaTitleText", "SysCpuText", "DataGuardMasterToggle", "RecordStartBtn",
                    "VoiceDictateBtn", "CalendarDateText", "TaskInputBox", "ClipboardHeaderTitle",
                    "ShelfStatusText", "TimerText", "ShellStylePillBtn", "CollapsedExpandButton"
                };
                var visibleProbes = new System.Collections.Generic.List<string>();
                foreach (string probeId in probeIds)
                {
                    if (FindByAutomationId(automation, mainWindow, processId, probeId, requireVisible: true) != null)
                    {
                        visibleProbes.Add(probeId);
                    }
                }
                parts.Add($"VisibleProbes=[{string.Join(", ", visibleProbes)}]");
            }
            catch { }

            try
            {
                string[] flyoutItemIds =
                {
                    "MoreTabCalendarItem", "MoreTabTasksItem", "MoreTabClipboardItem",
                    "MoreTabShelfItem", "MoreTabPomodoroItem"
                };
                var visibleFlyoutItems = new System.Collections.Generic.List<string>();
                foreach (string itemId in flyoutItemIds)
                {
                    if (FindByAutomationId(automation, mainWindow, processId, itemId, requireVisible: true) != null)
                    {
                        visibleFlyoutItems.Add(itemId);
                    }
                }
                if (visibleFlyoutItems.Count > 0)
                {
                    parts.Add($"VisibleFlyoutItems=[{string.Join(", ", visibleFlyoutItems)}]");
                }
            }
            catch { }

            return "Diagnostics: " + string.Join("; ", parts);
        }

        private static string Describe(AutomationElement element)
        {
            try
            {
                string id = element.Properties.AutomationId.ValueOrDefault ?? "";
                string name = element.Properties.Name.ValueOrDefault ?? "";
                return $"AutomationId='{id}', Name='{name}'";
            }
            catch
            {
                return "<unavailable>";
            }
        }
    }
}
