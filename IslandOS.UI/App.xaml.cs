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

        private static volatile App s_currentApp;
        private static volatile MainWindow s_mainWindow;
        private Window m_window;
        private bool _smokeTestExitInitiated;

        public App()
        {
            try
            {
                s_currentApp = this;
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
                    if (m_window is MainWindow smokeWindow)
                    {
                        _ = RunSmokeTestSequenceAsync(smokeWindow);
                    }
                    else
                    {
                        FailSmokeTestFast("MainWindow was not created during --smoke-test.", null);
                    }
                }
            }
            catch (Exception ex)
            {
                WriteCrashLog("App.OnLaunched failed", ex);
                throw;
            }
        }

        private async Task RunSmokeTestSequenceAsync(MainWindow mainWindow)
        {
            try
            {
                Program.WriteAppLog("Smoke test: waiting for initial layout settle.");
                await Task.Delay(AppLaunchPolicy.SmokeTestInitialSettleDelay);
                if (Program.SmokeTestFailed)
                {
                    CloseAndExitSmokeTest();
                    return;
                }

                string[] tabs = AppLaunchPolicy.SmokeTestTabSequence;
                string initialTab = tabs.Length > 0 ? tabs[0] : "Media";

                Program.WriteAppLog($"Smoke test: expanding island on tab '{initialTab}'.");
                mainWindow.RunSmokeTestExpand(initialTab);
                await Task.Delay(AppLaunchPolicy.SmokeTestStepDelay);
                if (Program.SmokeTestFailed)
                {
                    CloseAndExitSmokeTest();
                    return;
                }

                for (int i = 1; i < tabs.Length; i++)
                {
                    string tab = tabs[i];
                    Program.WriteAppLog($"Smoke test: switching to tab '{tab}'.");
                    mainWindow.RunSmokeTestSelectTab(tab);
                    await Task.Delay(AppLaunchPolicy.SmokeTestStepDelay);
                    if (Program.SmokeTestFailed)
                    {
                        CloseAndExitSmokeTest();
                        return;
                    }
                }

                Program.WriteAppLog("Smoke test: collapsing island.");
                mainWindow.RunSmokeTestCollapse();
                await Task.Delay(AppLaunchPolicy.SmokeTestCollapseSettleDelay);

                for (int attempt = 0; attempt < 3 && !mainWindow.IsSmokeTestCollapsedSettled(); attempt++)
                {
                    await Task.Delay(AppLaunchPolicy.SmokeTestStepDelay);
                }

                if (!mainWindow.IsSmokeTestCollapsedSettled())
                {
                    FailSmokeTestFast("Smoke test collapse did not settle to CollapsedContent.", null);
                    return;
                }

                if (Program.SmokeTestFailed)
                {
                    CloseAndExitSmokeTest();
                    return;
                }

                Program.WriteAppLog(AppLaunchPolicy.SmokeTestCompletedMarker);
                CloseAndExitSmokeTest();
            }
            catch (Exception ex)
            {
                WriteCrashLog("App.RunSmokeTestSequenceAsync failed", ex);
                FailSmokeTestFast("Smoke test sequence threw an exception.", ex);
            }
        }

        private void FailSmokeTestFast(string reason, Exception ex)
        {
            Program.MarkSmokeTestFailed(reason, ex);
            RequestSmokeTestAbort();
        }

        private void RequestSmokeTestAbort()
        {
            MainWindow mainWindow = s_mainWindow;
            if (mainWindow?.DispatcherQueue != null)
            {
                try
                {
                    if (mainWindow.DispatcherQueue.HasThreadAccess)
                    {
                        CloseAndExitSmokeTest();
                    }
                    else
                    {
                        mainWindow.DispatcherQueue.TryEnqueue(CloseAndExitSmokeTest);
                    }
                    return;
                }
                catch { }
            }

            CloseAndExitSmokeTest();
        }

        private void CloseAndExitSmokeTest()
        {
            if (_smokeTestExitInitiated)
            {
                return;
            }
            _smokeTestExitInitiated = true;

            if (Program.SmokeTestFailed)
            {
                Environment.ExitCode = 1;
            }

            try { m_window?.Close(); } catch { }
            try { Exit(); } catch { }
        }

        private void App_UnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
        {
            WriteCrashLog("App.UnhandledException", e.Exception);
            if (Program.IsSmokeTest)
            {
                e.Handled = true;
                FailSmokeTestFast("App.UnhandledException", e.Exception);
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
                Program.MarkSmokeTestFailed("AppDomain.CurrentDomain.UnhandledException", ex);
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

            if (Program.IsSmokeTest)
            {
                Program.MarkSmokeTestFailed(stage, ex);
                s_currentApp?.RequestSmokeTestAbort();
            }
        }
    }
}
