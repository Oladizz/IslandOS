using System;
using System.IO;
using System.Runtime.InteropServices;

namespace IslandOS.UI
{
    /// <summary>
    /// Dynamically resolves OS known folders without hardcoding user profile paths.
    /// Uses SHGetKnownFolderPath(FOLDERID_Downloads) on Windows.
    /// </summary>
    public static class KnownFolderResolver
    {
        // FOLDERID_Downloads: {374DE290-123F-4565-9164-39C4925E467B}
        public static readonly Guid FOLDERID_Downloads = new Guid("374DE290-123F-4565-9164-39C4925E467B");

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int SHGetKnownFolderPath(
            [MarshalAs(UnmanagedType.LPStruct)] Guid rfid,
            uint dwFlags,
            IntPtr hToken,
            out IntPtr ppszPath);

        /// <summary>
        /// Resolves the current user's Downloads folder dynamically using
        /// <c>SHGetKnownFolderPath(FOLDERID_Downloads)</c> on Windows.
        /// Returns null if the folder cannot be resolved or does not exist.
        /// </summary>
        public static string TryGetDownloadsFolderPath()
        {
            if (OperatingSystem.IsWindows())
            {
                IntPtr pathPtr = IntPtr.Zero;
                try
                {
                    int hr = SHGetKnownFolderPath(FOLDERID_Downloads, 0, IntPtr.Zero, out pathPtr);
                    if (hr == 0 && pathPtr != IntPtr.Zero)
                    {
                        string path = Marshal.PtrToStringUni(pathPtr);
                        if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
                        {
                            return path;
                        }
                    }
                }
                catch
                {
                    // Fall through to safe null return.
                }
                finally
                {
                    if (pathPtr != IntPtr.Zero)
                    {
                        Marshal.FreeCoTaskMem(pathPtr);
                    }
                }

                return null;
            }

            // Non-Windows fallback (used only when running cross-platform unit tests if no override is injected).
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(userProfile))
            {
                string candidate = Path.Combine(userProfile, "Downloads");
                if (Directory.Exists(candidate))
                {
                    return candidate;
                }
            }

            return null;
        }
    }
}
