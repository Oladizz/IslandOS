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

        // FOLDERID_Screenshots: {B7BEDE81-DF94-4682-A7D8-57A52620B86F}
        public static readonly Guid FOLDERID_Screenshots = new Guid("B7BEDE81-DF94-4682-A7D8-57A52620B86F");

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
            return TryGetKnownFolderPath(FOLDERID_Downloads, "Downloads");
        }

        /// <summary>
        /// Resolves the current user's Screenshots folder dynamically using
        /// <c>SHGetKnownFolderPath(FOLDERID_Screenshots)</c> on Windows.
        /// Returns null if the folder cannot be resolved, does not exist, or is inaccessible.
        /// </summary>
        public static string TryGetScreenshotsFolderPath()
        {
            return TryGetKnownFolderPath(FOLDERID_Screenshots, Path.Combine("Pictures", "Screenshots"));
        }

        private static string TryGetKnownFolderPath(Guid folderId, string nonWindowsRelativeFallback)
        {
            if (OperatingSystem.IsWindows())
            {
                IntPtr pathPtr = IntPtr.Zero;
                try
                {
                    int hr = SHGetKnownFolderPath(folderId, 0, IntPtr.Zero, out pathPtr);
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
                    // Fall through to safe null return (e.g. disconnected/inaccessible redirected drive).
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
            try
            {
                string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (!string.IsNullOrWhiteSpace(userProfile))
                {
                    string candidate = Path.Combine(userProfile, nonWindowsRelativeFallback);
                    if (Directory.Exists(candidate))
                    {
                        return candidate;
                    }
                }
            }
            catch
            {
                // Ignore inaccessible paths.
            }

            return null;
        }
    }
}
