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
        internal const string SingleInstanceMutexName = @"Local\IslandOS_SingleInstance_Mutex_v1";
        internal const string StartupFlag = "--startup";
        internal const string SmokeTestFlag = "--smoke-test";
        private static readonly SingleInstanceLock _singleInstanceLock = new SingleInstanceLock(SingleInstanceMutexName);
        internal static bool IsAutoStartupLaunch { get; private set; }
        internal static bool IsSmokeTest { get; private set; }
        internal static bool SmokeTestFailed { get; private set; }

        internal static void MarkSmokeTestFailed()
        {
            SmokeTestFailed = true;
            Environment.ExitCode = 1;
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
            if (args != null && args.Length > 0 &&
                string.Equals(args[0], DataGuardPipeProtocol.HelperFlag, StringComparison.Ordinal))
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

            if (args != null && args.Length >= 2 &&
                (string.Equals(args[0], ScreenRecorderCommandParser.CliFlag, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(args[0], ScreenRecorderCommandParser.LegacyCliFlag, StringComparison.OrdinalIgnoreCase)))
            {
                string cmdText = string.Join(" ", args, 1, args.Length - 1);
                var result = ScreenRecorderController.SendCliCommandAsync(cmdText).GetAwaiter().GetResult();
                try { Console.WriteLine(result.Response); } catch { }
                Environment.ExitCode = result.Ok ? 0 : 1;
                return;
            }

            var launchOptions = AppLaunchPolicy.ParseLaunchOptions(args);
            IsAutoStartupLaunch = launchOptions.IsAutoStartup;
            IsSmokeTest = launchOptions.IsSmokeTest;

            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string logDir = Path.Combine(appData, "IslandOS");
            string logFile = Path.Combine(logDir, "islandos.log");

            bool isPostUpdateRelaunch = AppUpdatePolicy.HasPostUpdateRelaunchArg(args);

            if (!TryAcquireSingleInstanceLock(waitForRelaunch: isPostUpdateRelaunch))
            {
                if (IsSmokeTest)
                {
                    AppendLogEntry(logDir, logFile, $"[{DateTime.Now}] FATAL ERROR:\nCould not acquire single-instance mutex during --smoke-test.\n");
                    Environment.ExitCode = 1;
                }
                return;
            }

            try
            {
                if (!IsSmokeTest && AppUpdateService.TryApplyPendingUpdateOnLaunch())
                {
                    ReleaseSingleInstanceLock();
                    return;
                }

                string startupMessage = IsSmokeTest
                    ? $"[{DateTime.Now}] IslandOS starting (--smoke-test)...\n"
                    : $"[{DateTime.Now}] IslandOS starting...\n";

                if (IsSmokeTest)
                {
                    AppendLogEntry(logDir, logFile, startupMessage);
                    VerifyNativeCoreLoaded();
                }
                else
                {
                    _ = Task.Run(() => AppendLogEntry(logDir, logFile, startupMessage));
                }

                WinRT.ComWrappersSupport.InitializeComWrappers();

                Application.Start((p) =>
                {
                    var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
                    SynchronizationContext.SetSynchronizationContext(context);
                    new App();
                });

                if (IsSmokeTest)
                {
                    Environment.ExitCode = SmokeTestFailed ? 1 : 0;
                }
            }
            catch (Exception ex)
            {
                Environment.ExitCode = 1;
                string error = $"[{DateTime.Now}] FATAL ERROR:\n{ex.ToString()}\n";
                AppendLogEntry(logDir, logFile, error);

                if (!IsSmokeTest)
                {
                    MessageBox(IntPtr.Zero, $"IslandOS encountered an error:\n\n{ex.Message}\n\nFull log saved to:\n{logFile}", "IslandOS Error", 0x10);
                }
            }
            finally
            {
                ReleaseSingleInstanceLock();
            }
        }
    }
}
