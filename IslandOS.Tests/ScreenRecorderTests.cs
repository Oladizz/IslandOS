using System;
using System.IO.Pipes;
using System.Linq;
using System.Security.Principal;
using System.Threading.Tasks;
using System.Xml.Linq;
using IslandOS.UI;
using Xunit;

namespace IslandOS.Tests
{
    public sealed class ScreenRecorderTests
    {

        [Theory]
        [InlineData("start", RecorderCommandAction.Start, null, null)]
        [InlineData("/start", RecorderCommandAction.Start, null, null)]
        [InlineData("record", RecorderCommandAction.Start, null, null)]
        [InlineData("rec", RecorderCommandAction.Start, null, null)]
        [InlineData("start screen", RecorderCommandAction.Start, null, RecorderCaptureMode.FullScreen)]
        [InlineData("record fullscreen", RecorderCommandAction.Start, null, RecorderCaptureMode.FullScreen)]
        [InlineData("start window", RecorderCommandAction.Start, null, RecorderCaptureMode.Window)]
        [InlineData("record win", RecorderCommandAction.Start, null, RecorderCaptureMode.Window)]
        [InlineData("stop", RecorderCommandAction.Stop, null, null)]
        [InlineData("end", RecorderCommandAction.Stop, null, null)]
        [InlineData("toggle", RecorderCommandAction.ToggleStartStop, null, null)]
        [InlineData("toggle pause", RecorderCommandAction.TogglePause, null, null)]
        [InlineData("pause", RecorderCommandAction.Pause, true, null)]
        [InlineData("resume", RecorderCommandAction.Resume, false, null)]
        [InlineData("unpause", RecorderCommandAction.Resume, false, null)]
        [InlineData("mic", RecorderCommandAction.ToggleMic, null, null)]
        [InlineData("mic on", RecorderCommandAction.SetMic, true, null)]
        [InlineData("mic off", RecorderCommandAction.SetMic, false, null)]
        [InlineData("mute", RecorderCommandAction.SetMic, false, null)]
        [InlineData("unmute", RecorderCommandAction.SetMic, true, null)]
        [InlineData("nc", RecorderCommandAction.ToggleNoiseCancellation, null, null)]
        [InlineData("nc on", RecorderCommandAction.SetNoiseCancellation, true, null)]
        [InlineData("nc off", RecorderCommandAction.SetNoiseCancellation, false, null)]
        [InlineData("noise off", RecorderCommandAction.SetNoiseCancellation, false, null)]
        [InlineData("denoise on", RecorderCommandAction.SetNoiseCancellation, true, null)]
        [InlineData("audio", RecorderCommandAction.ToggleSystemAudio, null, null)]
        [InlineData("audio on", RecorderCommandAction.SetSystemAudio, true, null)]
        [InlineData("audio off", RecorderCommandAction.SetSystemAudio, false, null)]
        [InlineData("system audio off", RecorderCommandAction.SetSystemAudio, false, null)]
        [InlineData("cam", RecorderCommandAction.ToggleCamera, null, null)]
        [InlineData("cam on", RecorderCommandAction.SetCamera, true, null)]
        [InlineData("cam off", RecorderCommandAction.SetCamera, false, null)]
        [InlineData("camera on", RecorderCommandAction.SetCamera, true, null)]
        [InlineData("webcam off", RecorderCommandAction.SetCamera, false, null)]
        [InlineData("folder", RecorderCommandAction.OpenFolder, null, null)]
        [InlineData("open", RecorderCommandAction.OpenFolder, null, null)]
        [InlineData("status", RecorderCommandAction.Status, null, null)]
        [InlineData("help", RecorderCommandAction.Help, null, null)]
        public void Parse_ValidCommands_ReturnsExpectedActionAndArguments(
            string input,
            RecorderCommandAction expectedAction,
            bool? expectedBool,
            RecorderCaptureMode? expectedMode)
        {
            var cmd = ScreenRecorderCommandParser.Parse(input);
            Assert.True(cmd.IsValid, $"Expected valid command for '{input}', got error: {cmd.ErrorMessage}");
            Assert.Equal(expectedAction, cmd.Action);
            Assert.Equal(expectedBool, cmd.BoolValue);
            Assert.Equal(expectedMode, cmd.CaptureMode);
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("foobar")]
        [InlineData("mic maybe")]
        [InlineData("nc loud")]
        [InlineData("cam sideways")]
        [InlineData("audio banana")]
        public void Parse_InvalidCommands_ReturnsInvalidWithErrorMessage(string input)
        {
            var cmd = ScreenRecorderCommandParser.Parse(input);
            Assert.False(cmd.IsValid);
            Assert.Equal(RecorderCommandAction.None, cmd.Action);
            Assert.False(string.IsNullOrWhiteSpace(cmd.ErrorMessage));
        }

