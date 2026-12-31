using System;
using System.IO;
using System.Threading.Tasks;
using IslandOS.UI;
using Xunit;

namespace IslandOS.Tests
{
    public sealed class ScreenRecorderTests
    {
        private static string GetRepoRoot()
        {
            string dir = AppContext.BaseDirectory;
            while (!string.IsNullOrEmpty(dir))
            {
                if (Directory.Exists(Path.Combine(dir, "IslandOS.UI")))
                {
                    return dir;
                }
                dir = Directory.GetParent(dir)?.FullName;
            }
            throw new DirectoryNotFoundException("Could not locate repository root containing IslandOS.UI.");
        }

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
            string root = GetRepoRoot();
            string xaml = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "MainWindow.xaml"));
            string codeBehind = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "MainWindow.xaml.cs"));
            string programCs = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "Program.cs"));

            // Recording pill controls & Record tab exist in XAML
            Assert.Contains("x:Name=\"CollapsedRecording\"", xaml);
            Assert.Contains("x:Name=\"RecPillPauseBtn\"", xaml);
            Assert.Contains("x:Name=\"RecPillMicBtn\"", xaml);
            Assert.Contains("x:Name=\"RecPillNcBtn\"", xaml);
            Assert.Contains("x:Name=\"RecPillSysAudioBtn\"", xaml);
            Assert.Contains("x:Name=\"RecPillCamBtn\"", xaml);
            Assert.Contains("x:Name=\"RecPillStopBtn\"", xaml);
            Assert.Contains("x:Name=\"RecordTab\"", xaml);
            Assert.Contains("x:Name=\"RecordPanel\"", xaml);

            // Pill MUST NOT open/expand during active recording
            Assert.Contains("if (_isRecordingActive)", codeBehind);
            Assert.Contains("!_isRecordingActive", codeBehind);
            Assert.Contains("SetExcludeFromCapture(_hwnd, true)", codeBehind);
            Assert.Contains("SetExcludeFromCapture(_hwnd, false)", codeBehind);

            // Global hotkeys and CLI command forwarding wired
            Assert.Contains("RegisterHotKey(_hwnd, 2, 0x0006, 0x52)", codeBehind);
            Assert.Contains("RegisterHotKey(_hwnd, 3, 0x0006, 0x50)", codeBehind);
            Assert.Contains("RegisterHotKey(_hwnd, 4, 0x0006, 0x4D)", codeBehind);
            Assert.Contains("RegisterHotKey(_hwnd, 5, 0x0006, 0x4E)", codeBehind);
            Assert.Contains("RegisterHotKey(_hwnd, 6, 0x0006, 0x43)", codeBehind);
            Assert.Contains("RegisterHotKey(_hwnd, 7, 0x0006, 0x41)", codeBehind);
            Assert.Contains("ScreenRecorderCommandParser.CliFlag", programCs);
            Assert.Contains("ScreenRecorderController.SendCliCommandAsync", programCs);

            // Split Record source (Screen / Window) and Mic audio mode (Both / System / Mic / Silent) dropdowns + Test NC button
            Assert.Contains("x:Name=\"RecordSourceMenuBtn\"", xaml);
            Assert.Contains("x:Name=\"RecordModeMenuScreen\"", xaml);
            Assert.Contains("x:Name=\"RecordModeMenuWindow\"", xaml);
            Assert.Contains("x:Name=\"RecordMicModeMenuBtn\"", xaml);
            Assert.Contains("x:Name=\"RecordAudioMenuBoth\"", xaml);
            Assert.Contains("x:Name=\"RecordAudioMenuSysOnly\"", xaml);
            Assert.Contains("x:Name=\"RecordAudioMenuMicOnly\"", xaml);
            Assert.Contains("x:Name=\"RecordAudioMenuSilent\"", xaml);
            Assert.Contains("x:Name=\"RecordTestNcBtn\"", xaml);

            // Camera overlay strips Windows 11 DWM square outer border
            string camCs = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "CameraOverlayWindow.cs"));
            Assert.Contains("DWMWA_WINDOW_CORNER_PREFERENCE", camCs);
            Assert.Contains("DWMWA_BORDER_COLOR", camCs);
            Assert.Contains("DWMWA_COLOR_NONE", camCs);
            Assert.Contains("GetDpiForWindow", camCs);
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
            string root = GetRepoRoot();
            string controllerCs = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "ScreenRecorderController.cs"));
            string codeBehind = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "MainWindow.xaml.cs"));

            // Controller exposes native status polling and updates session caption audio flag
            Assert.Contains("PollNativeStatus()", controllerCs);
            Assert.Contains("NativeInterop.islandos_recorder_is_recording()", controllerCs);
            Assert.Contains("NativeInterop.GetRecorderLastError()", controllerCs);
            Assert.Contains("State.ResetSessionCaptionAudio()", controllerCs);
            Assert.Contains("State.UpdateSessionCaptionAudioFlag()", controllerCs);

            // MainWindow polls native status on RecorderTimer_Tick and handles unexpected stops
            Assert.Contains("_recorderController.PollNativeStatus()", codeBehind);
            Assert.Contains("StopScreenRecording(unexpectedNativeError:", codeBehind);
            Assert.Contains("ShowNotificationBanner(\"RECORDING ERROR\"", codeBehind);

            // StopScreenRecording checks HadCaptionAudioThisSession instead of current MicEnabled
            Assert.Contains("bool generateCaptions = _recorderController.State.HadCaptionAudioThisSession;", codeBehind);
        }

        [Fact]
        public void CommandPipeHardening_EnforcesFirstInstanceCurrentUserAndIdentification()
        {
            string root = GetRepoRoot();
            string controllerCs = File.ReadAllText(Path.Combine(root, "IslandOS.UI", "ScreenRecorderController.cs"));

            // Server enforces first-instance ownership, current-user scope, and reuses the pipe via Disconnect()
            Assert.Contains("PipeOptions.FirstPipeInstance", controllerCs);
            Assert.Contains("PipeOptions.CurrentUserOnly", controllerCs);
            Assert.Contains("server.Disconnect()", controllerCs);

            // Client restricts server ownership and prevents token impersonation
            Assert.Contains("PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly", controllerCs);
            Assert.Contains("TokenImpersonationLevel.Identification", controllerCs);

            // Dispose releases the persistent pipe server handle immediately
            Assert.Contains("pipeServer?.Dispose()", controllerCs);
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
            string root = GetRepoRoot();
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
    }
}
