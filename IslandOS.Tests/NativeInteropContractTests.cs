using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using IslandOS.UI;
using Xunit;

namespace IslandOS.Tests
{
    public sealed class NativeInteropContractTests
    {
        private const string CoreDllName = "islandos_core.dll";

        private static readonly string[] RemovedDeadSymbols =
        {
            "islandos_init",
            "islandos_get_clipboard_history",
            "islandos_get_audio_fft",
            "GetClipboardHistory"
        };

        private static IReadOnlyList<(MethodInfo Method, DllImportAttribute Attr, string EntryPoint)> GetCoreDllImports()
        {
            const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            var results = new List<(MethodInfo, DllImportAttribute, string)>();

            foreach (MethodInfo method in typeof(NativeInterop).GetMethods(flags))
            {
                DllImportAttribute dllImport = method.GetCustomAttribute<DllImportAttribute>();
                if (dllImport == null)
                {
                    continue;
                }

                if (string.Equals(dllImport.Value, CoreDllName, StringComparison.OrdinalIgnoreCase))
                {
                    string entryPoint = string.IsNullOrEmpty(dllImport.EntryPoint)
                        ? method.Name
                        : dllImport.EntryPoint;
                    results.Add((method, dllImport, entryPoint));
                }
            }

            return results;
        }

        private static HashSet<string> ParseRustCoreExports()
        {
            string srcDir = RepoTestHelper.GetRepoPath("IslandOS.Core", "src");
            Assert.True(Directory.Exists(srcDir), $"Expected Rust source directory at {srcDir}");

            var exports = new HashSet<string>(StringComparer.Ordinal);
            var exportRegex = new Regex(
                @"#\[no_mangle\](?:\s*#\[[^\]]+\])*\s*pub\s+extern\s+""C""\s+fn\s+([A-Za-z0-9_]+)\s*\(",
                RegexOptions.Compiled | RegexOptions.Multiline);

            foreach (string rsFile in Directory.GetFiles(srcDir, "*.rs", SearchOption.AllDirectories))
            {
                string content = File.ReadAllText(rsFile);
                foreach (Match match in exportRegex.Matches(content))
                {
                    exports.Add(match.Groups[1].Value);
                }
            }

            return exports;
        }

        private static string FindCompiledNativeCoreLibrary()
        {
            string fileName = OperatingSystem.IsWindows()
                ? "islandos_core.dll"
                : OperatingSystem.IsMacOS()
                    ? "libislandos_core.dylib"
                    : "libislandos_core.so";

            string[] candidates =
            {
                RepoTestHelper.GetRepoPath("IslandOS.Core", "target", "release", fileName),
                RepoTestHelper.GetRepoPath("IslandOS.Core", "target", "debug", fileName),
                Path.Combine(AppContext.BaseDirectory, fileName)
            };

            return candidates.FirstOrDefault(File.Exists);
        }

        [Fact]
        public void NativeInterop_RemovedDeadBindingsAreAbsent_AndSecurityAttributesArePresent()
        {
            const BindingFlags allStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            var allMethodNames = typeof(NativeInterop)
                .GetMethods(allStatic)
                .Select(m => m.Name)
                .ToHashSet(StringComparer.Ordinal);

            foreach (string deadSymbol in RemovedDeadSymbols)
            {
                Assert.DoesNotContain(deadSymbol, allMethodNames);
            }

            var imports = GetCoreDllImports();
            Assert.True(imports.Count >= 23, $"Expected at least 23 core DllImport declarations, found {imports.Count}.");

            foreach (var (method, attr, _) in imports)
            {
                Assert.Equal(CallingConvention.Cdecl, attr.CallingConvention);

                var searchPaths = method.GetCustomAttribute<DefaultDllImportSearchPathsAttribute>();
                Assert.True(
                    searchPaths != null && searchPaths.Paths == DllImportSearchPath.ApplicationDirectory,
                    $"Method NativeInterop.{method.Name} must declare [DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)] for CA5392.");
            }
        }

