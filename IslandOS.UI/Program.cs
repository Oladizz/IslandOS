using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace IslandOS.UI
{
    public static class Program
    {
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int MessageBox(IntPtr hWnd, string text, string caption, uint type);

        [STAThread]
        static void Main(string[] args)
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string logDir = Path.Combine(appData, "IslandOS");
            string logFile = Path.Combine(logDir, "islandos.log");

            try
            {
                Directory.CreateDirectory(logDir);
                File.AppendAllText(logFile, $"[{DateTime.Now}] IslandOS starting...\n");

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
                    File.AppendAllText(logFile, error);
                }
                catch { }

                MessageBox(IntPtr.Zero, $"IslandOS encountered an error:\n\n{ex.Message}\n\nFull log saved to:\n{logFile}", "IslandOS Error", 0x10);
            }
        }
    }
}
