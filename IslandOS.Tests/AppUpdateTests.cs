using System;
using System.IO;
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
