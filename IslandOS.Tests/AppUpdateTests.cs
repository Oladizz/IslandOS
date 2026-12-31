using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using IslandOS.UI;
using Xunit;

namespace IslandOS.Tests
{
    public sealed class AppUpdateTests
    {
        private const string SampleSha256 = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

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

        [Fact]
        public void VersionParsingAndComparison_HandlesSemverAndBuildMetadata()
        {
            Assert.True(AppUpdatePolicy.TryParseVersion("1.0.42", out var v42));
            Assert.True(AppUpdatePolicy.TryParseVersion("v1.0.43+abc123", out var v43));
            Assert.True(AppUpdatePolicy.IsNewer(v42, v43));
            Assert.False(AppUpdatePolicy.IsNewer(v43, v42));
            Assert.False(AppUpdatePolicy.IsNewer(v42, new Version(1, 0, 42, 0)));
            Assert.Equal("1.0.43", AppUpdatePolicy.FormatVersion(v43));
        }

        [Theory]
        [InlineData("https://github.com/Oladizz/IslandOS/releases/download/latest/IslandOS-Setup.exe", true)]
        [InlineData("https://github.com/Oladizz/IslandOS/releases/download/v1.0.43/IslandOS-Setup.exe", true)]
        [InlineData("http://github.com/Oladizz/IslandOS/releases/download/latest/IslandOS-Setup.exe", false)]
        [InlineData("https://evil.example.com/Oladizz/IslandOS/releases/download/latest/IslandOS-Setup.exe", false)]
        [InlineData("https://github.com/OtherUser/IslandOS/releases/download/latest/IslandOS-Setup.exe", false)]
        [InlineData("https://github.com/Oladizz/IslandOS/releases/download/latest/IslandOS-Windows-App.zip", false)]
        [InlineData("https://github.com/Oladizz/IslandOS/releases/download/latest/../../evil.exe", false)]
        [InlineData("", false)]
        public void IsTrustedDownloadUrl_StrictlyValidatesHttpsRepoExe(string url, bool expected)
        {
            Assert.Equal(expected, AppUpdatePolicy.IsTrustedDownloadUrl(url));
        }

        [Fact]
        public void ParseManifest_ValidJson_SucceedsAndNormalizesSha256()
        {
            string json = $@"{{
                ""version"": ""1.0.50"",
                ""sha256"": ""{SampleSha256.ToUpperInvariant()}"",
                ""installerUrl"": ""https://github.com/Oladizz/IslandOS/releases/download/latest/IslandOS-Setup.exe"",
                ""commit"": ""deadbeef""
            }}";

