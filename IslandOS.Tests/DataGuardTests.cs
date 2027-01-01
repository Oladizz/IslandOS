using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using IslandOS.UI;
using Xunit;

namespace IslandOS.Tests
{
    public sealed class DataGuardTests
    {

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
        [InlineData(@"C:\Users\TestUser\Downloads\app.exe")]
        [InlineData(@"C:\Users\TestUser\Downloads\extract\app.exe")]
        [InlineData(@"C:\Users\TestUser\Downloads\nested\deep\app.exe")]
        [InlineData(@"C:\Users\TestUser\Desktop\app.exe")]
        [InlineData(@"C:\Users\TestUser\Desktop\MyFolder\app.exe")]
        [InlineData(@"C:\Users\TestUser\Documents\app.exe")]
        [InlineData(@"C:\Users\TestUser\Documents\Projects\Tool\app.exe")]
        [InlineData(@"C:\Users\TestUser\Temp\app.exe")]
        [InlineData(@"C:\Users\TestUser\Temp\staging\app.exe")]
        [InlineData(@"C:\Users\TestUser\AppData\app.exe")]
        [InlineData(@"C:\Users\TestUser\AppData\Local\app.exe")]
        [InlineData(@"C:\Users\TestUser\AppData\Roaming\app.exe")]
        [InlineData(@"C:\Users\TestUser\AppData\LocalLow\app.exe")]
        [InlineData(@"C:\Users\TestUser\AppData\Local\Temp\app.exe")]
        [InlineData(@"C:\Users\TestUser\AppData\Local\Temp\extract\app.exe")]
        [InlineData(@"C:\Users\TestUser\AppData\Local\Temp\a\b\c\app.exe")]
        [InlineData(@"C:\Temp\app.exe")]
        [InlineData(@"C:\Temp\extract\app.exe")]
        [InlineData(@"C:\Tmp\nested\app.exe")]
        [InlineData(@"C:\Downloads\extract\app.exe")]
        [InlineData(@"C:\Desktop\extract\app.exe")]
        [InlineData(@"D:\Temp\extract\app.exe")]
        public void ExpandExecutableBundle_UnsafeSubdirectoriesDoNotExpandSiblings(string primary)
        {
            bool enumeratorCalled = false;
            string dir = primary.Substring(0, primary.LastIndexOf('\\'));
            string[] mockSiblings =
            {
                primary,
                $@"{dir}\unrelated_sibling.exe",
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
        [InlineData(@"C:\Users\TestUser\Downloads\extract")]
        [InlineData(@"C:\Users\TestUser\Desktop\extract")]
        [InlineData(@"C:\Users\TestUser\Documents\extract")]
        [InlineData(@"C:\Users\TestUser\Temp\extract")]
        [InlineData(@"C:\Users\TestUser\AppData\Local\Temp\extract")]
        [InlineData(@"C:\Temp\extract")]
        public void CollectAllowedExecutablePaths_ExcludesSiblingsInUnsafeSubdirectories(string dir)
        {
            string primary = dir + @"\app.exe";
            string sibling = dir + @"\unrelated_sibling.exe";
            var saved = new[] { new DataGuardSavedApp { ExecutablePath = primary, IsAllowed = true } };

            List<DataGuardAppEntry> entries = DataGuardAppResolver.BuildAppList(
                saved,
                Array.Empty<RunningAppProcessInfo>(),
                _ => new[] { primary, sibling });

            List<string> allowed = DataGuardAppResolver.CollectAllowedExecutablePaths(entries);

            Assert.Single(allowed);
            Assert.Equal(primary, allowed[0]);
            Assert.DoesNotContain(allowed, p => p.EndsWith("unrelated_sibling.exe", StringComparison.OrdinalIgnoreCase));
        }

        [Theory]
        [InlineData(@"C:\Program Files\MyApp\app.exe")]
        [InlineData(@"C:\Program Files (x86)\MyApp\app.exe")]
        [InlineData(@"C:\Users\TestUser\AppData\Local\MyApp\app.exe")]
        [InlineData(@"C:\Users\TestUser\AppData\Roaming\MyApp\app.exe")]
        [InlineData(@"C:\Users\TestUser\DownloadsBackup\app.exe")]
        [InlineData(@"C:\Users\TestUser\DesktopApps\app.exe")]
        [InlineData(@"C:\Users\TestUser\AppData\Local\TemporaryApp\app.exe")]
        [InlineData(@"C:\TempApp\app.exe")]
        [InlineData(@"D:\Apps\MyApp\app.exe")]
        public void ExpandExecutableBundle_SafeInstallAndNonMatchingPrefixDirectoriesStillExpandCompanions(string primary)
        {
            string dir = primary.Substring(0, primary.LastIndexOf('\\'));
            string helper = $@"{dir}\companion_helper.exe";

            List<string> bundle = DataGuardAppResolver.ExpandExecutableBundle(
                primary,
                checkFileSystem: false,
                enumerateExeFiles: _ => new[] { primary, helper });

            Assert.Equal(2, bundle.Count);
            Assert.Contains(primary, bundle);
            Assert.Contains(helper, bundle);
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
            // Startup routing dispatches --data-guard-helper before Application.Start.
            Assert.Equal("--data-guard-helper", DataGuardPipeProtocol.HelperFlag);
            var helperDispatch = AppLaunchPolicy.ResolveStartupRoute(new[] { DataGuardPipeProtocol.HelperFlag, "--pipe", "test" });
            Assert.Equal(StartupRouteKind.DataGuardHelper, helperDispatch.Route);

            var normalDispatch = AppLaunchPolicy.ResolveStartupRoute(new[] { "--startup" });
            Assert.Equal(StartupRouteKind.NormalUi, normalDispatch.Route);

            // Required Data Guard XAML elements exist.
            var mainWindowXaml = RepoTestHelper.LoadXml("IslandOS.UI", "MainWindow.xaml");
            RepoTestHelper.RequireByXName(mainWindowXaml, "DataGuardTab");
            RepoTestHelper.RequireByXName(mainWindowXaml, "DataGuardPanel");
            RepoTestHelper.RequireByXName(mainWindowXaml, "CollapsedDataGuardIndicator");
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

        private sealed class FakeWfpBackend : IDataGuardWfpBackend
        {
            private const string FakeSvchostPath = @"C:\Windows\System32\svchost.exe";

            private ulong _nextFilterId = 1;
            private readonly HashSet<ulong> _committedFilters = new HashSet<ulong>();
            private HashSet<ulong> _stagedFilters;
            private bool _inTransaction;

            public int TransactionsBegun { get; private set; }
            public int TransactionsCommitted { get; private set; }
            public int TransactionsAborted { get; private set; }
            public int FilterDeletes { get; private set; }
            public int FilterAdds { get; private set; }
            public int AppIdLookups { get; private set; }
            public int CommittedFilterCount => _committedFilters.Count;

            public bool FailDnsAppIdLookup { get; set; }
            public HashSet<string> FailingAppIdPaths { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public bool ThrowOnCommit { get; set; }
            public int? ThrowAfterAddCount { get; set; }

            public void ResetCounters()
            {
                TransactionsBegun = 0;
                TransactionsCommitted = 0;
                TransactionsAborted = 0;
                FilterDeletes = 0;
                FilterAdds = 0;
                AppIdLookups = 0;
            }

            public void BeginTransaction()
            {
                Assert.False(_inTransaction, "Nested transactions are not allowed.");
                _inTransaction = true;
                _stagedFilters = new HashSet<ulong>(_committedFilters);
                TransactionsBegun++;
            }

            public void CommitTransaction()
            {
                Assert.True(_inTransaction, "Commit called outside a transaction.");
                if (ThrowOnCommit)
                {
                    throw new InvalidOperationException("Simulated FwpmTransactionCommit0 failure.");
                }

                _committedFilters.Clear();
                _committedFilters.UnionWith(_stagedFilters);
                _stagedFilters = null;
                _inTransaction = false;
                TransactionsCommitted++;
            }

            public void AbortTransaction()
            {
                Assert.True(_inTransaction, "Abort called outside a transaction.");
                _stagedFilters = null;
                _inTransaction = false;
                TransactionsAborted++;
            }

            public void DeleteFilter(ulong filterId)
            {
                Assert.True(_inTransaction, "DeleteFilter called outside a transaction.");
                FilterDeletes++;
                _stagedFilters.Remove(filterId);
            }

            public void AddEssentialBaseFilters(List<ulong> filterIds)
            {
                AddSimulatedFilters(12, filterIds);
            }

            public bool TryAddEssentialDnsFilters(List<ulong> filterIds, out string skippedPath)
            {
                AppIdLookups++;
                if (FailDnsAppIdLookup)
                {
                    skippedPath = FakeSvchostPath;
                    return false;
                }

                AddSimulatedFilters(4, filterIds);
                skippedPath = null;
                return true;
            }

            public bool TryAddAllowedAppFilters(string executablePath, List<ulong> filterIds)
            {
                AppIdLookups++;
                if (FailingAppIdPaths.Contains(executablePath))
                {
                    return false;
                }

                AddSimulatedFilters(4, filterIds);
                return true;
            }

            public void AddCatchAllBlockFilters(List<ulong> filterIds)
            {
                AddSimulatedFilters(4, filterIds);
            }

            private void AddSimulatedFilters(int count, List<ulong> filterIds)
            {
                Assert.True(_inTransaction, "AddFilter called outside a transaction.");
                for (int i = 0; i < count; i++)
                {
                    if (ThrowAfterAddCount.HasValue && FilterAdds >= ThrowAfterAddCount.Value)
                    {
                        throw new InvalidOperationException("Simulated FwpmFilterAdd0 failure.");
                    }

                    ulong id = _nextFilterId++;
                    _stagedFilters.Add(id);
                    filterIds.Add(id);
                    FilterAdds++;
                }
            }
        }

        [Fact]
        public void WfpFilterState_SingleToggleAtMaxCap_ReducesOperationsFromFullRebuildToO1()
        {
            List<string> maxPaths = Enumerable.Range(0, DataGuardPipeProtocol.MaxAllowedExecutables)
                .Select(i => $@"D:\Apps\App{i}\app_{i}.exe")
                .ToList();

            var state = new DataGuardWfpFilterState();
            var backend = new FakeWfpBackend();

            // Initial sync with 256 allowed executables + essentials + catch-all:
            // 16 essentials + (256 * 4) app filters + 4 catch-all = 1,044 filters; 257 AppId lookups.
            (int initialRules, List<string> initialSkipped) = state.ApplyDiff(backend, maxPaths, allowEssentials: true);
            Assert.Equal(1044, initialRules);
            Assert.Empty(initialSkipped);
            Assert.Equal(1044, backend.CommittedFilterCount);
            Assert.Equal(1, backend.TransactionsBegun);
            Assert.Equal(1, backend.TransactionsCommitted);
            Assert.Equal(0, backend.FilterDeletes);
            Assert.Equal(1044, backend.FilterAdds);
            Assert.Equal(257, backend.AppIdLookups);

            // Baseline full-rebuild cost at 256 executables:
            // 1,044 deletes + 1,044 adds = 2,088 filter operations and 257 AppId lookups.
            const int legacyFullRebuildFilterOps = 1044 + 1044;
            const int legacyFullRebuildAppIdLookups = 257;
            Assert.Equal(2088, legacyFullRebuildFilterOps);

            // Toggle 1 app OFF (256 -> 255): only 4 filter deletes, 0 adds, 0 AppId lookups.
            backend.ResetCounters();
            List<string> withoutLast = maxPaths.Take(DataGuardPipeProtocol.MaxAllowedExecutables - 1).ToList();
            (int afterRemoveRules, List<string> removeSkipped) = state.ApplyDiff(backend, withoutLast, allowEssentials: true);

            Assert.Equal(1040, afterRemoveRules);
            Assert.Empty(removeSkipped);
            Assert.Equal(1040, backend.CommittedFilterCount);
            Assert.Equal(1, backend.TransactionsBegun);
            Assert.Equal(1, backend.TransactionsCommitted);
            Assert.Equal(4, backend.FilterDeletes);
            Assert.Equal(0, backend.FilterAdds);
            Assert.Equal(4, backend.FilterDeletes + backend.FilterAdds);
            Assert.Equal(0, backend.AppIdLookups);
            Assert.True(backend.FilterDeletes + backend.FilterAdds < legacyFullRebuildFilterOps);

            // Toggle 1 app ON (255 -> 256): 0 deletes, 4 adds, 1 AppId lookup.
            backend.ResetCounters();
            (int afterAddRules, List<string> addSkipped) = state.ApplyDiff(backend, maxPaths, allowEssentials: true);

            Assert.Equal(1044, afterAddRules);
            Assert.Empty(addSkipped);
            Assert.Equal(1044, backend.CommittedFilterCount);
            Assert.Equal(1, backend.TransactionsBegun);
            Assert.Equal(1, backend.TransactionsCommitted);
            Assert.Equal(0, backend.FilterDeletes);
            Assert.Equal(4, backend.FilterAdds);
            Assert.Equal(4, backend.FilterDeletes + backend.FilterAdds);
            Assert.Equal(1, backend.AppIdLookups);
            Assert.True(backend.FilterDeletes + backend.FilterAdds <= 4);
            Assert.True(backend.AppIdLookups <= 1);
            Assert.True(backend.AppIdLookups < legacyFullRebuildAppIdLookups);
        }

        [Fact]
        public void WfpFilterState_ZeroOpRepeatSync_SkipsBfeTransactionCompletely()
        {
            var state = new DataGuardWfpFilterState();
            var backend = new FakeWfpBackend();

            string[] initial =
            {
                @"C:\Program Files\Google\Chrome\Application\chrome.exe",
                @"D:\Apps\Tool\tool.exe"
            };

            (int rules1, _) = state.ApplyDiff(backend, initial, allowEssentials: true);
            Assert.Equal(16 + 8 + 4, rules1);

            // Exact repeat with different casing/slashes should normalize identically and open 0 transactions.
            backend.ResetCounters();
            string[] equivalent =
            {
                @"c:/program files/google/chrome/application/CHROME.EXE",
                @"D:\Apps\Tool\TOOL.EXE"
            };

            (int rules2, List<string> skipped2) = state.ApplyDiff(backend, equivalent, allowEssentials: true);
            Assert.Equal(rules1, rules2);
            Assert.Empty(skipped2);
            Assert.Equal(0, backend.TransactionsBegun);
            Assert.Equal(0, backend.TransactionsCommitted);
            Assert.Equal(0, backend.FilterDeletes);
            Assert.Equal(0, backend.FilterAdds);
            Assert.Equal(0, backend.AppIdLookups);
        }

        [Fact]
        public void WfpFilterState_EssentialsToggleAndDnsRetry_OnlyTouchesEssentialFilters()
        {
            var state = new DataGuardWfpFilterState();
            var backend = new FakeWfpBackend { FailDnsAppIdLookup = true };

            string[] apps = { @"C:\Apps\Alpha\alpha.exe" };

            // First sync: DNS lookup fails, so 12 base essentials + 4 app + 4 catch-all = 20 filters.
            (int rules1, List<string> skipped1) = state.ApplyDiff(backend, apps, allowEssentials: true);
            Assert.Equal(20, rules1);
            Assert.Single(skipped1);
            Assert.Contains("svchost.exe", skipped1[0], StringComparison.OrdinalIgnoreCase);
            Assert.True(state.HasEssentialBaseFilters);
            Assert.False(state.HasEssentialDnsFilters);

            // Second sync: DNS becomes available -> retries ONLY DNS (4 adds, 1 AppId lookup, 0 deletes).
            backend.ResetCounters();
            backend.FailDnsAppIdLookup = false;
            (int rules2, List<string> skipped2) = state.ApplyDiff(backend, apps, allowEssentials: true);
            Assert.Equal(24, rules2);
            Assert.Empty(skipped2);
            Assert.True(state.HasEssentialDnsFilters);
            Assert.Equal(0, backend.FilterDeletes);
            Assert.Equal(4, backend.FilterAdds);
            Assert.Equal(1, backend.AppIdLookups);

            // Toggle essentials OFF: deletes 16 essential filters only; app and catch-all remain untouched.
            backend.ResetCounters();
            (int rules3, _) = state.ApplyDiff(backend, apps, allowEssentials: false);
            Assert.Equal(8, rules3);
            Assert.Equal(16, backend.FilterDeletes);
            Assert.Equal(0, backend.FilterAdds);
            Assert.Equal(0, backend.AppIdLookups);
            Assert.True(state.HasCatchAllFilters);
            Assert.Equal(1, state.ActiveAllowedAppCount);

            // Toggle essentials back ON: adds 16 essential filters (1 svchost AppId lookup), 0 deletes.
            backend.ResetCounters();
            (int rules4, _) = state.ApplyDiff(backend, apps, allowEssentials: true);
            Assert.Equal(24, rules4);
            Assert.Equal(0, backend.FilterDeletes);
            Assert.Equal(16, backend.FilterAdds);
            Assert.Equal(1, backend.AppIdLookups);
        }

        [Fact]
        public void WfpFilterState_SkippedExecutable_IsNotCachedAndRetriesOnNextSync()
        {
            const string appA = @"C:\Apps\Alpha\alpha.exe";
            const string missingApp = @"D:\Apps\Missing\missing.exe";

            var state = new DataGuardWfpFilterState();
            var backend = new FakeWfpBackend();
            backend.FailingAppIdPaths.Add(missingApp);

            (int rules1, List<string> skipped1) = state.ApplyDiff(backend, new[] { appA, missingApp }, allowEssentials: true);
            Assert.Equal(16 + 4 + 4, rules1);
            Assert.Single(skipped1);
            Assert.Equal(missingApp, skipped1[0]);
            Assert.Equal(1, state.ActiveAllowedAppCount);

            // Missing file appears later: next sync retries ONLY missingApp (4 adds, 1 AppId lookup).
            backend.ResetCounters();
            backend.FailingAppIdPaths.Remove(missingApp);
            (int rules2, List<string> skipped2) = state.ApplyDiff(backend, new[] { appA, missingApp }, allowEssentials: true);
            Assert.Equal(16 + 8 + 4, rules2);
            Assert.Empty(skipped2);
            Assert.Equal(2, state.ActiveAllowedAppCount);
            Assert.Equal(0, backend.FilterDeletes);
            Assert.Equal(4, backend.FilterAdds);
            Assert.Equal(1, backend.AppIdLookups);
        }

        [Fact]
        public void WfpFilterState_TransactionFailure_AbortsAndPreservesPriorStateForNextSync()
        {
            const string appA = @"C:\Apps\Alpha\alpha.exe";
            const string appB = @"C:\Apps\Beta\beta.exe";

            var state = new DataGuardWfpFilterState();
            var backend = new FakeWfpBackend();

            (int initialRules, _) = state.ApplyDiff(backend, new[] { appA }, allowEssentials: true);
            Assert.Equal(24, initialRules);

            // Simulate commit failure when swapping appA -> appB.
            backend.ResetCounters();
            backend.ThrowOnCommit = true;
            Assert.Throws<InvalidOperationException>(() =>
                state.ApplyDiff(backend, new[] { appB }, allowEssentials: true));

            Assert.Equal(1, backend.TransactionsBegun);
            Assert.Equal(0, backend.TransactionsCommitted);
            Assert.Equal(1, backend.TransactionsAborted);
            // Tracked state and committed backend state must remain unchanged (appA still active).
            Assert.Equal(24, state.ActiveFilterCount);
            Assert.Equal(24, backend.CommittedFilterCount);
            Assert.Equal(1, state.ActiveAllowedAppCount);

            // Next sync reconciles cleanly from appA -> appB (4 deletes for appA + 4 adds for appB).
            backend.ResetCounters();
            backend.ThrowOnCommit = false;
            (int reconciledRules, List<string> skipped) = state.ApplyDiff(backend, new[] { appB }, allowEssentials: true);
            Assert.Equal(24, reconciledRules);
            Assert.Empty(skipped);
            Assert.Equal(4, backend.FilterDeletes);
            Assert.Equal(4, backend.FilterAdds);
            Assert.Equal(1, backend.AppIdLookups);
            Assert.Equal(24, backend.CommittedFilterCount);

            // Simulate mid-transaction FwpmFilterAdd0 failure when adding appA alongside appB.
            backend.ResetCounters();
            backend.ThrowAfterAddCount = 2;
            Assert.Throws<InvalidOperationException>(() =>
                state.ApplyDiff(backend, new[] { appB, appA }, allowEssentials: true));

            Assert.Equal(1, backend.TransactionsBegun);
            Assert.Equal(0, backend.TransactionsCommitted);
            Assert.Equal(1, backend.TransactionsAborted);
            Assert.Equal(24, state.ActiveFilterCount);
            Assert.Equal(24, backend.CommittedFilterCount);
            Assert.Equal(1, state.ActiveAllowedAppCount);

            // Subsequent sync succeeds and adds only appA (0 deletes, 4 adds, 1 AppId lookup).
            backend.ResetCounters();
            backend.ThrowAfterAddCount = null;
            (int finalRules, List<string> finalSkipped) = state.ApplyDiff(backend, new[] { appB, appA }, allowEssentials: true);
            Assert.Equal(28, finalRules);
            Assert.Empty(finalSkipped);
            Assert.Equal(0, backend.FilterDeletes);
            Assert.Equal(4, backend.FilterAdds);
            Assert.Equal(1, backend.AppIdLookups);
            Assert.Equal(28, backend.CommittedFilterCount);
        }

        [Fact]
        public async Task SyncCoalescer_RapidBurst_SkipsIntermediateSnapshotsAndAppliesLatest()
        {
            var coalescer = new DataGuardSyncCoalescer<int>();
            using var gate = new SemaphoreSlim(1, 1);

            var firstStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFirst = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var executed = new List<int>();

            Task<bool> ExecuteAsync(int value)
            {
                lock (executed)
                {
                    executed.Add(value);
                }

                if (value == 1)
                {
                    firstStarted.TrySetResult(true);
                    return WaitAndContinueAsync();
                }

                return Task.FromResult(true);
            }

            async Task<bool> WaitAndContinueAsync()
            {
                await releaseFirst.Task.ConfigureAwait(false);
                return true;
            }

            Task t1 = coalescer.EnqueueAndDrainAsync(1, ExecuteAsync, gate);
            await firstStarted.Task;

            // Fire rapid clicks 2..10 while sync 1 is in-flight; intermediates 2..9 must be coalesced away.
            var burstTasks = new List<Task> { t1 };
            for (int i = 2; i <= 10; i++)
            {
                burstTasks.Add(coalescer.EnqueueAndDrainAsync(i, ExecuteAsync, gate));
            }

            releaseFirst.SetResult(true);
            await Task.WhenAll(burstTasks);

            Assert.Equal(new[] { 1, 10 }, executed);
            Assert.False(coalescer.HasPending);
        }

        [Fact]
        public async Task SyncCoalescer_ClearPending_DropsQueuedSnapshotBeforeExecution()
        {
            var coalescer = new DataGuardSyncCoalescer<int>();
            using var gate = new SemaphoreSlim(1, 1);

            var firstStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFirst = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var executed = new List<int>();

            async Task<bool> ExecuteAsync(int value)
            {
                lock (executed)
                {
                    executed.Add(value);
                }

                if (value == 1)
                {
                    firstStarted.TrySetResult(true);
                    await releaseFirst.Task.ConfigureAwait(false);
                }

                return true;
            }

            Task t1 = coalescer.EnqueueAndDrainAsync(1, ExecuteAsync, gate);
            await firstStarted.Task;

            Task t2 = coalescer.EnqueueAndDrainAsync(2, ExecuteAsync, gate);
            Assert.True(coalescer.HasPending);

            // Simulates DisableAsync / Dispose clearing pending updates before the active sync finishes.
            coalescer.ClearPending();
            Assert.False(coalescer.HasPending);

            releaseFirst.SetResult(true);
            await Task.WhenAll(t1, t2);

            Assert.Equal(new[] { 1 }, executed);
        }

        [Fact]
        public void CreateSyncSnapshot_CapturesStateBeforeSubsequentEntryMutations()
        {
            var entry = new DataGuardAppEntry
            {
                DisplayName = "Chrome",
                ExecutablePath = @"C:\Program Files\Google\Chrome\Application\chrome.exe",
                IsAllowed = true,
                ResolvedExecutablePaths = new List<string>
                {
                    @"C:\Program Files\Google\Chrome\Application\chrome.exe"
                }
            };
            var entries = new List<DataGuardAppEntry> { entry };

            DataGuardSyncSnapshot snapshot = DataGuardController.CreateSyncSnapshot(entries, allowEssentials: true);

            // Mutate in-place as MainWindow.xaml.cs does on subsequent clicks.
            entry.IsAllowed = false;
            entries.Clear();

            Assert.Equal(1, snapshot.AllowedAppCount);
            Assert.Single(snapshot.AllowedExecutablePaths);
            Assert.Equal(@"C:\Program Files\Google\Chrome\Application\chrome.exe", snapshot.AllowedExecutablePaths[0]);
            Assert.True(snapshot.AllowEssentials);
        }

        [Fact]
        public async Task Store_LoadAsync_HandlesMissingEmptyCorruptOversizedAndDeduplicates()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "islandos-dataguard-async-load-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            string storePath = Path.Combine(tempDir, "dataguard.json");

            try
            {
                using var jsonStore = new AsyncJsonStore(defaultDebounceDelay: TimeSpan.FromMilliseconds(10));
                var store = new DataGuardStore(storePath, jsonStore);

                // Missing file falls back to empty settings.
                DataGuardSettings missing = await store.LoadAsync();
                Assert.NotNull(missing);
                Assert.Empty(missing.AllowedApps);

                // Empty file falls back to empty settings.
                await File.WriteAllTextAsync(storePath, string.Empty);
                DataGuardSettings empty = await store.LoadAsync();
                Assert.NotNull(empty);
                Assert.Empty(empty.AllowedApps);

                // Corrupt JSON falls back to empty settings.
                await File.WriteAllTextAsync(storePath, "{not valid json!!!");
                DataGuardSettings corrupt = await store.LoadAsync();
                Assert.NotNull(corrupt);
                Assert.Empty(corrupt.AllowedApps);

                // Oversized file (> 1 MiB) falls back to empty settings.
                string oversizedPayload = "{\"AutoAllowEssentials\":true,\"AllowedApps\":[],\"Padding\":\""
                    + new string('A', (1024 * 1024) + 128) + "\"}";
                await File.WriteAllTextAsync(storePath, oversizedPayload);
                DataGuardSettings oversized = await store.LoadAsync();
                Assert.NotNull(oversized);
                Assert.Empty(oversized.AllowedApps);

                // Valid case-insensitive JSON with duplicate paths is loaded and deduplicated.
                string validJson = @"{
                    ""autoAllowEssentials"": true,
                    ""allowedApps"": [
                        { ""displayName"": ""Chrome"", ""executablePath"": ""C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe"", ""isAllowed"": true, ""isUserAdded"": false },
                        { ""displayName"": ""Chrome Dup"", ""executablePath"": ""c:/program files/google/chrome/application/CHROME.EXE"", ""isAllowed"": false, ""isUserAdded"": true }
                    ]
                }";
                await File.WriteAllTextAsync(storePath, validJson);
                DataGuardSettings loaded = await store.LoadAsync();
                Assert.True(loaded.AutoAllowEssentials);
                DataGuardSavedApp app = Assert.Single(loaded.AllowedApps);
                Assert.Equal("Chrome", app.DisplayName);
                Assert.True(app.IsAllowed);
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
        public async Task Store_ScheduleSave_CoalescesRapidBurstsAndIsolatesSnapshots()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "islandos-dataguard-async-save-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            string storePath = Path.Combine(tempDir, "dataguard.json");

            try
            {
                using var jsonStore = new AsyncJsonStore(defaultDebounceDelay: TimeSpan.FromMilliseconds(120));
                var store = new DataGuardStore(storePath, jsonStore);

                var mutableSettings = new DataGuardSettings
                {
                    AutoAllowEssentials = true,
                    AllowedApps = new List<DataGuardSavedApp>()
                };

                for (int i = 1; i <= 40; i++)
                {
                    mutableSettings.AllowedApps.Add(new DataGuardSavedApp
                    {
                        DisplayName = $"App {i}",
                        ExecutablePath = $@"C:\Apps\app_{i}.exe",
                        IsAllowed = (i % 2) == 0,
                        IsUserAdded = true
                    });
                    store.ScheduleSave(mutableSettings);
                }

                // Mutate caller-owned list and items immediately after ScheduleSave to verify snapshot isolation.
                mutableSettings.AutoAllowEssentials = false;
                foreach (var app in mutableSettings.AllowedApps)
                {
                    app.IsAllowed = false;
                    app.DisplayName = "MUTATED";
                }
                mutableSettings.AllowedApps.Clear();

                await Task.Delay(350);
                await jsonStore.FlushAllAsync(TimeSpan.FromSeconds(3));

                Assert.True(
                    jsonStore.CompletedWriteCount <= 2,
                    $"Expected coalesced writes (<= 2), got {jsonStore.CompletedWriteCount}");

                string rawJson = await File.ReadAllTextAsync(storePath);
                Assert.Contains("\n", rawJson); // WriteIndented preserved

                DataGuardSettings loaded = await store.LoadAsync();
                Assert.True(loaded.AutoAllowEssentials);
                Assert.Equal(40, loaded.AllowedApps.Count);
                Assert.Equal("App 40", loaded.AllowedApps[39].DisplayName);
                Assert.True(loaded.AllowedApps[39].IsAllowed);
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
        public void Dispose_WhenGateIsContended_ReturnsImmediatelyWithoutBlockingOrThrowing()
        {
            var controller = new DataGuardController();
            FieldInfo gateField = typeof(DataGuardController).GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(gateField);

            var gate = Assert.IsType<SemaphoreSlim>(gateField.GetValue(controller));
            gate.Wait();

            try
            {
                Stopwatch sw = Stopwatch.StartNew();
                controller.Dispose();
                sw.Stop();

                Assert.True(
                    sw.ElapsedMilliseconds < 100,
                    $"DataGuardController.Dispose blocked for {sw.ElapsedMilliseconds} ms while _gate was held.");

                // Repeated Dispose must remain idempotent and non-blocking.
                Stopwatch secondSw = Stopwatch.StartNew();
                controller.Dispose();
                secondSw.Stop();
                Assert.True(
                    secondSw.ElapsedMilliseconds < 100,
                    $"Repeated DataGuardController.Dispose blocked for {secondSw.ElapsedMilliseconds} ms.");

                // The active operation holding _gate must still be able to release it without ObjectDisposedException.
                gate.Release();
            }
            finally
            {
                gate.Dispose();
            }
        }

        [Fact]
        public async Task Store_ScheduleSave_PersistsOnShutdownFlush()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "islandos-dataguard-flush-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            string storePath = Path.Combine(tempDir, "dataguard.json");

            try
            {
                using var jsonStore = new AsyncJsonStore(defaultDebounceDelay: TimeSpan.FromSeconds(30));
                var store = new DataGuardStore(storePath, jsonStore);

                var settings = new DataGuardSettings
                {
                    AutoAllowEssentials = true,
                    AllowedApps = new List<DataGuardSavedApp>
                    {
                        new DataGuardSavedApp
                        {
                            DisplayName = "Firefox",
                            ExecutablePath = @"C:\Program Files\Mozilla Firefox\firefox.exe",
                            IsAllowed = true,
                            IsUserAdded = false
                        }
                    }
                };

                store.ScheduleSave(settings);
                await jsonStore.FlushAllAsync(TimeSpan.FromSeconds(3));

                DataGuardSettings loadedAfterAsyncFlush = await store.LoadAsync();
                Assert.Single(loadedAfterAsyncFlush.AllowedApps);
                Assert.Equal("Firefox", loadedAfterAsyncFlush.AllowedApps[0].DisplayName);

                settings.AllowedApps.Add(new DataGuardSavedApp
                {
                    DisplayName = "Code",
                    ExecutablePath = @"C:\Program Files\Microsoft VS Code\Code.exe",
                    IsAllowed = true,
                    IsUserAdded = true
                });

                store.ScheduleSave(settings);
                jsonStore.FlushAll(TimeSpan.FromSeconds(3));

                DataGuardSettings loadedAfterSyncFlush = await store.LoadAsync();
                Assert.Equal(2, loadedAfterSyncFlush.AllowedApps.Count);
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
        public async Task Store_ScheduleSave_CallerLatencyIsLowerThanSynchronousSave()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "islandos-dataguard-latency-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            string syncPath = Path.Combine(tempDir, "sync.json");
            string asyncPath = Path.Combine(tempDir, "async.json");

            try
            {
                var settings = new DataGuardSettings
                {
                    AutoAllowEssentials = true,
                    AllowedApps = Enumerable.Range(1, 50).Select(i => new DataGuardSavedApp
                    {
                        DisplayName = $"Application {i}",
                        ExecutablePath = $@"C:\Program Files\Vendor{i}\App{i}\app{i}.exe",
                        IsAllowed = true,
                        IsUserAdded = i % 3 == 0
                    }).ToList()
                };

                var syncStore = new DataGuardStore(syncPath);
                using var jsonStore = new AsyncJsonStore(defaultDebounceDelay: TimeSpan.FromMilliseconds(150));
                var asyncStore = new DataGuardStore(asyncPath, jsonStore);

                // Warm up serializer and filesystem cache.
                syncStore.Save(settings);
                asyncStore.ScheduleSave(settings);
                await jsonStore.FlushAllAsync(TimeSpan.FromSeconds(3));

                const int iterations = 25;
                var syncSw = Stopwatch.StartNew();
                for (int i = 0; i < iterations; i++)
                {
                    syncStore.Save(settings);
                }
                syncSw.Stop();

                var asyncSw = Stopwatch.StartNew();
                for (int i = 0; i < iterations; i++)
                {
                    asyncStore.ScheduleSave(settings);
                }
                asyncSw.Stop();

                await jsonStore.FlushAllAsync(TimeSpan.FromSeconds(3));

                Assert.True(
                    asyncSw.Elapsed < syncSw.Elapsed,
                    $"Expected ScheduleSave burst ({asyncSw.Elapsed.TotalMilliseconds:F2}ms) to be faster on caller thread than synchronous Save ({syncSw.Elapsed.TotalMilliseconds:F2}ms)");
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
        public async Task MainWindow_DataGuardPersistenceRoutesThroughAsyncJsonStore()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "IslandOS_DataGuardAsyncStore_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                string storePath = Path.Combine(tempDir, "dataguard.json");
                using var jsonStore = new AsyncJsonStore(defaultDebounceDelay: TimeSpan.FromSeconds(10));
                var store = new DataGuardStore(storePath, jsonStore);

                var settings = new DataGuardSettings
                {
                    AutoAllowEssentials = false,
                    AllowedApps = new List<DataGuardSavedApp>
                    {
                        new DataGuardSavedApp
                        {
                            DisplayName = "Browser",
                            ExecutablePath = @"C:\Program Files\Browser\browser.exe",
                            IsAllowed = true
                        }
                    }
                };
                store.ScheduleSave(settings);

                // Debounced save stays pending until flushed via AsyncJsonStore.
                await jsonStore.FlushAllAsync(TimeSpan.FromSeconds(3));
                Assert.True(File.Exists(storePath));

                var loaded = await store.LoadAsync();
                Assert.False(loaded.AutoAllowEssentials);
                Assert.Single(loaded.AllowedApps);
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
        public async Task Dispose_ConcurrentWithAsyncOperationsAndRepeatedCalls_ReturnsQuicklyWithoutThrowing()
        {
            var controller = new DataGuardController();
            var apps = new List<DataGuardAppEntry>
            {
                new DataGuardAppEntry
                {
                    DisplayName = "Chrome",
                    ExecutablePath = @"C:\Program Files\Google\Chrome\Application\chrome.exe",
                    IsAllowed = true,
                    ResolvedExecutablePaths = new List<string>
                    {
                        @"C:\Program Files\Google\Chrome\Application\chrome.exe"
                    }
                }
            };

            Task syncTask = controller.SyncAllowedAppsAsync(apps, allowEssentials: true);
            Task disableTask = controller.DisableAsync();

            Stopwatch sw = Stopwatch.StartNew();
            controller.Dispose();
            controller.Dispose();
            sw.Stop();

            Assert.True(
                sw.ElapsedMilliseconds < 100,
                $"Concurrent DataGuardController.Dispose blocked for {sw.ElapsedMilliseconds} ms.");

            await Task.WhenAll(syncTask, disableTask);
        }

        [Fact]
        public async Task DataGuardShutdown_SourceCheck_IsNonBlockingOnCallerThread()
        {
            // DataGuardController.Dispose returns immediately without blocking the caller thread.
            using var controller = new DataGuardController();
            Stopwatch sw = Stopwatch.StartNew();
            controller.Dispose();
            sw.Stop();
            Assert.True(sw.ElapsedMilliseconds < 100, $"DataGuardController.Dispose blocked for {sw.ElapsedMilliseconds} ms.");

            // App exit sequence awaits async Data Guard shutdown before cleaning up hardware monitors and exiting.
            var steps = new List<string>();
            await ShellLifecycleCoordinator.ExecuteAppExitSequenceAsync(
                shutdownDataGuardAsync: async () =>
                {
                    await Task.Yield();
                    steps.Add("shutdown-dataguard");
                },
                cleanupHardwareMonitors: () => steps.Add("cleanup-monitors"),
                flushAndDisposeResourcesAsync: () =>
                {
                    steps.Add("flush-resources");
                    return Task.CompletedTask;
                },
                exitApplication: () => steps.Add("exit-app"));

            Assert.Equal(new[] { "shutdown-dataguard", "cleanup-monitors", "flush-resources", "exit-app" }, steps);
        }

        [Fact]
        public void EssentialWfpPolicy_EveryNonLoopbackFilterHasAppIdOrNarrowIcmpScope()
        {
            IReadOnlyList<DataGuardWfpFilterDescriptor> allFilters = DataGuardWfpEssentialPolicy.GetAllEssentialFilters();
            Assert.NotEmpty(allFilters);

            foreach (DataGuardWfpFilterDescriptor filter in allFilters)
            {
                Assert.Equal(DataGuardWfpEngine.WeightEssentials, filter.Weight);
                Assert.NotEmpty(filter.Conditions);

                bool isLoopback = filter.Conditions.Any(c =>
                    c.Kind == DataGuardWfpConditionKind.FlagsAllSet &&
                    c.Uint32Value == DataGuardWfpEngine.LoopbackConditionFlag);
                if (isLoopback)
                {
                    continue;
                }

                bool hasAppId = filter.Conditions.Any(c => c.Kind == DataGuardWfpConditionKind.AppIdSvchost);
                Assert.Equal(filter.RequiresSvchostAppId, hasAppId);

                if (hasAppId)
                {
                    continue;
                }

                // Any non-loopback filter without an AppId must be a narrowly scoped ICMP control filter.
                DataGuardWfpConditionDescriptor proto = Assert.Single(
                    filter.Conditions.Where(c => c.Kind == DataGuardWfpConditionKind.IpProtocol));
                Assert.True(
                    proto.ByteValue == DataGuardWfpEngine.IPPROTO_ICMP ||
                    proto.ByteValue == DataGuardWfpEngine.IPPROTO_ICMPV6,
                    $"Non-loopback filter '{filter.Name}' without AppId must only match ICMP/ICMPv6.");

                List<ushort> icmpTypes = filter.Conditions
                    .Where(c => c.Kind == DataGuardWfpConditionKind.IcmpType)
                    .Select(c => c.Uint16Value)
                    .ToList();
                Assert.NotEmpty(icmpTypes);

                // Echo Request/Reply must never be permitted globally by essential filters.
                if (proto.ByteValue == DataGuardWfpEngine.IPPROTO_ICMP)
                {
                    Assert.DoesNotContain((ushort)8, icmpTypes);
                    Assert.DoesNotContain((ushort)0, icmpTypes);
                    // ICMPv4 must be inbound PMTUD (type 3, code 4) only.
                    Assert.Equal(DataGuardWfpLayer.AleAuthRecvAcceptV4, filter.Layer);
                    Assert.Equal(new ushort[] { 3 }, icmpTypes);
                    DataGuardWfpConditionDescriptor code = Assert.Single(
                        filter.Conditions.Where(c => c.Kind == DataGuardWfpConditionKind.IcmpCode));
                    Assert.Equal((ushort)4, code.Uint16Value);
                }
                else
                {
                    Assert.DoesNotContain((ushort)128, icmpTypes);
                    Assert.DoesNotContain((ushort)129, icmpTypes);

                    bool isPmtud = icmpTypes.Count == 1 && icmpTypes[0] == 2;
                    if (isPmtud)
                    {
                        Assert.Equal(DataGuardWfpLayer.AleAuthRecvAcceptV6, filter.Layer);
                        DataGuardWfpConditionDescriptor code = Assert.Single(
                            filter.Conditions.Where(c => c.Kind == DataGuardWfpConditionKind.IcmpCode));
                        Assert.Equal((ushort)0, code.Uint16Value);
                    }
                    else
                    {
                        // NDP/RA/SLAAC (types 133-136) must be restricted to non-routable link-local IPv6 prefixes.
                        Assert.All(icmpTypes, t => Assert.InRange(t, (ushort)133, (ushort)136));
                        List<DataGuardWfpConditionDescriptor> prefixes = filter.Conditions
                            .Where(c => c.Kind == DataGuardWfpConditionKind.RemoteIpv6Prefix)
                            .ToList();
                        Assert.NotEmpty(prefixes);
                        Assert.All(prefixes, p => Assert.True(
                            (p.Ipv6PrefixAddress == "fe80::" && p.Ipv6PrefixLength == 10) ||
                            (p.Ipv6PrefixAddress == "ff02::" && p.Ipv6PrefixLength == 16),
                            $"Unexpected IPv6 remote prefix {p.Ipv6PrefixAddress}/{p.Ipv6PrefixLength} on '{filter.Name}'."));
                    }
                }
            }
        }

        [Fact]
        public void EssentialWfpPolicy_DhcpFiltersAreScopedToSvchostWithPortsAndIpv6LocalScope()
        {
            IReadOnlyList<DataGuardWfpFilterDescriptor> svchostFilters = DataGuardWfpEssentialPolicy.GetEssentialSvchostFilters();
            IReadOnlyList<DataGuardWfpFilterDescriptor> baseFilters = DataGuardWfpEssentialPolicy.GetEssentialBaseFilters();

            // Base filters must never contain unscoped DHCP rules.
            Assert.DoesNotContain(baseFilters, f => f.Name.Contains("DHCP", StringComparison.OrdinalIgnoreCase));

            List<DataGuardWfpFilterDescriptor> dhcpFilters = svchostFilters
                .Where(f => f.Name.Contains("DHCP", StringComparison.OrdinalIgnoreCase))
                .ToList();
            Assert.Equal(4, dhcpFilters.Count);
            Assert.All(dhcpFilters, f =>
            {
                Assert.True(f.RequiresSvchostAppId);
                Assert.Contains(f.Conditions, c => c.Kind == DataGuardWfpConditionKind.AppIdSvchost);
                Assert.Contains(f.Conditions, c => c.Kind == DataGuardWfpConditionKind.IpProtocol && c.ByteValue == DataGuardWfpEngine.IPPROTO_UDP);
            });

            // DHCPv4 Outbound: local 68 -> remote 67, no remote IP restriction so unicast gateway renewals pass.
            DataGuardWfpFilterDescriptor dhcpV4Out = Assert.Single(dhcpFilters, f => f.Layer == DataGuardWfpLayer.AleAuthConnectV4);
            Assert.Contains(dhcpV4Out.Conditions, c => c.Kind == DataGuardWfpConditionKind.LocalPort && c.Uint16Value == 68);
            Assert.Contains(dhcpV4Out.Conditions, c => c.Kind == DataGuardWfpConditionKind.RemotePort && c.Uint16Value == 67);
            Assert.DoesNotContain(dhcpV4Out.Conditions, c => c.Kind == DataGuardWfpConditionKind.RemoteIpv6Prefix);

            // DHCPv4 Inbound: local 68, remote 67.
            DataGuardWfpFilterDescriptor dhcpV4In = Assert.Single(dhcpFilters, f => f.Layer == DataGuardWfpLayer.AleAuthRecvAcceptV4);
            Assert.Contains(dhcpV4In.Conditions, c => c.Kind == DataGuardWfpConditionKind.LocalPort && c.Uint16Value == 68);
            Assert.Contains(dhcpV4In.Conditions, c => c.Kind == DataGuardWfpConditionKind.RemotePort && c.Uint16Value == 67);

            // DHCPv6 Outbound: local 546 -> remote 547, restricted to multicast (ff00::/8) or link-local (fe80::/10).
            DataGuardWfpFilterDescriptor dhcpV6Out = Assert.Single(dhcpFilters, f => f.Layer == DataGuardWfpLayer.AleAuthConnectV6);
            Assert.Contains(dhcpV6Out.Conditions, c => c.Kind == DataGuardWfpConditionKind.LocalPort && c.Uint16Value == 546);
            Assert.Contains(dhcpV6Out.Conditions, c => c.Kind == DataGuardWfpConditionKind.RemotePort && c.Uint16Value == 547);
            Assert.Contains(dhcpV6Out.Conditions, c => c.Kind == DataGuardWfpConditionKind.RemoteIpv6Prefix && c.Ipv6PrefixAddress == "ff00::" && c.Ipv6PrefixLength == 8);
            Assert.Contains(dhcpV6Out.Conditions, c => c.Kind == DataGuardWfpConditionKind.RemoteIpv6Prefix && c.Ipv6PrefixAddress == "fe80::" && c.Ipv6PrefixLength == 10);

            // DHCPv6 Inbound: local 546, remote 547.
            DataGuardWfpFilterDescriptor dhcpV6In = Assert.Single(dhcpFilters, f => f.Layer == DataGuardWfpLayer.AleAuthRecvAcceptV6);
            Assert.Contains(dhcpV6In.Conditions, c => c.Kind == DataGuardWfpConditionKind.LocalPort && c.Uint16Value == 546);
            Assert.Contains(dhcpV6In.Conditions, c => c.Kind == DataGuardWfpConditionKind.RemotePort && c.Uint16Value == 547);
        }

        [Fact]
        public void EssentialWfpPolicy_IcmpRulesCoverPmtudAndIpv6NdpAndBlockArbitraryOutboundIcmp()
        {
            IReadOnlyList<DataGuardWfpFilterDescriptor> baseFilters = DataGuardWfpEssentialPolicy.GetEssentialBaseFilters();

            // No outbound ICMPv4 essential permit filter (blocks unprivileged IcmpSendEcho to external IPs).
            Assert.DoesNotContain(baseFilters, f =>
                f.Layer == DataGuardWfpLayer.AleAuthConnectV4 &&
                f.Conditions.Any(c => c.Kind == DataGuardWfpConditionKind.IpProtocol && c.ByteValue == DataGuardWfpEngine.IPPROTO_ICMP));

            // Inbound ICMPv4 PMTUD (type 3, code 4) present.
            DataGuardWfpFilterDescriptor icmpV4Pmtud = Assert.Single(baseFilters, f =>
                f.Layer == DataGuardWfpLayer.AleAuthRecvAcceptV4 &&
                f.Conditions.Any(c => c.Kind == DataGuardWfpConditionKind.IpProtocol && c.ByteValue == DataGuardWfpEngine.IPPROTO_ICMP));
            Assert.Contains(icmpV4Pmtud.Conditions, c => c.Kind == DataGuardWfpConditionKind.IcmpType && c.Uint16Value == 3);
            Assert.Contains(icmpV4Pmtud.Conditions, c => c.Kind == DataGuardWfpConditionKind.IcmpCode && c.Uint16Value == 4);

            // ICMPv6 NDP/RA/SLAAC (133..136) present on both Connect V6 and RecvAccept V6 with link-local scope.
            DataGuardWfpFilterDescriptor ndpOut = Assert.Single(baseFilters, f =>
                f.Layer == DataGuardWfpLayer.AleAuthConnectV6 &&
                f.Conditions.Any(c => c.Kind == DataGuardWfpConditionKind.IpProtocol && c.ByteValue == DataGuardWfpEngine.IPPROTO_ICMPV6));
            Assert.Equal(new ushort[] { 133, 134, 135, 136 }, ndpOut.Conditions.Where(c => c.Kind == DataGuardWfpConditionKind.IcmpType).Select(c => c.Uint16Value).ToArray());

            // ICMPv6 PMTUD (Packet Too Big, type 2, code 0) present on RecvAccept V6.
            DataGuardWfpFilterDescriptor icmpV6Pmtud = Assert.Single(baseFilters, f =>
                f.Layer == DataGuardWfpLayer.AleAuthRecvAcceptV6 &&
                f.Conditions.Any(c => c.Kind == DataGuardWfpConditionKind.IcmpType && c.Uint16Value == 2));
            Assert.Contains(icmpV6Pmtud.Conditions, c => c.Kind == DataGuardWfpConditionKind.IcmpCode && c.Uint16Value == 0);
        }

        [Fact]
        public void EssentialWfpPolicy_PreservesLoopbackAndSvchostDnsFilters()
        {
            IReadOnlyList<DataGuardWfpFilterDescriptor> allFilters = DataGuardWfpEssentialPolicy.GetAllEssentialFilters();

            List<DataGuardWfpFilterDescriptor> loopback = allFilters
                .Where(f => f.Conditions.Any(c => c.Kind == DataGuardWfpConditionKind.FlagsAllSet && c.Uint32Value == DataGuardWfpEngine.LoopbackConditionFlag))
                .ToList();
            Assert.Equal(4, loopback.Count);

            List<DataGuardWfpFilterDescriptor> dns = allFilters
                .Where(f => f.Name.Contains("DNS", StringComparison.OrdinalIgnoreCase))
                .ToList();
            Assert.Equal(4, dns.Count);
            Assert.All(dns, f =>
            {
                Assert.True(f.RequiresSvchostAppId);
                Assert.Contains(f.Conditions, c => c.Kind == DataGuardWfpConditionKind.AppIdSvchost);
                Assert.Contains(f.Conditions, c => c.Kind == DataGuardWfpConditionKind.RemotePort && c.Uint16Value == 53);
            });
        }

        [Fact]
        public void BuildIpv6AddrAndMaskBytes_EncodesNetworkOrderPrefixAndRejectsInvalidInputs()
        {
            byte[] linkLocal = DataGuardWfpEngine.BuildIpv6AddrAndMaskBytes("fe80::", 10);
            Assert.Equal(17, linkLocal.Length);
            Assert.Equal(0xFE, linkLocal[0]);
            Assert.Equal(0x80, linkLocal[1]);
            for (int i = 2; i < 16; i++)
            {
                Assert.Equal(0x00, linkLocal[i]);
            }
            Assert.Equal(10, linkLocal[16]);

            byte[] multicast = DataGuardWfpEngine.BuildIpv6AddrAndMaskBytes("ff00::", 8);
            Assert.Equal(17, multicast.Length);
            Assert.Equal(0xFF, multicast[0]);
            Assert.Equal(0x00, multicast[1]);
            Assert.Equal(8, multicast[16]);

            Assert.Throws<ArgumentException>(() => DataGuardWfpEngine.BuildIpv6AddrAndMaskBytes("127.0.0.1", 8));
            Assert.Throws<ArgumentOutOfRangeException>(() => DataGuardWfpEngine.BuildIpv6AddrAndMaskBytes("fe80::", 129));
        }

        [Fact]
        public void BuildAppList_CachesDirectoryScans_EnumeratesEachUniqueSafeDirectoryOnce()
        {
            const string suiteADir = @"C:\Apps\SuiteA";
            const string suiteBDir = @"D:\Tools\SuiteB";
            const string protectedDir = @"C:\Windows\System32";

            string[] suiteAFiles =
            {
                $@"{suiteADir}\app1.exe",
                $@"{suiteADir}\app2.exe",
                $@"{suiteADir}\app3.exe",
                $@"{suiteADir}\helper.exe",
                $@"{suiteADir}\uninstall.exe"
            };
            string[] suiteBFiles =
            {
                $@"{suiteBDir}\tool1.exe",
                $@"{suiteBDir}\tool2.exe",
                $@"{suiteBDir}\updater.exe"
            };

            var savedApps = new List<DataGuardSavedApp>
            {
                new DataGuardSavedApp { DisplayName = "App One", ExecutablePath = $@"{suiteADir}\app1.exe", IsAllowed = true, IsUserAdded = true },
                new DataGuardSavedApp { DisplayName = "Tool One", ExecutablePath = $@"{suiteBDir}\tool1.exe", IsAllowed = true, IsUserAdded = true }
            };

            var runningProcesses = new List<RunningAppProcessInfo>
            {
                new RunningAppProcessInfo { ProcessId = 100, ProcessName = "app1", ExecutablePath = $@"{suiteADir}\app1.exe", FileDescription = "App One" },
                new RunningAppProcessInfo { ProcessId = 101, ProcessName = "app2", ExecutablePath = $@"{suiteADir}\app2.exe", FileDescription = "App Two" },
                new RunningAppProcessInfo { ProcessId = 102, ProcessName = "app3", ExecutablePath = $@"{suiteADir}\app3.exe", FileDescription = "App Three" },
                new RunningAppProcessInfo { ProcessId = 200, ProcessName = "tool1", ExecutablePath = $@"{suiteBDir}\tool1.exe", FileDescription = "Tool One" },
                new RunningAppProcessInfo { ProcessId = 201, ProcessName = "tool2", ExecutablePath = $@"{suiteBDir}\tool2.exe", FileDescription = "Tool Two" },
                new RunningAppProcessInfo { ProcessId = 300, ProcessName = "curl", ExecutablePath = $@"{protectedDir}\curl.exe", FileDescription = "curl" }
            };

            var enumerationCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            IEnumerable<string> Enumerate(string dir)
            {
                enumerationCounts[dir] = enumerationCounts.TryGetValue(dir, out int count) ? count + 1 : 1;
                if (string.Equals(dir, suiteADir, StringComparison.OrdinalIgnoreCase)) return suiteAFiles;
                if (string.Equals(dir, suiteBDir, StringComparison.OrdinalIgnoreCase)) return suiteBFiles;
                return Array.Empty<string>();
            }

            List<DataGuardAppEntry> entries = DataGuardAppResolver.BuildAppList(savedApps, runningProcesses, Enumerate);

            Assert.Equal(6, entries.Count);
            Assert.Equal(2, enumerationCounts.Count);
            Assert.Equal(1, enumerationCounts[suiteADir]);
            Assert.Equal(1, enumerationCounts[suiteBDir]);
            Assert.False(enumerationCounts.ContainsKey(protectedDir));

            foreach (DataGuardAppEntry entry in entries)
            {
                List<string> expectedBundle = DataGuardAppResolver.ExpandExecutableBundle(
                    entry.ExecutablePath,
                    checkFileSystem: false,
                    enumerateExeFiles: dir =>
                        string.Equals(dir, suiteADir, StringComparison.OrdinalIgnoreCase) ? suiteAFiles :
                        string.Equals(dir, suiteBDir, StringComparison.OrdinalIgnoreCase) ? suiteBFiles :
                        Array.Empty<string>());

                Assert.Equal(expectedBundle, entry.ResolvedExecutablePaths);
                Assert.Equal(Math.Max(0, expectedBundle.Count - 1), entry.HelperCount);
            }
        }

        [Fact]
        public async Task RefreshAppsAsync_MatchesRefreshApps_AndHonorsCancellation()
        {
            using var controller = new DataGuardController();
            var savedApps = new List<DataGuardSavedApp>
            {
                new DataGuardSavedApp
                {
                    DisplayName = "Alpha",
                    ExecutablePath = @"D:\Apps\Alpha\alpha.exe",
                    IsAllowed = true,
                    IsUserAdded = true
                },
                new DataGuardSavedApp
                {
                    DisplayName = "Beta",
                    ExecutablePath = @"D:\Apps\Beta\beta.exe",
                    IsAllowed = false,
                    IsUserAdded = false
                }
            };

            List<DataGuardAppEntry> syncResult = controller.RefreshApps(savedApps);
            List<DataGuardAppEntry> asyncResult = await controller.RefreshAppsAsync(savedApps);

            Assert.Equal(syncResult.Count, asyncResult.Count);
            for (int i = 0; i < syncResult.Count; i++)
            {
                Assert.Equal(syncResult[i].Id, asyncResult[i].Id);
                Assert.Equal(syncResult[i].DisplayName, asyncResult[i].DisplayName);
                Assert.Equal(syncResult[i].ExecutablePath, asyncResult[i].ExecutablePath);
                Assert.Equal(syncResult[i].IsAllowed, asyncResult[i].IsAllowed);
                Assert.Equal(syncResult[i].IsUserAdded, asyncResult[i].IsUserAdded);
                Assert.Equal(syncResult[i].HelperCount, asyncResult[i].HelperCount);
                Assert.Equal(syncResult[i].ResolvedExecutablePaths, asyncResult[i].ResolvedExecutablePaths);
            }

            using var cts = new CancellationTokenSource();
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => controller.RefreshAppsAsync(savedApps, cts.Token));
        }

        [Fact]
        public void BuildAppList_200ProcessFixture_DeduplicatesDirectoryScansAndSpeedsUpResolution()
        {
            const int directoryCount = 5;
            const int appsPerDirectory = 4;
            const int instancesPerApp = 8; // 5 * 4 * 8 = 160 app processes + 40 noise = 200 processes

            var directoryFiles = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
            var runningProcesses = new List<RunningAppProcessInfo>(200);
            int pid = 1000;

            for (int d = 0; d < directoryCount; d++)
            {
                string dir = $@"C:\Apps\SharedSuite{d}";
                var files = new List<string>();
                for (int a = 0; a < appsPerDirectory; a++)
                {
                    string exe = $@"{dir}\app_{a}.exe";
                    files.Add(exe);
                    for (int inst = 0; inst < instancesPerApp; inst++)
                    {
                        runningProcesses.Add(new RunningAppProcessInfo
                        {
                            ProcessId = pid++,
                            ProcessName = $"app_{a}",
                            ExecutablePath = exe,
                            FileDescription = $"Suite {d} App {a}"
                        });
                    }
                }
                files.Add($@"{dir}\helper_common.exe");
                files.Add($@"{dir}\uninstall.exe");
                directoryFiles[dir] = files.ToArray();
            }

            string[] noiseNames = { "svchost", "conhost", "UsoClient", "TiWorker" };
            for (int n = 0; n < 40; n++)
            {
                string name = noiseNames[n % noiseNames.Length];
                runningProcesses.Add(new RunningAppProcessInfo
                {
                    ProcessId = pid++,
                    ProcessName = name,
                    ExecutablePath = $@"C:\Windows\System32\{name}.exe",
                    FileDescription = name
                });
            }

            Assert.Equal(200, runningProcesses.Count);

            // Simulate realistic directory scan cost so wall-time speedup is measurable and deterministic.
            static void SimulateDirectoryIo() => Thread.SpinWait(15_000);

            int cachedEnumerations = 0;
            var cachedWatch = System.Diagnostics.Stopwatch.StartNew();
            List<DataGuardAppEntry> entries = DataGuardAppResolver.BuildAppList(
                savedApps: null,
                runningProcesses: runningProcesses,
                enumerateExeFiles: dir =>
                {
                    Interlocked.Increment(ref cachedEnumerations);
                    SimulateDirectoryIo();
                    return directoryFiles.TryGetValue(dir, out string[] files) ? files : Array.Empty<string>();
                });
            cachedWatch.Stop();

            int uncachedEnumerations = 0;
            var uncachedWatch = System.Diagnostics.Stopwatch.StartNew();
            foreach (DataGuardAppEntry entry in entries)
            {
                _ = DataGuardAppResolver.ExpandExecutableBundle(
                    entry.ExecutablePath,
                    checkFileSystem: false,
                    enumerateExeFiles: dir =>
                    {
                        Interlocked.Increment(ref uncachedEnumerations);
                        SimulateDirectoryIo();
                        return directoryFiles.TryGetValue(dir, out string[] files) ? files : Array.Empty<string>();
                    });
            }
            uncachedWatch.Stop();

            Assert.Equal(directoryCount * appsPerDirectory, entries.Count);
            Assert.Equal(directoryCount, cachedEnumerations);
            Assert.Equal(directoryCount * appsPerDirectory, uncachedEnumerations);
            Assert.True(cachedEnumerations < uncachedEnumerations);
            Assert.True(
                cachedWatch.ElapsedTicks < uncachedWatch.ElapsedTicks,
                $"Expected cached BuildAppList ({cachedWatch.Elapsed.TotalMilliseconds:F2} ms, {cachedEnumerations} scans) to be faster than uncached expansion ({uncachedWatch.Elapsed.TotalMilliseconds:F2} ms, {uncachedEnumerations} scans).");
        }

        [Fact]
        public async Task DisposeAsync_WhenGateContended_CompletesWithinTimeoutAndIsIdempotent()
        {
            var controller = new DataGuardController(TimeSpan.FromMilliseconds(80));
            FieldInfo gateField = typeof(DataGuardController).GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(gateField);
            var gate = Assert.IsType<SemaphoreSlim>(gateField.GetValue(controller));

            await gate.WaitAsync();
            try
            {
                Stopwatch sw = Stopwatch.StartNew();
                await controller.DisposeAsync();
                sw.Stop();

                Assert.True(
                    sw.ElapsedMilliseconds < 1500,
                    $"Expected DisposeAsync to complete within timeout bound, took {sw.ElapsedMilliseconds} ms.");

                // Repeated DisposeAsync / Dispose calls must be idempotent no-ops.
                await controller.DisposeAsync();
                controller.Dispose();
            }
            finally
            {
                gate.Release();
            }
        }

        [Fact]
        public async Task DisposeAsync_WhenIdle_CompletesPromptlyAndIsIdempotentWithDispose()
        {
            var controller = new DataGuardController();

            Stopwatch sw = Stopwatch.StartNew();
            await controller.DisposeAsync();
            await controller.DisposeAsync();
            controller.Dispose();
            sw.Stop();

            Assert.True(
                sw.ElapsedMilliseconds < 500,
                $"Expected idle DisposeAsync to complete promptly, took {sw.ElapsedMilliseconds} ms.");
        }

        [Fact]
        public void DataGuardController_ImplementsIAsyncDisposableAndUsesAsyncWaitForExitInStopLockedAsync()
        {
            string root = RepoTestHelper.GetRepoRoot();
            string controllerCs = File.ReadAllText(Path.Combine(root, "IslandOS.AppCore", "DataGuardController.cs"));

            Assert.True(typeof(IAsyncDisposable).IsAssignableFrom(typeof(DataGuardController)));
            Assert.Contains("public async ValueTask DisposeAsync()", controllerCs);

            Match stopLockedMatch = Regex.Match(
                controllerCs,
                @"private async Task StopLockedAsync\(\)\s*\{(?<body>[\s\S]*?)\r?\n\s{8}\}",
                RegexOptions.Multiline);
            Assert.True(stopLockedMatch.Success, "Could not locate DataGuardController.StopLockedAsync().");
            string stopLockedBody = stopLockedMatch.Groups["body"].Value;
            Assert.DoesNotContain("helper.WaitForExit(", stopLockedBody);
            Assert.Contains("WaitForExitAsync(", stopLockedBody);
        }

        [Fact]
        public void StatusFormatter_SurfacesUacCancelSkippedAndDisconnectMessages()
        {
            var uacWait = new DataGuardStatus
            {
                IsBusy = true,
                IsEnabled = false,
                Message = "Waiting for administrator approval (UAC)..."
            };
            Assert.Equal("Waiting for administrator approval (UAC)...", DataGuardStatusFormatter.FormatStatusText(uacWait, 3));

            var uacCancelled = new DataGuardStatus
            {
                IsEnabled = false,
                Message = "Administrator approval was canceled."
            };
            Assert.Equal("Administrator approval was canceled.", DataGuardStatusFormatter.FormatStatusText(uacCancelled, 2));

            var skippedNotice = new DataGuardStatus
            {
                IsEnabled = true,
                AllowedAppCount = 2,
                Message = "Data Guard active: 2 allowed app(s) (1 missing skipped)."
            };
            Assert.Equal("Data Guard active: 2 allowed app(s) (1 missing skipped).", DataGuardStatusFormatter.FormatStatusText(skippedNotice, 3));

            var genericOffWithSelection = new DataGuardStatus
            {
                IsEnabled = false,
                Message = "Data Guard is off."
            };
            Assert.Equal("Off · 4 selected", DataGuardStatusFormatter.FormatStatusText(genericOffWithSelection, 4));
            Assert.Equal("Off", DataGuardStatusFormatter.FormatStatusText(genericOffWithSelection, 0));

            var blockingAll = new DataGuardStatus
            {
                IsEnabled = true,
                AllowedAppCount = 0,
                Message = ""
            };
            Assert.Equal("Blocking all", DataGuardStatusFormatter.FormatStatusText(blockingAll, 0));
        }

        [Fact]
        public async Task SyncCoalescer_PropagatesFailureResult_AndControllerSyncReturnsFalseWhenDisabled()
        {
            var okCoalescer = new DataGuardSyncCoalescer<int>();
            Assert.True(await okCoalescer.EnqueueAndDrainAsync(1, _ => Task.FromResult(true)));

            var failCoalescer = new DataGuardSyncCoalescer<int>();
            Assert.False(await failCoalescer.EnqueueAndDrainAsync(1, _ => Task.FromResult(false)));

            using var controller = new DataGuardController();
            bool synced = await controller.SyncAllowedAppsAsync(
                new[] { new DataGuardAppEntry { DisplayName = "App", ExecutablePath = @"C:\Apps\app.exe", IsAllowed = true } },
                allowEssentials: true);
            Assert.False(synced);
        }

        [Fact]
        public async Task PersistentHelperExitMonitor_DetectsUnexpectedCrashImmediately_AndDetachesOnDispose()
        {
            static Process StartSleepProcess()
            {
                var psi = OperatingSystem.IsWindows()
                    ? new ProcessStartInfo("cmd.exe", "/c ping -n 10 127.0.0.1 >nul")
                    : new ProcessStartInfo("/bin/sh", "-c \"sleep 10\"");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                return Process.Start(psi);
            }

            // 1. Unexpected helper exit triggers immediate StatusChanged with IsEnabled=false and LastError.
            using (var controller = new DataGuardController())
            {
                var crashedTcs = new TaskCompletionSource<DataGuardStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
                controller.StatusChanged += s =>
                {
                    if (!s.IsEnabled && !string.IsNullOrWhiteSpace(s.LastError))
                    {
                        crashedTcs.TrySetResult(s);
                    }
                };

                using Process proc = StartSleepProcess();
                Assert.NotNull(proc);
                controller.AttachHelperProcessMonitorForTest(proc);

                var sw = Stopwatch.StartNew();
                proc.Kill(entireProcessTree: true);

                Task completed = await Task.WhenAny(crashedTcs.Task, Task.Delay(TimeSpan.FromSeconds(2)));
                sw.Stop();

                Assert.Same(crashedTcs.Task, completed);
                DataGuardStatus crashStatus = await crashedTcs.Task;
                Assert.False(crashStatus.IsEnabled);
                Assert.False(string.IsNullOrWhiteSpace(crashStatus.LastError));
                Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1.5), $"Expected immediate exit detection, took {sw.Elapsed.TotalMilliseconds:F0}ms");
            }

            // 2. Intentional Dispose detaches listener so killing helper afterward does not emit crash alert.
            using Process proc2 = StartSleepProcess();
            Assert.NotNull(proc2);
            int unexpectedAlerts = 0;
            var controller2 = new DataGuardController();
            controller2.StatusChanged += s =>
            {
                if (!string.IsNullOrWhiteSpace(s.LastError))
                {
                    Interlocked.Increment(ref unexpectedAlerts);
                }
            };
            controller2.AttachHelperProcessMonitorForTest(proc2);
            controller2.Dispose();

            try
            {
                if (!proc2.HasExited) proc2.Kill(entireProcessTree: true);
                proc2.WaitForExit(1000);
            }
            catch { }

            await Task.Delay(150);
            Assert.Equal(0, unexpectedAlerts);
        }

        [Fact]
        public void BlockedEventBuffer_DeduplicatesAndCapsAt50Entries()
        {
            var buffer = new DataGuardBlockedEventBuffer();
            DateTime t0 = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

            for (int i = 0; i < 65; i++)
            {
                buffer.RecordBlocked($@"C:\Apps\App{i}\app{i}.exe", t0.AddSeconds(i));
            }

            List<DataGuardBlockedEvent> snap = buffer.GetSnapshot();
            Assert.Equal(DataGuardBlockedEventBuffer.DefaultCapacity, snap.Count);
            Assert.Equal(@"C:\Apps\App64\app64.exe", snap[0].ExecutablePath);
            Assert.Equal(@"C:\Apps\App15\app15.exe", snap[^1].ExecutablePath);

            // Re-blocking an existing path deduplicates, increments BlockCount, and moves it to front.
            buffer.RecordBlocked(@"c:\apps\app20\app20.exe", t0.AddSeconds(100));
            snap = buffer.GetSnapshot();
            Assert.Equal(DataGuardBlockedEventBuffer.DefaultCapacity, snap.Count);
            Assert.Equal(@"C:\Apps\App20\app20.exe", snap[0].ExecutablePath);
            Assert.Equal(2, snap[0].BlockCount);

            // Removing allowed path removes it from the blocked feed.
            buffer.RemovePaths(new[] { @"C:\Apps\App20\app20.exe" });
            snap = buffer.GetSnapshot();
            Assert.Equal(DataGuardBlockedEventBuffer.DefaultCapacity - 1, snap.Count);
            Assert.DoesNotContain(snap, e => e.ExecutablePath.EndsWith("app20.exe", StringComparison.OrdinalIgnoreCase));

            buffer.Clear();
            Assert.Empty(buffer.GetSnapshot());
        }

        [Fact]
        public void PipeProtocol_AcceptsBlockedCommand_AndTrimsBlockedEventsWithinMaxMessageBytes()
        {
            var req = new DataGuardCommand
            {
                Command = "blocked"
            };
            DataGuardValidationResult validation = DataGuardPipeProtocol.ValidateRequest(req);
            Assert.True(validation.IsValid, validation.Error);

            // Construct a response whose BlockedEvents payload exceeds MaxMessageBytes.
            var resp = new DataGuardResponse
            {
                Ok = true,
                BlockedEvents = new List<DataGuardBlockedEvent>()
            };
            string longDir = new string('a', 1500);
            for (int i = 0; i < 60; i++)
            {
                resp.BlockedEvents.Add(new DataGuardBlockedEvent
                {
                    ExecutablePath = $@"C:\{longDir}\app{i}.exe",
                    DisplayName = $"App {i}",
                    BlockCount = i + 1,
                    LastBlockedUtc = DateTime.UtcNow
                });
            }

            DataGuardPipeProtocol.TrimBlockedEventsToFitMessageLimit(resp);
            string json = System.Text.Json.JsonSerializer.Serialize(resp);
            int byteCount = System.Text.Encoding.UTF8.GetByteCount(json);
            Assert.True(byteCount <= DataGuardPipeProtocol.MaxMessageBytes, $"Serialized payload {byteCount} exceeded {DataGuardPipeProtocol.MaxMessageBytes}");
            Assert.True(resp.BlockedEvents.Count <= DataGuardPipeProtocol.MaxBlockedEvents);
            Assert.NotEmpty(resp.BlockedEvents);
        }

        [Fact]
        public void WfpEngine_ConvertNtDevicePathToDosPath_AndCatchAllFilterTracking()
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [@"\Device\HarddiskVolume3"] = "C:",
                [@"\Device\HarddiskVolume4"] = "D:"
            };

            Assert.Equal(
                @"C:\Program Files\Google\Chrome\Application\chrome.exe",
                DataGuardWfpEngine.ConvertNtDevicePathToDosPath(@"\Device\HarddiskVolume3\Program Files\Google\Chrome\Application\chrome.exe", map));
            Assert.Equal(
                @"D:\Games\game.exe",
                DataGuardWfpEngine.ConvertNtDevicePathToDosPath(@"\Device\HarddiskVolume4\Games\game.exe", map));
            Assert.Equal(
                @"C:\AlreadyDos\app.exe",
                DataGuardWfpEngine.ConvertNtDevicePathToDosPath(@"C:\AlreadyDos\app.exe", map));
            Assert.Equal("", DataGuardWfpEngine.ConvertNtDevicePathToDosPath(@"\Device\Unknown\foo.exe", map));

            var backend = new FakeWfpBackend();
            var state = new DataGuardWfpFilterState();
            state.ApplyDiff(backend, new[] { @"C:\Apps\chrome.exe" }, allowEssentials: false);

            IReadOnlyList<ulong> catchAllIds = state.GetCatchAllFilterIds();
            Assert.NotEmpty(catchAllIds);
            Assert.All(catchAllIds, id => Assert.True(state.IsCatchAllFilterId(id)));
            Assert.False(state.IsCatchAllFilterId(999_999));
        }

        [Fact]
        public void AppResolver_FindMatchingAppEntry_MatchesByPathAttributionAndDisplayName()
        {
            var chrome = new DataGuardAppEntry
            {
                DisplayName = "Google Chrome",
                ProcessName = "chrome",
                ExecutablePath = @"C:\Program Files\Google\Chrome\Application\chrome.exe",
                IsAllowed = true
            };
            var spotify = new DataGuardAppEntry
            {
                DisplayName = "Spotify",
                ProcessName = "spotify",
                ExecutablePath = @"C:\Users\User\AppData\Roaming\Spotify\Spotify.exe",
                IsAllowed = false
            };
            var entries = new[] { chrome, spotify };

            // Exact executable path in AttributionId
            Assert.Same(chrome, DataGuardAppResolver.FindMatchingAppEntry("Chrome", @"C:\Program Files\Google\Chrome\Application\chrome.exe", entries));
            // Process name match
            Assert.Same(chrome, DataGuardAppResolver.FindMatchingAppEntry("chrome", "", entries));
            // Display name match
            Assert.Same(spotify, DataGuardAppResolver.FindMatchingAppEntry("Spotify", "", entries));
            // Unmatched app returns null
            Assert.Null(DataGuardAppResolver.FindMatchingAppEntry("UnknownApp", "UnknownPkg_1234", entries));
        }

        [Fact]
        public void MainWindow_DataGuardStateIntegrityAndUiFeatures_AreWired()
        {
            string root = RepoTestHelper.GetRepoRoot();
            string xaml = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "MainWindow.xaml"));
            string cs = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "MainWindow.xaml.cs"));

