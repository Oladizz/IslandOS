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
        private const string SingleInstanceMutexName = @"Local\IslandOS_SingleInstance_Mutex_v1";
        private static readonly SingleInstanceLock _singleInstanceLock = new SingleInstanceLock(SingleInstanceMutexName);
        internal static bool IsAutoStartupLaunch { get; private set; }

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

            if (args != null)
            {
                for (int i = 0; i < args.Length; i++)
                {
                    if (string.Equals(args[i], "--startup", StringComparison.OrdinalIgnoreCase))
                    {
                        IsAutoStartupLaunch = true;
                        break;
                    }
                }
            }

            bool isPostUpdateRelaunch = AppUpdatePolicy.HasPostUpdateRelaunchArg(args);

            if (!TryAcquireSingleInstanceLock(waitForRelaunch: isPostUpdateRelaunch))
            {
                return;
            }

            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string logDir = Path.Combine(appData, "IslandOS");
            string logFile = Path.Combine(logDir, "islandos.log");

            try
            {
                if (AppUpdateService.TryApplyPendingUpdateOnLaunch())
                {
                    ReleaseSingleInstanceLock();
                    return;
                }

                string startupMessage = $"[{DateTime.Now}] IslandOS starting...\n";
                _ = Task.Run(() =>
                {
                    try
                    {
                        Directory.CreateDirectory(logDir);
                        File.AppendAllText(logFile, startupMessage);
                    }
                    catch { }
                });

                WinRT.ComWrappersSupport.InitializeComWrappers();

                Application.Start((p) =>
                {
                    var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
                    SynchronizationContext.SetSynchronizationContext(context);
                    new App();
                });
            }
            catch (Exception ex)
            {
                string error = $"[{DateTime.Now}] FATAL ERROR:\n{ex.ToString()}\n";
                try
                {
                    Directory.CreateDirectory(logDir);
                    File.AppendAllText(logFile, error);
                }
                catch { }

                MessageBox(IntPtr.Zero, $"IslandOS encountered an error:\n\n{ex.Message}\n\nFull log saved to:\n{logFile}", "IslandOS Error", 0x10);
            }
            finally
            {
                ReleaseSingleInstanceLock();
            }
        }
    }
}
