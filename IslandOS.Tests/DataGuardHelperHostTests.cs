using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using IslandOS.UI;
using Xunit;

namespace IslandOS.Tests
{
    public sealed class DataGuardHelperHostTests
    {
        private const string ValidPipe = "IslandOS.DataGuard.abc_123-def";
        private const string ValidSid = "S-1-5-21-3623811015-3361044348-30300820-1013";

        private sealed class FakeWfpEngine : IDataGuardWfpEngine
        {
            public int ApplyCalls { get; private set; }
            public int DisposeCalls { get; private set; }
            public List<string> LastAllowedPaths { get; private set; }
            public bool LastAllowEssentials { get; private set; }
            public Func<IReadOnlyList<string>, bool, (int, List<string>)> ApplyHandler { get; set; }
            public List<DataGuardBlockedEvent> DrainEvents { get; } = new List<DataGuardBlockedEvent>();
            public List<DataGuardBlockedEvent> RecentEvents { get; } = new List<DataGuardBlockedEvent>();

            public event Action<DataGuardBlockedEvent> BlockedEventRecorded;

            public void EmitBlockedEvent(DataGuardBlockedEvent evt)
            {
                BlockedEventRecorded?.Invoke(evt);
            }

            public (int AppliedRuleCount, List<string> SkippedPaths) ApplyRules(
                IReadOnlyList<string> allowedExecutablePaths,
                bool allowEssentials)
            {
                ApplyCalls++;
                LastAllowedPaths = allowedExecutablePaths != null ? new List<string>(allowedExecutablePaths) : new List<string>();
                LastAllowEssentials = allowEssentials;

                if (ApplyHandler != null)
                {
                    return ApplyHandler(allowedExecutablePaths, allowEssentials);
                }

                return (LastAllowedPaths.Count * 2 + (allowEssentials ? 4 : 0), new List<string>());
            }

            public List<DataGuardBlockedEvent> DrainBlockedEvents(int maxCount)
            {
                int count = Math.Min(maxCount, DrainEvents.Count);
                var result = DrainEvents.GetRange(0, count);
                DrainEvents.RemoveRange(0, count);
                return result;
            }

            public List<DataGuardBlockedEvent> GetRecentBlockedEvents()
            {
                return new List<DataGuardBlockedEvent>(RecentEvents);
            }

            public void Dispose()
            {
                DisposeCalls++;
            }
        }

        [Fact]
        public void TryParseArgs_ValidArgumentsInAnyOrder_Succeeds()
        {
            string[] args =
            {
                DataGuardPipeProtocol.HelperFlag,
                "--user-sid", ValidSid,
                "--parent-pid", "4242",
                "--pipe", ValidPipe
            };

            bool ok = DataGuardHelperHost.TryParseArgs(args, out string pipeName, out int parentPid, out string userSid);

            Assert.True(ok);
            Assert.Equal(ValidPipe, pipeName);
            Assert.Equal(4242, parentPid);
            Assert.Equal(ValidSid, userSid);
        }

        [Theory]
        [InlineData("--wrong-flag", ValidPipe, "1234", ValidSid)]
        [InlineData("--data-guard-helper", "WrongPrefix.abc", "1234", ValidSid)]
        [InlineData("--data-guard-helper", "IslandOS.DataGuard.", "1234", ValidSid)]
        [InlineData("--data-guard-helper", "IslandOS.DataGuard.bad\\slash", "1234", ValidSid)]
        [InlineData("--data-guard-helper", "IslandOS.DataGuard.bad space", "1234", ValidSid)]
        [InlineData("--data-guard-helper", ValidPipe, "0", ValidSid)]
        [InlineData("--data-guard-helper", ValidPipe, "-5", ValidSid)]
        [InlineData("--data-guard-helper", ValidPipe, "notanumber", ValidSid)]
        [InlineData("--data-guard-helper", ValidPipe, "1234", "not-a-sid")]
        [InlineData("--data-guard-helper", ValidPipe, "1234", "S-1-5")]
        [InlineData("--data-guard-helper", ValidPipe, "1234", "S-1-5-abc")]
        public void TryParseArgs_RejectsInvalidFlagsPipesPidsAndSids(
            string firstFlag,
            string pipe,
            string pid,
            string sid)
        {
            string[] args =
            {
                firstFlag,
                "--pipe", pipe,
                "--parent-pid", pid,
                "--user-sid", sid
            };

            bool ok = DataGuardHelperHost.TryParseArgs(args, out _, out _, out _);
            Assert.False(ok);
        }

