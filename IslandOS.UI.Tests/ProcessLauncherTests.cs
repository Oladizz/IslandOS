using System;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using Xunit;

namespace IslandOS.UI.Tests
{
    public class ProcessLauncherTests
    {
        private static string LocateUiDirectory()
        {
            string dir = AppContext.BaseDirectory;
            while (!string.IsNullOrEmpty(dir))
            {
                string candidate = Path.Combine(dir, "IslandOS.UI");
                if (Directory.Exists(candidate) && File.Exists(Path.Combine(candidate, "IslandOS.UI.csproj")))
                {
                    return candidate;
                }

                dir = Path.GetDirectoryName(dir);
            }

            throw new DirectoryNotFoundException("Could not locate IslandOS.UI directory from test base directory.");
        }

        [Fact]
        public void StartAndDispose_DisposesReturnedProcessImmediately()
        {
            var startInfo = OperatingSystem.IsWindows()
                ? new ProcessStartInfo("cmd.exe", "/c exit 0") { UseShellExecute = false, CreateNoWindow = true }
                : new ProcessStartInfo("/bin/true") { UseShellExecute = false };

            Process captured = null;
            bool ok = ProcessLauncher.StartAndDispose(startInfo, psi =>
            {
                captured = Process.Start(psi);
                return captured;
            });

            Assert.True(ok);
            Assert.NotNull(captured);
            // Process.Dispose() releases the SafeProcessHandle and disassociates the process.
            Assert.ThrowsAny<InvalidOperationException>(() => _ = captured.Handle);
        }

        [Fact]
        public void StartAndDispose_ReturnsFalse_WhenNonShellStartReturnsNull()
        {
            var psi = new ProcessStartInfo("installer.exe") { UseShellExecute = false };
            bool ok = ProcessLauncher.StartAndDispose(psi, _ => null);
            Assert.False(ok);
        }

        [Fact]
        public void StartAndDispose_ReturnsTrue_WhenShellStartReturnsNull()
        {
            var psi = new ProcessStartInfo("spotify:") { UseShellExecute = true };
            bool ok = ProcessLauncher.StartAndDispose(psi, _ => null);
            Assert.True(ok);
        }

        [Fact]
        public void TryStart_ReturnsFalseAndCapturesException_WhenStarterThrows()
        {
            var psi = new ProcessStartInfo("nonexistent.exe") { UseShellExecute = false };
            var expected = new InvalidOperationException("boom");

            bool ok = ProcessLauncher.TryStart(psi, _ => throw expected, out Exception error);

            Assert.False(ok);
            Assert.Same(expected, error);
        }

        [Fact]
        public void TryStart_ReturnsFalse_WhenStartInfoIsNullOrFileNameBlank()
        {
            Assert.False(ProcessLauncher.TryStart(null));
            Assert.False(ProcessLauncher.TryStart(new ProcessStartInfo { FileName = "" }));
            Assert.False(ProcessLauncher.TryStart(new ProcessStartInfo { FileName = "   " }));
            Assert.False(ProcessLauncher.TryStartShell(null));
            Assert.False(ProcessLauncher.TryStartShell("   "));
        }

        private static string LocateSourceFile(string fileName)
        {
            string uiDir = LocateUiDirectory();
            string uiCandidate = Path.Combine(uiDir, fileName);
            if (File.Exists(uiCandidate))
            {
                return uiCandidate;
            }

            string repoRoot = Path.GetDirectoryName(uiDir);
            string appCoreCandidate = Path.Combine(repoRoot, "IslandOS.AppCore", fileName);
            if (File.Exists(appCoreCandidate))
            {
                return appCoreCandidate;
            }

            throw new FileNotFoundException($"Could not locate {fileName} in IslandOS.UI or IslandOS.AppCore.");
        }

        [Theory]
        [InlineData("MainWindow.xaml.cs")]
        [InlineData("TinyAsrService.cs")]
        [InlineData("AppUpdateService.cs")]
        public void FireAndForgetLaunchers_DoNotCallProcessStartDirectly(string fileName)
        {
            string source = string.Equals(fileName, "MainWindow.xaml.cs", StringComparison.Ordinal) ? MainWindowSourceHelper.ReadAllMainWindowSources() : File.ReadAllText(LocateSourceFile(fileName));
            Assert.DoesNotMatch(@"Process\.Start\s*\(", source);
        }

        [Fact]
        public void ScreenRecorderController_DisposesWindowsIdentity()
        {
            string source = File.ReadAllText(LocateSourceFile("ScreenRecorderController.cs"));
            var matches = Regex.Matches(source, @"WindowsIdentity\.GetCurrent\s*\(");
            Assert.NotEmpty(matches);

            var usingMatches = Regex.Matches(source, @"using\s+(?:var|WindowsIdentity)\s+\w+\s*=\s*WindowsIdentity\.GetCurrent\s*\(");
            Assert.Equal(matches.Count, usingMatches.Count);

            Assert.DoesNotContain("NamedPipeServerStreamAcl.Create", source, StringComparison.Ordinal);
        }

        [Fact]
        public void CameraOverlayWindow_StoresDetachesAndDisposesMediaSource()
        {
            string source = File.ReadAllText(Path.Combine(LocateUiDirectory(), "CameraOverlayWindow.cs"));
            Assert.Contains("private MediaSource _mediaSource;", source, StringComparison.Ordinal);
            Assert.Contains("_mediaSource = MediaSource.CreateFromMediaFrameSource(videoSource);", source, StringComparison.Ordinal);
            Assert.Contains("_mediaPlayer.Source = null;", source, StringComparison.Ordinal);
            Assert.Contains("_mediaSource?.Dispose();", source, StringComparison.Ordinal);
        }

        [Fact]
        public void MainWindow_UnsubscribesClipboardAndDisposesShutdownResourcesAfterFlush()
        {
            string source = MainWindowSourceHelper.ReadAllMainWindowSources();
            Assert.Contains("Clipboard.ContentChanged += OnClipboardContentChanged;", source, StringComparison.Ordinal);
            Assert.Contains("Clipboard.ContentChanged -= OnClipboardContentChanged;", source, StringComparison.Ordinal);
            Assert.DoesNotMatch(@"Clipboard\.ContentChanged\s*\+=\s*\(", source);
            Assert.Contains("_shelfThumbnailLoader?.Dispose();", source, StringComparison.Ordinal);
            Assert.Contains("TrayIcon?.Dispose();", source, StringComparison.Ordinal);
            Assert.Contains("_jsonStore?.Dispose();", source, StringComparison.Ordinal);
        }
    }
}
