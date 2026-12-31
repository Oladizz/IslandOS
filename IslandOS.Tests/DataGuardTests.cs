using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using IslandOS.UI;
using Xunit;

namespace IslandOS.Tests
{
    public sealed class DataGuardTests
    {
        private static string GetRepoRoot()
        {
            string dir = AppContext.BaseDirectory;
            while (!string.IsNullOrEmpty(dir))
            {
                if (Directory.Exists(Path.Combine(dir, "IslandOS.UI")))
                {
                    return dir;
                }
                dir = Directory.GetParent(dir)?.FullName;
            }
            throw new DirectoryNotFoundException("Could not locate repository root containing IslandOS.UI.");
        }

        private sealed class SingleByteReadStream : Stream
        {
            private readonly MemoryStream _inner;

            public SingleByteReadStream(byte[] data)
            {
                _inner = new MemoryStream(data, writable: false);
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => _inner.Length;
            public override long Position
            {
                get => _inner.Position;
                set => throw new NotSupportedException();
            }

            public override void Flush() => throw new NotSupportedException();
            public override int Read(byte[] buffer, int offset, int count)
                => _inner.Read(buffer, offset, Math.Min(1, count));
            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
                => _inner.ReadAsync(buffer, offset, Math.Min(1, count), cancellationToken);
            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
                => _inner.ReadAsync(buffer.Slice(0, Math.Min(1, buffer.Length)), cancellationToken);
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        [Theory]
        [InlineData(@"C:\Program Files\Google\Chrome\Application\chrome.exe")]
        [InlineData(@"D:\Apps\App\app.exe")]
        [InlineData(@"C:\Apps\Tool\TOOL.EXE")]
        public void IsValidWindowsExecutablePath_AcceptsValidPaths(string path)
        {
            bool valid = DataGuardAppResolver.IsValidWindowsExecutablePath(path, out string error);
            Assert.True(valid, error);
            Assert.True(string.IsNullOrEmpty(error));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("chrome.exe")]
        [InlineData(@"Apps\chrome.exe")]
        [InlineData(@".\chrome.exe")]
        [InlineData(@"C:\Program Files\..\Windows\System32\cmd.exe")]
        [InlineData(@"C:\Apps\..\app.exe")]
        [InlineData(@"C:\Apps\app.dll")]
        [InlineData(@"C:\Apps\app.txt")]
        [InlineData(@"C:\Apps\app.exe.bak")]
        [InlineData("C:\\Apps\\app\0.exe")]
        [InlineData("C:\\Apps\\app\r\n.exe")]
        [InlineData("C:\\Apps\\app\t.exe")]
        [InlineData("https://example.com/app.exe")]
        [InlineData("file:///C:/Apps/app.exe")]
        [InlineData(@"\\?\C:\Apps\app.exe")]
        public void IsValidWindowsExecutablePath_RejectsInvalidPaths(string path)
        {
            bool valid = DataGuardAppResolver.IsValidWindowsExecutablePath(path, out string error);
            Assert.False(valid);
            Assert.False(string.IsNullOrWhiteSpace(error));
        }

        [Theory]
        [InlineData("uninstall.exe")]
        [InlineData("unins000.exe")]
        [InlineData("setup.exe")]
        [InlineData("GoogleUpdate.exe")]
        [InlineData("MicrosoftEdgeUpdate.exe")]
        [InlineData("Update.exe")]
        [InlineData("updater.exe")]
        [InlineData("crashpad_handler.exe")]
        [InlineData("createdump.exe")]
        public void IsExcludedHelperFileName_ExcludesNoiseBinaries(string fileName)
        {
            Assert.True(DataGuardAppResolver.IsExcludedHelperFileName(fileName));
        }

        [Theory]
        [InlineData("chrome.exe")]
        [InlineData("chrome_proxy.exe")]
        [InlineData("notification_helper.exe")]
        [InlineData("msedge.exe")]
        [InlineData("msedgewebview2.exe")]
        [InlineData("Discord.exe")]
        [InlineData("Code.exe")]
        public void IsExcludedHelperFileName_AllowsAppAndCompanionHelpers(string fileName)
        {
            Assert.False(DataGuardAppResolver.IsExcludedHelperFileName(fileName));
        }

        [Fact]
        public void ExpandExecutableBundle_ChromeIncludesCompanionsAndExcludesUpdatersAndCrashHandlers()
        {
            const string chromeDir = @"C:\Program Files\Google\Chrome\Application";
            string primary = $@"{chromeDir}\chrome.exe";
            string[] mockFiles =
            {
                primary,
                $@"{chromeDir}\chrome_proxy.exe",
                $@"{chromeDir}\notification_helper.exe",
                $@"{chromeDir}\uninstall.exe",
                $@"{chromeDir}\setup.exe",
                $@"{chromeDir}\GoogleUpdate.exe",
                $@"{chromeDir}\crashpad_handler.exe"
            };

            List<string> bundle = DataGuardAppResolver.ExpandExecutableBundle(
                primary,
                checkFileSystem: false,
                enumerateExeFiles: dir => string.Equals(dir, chromeDir, StringComparison.OrdinalIgnoreCase)
                    ? mockFiles
                    : Array.Empty<string>());

            Assert.Contains(primary, bundle);
            Assert.Contains($@"{chromeDir}\chrome_proxy.exe", bundle);
            Assert.Contains($@"{chromeDir}\notification_helper.exe", bundle);
            Assert.DoesNotContain(bundle, p => p.EndsWith("uninstall.exe", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(bundle, p => p.EndsWith("setup.exe", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(bundle, p => p.EndsWith("GoogleUpdate.exe", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(bundle, p => p.EndsWith("crashpad_handler.exe", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public void ExpandExecutableBundle_DiscordIncludesDiscordAndExcludesUpdateExe()
        {
            const string discordDir = @"C:\Users\Test\AppData\Local\Discord\app-1.0.9";
            string primary = $@"{discordDir}\Discord.exe";
            string[] mockFiles =
            {
                primary,
                $@"{discordDir}\Update.exe"
            };

            List<string> bundle = DataGuardAppResolver.ExpandExecutableBundle(
                primary,
                checkFileSystem: false,
                enumerateExeFiles: _ => mockFiles);

            Assert.Single(bundle);
            Assert.Equal(primary, bundle[0]);
            Assert.DoesNotContain(bundle, p => p.EndsWith("Update.exe", StringComparison.OrdinalIgnoreCase));
        }

        [Theory]
        [InlineData(@"C:\Windows\System32\curl.exe")]
        [InlineData(@"C:\Windows\SysWOW64\cmd.exe")]
        [InlineData(@"C:\Windows\notepad.exe")]
        [InlineData(@"C:\Program Files\tool.exe")]
        [InlineData(@"C:\Program Files (x86)\tool.exe")]
        [InlineData(@"C:\tool.exe")]
        public void ExpandExecutableBundle_ProtectedDirectoriesDoNotExpandSiblings(string primary)
        {
            bool enumeratorCalled = false;
            string dir = primary.Substring(0, primary.LastIndexOf('\\'));
            string[] mockSiblings =
            {
                primary,
                $@"{dir}\other_app.exe",
                $@"{dir}\helper.exe"
            };

            List<string> bundle = DataGuardAppResolver.ExpandExecutableBundle(
                primary,
                checkFileSystem: false,
                enumerateExeFiles: _ =>
                {
                    enumeratorCalled = true;
                    return mockSiblings;
                });

            Assert.Single(bundle);
            Assert.Equal(primary, bundle[0]);
            Assert.False(enumeratorCalled);
        }

        [Theory]
        [InlineData(@"C:\Program Files\Google\Chrome\Application\chrome.exe", "Google Chrome")]
        [InlineData(@"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe", "Microsoft Edge")]
        [InlineData(@"C:\Program Files\Mozilla Firefox\firefox.exe", "Mozilla Firefox")]
        [InlineData(@"C:\Users\Test\AppData\Local\Programs\Microsoft VS Code\Code.exe", "Visual Studio Code")]
        [InlineData(@"C:\Users\Test\AppData\Local\Discord\app-1.0.9\Discord.exe", "Discord")]
        [InlineData(@"C:\Users\Test\AppData\Roaming\Spotify\Spotify.exe", "Spotify")]
        [InlineData(@"C:\Users\Test\AppData\Roaming\Telegram Desktop\Telegram.exe", "Telegram")]
        [InlineData(@"C:\Users\Test\AppData\Local\WhatsApp\WhatsApp.exe", "WhatsApp")]
        [InlineData(@"C:\Users\Test\AppData\Roaming\Zoom\bin\Zoom.exe", "Zoom")]
        public void GetFriendlyAppName_MapsKnownApps(string exePath, string expectedName)
        {
            Assert.Equal(expectedName, DataGuardAppResolver.GetFriendlyAppName(exePath));
        }

        [Fact]
        public void GetFriendlyAppName_FallsBackToDescriptionThenCleanedFilename()
        {
            Assert.Equal(
                "My Custom Tool",
                DataGuardAppResolver.GetFriendlyAppName(@"C:\Apps\customtool.exe", "My Custom Tool"));

            string fromFileName = DataGuardAppResolver.GetFriendlyAppName(@"C:\Apps\my_custom-app.exe", null);
            Assert.False(string.IsNullOrWhiteSpace(fromFileName));
            Assert.DoesNotContain(".exe", fromFileName, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("custom", fromFileName, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void BuildAppList_GroupsProcessesMergesSavedFiltersNoiseSortsAndSetsHelperCount()
        {
            const string chromeDir = @"C:\Program Files\Google\Chrome\Application";
            const string chromeExe = chromeDir + @"\chrome.exe";
            const string vscodeExe = @"C:\Users\Test\AppData\Local\Programs\Microsoft VS Code\Code.exe";
            const string savedOnlyExe = @"D:\Apps\Alpha\alpha.exe";
            const string allowedRunningExe = @"D:\Apps\Zebra\zebra.exe";

            var savedApps = new List<DataGuardSavedApp>
            {
                new DataGuardSavedApp
                {
                    DisplayName = "Zebra",
                    ExecutablePath = allowedRunningExe,
                    IsAllowed = true,
                    IsUserAdded = false
                },
                new DataGuardSavedApp
                {
                    DisplayName = "Alpha",
                    ExecutablePath = savedOnlyExe,
                    IsAllowed = true,
                    IsUserAdded = true
                }
            };

            var runningProcesses = new List<RunningAppProcessInfo>
            {
                new RunningAppProcessInfo { ProcessId = 100, ProcessName = "chrome", ExecutablePath = chromeExe, FileDescription = "Google Chrome" },
                new RunningAppProcessInfo { ProcessId = 101, ProcessName = "chrome", ExecutablePath = chromeExe.ToUpperInvariant(), FileDescription = "Google Chrome" },
                new RunningAppProcessInfo { ProcessId = 102, ProcessName = "chrome", ExecutablePath = chromeExe, FileDescription = "Google Chrome" },
                new RunningAppProcessInfo { ProcessId = 200, ProcessName = "Code", ExecutablePath = vscodeExe, FileDescription = "Visual Studio Code" },
                new RunningAppProcessInfo { ProcessId = 300, ProcessName = "zebra", ExecutablePath = allowedRunningExe, FileDescription = "Zebra" },
                new RunningAppProcessInfo { ProcessId = 400, ProcessName = "svchost", ExecutablePath = @"C:\Windows\System32\svchost.exe", FileDescription = "Host Process" },
                new RunningAppProcessInfo { ProcessId = 401, ProcessName = "TiWorker", ExecutablePath = @"C:\Windows\WinSxS\TiWorker.exe", FileDescription = "Windows Modules Installer Worker" },
                new RunningAppProcessInfo { ProcessId = 402, ProcessName = "UsoClient", ExecutablePath = @"C:\Windows\System32\UsoClient.exe", FileDescription = "UsoClient" },
                new RunningAppProcessInfo { ProcessId = 4, ProcessName = "System", ExecutablePath = "", FileDescription = "" },
                new RunningAppProcessInfo { ProcessId = 0, ProcessName = "Idle", ExecutablePath = "", FileDescription = "" }
            };

            List<DataGuardAppEntry> entries = DataGuardAppResolver.BuildAppList(
                savedApps,
                runningProcesses,
                dir => string.Equals(dir, chromeDir, StringComparison.OrdinalIgnoreCase)
                    ? new[]
                    {
                        chromeExe,
                        chromeDir + @"\chrome_proxy.exe",
                        chromeDir + @"\notification_helper.exe",
                        chromeDir + @"\GoogleUpdate.exe"
                    }
                    : Array.Empty<string>());

            // Noise filtered out, 3 chrome processes grouped into 1 row.
            Assert.Equal(4, entries.Count);
            Assert.Equal(1, entries.Count(e => e.DisplayName == "Google Chrome"));

            // Sort order: allowed first (running before saved-only, then alphabetical), then running (alphabetical).
            Assert.Equal("Zebra", entries[0].DisplayName);
            Assert.True(entries[0].IsAllowed);
            Assert.True(entries[0].IsRunning);

            Assert.Equal("Alpha", entries[1].DisplayName);
            Assert.True(entries[1].IsAllowed);
            Assert.False(entries[1].IsRunning);
            Assert.True(entries[1].IsUserAdded);

            Assert.Equal("Google Chrome", entries[2].DisplayName);
            Assert.False(entries[2].IsAllowed);
            Assert.True(entries[2].IsRunning);
            Assert.Equal(2, entries[2].HelperCount);
            Assert.Equal(3, entries[2].ResolvedExecutablePaths.Count);

            Assert.Equal("Visual Studio Code", entries[3].DisplayName);
            Assert.False(entries[3].IsAllowed);
            Assert.True(entries[3].IsRunning);
            Assert.Equal(0, entries[3].HelperCount);
        }

        [Fact]
        public void CollectAllowedExecutablePaths_ReturnsDeduplicatedAllowedUnionAndRespectsCap()
        {
            var entries = new List<DataGuardAppEntry>
            {
                new DataGuardAppEntry
                {
                    DisplayName = "Chrome",
                    ExecutablePath = @"C:\Program Files\Google\Chrome\Application\chrome.exe",
                    IsAllowed = true,
                    ResolvedExecutablePaths = new List<string>
                    {
                        @"C:\Program Files\Google\Chrome\Application\chrome.exe",
                        @"C:\Program Files\Google\Chrome\Application\chrome_proxy.exe",
                        @"c:\program files\google\chrome\application\CHROME_PROXY.EXE"
                    }
                },
                new DataGuardAppEntry
                {
                    DisplayName = "BlockedApp",
                    ExecutablePath = @"D:\Apps\Blocked\blocked.exe",
                    IsAllowed = false,
                    ResolvedExecutablePaths = new List<string>
                    {
                        @"D:\Apps\Blocked\blocked.exe",
                        @"D:\Apps\Blocked\helper.exe"
                    }
                }
            };

            List<string> allowed = DataGuardAppResolver.CollectAllowedExecutablePaths(entries);
            Assert.Equal(2, allowed.Count);
            Assert.Contains(allowed, p => p.EndsWith("chrome.exe", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(allowed, p => p.EndsWith("chrome_proxy.exe", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(allowed, p => p.EndsWith("blocked.exe", StringComparison.OrdinalIgnoreCase));

            // Verify cap at DataGuardPipeProtocol.MaxAllowedExecutables.
            var manyPaths = Enumerable.Range(0, DataGuardPipeProtocol.MaxAllowedExecutables + 50)
                .Select(i => $@"D:\Apps\Bulk\app_{i}.exe")
                .ToList();
            var bulkEntry = new DataGuardAppEntry
            {
                DisplayName = "Bulk",
                ExecutablePath = manyPaths[0],
                IsAllowed = true,
                ResolvedExecutablePaths = manyPaths
            };

            List<string> capped = DataGuardAppResolver.CollectAllowedExecutablePaths(new[] { bulkEntry });
            Assert.Equal(DataGuardPipeProtocol.MaxAllowedExecutables, capped.Count);
        }

        [Fact]
        public void PipeProtocol_GeneratePipeName_UsesPrefixAndProducesUniqueNames()
        {
            string name1 = DataGuardPipeProtocol.GeneratePipeName();
            string name2 = DataGuardPipeProtocol.GeneratePipeName();

            Assert.StartsWith("IslandOS.DataGuard.", name1, StringComparison.Ordinal);
            Assert.StartsWith("IslandOS.DataGuard.", name2, StringComparison.Ordinal);
            Assert.NotEqual(name1, name2);
            Assert.Equal("--data-guard-helper", DataGuardPipeProtocol.HelperFlag);
        }

        [Fact]
        public async Task PipeProtocol_RoundTripCommandAndResponse_HandlesPartialReads()
        {
            var command = new DataGuardCommand
            {
                Command = "sync",
                AllowEssentials = true,
                AllowedExecutablePaths = new List<string>
                {
                    @"C:\Program Files\Google\Chrome\Application\chrome.exe",
                    @"C:\Program Files\Google\Chrome\Application\chrome_proxy.exe"
                }
            };

            using var cmdBuffer = new MemoryStream();
            await DataGuardPipeProtocol.WriteMessageAsync(cmdBuffer, command);

            using var cmdReadStream = new SingleByteReadStream(cmdBuffer.ToArray());
            DataGuardCommand decodedCmd = await DataGuardPipeProtocol.ReadMessageAsync<DataGuardCommand>(cmdReadStream);

            Assert.NotNull(decodedCmd);
            Assert.Equal("sync", decodedCmd.Command);
            Assert.True(decodedCmd.AllowEssentials);
            Assert.Equal(command.AllowedExecutablePaths, decodedCmd.AllowedExecutablePaths);

            var response = new DataGuardResponse
            {
                Ok = true,
                Error = "",
                IsActive = true,
                AppliedRuleCount = 18,
                AllowedExecutableCount = 2,
                SkippedPaths = new List<string> { @"D:\Missing\old.exe" }
            };

            using var respBuffer = new MemoryStream();
            await DataGuardPipeProtocol.WriteMessageAsync(respBuffer, response);

            using var respReadStream = new SingleByteReadStream(respBuffer.ToArray());
            DataGuardResponse decodedResp = await DataGuardPipeProtocol.ReadMessageAsync<DataGuardResponse>(respReadStream);

            Assert.NotNull(decodedResp);
            Assert.True(decodedResp.Ok);
            Assert.True(decodedResp.IsActive);
            Assert.Equal(18, decodedResp.AppliedRuleCount);
            Assert.Equal(2, decodedResp.AllowedExecutableCount);
            Assert.Single(decodedResp.SkippedPaths);
            Assert.Equal(@"D:\Missing\old.exe", decodedResp.SkippedPaths[0]);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(-1)]
        [InlineData(DataGuardPipeProtocol.MaxMessageBytes + 1)]
        public async Task PipeProtocol_ReadMessageAsync_RejectsInvalidLengthPrefix(int prefixLength)
        {
            byte[] header = BitConverter.GetBytes(prefixLength);
            using var stream = new MemoryStream(header);
            await Assert.ThrowsAsync<InvalidDataException>(
                () => DataGuardPipeProtocol.ReadMessageAsync<DataGuardCommand>(stream));
        }

        [Fact]
        public void PipeProtocol_ValidateRequest_EnforcesCommandsAndExecutablePaths()
        {
            Assert.True(DataGuardPipeProtocol.ValidateRequest(new DataGuardCommand { Command = "status" }).IsValid);
            Assert.True(DataGuardPipeProtocol.ValidateRequest(new DataGuardCommand { Command = "stop" }).IsValid);
            Assert.True(DataGuardPipeProtocol.ValidateRequest(new DataGuardCommand
            {
                Command = "sync",
                AllowedExecutablePaths = new List<string> { @"C:\Apps\app.exe" }
            }).IsValid);

            Assert.False(DataGuardPipeProtocol.ValidateRequest(null).IsValid);
            Assert.False(DataGuardPipeProtocol.ValidateRequest(new DataGuardCommand { Command = "" }).IsValid);
            Assert.False(DataGuardPipeProtocol.ValidateRequest(new DataGuardCommand { Command = "delete" }).IsValid);
            Assert.False(DataGuardPipeProtocol.ValidateRequest(new DataGuardCommand
            {
                Command = "sync",
                AllowedExecutablePaths = null
            }).IsValid);
            Assert.False(DataGuardPipeProtocol.ValidateRequest(new DataGuardCommand
            {
                Command = "sync",
                AllowedExecutablePaths = new List<string> { @"..\evil.exe" }
            }).IsValid);
            Assert.False(DataGuardPipeProtocol.ValidateRequest(new DataGuardCommand
            {
                Command = "sync",
                AllowedExecutablePaths = Enumerable.Range(0, DataGuardPipeProtocol.MaxAllowedExecutables + 1)
                    .Select(i => $@"D:\Apps\a_{i}.exe")
                    .ToList()
            }).IsValid);
        }

        [Fact]
        public void Store_RoundTripAndFallbacksAndDeduplication()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "islandos-dataguard-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            string storePath = Path.Combine(tempDir, "dataguard.json");

            try
            {
                var store = new DataGuardStore(storePath);

                // Missing file returns empty settings.
                DataGuardSettings missing = store.Load();
                Assert.NotNull(missing);
                Assert.Empty(missing.AllowedApps);

                // Round-trip save/load.
                var toSave = new DataGuardSettings
                {
                    AutoAllowEssentials = true,
                    AllowedApps = new List<DataGuardSavedApp>
                    {
                        new DataGuardSavedApp
                        {
                            DisplayName = "Google Chrome",
                            ExecutablePath = @"C:\Program Files\Google\Chrome\Application\chrome.exe",
                            IsAllowed = true,
                            IsUserAdded = false
                        }
                    }
                };
                store.Save(toSave);
                Assert.True(File.Exists(storePath));

                DataGuardSettings loaded = store.Load();
                Assert.True(loaded.AutoAllowEssentials);
                Assert.Single(loaded.AllowedApps);
                Assert.Equal("Google Chrome", loaded.AllowedApps[0].DisplayName);
                Assert.True(loaded.AllowedApps[0].IsAllowed);

                // Corrupt JSON falls back cleanly to empty settings.
                File.WriteAllText(storePath, "{not valid json!!!");
                DataGuardSettings corrupt = store.Load();
                Assert.NotNull(corrupt);
                Assert.Empty(corrupt.AllowedApps);

                // Case-insensitive deduplication.
                List<DataGuardSavedApp> deduped = DataGuardStore.Deduplicate(new[]
                {
                    new DataGuardSavedApp
                    {
                        DisplayName = "Chrome",
                        ExecutablePath = @"C:\Program Files\Google\Chrome\Application\chrome.exe",
                        IsAllowed = true
                    },
                    new DataGuardSavedApp
                    {
                        DisplayName = "Chrome Duplicate",
                        ExecutablePath = @"c:/program files/google/chrome/application/CHROME.EXE",
                        IsAllowed = true
                    }
                });
                Assert.Single(deduped);
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
        }

        [Fact]
        public void DataGuard_IsWiredInProgramAndMainWindow()
        {
            string root = GetRepoRoot();
            string programCs = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "Program.cs"));
            string mainWindowXaml = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "MainWindow.xaml"));
            string mainWindowCs = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "MainWindow.xaml.cs"));

            int helperCheckIndex = programCs.IndexOf("DataGuardPipeProtocol.HelperFlag", StringComparison.Ordinal);
            if (helperCheckIndex < 0)
            {
                helperCheckIndex = programCs.IndexOf("--data-guard-helper", StringComparison.Ordinal);
            }
            int appStartIndex = programCs.IndexOf("Application.Start", StringComparison.Ordinal);

            Assert.True(helperCheckIndex >= 0, "Program.cs must check for --data-guard-helper / DataGuardPipeProtocol.HelperFlag.");
            Assert.True(appStartIndex > helperCheckIndex, "Helper flag check in Program.cs must run before Application.Start.");
            Assert.Contains("DataGuardHelperHost.RunAsync", programCs);

            Assert.Contains("DataGuardTab", mainWindowXaml);
            Assert.Contains("DataGuardPanel", mainWindowXaml);
            Assert.Contains("CollapsedDataGuardIndicator", mainWindowXaml);

            Assert.Contains("DataGuardController", mainWindowCs);
            Assert.Contains("DataGuardTab", mainWindowCs);
            Assert.Contains("DataGuardPanel", mainWindowCs);
            Assert.Contains("CollapsedDataGuardIndicator", mainWindowCs);
            Assert.True(
                Regex.IsMatch(mainWindowCs, @"_dataGuardController\??\.Dispose\(\)"),
                "MainWindow.xaml.cs must dispose _dataGuardController.");
        }

        [Fact]
        public void BuildAppList_IncludesIslandOsProcessSoUserCanAllowIt()
        {
            const string islandExe = @"C:\Program Files\IslandOS\IslandOS.exe";
            var runningProcesses = new List<RunningAppProcessInfo>
            {
                new RunningAppProcessInfo
                {
                    ProcessId = 777,
                    ProcessName = "IslandOS",
                    ExecutablePath = islandExe,
                    FileDescription = "IslandOS"
                }
            };

            List<DataGuardAppEntry> entries = DataGuardAppResolver.BuildAppList(
                Array.Empty<DataGuardSavedApp>(),
                runningProcesses,
                _ => Array.Empty<string>());

            DataGuardAppEntry islandEntry = Assert.Single(entries);
            Assert.Equal("IslandOS", islandEntry.DisplayName);
            Assert.Equal(islandExe, islandEntry.ExecutablePath);
            Assert.True(islandEntry.IsRunning);
            Assert.False(islandEntry.IsAllowed);
            Assert.Equal("IslandOS", DataGuardAppResolver.GetFriendlyAppName(islandExe));
        }
    }
}

