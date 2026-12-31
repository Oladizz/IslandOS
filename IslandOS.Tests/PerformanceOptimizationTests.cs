using System;
using System.IO;
using IslandOS.UI;
using Xunit;

namespace IslandOS.Tests
{
    public sealed class PerformanceOptimizationTests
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
            string root = GetRepoRoot();
            string csproj = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "IslandOS.UI.csproj"));

            Assert.Contains("<PublishReadyToRun>true</PublishReadyToRun>", csproj);
            Assert.Contains("<TieredCompilation>true</TieredCompilation>", csproj);
            Assert.Contains("<TieredPGO>true</TieredPGO>", csproj);
            Assert.Contains("<ServerGarbageCollection>false</ServerGarbageCollection>", csproj);
            Assert.Contains("<RetainVMGarbageCollection>false</RetainVMGarbageCollection>", csproj);
            Assert.Contains("<GarbageCollectionAdaptationMode>1</GarbageCollectionAdaptationMode>", csproj);
            Assert.Contains("System.GC.ConserveMemory", csproj);
            Assert.Contains("System.GC.HighMemoryPercent", csproj);
        }

        [Fact]
        public void Installer_UsesImmediateRunRegistryInsteadOfDelayedStartupFolder()
        {
            string root = GetRepoRoot();
            string iss = File.ReadAllText(Path.Combine(root, "installer.iss"));

            Assert.Contains(@"Software\Microsoft\Windows\CurrentVersion\Run", iss);
            Assert.Contains("--startup", iss);
            Assert.Contains("[InstallDelete]", iss);
            Assert.Contains(@"{userstartup}\{#MyAppName}.lnk", iss);
            Assert.DoesNotContain(@"Name: ""{userstartup}\{#MyAppName}""", iss);
        }

        [Fact]
        public void Program_HasSingleInstanceMutexAndStartupFlag()
        {
            string root = GetRepoRoot();
            string programCs = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "Program.cs"));

            Assert.Contains("IslandOS_SingleInstance_Mutex_v1", programCs);
            Assert.Contains("--startup", programCs);
            Assert.Contains("IsAutoStartupLaunch", programCs);
        }

        [Fact]
        public void TinyAsrService_UsesLazyHttpAndDoesNotForceNativeLoadOnBoot()
        {
            string root = GetRepoRoot();
            string serviceCs = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "TinyAsrService.cs"));

            Assert.Contains("Lazy<HttpClient>", serviceCs);
            Assert.DoesNotContain("NativeInterop.islandos_asr_is_loaded()", serviceCs);
            Assert.Contains("TryUnloadModelsIfIdle", serviceCs);
        }

        [Fact]
        public void MainWindow_DefersExpandedStylingRemovesNoiseBitmapAndTrimsWorkingSet()
        {
            string root = GetRepoRoot();
            string mainWindowCs = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "MainWindow.xaml.cs"));

            Assert.DoesNotContain("_noiseBitmap", mainWindowCs);
            Assert.Contains("EnsureExpandedTreeStyled()", mainWindowCs);
            Assert.Contains("MemoryOptimizer.TrimWorkingSet", mainWindowCs);
            Assert.Contains("StartDeferredStartupAsync()", mainWindowCs);
        }

        [Fact]
        public void CargoToml_EnablesThinLtoAndSymbolStripping()
        {
            string root = GetRepoRoot();
            string cargoToml = File.ReadAllText(Path.Combine(root, "IslandOS.Core", "Cargo.toml"));

            Assert.Contains("[profile.release]", cargoToml);
            Assert.Contains("lto = \"thin\"", cargoToml);
            Assert.Contains("strip = \"symbols\"", cargoToml);
        }

        [Fact]
        public void ClipboardListView_WiresContainerContentChangingAndLoadsRealizedThumbnailsAsynchronously()
        {
            string root = GetRepoRoot();
            string mainWindowXaml = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "MainWindow.xaml"));
            string mainWindowCs = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "MainWindow.xaml.cs"));

            // XAML wires ContainerContentChanging on ClipboardListView
            Assert.Contains("x:Name=\"ClipboardListView\"", mainWindowXaml);
            Assert.Contains("ContainerContentChanging=\"ClipboardListView_ContainerContentChanging\"", mainWindowXaml);

            // Code-behind ignores recycled containers, deduplicates in-flight IDs, checks File.Exists via Task.Run,
            // and calls EnsureImagePreviewLoaded(imageFileVerified: true) via DispatcherQueue
            Assert.Contains("private void ClipboardListView_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)", mainWindowCs);
            Assert.Contains("if (args.InRecycleQueue) return;", mainWindowCs);
            Assert.Contains("_clipboardThumbnailsInFlight", mainWindowCs);
            Assert.Contains("item.EnsureImagePreviewLoaded(imageFileVerified: true);", mainWindowCs);

            // EnsureClipboardThumbnailsLoaded only queues realized containers instead of eagerly loading all items
            int start = mainWindowCs.IndexOf("private void EnsureClipboardThumbnailsLoaded()", StringComparison.Ordinal);
            Assert.True(start >= 0, "Could not locate EnsureClipboardThumbnailsLoaded.");
            int end = mainWindowCs.IndexOf("private void ReleaseHiddenClipboardThumbnails()", start, StringComparison.Ordinal);
            Assert.True(end > start, "Could not locate end of EnsureClipboardThumbnailsLoaded.");
            string methodBody = mainWindowCs.Substring(start, end - start);

            Assert.Contains("ContainerFromIndex(", methodBody);
            Assert.Contains("QueueClipboardThumbnailLoad(", methodBody);
            Assert.DoesNotContain(".EnsureImagePreviewLoaded()", methodBody);
        }

        [Fact]
        public void MediaHistoryUI_OffloadsDiskChecksAndAvoidsDuplicateRecalculateOnTabSwitch()
        {
            string root = GetRepoRoot();
            string mainWindowCs = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "MainWindow.xaml.cs"));

            // SelectTabUI avoids duplicate RecalculateTargetSize pass on Media switch
            int selectTabStart = mainWindowCs.IndexOf("private void SelectTabUI(string tag)", StringComparison.Ordinal);
            Assert.True(selectTabStart >= 0, "Could not locate SelectTabUI.");
            int selectTabEnd = mainWindowCs.IndexOf("private void SwitchTabsOnHoverToggle_Toggled", selectTabStart, StringComparison.Ordinal);
            Assert.True(selectTabEnd > selectTabStart, "Could not locate end of SelectTabUI.");
            string selectTabBody = mainWindowCs.Substring(selectTabStart, selectTabEnd - selectTabStart);

            Assert.Contains("RefreshMediaHistoryUI(recalculateSize: false);", selectTabBody);
            Assert.DoesNotContain("RefreshMediaHistoryUI();", selectTabBody);

            // RefreshMediaHistoryUI accepts recalculateSize = true, uses a render generation counter,
            // and omits synchronous File.Exists checks
            int refreshStart = mainWindowCs.IndexOf("private void RefreshMediaHistoryUI(bool recalculateSize = true)", StringComparison.Ordinal);
            Assert.True(refreshStart >= 0, "Could not locate RefreshMediaHistoryUI(bool recalculateSize = true).");
            int refreshEnd = mainWindowCs.IndexOf("private void HydrateMediaHistoryThumbnailsAsync(", refreshStart, StringComparison.Ordinal);
            Assert.True(refreshEnd > refreshStart, "Could not locate end of RefreshMediaHistoryUI.");
            string refreshBody = mainWindowCs.Substring(refreshStart, refreshEnd - refreshStart);

            Assert.DoesNotContain("File.Exists", refreshBody);
            Assert.Contains("_mediaHistoryRenderGeneration", refreshBody);
            Assert.Contains("if (recalculateSize && _isExpanded && _activeTab == \"Media\")", refreshBody);
            Assert.Contains("HydrateMediaHistoryThumbnailsAsync(renderGeneration, pendingThumbnails);", refreshBody);
        }
    }
}
