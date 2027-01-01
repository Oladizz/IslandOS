using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace IslandOS.UI
{
    /// <summary>
    /// Elevated named-pipe server host for Data Guard. Never writes to user-writable AppData;
    /// communicates status and errors strictly over the authenticated named pipe and disposes
    /// the dynamic WFP engine immediately on stop, EOF, or parent process exit.
    /// </summary>
    public static class DataGuardHelperHost
    {
        private const string PipePrefix = "IslandOS.DataGuard.";
        private const int MaxPipeNameLength = 128;
        private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(30);

        public static bool TryParseArgs(string[] args, out string pipeName, out int parentPid, out string userSid)
        {
            pipeName = "";
            parentPid = 0;
            userSid = "";

            if (args == null || args.Length != 7)
            {
                return false;
            }

            if (!string.Equals(args[0], DataGuardPipeProtocol.HelperFlag, StringComparison.Ordinal))
            {
                return false;
            }

            string parsedPipe = null;
            int parsedPid = 0;
            string parsedSid = null;
            bool hasPid = false;

            for (int i = 1; i < args.Length; i += 2)
            {
                if (i + 1 >= args.Length)
                {
                    return false;
                }

                string flag = args[i];
                string value = args[i + 1];
                if (string.IsNullOrEmpty(value))
                {
                    return false;
                }

                if (string.Equals(flag, "--pipe", StringComparison.Ordinal))
                {
                    if (parsedPipe != null)
                    {
                        return false;
                    }

                    parsedPipe = value;
                }
                else if (string.Equals(flag, "--parent-pid", StringComparison.Ordinal))
                {
                    if (hasPid ||
                        !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out parsedPid) ||
                        parsedPid <= 0)
                    {
                        return false;
                    }

                    hasPid = true;
                }
                else if (string.Equals(flag, "--user-sid", StringComparison.Ordinal))
                {
                    if (parsedSid != null)
                    {
                        return false;
                    }

                    parsedSid = value;
                }
                else
                {
                    return false;
                }
            }

            if (parsedPipe == null || !hasPid || parsedSid == null)
            {
                return false;
            }

            if (!IsValidPipeName(parsedPipe))
            {
                return false;
            }

            if (!TryValidateSecurityIdentifier(parsedSid))
            {
                return false;
            }

            pipeName = parsedPipe;
            parentPid = parsedPid;
            userSid = parsedSid;
            return true;
        }

        public static async Task<int> RunAsync(string[] args)
        {
            if (!TryParseArgs(args, out string pipeName, out int parentPid, out string userSid))
            {
                return 2;
            }

            if (!OperatingSystem.IsWindows())
            {
                return 1;
            }

            using CancellationTokenSource shutdownCts = new CancellationTokenSource();
            Process parentProcess = null;
            NamedPipeServerStream serverStream = null;
            NamedPipeServerStream eventServerStream = null;
            DataGuardWfpEngine engine = null;
            Channel<DataGuardBlockedEvent> blockedEventChannel = null;
            bool isDisposingCts = false;

            try
            {
                try
                {
                    parentProcess = Process.GetProcessById(parentPid);
                }
                catch (ArgumentException)
                {
                    // Parent exited before helper finished starting.
                    return 0;
                }

                parentProcess.EnableRaisingEvents = true;
                parentProcess.Exited += (_, _) =>
                {
                    if (Volatile.Read(ref isDisposingCts))
                    {
                        return;
                    }

                    try
                    {
                        shutdownCts.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                };

                if (parentProcess.HasExited)
                {
                    return 0;
                }

                PipeSecurity pipeSecurity = BuildPipeSecurity(userSid);
                serverStream = NamedPipeServerStreamAcl.Create(
                    pipeName,
                    PipeDirection.InOut,
                    maxNumberOfServerInstances: 1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance,
                    inBufferSize: 0,
                    outBufferSize: 0,
                    pipeSecurity);

                string eventPipeName = DataGuardPipeProtocol.GetEventPipeName(pipeName);
                eventServerStream = NamedPipeServerStreamAcl.Create(
                    eventPipeName,
                    PipeDirection.InOut,
                    maxNumberOfServerInstances: 1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance,
                    inBufferSize: 0,
                    outBufferSize: 0,
                    pipeSecurity);

                blockedEventChannel = Channel.CreateBounded<DataGuardBlockedEvent>(new BoundedChannelOptions(64)
                {
                    FullMode = BoundedChannelFullMode.DropOldest,
                    SingleReader = true,
                    SingleWriter = false
                });

                _ = RunEventPushServerAsync(eventServerStream, blockedEventChannel.Reader, parentPid, shutdownCts.Token);

                using (CancellationTokenSource connectCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownCts.Token))
                {
                    connectCts.CancelAfter(ConnectTimeout);
                    await serverStream.WaitForConnectionAsync(connectCts.Token).ConfigureAwait(false);
                }

                if (parentProcess.HasExited)
                {
                    return 0;
                }

                if (!GetNamedPipeClientProcessId(serverStream.SafePipeHandle, out uint clientPid) ||
                    clientPid != unchecked((uint)parentPid))
                {
                    try
                    {
                        serverStream.Disconnect();
                    }
                    catch
                    {
                    }

                    return 3;
                }

                bool isActive = false;
                int appliedRuleCount = 0;
                int allowedExecutableCount = 0;

                while (!shutdownCts.IsCancellationRequested && serverStream.IsConnected)
                {
                    DataGuardCommand request = await DataGuardPipeProtocol
                        .ReadMessageAsync<DataGuardCommand>(serverStream, shutdownCts.Token)
                        .ConfigureAwait(false);

                    DataGuardValidationResult validation = DataGuardPipeProtocol.ValidateRequest(request);
                    if (!validation.IsValid)
                    {
                        await DataGuardPipeProtocol
                            .WriteMessageAsync(
                                serverStream,
                                new DataGuardResponse
                                {
                                    Ok = false,
                                    Error = validation.Error,
                                    IsActive = isActive,
                                    AppliedRuleCount = appliedRuleCount,
                                    AllowedExecutableCount = allowedExecutableCount
                                },
                                shutdownCts.Token)
                            .ConfigureAwait(false);
                        continue;
                    }

                    if (string.Equals(request.Command, "status", StringComparison.Ordinal))
                    {
                        await DataGuardPipeProtocol
                            .WriteMessageAsync(
                                serverStream,
                                new DataGuardResponse
                                {
                                    Ok = true,
                                    IsActive = isActive,
                                    AppliedRuleCount = appliedRuleCount,
                                    AllowedExecutableCount = allowedExecutableCount
                                },
                                shutdownCts.Token)
                            .ConfigureAwait(false);
                    }
                    else if (string.Equals(request.Command, "events", StringComparison.Ordinal))
                    {
                        List<DataGuardBlockedEvent> blockedEvents = (engine != null && isActive)
                            ? engine.DrainBlockedEvents(DataGuardPipeProtocol.MaxBlockedEventsPerResponse)
                            : new List<DataGuardBlockedEvent>();

                        await DataGuardPipeProtocol
                            .WriteMessageAsync(
                                serverStream,
                                new DataGuardResponse
                                {
                                    Ok = true,
                                    IsActive = isActive,
                                    AppliedRuleCount = appliedRuleCount,
                                    AllowedExecutableCount = allowedExecutableCount,
                                    BlockedEvents = blockedEvents
                                },
                                shutdownCts.Token)
                            .ConfigureAwait(false);
                    }
                    else if (string.Equals(request.Command, "blocked", StringComparison.Ordinal))
                    {
                        List<DataGuardBlockedEvent> blockedEvents = engine != null
                            ? engine.GetRecentBlockedEvents()
                            : new List<DataGuardBlockedEvent>();
                        DataGuardResponse blockedResponse = new DataGuardResponse
                        {
                            Ok = true,
                            IsActive = isActive,
                            AppliedRuleCount = appliedRuleCount,
                            AllowedExecutableCount = allowedExecutableCount,
                            BlockedEvents = blockedEvents
                        };
                        DataGuardPipeProtocol.TrimBlockedEventsToFitMessageLimit(blockedResponse);

                        await DataGuardPipeProtocol
                            .WriteMessageAsync(
                                serverStream,
                                blockedResponse,
                                shutdownCts.Token)
                            .ConfigureAwait(false);
                    }
                    else if (string.Equals(request.Command, "stop", StringComparison.Ordinal))
                    {
                        engine?.Dispose();
                        engine = null;
                        isActive = false;
                        appliedRuleCount = 0;
                        allowedExecutableCount = 0;

                        await DataGuardPipeProtocol
                            .WriteMessageAsync(
                                serverStream,
                                new DataGuardResponse
                                {
                                    Ok = true,
                                    IsActive = false,
                                    AppliedRuleCount = 0,
                                    AllowedExecutableCount = 0
                                },
                                shutdownCts.Token)
                            .ConfigureAwait(false);
                        break;
                    }
                    else if (string.Equals(request.Command, "sync", StringComparison.Ordinal))
                    {
                        try
                        {
                            if (engine == null)
                            {
                                engine = new DataGuardWfpEngine();
                                ChannelWriter<DataGuardBlockedEvent> eventWriter = blockedEventChannel.Writer;
                                engine.BlockedEventRecorded += evt =>
                                {
                                    if (evt != null)
                                    {
                                        eventWriter.TryWrite(evt);
                                    }
                                };
                            }

                            (int ruleCount, List<string> skippedPaths) =
                                engine.ApplyRules(request.AllowedExecutablePaths, request.AllowEssentials);

                            int appliedExeCount = CountAppliedExecutables(request.AllowedExecutablePaths, skippedPaths);
                            isActive = true;
                            appliedRuleCount = ruleCount;
                            allowedExecutableCount = appliedExeCount;

                            await DataGuardPipeProtocol
                                .WriteMessageAsync(
                                    serverStream,
                                    new DataGuardResponse
                                    {
                                        Ok = true,
                                        IsActive = true,
                                        AppliedRuleCount = ruleCount,
                                        AllowedExecutableCount = appliedExeCount,
                                        SkippedPaths = skippedPaths
                                    },
                                    shutdownCts.Token)
                                .ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is InvalidOperationException || ex is PlatformNotSupportedException || ex is ObjectDisposedException)
                        {
                            await DataGuardPipeProtocol
                                .WriteMessageAsync(
                                    serverStream,
                                    new DataGuardResponse
                                    {
                                        Ok = false,
                                        Error = ex.Message,
                                        IsActive = isActive,
                                        AppliedRuleCount = appliedRuleCount,
                                        AllowedExecutableCount = allowedExecutableCount
                                    },
                                    shutdownCts.Token)
                                .ConfigureAwait(false);
                        }
                    }
                }

                return 0;
            }
            catch (Exception ex) when (
                ex is EndOfStreamException ||
                ex is IOException ||
                ex is OperationCanceledException ||
                ex is ObjectDisposedException ||
                ex is InvalidDataException)
            {
                return 0;
            }
            catch
            {
                return 1;
            }
            finally
            {
                Volatile.Write(ref isDisposingCts, true);
                blockedEventChannel?.Writer.TryComplete();
                engine?.Dispose();
                eventServerStream?.Dispose();
                serverStream?.Dispose();
                parentProcess?.Dispose();
            }
        }

        private static async Task RunEventPushServerAsync(
            NamedPipeServerStream eventServerStream,
            ChannelReader<DataGuardBlockedEvent> reader,
            int parentPid,
            CancellationToken ct)
        {
            try
            {
                using (CancellationTokenSource connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    connectCts.CancelAfter(ConnectTimeout);
                    await eventServerStream.WaitForConnectionAsync(connectCts.Token).ConfigureAwait(false);
                }

                if (!GetNamedPipeClientProcessId(eventServerStream.SafePipeHandle, out uint clientPid) ||
                    clientPid != unchecked((uint)parentPid))
                {
                    try { eventServerStream.Disconnect(); } catch { }
                    return;
                }

                await foreach (DataGuardBlockedEvent evt in reader.ReadAllAsync(ct).ConfigureAwait(false))
                {
                    if (!eventServerStream.IsConnected || ct.IsCancellationRequested)
                    {
                        break;
                    }

                    var pushFrame = new DataGuardResponse
                    {
                        Ok = true,
                        IsActive = true,
                        BlockedEvents = new List<DataGuardBlockedEvent>(1) { evt }
                    };

                    await DataGuardPipeProtocol
                        .WriteMessageAsync(eventServerStream, pushFrame, ct)
                        .ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (
                ex is EndOfStreamException ||
                ex is IOException ||
                ex is OperationCanceledException ||
                ex is ObjectDisposedException ||
                ex is InvalidDataException)
            {
            }
            catch
            {
            }
        }

        private static bool IsValidPipeName(string pipeName)
        {
            if (string.IsNullOrEmpty(pipeName) ||
                pipeName.Length <= PipePrefix.Length ||
                pipeName.Length > MaxPipeNameLength ||
                !pipeName.StartsWith(PipePrefix, StringComparison.Ordinal))
            {
                return false;
            }

            for (int i = 0; i < pipeName.Length; i++)
            {
                char c = pipeName[i];
                bool isAllowed =
                    (c >= 'A' && c <= 'Z') ||
                    (c >= 'a' && c <= 'z') ||
                    (c >= '0' && c <= '9') ||
                    c == '.' || c == '_' || c == '-';
                if (!isAllowed)
                {
                    return false;
                }
            }

            return true;
        }

        private static bool TryValidateSecurityIdentifier(string sidString)
        {
            if (string.IsNullOrWhiteSpace(sidString) || !sidString.StartsWith("S-1-", StringComparison.Ordinal))
            {
                return false;
            }

            try
            {
                _ = new SecurityIdentifier(sidString);
                return true;
            }
            catch (Exception ex) when (
                ex is ArgumentException ||
                ex is FormatException ||
                ex is PlatformNotSupportedException)
            {
                return false;
            }
        }

        private static PipeSecurity BuildPipeSecurity(string userSidString)
        {
            PipeSecurity security = new PipeSecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

            SecurityIdentifier adminsSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            SecurityIdentifier systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            SecurityIdentifier userSid = new SecurityIdentifier(userSidString);
            SecurityIdentifier networkSid = new SecurityIdentifier(WellKnownSidType.NetworkSid, null);

            security.AddAccessRule(new PipeAccessRule(adminsSid, PipeAccessRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(systemSid, PipeAccessRights.FullControl, AccessControlType.Allow));
            // Grant only ReadWrite (no CreateNewInstance) to the launching user's SID.
            security.AddAccessRule(new PipeAccessRule(userSid, PipeAccessRights.ReadWrite, AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(networkSid, PipeAccessRights.FullControl, AccessControlType.Deny));

            return security;
        }

        private static int CountAppliedExecutables(List<string> requestedPaths, List<string> skippedPaths)
        {
            if (requestedPaths == null || requestedPaths.Count == 0)
            {
                return 0;
            }

            HashSet<string> skipped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (skippedPaths != null)
            {
                for (int i = 0; i < skippedPaths.Count; i++)
                {
                    if (!string.IsNullOrWhiteSpace(skippedPaths[i]))
                    {
                        skipped.Add(DataGuardAppResolver.NormalizePathKey(skippedPaths[i]));
                    }
                }
            }

            HashSet<string> applied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < requestedPaths.Count; i++)
            {
                string path = requestedPaths[i];
                if (!string.IsNullOrWhiteSpace(path))
                {
                    string key = DataGuardAppResolver.NormalizePathKey(path);
                    if (!skipped.Contains(key))
                    {
                        applied.Add(key);
                    }
                }
            }

            return applied.Count;
        }

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientProcessId);
    }
}
