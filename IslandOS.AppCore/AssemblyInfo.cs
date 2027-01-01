using System.Runtime.InteropServices;

// Restrict default P/Invoke DLL resolution to System32 to prevent local DLL search order hijacking.
// Bundled native libraries (e.g., islandos_core.dll in NativeInterop.cs) override this at the method level.
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
