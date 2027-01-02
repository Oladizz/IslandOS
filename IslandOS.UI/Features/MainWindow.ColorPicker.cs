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
        private void ClipboardColorPicker_Click(object sender, RoutedEventArgs e)
        {
            PlayTactileButtonClick();
            _ = LaunchColorPickerAsync();
        }

        private async Task LaunchColorPickerAsync()
        {
            if (_activeColorPickerSession != null)
            {
                try { _activeColorPickerSession.Dispose(); } catch { }
                _activeColorPickerSession = null;
                return;
            }

            if (_isColorPickerLaunching) return;
            _isColorPickerLaunching = true;

            ColorPickerSnapshot snapshot = null;
            ColorPickerOverlaySession session = null;

            try
            {
                if (!_isExpanded)
                {
                    _focusCoordinator.CapturePreviousForegroundWindow(_hwnd);
                }
                else
                {
                    CollapseIsland(restorePreviousFocus: false);
                    await Task.Delay(50);
                }

                var monitors = GetConnectedMonitors();
                VirtualDesktopBounds desktopBounds = ColorPickerGeometry.ComputeVirtualDesktopBounds(monitors);

                var capture = await ScreenshotService.CaptureVirtualDesktopSnapshotAsync(
                    desktopBounds.X,
                    desktopBounds.Y,
                    desktopBounds.Width,
                    desktopBounds.Height,
                    _hwnd,
                    _isRecordingActive);

                if (!capture.Ok || capture.Snapshot == null)
                {
                    ShowNotificationBanner(
                        "COLOR PICKER",
                        "Could not capture screen",
                        string.IsNullOrWhiteSpace(capture.Error) ? "Screen capture failed." : capture.Error,
                        "\uEF3C",
                        "Clipboard",
                        isPassive: false);
                    return;
                }

                snapshot = capture.Snapshot;
                if (monitors == null || monitors.Count == 0)
                {
                    monitors = new[]
                    {
                        new DisplayMonitorInfo("primary", "Display 1", snapshot.OriginX, snapshot.OriginY, snapshot.Width, snapshot.Height, true)
                    };
                }

                session = new ColorPickerOverlaySession(snapshot, monitors);
                _activeColorPickerSession = session;

                ColorPickerResult result = await session.RunAsync();

                if (result.Picked && !string.IsNullOrEmpty(result.FormattedText))
                {
                    try
                    {
                        var dp = new DataPackage();
                        dp.SetText(result.FormattedText);
                        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
                        Windows.ApplicationModel.DataTransfer.Clipboard.Flush();
                    }
                    catch { }

                    _focusCoordinator.TryRestorePreviousForegroundWindow(_hwnd, restorePreviousFocus: true);

                    var swatch = Windows.UI.Color.FromArgb(255, result.Color.R, result.Color.G, result.Color.B);
                    ShowNotificationBanner(
                        "COLOR PICKED",
                        result.FormattedText,
                        "Copied to clipboard",
                        "\uEF3C",
                        "Clipboard",
                        isPassive: false,
                        swatchColor: swatch);
                }
                else
                {
                    _focusCoordinator.TryRestorePreviousForegroundWindow(_hwnd, restorePreviousFocus: true);
                }
            }
            catch (Exception ex)
            {
                App.WriteCrashLog("Color picker failed", ex);
                _focusCoordinator.TryRestorePreviousForegroundWindow(_hwnd, restorePreviousFocus: true);
            }
            finally
            {
                if (ReferenceEquals(_activeColorPickerSession, session))
                {
                    _activeColorPickerSession = null;
                }
                try { session?.Dispose(); } catch { }
                try { snapshot?.Dispose(); } catch { }
                _isColorPickerLaunching = false;
            }
        }

    }
}
