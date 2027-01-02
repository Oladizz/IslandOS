using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace IslandOS.UI
{
    public static class Program
    {
        internal const string SingleInstanceMutexName = AppLaunchPolicy.SingleInstanceMutexName;
        internal const string StartupFlag = AppLaunchPolicy.StartupFlag;
        internal const string SmokeTestFlag = AppLaunchPolicy.SmokeTestFlag;
        private static readonly SingleInstanceLock _singleInstanceLock = new SingleInstanceLock(SingleInstanceMutexName);
        internal static bool IsAutoStartupLaunch { get; private set; }
        internal static bool IsSmokeTest { get; private set; }
        private static volatile bool _smokeTestFailed;
        internal static bool SmokeTestFailed => _smokeTestFailed;

        internal static void MarkSmokeTestFailed(string reason = null, Exception ex = null)
        {
            _smokeTestFailed = true;
            Environment.ExitCode = 1;

            if (!string.IsNullOrWhiteSpace(reason) || ex != null)
            {
                string detail = ex != null
                    ? $"{reason ?? "Smoke test failure"}: {ex}"
                    : reason;
                string line = $"FATAL ERROR (smoke-test): {detail}";
                try { Console.Error.WriteLine(line); } catch { }
                WriteAppLog(line);
            }
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int MessageBox(IntPtr hWnd, string text, string caption, uint type);

        internal static bool TryAcquireSingleInstanceLock(bool waitForRelaunch = false)
        {
            TimeSpan timeout = waitForRelaunch
                ? AppUpdatePolicy.PostUpdateMutexRetryTimeout
                : TimeSpan.Zero;
            return _singleInstanceLock.TryAcquire(timeout);
        }

        internal static void ReleaseSingleInstanceLock()
        {
            _singleInstanceLock.Release();
        }

        private static void VerifyNativeCoreLoaded()
        {
            // Exercise side-effect-free native exports so missing or corrupt islandos_core.dll
            // fails deterministically in --smoke-test mode.
            _ = NativeInterop.islandos_recorder_is_recording();
            _ = NativeInterop.islandos_asr_is_loaded();
        }

        internal static void WriteAppLog(string message)
        {
            if (string.IsNullOrWhiteSpace(message)) return;
            try
            {
                string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                string logDir = Path.Combine(appData, "IslandOS");
                string logFile = Path.Combine(logDir, "islandos.log");
                AppendLogEntry(logDir, logFile, $"[{DateTime.Now:O}] {message}\n");
            }
            catch { }
        }

        private static void AppendLogEntry(string logDir, string logFile, string message)
        {
            try
            {
                Directory.CreateDirectory(logDir);
                using var stream = new FileStream(logFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                using var writer = new StreamWriter(stream) { AutoFlush = true };
                writer.Write(message);
            }
            catch { }
        }

        [STAThread]
        static void Main(string[] args)
        {
            var dispatchPlan = AppLaunchPolicy.ResolveStartupRoute(args);
            if (dispatchPlan.Route == StartupRouteKind.DataGuardHelper)
            {
                int exitCode;
                try
                {
                    exitCode = DataGuardHelperHost.RunAsync(args).GetAwaiter().GetResult();
                }
                catch
                {
                    exitCode = 1;
                }

                Environment.ExitCode = exitCode;
                return;
            }

            if (dispatchPlan.Route == StartupRouteKind.RecorderCliCommand)
            {
                var result = ScreenRecorderController.SendCliCommandAsync(dispatchPlan.CliCommandText).GetAwaiter().GetResult();
                try { Console.WriteLine(result.Response); } catch { }
                Environment.ExitCode = result.Ok ? 0 : 1;
                return;
            }

            if (dispatchPlan.Route == StartupRouteKind.OcrImageCli)
            {
                Environment.ExitCode = LiveTextOcrService.RunOcrImageCli(dispatchPlan.CliCommandText);
                return;
            }

            var launchOptions = dispatchPlan.LaunchOptions;
            IsAutoStartupLaunch = launchOptions.IsAutoStartup;
            IsSmokeTest = launchOptions.IsSmokeTest;

            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string logDir = Path.Combine(appData, "IslandOS");
            string logFile = Path.Combine(logDir, "islandos.log");

            int uiExitCode = AppLaunchPolicy.ExecuteNormalLaunchLifecycle(
                launchOptions,
                dispatchPlan.IsPostUpdateRelaunch,
                tryAcquireSingleInstanceLock: waitForRelaunch => TryAcquireSingleInstanceLock(waitForRelaunch),
                onSingleInstanceLockFailed: () =>
                {
                    if (IsSmokeTest)
                    {
                        AppendLogEntry(logDir, logFile, $"[{DateTime.Now}] FATAL ERROR:\nCould not acquire single-instance mutex during --smoke-test.\n");
                    }
                },
                tryApplyPendingUpdateOnLaunch: () => AppUpdateService.TryApplyPendingUpdateOnLaunch(),
                onStartingUi: () =>
                {
                    string startupMessage = IsSmokeTest
                        ? $"[{DateTime.Now}] IslandOS starting (--smoke-test)...\n"
                        : $"[{DateTime.Now}] IslandOS starting...\n";

                    if (IsSmokeTest)
                    {
                        AppendLogEntry(logDir, logFile, startupMessage);
                    }
                    else
                    {
                        _ = Task.Run(() => AppendLogEntry(logDir, logFile, startupMessage));
                    }
                },
                verifyNativeCoreLoaded: VerifyNativeCoreLoaded,
                runUiApplication: () =>
                {
                    WinRT.ComWrappersSupport.InitializeComWrappers();

                    Application.Start((p) =>
                    {
                        var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
                        SynchronizationContext.SetSynchronizationContext(context);
                        new App();
                    });
                },
                hasSmokeTestFailed: () => SmokeTestFailed,
                onFatalException: ex =>
                {
                    string error = $"[{DateTime.Now}] FATAL ERROR:\n{ex.ToString()}\n";
                    AppendLogEntry(logDir, logFile, error);

                    if (!IsSmokeTest)
                    {
                        MessageBox(IntPtr.Zero, $"IslandOS encountered an error:\n\n{ex.Message}\n\nFull log saved to:\n{logFile}", "IslandOS Error", 0x10);
                    }
                },
                releaseSingleInstanceLock: ReleaseSingleInstanceLock);

            if (uiExitCode != 0 || IsSmokeTest)
            {
                Environment.ExitCode = uiExitCode;
            }
        }
    }
}
