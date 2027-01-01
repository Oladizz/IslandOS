using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using IslandOS.UI;
using Xunit;

namespace IslandOS.Tests
{
    public sealed class AppUpdateTests
    {
        private const string SampleSha256 = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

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
            XDocument xaml = RepoTestHelper.LoadXml("IslandOS.UI", "MainWindow.xaml");
            var iss = RepoTestHelper.IniConfigDocument.Load("installer.iss");
            var workflow = RepoTestHelper.WorkflowConfigDocument.Load(".github", "workflows", "build.yml");

            RepoTestHelper.RequireByXName(xaml, "CollapsedUpdateIndicator");
            RepoTestHelper.RequireByXName(xaml, "AutoUpdateToggle");
            RepoTestHelper.RequireByXName(xaml, "InstallUpdateBtn");

            var runEntries = iss.GetParameterEntries("Run");
            Assert.Contains(runEntries, entry =>
                entry.TryGetValue("Check", out string check) &&
                string.Equals(check, "ShouldRelaunchAfterSilentInstall", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(iss.GetSectionLines("Code"), line =>
                line.Contains("ShouldRelaunchAfterSilentInstall", StringComparison.Ordinal));

            Assert.True(workflow.AnyRunLineContains("update.json"), "Expected build.yml to generate and publish update.json.");

            // Behavioral verification: applying a pending update on launch short-circuits UI start and releases the mutex.
            bool uiStarted = false;
            int releaseCount = 0;
            int exitCode = AppLaunchPolicy.ExecuteNormalLaunchLifecycle(
                new AppLaunchOptions { IsAutoStartup = false, IsSmokeTest = false },
                isPostUpdateRelaunch: false,
                tryAcquireSingleInstanceLock: _ => true,
                onSingleInstanceLockFailed: null,
                tryApplyPendingUpdateOnLaunch: () => true,
                onStartingUi: null,
                verifyNativeCoreLoaded: null,
                runUiApplication: () => uiStarted = true,
                hasSmokeTestFailed: () => false,
                onFatalException: null,
                releaseSingleInstanceLock: () => releaseCount++);

            Assert.Equal(0, exitCode);
            Assert.False(uiStarted);
            Assert.True(releaseCount >= 1);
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
                    UpdatesDirectoryOverride = tempDir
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
                    ProcessStartOverride = _ => false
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
        public async Task UpdateLifecycleOrdering_LockBeforeUpdate_FlushAndReleaseBeforeLaunch_GracefulInstaller()
        {
            // Requirement 1 & 2: Normal launch acquires single-instance lock before TryApplyPendingUpdateOnLaunch
            // and honors --post-update relaunch flag.
            var dispatch = AppLaunchPolicy.ResolveStartupRoute(new[] { "--post-update" });
            Assert.Equal(StartupRouteKind.NormalUi, dispatch.Route);
            Assert.True(dispatch.IsPostUpdateRelaunch);

            var launchSteps = new List<string>();
            bool sawWaitForRelaunch = false;
            int launchExit = AppLaunchPolicy.ExecuteNormalLaunchLifecycle(
                dispatch.LaunchOptions,
                dispatch.IsPostUpdateRelaunch,
                tryAcquireSingleInstanceLock: wait =>
                {
                    sawWaitForRelaunch = wait;
                    launchSteps.Add("acquire");
                    return true;
                },
                onSingleInstanceLockFailed: () => launchSteps.Add("lock-failed"),
                tryApplyPendingUpdateOnLaunch: () =>
                {
                    launchSteps.Add("apply-update");
                    return true;
                },
                onStartingUi: () => launchSteps.Add("start-ui"),
                verifyNativeCoreLoaded: () => launchSteps.Add("verify-native"),
                runUiApplication: () => launchSteps.Add("run-ui"),
                hasSmokeTestFailed: () => false,
                onFatalException: _ => launchSteps.Add("fatal"),
                releaseSingleInstanceLock: () => launchSteps.Add("release"));

            Assert.Equal(0, launchExit);
            Assert.True(sawWaitForRelaunch);
            Assert.Equal("acquire", launchSteps[0]);
            Assert.Equal("apply-update", launchSteps[1]);
            Assert.Contains("release", launchSteps);
            Assert.DoesNotContain("run-ui", launchSteps);

            // Requirement 3: Update install flushes JSON store and releases lock before launching installer,
            // and re-acquires lock if installer launch fails.
            var successSteps = new List<string>();
            bool launched = await ShellLifecycleCoordinator.ExecuteUpdateInstallSequenceAsync(
                flushJsonStoreAsync: () => { successSteps.Add("flush"); return Task.CompletedTask; },
                releaseSingleInstanceLock: () => successSteps.Add("release"),
                tryLaunchPendingUpdate: () => { successSteps.Add("launch"); return true; },
                shutdownAndExitAsync: () => { successSteps.Add("shutdown-exit"); return Task.CompletedTask; },
                reacquireSingleInstanceLock: () => successSteps.Add("reacquire"));
            Assert.True(launched);
            Assert.Equal(new[] { "flush", "release", "launch", "shutdown-exit" }, successSteps);

            var failSteps = new List<string>();
            bool failedLaunch = await ShellLifecycleCoordinator.ExecuteUpdateInstallSequenceAsync(
                flushJsonStoreAsync: () => { failSteps.Add("flush"); return Task.CompletedTask; },
                releaseSingleInstanceLock: () => failSteps.Add("release"),
                tryLaunchPendingUpdate: () => { failSteps.Add("launch"); return false; },
                shutdownAndExitAsync: () => { failSteps.Add("shutdown-exit"); return Task.CompletedTask; },
                reacquireSingleInstanceLock: () => failSteps.Add("reacquire"));
            Assert.False(failedLaunch);
            Assert.Equal(new[] { "flush", "release", "launch", "reacquire" }, failSteps);

            // Requirement 4: installer.iss uses graceful CloseApplications=yes and passes --post-update on silent relaunch.
            var iss = RepoTestHelper.IniConfigDocument.Load("installer.iss");
            Assert.Equal("yes", iss.GetKeyValue("Setup", "CloseApplications"));
            var runEntries = iss.GetParameterEntries("Run");
            Assert.Contains(runEntries, entry =>
                entry.TryGetValue("Parameters", out string parameters) &&
                string.Equals(parameters, "--post-update", StringComparison.Ordinal) &&
                entry.TryGetValue("Check", out string check) &&
                string.Equals(check, "ShouldRelaunchAfterSilentInstall", StringComparison.OrdinalIgnoreCase));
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
        public async Task RestartAndUpdate_FlushesJsonStoreBeforeLaunchingInstaller()
        {
            string tempDir = CreateTempUpdatesDir();
            try
            {
                string dataPath = Path.Combine(tempDir, "settings.json");
                using var jsonStore = new AsyncJsonStore(defaultDebounceDelay: TimeSpan.FromSeconds(10));
                jsonStore.ScheduleSave(dataPath, new Dictionary<string, bool> { ["AutoUpdate"] = true });

                // Before flush, debounced write has not hit disk yet.
                bool fileExistedAtLaunch = false;
                bool launched = await ShellLifecycleCoordinator.ExecuteUpdateInstallSequenceAsync(
                    flushJsonStoreAsync: () => jsonStore.FlushAllAsync(TimeSpan.FromSeconds(3)),
                    releaseSingleInstanceLock: () => { },
                    tryLaunchPendingUpdate: () =>
                    {
                        fileExistedAtLaunch = File.Exists(dataPath);
                        return true;
                    },
                    shutdownAndExitAsync: () => Task.CompletedTask,
                    reacquireSingleInstanceLock: () => { });

                Assert.True(launched);
                Assert.True(fileExistedAtLaunch, "JSON store must flush pending debounced writes before spawning IslandOS-Setup.exe.");
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        [Fact]
        public void SmokeTestAndInstallerVerification_AreWiredAcrossAppInstallerAndWorkflow()
        {
            // Behavioral smoke-test lifecycle: skips pending update apply, verifies native core, schedules smoke exit.
            bool pendingUpdateChecked = false;
            bool nativeCoreVerified = false;
            bool uiRan = false;
            int exitCode = AppLaunchPolicy.ExecuteNormalLaunchLifecycle(
                new AppLaunchOptions { IsSmokeTest = true, IsAutoStartup = false },
                isPostUpdateRelaunch: false,
                tryAcquireSingleInstanceLock: _ => true,
                onSingleInstanceLockFailed: null,
                tryApplyPendingUpdateOnLaunch: () => { pendingUpdateChecked = true; return true; },
                onStartingUi: null,
                verifyNativeCoreLoaded: () => nativeCoreVerified = true,
                runUiApplication: () => uiRan = true,
                hasSmokeTestFailed: () => false,
                onFatalException: null,
                releaseSingleInstanceLock: null);

            Assert.Equal(0, exitCode);
            Assert.False(pendingUpdateChecked);
            Assert.True(nativeCoreVerified);
            Assert.True(uiRan);
            Assert.True(AppLaunchPolicy.ShouldScheduleSmokeTestExit(isSmokeTest: true));
            Assert.False(AppLaunchPolicy.ShouldScheduleSmokeTestExit(isSmokeTest: false));

            // Structured installer.iss checks
            var iss = RepoTestHelper.IniConfigDocument.Load("installer.iss");
            Assert.Equal("{#MyAppVersion}", iss.GetKeyValue("Setup", "VersionInfoVersion"));
            var uninstallEntries = iss.GetParameterEntries("UninstallDelete");
            Assert.DoesNotContain(uninstallEntries, entry =>
                entry.TryGetValue("Type", out string t) && string.Equals(t, "filesandordirs", StringComparison.OrdinalIgnoreCase) &&
                entry.TryGetValue("Name", out string n) && string.Equals(n, "{app}", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(uninstallEntries, entry =>
                entry.TryGetValue("Type", out string t) && string.Equals(t, "dirifempty", StringComparison.OrdinalIgnoreCase) &&
                entry.TryGetValue("Name", out string n) && string.Equals(n, "{app}", StringComparison.OrdinalIgnoreCase));

            // Structured build.yml checks
            var workflow = RepoTestHelper.WorkflowConfigDocument.Load(".github", "workflows", "build.yml");
            var smokeStep = workflow.FindStepContainingRunText("--smoke-test");
            var verifyStep = workflow.FindStepByName("Verify Installer Lifecycle");
            var versionedReleaseStep = workflow.FindStepContainingRunText("gh release create \"${RELEASE_TAG}\"");
            var latestReleaseStep = workflow.FindStepContainingRunText("gh release create latest");

            Assert.True(smokeStep != null, "Workflow must invoke IslandOS.exe --smoke-test.");
            Assert.True(verifyStep != null, "Workflow must include 'Verify Installer Lifecycle' step.");
            Assert.True(versionedReleaseStep != null, "Workflow must create versioned release.");
            Assert.True(latestReleaseStep != null, "Workflow must manage latest manifest release.");
            Assert.True(verifyStep.OrderIndex > smokeStep.OrderIndex, "Installer lifecycle verification must run after smoke test.");
            Assert.True(versionedReleaseStep.OrderIndex > verifyStep.OrderIndex, "Installer lifecycle verification must run before versioned release publication.");
            Assert.True(latestReleaseStep.OrderIndex > verifyStep.OrderIndex, "Installer lifecycle verification must run before gh release create latest.");
            Assert.Contains("unins000.exe", verifyStep.RunScript);
            Assert.Contains("/RELAUNCH=1", verifyStep.RunScript);
            Assert.Contains("islandos.log", verifyStep.RunScript);
            Assert.Contains("launch.log", verifyStep.RunScript);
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
            var workflow = RepoTestHelper.WorkflowConfigDocument.Load(".github", "workflows", "build.yml");

            // Concurrency guard serializes runs without canceling in-flight uploads.
            Assert.True(workflow.Concurrency.TryGetValue("cancel-in-progress", out string cancelInProgress),
                "Expected concurrency.cancel-in-progress in build.yml.");
            Assert.Equal("false", cancelInProgress);

            // Never delete the live latest release.
            Assert.False(workflow.AnyRunLineContains("gh release delete latest"),
                "Workflow must never delete the live latest release.");

            // Publish an immutable versioned release containing installer, zip, and update.json.
            var manifestStep = workflow.FindStepContainingRunText("https://github.com/Oladizz/IslandOS/releases/download/${RELEASE_TAG}/IslandOS-Setup.exe");
            Assert.True(manifestStep != null, "Expected manifest generation step referencing versioned ${RELEASE_TAG} installer URL.");
            Assert.Contains("APP_VERSION=\"1.0.${{ github.run_number }}\"", manifestStep.RunScript);
            Assert.Contains("RELEASE_TAG=\"v${APP_VERSION}\"", manifestStep.RunScript);
            Assert.False(workflow.AnyRunLineContains("https://github.com/Oladizz/IslandOS/releases/download/latest/IslandOS-Setup.exe"),
                "Manifest must not point to mutable latest/IslandOS-Setup.exe URL.");

            var publishVersionedStep = workflow.FindStepContainingRunText("gh release create \"${RELEASE_TAG}\"");
            Assert.True(publishVersionedStep != null, "Expected versioned release creation step.");
            Assert.Contains("\"IslandOS-Installer/IslandOS-Setup.exe\"", publishVersionedStep.RunScript);
            Assert.Contains("\"IslandOS-Windows-App.zip\"", publishVersionedStep.RunScript);
            Assert.Contains("\"update.json\"", publishVersionedStep.RunScript);

            // Update latest/update.json pointer only after the versioned release is created.
            var updateLatestStep = workflow.FindStepContainingRunText("gh release upload latest update.json --clobber");
            Assert.True(updateLatestStep != null, "Expected latest manifest pointer update step.");
            Assert.Contains("gh release view latest", updateLatestStep.RunScript);
            Assert.True(updateLatestStep.OrderIndex > publishVersionedStep.OrderIndex,
                "latest/update.json must be updated only after the versioned release succeeds.");
        }

        private sealed class DelegateHttpMessageHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

            public DelegateHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
            {
                _handler = handler;
            }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                return _handler(request, cancellationToken);
            }
        }

        [Fact]
        public async Task CheckAndDownloadAsync_ProxyFailure_FallsBackToDirectHandlerAndVerifiesDownload()
        {
            string tempDir = CreateTempUpdatesDir();
            try
            {
                byte[] installerBytes = Encoding.UTF8.GetBytes("fake-installer-binary-payload-v1.0.99");
                string expectedSha = ComputeSha256Hex(installerBytes);
                string installerUrl = "https://github.com/Oladizz/IslandOS/releases/download/v1.0.99/IslandOS-Setup.exe";
                string manifestJson = $@"{{
                    ""version"": ""1.0.99"",
                    ""sha256"": ""{expectedSha}"",
                    ""installerUrl"": ""{installerUrl}""
                }}";

                int proxyCalls = 0;
                int directCalls = 0;

                using var proxyHandler = new DelegateHttpMessageHandler((_, _) =>
                {
                    proxyCalls++;
                    throw new HttpRequestException("Simulated stale Windows proxy failure");
                });
                using var directHandler = new DelegateHttpMessageHandler((req, _) =>
                {
                    directCalls++;
                    if (req.RequestUri?.AbsoluteUri == AppUpdatePolicy.ManifestUrl)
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
                });

                using var svc = new AppUpdateService(new Version(1, 0, 50, 0), isInstalledCopy: true, proxyHandler, directHandler)
                {
                    UpdatesDirectoryOverride = tempDir
                };

                var status = await svc.CheckAndDownloadAsync(manual: true);

                Assert.Equal(UpdateStage.ReadyToInstall, status.Stage);
                Assert.Equal("1.0.99", status.AvailableVersion);
                Assert.Equal(2, proxyCalls);
                Assert.Equal(2, directCalls);
                Assert.True(File.Exists(Path.Combine(tempDir, "pending-update.json")));
                Assert.True(File.Exists(Path.Combine(tempDir, "IslandOS-Setup-1.0.99.exe")));
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        [Fact]
        public async Task CheckAndDownloadAsync_Sha256Mismatch_DiscardsTempFileAndPublishesFailedStatus()
        {
            string tempDir = CreateTempUpdatesDir();
            try
            {
                byte[] installerBytes = Encoding.UTF8.GetBytes("corrupted-payload");
                string installerUrl = "https://github.com/Oladizz/IslandOS/releases/download/v1.0.99/IslandOS-Setup.exe";
                string manifestJson = $@"{{
                    ""version"": ""1.0.99"",
                    ""sha256"": ""{SampleSha256}"",
                    ""installerUrl"": ""{installerUrl}""
                }}";

                using var svc = new AppUpdateService(new Version(1, 0, 50, 0), isInstalledCopy: true)
                {
                    UpdatesDirectoryOverride = tempDir,
                    HttpGetOverride = (url, _) =>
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
                Assert.Contains("checksum mismatch", status.Message, StringComparison.OrdinalIgnoreCase);
                Assert.Empty(Directory.GetFiles(tempDir, "*.tmp"));
                Assert.Empty(Directory.GetFiles(tempDir, "*.exe"));
                Assert.False(File.Exists(Path.Combine(tempDir, "pending-update.json")));
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        [Fact]
        public async Task CheckAndDownloadAsync_WhenDataGuardActive_FormatsDataGuardBlockedMessage()
        {
            using var svc = new AppUpdateService(new Version(1, 0, 50, 0), isInstalledCopy: true)
            {
                IsDataGuardActive = () => true,
                HttpGetOverride = (_, _) => throw new HttpRequestException("Blocked by firewall")
            };

            var status = await svc.CheckAndDownloadAsync(manual: true);

            Assert.Equal(UpdateStage.Failed, status.Stage);
            Assert.Contains("Blocked by Data Guard", status.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void TryApplyPendingUpdateOnLaunch_IncrementsAttemptCounterBeforeLaunchingAndCleansUpStaleOrCorrupt()
        {
            string tempDir = CreateTempUpdatesDir();
            try
            {
                byte[] installerBytes = Encoding.UTF8.GetBytes("valid-installer-bytes");
                string sha = ComputeSha256Hex(installerBytes);
                string installerPath = Path.Combine(tempDir, "IslandOS-Setup-1.0.60.exe");
                string pendingPath = Path.Combine(tempDir, "pending-update.json");
                File.WriteAllBytes(installerPath, installerBytes);

                var pending = new PendingUpdateState
                {
                    Version = "1.0.60",
                    Sha256 = sha,
                    InstallerPath = installerPath,
                    LaunchInstallAttempts = 0
                };
                File.WriteAllText(pendingPath, System.Text.Json.JsonSerializer.Serialize(pending, AppUpdateJsonContext.Default.PendingUpdateState));

                int persistedAttemptsAtLaunchTime = -1;
                string launchedPath = null;
                bool relaunchFlag = false;

                bool launched = AppUpdateService.TryApplyPendingUpdateOnLaunch(
                    detectInstalledCopy: () => true,
                    readAutoUpdateSetting: () => true,
                    getCurrentVersion: () => new Version(1, 0, 50, 0),
                    updatesDirectory: tempDir,
                    launchInstaller: (path, relaunch) =>
                    {
                        launchedPath = path;
                        relaunchFlag = relaunch;
                        var onDisk = System.Text.Json.JsonSerializer.Deserialize(
                            File.ReadAllText(pendingPath),
                            AppUpdateJsonContext.Default.PendingUpdateState);
                        persistedAttemptsAtLaunchTime = onDisk.LaunchInstallAttempts;
                        return true;
                    });

                Assert.True(launched);
                Assert.Equal(installerPath, launchedPath);
                Assert.True(relaunchFlag);
                Assert.Equal(1, persistedAttemptsAtLaunchTime);

                // Stale pending update (current version already >= pending version) is cleaned up without launching.
                bool staleLaunched = AppUpdateService.TryApplyPendingUpdateOnLaunch(
                    detectInstalledCopy: () => true,
                    readAutoUpdateSetting: () => true,
                    getCurrentVersion: () => new Version(1, 0, 60, 0),
                    updatesDirectory: tempDir,
                    launchInstaller: (_, _) => true);

                Assert.False(staleLaunched);
                Assert.False(File.Exists(pendingPath));
                Assert.False(File.Exists(installerPath));

                // Corrupted SHA-256 on launch is rejected and cleaned up.
                File.WriteAllBytes(installerPath, Encoding.UTF8.GetBytes("tampered-bytes"));
                pending.LaunchInstallAttempts = 0;
                File.WriteAllText(pendingPath, System.Text.Json.JsonSerializer.Serialize(pending, AppUpdateJsonContext.Default.PendingUpdateState));

                bool corruptLaunched = AppUpdateService.TryApplyPendingUpdateOnLaunch(
                    detectInstalledCopy: () => true,
                    readAutoUpdateSetting: () => true,
                    getCurrentVersion: () => new Version(1, 0, 50, 0),
                    updatesDirectory: tempDir,
                    launchInstaller: (_, _) => true);

                Assert.False(corruptLaunched);
                Assert.False(File.Exists(pendingPath));
                Assert.False(File.Exists(installerPath));
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        [Fact]
        public void SmokeTestTabSequence_CoversAllElevenTabsWithoutDuplicates()
        {
            string[] sequence = AppLaunchPolicy.SmokeTestTabSequence;

            Assert.Equal(11, sequence.Length);
            Assert.Equal(sequence.Length, sequence.Distinct(StringComparer.Ordinal).Count());

            foreach (string expectedTab in DeferredTabPanelCoordinator.PanelMap.Keys)
            {
                Assert.Contains(expectedTab, sequence);
            }

            Assert.True(AppLaunchPolicy.SmokeTestInitialSettleDelay > TimeSpan.Zero);
            Assert.True(AppLaunchPolicy.SmokeTestStepDelay > TimeSpan.Zero);
            Assert.True(AppLaunchPolicy.SmokeTestCollapseSettleDelay > TimeSpan.Zero);
        }

        [Fact]
        public void SmokeTestCompletedMarker_IsSafeForCiErrorRegexAndCheckedInBuildWorkflow()
        {
            string marker = AppLaunchPolicy.SmokeTestCompletedMarker;
            Assert.False(string.IsNullOrWhiteSpace(marker));
            Assert.DoesNotMatch("FATAL ERROR|UnhandledException|Exception|failed", marker);

            string workflowPath = Path.Combine(RepoTestHelper.GetRepoRoot(), ".github", "workflows", "build.yml");
            string workflowContent = File.ReadAllText(workflowPath);
            Assert.Contains("Smoke test completed cleanly", workflowContent, StringComparison.Ordinal);
        }
    }
}