        [Fact]
        public void CliFlags_AreDefinedAsExpected()
        {
            Assert.Equal("--cmd", ScreenRecorderCommandParser.CliFlag);
            Assert.Equal("--record-cmd", ScreenRecorderCommandParser.LegacyCliFlag);
        }

        [Fact]
        public void PathHelper_FormatsDurationAndBuildsTimestampedMp4Path()
        {
            Assert.Equal("00:00", ScreenRecorderPathHelper.FormatDuration(TimeSpan.Zero));
            Assert.Equal("01:05", ScreenRecorderPathHelper.FormatDuration(new TimeSpan(0, 1, 5)));
            Assert.Equal("01:02:03", ScreenRecorderPathHelper.FormatDuration(new TimeSpan(1, 2, 3)));

            var dt = new DateTime(2026, 12, 26, 9, 8, 7);
            string path = ScreenRecorderPathHelper.BuildOutputFilePath("/tmp/videos", dt);
            Assert.EndsWith("IslandOS-Recording-2026-12-26_09-08-07.mp4", path);
        }

        [Fact]
        public void RecordingPillUxAndWiring_EnforcesLockedCompactPillAndCommandSupport()
        {
            XDocument doc = RepoTestHelper.LoadXml("IslandOS.UI", "MainWindow.xaml");

            // Recording pill controls & Record tab exist in XAML
            RepoTestHelper.RequireByXName(doc, "CollapsedRecording");
            RepoTestHelper.RequireByXName(doc, "RecPillPauseBtn");
            RepoTestHelper.RequireByXName(doc, "RecPillMicBtn");
            RepoTestHelper.RequireByXName(doc, "RecPillNcBtn");
            RepoTestHelper.RequireByXName(doc, "RecPillSysAudioBtn");
            RepoTestHelper.RequireByXName(doc, "RecPillCamBtn");
            RepoTestHelper.RequireByXName(doc, "RecPillStopBtn");
            RepoTestHelper.RequireByXName(doc, "RecordTab");
            RepoTestHelper.RequireByXName(doc, "RecordPanel");

            // Pill MUST NOT open/expand during active recording (compiled behavioral rules)
            Assert.False(RecordingInteractionPolicy.CanExpandIsland(isRecordingActive: true));
            Assert.True(RecordingInteractionPolicy.CanExpandIsland(isRecordingActive: false));
            Assert.False(RecordingInteractionPolicy.CanExpandOnHover(
                expandOnClick: false, isExpanded: false, isDraggingWindow: false, isOsdHudActive: false, isRecordingActive: true));
            Assert.True(RecordingInteractionPolicy.CanExpandOnHover(
                expandOnClick: false, isExpanded: false, isDraggingWindow: false, isOsdHudActive: false, isRecordingActive: false));
            Assert.False(RecordingInteractionPolicy.CanInstallUpdateNow(isRecordingActive: true));
            Assert.True(RecordingInteractionPolicy.ShouldExcludeWindowFromCapture(isRecordingActive: true));
            Assert.False(RecordingInteractionPolicy.ShouldExcludeWindowFromCapture(isRecordingActive: false));

            // Global hotkeys and CLI command forwarding definitions (compiled production catalog)
            var recorderHotkeys = GlobalHotkeyCatalog.RecorderHotkeys.ToDictionary(h => h.Id);
            Assert.Equal((GlobalHotkeyCatalog.ModCtrlShift, 0x52u), (recorderHotkeys[2].Modifiers, recorderHotkeys[2].VirtualKey));
            Assert.Equal((GlobalHotkeyCatalog.ModCtrlShift, 0x50u), (recorderHotkeys[3].Modifiers, recorderHotkeys[3].VirtualKey));
            Assert.Equal((GlobalHotkeyCatalog.ModCtrlShift, 0x4Du), (recorderHotkeys[4].Modifiers, recorderHotkeys[4].VirtualKey));
            Assert.Equal((GlobalHotkeyCatalog.ModCtrlShift, 0x4Eu), (recorderHotkeys[5].Modifiers, recorderHotkeys[5].VirtualKey));
            Assert.Equal((GlobalHotkeyCatalog.ModCtrlShift, 0x43u), (recorderHotkeys[6].Modifiers, recorderHotkeys[6].VirtualKey));
            Assert.Equal((GlobalHotkeyCatalog.ModCtrlShift, 0x41u), (recorderHotkeys[7].Modifiers, recorderHotkeys[7].VirtualKey));

            var cliPlan = AppLaunchPolicy.ResolveStartupRoute(new[] { ScreenRecorderCommandParser.CliFlag, "start", "screen" });
            Assert.Equal(StartupRouteKind.RecorderCliCommand, cliPlan.Route);
            Assert.Equal("start screen", cliPlan.CliCommandText);

            var legacyCliPlan = AppLaunchPolicy.ResolveStartupRoute(new[] { ScreenRecorderCommandParser.LegacyCliFlag, "stop" });
            Assert.Equal(StartupRouteKind.RecorderCliCommand, legacyCliPlan.Route);
            Assert.Equal("stop", legacyCliPlan.CliCommandText);

            // Split Record source (Screen / Window) and Mic audio mode (Both / System / Mic / Silent) dropdowns + Test NC button
            RepoTestHelper.RequireByXName(doc, "RecordSourceMenuBtn");
            RepoTestHelper.RequireByXName(doc, "RecordModeMenuScreen");
            RepoTestHelper.RequireByXName(doc, "RecordModeMenuWindow");
            RepoTestHelper.RequireByXName(doc, "RecordMicModeMenuBtn");
            RepoTestHelper.RequireByXName(doc, "RecordAudioMenuBoth");
            RepoTestHelper.RequireByXName(doc, "RecordAudioMenuSysOnly");
            RepoTestHelper.RequireByXName(doc, "RecordAudioMenuMicOnly");
            RepoTestHelper.RequireByXName(doc, "RecordAudioMenuSilent");
            RepoTestHelper.RequireByXName(doc, "RecordTestNcBtn");

            // Camera overlay DWM border-stripping & DPI scaling policy
            Assert.Equal(33, CameraOverlayDwmPolicy.DwmWindowCornerPreferenceAttribute);
            Assert.Equal(1, CameraOverlayDwmPolicy.DwmCornerDoNotRound);
            Assert.Equal(34, CameraOverlayDwmPolicy.DwmBorderColorAttribute);
            Assert.Equal(0xFFFFFFFEu, CameraOverlayDwmPolicy.DwmColorNone);
            Assert.Equal(188, CameraOverlayDwmPolicy.ComputePhysicalBubbleSizePx(96));
            Assert.Equal(282, CameraOverlayDwmPolicy.ComputePhysicalBubbleSizePx(144));
        }

