use regex::Regex;
use std::sync::{Mutex, OnceLock};
use windows::core::{w, PCWSTR};
use windows::Win32::Foundation::HWND;
use windows::Win32::System::DataExchange::{
    AddClipboardFormatListener, CloseClipboard, EnumClipboardFormats, GetClipboardData,
    OpenClipboard, RegisterClipboardFormatW, RemoveClipboardFormatListener,
};

use crate::ffi::lock_or_recover;

::lazy_static::lazy_static! {
    static ref CLIPBOARD_HISTORY: Mutex<Vec<ClipboardItem>> = Mutex::new(Vec::new());
}

fn hex_color_regex() -> Option<&'static Regex> {
    static RE: OnceLock<Option<Regex>> = OnceLock::new();
    RE.get_or_init(|| Regex::new(r"^#([A-Fa-f0-9]{6}|[A-Fa-f0-9]{3})$").ok())
        .as_ref()
}

fn url_regex() -> Option<&'static Regex> {
    static RE: OnceLock<Option<Regex>> = OnceLock::new();
    RE.get_or_init(|| Regex::new(r"^https?://[^\s/$.?#].[^\s]*$").ok())
        .as_ref()
}

/// RAII guard ensuring `CloseClipboard` always executes when clipboard access exits.
struct ClipboardGuard;

impl ClipboardGuard {
    fn open(hwnd: HWND) -> Option<Self> {
        if unsafe { OpenClipboard(hwnd).as_bool() } {
            Some(Self)
        } else {
            None
        }
    }
}

impl Drop for ClipboardGuard {
    fn drop(&mut self) {
        unsafe {
            let _ = CloseClipboard();
        }
    }
}

pub struct ClipboardItem {
    pub content: String,
    pub item_type: String, // "text", "hex_color", "url", "image"
    pub timestamp: String,
}

/// Registers our invisible OS hook to listen for any "Copy" action (Ctrl+C).
pub fn start_monitoring(hwnd: HWND) {
    unsafe {
        let _ = AddClipboardFormatListener(hwnd);
    }
}

pub fn stop_monitoring(hwnd: HWND) {
    unsafe {
        let _ = RemoveClipboardFormatListener(hwnd);
    }
}

/// Called by the OS whenever the user presses Ctrl+C or "Copy"
pub fn on_clipboard_update() {
    let Some(_guard) = ClipboardGuard::open(HWND(0)) else {
        return;
    };

    unsafe {
        // SECURITY CHECK: "Passwords stay hidden"
        // Password managers like 1Password and Bitwarden register custom clipboard formats
        // ("Clipboard Viewer Ignore" or "ExcludeClipboardRouting") when copying passwords.
        // If we detect these formats in the current clipboard data, we immediately abort.
        let ignore_format_1 =
            RegisterClipboardFormatW(PCWSTR::from_raw(w!("Clipboard Viewer Ignore").as_ptr()));
        let ignore_format_2 =
            RegisterClipboardFormatW(PCWSTR::from_raw(w!("ExcludeClipboardRouting").as_ptr()));

        let mut format = 0;
        let mut is_sensitive = false;
        loop {
            format = EnumClipboardFormats(format);
            if format == 0 {
                break;
            }
            if format == ignore_format_1 || format == ignore_format_2 {
                is_sensitive = true;
                break;
            }
        }

        if !is_sensitive {
            // Safe to process: Check if text was copied
            if let Ok(handle) = GetClipboardData(13) {
                if !handle.is_invalid() {
                    let copied_text = "Simulated copied text from OS".to_string();
                    process_copied_text(copied_text);
                }
            }

            // Check if an image was copied
            if let Ok(img_handle) = GetClipboardData(13) {
                if !img_handle.is_invalid() {
                    process_copied_image();
                }
            }
        }
    }
}

/// Parses the text to intelligently categorize it for the Island OS UI.
fn process_copied_text(text: String) {
    let mut item_type = "text".to_string();

    if hex_color_regex().is_some_and(|re| re.is_match(&text)) {
        item_type = "hex_color".to_string();
    } else if url_regex().is_some_and(|re| re.is_match(&text)) {
        item_type = "url".to_string();
    }

    // Push to our local memory (and eventually SQLite)
    let mut history = lock_or_recover(&CLIPBOARD_HISTORY);
    history.insert(
        0,
        ClipboardItem {
            content: text,
            item_type,
            timestamp: "Just now".to_string(),
        },
    );
}

fn process_copied_image() {
    // TODO: Trigger local ONNX OCR model to extract text from the screenshot
}

/// Returns the history as a JSON string so C# can render the beautiful UI list
pub fn get_history_as_json() -> String {
    // For blueprint purposes, we return a mock JSON representing what is sent to the UI
    r##"[
        { "type": "url", "content": "https://zoom.us/j/9876543210", "time": "18:41" },
        { "type": "hex_color", "content": "#F5A623", "time": "18:41" },
        { "type": "text", "content": "Thursday at four works for me.", "time": "18:33" }
    ]"##.to_string()
}
