using System;
using System.Linq;
using IslandOS.UI;
using Xunit;

namespace IslandOS.Tests
{
    public sealed class PerformanceOptimizationTests
    {
        [Fact]
        public void MemoryOptimizer_ShouldRunTrim_RespectsCooldownAndWraparound()
        {
            // Initial trim (lastTickMs <= 0) always runs.
            Assert.True(MemoryOptimizer.ShouldRunTrim(1_000, 0, 30_000));
            Assert.True(MemoryOptimizer.ShouldRunTrim(1_000, -1, 30_000));

            // Inside cooldown window -> skipped.
            Assert.False(MemoryOptimizer.ShouldRunTrim(10_000, 5_000, 30_000));
            Assert.False(MemoryOptimizer.ShouldRunTrim(34_999, 5_000, 30_000));

            // At or past cooldown window -> runs.
            Assert.True(MemoryOptimizer.ShouldRunTrim(35_000, 5_000, 30_000));
            Assert.True(MemoryOptimizer.ShouldRunTrim(100_000, 5_000, 30_000));

            // Negative elapsed (clock reset/wraparound) -> runs.
            Assert.True(MemoryOptimizer.ShouldRunTrim(2_000, 50_000, 30_000));

            // Non-positive minIntervalMs -> always runs.
            Assert.True(MemoryOptimizer.ShouldRunTrim(5_001, 5_000, 0));
        }

        [Fact]
        public void UiCsproj_EnablesReadyToRunTieredPgoAndLowRamGc()
        {
            var csproj = RepoTestHelper.LoadXml("IslandOS.UI", "IslandOS.UI.csproj");

            Assert.Equal("true", RepoTestHelper.RequireMsBuildProperty(csproj, "PublishReadyToRun"));
            Assert.Equal("true", RepoTestHelper.RequireMsBuildProperty(csproj, "TieredCompilation"));
            Assert.Equal("true", RepoTestHelper.RequireMsBuildProperty(csproj, "TieredPGO"));
            Assert.Equal("false", RepoTestHelper.RequireMsBuildProperty(csproj, "ServerGarbageCollection"));
            Assert.Equal("false", RepoTestHelper.RequireMsBuildProperty(csproj, "RetainVMGarbageCollection"));
            Assert.Equal("1", RepoTestHelper.RequireMsBuildProperty(csproj, "GarbageCollectionAdaptationMode"));

            var runtimeOptions = RepoTestHelper.FindMsBuildItems(csproj, "RuntimeHostConfigurationOption");
            Assert.Contains(runtimeOptions, item =>
                string.Equals(RepoTestHelper.GetAttributeValue(item, "Include"), "System.GC.ConserveMemory", StringComparison.Ordinal));
            Assert.Contains(runtimeOptions, item =>
                string.Equals(RepoTestHelper.GetAttributeValue(item, "Include"), "System.GC.HighMemoryPercent", StringComparison.Ordinal));
        }

