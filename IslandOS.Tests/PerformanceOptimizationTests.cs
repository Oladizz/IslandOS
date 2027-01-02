using System.IO;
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

        [Fact]
        public void ClipboardListView_WiresContainerContentChangingAndLoadsRealizedThumbnailsAsynchronously()
        {
            string root = RepoTestHelper.GetRepoRoot();
            string mainWindowXaml = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "MainWindow.xaml"));
            string mainWindowCs = RepoTestHelper.ReadAllMainWindowSources();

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
            string root = RepoTestHelper.GetRepoRoot();
            string mainWindowCs = RepoTestHelper.ReadAllMainWindowSources();

            // SelectTabUI avoids duplicate RecalculateTargetSize pass on Media switch
            int selectTabStart = mainWindowCs.IndexOf("private void SelectTabUI(string tag)", StringComparison.Ordinal);
            Assert.True(selectTabStart >= 0, "Could not locate SelectTabUI.");
            int braceOpen = mainWindowCs.IndexOf('{', selectTabStart);
            Assert.True(braceOpen > selectTabStart, "Could not locate opening brace of SelectTabUI.");
            int depth = 0;
            int selectTabEnd = -1;
            for (int i = braceOpen; i < mainWindowCs.Length; i++)
            {
                if (mainWindowCs[i] == '{') depth++;
                else if (mainWindowCs[i] == '}')
                {
                    depth--;
                    if (depth == 0)
                    {
                        selectTabEnd = i + 1;
                        break;
                    }
                }
            }
            Assert.True(selectTabEnd > braceOpen, "Could not locate closing brace of SelectTabUI.");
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

        [Fact]
        public void UiCsproj_UpgradesToWindowsAppSdk16WithPartialIlTrimmingAndNotifyIconRooting()
        {
            var csproj = RepoTestHelper.LoadXml("IslandOS.UI", "IslandOS.UI.csproj");

            Assert.Equal("true", RepoTestHelper.RequireMsBuildProperty(csproj, "SelfContained"));
            Assert.Equal("None", RepoTestHelper.RequireMsBuildProperty(csproj, "WindowsPackageType"));
            Assert.Equal("true", RepoTestHelper.RequireMsBuildProperty(csproj, "WindowsAppSDKSelfContained"));
            Assert.Equal("true", RepoTestHelper.RequireMsBuildProperty(csproj, "PublishReadyToRun"));
            Assert.Equal("true", RepoTestHelper.RequireMsBuildProperty(csproj, "PublishTrimmed"));
            Assert.Equal("partial", RepoTestHelper.RequireMsBuildProperty(csproj, "TrimMode"));
            Assert.Equal("true", RepoTestHelper.RequireMsBuildProperty(csproj, "AllowUnsafeBlocks"));
            Assert.Equal("true", RepoTestHelper.RequireMsBuildProperty(csproj, "BuiltInComInteropSupport"));
            Assert.Equal("false", RepoTestHelper.RequireMsBuildProperty(csproj, "JsonSerializerIsReflectionEnabledByDefault"));
            Assert.Contains("CA5392", RepoTestHelper.RequireMsBuildProperty(csproj, "WarningsAsErrors"));

            var packageRefs = RepoTestHelper.FindMsBuildItems(csproj, "PackageReference");
            var winAppSdk = packageRefs.Single(item =>
                string.Equals(RepoTestHelper.GetAttributeValue(item, "Include"), "Microsoft.WindowsAppSDK", StringComparison.Ordinal));
            string winAppSdkVersion = RepoTestHelper.GetAttributeValue(winAppSdk, "Version");
            Assert.True(Version.TryParse(winAppSdkVersion, out var parsedSdk), $"Invalid WindowsAppSDK version: {winAppSdkVersion}");
            Assert.True(parsedSdk >= new Version(1, 6, 0, 0), $"Expected Microsoft.WindowsAppSDK >= 1.6, found {winAppSdkVersion}");

            var trimmerRoots = RepoTestHelper.FindMsBuildItems(csproj, "TrimmerRootAssembly");
            Assert.Contains(trimmerRoots, item =>
                string.Equals(RepoTestHelper.GetAttributeValue(item, "Include"), "IslandOS", StringComparison.Ordinal));
            Assert.Contains(trimmerRoots, item =>
                string.Equals(RepoTestHelper.GetAttributeValue(item, "Include"), "H.NotifyIcon.WinUI", StringComparison.Ordinal));
            Assert.Contains(trimmerRoots, item =>
                string.Equals(RepoTestHelper.GetAttributeValue(item, "Include"), "H.NotifyIcon", StringComparison.Ordinal));
            Assert.Equal("2", RepoTestHelper.RequireMsBuildProperty(csproj, "CsWinRTAotWarningLevel"));
        }

        [Fact]
        public void WinUiCustomControlsAndWinRtExposedTypes_AreDeclaredPartialForCsWinRtTrimming()
        {
            string root = RepoTestHelper.GetRepoRoot();
            var expectedDeclarations = new (string RelativePath, string ExpectedSignature)[]
            {
                (Path.Combine("IslandOS.UI", "Controls", "AccessibleIconToggleButton.cs"), "public sealed partial class AccessibleIconToggleButton : ToggleButton"),
                (Path.Combine("IslandOS.UI", "Controls", "AccessibleIconButton.cs"), "public sealed partial class AccessibleIconButton : Button"),
                (Path.Combine("IslandOS.UI", "Controls", "SettingsToggleCard.xaml.cs"), "public sealed partial class SettingsToggleCard : UserControl"),
                (Path.Combine("IslandOS.UI", "Controls", "SemanticCueView.cs"), "public sealed partial class SemanticCueView : UserControl"),
                (Path.Combine("IslandOS.UI", "App.xaml.cs"), "public partial class App : Application"),
                (Path.Combine("IslandOS.UI", "MainWindow.xaml.cs"), "public sealed partial class MainWindow : Window"),
                (Path.Combine("IslandOS.UI", "MainWindow.xaml.cs"), "internal sealed partial class TransparentDirectCompositionBackdrop : SystemBackdrop"),
                (Path.Combine("IslandOS.UI", "MainWindowModels.cs"), "public sealed partial class ShelfItemTemplateSelector : DataTemplateSelector"),
                (Path.Combine("IslandOS.UI", "MainWindowModels.cs"), "public partial class CalendarEventItem"),
                (Path.Combine("IslandOS.UI", "MainWindowModels.cs"), "public partial class ShelfCardItem : INotifyPropertyChanged"),
                (Path.Combine("IslandOS.UI", "MainWindowModels.cs"), "public partial class RelayCommand : System.Windows.Input.ICommand"),
                (Path.Combine("IslandOS.UI", "ClipboardItem.cs"), "public partial class ClipboardItem : INotifyPropertyChanged, IClipboardFilterable"),
                (Path.Combine("IslandOS.UI", "TaskItem.cs"), "public partial class TaskItem : INotifyPropertyChanged"),
                (Path.Combine("IslandOS.UI", "BezelNotchPathBuilder.cs"), "internal sealed partial class BezelNotchPathBuilder : IDisposable"),
                (Path.Combine("IslandOS.UI", "Accessibility", "AccessibilityAnnouncer.cs"), "public sealed partial class AccessibilityAnnouncer : IDisposable"),
                (Path.Combine("IslandOS.UI", "CameraOverlayWindow.cs"), "public sealed partial class CameraOverlayWindow : IRecorderCameraOverlay"),
                (Path.Combine("IslandOS.UI", "ColorPickerOverlayWindow.cs"), "internal sealed partial class ColorPickerOverlaySession : IDisposable"),
                (Path.Combine("IslandOS.UI", "ColorPickerLogic.cs"), "public sealed partial class ColorPickerSnapshot : IDisposable"),
                (Path.Combine("IslandOS.UI", "SystemMonitors.cs"), "public sealed partial class MemoryPressureMonitor : IDisposable"),
                (Path.Combine("IslandOS.UI", "SystemMonitors.cs"), "public sealed partial class PrivacyIndicatorMonitor : IDisposable"),
                (Path.Combine("IslandOS.UI", "GlobalFileDragMonitor.cs"), "public sealed partial class GlobalFileDragMonitor : IDisposable"),
                (Path.Combine("IslandOS.AppCore", "WifiSessionModels.cs"), "public sealed partial class WifiSessionAppUsage : INotifyPropertyChanged"),
                (Path.Combine("IslandOS.AppCore", "DataGuardModels.cs"), "public partial class DataGuardAppEntry : INotifyPropertyChanged"),
                (Path.Combine("IslandOS.AppCore", "DataGuardModels.cs"), "public partial class DataGuardStatus : INotifyPropertyChanged"),
                (Path.Combine("IslandOS.AppCore", "DataGuardModels.cs"), "public sealed partial class DataGuardBlockedEvent"),
                (Path.Combine("IslandOS.AppCore", "ScreenRecorderModels.cs"), "public sealed partial class CapturableWindowInfo"),
                (Path.Combine("IslandOS.AppCore", "ClipboardPerformanceHelpers.cs"), "public partial class BatchObservableCollection<T> : ObservableCollection<T>"),
            };

            foreach (var (relativePath, expectedSignature) in expectedDeclarations)
            {
                string content = File.ReadAllText(Path.Combine(root, relativePath));
                Assert.Contains(expectedSignature, content);
            }
        }

        [Fact]
        public void UnusedOcrModelPlaceholder_IsRemovedFromRepository()
        {
            string placeholderPath = Path.Combine(RepoTestHelper.GetRepoRoot(), "IslandOS.Core", "assets", "ocr_model.onnx");
            Assert.False(File.Exists(placeholderPath), $"Expected unused placeholder to be removed: {placeholderPath}");
        }

        [Fact]
        public void MemoryOptimizer_IdleSafetyNetTrim_OnlyTriggersUnderMemoryPressure()
        {
            long thresholdBytes = MemoryOptimizer.DefaultIdleTrimWorkingSetThresholdBytes;
            int thresholdLoad = MemoryOptimizer.DefaultIdleTrimMemoryLoadThresholdPercent;

            // Below both working-set and system memory thresholds -> does not page out working set.
            Assert.False(MemoryOptimizer.ShouldRunIdleSafetyNetTrim(thresholdBytes - 1, thresholdLoad - 1));
            Assert.False(MemoryOptimizer.ShouldRunIdleSafetyNetTrim(64L * 1024 * 1024, 50));

            // At or above working-set threshold -> triggers safety-net trim.
            Assert.True(MemoryOptimizer.ShouldRunIdleSafetyNetTrim(thresholdBytes, 40));

            // At or above system RAM pressure threshold -> triggers safety-net trim.
            Assert.True(MemoryOptimizer.ShouldRunIdleSafetyNetTrim(64L * 1024 * 1024, thresholdLoad));
        }

        [Fact]
        public void MemoryOptimizer_ShouldEvictWorkingSet_GatesEvictionToExplicitRequestsOrExtremeMemoryPressure()
        {
            Assert.Equal(85, MemoryOptimizer.HighMemoryEvictionThresholdPercent);

            // Explicit user requests always allow working-set eviction regardless of RAM load.
            Assert.True(MemoryOptimizer.ShouldEvictWorkingSet(allowWorkingSetEviction: true, systemMemoryLoadPercent: null));
            Assert.True(MemoryOptimizer.ShouldEvictWorkingSet(allowWorkingSetEviction: true, systemMemoryLoadPercent: 0));
            Assert.True(MemoryOptimizer.ShouldEvictWorkingSet(allowWorkingSetEviction: true, systemMemoryLoadPercent: 50));
            Assert.True(MemoryOptimizer.ShouldEvictWorkingSet(allowWorkingSetEviction: true, systemMemoryLoadPercent: 85));

            // Normal idle load and unknown/unavailable RAM load skip working-set eviction.
            Assert.False(MemoryOptimizer.ShouldEvictWorkingSet(allowWorkingSetEviction: false, systemMemoryLoadPercent: null));
            Assert.False(MemoryOptimizer.ShouldEvictWorkingSet(allowWorkingSetEviction: false, systemMemoryLoadPercent: 0));
            Assert.False(MemoryOptimizer.ShouldEvictWorkingSet(allowWorkingSetEviction: false, systemMemoryLoadPercent: 50));
            Assert.False(MemoryOptimizer.ShouldEvictWorkingSet(allowWorkingSetEviction: false, systemMemoryLoadPercent: 84));

            // Exactly 85% does not exceed the 85% threshold -> skip eviction.
            Assert.False(MemoryOptimizer.ShouldEvictWorkingSet(allowWorkingSetEviction: false, systemMemoryLoadPercent: 85));

            // Strictly above 85% -> allow eviction as an extreme-pressure fallback.
            Assert.True(MemoryOptimizer.ShouldEvictWorkingSet(allowWorkingSetEviction: false, systemMemoryLoadPercent: 86));
            Assert.True(MemoryOptimizer.ShouldEvictWorkingSet(allowWorkingSetEviction: false, systemMemoryLoadPercent: 95));
            Assert.True(MemoryOptimizer.ShouldEvictWorkingSet(allowWorkingSetEviction: false, systemMemoryLoadPercent: 100));

            // Constrained environments reporting TotalAvailableMemoryBytes <= 0 skip eviction.
            Assert.Null(MemoryOptimizer.ComputeMemoryLoadPercent(1024, 0));
            Assert.Null(MemoryOptimizer.ComputeMemoryLoadPercent(1024, -1));
            Assert.Null(MemoryOptimizer.ComputeMemoryLoadPercent(-1, 1024));
            Assert.Equal(50, MemoryOptimizer.ComputeMemoryLoadPercent(500, 1000));
            Assert.Equal(85, MemoryOptimizer.ComputeMemoryLoadPercent(850, 1000));
            Assert.Equal(86, MemoryOptimizer.ComputeMemoryLoadPercent(860, 1000));
            Assert.Equal(100, MemoryOptimizer.ComputeMemoryLoadPercent(1200, 1000));
        }

        [Fact]
        public void MainWindow_OnlyAllowsWorkingSetEvictionForExplicitOptimizeMemoryIntent()
        {
            string root = RepoTestHelper.GetRepoRoot();
            string mainWindowCs = RepoTestHelper.ReadAllMainWindowSources();

            var trimCalls = mainWindowCs
                .Split(new[] { "\r\n", "\n" }, StringSplitOptions.None)
                .Select(line => line.Trim())
                .Where(line => line.Contains("MemoryOptimizer.TrimWorkingSet(", StringComparison.Ordinal))
                .ToList();

            // Deferred startup, post-collapse hygiene, post-TinyASR unload, and VoiceIntentKind.OptimizeMemory.
            Assert.Equal(4, trimCalls.Count);

            var evictionCalls = trimCalls
                .Where(line => line.Contains("allowWorkingSetEviction: true", StringComparison.Ordinal))
                .ToList();
            Assert.Single(evictionCalls);
            Assert.Contains("minIntervalMs: 0", evictionCalls[0]);

            // Ensure allowWorkingSetEviction: true is inside the VoiceIntentKind.OptimizeMemory handler.
            int intentStart = mainWindowCs.IndexOf("case VoiceIntentKind.OptimizeMemory:", StringComparison.Ordinal);
            Assert.True(intentStart >= 0, "Could not locate VoiceIntentKind.OptimizeMemory case.");
            int intentEnd = mainWindowCs.IndexOf("break;", intentStart, StringComparison.Ordinal);
            Assert.True(intentEnd > intentStart, "Could not locate end of VoiceIntentKind.OptimizeMemory case.");
            string intentBody = mainWindowCs.Substring(intentStart, intentEnd - intentStart);
            Assert.Contains("MemoryOptimizer.TrimWorkingSet(triggerOptimizedGc: true, minIntervalMs: 0, allowWorkingSetEviction: true);", intentBody);

            // All automatic call sites use managed compaction without hard working-set eviction.
            var automaticCalls = trimCalls
                .Where(line => !line.Contains("allowWorkingSetEviction: true", StringComparison.Ordinal))
                .ToList();
            Assert.Equal(3, automaticCalls.Count);
            Assert.All(automaticCalls, call =>
            {
                Assert.Contains("triggerOptimizedGc: true", call);
                Assert.Contains("allowWorkingSetEviction: false", call);
            });

            // Explicit resource release remains intact in idle maintenance timers.
            Assert.Contains("ReleaseHiddenClipboardThumbnails();", mainWindowCs);
            Assert.Contains("_tinyAsrService.TryUnloadModelsIfIdle()", mainWindowCs);
        }

        private sealed class UnregisteredJsonType
        {
            public string Value { get; set; } = "";
        }

        [Fact]
        public void JsonSerialization_RejectsUnregisteredTypesWithoutReflectionFallback()
        {
            Assert.Throws<NotSupportedException>(() => IslandOSJsonContext.GetRequiredTypeInfo<UnregisteredJsonType>());
            Assert.Throws<NotSupportedException>(() =>
                DataGuardPipeProtocol.WriteMessageAsync(new MemoryStream(), new UnregisteredJsonType { Value = "x" }).GetAwaiter().GetResult());
        }
    }
}
