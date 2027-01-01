using System;
using System.IO;
using System.Linq;

namespace IslandOS.UI
{
    public enum RecorderCaptureMode
    {
        FullScreen = 0,
        Window = 1
    }

    public enum RecorderAudioMode
    {
        Both = 0,
        SystemOnly = 1,
        MicOnly = 2,
        Silent = 3
    }

    public enum RecorderCommandAction
    {
        None = 0,
        Start,
        Stop,
        ToggleStartStop,
        Pause,
        Resume,
        TogglePause,
        SetMic,
        ToggleMic,
        SetSystemAudio,
        ToggleSystemAudio,
        SetAudioMode,
        SetNoiseCancellation,
        ToggleNoiseCancellation,
        SetCaptions,
        ToggleCaptions,
        TestMic,
        SetCamera,
        ToggleCamera,
        OpenFolder,
        Status,
        Help
    }

    public sealed class RecorderCommand
    {
        public RecorderCommandAction Action { get; init; }
        public bool? BoolValue { get; init; }
        public RecorderCaptureMode? CaptureMode { get; init; }
        public RecorderAudioMode? AudioMode { get; init; }
        public string RawText { get; init; } = "";
        public bool IsValid { get; init; }
        public string ErrorMessage { get; init; } = "";

        public static RecorderCommand Ok(
            RecorderCommandAction action,
            string rawText,
            bool? boolValue = null,
            RecorderCaptureMode? captureMode = null,
            RecorderAudioMode? audioMode = null)
        {
            return new RecorderCommand
            {
                Action = action,
                BoolValue = boolValue,
                CaptureMode = captureMode,
                AudioMode = audioMode,
                RawText = rawText ?? "",
                IsValid = true
            };
        }

        public static RecorderCommand Invalid(string rawText, string error)
        {
            return new RecorderCommand
            {
                Action = RecorderCommandAction.None,
                RawText = rawText ?? "",
                IsValid = false,
                ErrorMessage = error ?? "Unknown command."
            };
        }
    }

    public sealed partial class CapturableWindowInfo
    {
        public IntPtr Hwnd { get; init; }
        public string Title { get; init; } = "";
        public string ProcessName { get; init; } = "";

        public string DisplayLabel => string.IsNullOrWhiteSpace(ProcessName)
            ? Title
            : $"{Title} ({ProcessName})";

        public override string ToString() => DisplayLabel;
    }

    public sealed class RecorderStateSnapshot
    {
        public bool IsRecording { get; set; }
        public bool IsPaused { get; set; }
        public bool MicEnabled { get; set; } = true;
        public bool SystemAudioEnabled { get; set; } = true;
        public bool NoiseCancellationEnabled { get; set; } = true;
        public bool CaptionsEnabled { get; set; }
        public bool HadCaptionAudioThisSession { get; set; }
        public bool CameraEnabled { get; set; }
        public RecorderCaptureMode CaptureMode { get; set; } = RecorderCaptureMode.FullScreen;
        public string TargetWindowTitle { get; set; } = "";
        public TimeSpan Elapsed { get; set; }
        public string LastOutputPath { get; set; } = "";
        public string StatusMessage { get; set; } = "Ready to record";

        public void ResetSessionCaptionAudio()
        {
            HadCaptionAudioThisSession = IsRecording && CaptionsEnabled && MicEnabled;
        }

        public void UpdateSessionCaptionAudioFlag()
        {
            if (IsRecording && CaptionsEnabled && MicEnabled)
            {
                HadCaptionAudioThisSession = true;
            }
        }
    }

    /// <summary>
    /// Pure command parser for IslandOS screen recorder commands (works from the in-app command bar,
    /// CLI `--cmd`, or automation scripts).
    /// </summary>
    public static class ScreenRecorderCommandParser
    {
        public const string CliFlag = "--cmd";
        public const string LegacyCliFlag = "--record-cmd";