            var manifest = AppUpdatePolicy.ParseManifest(json, out var version, out string error);
            Assert.NotNull(manifest);
            Assert.Equal("", error);
            Assert.Equal(new Version(1, 0, 50, 0), version);
            Assert.Equal(SampleSha256, manifest.Sha256);
        }

        [Theory]
        [InlineData("")]
        [InlineData("{not json}")]
        [InlineData("{\"version\":\"bad\",\"sha256\":\"0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef\",\"installerUrl\":\"https://github.com/Oladizz/IslandOS/releases/download/latest/IslandOS-Setup.exe\"}")]
        [InlineData("{\"version\":\"1.0.50\",\"sha256\":\"short\",\"installerUrl\":\"https://github.com/Oladizz/IslandOS/releases/download/latest/IslandOS-Setup.exe\"}")]
        [InlineData("{\"version\":\"1.0.50\",\"sha256\":\"0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef\",\"installerUrl\":\"https://evil.com/x.exe\"}")]
        public void ParseManifest_InvalidInputs_ReturnsNullWithError(string json)
        {
            var manifest = AppUpdatePolicy.ParseManifest(json, out _, out string error);
            Assert.Null(manifest);
            Assert.False(string.IsNullOrWhiteSpace(error));
        }

        [Fact]
        public void ShouldInstallPendingOnLaunch_PreventsLoopsAndRespectsGuards()
        {
            var current = new Version(1, 0, 40, 0);
            var pending = new PendingUpdateState
            {
                Version = "1.0.41",
                Sha256 = SampleSha256,
                InstallerPath = @"C:\Users\Test\AppData\Local\IslandOS\Updates\IslandOS-Setup-1.0.41.exe",
                LaunchInstallAttempts = 0
            };

            Assert.True(AppUpdatePolicy.ShouldInstallPendingOnLaunch(pending, current, isInstalledCopy: true, autoUpdateEnabled: true));
            Assert.False(AppUpdatePolicy.ShouldInstallPendingOnLaunch(pending, current, isInstalledCopy: false, autoUpdateEnabled: true));
            Assert.False(AppUpdatePolicy.ShouldInstallPendingOnLaunch(pending, current, isInstalledCopy: true, autoUpdateEnabled: false));
            Assert.False(AppUpdatePolicy.ShouldInstallPendingOnLaunch(pending, new Version(1, 0, 41, 0), isInstalledCopy: true, autoUpdateEnabled: true));

            pending.LaunchInstallAttempts = AppUpdatePolicy.MaxLaunchInstallAttempts;
            Assert.False(AppUpdatePolicy.ShouldInstallPendingOnLaunch(pending, current, isInstalledCopy: true, autoUpdateEnabled: true));
        }

        [Fact]
        public void BuildInstallerArguments_IncludesSilentFlagsAndOptionalRelaunch()
        {
            var relaunchArgs = AppUpdatePolicy.BuildInstallerArguments(relaunchAfterInstall: true);
            Assert.Contains("/VERYSILENT", relaunchArgs);
            Assert.Contains("/SUPPRESSMSGBOXES", relaunchArgs);
            Assert.Contains("/NORESTART", relaunchArgs);
            Assert.Contains("/CLOSEAPPLICATIONS", relaunchArgs);
            Assert.Contains("/RELAUNCH=1", relaunchArgs);

            var noRelaunchArgs = AppUpdatePolicy.BuildInstallerArguments(relaunchAfterInstall: false);
            Assert.DoesNotContain("/RELAUNCH=1", noRelaunchArgs);
        }

        [Fact]
        public void AutoUpdateWiring_IsPresentAcrossAppInstallerAndWorkflow()
        {
            string root = GetRepoRoot();
            string programCs = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "Program.cs"));
            string xaml = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "MainWindow.xaml"));
            string codeBehind = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "MainWindow.xaml.cs"));
            string iss = File.ReadAllText(Path.Combine(root, "installer.iss"));
            string workflow = File.ReadAllText(Path.Combine(root, ".github", "workflows", "build.yml"));

            Assert.Contains("TryApplyPendingUpdateOnLaunch", programCs);
            Assert.Contains("x:Name=\"CollapsedUpdateIndicator\"", xaml);
            Assert.Contains("x:Name=\"AutoUpdateToggle\"", xaml);
            Assert.Contains("x:Name=\"InstallUpdateBtn\"", xaml);
            Assert.Contains("InitializeAppUpdater()", codeBehind);
            Assert.Contains("ShouldRelaunchAfterSilentInstall", iss);
            Assert.Contains("update.json", workflow);
        }

        [Fact]
        public void ParseLaunchOptions_RecognizesSmokeTestAndStartupFlagsCaseInsensitively()
        {
            var empty = AppLaunchPolicy.ParseLaunchOptions(null);
            Assert.False(empty.IsSmokeTest);
            Assert.False(empty.IsAutoStartup);

            var smokeOnly = AppLaunchPolicy.ParseLaunchOptions(new[] { "--SMOKE-TEST" });
            Assert.True(smokeOnly.IsSmokeTest);
            Assert.False(smokeOnly.IsAutoStartup);

            var combined = AppLaunchPolicy.ParseLaunchOptions(new[] { "--startup", "--smoke-test" });
            Assert.True(combined.IsSmokeTest);
            Assert.True(combined.IsAutoStartup);
        }

        [Fact]
        public void TryAcquireSingleInstanceMutex_WaitsForExitingInstanceToRelease()
        {
            string mutexName = $"IslandOS_Test_Mutex_Release_{Guid.NewGuid():N}";
            using var acquiredByHolder = new ManualResetEventSlim(false);
            using var releaseSignal = new ManualResetEventSlim(false);
            using var holderDone = new ManualResetEventSlim(false);

            var holderThread = new Thread(() =>
            {
                using var holder = new Mutex(initiallyOwned: true, name: mutexName, out bool createdNew);
                Assert.True(createdNew);
                acquiredByHolder.Set();
                releaseSignal.Wait(TimeSpan.FromSeconds(5));
                holder.ReleaseMutex();
                holderDone.Set();
            })
            {
                IsBackground = true
            };
            holderThread.Start();
            Assert.True(acquiredByHolder.Wait(TimeSpan.FromSeconds(2)));

            _ = Task.Run(async () =>
            {
                await Task.Delay(150);
                releaseSignal.Set();
            });

            bool acquired = AppLaunchPolicy.TryAcquireSingleInstanceMutex(
                mutexName,
                waitTimeout: TimeSpan.FromSeconds(2),
                out Mutex relaunchedMutex,
                retryInterval: TimeSpan.FromMilliseconds(25));

            try
            {
                Assert.True(acquired);
                Assert.NotNull(relaunchedMutex);
            }
            finally
            {
                if (acquired && relaunchedMutex != null)
                {
                    try { relaunchedMutex.ReleaseMutex(); } catch { }
                    relaunchedMutex.Dispose();
                }
                releaseSignal.Set();
                holderDone.Wait(TimeSpan.FromSeconds(2));
            }
        }

        [Fact]
        public void TryAcquireSingleInstanceMutex_ReturnsFalseWhenHeldPastBoundedTimeout()
        {
            string mutexName = $"IslandOS_Test_Mutex_Held_{Guid.NewGuid():N}";
            using var acquiredByHolder = new ManualResetEventSlim(false);
            using var releaseSignal = new ManualResetEventSlim(false);
            using var holderDone = new ManualResetEventSlim(false);

            var holderThread = new Thread(() =>
            {
                using var holder = new Mutex(initiallyOwned: true, name: mutexName, out bool createdNew);
                Assert.True(createdNew);
                acquiredByHolder.Set();
                releaseSignal.Wait(TimeSpan.FromSeconds(5));
                holder.ReleaseMutex();
                holderDone.Set();
            })
            {
                IsBackground = true
            };
            holderThread.Start();
            Assert.True(acquiredByHolder.Wait(TimeSpan.FromSeconds(2)));

            var sw = Stopwatch.StartNew();
            bool acquired = AppLaunchPolicy.TryAcquireSingleInstanceMutex(
                mutexName,
                waitTimeout: TimeSpan.FromMilliseconds(150),
                out Mutex secondMutex,
                retryInterval: TimeSpan.FromMilliseconds(25));
            sw.Stop();

            try
            {
                Assert.False(acquired);
                Assert.Null(secondMutex);
                Assert.True(sw.ElapsedMilliseconds >= 100, $"Expected bounded wait before failing, elapsed {sw.ElapsedMilliseconds}ms.");
                Assert.True(sw.ElapsedMilliseconds < 2000, $"Wait exceeded bounded timeout unexpectedly ({sw.ElapsedMilliseconds}ms).");
            }
            finally
            {
                releaseSignal.Set();
                holderDone.Wait(TimeSpan.FromSeconds(2));
            }
        }

        [Fact]
        public void TryAcquireSingleInstanceMutex_RecoversFromAbandonedMutex()
        {
            string mutexName = $"IslandOS_Test_Mutex_Abandoned_{Guid.NewGuid():N}";
            using var acquiredByHolder = new ManualResetEventSlim(false);
            Mutex leakedHolder = null;

            var holderThread = new Thread(() =>
            {
                leakedHolder = new Mutex(initiallyOwned: true, name: mutexName, out bool createdNew);
                Assert.True(createdNew);
                acquiredByHolder.Set();
                // Exit thread without releasing mutex to simulate abnormal process exit.
            })
            {
                IsBackground = true
            };
            holderThread.Start();
            Assert.True(acquiredByHolder.Wait(TimeSpan.FromSeconds(2)));
            Assert.True(holderThread.Join(TimeSpan.FromSeconds(2)));

            bool acquired = AppLaunchPolicy.TryAcquireSingleInstanceMutex(
                mutexName,
                waitTimeout: TimeSpan.FromSeconds(1),
                out Mutex recoveredMutex,
                retryInterval: TimeSpan.FromMilliseconds(25));

            try
            {
                Assert.True(acquired);
                Assert.NotNull(recoveredMutex);
            }
            finally
            {
                if (acquired && recoveredMutex != null)
                {
                    try { recoveredMutex.ReleaseMutex(); } catch { }
                    recoveredMutex.Dispose();
                }
                try { leakedHolder?.Dispose(); } catch { }
            }
        }

        [Fact]
        public void RestartAndUpdate_FlushesJsonStoreBeforeLaunchingInstaller()
        {
            string root = GetRepoRoot();
            string codeBehind = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "MainWindow.xaml.cs"));

            int methodStart = codeBehind.IndexOf("private async void InstallUpdate_Click", StringComparison.Ordinal);
            Assert.True(methodStart >= 0, "InstallUpdate_Click handler not found.");

            int methodEnd = codeBehind.IndexOf("InitializeVoiceAndShellTimers", methodStart, StringComparison.Ordinal);
            Assert.True(methodEnd > methodStart);

            string methodBody = codeBehind.Substring(methodStart, methodEnd - methodStart);
            int flushIdx = methodBody.IndexOf("await _jsonStore.FlushAllAsync(TimeSpan.FromSeconds(3))", StringComparison.Ordinal);
            int launchIdx = methodBody.IndexOf("_appUpdateService.TryLaunchPendingUpdateNow", StringComparison.Ordinal);

            Assert.True(flushIdx >= 0, "Expected _jsonStore.FlushAllAsync in InstallUpdate_Click.");
            Assert.True(launchIdx >= 0, "Expected TryLaunchPendingUpdateNow in InstallUpdate_Click.");
            Assert.True(flushIdx < launchIdx, "JSON store must flush before spawning IslandOS-Setup.exe.");
        }

        [Fact]
        public void SmokeTestAndInstallerVerification_AreWiredAcrossAppInstallerAndWorkflow()
        {
            string root = GetRepoRoot();
            string programCs = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "Program.cs"));
            string appCs = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "App.xaml.cs"));
            string iss = File.ReadAllText(Path.Combine(root, "installer.iss"));
            string workflow = File.ReadAllText(Path.Combine(root, ".github", "workflows", "build.yml"));

            Assert.Contains("VerifyNativeCoreLoaded", programCs);
            Assert.Contains("if (!IsSmokeTest)", programCs);
            Assert.Contains("AppLaunchPolicy.TryAcquireSingleInstanceMutex", programCs);
            Assert.Contains("ScheduleSmokeTestExit", appCs);

            Assert.Contains("VersionInfoVersion={#MyAppVersion}", iss);
            Assert.DoesNotContain("Type: filesandordirs; Name: \"{app}\"", iss);
            Assert.Contains("Type: dirifempty; Name: \"{app}\"", iss);

            int smokeIdx = workflow.IndexOf("--smoke-test", StringComparison.Ordinal);
            int verifyIdx = workflow.IndexOf("Verify Installer Lifecycle", StringComparison.Ordinal);
            int versionedReleaseIdx = workflow.IndexOf("gh release create \"${RELEASE_TAG}\"", StringComparison.Ordinal);
            int releaseIdx = workflow.IndexOf("gh release create latest", StringComparison.Ordinal);
            Assert.True(smokeIdx >= 0, "Workflow must invoke IslandOS.exe --smoke-test.");
            Assert.True(verifyIdx > smokeIdx, "Installer lifecycle verification must run after smoke test.");
            Assert.True(versionedReleaseIdx > verifyIdx, "Installer lifecycle verification must run before versioned release publication.");
            Assert.True(releaseIdx > verifyIdx, "Installer lifecycle verification must run before gh release create latest.");
            Assert.Contains("unins000.exe", workflow);
            Assert.Contains("/RELAUNCH=1", workflow);
            Assert.Contains("islandos.log", workflow);
            Assert.Contains("launch.log", workflow);
        }

        [Fact]
        public void ParseManifest_VersionedImmutableInstallerUrl_Succeeds()
        {
            string json = $@"{{
                ""version"": ""1.0.110"",
                ""sha256"": ""{SampleSha256}"",
                ""installerUrl"": ""https://github.com/Oladizz/IslandOS/releases/download/v1.0.110/IslandOS-Setup.exe"",
                ""commit"": ""deadbeef""
            }}";

            var manifest = AppUpdatePolicy.ParseManifest(json, out var version, out string error);
            Assert.NotNull(manifest);
            Assert.Equal("", error);
            Assert.Equal(new Version(1, 0, 110, 0), version);
            Assert.Equal("https://github.com/Oladizz/IslandOS/releases/download/v1.0.110/IslandOS-Setup.exe", manifest.InstallerUrl);
        }

        [Fact]
        public void BuildWorkflow_PublishesImmutableVersionedReleasesWithLatestManifestPointer()
        {
            string root = GetRepoRoot();
            string workflow = File.ReadAllText(Path.Combine(root, ".github", "workflows", "build.yml"));

            // Concurrency guard serializes runs without canceling in-flight uploads.
            Assert.Contains("concurrency:", workflow);
            Assert.Contains("cancel-in-progress: false", workflow);
            Assert.DoesNotContain("cancel-in-progress: true", workflow);

            // Never delete the live latest release.
            Assert.DoesNotContain("gh release delete latest", workflow);

            // Publish an immutable versioned release containing installer, zip, and update.json.
            Assert.Contains("APP_VERSION=\"1.0.${{ github.run_number }}\"", workflow);
            Assert.Contains("RELEASE_TAG=\"v${APP_VERSION}\"", workflow);
            Assert.Contains("https://github.com/Oladizz/IslandOS/releases/download/${RELEASE_TAG}/IslandOS-Setup.exe", workflow);
            Assert.DoesNotContain("https://github.com/Oladizz/IslandOS/releases/download/latest/IslandOS-Setup.exe", workflow);
            Assert.Contains("gh release create \"${RELEASE_TAG}\"", workflow);
            Assert.Contains("\"IslandOS-Installer/IslandOS-Setup.exe\"", workflow);
            Assert.Contains("\"IslandOS-Windows-App.zip\"", workflow);
            Assert.Contains("\"update.json\"", workflow);

            // Update latest/update.json pointer only after the versioned release is created.
            Assert.Contains("gh release view latest", workflow);
            Assert.Contains("gh release upload latest update.json --clobber", workflow);

            int createVersionedIndex = workflow.IndexOf("gh release create \"${RELEASE_TAG}\"", StringComparison.Ordinal);
            int updateLatestIndex = workflow.IndexOf("gh release upload latest update.json --clobber", StringComparison.Ordinal);
            Assert.True(createVersionedIndex >= 0, "Expected versioned release creation command.");
            Assert.True(updateLatestIndex > createVersionedIndex, "latest/update.json must be updated only after the versioned release succeeds.");
        }
    }
}
