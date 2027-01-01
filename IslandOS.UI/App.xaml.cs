using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;

namespace IslandOS.UI
{
    public partial class App : Application
    {
        private const string LogDirectoryName = "IslandOS";
        private static readonly string CrashLogPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            LogDirectoryName,
            "launch.log");

        private static volatile MainWindow s_mainWindow;
        private Window m_window;

        public App()
        {
            try
            {
                UiExceptionGuard.CrashLogger = WriteCrashLog;
                AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;
                AppDomain.CurrentDomain.ProcessExit += CurrentDomain_ProcessExit;
                TaskScheduler.UnobservedTaskException += TaskScheduler_UnobservedTaskException;
                this.UnhandledException += App_UnhandledException;
                this.InitializeComponent();
            }
            catch (Exception ex)
            {
                WriteCrashLog("App constructor failed", ex);
                throw;
            }
        }

        protected override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
        {
            try
            {
                if (m_window == null)
                {
                    var createdWindow = new MainWindow();
                    m_window = createdWindow;
                    s_mainWindow = createdWindow;
                }

                if (m_window is MainWindow mainWindow)
                {
                    mainWindow.ShowWithoutActivation();
                }

                if (AppLaunchPolicy.ShouldScheduleSmokeTestExit(Program.IsSmokeTest))
                {
                    ScheduleSmokeTestExit();
                }
            }
            catch (Exception ex)
            {
                WriteCrashLog("App.OnLaunched failed", ex);
                throw;
            }
        }

        private void ScheduleSmokeTestExit()
        {
            var timer = new DispatcherTimer
            {
                Interval = AppLaunchPolicy.SmokeTestExitDelay
            };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                if (Program.SmokeTestFailed)
                {
                    Environment.ExitCode = 1;
                }
                try { m_window?.Close(); } catch { }
                Exit();
            };
            timer.Start();
        }

        private void App_UnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
        {
            WriteCrashLog("App.UnhandledException", e.Exception);
            if (Program.IsSmokeTest)
            {
                Program.MarkSmokeTestFailed();
                e.Handled = true;
                try { m_window?.Close(); } catch { }
                try { Exit(); } catch { }
                return;
            }
            if (UiExceptionGuard.IsRecoverableUiException(e.Exception))
            {
                e.Handled = true;
            }
            else
            {
                e.Handled = false;
                RunBestEffortCrashCleanup();
            }
        }

        private static void TaskScheduler_UnobservedTaskException(object sender, UnobservedTaskExceptionEventArgs e)
        {
            WriteCrashLog("TaskScheduler.UnobservedTaskException", e.Exception);
            e.SetObserved();
        }

        private static void CurrentDomain_UnhandledException(object sender, System.UnhandledExceptionEventArgs e)
        {
            Exception ex = e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject?.ToString() ?? "Unknown exception");
            WriteCrashLog("AppDomain.CurrentDomain.UnhandledException", ex);
            if (Program.IsSmokeTest)
            {
                Program.MarkSmokeTestFailed();
            }
            RunBestEffortCrashCleanup();
        }

        private static void CurrentDomain_ProcessExit(object sender, EventArgs e)
        {
            UiExceptionGuard.RunBestEffortCleanup(
                () => s_mainWindow?.StopActiveRecordingForShutdown(TimeSpan.FromSeconds(3)));
        }

        private static void RunBestEffortCrashCleanup()
        {
            UiExceptionGuard.RunBestEffortCleanup(
                () => s_mainWindow?.StopActiveRecordingForShutdown(TimeSpan.FromSeconds(3)),
                () => s_mainWindow?.RunBestEffortCrashCleanup(),
                () => AudioVolumeController.StopMonitoring(),
                () => BluetoothMonitor.StopWatching());
        }

        internal static void WriteCrashLog(string stage, Exception ex)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(CrashLogPath)!);
                using var stream = new FileStream(CrashLogPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                using var writer = new StreamWriter(stream) { AutoFlush = true };
                writer.WriteLine($"[{DateTime.Now:O}] {stage}");
                writer.WriteLine(ex?.ToString() ?? "<null>");
                writer.WriteLine();
                writer.Flush();
            }
            catch
            {
                // Intentionally swallow logging failures so the app does not die while reporting a crash.
            }
        }
    }
}