        public static RecorderCommand Parse(string input)
        {
            string raw = (input ?? "").Trim();
            if (raw.Length == 0)
            {
                return RecorderCommand.Invalid(raw, "Enter a command (e.g. start, stop, pause, mic off, nc on, cam on).");
            }

            if (raw.StartsWith("/", StringComparison.Ordinal))
            {
                raw = raw.Substring(1).Trim();
            }

            string[] tokens = raw.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(t => t.ToLowerInvariant())
                .ToArray();

            if (tokens.Length == 0)
            {
                return RecorderCommand.Invalid(raw, "Enter a command.");
            }

            string first = tokens[0];
            string second = tokens.Length > 1 ? tokens[1] : "";
            string third = tokens.Length > 2 ? tokens[2] : "";

            switch (first)
            {
                case "start":
                case "rec":
                case "record":
                    if (second == "window" || second == "win")
                        return RecorderCommand.Ok(RecorderCommandAction.Start, raw, captureMode: RecorderCaptureMode.Window);
                    if (second == "screen" || second == "full" || second == "fullscreen")
                        return RecorderCommand.Ok(RecorderCommandAction.Start, raw, captureMode: RecorderCaptureMode.FullScreen);
                    return RecorderCommand.Ok(RecorderCommandAction.Start, raw);

                case "stop":
                case "end":
                case "finish":
                    return RecorderCommand.Ok(RecorderCommandAction.Stop, raw);

                case "toggle":
                    if (second == "rec" || second == "record" || second == "recording" || second == "")
                        return RecorderCommand.Ok(RecorderCommandAction.ToggleStartStop, raw);
                    if (second == "pause")
                        return RecorderCommand.Ok(RecorderCommandAction.TogglePause, raw);
                    if (second == "mic" || second == "microphone")
                        return RecorderCommand.Ok(RecorderCommandAction.ToggleMic, raw);
                    if (second == "cam" || second == "camera" || second == "webcam")
                        return RecorderCommand.Ok(RecorderCommandAction.ToggleCamera, raw);
                    if (second == "nc" || second == "noise" || second == "denoise")
                        return RecorderCommand.Ok(RecorderCommandAction.ToggleNoiseCancellation, raw);
                    if (second == "audio" || second == "system" || second == "sys")
                        return RecorderCommand.Ok(RecorderCommandAction.ToggleSystemAudio, raw);
                    return RecorderCommand.Invalid(raw, $"Unknown toggle target '{second}'.");

                case "pause":
                    return RecorderCommand.Ok(RecorderCommandAction.Pause, raw, boolValue: true);

                case "resume":
                case "continue":
                case "unpause":
                    return RecorderCommand.Ok(RecorderCommandAction.Resume, raw, boolValue: false);

                case "mute":
                    if (second == "all")
                        return RecorderCommand.Ok(RecorderCommandAction.SetAudioMode, raw, audioMode: RecorderAudioMode.Silent);
                    return RecorderCommand.Ok(RecorderCommandAction.SetMic, raw, boolValue: false);

                case "unmute":
                    return RecorderCommand.Ok(RecorderCommandAction.SetMic, raw, boolValue: true);

                case "both":
                    return RecorderCommand.Ok(RecorderCommandAction.SetAudioMode, raw, audioMode: RecorderAudioMode.Both);

                case "silent":
                    return RecorderCommand.Ok(RecorderCommandAction.SetAudioMode, raw, audioMode: RecorderAudioMode.Silent);

                case "no":
                    if (second == "audio" || second == "sound")
                        return RecorderCommand.Ok(RecorderCommandAction.SetAudioMode, raw, audioMode: RecorderAudioMode.Silent);
                    return RecorderCommand.Invalid(raw, $"Unknown command '{raw}'.");

                case "pc":
                    if (second == "only")
                        return RecorderCommand.Ok(RecorderCommandAction.SetAudioMode, raw, audioMode: RecorderAudioMode.SystemOnly);
                    return RecorderCommand.Invalid(raw, $"Try 'pc only' or 'system only'.");

                case "voice":
                    if (second == "only")
                        return RecorderCommand.Ok(RecorderCommandAction.SetAudioMode, raw, audioMode: RecorderAudioMode.MicOnly);
                    return RecorderCommand.Invalid(raw, $"Try 'voice only' or 'mic only'.");

                case "test":
                    if (second == "" || second == "mic" || second == "nc" || second == "noise" || second == "denoise")
                        return RecorderCommand.Ok(RecorderCommandAction.TestMic, raw);
                    return RecorderCommand.Invalid(raw, $"Unknown test target '{second}'. Try 'test mic' or 'test nc'.");

                case "mic":
                case "microphone":
                    if (second == "only")
                        return RecorderCommand.Ok(RecorderCommandAction.SetAudioMode, raw, audioMode: RecorderAudioMode.MicOnly);
                    return ParseOnOffOrToggle(raw, second, RecorderCommandAction.SetMic, RecorderCommandAction.ToggleMic);

                case "cc":
                case "caption":
                case "captions":
                case "subtitle":
                case "subtitles":
                    return ParseOnOffOrToggle(raw, second, RecorderCommandAction.SetCaptions, RecorderCommandAction.ToggleCaptions);

                case "cam":
                case "camera":
                case "webcam":
                    return ParseOnOffOrToggle(raw, second, RecorderCommandAction.SetCamera, RecorderCommandAction.ToggleCamera);

                case "nc":
                case "noise":
                case "denoise":
                case "rnnoise":
                {
                    if (second == "test")
                        return RecorderCommand.Ok(RecorderCommandAction.TestMic, raw);
                    string stateToken = (second == "cancel" || second == "cancellation") ? third : second;
                    return ParseOnOffOrToggle(raw, stateToken, RecorderCommandAction.SetNoiseCancellation, RecorderCommandAction.ToggleNoiseCancellation);
                }

                case "audio":
                case "sys":
                case "system":
                {
                    if (second == "only" || (second == "sound" && third == "only") || (second == "audio" && third == "only"))
                        return RecorderCommand.Ok(RecorderCommandAction.SetAudioMode, raw, audioMode: RecorderAudioMode.SystemOnly);
                    if (second == "both")
                        return RecorderCommand.Ok(RecorderCommandAction.SetAudioMode, raw, audioMode: RecorderAudioMode.Both);
                    if (second == "mic")
                        return RecorderCommand.Ok(RecorderCommandAction.SetAudioMode, raw, audioMode: RecorderAudioMode.MicOnly);
                    if (second == "silent" || second == "none")
                        return RecorderCommand.Ok(RecorderCommandAction.SetAudioMode, raw, audioMode: RecorderAudioMode.Silent);
                    string stateToken = (second == "audio" || second == "sound") ? third : second;
                    return ParseOnOffOrToggle(raw, stateToken, RecorderCommandAction.SetSystemAudio, RecorderCommandAction.ToggleSystemAudio);
                }

                case "folder":
                case "open":
                    return RecorderCommand.Ok(RecorderCommandAction.OpenFolder, raw);

                case "status":
                    return RecorderCommand.Ok(RecorderCommandAction.Status, raw);

                case "help":
                case "?":
                    return RecorderCommand.Ok(RecorderCommandAction.Help, raw);

                default:
                    return RecorderCommand.Invalid(raw, $"Unknown command '{first}'. Try: start, stop, pause, resume, mic on/off, nc on/off, cam on/off, audio on/off.");
            }
        }

