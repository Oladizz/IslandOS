using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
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
        public void HasPostUpdateRelaunchArg_DetectsFlagCaseInsensitively()
        {
            Assert.False(AppUpdatePolicy.HasPostUpdateRelaunchArg(null));
            Assert.False(AppUpdatePolicy.HasPostUpdateRelaunchArg(Array.Empty<string>()));
            Assert.False(AppUpdatePolicy.HasPostUpdateRelaunchArg(new[] { "--startup" }));
            Assert.True(AppUpdatePolicy.HasPostUpdateRelaunchArg(new[] { "--post-update" }));
            Assert.True(AppUpdatePolicy.HasPostUpdateRelaunchArg(new[] { "--startup", "--POST-UPDATE" }));
        }

        [Fact]
        public void SingleInstanceLock_ImmediateAcquireFailsWhenHeld_BoundedWaitSucceedsOnRelease()
        {
            string mutexName = $"Local\\IslandOS_Test_Mutex_{Guid.NewGuid():N}";
            using var holderReady = new ManualResetEventSlim(false);
            using var releaseHolder = new ManualResetEventSlim(false);
            using var holderDone = new ManualResetEventSlim(false);

            var holderThread = new Thread(() =>
            {
                using var holderLock = new SingleInstanceLock(mutexName);
                Assert.True(holderLock.TryAcquire(TimeSpan.Zero));
                holderReady.Set();
                releaseHolder.Wait(TimeSpan.FromSeconds(5));
                holderLock.Release();
                holderDone.Set();
            })
            {
                IsBackground = true
            };
            holderThread.Start();
            Assert.True(holderReady.Wait(TimeSpan.FromSeconds(5)));

            try
            {
                // Normal launch (no retry window) exits immediately while another instance holds the lock.
                using var secondInstance = new SingleInstanceLock(mutexName);
                Assert.False(secondInstance.TryAcquire(TimeSpan.Zero));

                // Bounded wait times out cleanly if the mutex is never released within the window.
                using var timedOutInstance = new SingleInstanceLock(mutexName);
                Assert.False(timedOutInstance.TryAcquire(TimeSpan.FromMilliseconds(120)));

                // Post-update relaunch waits and acquires once the exiting instance releases the mutex.
                _ = Task.Run(async () =>
                {
                    await Task.Delay(150);
                    releaseHolder.Set();
                });

                using var relaunchedInstance = new SingleInstanceLock(mutexName);
                Assert.True(relaunchedInstance.TryAcquire(TimeSpan.FromSeconds(3)));
                Assert.True(relaunchedInstance.IsOwned);

                // Release and re-acquire cycle (used when installer launch fails) works cleanly.
                relaunchedInstance.Release();
                Assert.False(relaunchedInstance.IsOwned);
                Assert.True(relaunchedInstance.TryAcquire(TimeSpan.Zero));
                Assert.True(relaunchedInstance.IsOwned);
            }
            finally
            {
                releaseHolder.Set();
                holderDone.Wait(TimeSpan.FromSeconds(5));
            }
        }

        [Fact]
        public async Task CheckAndDownloadAsync_BackgroundNetworkError_DeletesTmpAndResetsStageToIdle()
        {
            string tempDir = CreateTempUpdatesDir();
            try
            {
                using var svc = new AppUpdateService(new Version(1, 0, 40, 0), isInstalledCopy: true)
                {
                    UpdatesDirectoryOverride = tempDir
                };

                string installerUrl = "https://github.com/Oladizz/IslandOS/releases/download/latest/IslandOS-Setup.exe";
                string manifestJson = $@"{{
                    ""version"": ""1.0.50"",
                    ""sha256"": ""{SampleSha256}"",
                    ""installerUrl"": ""{installerUrl}""
                }}";

                svc.HttpGetOverride = (url, ct) =>
                {
                    if (url == AppUpdatePolicy.ManifestUrl)
                    {
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent(manifestJson, Encoding.UTF8, "application/json")
                        });
                    }

                    // Stream that writes partial bytes (creating the .tmp file) and then fails with a network error.
                    var failingContent = new StreamContent(new PartialThenThrowStream(new byte[] { 1, 2, 3, 4 }, new HttpRequestException("Simulated connection reset")));
                    failingContent.Headers.ContentLength = 1024;
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = failingContent
                    });
                };

                var status = await svc.CheckAndDownloadAsync(manual: false);

                Assert.Equal(UpdateStage.Idle, status.Stage);
                Assert.Equal(UpdateStage.Idle, svc.CurrentStatus.Stage);
                Assert.Empty(Directory.GetFiles(tempDir, "*.tmp"));
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        [Fact]
        public async Task CheckAndDownloadAsync_BackgroundErrorWithExistingValidPending_ResetsToReadyToInstall()
        {
            string tempDir = CreateTempUpdatesDir();
            try
            {
                byte[] existingBytes = Encoding.UTF8.GetBytes("valid-existing-installer-1.0.45");
                string existingPath = Path.Combine(tempDir, "IslandOS-Setup-1.0.45.exe");
                File.WriteAllBytes(existingPath, existingBytes);
                string existingSha = ComputeSha256Hex(existingBytes);

                using var svc = new AppUpdateService(new Version(1, 0, 40, 0), isInstalledCopy: true)
                {
                    UpdatesDirectoryOverride = tempDir,
                    SignatureVerifyOverride = _ => true
                };
                svc.SetPendingUpdateForTest(new PendingUpdateState
                {
                    Version = "1.0.45",
                    Sha256 = existingSha,
                    InstallerPath = existingPath,
                    DownloadedAtUtc = DateTime.UtcNow
                });

                string installerUrl = "https://github.com/Oladizz/IslandOS/releases/download/latest/IslandOS-Setup.exe";
                string manifestJson = $@"{{
                    ""version"": ""1.0.50"",
                    ""sha256"": ""{SampleSha256}"",
                    ""installerUrl"": ""{installerUrl}""
                }}";

                svc.HttpGetOverride = (url, ct) =>
                {
                    if (url == AppUpdatePolicy.ManifestUrl)
                    {
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent(manifestJson, Encoding.UTF8, "application/json")
                        });
                    }

                    var failingContent = new StreamContent(new PartialThenThrowStream(new byte[] { 9, 8, 7 }, new HttpRequestException("Simulated timeout")));
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = failingContent
                    });
                };

                var status = await svc.CheckAndDownloadAsync(manual: false);

                Assert.Equal(UpdateStage.ReadyToInstall, status.Stage);
                Assert.Equal("1.0.45", status.AvailableVersion);
                Assert.Empty(Directory.GetFiles(tempDir, "*.tmp"));
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        [Fact]
        public async Task CheckAndDownloadAsync_CancellationDuringDownload_DeletesTmpAndResetsStage()
        {
            string tempDir = CreateTempUpdatesDir();
            try
            {
                using var svc = new AppUpdateService(new Version(1, 0, 40, 0), isInstalledCopy: true)
                {
                    UpdatesDirectoryOverride = tempDir
                };
                using var cts = new CancellationTokenSource();

                string installerUrl = "https://github.com/Oladizz/IslandOS/releases/download/latest/IslandOS-Setup.exe";
                string manifestJson = $@"{{
                    ""version"": ""1.0.50"",
                    ""sha256"": ""{SampleSha256}"",
                    ""installerUrl"": ""{installerUrl}""
                }}";

                svc.HttpGetOverride = (url, ct) =>
                {
                    if (url == AppUpdatePolicy.ManifestUrl)
                    {
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent(manifestJson, Encoding.UTF8, "application/json")
                        });
                    }

                    var cancelingStream = new PartialThenCancelStream(new byte[] { 5, 6, 7 }, cts);
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StreamContent(cancelingStream)
                    });
                };

                var status = await svc.CheckAndDownloadAsync(manual: false, cts.Token);

                Assert.Equal(UpdateStage.Idle, status.Stage);
                Assert.Empty(Directory.GetFiles(tempDir, "*.tmp"));
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        [Fact]
        public void TryLaunchPendingUpdateNow_OnLaunchFailureOrException_ResetsStageToReadyToInstall()
        {
            string tempDir = CreateTempUpdatesDir();
            try
            {
                byte[] installerBytes = Encoding.UTF8.GetBytes("fake-installer-payload");
                string installerPath = Path.Combine(tempDir, "IslandOS-Setup-1.0.50.exe");
                File.WriteAllBytes(installerPath, installerBytes);
                string sha = ComputeSha256Hex(installerBytes);

                using var svc = new AppUpdateService(new Version(1, 0, 40, 0), isInstalledCopy: true)
                {
                    UpdatesDirectoryOverride = tempDir,
                    ProcessStartOverride = _ => false,
                    SignatureVerifyOverride = _ => true
                };
                svc.SetPendingUpdateForTest(new PendingUpdateState
                {
                    Version = "1.0.50",
                    Sha256 = sha,
                    InstallerPath = installerPath
                });

                bool started = svc.TryLaunchPendingUpdateNow(out string err);
                Assert.False(started);
                Assert.False(string.IsNullOrWhiteSpace(err));
                Assert.Equal(UpdateStage.ReadyToInstall, svc.CurrentStatus.Stage);
                Assert.Equal(err, svc.CurrentStatus.Message);

                // Also verify exception path resets stage out of Installing.
                svc.ProcessStartOverride = _ => throw new InvalidOperationException("Simulated launch error");
                bool startedAfterEx = svc.TryLaunchPendingUpdateNow(out string exErr);
                Assert.False(startedAfterEx);
                Assert.Contains("Simulated launch error", exErr);
                Assert.Equal(UpdateStage.ReadyToInstall, svc.CurrentStatus.Stage);
                Assert.Equal(exErr, svc.CurrentStatus.Message);
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        [Fact]
        public void TryLaunchPendingUpdateNow_OnVerificationFailure_ResetsStageToIdle()
        {
            string tempDir = CreateTempUpdatesDir();
            try
            {
                string installerPath = Path.Combine(tempDir, "IslandOS-Setup-1.0.50.exe");
                File.WriteAllBytes(installerPath, Encoding.UTF8.GetBytes("corrupted-bytes"));

                using var svc = new AppUpdateService(new Version(1, 0, 40, 0), isInstalledCopy: true)
                {
                    UpdatesDirectoryOverride = tempDir
                };
                svc.SetPendingUpdateForTest(new PendingUpdateState
                {
                    Version = "1.0.50",
                    Sha256 = SampleSha256,
                    InstallerPath = installerPath
                });

                bool started = svc.TryLaunchPendingUpdateNow(out string err);
                Assert.False(started);
                Assert.Contains("verification", err, StringComparison.OrdinalIgnoreCase);
                Assert.Equal(UpdateStage.Idle, svc.CurrentStatus.Stage);
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        [Fact]
        public void LaunchInstallerProcess_OnElevationRequiredError_RetriesWithUseShellExecute()
        {
            var attempts = new List<ProcessStartInfo>();

            bool launched = AppUpdateService.LaunchInstallerProcess(
                @"C:\Updates\IslandOS-Setup-1.0.50.exe",
                relaunchAfterInstall: true,
                startOverride: psi =>
                {
                    attempts.Add(psi);
                    if (attempts.Count == 1)
                    {
                        throw new Win32Exception(740); // ERROR_ELEVATION_REQUIRED
                    }
                    return true;
                });

            Assert.True(launched);
            Assert.Equal(2, attempts.Count);
            Assert.False(attempts[0].UseShellExecute);
            Assert.True(attempts[1].UseShellExecute);
            Assert.Equal("runas", attempts[1].Verb);
            Assert.Contains("/VERYSILENT", attempts[1].Arguments);
            Assert.Contains("/RELAUNCH=1", attempts[1].Arguments);
        }

        [Fact]
        public void LaunchInstallerProcess_OnNonElevationWin32Error_DoesNotRetry()
        {
            int attempts = 0;

            var ex = Assert.Throws<Win32Exception>(() =>
                AppUpdateService.LaunchInstallerProcess(
                    @"C:\Updates\IslandOS-Setup-1.0.50.exe",
                    relaunchAfterInstall: true,
                    startOverride: _ =>
                    {
                        attempts++;
                        throw new Win32Exception(2); // ERROR_FILE_NOT_FOUND
                    }));

            Assert.Equal(2, ex.NativeErrorCode);
            Assert.Equal(1, attempts);
        }

        [Fact]
        public void UpdateLifecycleOrdering_LockBeforeUpdate_FlushAndReleaseBeforeLaunch_GracefulInstaller()
        {
            string root = GetRepoRoot();
            string programCs = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "Program.cs"));
            string codeBehind = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "MainWindow.xaml.cs"));
            string iss = File.ReadAllText(Path.Combine(root, "installer.iss"));

            // Requirement 1 & 2: Program.Main acquires single-instance lock before TryApplyPendingUpdateOnLaunch.
            int mainIdx = programCs.IndexOf("static void Main(", StringComparison.Ordinal);
            Assert.True(mainIdx >= 0);
            string mainBody = programCs.Substring(mainIdx);
            int lockIdx = mainBody.IndexOf("TryAcquireSingleInstanceLock(", StringComparison.Ordinal);
            int applyIdx = mainBody.IndexOf("TryApplyPendingUpdateOnLaunch(", StringComparison.Ordinal);
            Assert.True(lockIdx >= 0 && applyIdx > lockIdx, "Program.Main must acquire single-instance lock before TryApplyPendingUpdateOnLaunch.");
            Assert.Contains("HasPostUpdateRelaunchArg", mainBody);
            Assert.Contains("ReleaseSingleInstanceLock()", mainBody);

            // Requirement 3: InstallUpdate_Click flushes JSON store and releases mutex before TryLaunchPendingUpdateNow.
            int clickIdx = codeBehind.IndexOf("private void InstallUpdate_Click(", StringComparison.Ordinal);
            Assert.True(clickIdx >= 0);
            int clickEnd = codeBehind.IndexOf("// 12. VOICE TYPING", clickIdx, StringComparison.Ordinal);
            string clickBody = codeBehind.Substring(clickIdx, clickEnd - clickIdx);
            int flushIdx = clickBody.IndexOf("_jsonStore.FlushAllAsync(", StringComparison.Ordinal);
            int releaseIdx = clickBody.IndexOf("Program.ReleaseSingleInstanceLock()", StringComparison.Ordinal);
            int launchIdx = clickBody.IndexOf("_appUpdateService.TryLaunchPendingUpdateNow(", StringComparison.Ordinal);
            int reacquireIdx = clickBody.IndexOf("Program.TryAcquireSingleInstanceLock()", StringComparison.Ordinal);
            Assert.True(flushIdx >= 0 && releaseIdx > flushIdx && launchIdx > releaseIdx,
                "InstallUpdate_Click must flush JSON store and release single-instance lock before launching installer.");
            Assert.True(reacquireIdx > launchIdx,
                "InstallUpdate_Click must re-acquire single-instance lock if installer launch returns false.");

            // Requirement 4: installer.iss uses graceful CloseApplications=yes and passes --post-update on silent relaunch.
            Assert.Contains("CloseApplications=yes", iss);
            Assert.DoesNotContain("CloseApplications=force", iss);
            Assert.Contains("Parameters: \"--post-update\"", iss);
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

            int methodStart = codeBehind.IndexOf("private void InstallUpdate_Click", StringComparison.Ordinal);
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
            Assert.Contains("TryAcquireSingleInstanceLock", programCs);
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


        private static string CreateTempUpdatesDir()
        {
            string dir = Path.Combine(Path.GetTempPath(), "IslandOS_UpdateTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void TryDeleteDirectory(string dir)
        {
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            }
            catch { }
        }

        private static string ComputeSha256Hex(byte[] data)
        {
            using var sha = SHA256.Create();
            return Convert.ToHexString(sha.ComputeHash(data)).ToLowerInvariant();
        }

        private sealed class PartialThenThrowStream : Stream
        {
            private readonly byte[] _chunk;
            private readonly Exception _exception;
            private bool _sentChunk;

            public PartialThenThrowStream(byte[] chunk, Exception exception)
            {
                _chunk = chunk;
                _exception = exception;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (!_sentChunk)
                {
                    _sentChunk = true;
                    int len = Math.Min(count, _chunk.Length);
                    Buffer.BlockCopy(_chunk, 0, buffer, offset, len);
                    return len;
                }
                throw _exception;
            }
        }

        private sealed class PartialThenCancelStream : Stream
        {
            private readonly byte[] _chunk;
            private readonly CancellationTokenSource _cts;
            private bool _sentChunk;

            public PartialThenCancelStream(byte[] chunk, CancellationTokenSource cts)
            {
                _chunk = chunk;
                _cts = cts;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (!_sentChunk)
                {
                    _sentChunk = true;
                    int len = Math.Min(count, _chunk.Length);
                    Buffer.BlockCopy(_chunk, 0, buffer, offset, len);
                    return len;
                }
                _cts.Cancel();
                _cts.Token.ThrowIfCancellationRequested();
                return 0;
            }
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

        [Fact]
        public void ManifestUrl_TargetsLatestImmutableReleaseRedirect()
        {
            Assert.Equal(
                "https://github.com/Oladizz/IslandOS/releases/latest/download/update.json",
                AppUpdatePolicy.ManifestUrl);
        }

        [Theory]
        [InlineData("CN=Oladizz, O=Oladizz, C=US", "AABBCCDD", null, true)]
        [InlineData("CN=IslandOS, L=Seattle, C=US", "AABBCCDD", null, true)]
        [InlineData("CN=\"Oladizz\", O=Example", "AABBCCDD", null, true)]
        [InlineData("CN=Oladizz, O=Oladizz", "AA:BB:CC:DD", "aabbccdd", true)]
        [InlineData("CN=Oladizz, O=Oladizz", "AABBCCDD", "11223344", false)]
        [InlineData("CN=OladizzEvil, C=US", "AABBCCDD", null, false)]
        [InlineData("CN=Attacker, OU=Oladizz, C=US", "AABBCCDD", null, false)]
        [InlineData("", "AABBCCDD", null, false)]
        public void IsTrustedSignerCertificate_ValidatesPublisherRdnAndOptionalThumbprint(
            string subject,
            string thumbprint,
            string expectedThumbprint,
            bool expected)
        {
            Assert.Equal(expected, AppUpdatePolicy.IsTrustedSignerCertificate(subject, thumbprint, expectedThumbprint));
        }

        [Fact]
        public async Task CheckAndDownloadAsync_SignatureVerificationFailsWithMatchingSha256_DiscardsDownloadAndFails()
        {
            string tempDir = CreateTempUpdatesDir();
            try
            {
                byte[] installerBytes = Encoding.UTF8.GetBytes("unsigned-installer-with-valid-sha256");
                string matchingSha = ComputeSha256Hex(installerBytes);
                string installerUrl = "https://github.com/Oladizz/IslandOS/releases/download/v1.0.50/IslandOS-Setup.exe";
                string manifestJson = $@"{{
                    ""version"": ""1.0.50"",
                    ""sha256"": ""{matchingSha}"",
                    ""installerUrl"": ""{installerUrl}""
                }}";

                using var svc = new AppUpdateService(new Version(1, 0, 40, 0), isInstalledCopy: true)
                {
                    UpdatesDirectoryOverride = tempDir,
                    SignatureVerifyOverride = _ => false,
                    HttpGetOverride = (url, ct) =>
                    {
                        if (url == AppUpdatePolicy.ManifestUrl)
                        {
                            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                            {
                                Content = new StringContent(manifestJson, Encoding.UTF8, "application/json")
                            });
                        }

                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new ByteArrayContent(installerBytes)
                        });
                    }
                };

                var status = await svc.CheckAndDownloadAsync(manual: true);

                Assert.Equal(UpdateStage.Failed, status.Stage);
                Assert.Contains("signature", status.Message, StringComparison.OrdinalIgnoreCase);
                Assert.Empty(Directory.GetFiles(tempDir));
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        [Fact]
        public async Task CheckAndDownloadAsync_ValidSha256AndSignature_StagesPendingUpdate()
        {
            string tempDir = CreateTempUpdatesDir();
            try
            {
                byte[] installerBytes = Encoding.UTF8.GetBytes("signed-installer-payload");
                string matchingSha = ComputeSha256Hex(installerBytes);
                string installerUrl = "https://github.com/Oladizz/IslandOS/releases/download/v1.0.51/IslandOS-Setup.exe";
                string manifestJson = $@"{{
                    ""version"": ""1.0.51"",
                    ""sha256"": ""{matchingSha}"",
                    ""installerUrl"": ""{installerUrl}""
                }}";

                using var svc = new AppUpdateService(new Version(1, 0, 40, 0), isInstalledCopy: true)
                {
                    UpdatesDirectoryOverride = tempDir,
                    SignatureVerifyOverride = _ => true,
                    HttpGetOverride = (url, ct) =>
                    {
                        if (url == AppUpdatePolicy.ManifestUrl)
                        {
                            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                            {
                                Content = new StringContent(manifestJson, Encoding.UTF8, "application/json")
                            });
                        }

                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new ByteArrayContent(installerBytes)
                        });
                    }
                };

                var status = await svc.CheckAndDownloadAsync(manual: true);

                Assert.Equal(UpdateStage.ReadyToInstall, status.Stage);
                Assert.Equal("1.0.51", status.AvailableVersion);
                Assert.True(File.Exists(Path.Combine(tempDir, "IslandOS-Setup-1.0.51.exe")));
                Assert.True(File.Exists(Path.Combine(tempDir, "pending-update.json")));
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        [Fact]
        public void LoadExistingPendingState_SignatureVerificationFailsWithMatchingSha256_CleansUpAndStaysIdle()
        {
            string tempDir = CreateTempUpdatesDir();
            try
            {
                byte[] installerBytes = Encoding.UTF8.GetBytes("tampered-unsigned-pending-installer");
                string installerPath = Path.Combine(tempDir, "IslandOS-Setup-1.0.52.exe");
                File.WriteAllBytes(installerPath, installerBytes);
                string matchingSha = ComputeSha256Hex(installerBytes);

                string pendingJson = System.Text.Json.JsonSerializer.Serialize(new PendingUpdateState
                {
                    Version = "1.0.52",
                    Sha256 = matchingSha,
                    InstallerPath = installerPath,
                    DownloadedAtUtc = DateTime.UtcNow
                });
                File.WriteAllText(Path.Combine(tempDir, "pending-update.json"), pendingJson);

                using var svc = new AppUpdateService(new Version(1, 0, 40, 0), isInstalledCopy: true)
                {
                    UpdatesDirectoryOverride = tempDir,
                    SignatureVerifyOverride = _ => false
                };

                svc.LoadExistingPendingState();

                Assert.Equal(UpdateStage.Idle, svc.CurrentStatus.Stage);
                Assert.False(File.Exists(installerPath));
                Assert.False(File.Exists(Path.Combine(tempDir, "pending-update.json")));
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        [Fact]
        public void TryLaunchPendingUpdateNow_SignatureVerificationFailsWithMatchingSha256_RefusesLaunchAndCleansUp()
        {
            string tempDir = CreateTempUpdatesDir();
            try
            {
                byte[] installerBytes = Encoding.UTF8.GetBytes("unsigned-installer-bytes");
                string installerPath = Path.Combine(tempDir, "IslandOS-Setup-1.0.53.exe");
                File.WriteAllBytes(installerPath, installerBytes);
                string matchingSha = ComputeSha256Hex(installerBytes);

                bool processStarted = false;
                using var svc = new AppUpdateService(new Version(1, 0, 40, 0), isInstalledCopy: true)
                {
                    UpdatesDirectoryOverride = tempDir,
                    SignatureVerifyOverride = _ => false,
                    ProcessStartOverride = _ =>
                    {
                        processStarted = true;
                        return true;
                    }
                };
                svc.SetPendingUpdateForTest(new PendingUpdateState
                {
                    Version = "1.0.53",
                    Sha256 = matchingSha,
                    InstallerPath = installerPath
                });

                bool started = svc.TryLaunchPendingUpdateNow(out string err);

                Assert.False(started);
                Assert.False(processStarted);
                Assert.Contains("signature", err, StringComparison.OrdinalIgnoreCase);
                Assert.Equal(UpdateStage.Idle, svc.CurrentStatus.Stage);
                Assert.False(File.Exists(installerPath));
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        [Fact]
        public void TryApplyPendingUpdateOnLaunchCore_SignatureVerificationFailsWithMatchingSha256_RefusesLaunchAndCleansUp()
        {
            string tempDir = CreateTempUpdatesDir();
            try
            {
                byte[] installerBytes = Encoding.UTF8.GetBytes("unsigned-launch-installer");
                string installerPath = Path.Combine(tempDir, "IslandOS-Setup-1.0.54.exe");
                File.WriteAllBytes(installerPath, installerBytes);
                string matchingSha = ComputeSha256Hex(installerBytes);

                string pendingJson = System.Text.Json.JsonSerializer.Serialize(new PendingUpdateState
                {
                    Version = "1.0.54",
                    Sha256 = matchingSha,
                    InstallerPath = installerPath,
                    DownloadedAtUtc = DateTime.UtcNow
                });
                File.WriteAllText(Path.Combine(tempDir, "pending-update.json"), pendingJson);

                bool launched = false;
                bool result = AppUpdateService.TryApplyPendingUpdateOnLaunchCore(
                    tempDir,
                    new Version(1, 0, 40, 0),
                    signatureVerifier: _ => false,
                    startOverride: _ =>
                    {
                        launched = true;
                        return true;
                    });

                Assert.False(result);
                Assert.False(launched);
                Assert.False(File.Exists(installerPath));
                Assert.False(File.Exists(Path.Combine(tempDir, "pending-update.json")));
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        [Fact]
        public void TryApplyPendingUpdateOnLaunchCore_ValidSha256AndSignature_LaunchesInstaller()
        {
            string tempDir = CreateTempUpdatesDir();
            try
            {
                byte[] installerBytes = Encoding.UTF8.GetBytes("signed-launch-installer");
                string installerPath = Path.Combine(tempDir, "IslandOS-Setup-1.0.55.exe");
                File.WriteAllBytes(installerPath, installerBytes);
                string matchingSha = ComputeSha256Hex(installerBytes);

                string pendingJson = System.Text.Json.JsonSerializer.Serialize(new PendingUpdateState
                {
                    Version = "1.0.55",
                    Sha256 = matchingSha,
                    InstallerPath = installerPath,
                    DownloadedAtUtc = DateTime.UtcNow
                });
                File.WriteAllText(Path.Combine(tempDir, "pending-update.json"), pendingJson);

                ProcessStartInfo launchedPsi = null;
                bool result = AppUpdateService.TryApplyPendingUpdateOnLaunchCore(
                    tempDir,
                    new Version(1, 0, 40, 0),
                    signatureVerifier: _ => true,
                    startOverride: psi =>
                    {
                        launchedPsi = psi;
                        return true;
                    });

                Assert.True(result);
                Assert.NotNull(launchedPsi);
                Assert.Equal(installerPath, launchedPsi.FileName);
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        [Fact]
        public void VerifyAuthenticodeSignature_UnsignedFile_ReturnsFalse()
        {
            string tempDir = CreateTempUpdatesDir();
            try
            {
                string unsignedFile = Path.Combine(tempDir, "unsigned.exe");
                File.WriteAllBytes(unsignedFile, Encoding.UTF8.GetBytes("not-a-signed-pe"));
                Assert.False(AppUpdateService.VerifyAuthenticodeSignature(unsignedFile));
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        [Fact]
        public void BuildWorkflowAndInstaller_EnforceCodeSigningChecksumsAndSlsaAttestations()
        {
            string root = GetRepoRoot();
            string iss = File.ReadAllText(Path.Combine(root, "installer.iss"));
            string workflow = File.ReadAllText(Path.Combine(root, ".github", "workflows", "build.yml"));

            // Inno Setup signs both installer and uninstaller.
            Assert.Contains("SignTool=signtool", iss);
            Assert.Contains("SignedUninstaller=yes", iss);

            // Release job permissions include OIDC + attestations.
            Assert.Contains("id-token: write", workflow);
            Assert.Contains("attestations: write", workflow);

            // Signing, verification, SHA256SUMS.txt, and SLSA attestations are wired in order.
            int prepareIdx = workflow.IndexOf("Prepare Code Signing Certificate", StringComparison.Ordinal);
            int signBinariesIdx = workflow.IndexOf("Sign Application Binaries", StringComparison.Ordinal);
            int innoIdx = workflow.IndexOf("Build Setup Wizard (Inno Setup)", StringComparison.Ordinal);
            int verifySigIdx = workflow.IndexOf("Verify Authenticode Signatures", StringComparison.Ordinal);
            int packageIdx = workflow.IndexOf("Package Standalone Zip & Generate Update Manifest", StringComparison.Ordinal);
            int attestIdx = workflow.IndexOf("actions/attest-build-provenance", StringComparison.Ordinal);
            int publishIdx = workflow.IndexOf("Publish Versioned Release", StringComparison.Ordinal);

            Assert.True(prepareIdx >= 0, "Expected code-signing certificate preparation step.");
            Assert.True(signBinariesIdx > prepareIdx, "Application binaries must be signed after certificate prep.");
            Assert.True(innoIdx > signBinariesIdx, "Inno Setup must build after application binaries are signed.");
            Assert.True(verifySigIdx > innoIdx, "Signature verification must run after Inno Setup builds the installer.");
            Assert.True(packageIdx > verifySigIdx, "Zip packaging must run after signature verification.");
            Assert.True(attestIdx > packageIdx, "SLSA provenance attestation must run after packaging.");
            Assert.True(publishIdx > attestIdx, "Release publishing must run after provenance attestation.");

            Assert.Contains("WINDOWS_SIGNING_CERT_BASE64", workflow);
            Assert.Contains("/Ssigntool=", workflow);
            Assert.Contains("verify /pa /v", workflow);
            Assert.Contains("IslandOS-Release\\IslandOS.exe", workflow);
            Assert.Contains("IslandOS-Release\\islandos_core.dll", workflow);
            Assert.Contains("IslandOS-Installer\\IslandOS-Setup.exe", workflow);
            Assert.Contains("SHA256SUMS.txt", workflow);
        }
    }
}
