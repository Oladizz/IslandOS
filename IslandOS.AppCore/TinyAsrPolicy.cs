using System;

namespace IslandOS.UI
{
    /// <summary>
    /// Pure, allocation-free rules for TinyASR idle model unloading and Win32 text-field focus classification.
    /// Decoupled from Win32 P/Invoke and HTTP I/O for unit testability.
    /// </summary>
    public static class TinyAsrPolicy
    {
        public const int EditPasswordStyleFlag = 0x0020; // ES_PASSWORD
        public const int ClassNameStackBufferLength = 128;

        // UI Automation ControlType IDs (from UIAutomationClient.h)
        public const int UiaControlTypeEdit = 50004;
        public const int UiaControlTypeDocument = 50030;

        /// <summary>
        /// TinyAsrService uses Lazy&lt;HttpClient&gt; and does not force native model loads during construction.
        /// </summary>
        public const bool UsesLazyHttpClients = true;
        public const bool ForcesNativeLoadOnConstruction = false;

        public static bool ShouldUnloadModelsWhenIdle(bool isListening, bool isDownloading, bool modelsLoaded)
        {
            return !isListening && !isDownloading && modelsLoaded;
        }

        public static bool TryUnloadModelsIfIdle(
            bool isListening,
            bool isDownloading,
            ref bool modelsLoaded,
            Func<bool> unloadNative)
        {
            if (!ShouldUnloadModelsWhenIdle(isListening, isDownloading, modelsLoaded))
            {
                return false;
            }

            if (unloadNative != null && unloadNative())
            {
                modelsLoaded = false;
                return true;
            }

            return false;
        }

        /// <summary>
        /// Returns true when a classic Win32 Edit control has the ES_PASSWORD style flag set.
        /// Used as a fallback when UI Automation is unavailable or times out.
        /// </summary>
        public static bool IsWin32PasswordEditClass(
            ReadOnlySpan<char> className,
            int windowStyle)
        {
            return className.Equals("Edit".AsSpan(), StringComparison.OrdinalIgnoreCase)
                && (windowStyle & EditPasswordStyleFlag) != 0;
        }

        /// <summary>
        /// Classifies whether a focused external window class name represents a non-password editable text input
        /// using zero-allocation ReadOnlySpan&lt;char&gt; comparisons.
        /// </summary>
        public static bool IsEditableTextInputClass(
            ReadOnlySpan<char> className,
            int windowStyle,
            bool hasCaret)
        {
            if (className.Equals("Edit".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                return (windowStyle & EditPasswordStyleFlag) == 0;
            }

            if (className.Contains("RichEdit".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                className.Contains("TextBox".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                className.Contains("Scintilla".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return hasCaret;
        }

        /// <summary>
        /// Classifies whether a UI Automation focused element represents an editable,
        /// non-password text input across Chromium, Electron, WinUI 3, and Win32 applications.
        /// Inspects ControlType.Edit, ControlType.Document, TextPattern, and ValuePattern (IsReadOnly == false).
        /// </summary>
        public static bool IsEditableUiaControl(
            int controlTypeId,
            bool isPassword,
            bool isEnabled,
            bool hasTextPattern,
            bool hasValuePattern,
            bool isValueReadOnly)
        {
            if (!isEnabled || isPassword)
            {
                return false;
            }

            if (hasValuePattern && isValueReadOnly)
            {
                return false;
            }

            if (controlTypeId == UiaControlTypeEdit)
            {
                return true;
            }

            if (controlTypeId == UiaControlTypeDocument)
            {
                return hasTextPattern || hasValuePattern;
            }

            if (hasValuePattern)
            {
                return true;
            }

            return false;
        }
    }
}