        [Theory]
        [InlineData("system only", RecorderAudioMode.SystemOnly)]
        [InlineData("sys only", RecorderAudioMode.SystemOnly)]
        [InlineData("pc only", RecorderAudioMode.SystemOnly)]
        [InlineData("system sound only", RecorderAudioMode.SystemOnly)]
        [InlineData("mic only", RecorderAudioMode.MicOnly)]
        [InlineData("voice only", RecorderAudioMode.MicOnly)]
        [InlineData("both", RecorderAudioMode.Both)]
        [InlineData("audio both", RecorderAudioMode.Both)]
        [InlineData("silent", RecorderAudioMode.Silent)]
        [InlineData("no audio", RecorderAudioMode.Silent)]
        [InlineData("mute all", RecorderAudioMode.Silent)]
        public void Parse_AudioModePresetCommands_ReturnsExpectedAudioMode(string input, RecorderAudioMode expectedMode)
        {
            var cmd = ScreenRecorderCommandParser.Parse(input);
            Assert.True(cmd.IsValid, $"Expected valid command for '{input}', got error: {cmd.ErrorMessage}");
            Assert.Equal(RecorderCommandAction.SetAudioMode, cmd.Action);
            Assert.Equal(expectedMode, cmd.AudioMode);
        }

        [Theory]
        [InlineData("test mic")]
        [InlineData("test nc")]
        [InlineData("nc test")]
        public void Parse_TestMicCommands_ReturnsTestMicAction(string input)
        {
            var cmd = ScreenRecorderCommandParser.Parse(input);
            Assert.True(cmd.IsValid);
            Assert.Equal(RecorderCommandAction.TestMic, cmd.Action);
        }