        [Fact]
        public void NativeInterop_DllImportsMatchRustNoMangleExportsOneToOne()
        {
            var csharpSymbols = GetCoreDllImports()
                .Select(x => x.EntryPoint)
                .ToHashSet(StringComparer.Ordinal);
            var rustExports = ParseRustCoreExports();

            var missingInRust = csharpSymbols.Except(rustExports).OrderBy(s => s, StringComparer.Ordinal).ToList();
            var unusedInCSharp = rustExports.Except(csharpSymbols).OrderBy(s => s, StringComparer.Ordinal).ToList();

            Assert.True(
                missingInRust.Count == 0,
                $"C# NativeInterop declares unexported islandos_core.dll symbol(s): {string.Join(", ", missingInRust)}");
            Assert.True(
                unusedInCSharp.Count == 0,
                $"Rust IslandOS.Core exports symbol(s) not declared in NativeInterop: {string.Join(", ", unusedInCSharp)}");
        }

        [Fact]
        public void NativeInterop_AllDllImportExportsResolveInCompiledNativeLibrary()
        {
            var imports = GetCoreDllImports();
            Assert.NotEmpty(imports);

            string libPath = FindCompiledNativeCoreLibrary();
            if (OperatingSystem.IsWindows())
            {
                Assert.True(
                    !string.IsNullOrEmpty(libPath) && File.Exists(libPath),
                    "Compiled islandos_core.dll was not found. Run 'cargo build --release' in IslandOS.Core before 'dotnet test'.");
            }
            else if (string.IsNullOrEmpty(libPath))
            {
                // Non-Windows local dev run without a compiled .so/.dylib; static parity is still verified above.
                return;
            }

            IntPtr handle = NativeLibrary.Load(libPath);
            try
            {
                var missingExports = new List<string>();
                foreach (var (_, _, entryPoint) in imports)
                {
                    // recorder.rs is #[cfg(target_os = "windows")], so on Linux/macOS only cross-platform
                    // islandos_asr_* exports are compiled into libislandos_core.so/.dylib.
                    if (!OperatingSystem.IsWindows() &&
                        !entryPoint.StartsWith("islandos_asr_", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (!NativeLibrary.TryGetExport(handle, entryPoint, out IntPtr address) || address == IntPtr.Zero)
                    {
                        missingExports.Add(entryPoint);
                    }
                }

                Assert.True(
                    missingExports.Count == 0,
                    $"Failed to resolve export(s) from {libPath}: {string.Join(", ", missingExports)}");
            }
            finally
            {
                NativeLibrary.Free(handle);
            }
        }

        [Fact]
        public void BuildWorkflow_RunsRustTestsAndBuildsDllBeforeDotnetTest()
        {
            var workflow = RepoTestHelper.WorkflowConfigDocument.Load(".github", "workflows", "build.yml");

            var cargoTestStep = workflow.FindStepContainingRunText("cargo test");
            var cargoBuildStep = workflow.FindStepContainingRunText("cargo build --release");
            var dotnetTestStep = workflow.FindStepContainingRunText("dotnet test IslandOS.Tests/IslandOS.Tests.csproj");

            Assert.True(cargoTestStep != null, "Expected build.yml to run 'cargo test'.");
            Assert.True(cargoBuildStep != null, "Expected build.yml to run 'cargo build --release'.");
            Assert.True(dotnetTestStep != null, "Expected build.yml to run 'dotnet test IslandOS.Tests/IslandOS.Tests.csproj'.");

            Assert.True(
                cargoTestStep.OrderIndex < dotnetTestStep.OrderIndex,
                "Expected 'cargo test' to execute before 'dotnet test' in build.yml.");
            Assert.True(
                cargoBuildStep.OrderIndex < dotnetTestStep.OrderIndex,
                "Expected 'cargo build --release' to execute before 'dotnet test' in build.yml so islandos_core.dll is available for FFI contract tests.");
        }
    }
}
