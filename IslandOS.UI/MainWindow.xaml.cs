using System;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using WinRT.Interop;

namespace IslandOS.UI
{
    public sealed partial class MainWindow : Window
    {
        private AppWindow _appWindow;
        private bool _startupConfigurationComplete;

        public MainWindow()
        {
            try
            {
                this.InitializeComponent();
                this.Activated += OnWindowActivated;
                RootGrid.Loaded += OnWindowLoaded;
            }
            catch (Exception ex)
            {
                App.WriteCrashLog("MainWindow constructor failed", ex);
                throw;
            }
        }

        private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
        {
            if (_startupConfigurationComplete)
            {
                return;
            }

            _startupConfigurationComplete = true;
            ConfigureWindowLayout();
        }

        private void OnWindowLoaded(object sender, RoutedEventArgs e)
        {
            if (_startupConfigurationComplete)
            {
                return;
            }

            _startupConfigurationComplete = true;
            ConfigureWindowLayout();
        }

        private void ConfigureWindowLayout()
        {
            try
            {
                IntPtr hwnd = WindowNative.GetWindowHandle(this);
                if (hwnd == IntPtr.Zero)
                {
                    return;
                }

                WindowId windowId = Win32Interop.GetWindowIdFromWindow(hwnd);
                _appWindow = AppWindow.GetFromWindowId(windowId);
                if (_appWindow == null)
                {
                    return;
                }

                _appWindow.Resize(new Windows.Graphics.SizeInt32(600, 500));

                var displayArea = DisplayArea.GetFromWindowId(windowId, DisplayAreaFallback.Primary);
                if (displayArea != null)
                {
                    int x = (displayArea.WorkArea.Width - 600) / 2;
                    _appWindow.Move(new Windows.Graphics.PointInt32(x, 20));
                }
            }
            catch (Exception ex)
            {
                App.WriteCrashLog("MainWindow.ConfigureWindowLayout failed", ex);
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