        [Fact]
        public void HadCaptionAudioThisSession_PersistsAfterMidSessionMute_AndResetsOnNewSession()
        {
            var state = new RecorderStateSnapshot
            {
                IsRecording = true,
                CaptionsEnabled = true,
                MicEnabled = true
            };

            state.ResetSessionCaptionAudio();
            Assert.True(state.HadCaptionAudioThisSession);

            // Muting the microphone or disabling captions mid-session must preserve the flag
            state.MicEnabled = false;
            state.UpdateSessionCaptionAudioFlag();
            Assert.True(state.HadCaptionAudioThisSession);

            state.CaptionsEnabled = false;
            state.UpdateSessionCaptionAudioFlag();
            Assert.True(state.HadCaptionAudioThisSession);

            // Starting a new session with mic muted resets the flag to false
            state.CaptionsEnabled = true;
            state.MicEnabled = false;
            state.ResetSessionCaptionAudio();
            Assert.False(state.HadCaptionAudioThisSession);

            // Enabling mic mid-session while captions are on sets the flag to true
            state.MicEnabled = true;
            state.UpdateSessionCaptionAudioFlag();
            Assert.True(state.HadCaptionAudioThisSession);

            // Outside recording, enabling both does not mark a session as having caption audio
            state.IsRecording = false;
            state.ResetSessionCaptionAudio();
            Assert.False(state.HadCaptionAudioThisSession);
            state.UpdateSessionCaptionAudioFlag();
            Assert.False(state.HadCaptionAudioThisSession);
        }

        [Fact]
        public void RecorderLifecycleAndCaptionWiring_PollsNativeErrorsAndUsesSessionCaptionFlag()
        {
            using var controller = new ScreenRecorderController();

            // PollNativeStatus safely handles missing native DLL on non-Windows/headless test hosts.
            var (isRecording, _) = controller.PollNativeStatus();
            Assert.False(isRecording);

            // Session caption audio flag updates cleanly via controller setters and drives post-stop caption generation.
            controller.State.IsRecording = true;
            controller.SetCaptionsEnabled(true);
            controller.SetMicEnabled(true);
            Assert.True(controller.State.HadCaptionAudioThisSession);

            controller.SetMicEnabled(false);
            Assert.True(controller.State.HadCaptionAudioThisSession);
            Assert.True(RecordingInteractionPolicy.ShouldGenerateCaptionsAfterStop(
                controller.State.HadCaptionAudioThisSession,
                hasOutputFile: true,
                unexpectedNativeError: null));

            // Unexpected native errors suppress post-stop caption generation.
            Assert.False(RecordingInteractionPolicy.ShouldGenerateCaptionsAfterStop(
                controller.State.HadCaptionAudioThisSession,
                hasOutputFile: true,
                unexpectedNativeError: "Encoder failed"));
            Assert.False(RecordingInteractionPolicy.ShouldGenerateCaptionsAfterStop(
                hadCaptionAudioThisSession: false,
                hasOutputFile: true,
                unexpectedNativeError: null));
        }

