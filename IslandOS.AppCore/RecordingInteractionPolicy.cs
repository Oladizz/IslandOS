using System;
using System.Collections.Generic;

namespace IslandOS.UI
{
    public readonly record struct GlobalHotkeyDefinition(
        int Id,
        uint Modifiers,
        uint VirtualKey,
        string Description);

    /// <summary>
    /// Pure global hotkey catalog registered by MainWindow (no WinUI/Win32 dependencies).
    /// </summary>
    public static class GlobalHotkeyCatalog
    {
        public const uint ModAlt = 0x0001;
        public const uint ModControl = 0x0002;
        public const uint ModShift = 0x0004;
        public const uint ModWin = 0x0008;

        public const uint ModWinShift = ModWin | ModShift;       // 0x000C
        public const uint ModCtrlShift = ModControl | ModShift;  // 0x0006

        public static readonly GlobalHotkeyDefinition ToggleIsland = new(1, ModWinShift, 0x49, "Toggle Island (Win+Shift+I)");
        public static readonly GlobalHotkeyDefinition ToggleRecording = new(2, ModCtrlShift, 0x52, "Start/Stop Recording (Ctrl+Shift+R)");
        public static readonly GlobalHotkeyDefinition TogglePauseRecording = new(3, ModCtrlShift, 0x50, "Pause/Resume Recording (Ctrl+Shift+P)");
        public static readonly GlobalHotkeyDefinition ToggleMic = new(4, ModCtrlShift, 0x4D, "Toggle Mic (Ctrl+Shift+M)");
        public static readonly GlobalHotkeyDefinition ToggleNoiseCancellation = new(5, ModCtrlShift, 0x4E, "Toggle Noise Cancellation (Ctrl+Shift+N)");
        public static readonly GlobalHotkeyDefinition ToggleCamera = new(6, ModCtrlShift, 0x43, "Toggle Camera (Ctrl+Shift+C)");
        public static readonly GlobalHotkeyDefinition ToggleSystemAudio = new(7, ModCtrlShift, 0x41, "Toggle System Audio (Ctrl+Shift+A)");
        public static readonly GlobalHotkeyDefinition VoiceTyping = new(8, ModCtrlShift, 0x20, "TinyASR Voice Typing (Ctrl+Shift+Space)");
        public static readonly GlobalHotkeyDefinition VoiceAssistant = new(9, ModCtrlShift, 0x56, "Voice Assistant (Ctrl+Shift+V)");

        public static readonly IReadOnlyList<GlobalHotkeyDefinition> All = new[]
        {
            ToggleIsland,
            ToggleRecording,
            TogglePauseRecording,
            ToggleMic,
            ToggleNoiseCancellation,
            ToggleCamera,
            ToggleSystemAudio,
            VoiceTyping,
            VoiceAssistant
        };

        public static readonly IReadOnlyList<GlobalHotkeyDefinition> RecorderHotkeys = new[]
        {
            ToggleRecording,
            TogglePauseRecording,
            ToggleMic,
            ToggleNoiseCancellation,
            ToggleCamera,
            ToggleSystemAudio
        };
    }

    /// <summary>
    /// Pure interaction lock and capture-exclusion rules active during screen recording.
    /// </summary>
    public static class RecordingInteractionPolicy
    {
        public static bool CanExpandIsland(bool isRecordingActive)
        {
            return !isRecordingActive;
        }

        public static bool CanExpandOnHover(
            bool expandOnClick,
            bool isExpanded,
            bool isDraggingWindow,
            bool isOsdHudActive,
            bool isRecordingActive,
            bool isNotificationShowing = false,
            bool isInteractiveCueActive = false,
            bool hasOpenPopups = false)
        {
            return !expandOnClick
                && !isExpanded
                && !isDraggingWindow
                && !isOsdHudActive
                && !isRecordingActive
                && !isNotificationShowing
                && !isInteractiveCueActive
                && !hasOpenPopups;
        }

        public static bool CanInstallUpdateNow(bool isRecordingActive)
        {
            return !isRecordingActive;
        }

        public static bool ShouldExcludeWindowFromCapture(bool isRecordingActive)
        {
            return isRecordingActive;
        }

        public static bool ShouldGenerateCaptionsAfterStop(
            bool hadCaptionAudioThisSession,
            bool hasOutputFile,
            string unexpectedNativeError)
        {
            return unexpectedNativeError == null
                && hasOutputFile
                && hadCaptionAudioThisSession;
        }
    }

    /// <summary>
    /// Pure DWM window-border stripping and DPI sizing policy for the circular camera preview bubble.
    /// </summary>
    public static class CameraOverlayDwmPolicy
    {
        public const int DwmWindowCornerPreferenceAttribute = 33; // DWMWA_WINDOW_CORNER_PREFERENCE
        public const int DwmCornerDoNotRound = 1;                 // DWMWCP_DONOTROUND
        public const int DwmBorderColorAttribute = 34;            // DWMWA_BORDER_COLOR
        public const uint DwmColorNone = 0xFFFFFFFE;              // DWMWA_COLOR_NONE
        public const int BubbleLogicalSizeDip = 188;

        public static int ComputePhysicalBubbleSizePx(uint windowDpi)
        {
            double scale = windowDpi > 0 ? windowDpi / 96.0 : 1.0;
            return Math.Max(64, (int)Math.Round(BubbleLogicalSizeDip * scale));
        }
    }
}