        [Fact]
        public void TryParseArgs_RejectsNullWrongLengthDuplicateOrUnknownFlags()
        {
            Assert.False(DataGuardHelperHost.TryParseArgs(null, out _, out _, out _));
            Assert.False(DataGuardHelperHost.TryParseArgs(Array.Empty<string>(), out _, out _, out _));
            Assert.False(DataGuardHelperHost.TryParseArgs(new[] { DataGuardPipeProtocol.HelperFlag, "--pipe", ValidPipe }, out _, out _, out _));

            // Duplicate --pipe
            Assert.False(DataGuardHelperHost.TryParseArgs(new[]
            {
                DataGuardPipeProtocol.HelperFlag,
                "--pipe", ValidPipe,
                "--pipe", ValidPipe,
                "--user-sid", ValidSid
            }, out _, out _, out _));

            // Unknown flag
            Assert.False(DataGuardHelperHost.TryParseArgs(new[]
            {
                DataGuardPipeProtocol.HelperFlag,
                "--pipe", ValidPipe,
                "--parent-pid", "100",
                "--unknown", ValidSid
            }, out _, out _, out _));

            // Pipe name exceeding 128 chars
            string longPipe = "IslandOS.DataGuard." + new string('a', 120);
            Assert.False(DataGuardHelperHost.TryParseArgs(new[]
            {
                DataGuardPipeProtocol.HelperFlag,
                "--pipe", longPipe,
                "--parent-pid", "100",
                "--user-sid", ValidSid
            }, out _, out _, out _));
        }

        [Fact]
        public async Task RunCommandLoopAsync_HandlesStatusSyncEventsBlockedAndStopAndDisposesEngine()
        {
            var fakeEngine = new FakeWfpEngine();
            fakeEngine.ApplyHandler = (paths, allowEssentials) =>
                (14, new List<string> { @"C:\Apps\Missing.exe" });

            var blockedEvent = new DataGuardBlockedEvent
            {
                ExecutablePath = @"C:\Apps\Blocked.exe",
                DisplayName = "Blocked",
                BlockCount = 2
            };
            fakeEngine.DrainEvents.Add(blockedEvent);
            fakeEngine.RecentEvents.Add(blockedEvent);

            var input = new MemoryStream();
            await DataGuardPipeProtocol.WriteMessageAsync(input, new DataGuardCommand { Command = "status" }, CancellationToken.None);
            await DataGuardPipeProtocol.WriteMessageAsync(input, new DataGuardCommand
            {
                Command = "sync",
                AllowEssentials = true,
                AllowedExecutablePaths = new List<string>
                {
                    @"C:\Apps\Browser.exe",
                    @"C:\Apps\browser.exe", // duplicate case-insensitive
                    @"C:\Apps\Missing.exe"
                }
            }, CancellationToken.None);
            await DataGuardPipeProtocol.WriteMessageAsync(input, new DataGuardCommand { Command = "events" }, CancellationToken.None);
            await DataGuardPipeProtocol.WriteMessageAsync(input, new DataGuardCommand { Command = "blocked" }, CancellationToken.None);
            await DataGuardPipeProtocol.WriteMessageAsync(input, new DataGuardCommand { Command = "stop" }, CancellationToken.None);
            input.Position = 0;

            var output = new MemoryStream();
            var channel = Channel.CreateUnbounded<DataGuardBlockedEvent>();
            int factoryCalls = 0;

            int exitCode = await DataGuardHelperHost.RunCommandLoopAsync(
                input,
                output,
                engineFactory: () =>
                {
                    factoryCalls++;
                    return fakeEngine;
                },
                blockedEventWriter: channel.Writer,
                ct: CancellationToken.None);

            Assert.Equal(0, exitCode);
            Assert.Equal(1, factoryCalls);
            Assert.Equal(1, fakeEngine.ApplyCalls);
            Assert.Equal(1, fakeEngine.DisposeCalls);

            output.Position = 0;
            var statusResp = await DataGuardPipeProtocol.ReadMessageAsync<DataGuardResponse>(output, CancellationToken.None);
            Assert.True(statusResp.Ok);
            Assert.False(statusResp.IsActive);
            Assert.Equal(0, statusResp.AppliedRuleCount);

            var syncResp = await DataGuardPipeProtocol.ReadMessageAsync<DataGuardResponse>(output, CancellationToken.None);
            Assert.True(syncResp.Ok);
            Assert.True(syncResp.IsActive);
            Assert.Equal(14, syncResp.AppliedRuleCount);
            Assert.Equal(1, syncResp.AllowedExecutableCount);
            Assert.Single(syncResp.SkippedPaths);

            var eventsResp = await DataGuardPipeProtocol.ReadMessageAsync<DataGuardResponse>(output, CancellationToken.None);
            Assert.True(eventsResp.Ok);
            Assert.Single(eventsResp.BlockedEvents);
            Assert.Equal("Blocked", eventsResp.BlockedEvents[0].DisplayName);

            var blockedResp = await DataGuardPipeProtocol.ReadMessageAsync<DataGuardResponse>(output, CancellationToken.None);
            Assert.True(blockedResp.Ok);
            Assert.Single(blockedResp.BlockedEvents);

            var stopResp = await DataGuardPipeProtocol.ReadMessageAsync<DataGuardResponse>(output, CancellationToken.None);
            Assert.True(stopResp.Ok);
            Assert.False(stopResp.IsActive);
            Assert.Equal(0, stopResp.AppliedRuleCount);
            Assert.Equal(0, stopResp.AllowedExecutableCount);
        }

