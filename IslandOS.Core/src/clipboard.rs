use windows::Win32::Foundation::HWND;
use windows::Win32::System::DataExchange::{
    AddClipboardFormatListener, RemoveClipboardFormatListener, OpenClipboard, CloseClipboard, GetClipboardData, EnumClipboardFormats, RegisterClipboardFormatW
};
use windows::Win32::UI::WindowsAndMessaging::*;
use windows::core::{PCWSTR, w};
use regex::Regex;
use std::sync::Mutex;

::lazy_static::lazy_static! {
    static ref CLIPBOARD_HISTORY: Mutex<Vec<ClipboardItem>> = Mutex::new(Vec::new());
}

pub struct ClipboardItem {
    pub content: String,
    pub item_type: String, // "text", "hex_color", "url", "image"
    pub timestamp: String,
}

/// Registers our invisible OS hook to listen for any "Copy" action (Ctrl+C).
pub fn start_monitoring(hwnd: HWND) {
    unsafe {
        AddClipboardFormatListener(hwnd);
    }
}

pub fn stop_monitoring(hwnd: HWND) {
    unsafe {
        let _ = RemoveClipboardFormatListener(hwnd);
    }
}

/// Called by the OS whenever the user presses Ctrl+C or "Copy"
pub fn on_clipboard_update() {
    unsafe {
        if OpenClipboard(HWND(0)).as_bool() {
            
            // SECURITY CHECK: "Passwords stay hidden"
            // Password managers like 1Password and Bitwarden register custom clipboard formats 
            // ("Clipboard Viewer Ignore" or "ExcludeClipboardRouting") when copying passwords.
            // If we detect these formats in the current clipboard data, we immediately abort.
            let ignore_format_1 = RegisterClipboardFormatW(PCWSTR::from_raw(w!("Clipboard Viewer Ignore").as_ptr()));
            let ignore_format_2 = RegisterClipboardFormatW(PCWSTR::from_raw(w!("ExcludeClipboardRouting").as_ptr()));
            
            let mut format = 0;
            let mut is_sensitive = false;
            loop {
                format = EnumClipboardFormats(format);
                if format == 0 { break; }
                if format == ignore_format_1 || format == ignore_format_2 {
                    is_sensitive = true;
                    break;
                }
            }

            if !is_sensitive {
                // Safe to process: Check if text was copied
                let handle = GetClipboardData(13.0 as u32);
                if !handle.expect("REASON").is_invalid() {
                    let copied_text = "Simulated copied text from OS".to_string();
                    process_copied_text(copied_text);
                }
                
                // Check if an image was copied
                let img_handle = GetClipboardData(13.0 as u32);
                if !img_handle.expect("REASON").is_invalid() {
                    process_copied_image();
                }
            }
            
            let _ = CloseClipboard();
        }
    }
}

/// Parses the text to intelligently categorize it for the Island OS UI.
fn process_copied_text(text: String) {
    let mut item_type = "text".to_string();
    
    // Regex for Hex Colors (e.g., #F5A623)
    let hex_regex = Regex::new(r"^#([A-Fa-f0-9]{6}|[A-Fa-f0-9]{3})$").unwrap();
    // Regex for URLs (e.g., https://zoom.us/j/...)
    let url_regex = Regex::new(r"^https?://[^\s/$.?#].[^\s]*$").unwrap();

    if hex_regex.is_match(&text) {
        item_type = "hex_color".to_string();
    } else if url_regex.is_match(&text) {
        item_type = "url".to_string();
    }
    
    // Push to our local memory (and eventually SQLite)
    let mut history = CLIPBOARD_HISTORY.lock().unwrap();
    history.insert(0, ClipboardItem {
        content: text,
        item_type,
        timestamp: "Just now".to_string(),
    });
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
