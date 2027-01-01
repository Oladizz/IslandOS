using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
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
                Assert.True(
                    controller.StartCommandPipeServer(
                        cmd => Task.FromResult($"ACK:{cmd}"),
                        testPipeName),
                    "Expected primary command pipe server to bind.");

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
                Assert.False(
                    duplicate.StartCommandPipeServer(
                        cmd => Task.FromResult($"DUP:{cmd}"),
                        testPipeName),
                    "Expected duplicate server to fail cleanly on FirstPipeInstance.");

                var third = await ScreenRecorderController.SendCliCommandAsync("status", testPipeName, timeoutMs: 2500);
                Assert.True(third.Ok, $"Expected original server to remain active, got: {third.Response}");
                Assert.Equal("ACK:status", third.Response);
            }

            // After Dispose(), the pipe handle is released immediately so a new instance can bind cleanly
            using var replacement = new ScreenRecorderController();
            Assert.True(
                replacement.StartCommandPipeServer(
                    cmd => Task.FromResult($"NEW:{cmd}"),
                    testPipeName),
                "Expected replacement server to bind immediately after Dispose.");

            var afterDispose = await ScreenRecorderController.SendCliCommandAsync("status", testPipeName, timeoutMs: 2500);
            Assert.True(afterDispose.Ok, $"Expected replacement server to bind after Dispose, got: {afterDispose.Response}");
            Assert.Equal("NEW:status", afterDispose.Response);
        }

        [Fact]
        public async Task CommandPipe_RapidDisposeAndRebind_RepeatedlySucceedsWithSyncAndAsyncDispose()
        {
            string testPipeName = "IslandOS.RecorderCmd.Rebind." + Guid.NewGuid().ToString("N");

            for (int i = 0; i < 6; i++)
            {
                var controller = new ScreenRecorderController();
                try
                {
                    Assert.True(
                        controller.StartCommandPipeServer(
                            cmd => Task.FromResult($"GEN{i}:{cmd}"),
                            testPipeName),
                        $"Expected generation {i} server to bind immediately after previous dispose.");

                    var response = await ScreenRecorderController.SendCliCommandAsync("status", testPipeName, timeoutMs: 2500);
                    Assert.True(response.Ok, $"Expected generation {i} command to succeed, got: {response.Response}");
                    Assert.Equal($"GEN{i}:status", response.Response);
                }
                finally
                {
                    if (i % 2 == 0)
                    {
                        controller.Dispose();
                    }
                    else
                    {
                        await controller.DisposeAsync();
                    }
                }
            }
        }

        [Theory]
        [InlineData(500, 300, 20, 0, 1.0, 188, 1920, 1080, 520, 300)]
        [InlineData(500, 300, -20, -20, 1.5, 282, 1920, 1080, 470, 270)]
        [InlineData(10, 5, -20, -20, 1.0, 188, 1920, 1080, 0, 0)]
        [InlineData(1720, 880, 20, 20, 1.0, 188, 1920, 1080, 1732, 892)]
        [InlineData(1730, 890, 20, 20, 2.0, 376, 1920, 1080, 1544, 704)]
        [InlineData(50, 50, 20, 20, 1.0, 200, 150, 120, 0, 0)]
        public void CameraOverlayPositionHelper_ComputeNudgedPosition_ScalesDpiAndClampsToScreenBounds(
            int currentX,
            int currentY,
            int dxLogical,
            int dyLogical,
            double dpiScale,
            int bubbleSize,
            int screenWidth,
            int screenHeight,
            int expectedX,
            int expectedY)
        {
            var (x, y) = CameraOverlayPositionHelper.ComputeNudgedPosition(
                currentX, currentY, dxLogical, dyLogical, dpiScale, bubbleSize, screenWidth, screenHeight);

            Assert.Equal(expectedX, x);
            Assert.Equal(expectedY, y);
        }

        [Fact]
        public void CameraOverlayPositionHelper_ClampPosition_HandlesNegativeUnderflowAndScreenEdgeOverflow()
        {
            Assert.Equal((0, 0), CameraOverlayPositionHelper.ClampPosition(-40, -15, 188, 1920, 1080));
            Assert.Equal((1732, 892), CameraOverlayPositionHelper.ClampPosition(2500, 1500, 188, 1920, 1080));
            Assert.Equal((640, 360), CameraOverlayPositionHelper.ClampPosition(640, 360, 188, 1920, 1080));

            var defaultPos = CameraOverlayPositionHelper.ComputeDefaultPosition(1.0, 188, 1920, 1080);
            Assert.Equal((1920 - 188 - 28, 1080 - 188 - 76), defaultPos);
        }

        [Fact]
        public void CameraNudgeAndShelfCopyWiring_ProvidesKeyboardAndSinglePointerAlternatives()
        {
            string root = RepoTestHelper.GetRepoRoot();
            string camCs = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "CameraOverlayWindow.cs"));
            string xaml = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "MainWindow.xaml"));
            string codeBehind = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "MainWindow.xaml.cs"));

            // CameraOverlayWindow exposes nudge/reset APIs, focusable ContentControl, and arrow/Home key handling
            Assert.Contains("public void NudgePosition(int dxLogical, int dyLogical)", camCs);
            Assert.Contains("public void ResetPosition()", camCs);
            Assert.Contains("CameraOverlayPositionHelper.ClampPosition", camCs);
            Assert.Contains("CameraOverlayPositionHelper.ComputeNudgedPosition", camCs);
            Assert.Contains("new ContentControl", camCs);
            Assert.Contains("IsTabStop = true", camCs);
            Assert.Contains("focusHost.KeyDown += OnKeyDown;", camCs);
            Assert.Contains("VirtualKey.Left", camCs);
            Assert.Contains("VirtualKey.Right", camCs);
            Assert.Contains("VirtualKey.Up", camCs);
            Assert.Contains("VirtualKey.Down", camCs);
            Assert.Contains("VirtualKey.Home", camCs);

            // RecordPanel includes CameraPositionNudgeRow with Left/Up/Down/Right/Reset buttons
            Assert.Contains("x:Name=\"CameraPositionNudgeRow\"", xaml);
            Assert.Contains("Click=\"NudgeCameraPosition_Click\"", xaml);
            Assert.Contains("Click=\"ResetCameraPosition_Click\"", xaml);
            Assert.Contains("AutomationProperties.Name=\"Move camera bubble left\"", xaml);
            Assert.Contains("AutomationProperties.Name=\"Move camera bubble up\"", xaml);
            Assert.Contains("AutomationProperties.Name=\"Move camera bubble down\"", xaml);
            Assert.Contains("AutomationProperties.Name=\"Move camera bubble right\"", xaml);
            Assert.Contains("AutomationProperties.Name=\"Reset camera bubble position\"", xaml);

            // MainWindow code-behind wires camera nudge/reset and visibility sync
            Assert.Contains("private void NudgeCameraPosition_Click(", codeBehind);
            Assert.Contains("private void ResetCameraPosition_Click(", codeBehind);
            Assert.Contains("_cameraOverlay.NudgePosition(dx, dy);", codeBehind);
            Assert.Contains("_cameraOverlay.ResetPosition();", codeBehind);
            Assert.Contains("CameraPositionNudgeRow.Visibility", codeBehind);

            // ShelfFileCardTemplate includes single-click Copy button wired to CopyShelfItem_Click
            Assert.Contains("Click=\"CopyShelfItem_Click\"", xaml);
            Assert.Contains("AccessibleName=\"{Binding CopyAccessibleName}\"", xaml);
            Assert.Contains("Glyph=\"&#xE8C8;\"", xaml);
            Assert.Contains("private void CopyShelfItem_Click(", codeBehind);
            Assert.Contains("public string CopyAccessibleName", codeBehind);
            Assert.Contains("_isSettingClipboardInternally = true;", codeBehind);
            Assert.Contains("HandleMissingShelfFileAsync(item.FilePath)", codeBehind);
        }

        [Fact]
        public async Task EnumerateCapturableWindows_HonorsCancellationToken()
        {
            using var controller = new ScreenRecorderController();
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            Assert.Throws<OperationCanceledException>(
                () => controller.EnumerateCapturableWindows(IntPtr.Zero, cts.Token));

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => controller.EnumerateCapturableWindowsAsync(IntPtr.Zero, cts.Token));
        }

        [Fact]
        public void ResolveProcessNameCached_DeduplicatesPidLookupsAndCachesFailures()
        {
            var cache = new Dictionary<uint, string>();
            var callCounts = new Dictionary<uint, int>();

            string Lookup(uint pid)
            {
                callCounts[pid] = callCounts.TryGetValue(pid, out int count) ? count + 1 : 1;
                return pid switch
                {
                    101u => "chrome",
                    202u => "",
                    303u => throw new InvalidOperationException("Simulated access denied"),
                    _ => "other"
                };
            }

            Assert.Equal("chrome", ScreenRecorderController.ResolveProcessNameCached(101u, cache, Lookup));
            Assert.Equal("chrome", ScreenRecorderController.ResolveProcessNameCached(101u, cache, Lookup));
            Assert.Equal(1, callCounts[101u]);

            // Empty and throwing lookups are also cached per PID to avoid repeated OpenProcess calls
            Assert.Equal("", ScreenRecorderController.ResolveProcessNameCached(202u, cache, Lookup));
            Assert.Equal("", ScreenRecorderController.ResolveProcessNameCached(202u, cache, Lookup));
            Assert.Equal(1, callCounts[202u]);

            Assert.Equal("", ScreenRecorderController.ResolveProcessNameCached(303u, cache, Lookup));
            Assert.Equal("", ScreenRecorderController.ResolveProcessNameCached(303u, cache, Lookup));
            Assert.Equal(1, callCounts[303u]);

            // PID 0 never invokes the lookup delegate
            Assert.Equal("", ScreenRecorderController.ResolveProcessNameCached(0u, cache, Lookup));
            Assert.False(callCounts.ContainsKey(0u));
        }

        [Fact]
        public void CapturableWindowEnumeration_UsesAsyncPathAndCachedWin32ProcessLookup()
        {
            string root = RepoTestHelper.GetRepoRoot();
            string controllerCs = File.ReadAllText(Path.Combine(root, "IslandOS.AppCore", "ScreenRecorderController.cs"));
            string codeBehind = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "MainWindow.xaml.cs"));

            // ScreenRecorderController uses lightweight Win32 process image lookup + PID cache + cancellation
            Assert.DoesNotContain("Process.GetProcessById", controllerCs);
            Assert.Contains("PROCESS_QUERY_LIMITED_INFORMATION", controllerCs);
            Assert.Contains("QueryFullProcessImageNameW", controllerCs);
            Assert.Contains("Path.GetFileNameWithoutExtension", controllerCs);
            Assert.Contains("EnumerateCapturableWindowsAsync", controllerCs);
            Assert.Contains("new Dictionary<uint, string>()", controllerCs);

            // MainWindow uses async refresh and async start without calling synchronous EnumerateCapturableWindows on the UI thread
            Assert.DoesNotContain("_recorderController.EnumerateCapturableWindows(", codeBehind);
            Assert.Contains("EnumerateCapturableWindowsAsync(_hwnd, cancellationToken)", codeBehind);
            Assert.Contains("RefreshCapturableWindowsAsync()", codeBehind);
            Assert.Contains("StartScreenRecordingAsync()", codeBehind);
            Assert.Contains("_capturableWindowsRefreshVersion", codeBehind);
            Assert.Contains("_isStartingRecording", codeBehind);
        }

        private sealed class FakeCameraOverlay : IRecorderCameraOverlay
        {
            private readonly TaskCompletionSource<(bool Ok, string Error)> _startTcs =
                new TaskCompletionSource<(bool Ok, string Error)>(TaskCreationOptions.RunContinuationsAsynchronously);

            public int DisposeCount { get; private set; }
            public bool IsOpen { get; private set; }

            public Task<(bool Ok, string Error)> StartAsync() => _startTcs.Task;

            public void CompleteStart(bool ok, string error = "")
            {
                if (ok && DisposeCount == 0)
                {
                    IsOpen = true;
                }
                _startTcs.TrySetResult((ok, error));
            }

            public void Dispose()
            {
                DisposeCount++;
                IsOpen = false;
            }
        }

        [Fact]
        public void NativeLivenessPolling_DetectsUnexpectedWorkerExitAndPreservesElapsed()
        {
            bool nativeActive = true;
            string nativeError = "";
            ulong nativeElapsedMs = 4500;

            using var controller = new ScreenRecorderController(
                isNativeRecording: () => nativeActive ? 1 : 0,
                getNativeLastError: () => nativeError,
                getNativeElapsedMs: () => nativeElapsedMs);

            controller.State.IsRecording = true;

            var aliveStatus = controller.PollNativeStatus();
            Assert.True(aliveStatus.IsRecording);
            Assert.Equal("", aliveStatus.LastError);

            TimeSpan elapsedBeforeExit = controller.RefreshElapsed();
            Assert.Equal(TimeSpan.FromMilliseconds(4500), elapsedBeforeExit);

            // Simulate native worker exiting unexpectedly with an error (elapsed resets to 0 natively)
            nativeActive = false;
            nativeError = "Video encode error: E_FAIL";
            nativeElapsedMs = 0;

            var stoppedStatus = controller.PollNativeStatus();
            Assert.False(stoppedStatus.IsRecording);
            Assert.Equal("Video encode error: E_FAIL", stoppedStatus.LastError);

            TimeSpan elapsedAfterExit = controller.RefreshElapsed();
            Assert.Equal(TimeSpan.FromMilliseconds(4500), elapsedAfterExit);
            Assert.Equal("Video encode error: E_FAIL", controller.State.StatusMessage);
        }

        [Fact]
        public async Task CameraCoordinator_ConcurrentTogglesAndMidStartStop_DisposeStaleOverlays()
        {
            var coordinator = new RecorderCameraCoordinator();
            var first = new FakeCameraOverlay();
            var second = new FakeCameraOverlay();

            // Start first toggle, then supersede with a second toggle before the first completes
            Task<(bool Ok, bool Enabled, string Message, bool WasSuperseded)> firstTask =
                coordinator.SetEnabledAsync(true, () => first);
            Task<(bool Ok, bool Enabled, string Message, bool WasSuperseded)> secondTask =
                coordinator.SetEnabledAsync(true, () => second);

            // First overlay should already be disposed when superseded
            Assert.True(first.DisposeCount >= 1);

            first.CompleteStart(true);
            second.CompleteStart(true);

            var firstResult = await firstTask;
            var secondResult = await secondTask;

            Assert.True(firstResult.WasSuperseded);
            Assert.True(secondResult.Ok);
            Assert.True(secondResult.Enabled);
            Assert.True(coordinator.IsOpen);
            Assert.Equal(0, second.DisposeCount);

            // Turn off camera cleanly and verify active overlay is disposed
            var offResult = await coordinator.SetEnabledAsync(false, () => new FakeCameraOverlay());
            Assert.True(offResult.Ok);
            Assert.False(offResult.Enabled);
            Assert.False(coordinator.IsOpen);
            Assert.Equal(1, second.DisposeCount);

            // Start a third overlay, then stop recording synchronously before StartAsync finishes
            var third = new FakeCameraOverlay();
            var thirdTask = coordinator.SetEnabledAsync(true, () => third);
            coordinator.InvalidateAndDispose();
            Assert.True(third.DisposeCount >= 1);

            third.CompleteStart(true);
            var thirdResult = await thirdTask;

            Assert.True(thirdResult.WasSuperseded);
            Assert.False(coordinator.IsOpen);
            Assert.False(third.IsOpen);
        }

        [Fact]
        public void StartPreconditions_RejectsStartWhileMicTestOrRecordingIsRunning()
        {
            Assert.False(ScreenRecorderController.TryValidateStartPreconditions(
                isRecordingActive: false,
                isMicTestRunning: true,
                out string micTestError));
            Assert.Contains("mic test", micTestError, StringComparison.OrdinalIgnoreCase);

            Assert.False(ScreenRecorderController.TryValidateStartPreconditions(
                isRecordingActive: true,
                isMicTestRunning: false,
                out string activeRecError));
            Assert.False(string.IsNullOrWhiteSpace(activeRecError));

            Assert.True(ScreenRecorderController.TryValidateStartPreconditions(
                isRecordingActive: false,
                isMicTestRunning: false,
                out string noError));
            Assert.Equal("", noError);
        }

        [Fact]
        public async Task DispatchPipeCommandAsync_CompletesWithErrorWhenDispatcherRejectsWork()
        {
            string rejectedReply = await ScreenRecorderController.DispatchPipeCommandAsync(
                tryEnqueue: _ => false,
                executeCommandAsync: () => Task.FromResult("SHOULD_NOT_RUN"));
            Assert.StartsWith("Error:", rejectedReply, StringComparison.Ordinal);

            string okReply = await ScreenRecorderController.DispatchPipeCommandAsync(
                tryEnqueue: action =>
                {
                    action();
                    return true;
                },
                executeCommandAsync: () => Task.FromResult("Recording started."));
            Assert.Equal("Recording started.", okReply);

            string exceptionReply = await ScreenRecorderController.DispatchPipeCommandAsync(
                tryEnqueue: action =>
                {
                    action();
                    return true;
                },
                executeCommandAsync: () => Task.FromException<string>(new InvalidOperationException("boom")));
            Assert.Equal("Error: boom", exceptionReply);
        }

        [Fact]
        public void RecorderGuardsWiring_EnforcesPostAwaitDisposalMicTestCheckPipeDispatchAndWarningSeparation()
        {
            string root = RepoTestHelper.GetRepoRoot();
            string camCs = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "CameraOverlayWindow.cs"));
            string codeBehind = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "MainWindow.xaml.cs"));
            string recorderRs = File.ReadAllText(Path.Combine(root, "IslandOS.Core", "src", "recorder.rs"));

            // CameraOverlayWindow rechecks _disposed after FindAllAsync and InitializeAsync
            int findIdx = camCs.IndexOf("FindAllAsync()", StringComparison.Ordinal);
            int initIdx = camCs.IndexOf("InitializeAsync(settings)", StringComparison.Ordinal);
            Assert.True(findIdx > 0 && initIdx > findIdx);
            Assert.Contains("if (_disposed)", camCs.Substring(findIdx, initIdx - findIdx));
            Assert.Contains("if (_disposed)", camCs.Substring(initIdx, 300));

            // MainWindow guards StartScreenRecording against _isMicTestRunning and checks TryEnqueue via DispatchPipeCommandAsync
            Assert.Contains("TryValidateStartPreconditions(_isRecordingActive, _isMicTestRunning", codeBehind);
            Assert.Contains("DispatchPipeCommandAsync(", codeBehind);
            Assert.Contains("_cameraOverlayCoordinator.InvalidateAndDispose()", codeBehind);

            // Rust recorder separates non-fatal mic warnings from fatal errors and does not swallow GetNextPacketSize()
            Assert.Contains("islandos_recorder_get_last_warning", recorderRs);
            Assert.Contains("set_last_warning(format!(\"Mic warning: {err}\"))", recorderRs);
            Assert.DoesNotContain("GetNextPacketSize().unwrap_or(0)", recorderRs);
        }

        [Fact]
        public async Task StopRecordingAsync_RunsOffCallerThread_DoesNotHoldLockAndDeduplicatesConcurrentCalls()
        {
            using var enteredNative = new ManualResetEventSlim(false);
            using var releaseNative = new ManualResetEventSlim(false);
            int nativeCalls = 0;

            await using var controller = new ScreenRecorderController(
                nativeStop: () =>
                {
                    Interlocked.Increment(ref nativeCalls);
                    enteredNative.Set();
                    releaseNative.Wait(TimeSpan.FromSeconds(5));
                    return 0;
                },
                nativeGetLastError: () => "",
                stopTimeout: TimeSpan.FromSeconds(2));

            controller.State.IsRecording = true;
            controller.State.LastOutputPath = "/tmp/IslandOS-Recording-test.mp4";

            Task<(bool Ok, string OutputPath, string Error)> firstStop = controller.StopRecordingAsync();
            Assert.True(enteredNative.Wait(TimeSpan.FromSeconds(2)), "Expected native stop to start on background thread.");

            // Lock must NOT be held across the native stop call.
            _ = controller.GetCurrentAudioMode();

            // Repeated stop call while in flight must reuse the in-flight task rather than invoking native stop twice.
            Task<(bool Ok, string OutputPath, string Error)> secondStop = controller.StopRecordingAsync();

            releaseNative.Set();
            var r1 = await firstStop;
            var r2 = await secondStop;

            Assert.Equal(1, Volatile.Read(ref nativeCalls));
            Assert.True(r1.Ok);
            Assert.True(r2.Ok);
            Assert.Equal("/tmp/IslandOS-Recording-test.mp4", r1.OutputPath);
            Assert.Equal(r1, r2);
            Assert.False(controller.State.IsRecording);
            Assert.False(controller.State.IsPaused);
        }

        [Fact]
        public async Task StopRecordingAsync_WhenNativeStopStalls_TimesOutWithinBoundAndClearsState()
        {
            using var releaseNative = new ManualResetEventSlim(false);

            await using var controller = new ScreenRecorderController(
                nativeStop: () =>
                {
                    releaseNative.Wait(TimeSpan.FromSeconds(5));
                    throw new InvalidOperationException("Late background failure after timeout");
                },
                nativeGetLastError: () => "",
                stopTimeout: TimeSpan.FromMilliseconds(80));

            controller.State.IsRecording = true;
            controller.State.IsPaused = true;
            controller.State.LastOutputPath = "/tmp/stalled.mp4";

            Stopwatch sw = Stopwatch.StartNew();
            var result = await controller.StopRecordingAsync();
            sw.Stop();

            Assert.False(result.Ok);
            Assert.Contains("Timed out", result.Error, StringComparison.OrdinalIgnoreCase);
            Assert.False(controller.State.IsRecording);
            Assert.False(controller.State.IsPaused);
            Assert.True(
                sw.ElapsedMilliseconds < 1500,
                $"Expected StopRecordingAsync to time out promptly, took {sw.ElapsedMilliseconds} ms.");

            // Late completion/fault of the background worker must not crash or restore recording state.
            releaseNative.Set();
            await Task.Delay(50);
            Assert.False(controller.State.IsRecording);
        }

        [Fact]
        public async Task DisposeAsync_AndDispose_AreIdempotentAndNonBlockingWhenStalled()
        {
            // DisposeAsync awaits active recording stop and is idempotent.
            int asyncNativeCalls = 0;
            var asyncController = new ScreenRecorderController(
                nativeStop: () =>
                {
                    Interlocked.Increment(ref asyncNativeCalls);
                    Thread.Sleep(20);
                    return 0;
                },
                nativeGetLastError: () => "",
                stopTimeout: TimeSpan.FromSeconds(2));
            asyncController.State.IsRecording = true;
            asyncController.State.LastOutputPath = "/tmp/dispose-async.mp4";

            await asyncController.DisposeAsync();
            await asyncController.DisposeAsync();
            asyncController.Dispose();

            Assert.Equal(1, Volatile.Read(ref asyncNativeCalls));
            Assert.False(asyncController.State.IsRecording);

            // Synchronous Dispose returns immediately without blocking on a stalled native stop.
            using var releaseStalled = new ManualResetEventSlim(false);
            var syncController = new ScreenRecorderController(
                nativeStop: () =>
                {
                    releaseStalled.Wait(TimeSpan.FromSeconds(5));
                    return 0;
                },
                nativeGetLastError: () => "",
                stopTimeout: TimeSpan.FromMilliseconds(100));
            syncController.State.IsRecording = true;

            Stopwatch sw = Stopwatch.StartNew();
            syncController.Dispose();
            syncController.Dispose();
            sw.Stop();

            releaseStalled.Set();
            Assert.True(
                sw.ElapsedMilliseconds < 100,
                $"Expected synchronous Dispose to return immediately, blocked for {sw.ElapsedMilliseconds} ms.");
        }

        [Fact]
        public void TryStopRecordingWithTimeout_WhenNotRecording_ReturnsTrueImmediately()
        {
            using var controller = new ScreenRecorderController();
            Assert.False(controller.State.IsRecording);
            Assert.True(controller.TryStopRecordingWithTimeout(TimeSpan.FromMilliseconds(50)));
        }

        [Fact]
        public void ShutdownHooksAndStopGating_AreWiredInMainWindowAppAndRecorderCore()
        {
            string root = RepoTestHelper.GetRepoRoot();
            string mainWindowCs = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "MainWindow.xaml.cs"));
            string appCs = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "App.xaml.cs"));
            string controllerCs = File.ReadAllText(Path.Combine(root, "IslandOS.AppCore", "ScreenRecorderController.cs"));
            string recorderRs = File.ReadAllText(Path.Combine(root, "IslandOS.Core", "src", "recorder.rs"));

            // WindowProc handles WM_QUERYENDSESSION with a bounded recording stop
            Assert.Contains("private const uint WM_QUERYENDSESSION = 0x0011;", mainWindowCs);
            Assert.Contains("else if (uMsg == WM_QUERYENDSESSION)", mainWindowCs);
            Assert.Contains("StopActiveRecordingForShutdown(TimeSpan.FromSeconds(4));", mainWindowCs);

            // App registers ProcessExit and invokes StopActiveRecordingForShutdown on exit & crash
            Assert.Contains("AppDomain.CurrentDomain.ProcessExit += CurrentDomain_ProcessExit;", appCs);
            Assert.Contains("s_mainWindow?.StopActiveRecordingForShutdown(", appCs);
            Assert.Contains("TryStopRecordingWithTimeout(", controllerCs);

            // StopScreenRecording gates RECORDING SAVED, RecordLastFileCard, and captions strictly on ok && File.Exists(outputPath)
            Assert.Contains("if (ok && !string.IsNullOrWhiteSpace(outputPath) && File.Exists(outputPath))", mainWindowCs);
            Assert.DoesNotContain("Saved with warning:", mainWindowCs);

            // Rust core uses explicit MPEG-4 container attributes, atomic staging, and RAII guards with WGC allocated before audio threads
            Assert.Contains("MF_TRANSCODE_CONTAINERTYPE", recorderRs);
            Assert.Contains("MFTranscodeContainerType_MPEG4", recorderRs);
            Assert.Contains("MF_SINK_WRITER_D3D_MANAGER", recorderRs);
            Assert.Contains("MFCreateDXGISurfaceBuffer", recorderRs);
            Assert.Contains("AUDCLNT_STREAMFLAGS_EVENTCALLBACK", recorderRs);
            Assert.Contains("WaitForMultipleObjects", recorderRs);
            Assert.Contains("RecordingFlagGuard::new(", recorderRs);
            Assert.Contains("WinRtGuard::new()", recorderRs);
            Assert.Contains("MediaFoundationGuard::new()", recorderRs);
            Assert.Contains("StagingFileGuard::new(", recorderRs);
            Assert.Contains("WgcCapturer::new(", recorderRs);
            Assert.Contains("AudioWorkersGuard::new(", recorderRs);
            Assert.Contains("staging_guard.commit()?", recorderRs);

            int wgcIdx = recorderRs.IndexOf("let mut wgc = unsafe { WgcCapturer::new(", StringComparison.Ordinal);
            int audioIdx = recorderRs.IndexOf("AudioWorkersGuard::new(", StringComparison.Ordinal);
            Assert.True(wgcIdx > 0 && audioIdx > wgcIdx, "WGC capture resources must be allocated before spawning audio threads.");

            int finalizeIdx = recorderRs.IndexOf(".Finalize()", StringComparison.Ordinal);
            int commitIdx = recorderRs.IndexOf("staging_guard.commit()?", StringComparison.Ordinal);
            Assert.True(finalizeIdx > 0 && commitIdx > finalizeIdx, "Staging file must be committed only after Finalize() succeeds.");
        }
    }
}
