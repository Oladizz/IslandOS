using System;
using System.IO;
using Xunit;

namespace IslandOS.UI.Tests
{
    public class ExecutablePathResolverTests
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
        public void TryResolveSystemExecutable_ReturnsAbsolutePath_WhenBinaryExistsInSystemDirectory()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), "islandos-sysdir-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempRoot);
            try
            {
                string expected = Path.Combine(tempRoot, "taskmgr.exe");
                File.WriteAllText(expected, "stub");

                bool ok = ExecutablePathResolver.TryResolveSystemExecutable(
                    tempRoot,
                    "taskmgr.exe",
                    File.Exists,
                    out string resolved);

                Assert.True(ok);
                Assert.Equal(Path.GetFullPath(expected), resolved);
                Assert.True(Path.IsPathFullyQualified(resolved));
            }
            finally
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }

        [Fact]
        public void TryResolveSystemExecutable_ReturnsFalse_WhenBinaryDoesNotExist()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), "islandos-sysdir-missing-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempRoot);
            try
            {
                bool ok = ExecutablePathResolver.TryResolveSystemExecutable(
                    tempRoot,
                    "taskmgr.exe",
                    File.Exists,
                    out string resolved);

                Assert.False(ok);
                Assert.Null(resolved);
            }
            finally
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData(".")]
        [InlineData("System32")]
        [InlineData("./System32")]
        [InlineData(@"\\attacker\share\System32")]
        [InlineData("//attacker/share/System32")]
        public void TryResolveSystemExecutable_RejectsRelativeBlankOrUncSystemDirectory(string systemDir)
        {
            bool ok = ExecutablePathResolver.TryResolveSystemExecutable(
                systemDir,
                "taskmgr.exe",
                _ => true,
                out string resolved);

            Assert.False(ok);
            Assert.Null(resolved);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData(@"..\taskmgr.exe")]
        [InlineData("../taskmgr.exe")]
        [InlineData(@"sub\taskmgr.exe")]
        [InlineData("sub/taskmgr.exe")]
        public void TryResolveSystemExecutable_RejectsTraversalOrNestedExecutableName(string executableName)
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), "islandos-sysdir-trav-" + Guid.NewGuid().ToString("N"));

            bool ok = ExecutablePathResolver.TryResolveSystemExecutable(
                tempRoot,
                executableName,
                _ => true,
                out string resolved);

            Assert.False(ok);
            Assert.Null(resolved);
        }

        [Fact]
        public void TryResolveVlcPath_PrefersProgramFilesInstallOverX86AndRegistry()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), "islandos-vlc-" + Guid.NewGuid().ToString("N"));
            string pf64 = Path.Combine(tempRoot, "ProgramFiles");
            string pf86 = Path.Combine(tempRoot, "ProgramFilesX86");
            string regDir = Path.Combine(tempRoot, "CustomVlc");

            string pf64Vlc = Path.Combine(pf64, "VideoLAN", "VLC", "vlc.exe");
            string pf86Vlc = Path.Combine(pf86, "VideoLAN", "VLC", "vlc.exe");
            string regVlc = Path.Combine(regDir, "vlc.exe");

            Directory.CreateDirectory(Path.GetDirectoryName(pf64Vlc)!);
            Directory.CreateDirectory(Path.GetDirectoryName(pf86Vlc)!);
            Directory.CreateDirectory(regDir);
            File.WriteAllText(pf64Vlc, "stub64");
            File.WriteAllText(pf86Vlc, "stub86");
            File.WriteAllText(regVlc, "stubReg");

            try
            {
                bool ok = ExecutablePathResolver.TryResolveVlcPath(
                    new[] { pf64, pf86 },
                    new[] { regVlc },
                    File.Exists,
                    out string resolved);

                Assert.True(ok);
                Assert.Equal(Path.GetFullPath(pf64Vlc), resolved);
            }
            finally
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }

        [Fact]
        public void TryResolveVlcPath_FallsBackToProgramFilesX86_When64BitInstallMissing()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), "islandos-vlc86-" + Guid.NewGuid().ToString("N"));
            string pf64 = Path.Combine(tempRoot, "ProgramFiles");
            string pf86 = Path.Combine(tempRoot, "ProgramFilesX86");
            string pf86Vlc = Path.Combine(pf86, "VideoLAN", "VLC", "vlc.exe");

            Directory.CreateDirectory(pf64);
            Directory.CreateDirectory(Path.GetDirectoryName(pf86Vlc)!);
            File.WriteAllText(pf86Vlc, "stub86");

            try
            {
                bool ok = ExecutablePathResolver.TryResolveVlcPath(
                    new[] { pf64, pf86 },
                    Array.Empty<string>(),
                    File.Exists,
                    out string resolved);

                Assert.True(ok);
                Assert.Equal(Path.GetFullPath(pf86Vlc), resolved);
            }
            finally
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }

        [Fact]
        public void TryResolveVlcPath_FallsBackToRegistryInstallDirAndQuotedExecutablePath()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), "islandos-vlcreg-" + Guid.NewGuid().ToString("N"));
            string regDir = Path.Combine(tempRoot, "VLC");
            string regVlc = Path.Combine(regDir, "vlc.exe");

            Directory.CreateDirectory(regDir);
            File.WriteAllText(regVlc, "stubReg");

            try
            {
                bool okFromDir = ExecutablePathResolver.TryResolveVlcPath(
                    new[] { Path.Combine(tempRoot, "MissingPF") },
                    new[] { regDir },
                    File.Exists,
                    out string resolvedFromDir);

                Assert.True(okFromDir);
                Assert.Equal(Path.GetFullPath(regVlc), resolvedFromDir);

                bool okFromQuotedExe = ExecutablePathResolver.TryResolveVlcPath(
                    Array.Empty<string>(),
                    new[] { $"\"{regVlc}\"" },
                    File.Exists,
                    out string resolvedFromQuotedExe);

                Assert.True(okFromQuotedExe);
                Assert.Equal(Path.GetFullPath(regVlc), resolvedFromQuotedExe);
            }
            finally
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }

        [Theory]
        [InlineData("vlc.exe")]
        [InlineData("./vlc.exe")]
        [InlineData("../vlc.exe")]
        [InlineData(@"VideoLAN\VLC\vlc.exe")]
        [InlineData(@"\\attacker\share\vlc.exe")]
        [InlineData("//attacker/share/vlc.exe")]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData(null)]
        public void TryResolveVlcPath_RejectsRelativeBlankAndUncCandidates(string untrustedCandidate)
        {
            bool ok = ExecutablePathResolver.TryResolveVlcPath(
                new[] { untrustedCandidate },
                new[] { untrustedCandidate },
                _ => true,
                out string resolved);

            Assert.False(ok);
            Assert.Null(resolved);
        }

        [Fact]
        public void TryResolveVlcPath_RejectsNonVlcBinaryFromRegistry_AndReturnsFalseWhenNotInstalled()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), "islandos-vlcmissing-" + Guid.NewGuid().ToString("N"));
            string plantedExe = Path.Combine(tempRoot, "evil.exe");
            Directory.CreateDirectory(tempRoot);
            File.WriteAllText(plantedExe, "stub");

            try
            {
                // Registry points to evil.exe instead of vlc.exe; treating it as a directory looks for evil.exe/vlc.exe which does not exist.
                bool ok = ExecutablePathResolver.TryResolveVlcPath(
                    new[] { Path.Combine(tempRoot, "MissingPF") },
                    new[] { plantedExe },
                    File.Exists,
                    out string resolved);

                Assert.False(ok);
                Assert.Null(resolved);
            }
            finally
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }

        [Fact]
        public void MainWindow_ResolvesAbsolutePathsForTaskManagerAndVlc()
        {
            string source = File.ReadAllText(Path.Combine(LocateUiDirectory(), "MainWindow.xaml.cs"));

            Assert.DoesNotContain("ProcessLauncher.TryStartShell(\"taskmgr.exe\")", source, StringComparison.Ordinal);
            Assert.DoesNotContain("ProcessLauncher.TryStartShell(\"vlc.exe\")", source, StringComparison.Ordinal);
            Assert.Contains("ExecutablePathResolver.TryResolveTaskManagerPath(out string taskMgrPath)", source, StringComparison.Ordinal);
            Assert.Contains("ExecutablePathResolver.TryResolveVlcPath(out string vlcPath)", source, StringComparison.Ordinal);
            Assert.Contains("FileName = vlcPath,", source, StringComparison.Ordinal);
            Assert.Contains("UseShellExecute = false", source, StringComparison.Ordinal);
        }
    }
}