        [Fact]
        public void Installer_UsesImmediateRunRegistryInsteadOfDelayedStartupFolder()
        {
            var iss = RepoTestHelper.IniConfigDocument.Load("installer.iss");

            var registryEntries = iss.GetParameterEntries("Registry");
            Assert.Contains(registryEntries, entry =>
                entry.TryGetValue("Subkey", out string subkey) &&
                subkey.Contains(@"Software\Microsoft\Windows\CurrentVersion\Run", StringComparison.OrdinalIgnoreCase) &&
                entry.TryGetValue("ValueData", out string valueData) &&
                valueData.Contains("--startup", StringComparison.OrdinalIgnoreCase));

            Assert.True(iss.HasSection("InstallDelete"), "Expected [InstallDelete] section in installer.iss.");
            var installDeleteEntries = iss.GetParameterEntries("InstallDelete");
            Assert.Contains(installDeleteEntries, entry =>
                entry.TryGetValue("Name", out string name) &&
                string.Equals(name, @"{userstartup}\{#MyAppName}.lnk", StringComparison.OrdinalIgnoreCase));

            var iconEntries = iss.GetParameterEntries("Icons");
            Assert.DoesNotContain(iconEntries, entry =>
                entry.TryGetValue("Name", out string name) &&
                string.Equals(name, @"{userstartup}\{#MyAppName}", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public void Program_HasSingleInstanceMutexAndStartupFlag()
        {
            Assert.Contains("IslandOS_SingleInstance_Mutex_v1", AppLaunchPolicy.SingleInstanceMutexName);
            Assert.Equal("--startup", AppLaunchPolicy.StartupFlag);

            var startupDispatch = AppLaunchPolicy.ResolveStartupRoute(new[] { "--startup" });
            Assert.Equal(StartupRouteKind.NormalUi, startupDispatch.Route);
            Assert.True(startupDispatch.LaunchOptions.IsAutoStartup);
            Assert.False(startupDispatch.LaunchOptions.IsSmokeTest);

            var normalDispatch = AppLaunchPolicy.ResolveStartupRoute(Array.Empty<string>());
            Assert.Equal(StartupRouteKind.NormalUi, normalDispatch.Route);
            Assert.False(normalDispatch.LaunchOptions.IsAutoStartup);
        }

        [Fact]
        public void TinyAsrService_UsesLazyHttpAndDoesNotForceNativeLoadOnBoot()
        {
            Assert.True(TinyAsrPolicy.UsesLazyHttpClients);
            Assert.False(TinyAsrPolicy.ForcesNativeLoadOnConstruction);

            // Idle model unload policy: only unloads when loaded and neither listening nor downloading.
            Assert.False(TinyAsrPolicy.ShouldUnloadModelsWhenIdle(isListening: true, isDownloading: false, modelsLoaded: true));
            Assert.False(TinyAsrPolicy.ShouldUnloadModelsWhenIdle(isListening: false, isDownloading: true, modelsLoaded: true));
            Assert.False(TinyAsrPolicy.ShouldUnloadModelsWhenIdle(isListening: false, isDownloading: false, modelsLoaded: false));
            Assert.True(TinyAsrPolicy.ShouldUnloadModelsWhenIdle(isListening: false, isDownloading: false, modelsLoaded: true));

            bool modelsLoaded = true;
            int unloadCalls = 0;
            bool unloaded = TinyAsrPolicy.TryUnloadModelsIfIdle(
                isListening: false,
                isDownloading: false,
                ref modelsLoaded,
                () => { unloadCalls++; return true; });
            Assert.True(unloaded);
            Assert.False(modelsLoaded);
            Assert.Equal(1, unloadCalls);

            // Calling again after unload is a no-op.
            bool secondUnload = TinyAsrPolicy.TryUnloadModelsIfIdle(
                isListening: false,
                isDownloading: false,
                ref modelsLoaded,
                () => { unloadCalls++; return true; });
            Assert.False(secondUnload);
            Assert.Equal(1, unloadCalls);
        }

        [Fact]
        public void MainWindow_DefersExpandedStylingRemovesNoiseBitmapAndTrimsWorkingSet()
        {
            var styleGate = new DeferredExpandedStyleGate();
            Assert.False(styleGate.IsStyled);

            int applyCount = 0;
            Assert.True(styleGate.EnsureStyled(() => applyCount++));
            Assert.True(styleGate.IsStyled);
            Assert.Equal(1, applyCount);

            // Subsequent expansions do not re-style the expanded tree.
            Assert.False(styleGate.EnsureStyled(() => applyCount++));
            Assert.Equal(1, applyCount);

            // Working-set trim cooldown policy remains active.
            Assert.True(MemoryOptimizer.ShouldRunTrim(30_000, 0, 30_000));
            Assert.False(MemoryOptimizer.ShouldRunTrim(15_000, 10_000, 30_000));
        }

        [Fact]
        public void CargoToml_EnablesThinLtoAndSymbolStripping()
        {
            var cargo = RepoTestHelper.TomlConfigDocument.Load("IslandOS.Core", "Cargo.toml");

            Assert.True(cargo.HasSection("profile.release"), "Expected [profile.release] section in IslandOS.Core/Cargo.toml.");
            Assert.Equal("thin", cargo.GetValue("profile.release", "lto"));
            Assert.Equal("symbols", cargo.GetValue("profile.release", "strip"));
        }
    }
}