        [Fact]
        public async Task RunCommandLoopAsync_DisposesEngineOnUnexpectedEofAndHandlesInvalidOrFailingCommands()
        {
            var fakeEngine = new FakeWfpEngine();
            int callIndex = 0;
            fakeEngine.ApplyHandler = (_, _) =>
            {
                callIndex++;
                if (callIndex == 1)
                {
                    throw new InvalidOperationException("Simulated BFE transaction error");
                }
                return (6, new List<string>());
            };

            var input = new MemoryStream();
            // 1. Invalid command -> Ok=false, loop continues
            await DataGuardPipeProtocol.WriteMessageAsync(input, new DataGuardCommand { Command = "bogus" }, CancellationToken.None);
            // 2. First sync throws InvalidOperationException -> Ok=false, loop continues
            await DataGuardPipeProtocol.WriteMessageAsync(input, new DataGuardCommand
            {
                Command = "sync",
                AllowEssentials = true,
                AllowedExecutablePaths = new List<string> { @"C:\Apps\One.exe" }
            }, CancellationToken.None);
            // 3. Second sync succeeds -> Ok=true, then stream hits EOF (disconnect) without "stop"
            await DataGuardPipeProtocol.WriteMessageAsync(input, new DataGuardCommand
            {
                Command = "sync",
                AllowEssentials = true,
                AllowedExecutablePaths = new List<string> { @"C:\Apps\One.exe" }
            }, CancellationToken.None);
            input.Position = 0;

            var output = new MemoryStream();
            int exitCode = await DataGuardHelperHost.RunCommandLoopAsync(
                input,
                output,
                engineFactory: () => fakeEngine,
                ct: CancellationToken.None);

            Assert.Equal(0, exitCode);
            Assert.Equal(1, fakeEngine.DisposeCalls);

            output.Position = 0;
            var bogusResp = await DataGuardPipeProtocol.ReadMessageAsync<DataGuardResponse>(output, CancellationToken.None);
            Assert.False(bogusResp.Ok);
            Assert.False(string.IsNullOrWhiteSpace(bogusResp.Error));

            var failedSyncResp = await DataGuardPipeProtocol.ReadMessageAsync<DataGuardResponse>(output, CancellationToken.None);
            Assert.False(failedSyncResp.Ok);
            Assert.Contains("Simulated BFE transaction error", failedSyncResp.Error);
            Assert.False(failedSyncResp.IsActive);

            var okSyncResp = await DataGuardPipeProtocol.ReadMessageAsync<DataGuardResponse>(output, CancellationToken.None);
            Assert.True(okSyncResp.Ok);
            Assert.True(okSyncResp.IsActive);
            Assert.Equal(6, okSyncResp.AppliedRuleCount);
            Assert.Equal(1, okSyncResp.AllowedExecutableCount);
        }

        [Fact]
        public void CountAppliedExecutables_DeduplicatesCaseInsensitivelyAndSubtractsSkipped()
        {
            Assert.Equal(0, DataGuardHelperHost.CountAppliedExecutables(null, null));
            Assert.Equal(0, DataGuardHelperHost.CountAppliedExecutables(new List<string>(), null));

            var requested = new List<string>
            {
                @"C:\Program Files\AppA\app.exe",
                @"c:\program files\appa\APP.EXE",
                @"C:\Program Files\AppB\b.exe",
                @"C:\Program Files\Missing\m.exe",
                "   "
            };
            var skipped = new List<string>
            {
                @"c:\program files\missing\M.EXE"
            };

            Assert.Equal(2, DataGuardHelperHost.CountAppliedExecutables(requested, skipped));
        }
    }
}