        private static RecorderCommand ParseOnOffOrToggle(
            string raw,
            string stateToken,
            RecorderCommandAction setAction,
            RecorderCommandAction toggleAction)
        {
            if (string.IsNullOrEmpty(stateToken) || stateToken == "toggle")
            {
                return RecorderCommand.Ok(toggleAction, raw);
            }

            if (stateToken == "on" || stateToken == "1" || stateToken == "true" || stateToken == "enable" || stateToken == "unmute")
            {
                return RecorderCommand.Ok(setAction, raw, boolValue: true);
            }

            if (stateToken == "off" || stateToken == "0" || stateToken == "false" || stateToken == "disable" || stateToken == "mute")
            {
                return RecorderCommand.Ok(setAction, raw, boolValue: false);
            }

            return RecorderCommand.Invalid(raw, $"Expected 'on', 'off', or 'toggle' (got '{stateToken}').");
        }
    }

    public static class ScreenRecorderPathHelper
    {
        public static string BuildOutputFilePath(string videosRootDir, DateTime localNow)
        {
            string baseDir = string.IsNullOrWhiteSpace(videosRootDir)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "IslandOS")
                : Path.Combine(videosRootDir, "IslandOS");

            string fileName = $"IslandOS-Recording-{localNow:yyyy-MM-dd_HH-mm-ss}.mp4";
            return Path.Combine(baseDir, fileName);
        }

        public static string FormatDuration(TimeSpan elapsed)
        {
            if (elapsed < TimeSpan.Zero)
            {
                elapsed = TimeSpan.Zero;
            }

            int totalSeconds = (int)elapsed.TotalSeconds;
            int hours = totalSeconds / 3600;
            int minutes = (totalSeconds % 3600) / 60;
            int seconds = totalSeconds % 60;

            return hours > 0
                ? $"{hours:D2}:{minutes:D2}:{seconds:D2}"
                : $"{minutes:D2}:{seconds:D2}";
        }
    }

    public static class CameraOverlayPositionHelper
    {
        public const int DefaultMarginRightLogical = 28;
        public const int DefaultMarginBottomLogical = 76;

        public static (int X, int Y) ClampPosition(int x, int y, int bubbleSize, int screenWidth, int screenHeight)
        {
            int safeBubbleSize = Math.Max(0, bubbleSize);
            int maxX = Math.Max(0, screenWidth - safeBubbleSize);
            int maxY = Math.Max(0, screenHeight - safeBubbleSize);
            return (Math.Clamp(x, 0, maxX), Math.Clamp(y, 0, maxY));
        }

        public static (int X, int Y) ComputeNudgedPosition(
            int currentX,
            int currentY,
            int dxLogical,
            int dyLogical,
            double dpiScale,
            int bubbleSize,
            int screenWidth,
            int screenHeight)
        {
            double safeScale = dpiScale > 0 && !double.IsNaN(dpiScale) && !double.IsInfinity(dpiScale)
                ? dpiScale
                : 1.0;
            int dxPhys = (int)Math.Round(dxLogical * safeScale);
            int dyPhys = (int)Math.Round(dyLogical * safeScale);
            return ClampPosition(currentX + dxPhys, currentY + dyPhys, bubbleSize, screenWidth, screenHeight);
        }

        public static (int X, int Y) ComputeDefaultPosition(
            double dpiScale,
            int bubbleSize,
            int screenWidth,
            int screenHeight)
        {
            double safeScale = dpiScale > 0 && !double.IsNaN(dpiScale) && !double.IsInfinity(dpiScale)
                ? dpiScale
                : 1.0;
            int marginRight = (int)Math.Round(DefaultMarginRightLogical * safeScale);
            int marginBottom = (int)Math.Round(DefaultMarginBottomLogical * safeScale);
            return ClampPosition(
                screenWidth - bubbleSize - marginRight,
                screenHeight - bubbleSize - marginBottom,
                bubbleSize,
                screenWidth,
                screenHeight);
        }
    }
}
