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

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)]
        public static extern int islandos_recorder_start(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string outputPathUtf8,
            IntPtr targetHwnd,
            uint fps,
            int micEnabled,
            int sysAudioEnabled,
            int ncEnabled);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)]
        public static extern int islandos_recorder_stop();

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)]
        public static extern int islandos_recorder_set_paused(int paused);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)]
        public static extern int islandos_recorder_set_mic(int enabled);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)]
        public static extern int islandos_recorder_set_system_audio(int enabled);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)]
        public static extern int islandos_recorder_set_noise_cancellation(int enabled);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)]
        public static extern ulong islandos_recorder_get_elapsed_ms();

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)]
        public static extern int islandos_recorder_is_recording();

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)]
        private static extern UIntPtr islandos_recorder_get_last_error(byte[] buf, UIntPtr maxLen);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)]
        public static extern int islandos_recorder_test_mic(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string outputWavUtf8,
            uint durationMs,
            int ncEnabled);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)]
        public static extern int islandos_recorder_set_captions(int enabled);

        public static string GetRecorderLastError()
        {
            byte[] buf = new byte[512];
            UIntPtr len = islandos_recorder_get_last_error(buf, (UIntPtr)buf.Length);
            int count = (int)len;
            if (count <= 0) return "";
            if (count > buf.Length) count = buf.Length;
            return System.Text.Encoding.UTF8.GetString(buf, 0, count);
        }

        // --- Telegram TinyASR Offline Speech-to-Text & Video Captions ---
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)]
        public static extern int islandos_asr_load_models(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string asrPathUtf8,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string vadPathUtf8,
            uint threads);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)]
        public static extern int islandos_asr_is_loaded();

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)]
        public static extern int islandos_asr_unload_models();

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)]
        public static extern int islandos_asr_set_noise_cancellation(int enabled);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)]
        public static extern int islandos_asr_get_noise_cancellation();

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)]
        public static extern int islandos_asr_transcribe_recording_to_srt(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string srtPathUtf8,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string langUtf8);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)]
        public static extern int islandos_asr_dictation_start(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string langUtf8,
            int autoStopOnSilence);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)]
        public static extern int islandos_asr_dictation_poll(
            byte[] committedBuf,
            UIntPtr committedMax,
            byte[] partialBuf,
            UIntPtr partialMax,
            out int isActive,
            out int eouTriggered);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)]
        public static extern int islandos_asr_dictation_stop(
            byte[] finalBuf,
            UIntPtr finalMax);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)]
        private static extern UIntPtr islandos_asr_get_last_error(byte[] buf, UIntPtr maxLen);

        public static string GetAsrLastError()
        {
            byte[] buf = new byte[512];
            UIntPtr len = islandos_asr_get_last_error(buf, (UIntPtr)buf.Length);
            int count = (int)len;
            if (count <= 0) return "";
            if (count > buf.Length) count = buf.Length;
            return System.Text.Encoding.UTF8.GetString(buf, 0, count);
        }

        [DllImport("islandos_core.dll", CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)]
        public static extern float islandos_get_live_mic_level();

        [DllImport("islandos_core.dll", CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)]
        public static extern float islandos_recorder_get_last_test_peak();
    }
}