        [Fact]
        public void CommandPipeHardening_EnforcesFirstInstanceCurrentUserAndIdentification()
        {
            // Server enforces first-instance ownership, current-user scope, and asynchronous I/O.
            Assert.True(ScreenRecorderController.CommandPipeServerOptions.HasFlag(PipeOptions.FirstPipeInstance));
            Assert.True(ScreenRecorderController.CommandPipeServerOptions.HasFlag(PipeOptions.CurrentUserOnly));
            Assert.True(ScreenRecorderController.CommandPipeServerOptions.HasFlag(PipeOptions.Asynchronous));

            // Client restricts server ownership and prevents token impersonation.
            Assert.True(ScreenRecorderController.CommandPipeClientOptions.HasFlag(PipeOptions.Asynchronous));
            Assert.True(ScreenRecorderController.CommandPipeClientOptions.HasFlag(PipeOptions.CurrentUserOnly));
            Assert.Equal(TokenImpersonationLevel.Identification, ScreenRecorderController.CommandPipeClientImpersonationLevel);
        }

        [Fact]
        public async Task CommandPipe_SameUserRoundTrip_SucceedsAndReusesPipeOnWindows()
        {
            if (!OperatingSystem.IsWindows())
            {
                return;
            }

            string testPipeName = "IslandOS.RecorderCmd.Test." + Guid.NewGuid().ToString("N");

            using (var controller = new ScreenRecorderController())
            {
                controller.StartCommandPipeServer(
                    cmd => Task.FromResult($"ACK:{cmd}"),
                    testPipeName);

                // First command succeeds over the hardened same-user pipe
                var first = await ScreenRecorderController.SendCliCommandAsync("status", testPipeName, timeoutMs: 2500);
                Assert.True(first.Ok, $"Expected first command to succeed, got: {first.Response}");
                Assert.Equal("ACK:status", first.Response);

                // Second command succeeds over the same reused pipe instance (Disconnect + WaitForConnectionAsync)
                var second = await ScreenRecorderController.SendCliCommandAsync("help", testPipeName, timeoutMs: 2500);
                Assert.True(second.Ok, $"Expected second command to succeed, got: {second.Response}");
                Assert.Equal("ACK:help", second.Response);

                // A second controller instance fails cleanly on FirstPipeInstance without disrupting the owner
                using var duplicate = new ScreenRecorderController();
                duplicate.StartCommandPipeServer(
                    cmd => Task.FromResult($"DUP:{cmd}"),
                    testPipeName);

                var third = await ScreenRecorderController.SendCliCommandAsync("status", testPipeName, timeoutMs: 2500);
                Assert.True(third.Ok, $"Expected original server to remain active, got: {third.Response}");
                Assert.Equal("ACK:status", third.Response);
            }

            // After Dispose(), the pipe handle is released immediately so a new instance can bind cleanly
            using var replacement = new ScreenRecorderController();
            replacement.StartCommandPipeServer(
                cmd => Task.FromResult($"NEW:{cmd}"),
                testPipeName);

            var afterDispose = await ScreenRecorderController.SendCliCommandAsync("status", testPipeName, timeoutMs: 2500);
            Assert.True(afterDispose.Ok, $"Expected replacement server to bind after Dispose, got: {afterDispose.Response}");
            Assert.Equal("NEW:status", afterDispose.Response);
        }
    }
}
