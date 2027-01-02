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
        private void ClipboardLiveText_Click(object sender, RoutedEventArgs e)
        {
            PlayTactileButtonClick();
            _ = LaunchLiveTextAsync();
        }

        private async Task LaunchLiveTextAsync()
        {
            if (_activeLiveTextSession != null)
            {
                try { _activeLiveTextSession.Dispose(); } catch { }
                _activeLiveTextSession = null;
                return;
            }

            if (_isLiveTextLaunching) return;
            _isLiveTextLaunching = true;

            ColorPickerSnapshot snapshot = null;
            LiveTextOverlaySession session = null;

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
                        "LIVE TEXT",
                        "Could not capture screen",
                        string.IsNullOrWhiteSpace(capture.Error) ? "Screen capture failed." : capture.Error,
                        "\uE8C1",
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

                session = new LiveTextOverlaySession(snapshot, monitors);
                _activeLiveTextSession = session;

                LiveTextResult result = await session.RunAsync();

                if (result.Copied && !string.IsNullOrWhiteSpace(result.ExtractedText))
                {
                    try
                    {
                        var dp = new DataPackage();
                        dp.SetText(result.ExtractedText);
                        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
                        Windows.ApplicationModel.DataTransfer.Clipboard.Flush();
                    }
                    catch
                    {
                        LiveTextOcrService.TrySetWin32ClipboardText(result.ExtractedText);
                    }

                    _focusCoordinator.TryRestorePreviousForegroundWindow(_hwnd, restorePreviousFocus: true);

                    ShowNotificationBanner(
                        "LIVE TEXT",
                        result.WordCount == 1 ? "Copied 1 word" : $"Copied {result.WordCount} words",
                        "Text copied to clipboard",
                        "\uE8C1",
                        "Clipboard",
                        isPassive: false);
                }
                else
                {
                    _focusCoordinator.TryRestorePreviousForegroundWindow(_hwnd, restorePreviousFocus: true);
                }
            }
            catch (Exception ex)
            {
                App.WriteCrashLog("Live Text OCR failed", ex);
                _focusCoordinator.TryRestorePreviousForegroundWindow(_hwnd, restorePreviousFocus: true);
            }
            finally
            {
                if (ReferenceEquals(_activeLiveTextSession, session))
                {
                    _activeLiveTextSession = null;
                }
                try { session?.Dispose(); } catch { }
                try { snapshot?.Dispose(); } catch { }
                _isLiveTextLaunching = false;
            }
        }

    }
}
