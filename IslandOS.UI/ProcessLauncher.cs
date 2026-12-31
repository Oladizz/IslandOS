using System;
using System.Diagnostics;

namespace IslandOS.UI
{
    /// <summary>
    /// Centralized fire-and-forget process launcher that immediately disposes
    /// the returned <see cref="Process"/> handle so OS process handles are never leaked.
    /// </summary>
    public static class ProcessLauncher
    {
        /// <summary>
        /// Starts a process using <paramref name="startInfo"/>, disposes the returned
        /// <see cref="Process"/> handle immediately, and returns whether the launch succeeded.
        /// Exceptions from process startup are caught and suppressed.
        /// </summary>
        public static bool TryStart(ProcessStartInfo startInfo)
        {
            return TryStart(startInfo, out _);
        }

        /// <summary>
        /// Starts a process using <paramref name="startInfo"/>, disposes the returned
        /// <see cref="Process"/> handle immediately, and returns whether the launch succeeded.
        /// </summary>
        public static bool TryStart(ProcessStartInfo startInfo, out Exception error)
        {
            return TryStart(startInfo, Process.Start, out error);
        }

        /// <summary>
        /// Starts a shell-executed target (executable, URI, folder, or document), disposes
        /// the returned <see cref="Process"/> handle immediately, and returns whether the launch succeeded.
        /// </summary>
        public static bool TryStartShell(string fileName, string arguments = null)
        {
            if (string.IsNullOrWhiteSpace(fileName))
            {
                return false;
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = true
            };

            if (!string.IsNullOrEmpty(arguments))
            {
                startInfo.Arguments = arguments;
            }

            return TryStart(startInfo);
        }

        /// <summary>
        /// Starts a process using <paramref name="startInfo"/>, disposes the returned
        /// <see cref="Process"/> handle immediately, and propagates any startup exception
        /// to callers that perform their own error handling.
        /// </summary>
        public static bool StartAndDispose(ProcessStartInfo startInfo)
        {
            return StartAndDispose(startInfo, Process.Start);
        }

        internal static bool TryStart(
            ProcessStartInfo startInfo,
            Func<ProcessStartInfo, Process> starter,
            out Exception error)
        {
            error = null;
            if (startInfo == null || string.IsNullOrWhiteSpace(startInfo.FileName))
            {
                return false;
            }

            try
            {
                return StartAndDispose(startInfo, starter);
            }
            catch (Exception ex)
            {
                error = ex;
                return false;
            }
        }

        internal static bool StartAndDispose(
            ProcessStartInfo startInfo,
            Func<ProcessStartInfo, Process> starter)
        {
            ArgumentNullException.ThrowIfNull(startInfo);
            ArgumentNullException.ThrowIfNull(starter);

            using Process process = starter(startInfo);
            return startInfo.UseShellExecute || process != null;
        }
    }
}
