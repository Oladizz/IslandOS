using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace IslandOS.UI
{
    /// <summary>
    /// Shared exception boundaries for UI async actions, background monitor events,
    /// fatal-exception classification, and best-effort crash cleanup.
    /// </summary>
    internal static class UiExceptionGuard
    {
        private const int HResultUnexpected = unchecked((int)0x8000FFFF);
        private const int HResultOutOfMemory = unchecked((int)0x8007000E);
        private const int HResultInvalidPointer = unchecked((int)0x80004003);
        private const int HResultAccessViolation = unchecked((int)0xC0000005);
        private const int HResultRenderThreadFailure = unchecked((int)0x88980406);

        private static Action<string, Exception> _crashLogger = DefaultCrashLogger;

        internal static Action<string, Exception> CrashLogger
        {
            get => _crashLogger;
            set => _crashLogger = value ?? DefaultCrashLogger;
        }

        private static void DefaultCrashLogger(string stage, Exception ex)
        {
            // Wired by IslandOS.UI App startup via UiExceptionGuard.CrashLogger = App.WriteCrashLog.
        }

        internal static void LogException(string stage, Exception ex, Action<string, Exception> logger = null)
        {
            try
            {
                (logger ?? _crashLogger)?.Invoke(stage, ex);
            }
            catch
            {
                // Logging must never throw or mask the original failure.
            }
        }

        /// <summary>
        /// Runs an async UI operation with a top-level exception boundary.
        /// Normal cancellations (<see cref="OperationCanceledException"/>) are ignored without logging.
        /// </summary>
        internal static async Task RunAsync(
            string operationName,
            Func<Task> action,
            Action<Exception> onError = null,
            Action<string, Exception> logger = null)
        {
            if (action == null)
            {
                return;
            }

            try
            {
                await action();
            }
            catch (OperationCanceledException)
            {
                // Normal cancellation: intentionally not logged as a crash/error.
            }
            catch (Exception ex)
            {
                LogException($"{operationName} failed", ex, logger);
                if (onError != null)
                {
                    try
                    {
                        onError(ex);
                    }
                    catch (Exception onErrorEx)
                    {
                        LogException($"{operationName} error callback failed", onErrorEx, logger);
                    }
                }
            }
        }

        internal static void RaiseSafely(
            string eventName,
            Action handler,
            Action<string, Exception> logger = null)
        {
            if (handler == null)
            {
                return;
            }

            foreach (Delegate subscriber in handler.GetInvocationList())
            {
                try
                {
                    ((Action)subscriber)();
                }
                catch (OperationCanceledException)
                {
                    // Normal cancellation.
                }
                catch (Exception ex)
                {
                    LogException($"{eventName} subscriber failed", ex, logger);
                }
            }
        }

        internal static void RaiseSafely<T>(
            string eventName,
            Action<T> handler,
            T arg,
            Action<string, Exception> logger = null)
        {
            if (handler == null)
            {
                return;
            }

            foreach (Delegate subscriber in handler.GetInvocationList())
            {
                try
                {
                    ((Action<T>)subscriber)(arg);
                }
                catch (OperationCanceledException)
                {
                    // Normal cancellation.
                }
                catch (Exception ex)
                {
                    LogException($"{eventName} subscriber failed", ex, logger);
                }
            }
        }

        internal static void RaiseSafely<T1, T2>(
            string eventName,
            Action<T1, T2> handler,
            T1 arg1,
            T2 arg2,
            Action<string, Exception> logger = null)
        {
            if (handler == null)
            {
                return;
            }

            foreach (Delegate subscriber in handler.GetInvocationList())
            {
                try
                {
                    ((Action<T1, T2>)subscriber)(arg1, arg2);
                }
                catch (OperationCanceledException)
                {
                    // Normal cancellation.
                }
                catch (Exception ex)
                {
                    LogException($"{eventName} subscriber failed", ex, logger);
                }
            }
        }

        internal static void RaiseSafely<T1, T2, T3>(
            string eventName,
            Action<T1, T2, T3> handler,
            T1 arg1,
            T2 arg2,
            T3 arg3,
            Action<string, Exception> logger = null)
        {
            if (handler == null)
            {
                return;
            }

            foreach (Delegate subscriber in handler.GetInvocationList())
            {
                try
                {
                    ((Action<T1, T2, T3>)subscriber)(arg1, arg2, arg3);
                }
                catch (OperationCanceledException)
                {
                    // Normal cancellation.
                }
                catch (Exception ex)
                {
                    LogException($"{eventName} subscriber failed", ex, logger);
                }
            }
        }

        /// <summary>
        /// Determines whether an unhandled UI exception is safe to mark handled.
        /// Fatal / corrupted-state exceptions return false so the process fails fast after logging.
        /// </summary>
        internal static bool IsRecoverableUiException(Exception ex)
        {
            if (ex == null)
            {
                return false;
            }

            if (IsFatalException(ex))
            {
                return false;
            }

            if (ex is AggregateException agg)
            {
                foreach (Exception inner in agg.InnerExceptions)
                {
                    if (!IsRecoverableUiException(inner))
                    {
                        return false;
                    }
                }
            }

            if (ex.InnerException != null && !IsRecoverableUiException(ex.InnerException))
            {
                return false;
            }

            return true;
        }

        private static bool IsFatalException(Exception ex)
        {
            if (ex is OutOfMemoryException
                || ex is StackOverflowException
                || ex is AccessViolationException
                || ex is AppDomainUnloadedException
                || ex is BadImageFormatException
                || ex is CannotUnloadAppDomainException
                || ex is InvalidProgramException
                || ex is ThreadAbortException
                || ex is SEHException)
            {
                return true;
            }

#pragma warning disable CS0618 // ExecutionEngineException is obsolete but still represents fatal CLR corruption
            if (ex is ExecutionEngineException)
            {
                return true;
            }
#pragma warning restore CS0618

            if (ex is COMException comEx)
            {
                int hr = comEx.HResult;
                if (hr == HResultUnexpected
                    || hr == HResultOutOfMemory
                    || hr == HResultInvalidPointer
                    || hr == HResultAccessViolation
                    || hr == HResultRenderThreadFailure)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Runs each cleanup step inside its own try/catch so a failing release
        /// never blocks crash logging or subsequent cleanup steps.
        /// </summary>
        internal static void RunBestEffortCleanup(params Action[] cleanupSteps)
        {
            if (cleanupSteps == null)
            {
                return;
            }

            foreach (Action step in cleanupSteps)
            {
                if (step == null)
                {
                    continue;
                }

                try
                {
                    step();
                }
                catch
                {
                    // Best-effort crash cleanup must never throw.
                }
            }
        }
    }
}
