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
        private static Mutex _singleInstanceMutex;
        internal static bool IsAutoStartupLaunch { get; private set; }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int MessageBox(IntPtr hWnd, string text, string caption, uint type);

        private static bool TryAcquireSingleInstanceLock()
        {
            const string mutexName = @"Local\IslandOS_SingleInstance_Mutex_v1";
            try
            {
                _singleInstanceMutex = new Mutex(initiallyOwned: true, name: mutexName, out bool createdNew);
                if (createdNew)
                {
                    return true;
                }

                try
                {
                    return _singleInstanceMutex.WaitOne(0, exitContext: false);
                }
                catch (AbandonedMutexException)
                {
                    // Previous instance exited abnormally; we now own the mutex.
                    return true;
                }
            }
            catch (UnauthorizedAccessException)
            {
                // Another instance at a different elevation owns the mutex.
                return false;
            }
            catch
            {
                return true;
            }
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

            if (AppUpdateService.TryApplyPendingUpdateOnLaunch())
            {
                return;
            }

            if (!TryAcquireSingleInstanceLock())
            {
                return;
            }

            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string logDir = Path.Combine(appData, "IslandOS");
            string logFile = Path.Combine(logDir, "islandos.log");

            try
            {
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
                try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
                GC.KeepAlive(_singleInstanceMutex);
            }
        }
    }
}
