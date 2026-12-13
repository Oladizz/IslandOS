using System;
using System.Runtime.InteropServices;

namespace IslandOS.UI
{
    public static class NativeInterop
    {
        private const string DllName = "islandos_core.dll";

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)]
        public static extern int islandos_init();

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)]
        public static extern IntPtr islandos_get_clipboard_history();

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)]
        public static extern int islandos_get_audio_fft(float[] outBuffer, int maxLen);
        
        // Helper to convert the CString to a C# string
        public static string GetClipboardHistory()
        {
            IntPtr ptr = islandos_get_clipboard_history();
            if (ptr == IntPtr.Zero) return "[]";
            
            string result = Marshal.PtrToStringAnsi(ptr);
            // Note: In a production app, you would need to export a Rust function to free the CString memory 
            // to prevent memory leaks, e.g., islandos_free_string(ptr).
            return result;
        }
    }
}
