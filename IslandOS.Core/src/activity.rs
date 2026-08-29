use windows::Win32::UI::WindowsAndMessaging::{GetForegroundWindow, GetWindowThreadProcessId};
use std::time::{Instant, Duration};

/// Simulates a background thread that wakes up every minute to check what app is in focus.
/// Logs this locally for the "Activity" view (See where the hours went, by app).
pub fn start_activity_tracker() {
    std::thread::spawn(|| {
        loop {
            unsafe {
                let hwnd = GetForegroundWindow();
                if hwnd.0 != 0 {
                    let mut process_id = 0;
                    GetWindowThreadProcessId(hwnd, Some(&mut process_id));
                    
                    // In production, use OpenProcess and QueryFullProcessImageNameW to get the executable name (e.g., "Code.exe", "Spotify.exe")
                    // Then log this minute to the local SQLite database.
                    
                    // Trigger a posture/stand-up notification if 60 minutes have passed
                }
            }
            std::thread::sleep(Duration::from_secs(60));
        }
    });
}
