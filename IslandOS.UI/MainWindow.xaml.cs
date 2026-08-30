using System;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using WinRT.Interop;

namespace IslandOS.UI
{
    public sealed partial class MainWindow : Window
    {
        private AppWindow _appWindow;

        public MainWindow()
        {
            try
            {
                this.InitializeComponent();

                IntPtr hwnd = WindowNative.GetWindowHandle(this);
                WindowId windowId = Win32Interop.GetWindowIdFromWindow(hwnd);
                _appWindow = AppWindow.GetFromWindowId(windowId);

                // Configure modern desktop window position & size
                _appWindow.Resize(new Windows.Graphics.SizeInt32(600, 500));
                
                // Center the Dynamic Island at the top of the primary monitor
                var displayArea = DisplayArea.GetFromWindowId(windowId, DisplayAreaFallback.Primary);
                if (displayArea != null)
                {
                    int x = (displayArea.WorkArea.Width - 600) / 2;
                    _appWindow.Move(new Windows.Graphics.PointInt32(x, 20));
                }
            }
            catch (Exception ex)
            {
                string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                string logFile = System.IO.Path.Combine(appData, "IslandOS", "islandos.log");
                try { System.IO.File.AppendAllText(logFile, $"[{DateTime.Now}] MainWindow Init Exception:\n{ex}\n"); } catch { }
            }
        }

        private void Tab_PointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            if (sender is Microsoft.UI.Xaml.Controls.Border border && border.Tag is string tag)
            {
                // Hide all panels
                MediaPanel.Visibility = Visibility.Collapsed;
                CalendarPanel.Visibility = Visibility.Collapsed;
                TasksPanel.Visibility = Visibility.Collapsed;
                ClipboardPanel.Visibility = Visibility.Collapsed;
                PomodoroPanel.Visibility = Visibility.Collapsed;
                ShelfPanel.Visibility = Visibility.Collapsed;

                // Show active panel
                switch (tag)
                {
                    case "Media":
                        MediaPanel.Visibility = Visibility.Visible;
                        break;
                    case "Calendar":
                        CalendarPanel.Visibility = Visibility.Visible;
                        break;
                    case "Tasks":
                        TasksPanel.Visibility = Visibility.Visible;
                        break;
                    case "Clipboard":
                        ClipboardPanel.Visibility = Visibility.Visible;
                        break;
                    case "Pomodoro":
                        PomodoroPanel.Visibility = Visibility.Visible;
                        break;
                    case "Shelf":
                        ShelfPanel.Visibility = Visibility.Visible;
                        break;
                }
            }
        }
    }
}
