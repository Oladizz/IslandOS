using System;
using System.IO;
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

        private Window m_window;

        public App()
        {
            try
            {
                AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;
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
                    m_window = new MainWindow();
                }

                m_window.Activate();

                if (Program.IsSmokeTest)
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
                Interval = TimeSpan.FromSeconds(2)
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
            e.Handled = true;
        }

        private static void CurrentDomain_UnhandledException(object sender, System.UnhandledExceptionEventArgs e)
        {
            Exception ex = e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject?.ToString() ?? "Unknown exception");
            WriteCrashLog("AppDomain.CurrentDomain.UnhandledException", ex);
            if (Program.IsSmokeTest)
            {
                Program.MarkSmokeTestFailed();
            }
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
