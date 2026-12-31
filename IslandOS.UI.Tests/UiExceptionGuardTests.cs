using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace IslandOS.UI.Tests
{
    public class UiExceptionGuardTests
    {
        private static string LocateUiSourceFile(string fileName)
        {
            string dir = AppContext.BaseDirectory;
            while (!string.IsNullOrEmpty(dir))
            {
                string candidate = Path.Combine(dir, "IslandOS.UI", fileName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }

                dir = Path.GetDirectoryName(dir);
            }

            throw new FileNotFoundException($"Could not locate IslandOS.UI/{fileName} from test base directory.");
        }

        [Fact]
        public async Task RunAsync_IgnoresOperationCanceledException_WithoutLogging()
        {
            var logs = new List<(string Stage, Exception Ex)>();
            bool onErrorCalled = false;

            await UiExceptionGuard.RunAsync(
                "TestOp",
                async () =>
                {
                    await Task.Yield();
                    throw new OperationCanceledException("normal cancel");
                },
                onError: _ => onErrorCalled = true,
                logger: (stage, ex) => logs.Add((stage, ex)));

            await UiExceptionGuard.RunAsync(
                "TestTaskCancel",
                () => Task.FromCanceled(new CancellationToken(canceled: true)),
                onError: _ => onErrorCalled = true,
                logger: (stage, ex) => logs.Add((stage, ex)));

            Assert.Empty(logs);
            Assert.False(onErrorCalled);
        }

        [Fact]
        public async Task RunAsync_LogsUnexpectedException_AndInvokesOnErrorSafely()
        {
            var logs = new List<(string Stage, Exception Ex)>();
            Exception observedError = null;

            await UiExceptionGuard.RunAsync(
                "ShelfCard_Click",
                async () =>
                {
                    await Task.Yield();
                    throw new InvalidOperationException("boom");
                },
                onError: ex => observedError = ex,
                logger: (stage, ex) => logs.Add((stage, ex)));

            Assert.Single(logs);
            Assert.Equal("ShelfCard_Click failed", logs[0].Stage);
            Assert.IsType<InvalidOperationException>(logs[0].Ex);
            Assert.Same(logs[0].Ex, observedError);
        }

        [Fact]
        public async Task RunAsync_CatchesSynchronousThrow_AndSurvivesThrowingOnErrorCallback()
        {
            var logs = new List<(string Stage, Exception Ex)>();

            await UiExceptionGuard.RunAsync(
                "SyncFail",
                () => throw new ArgumentException("bad arg"),
                onError: _ => throw new InvalidOperationException("onError failed"),
                logger: (stage, ex) => logs.Add((stage, ex)));

            Assert.Equal(2, logs.Count);
            Assert.Equal("SyncFail failed", logs[0].Stage);
            Assert.Equal("SyncFail error callback failed", logs[1].Stage);
        }

        [Fact]
        public void IsRecoverableUiException_ClassifiesFatalAndRecoverableExceptions()
        {
            Assert.True(UiExceptionGuard.IsRecoverableUiException(new InvalidOperationException("recoverable")));
            Assert.True(UiExceptionGuard.IsRecoverableUiException(new IOException("file busy")));
            Assert.True(UiExceptionGuard.IsRecoverableUiException(new COMException("access denied", unchecked((int)0x80070005))));

            Assert.False(UiExceptionGuard.IsRecoverableUiException(null));
            Assert.False(UiExceptionGuard.IsRecoverableUiException(new OutOfMemoryException()));
            Assert.False(UiExceptionGuard.IsRecoverableUiException(new StackOverflowException()));
            Assert.False(UiExceptionGuard.IsRecoverableUiException(new AccessViolationException()));
            Assert.False(UiExceptionGuard.IsRecoverableUiException(new SEHException()));
            Assert.False(UiExceptionGuard.IsRecoverableUiException(new BadImageFormatException()));
            Assert.False(UiExceptionGuard.IsRecoverableUiException(new COMException("catastrophic", unchecked((int)0x8000FFFF))));
            Assert.False(UiExceptionGuard.IsRecoverableUiException(new COMException("render thread", unchecked((int)0x88980406))));
            Assert.False(UiExceptionGuard.IsRecoverableUiException(
                new AggregateException(new InvalidOperationException("ok"), new AccessViolationException("fatal"))));
            Assert.False(UiExceptionGuard.IsRecoverableUiException(
                new InvalidOperationException("wrapper", new OutOfMemoryException())));
        }

        [Fact]
        public void RunBestEffortCleanup_IsolatesEachStep_SoAllStepsExecute()
        {
            var executed = new List<string>();

            UiExceptionGuard.RunBestEffortCleanup(
                () => executed.Add("step1"),
                () => throw new InvalidOperationException("step2 failed"),
                () => executed.Add("step3"),
                null,
                () => executed.Add("step4"));

            Assert.Equal(new[] { "step1", "step3", "step4" }, executed);
        }

        [Fact]
        public void AudioVolumeController_DispatchReboundEndpoints_IsolatesAndLogsThrowingSubscribers()
        {
            var logs = new List<(string Stage, Exception Ex)>();
            string receivedDevice = null;
            int receivedVolume = -1;
            bool receivedVolMute = false;
            bool? receivedMicMute = null;

            Action<string> badDeviceSub = _ => throw new InvalidOperationException("device sub failed");
            Action<string> goodDeviceSub = name => receivedDevice = name;
            Action<int, bool> badVolSub = (_, _) => throw new InvalidOperationException("vol sub failed");
            Action<int, bool> goodVolSub = (vol, muted) =>
            {
                receivedVolume = vol;
                receivedVolMute = muted;
            };
            Action<bool> badMicSub = _ => throw new InvalidOperationException("mic sub failed");
            Action<bool> goodMicSub = muted => receivedMicMute = muted;

            AudioVolumeController.DefaultOutputDeviceChanged += badDeviceSub;
            AudioVolumeController.DefaultOutputDeviceChanged += goodDeviceSub;
            AudioVolumeController.VolumeChanged += badVolSub;
            AudioVolumeController.VolumeChanged += goodVolSub;
            AudioVolumeController.MicMuteChanged += badMicSub;
            AudioVolumeController.MicMuteChanged += goodMicSub;

            try
            {
                // Render flow (eRender = 0)
                AudioVolumeController.DispatchReboundEndpoints(
                    flow: 0,
                    newDeviceName: "Headphones",
                    hasVolume: true,
                    volPercent: 72,
                    volMuted: true,
                    hasMic: false,
                    micMuted: false,
                    logger: (stage, ex) => logs.Add((stage, ex)));

                // Capture flow (eCapture = 1)
                AudioVolumeController.DispatchReboundEndpoints(
                    flow: 1,
                    newDeviceName: null,
                    hasVolume: false,
                    volPercent: 0,
                    volMuted: false,
                    hasMic: true,
                    micMuted: true,
                    logger: (stage, ex) => logs.Add((stage, ex)));
            }
            finally
            {
                AudioVolumeController.DefaultOutputDeviceChanged -= badDeviceSub;
                AudioVolumeController.DefaultOutputDeviceChanged -= goodDeviceSub;
                AudioVolumeController.VolumeChanged -= badVolSub;
                AudioVolumeController.VolumeChanged -= goodVolSub;
                AudioVolumeController.MicMuteChanged -= badMicSub;
                AudioVolumeController.MicMuteChanged -= goodMicSub;
            }

            Assert.Equal("Headphones", receivedDevice);
            Assert.Equal(72, receivedVolume);
            Assert.True(receivedVolMute);
            Assert.True(receivedMicMute);
            Assert.Equal(3, logs.Count);
            Assert.Contains(logs, l => l.Stage.Contains("DefaultOutputDeviceChanged"));
            Assert.Contains(logs, l => l.Stage.Contains("VolumeChanged"));
            Assert.Contains(logs, l => l.Stage.Contains("MicMuteChanged"));
        }

        [Fact]
        public void RaiseSafely_ThreeArgBluetoothCallback_IsolatesAndLogsThrowingSubscribers()
        {
            var logs = new List<(string Stage, Exception Ex)>();
            string observedAdded = null;
            IReadOnlyList<string> observedSnapshot = null;

            Action<IReadOnlyList<string>, string, string> handlers = null;
            handlers += (_, _, _) => throw new InvalidOperationException("bt subscriber crash");
            handlers += (snap, added, _) =>
            {
                observedSnapshot = snap;
                observedAdded = added;
            };

            var devices = new List<string> { "AirPods Pro" };
            UiExceptionGuard.RaiseSafely(
                "BluetoothMonitor.ConnectedDevicesChanged",
                handlers,
                devices,
                "AirPods Pro",
                (string)null,
                logger: (stage, ex) => logs.Add((stage, ex)));

            Assert.Same(devices, observedSnapshot);
            Assert.Equal("AirPods Pro", observedAdded);
            Assert.Single(logs);
            Assert.Equal("BluetoothMonitor.ConnectedDevicesChanged subscriber failed", logs[0].Stage);
        }

        [Fact]
        public void StaticReliabilityAudit_MainWindowHasZeroUnguardedAsyncVoidMethods_AndGuardedWindowProc()
        {
            string mainWindowSource = File.ReadAllText(LocateUiSourceFile("MainWindow.xaml.cs"));
            string appSource = File.ReadAllText(LocateUiSourceFile("App.xaml.cs"));
            string monitorsSource = File.ReadAllText(LocateUiSourceFile("SystemMonitors.cs"));

            // 1. Zero async void methods in MainWindow.xaml.cs
            var asyncVoidMatches = Regex.Matches(mainWindowSource, @"\basync\s+void\b");
            Assert.Empty(asyncVoidMatches);

            // 2. rowButton.Click does not use an unguarded async lambda
            Assert.DoesNotContain("rowButton.Click += async", mainWindowSource);
            Assert.Contains("rowButton.Click += (s, ev) => RunUiAction(\"MediaHistoryRow_Click\"", mainWindowSource);

            // 3. WindowProc has an outer try/catch logging via App.WriteCrashLog and falling back to DefSubclassProc
            int windowProcIdx = mainWindowSource.IndexOf("private IntPtr WindowProc(", StringComparison.Ordinal);
            Assert.True(windowProcIdx >= 0, "WindowProc not found");
            int openBraceIdx = mainWindowSource.IndexOf('{', windowProcIdx);
            Assert.True(openBraceIdx >= 0, "WindowProc body not found");
            int depth = 0;
            int closeBraceIdx = openBraceIdx;
            for (int i = openBraceIdx; i < mainWindowSource.Length; i++)
            {
                if (mainWindowSource[i] == '{') depth++;
                else if (mainWindowSource[i] == '}')
                {
                    depth--;
                    if (depth == 0)
                    {
                        closeBraceIdx = i;
                        break;
                    }
                }
            }
            string windowProcSnippet = mainWindowSource.Substring(windowProcIdx, closeBraceIdx - windowProcIdx + 1);
            Assert.Contains("App.WriteCrashLog($\"MainWindow.WindowProc failed", windowProcSnippet);
            Assert.Contains("return DefSubclassProc(hWnd, uMsg, wParam, lParam);", windowProcSnippet);

            // 4. App.xaml.cs registers UnobservedTaskException, checks IsRecoverableUiException, and runs cleanup
            Assert.Contains("TaskScheduler.UnobservedTaskException += TaskScheduler_UnobservedTaskException;", appSource);
            Assert.Contains("e.SetObserved();", appSource);
            Assert.Contains("UiExceptionGuard.IsRecoverableUiException(e.Exception)", appSource);
            Assert.Contains("RunBestEffortCrashCleanup();", appSource);

            // 5. SystemMonitors.cs guards RebindEndpointsForFlow and BluetoothMonitor Watcher handlers
            Assert.DoesNotContain("DefaultOutputDeviceChanged?.Invoke(", monitorsSource);
            Assert.DoesNotContain("VolumeChanged?.Invoke(", monitorsSource);
            Assert.DoesNotContain("MicMuteChanged?.Invoke(", monitorsSource);
            Assert.DoesNotContain("ConnectedDevicesChanged?.Invoke(", monitorsSource);
        }
    }
}