            // Req 1: Status formatter surfaces status.Message
            Assert.Contains("DataGuardStatusFormatter.FormatStatusText", cs);
            // Req 2: Transactional rollback helper on SyncAllowedAppsAsync failure
            Assert.Contains("RestoreDataGuardState", cs);
            // Req 4: Confirmation bar for Clear Allowed Apps
            Assert.Contains("x:Name=\"DataGuardClearConfirmBar\"", xaml);
            Assert.Contains("DataGuardClearConfirm_Click", cs);
            Assert.Contains("DataGuardClearCancel_Click", cs);
            // Req 5: Metered Wi-Fi badge and one-click prompt banner
            Assert.Contains("x:Name=\"DataGuardMeteredBadge\"", xaml);
            Assert.Contains("x:Name=\"DataGuardMeteredBanner\"", xaml);
            Assert.Contains("x:Name=\"WifiMeteredBadge\"", xaml);
            Assert.Contains("DataGuardMeteredEnable_Click", cs);
            // Req 7: Recent blocked-app feed with one-click Allow
            Assert.Contains("x:Name=\"DataGuardBlockedListView\"", xaml);
            Assert.Contains("DataGuardAllowBlockedApp_Click", cs);
            // Req 8: Inline Allow/Block button in WifiSessionAppsListView
            Assert.Contains("WifiSessionAppAction_Click", xaml);
            Assert.Contains("WifiSessionAppAction_Click", cs);
        }

        private sealed class FakeDuplexResponseStream : Stream
        {
            private readonly MemoryStream _writeSink = new MemoryStream();
            private readonly MemoryStream _readSource;
            private readonly Exception _readException;

            public FakeDuplexResponseStream(byte[] responseBytes)
            {
                _readSource = new MemoryStream(responseBytes, writable: false);
            }

            public FakeDuplexResponseStream(Exception readException)
            {
                _readException = readException;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => _readSource?.Length ?? 0;
            public override long Position
            {
                get => _readSource?.Position ?? 0;
                set => throw new NotSupportedException();
            }

            public override void Flush() { }
            public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (_readException != null) throw _readException;
                return _readSource.Read(buffer, offset, count);
            }

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (_readException != null) throw _readException;
                return _readSource.ReadAsync(buffer, cancellationToken);
            }

            public override void Write(byte[] buffer, int offset, int count) => _writeSink.Write(buffer, offset, count);

            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                _writeSink.Write(buffer.Span);
                return ValueTask.CompletedTask;
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    _writeSink.Dispose();
                    _readSource?.Dispose();
                }
                base.Dispose(disposing);
            }
        }

        private static byte[] BuildLengthPrefixedFrame(string utf8Payload)
        {
            byte[] payloadBytes = System.Text.Encoding.UTF8.GetBytes(utf8Payload);
            byte[] frame = new byte[4 + payloadBytes.Length];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0, 4), payloadBytes.Length);
            payloadBytes.CopyTo(frame, 4);
            return frame;
        }

        [Fact]
        public void WfpEngine_GeneratesUniquePerSessionProviderAndSubLayerKeys()
        {
            using var engine1 = new DataGuardWfpEngine(openNativeSession: false);
            using var engine2 = new DataGuardWfpEngine(openNativeSession: false);

            Assert.NotEqual(Guid.Empty, engine1.ProviderKey);
            Assert.NotEqual(Guid.Empty, engine1.SubLayerKey);
            Assert.NotEqual(engine1.ProviderKey, engine1.SubLayerKey);
            Assert.NotEqual(engine1.ProviderKey, engine2.ProviderKey);
            Assert.NotEqual(engine1.SubLayerKey, engine2.SubLayerKey);

            string root = RepoTestHelper.GetRepoRoot();
            string wfpCs = File.ReadAllText(Path.Combine(root, "IslandOS.AppCore", "DataGuardWfpEngine.cs"));
            Assert.Contains("FWPM_SESSION_FLAG_DYNAMIC", wfpCs);
            Assert.DoesNotContain("private static readonly Guid ProviderKey", wfpCs);
            Assert.DoesNotContain("private static readonly Guid SubLayerKey", wfpCs);
        }

        [Fact]
        public async Task PipeProtocol_ReadMessageAsync_WrapsJsonExceptionAsInvalidDataException()
        {
            byte[] malformedFrame = BuildLengthPrefixedFrame("{not valid json!!!");
            using var stream = new MemoryStream(malformedFrame);

            InvalidDataException ex = await Assert.ThrowsAsync<InvalidDataException>(
                () => DataGuardPipeProtocol.ReadMessageAsync<DataGuardResponse>(stream));

            Assert.IsType<System.Text.Json.JsonException>(ex.InnerException);
        }

        [Fact]
        public async Task SendSyncOverStreamLockedAsync_MalformedJsonOrJsonException_ReturnsFalseClearsIsBusyAndSetsOff()
        {
            var snapshot = DataGuardController.CreateSyncSnapshot(
                new[]
                {
                    new DataGuardAppEntry
                    {
                        Id = "app-1",
                        DisplayName = "Chrome",
                        ExecutablePath = @"C:\Program Files\Google\Chrome\Application\chrome.exe",
                        IsAllowed = true
                    }
                },
                allowEssentials: true);

            // 1. Malformed JSON payload over pipe stream (JsonException wrapped as InvalidDataException).
            using (var controller = new DataGuardController())
            {
                controller.SetStatusForTest(isEnabled: false, isHelperRunning: true, isBusy: true, message: "Applying Data Guard rules...");
                Assert.True(controller.CurrentStatus.IsBusy);

                using var malformedStream = new FakeDuplexResponseStream(BuildLengthPrefixedFrame("{\"ok\": tru"));
                bool result = await controller.SendSyncOverStreamLockedAsync(malformedStream, snapshot);

                Assert.False(result);
                DataGuardStatus status = controller.CurrentStatus;
                Assert.False(status.IsBusy);
                Assert.False(status.IsEnabled);
                Assert.False(status.IsHelperRunning);
                Assert.StartsWith("Off", status.Message, StringComparison.Ordinal);
                Assert.False(string.IsNullOrWhiteSpace(status.LastError));
            }

            // 2. Direct JsonException thrown during IPC read is also caught and clears IsBusy.
            using (var controller = new DataGuardController())
            {
                controller.SetStatusForTest(isEnabled: false, isHelperRunning: true, isBusy: true, message: "Applying Data Guard rules...");
                using var jsonErrorStream = new FakeDuplexResponseStream(new System.Text.Json.JsonException("Corrupt JSON token"));
                bool result = await controller.SendSyncOverStreamLockedAsync(jsonErrorStream, snapshot);

                Assert.False(result);
                DataGuardStatus status = controller.CurrentStatus;
                Assert.False(status.IsBusy);
                Assert.False(status.IsEnabled);
                Assert.False(status.IsHelperRunning);
                Assert.StartsWith("Off", status.Message, StringComparison.Ordinal);
                Assert.Contains("Corrupt JSON token", status.LastError, StringComparison.Ordinal);
            }
        }

        [Fact]
        public async Task DataGuardController_UsesCooperativeStopWithoutCrossIntegrityKill_AndLogsWarningOnTimeout()
        {
            string root = RepoTestHelper.GetRepoRoot();
            string controllerCs = File.ReadAllText(Path.Combine(root, "IslandOS.AppCore", "DataGuardController.cs"));

            // No cross-integrity helper.Kill calls anywhere in DataGuardController.
            Assert.DoesNotContain("helper.Kill(", controllerCs);
            // UAC Process.Start is offloaded via Task.Run.
            Assert.Contains("Task.Run(() => Process.Start(startInfo))", controllerCs);

            // Cooperative stop waits up to _stopTimeout and logs a warning if helper has not exited.
            var psi = OperatingSystem.IsWindows()
                ? new ProcessStartInfo("cmd.exe", "/c ping -n 10 127.0.0.1 >nul")
                : new ProcessStartInfo("/bin/sh", "-c \"sleep 10\"");
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;

            Process proc = Process.Start(psi);
            Assert.NotNull(proc);
            int pid = proc.Id;
            try
            {
                var warnings = new List<string>();
                using var controller = new DataGuardController(TimeSpan.FromMilliseconds(100))
                {
                    WarningLogger = msg => warnings.Add(msg)
                };

                controller.AttachHelperProcessMonitorForTest(proc, markEnabled: true);

                Stopwatch sw = Stopwatch.StartNew();
                await controller.DisableAsync();
                sw.Stop();

                Assert.False(controller.CurrentStatus.IsEnabled);
                Assert.False(controller.CurrentStatus.IsHelperRunning);
                Assert.False(controller.CurrentStatus.IsBusy);
                Assert.Single(warnings);
                Assert.Contains("did not exit within", warnings[0], StringComparison.OrdinalIgnoreCase);
                Assert.True(sw.ElapsedMilliseconds < 2000, $"Expected bounded stop wait, took {sw.ElapsedMilliseconds}ms.");
            }
            finally
            {
                try
                {
                    using Process cleanup = Process.GetProcessById(pid);
                    if (!cleanup.HasExited)
                    {
                        cleanup.Kill(entireProcessTree: true);
                        cleanup.WaitForExit(1000);
                    }
                }
                catch
                {
                }
            }
        }

        [Fact]
        public void SnapshotAppEntries_IsolatesAsyncSyncFromSubsequentUiMutations_AndMainWindowSnapshotsAllCalls()
        {
            var uiApps = new List<DataGuardAppEntry>
            {
                new DataGuardAppEntry
                {
                    Id = "chrome",
                    DisplayName = "Google Chrome",
                    ExecutablePath = @"C:\Program Files\Google\Chrome\Application\chrome.exe",
                    IsAllowed = true,
                    ResolvedExecutablePaths = new List<string>
                    {
                        @"C:\Program Files\Google\Chrome\Application\chrome.exe",
                        @"C:\Program Files\Google\Chrome\Application\chrome_proxy.exe"
                    }
                }
            };

            List<DataGuardAppEntry> snapshot = DataGuardController.SnapshotAppEntries(uiApps);

            // Mutate the original UI list and entry properties after snapshotting.
            uiApps[0].IsAllowed = false;
            uiApps[0].ResolvedExecutablePaths.Clear();
            uiApps.Add(new DataGuardAppEntry
            {
                Id = "discord",
                DisplayName = "Discord",
                ExecutablePath = @"C:\Apps\Discord\Discord.exe",
                IsAllowed = true
            });

            Assert.Single(snapshot);
            Assert.True(snapshot[0].IsAllowed);
            Assert.Equal(2, snapshot[0].ResolvedExecutablePaths.Count);

            // Verify MainWindow.xaml.cs never passes _dataGuardAllApps directly to EnableAsync or SyncAllowedAppsAsync.
            string root = RepoTestHelper.GetRepoRoot();
            string mainWindowCs = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "MainWindow.xaml.cs"));
            Assert.DoesNotContain("EnableAsync(_dataGuardAllApps", mainWindowCs);
            Assert.DoesNotContain("SyncAllowedAppsAsync(_dataGuardAllApps", mainWindowCs);
            Assert.Contains("SnapshotDataGuardApps()", mainWindowCs);
        }
    }
}

