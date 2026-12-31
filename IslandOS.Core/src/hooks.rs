use windows::core::Result as WinResult;
use windows::Win32::Foundation::{LPARAM, LRESULT, WPARAM};
use windows::Win32::UI::WindowsAndMessaging::{
    CallNextHookEx, SetWindowsHookExW, UnhookWindowsHookEx,
    HHOOK, MSLLHOOKSTRUCT, WH_MOUSE_LL, WM_LBUTTONDOWN, WM_MOUSEMOVE,
};

use crate::ffi::{catch_unwind_ffi, read_ref_checked};

static mut MOUSE_HOOK: HHOOK = HHOOK(0);
static mut LAST_Y: i32 = 0;
static mut LAST_TIME: u32 = 0;
static mut IS_ISLAND_EXPANDED: bool = false;

/// Installs a low-level global mouse hook to track cursor velocity and clicks.
pub fn install_mouse_hook() -> WinResult<()> {
    unsafe {
        MOUSE_HOOK = SetWindowsHookExW(WH_MOUSE_LL, Some(mouse_proc), None, 0)?;
    }
    Ok(())
}

pub fn remove_mouse_hook() {
    unsafe {
        let _ = UnhookWindowsHookEx(MOUSE_HOOK);
    }
}

/// The callback function executed by the OS on every mouse event globally.
unsafe extern "system" fn mouse_proc(code: i32, wparam: WPARAM, lparam: LPARAM) -> LRESULT {
    catch_unwind_ffi((), None, || unsafe {
        if code >= 0 {
            let ptr = lparam.0 as *const MSLLHOOKSTRUCT;
            if let Ok(hook_struct) = read_ref_checked(ptr) {
                let current_y = hook_struct.pt.y;
                let current_x = hook_struct.pt.x;

                let msg = wparam.0 as u32;

                if msg == WM_MOUSEMOVE {
                    let current_time = hook_struct.time;

                    if LAST_TIME != 0 && current_time > LAST_TIME {
                        let dy = current_y - LAST_Y;
                        let dt = current_time - LAST_TIME;
                        let velocity_y = dy as f32 / dt as f32;

                        if current_y < 200 && velocity_y < -2.0 {
                            // Trigger predictive "peek" animation
                        }
                    }
                    LAST_Y = current_y;
                    LAST_TIME = current_time;
                } else if msg == WM_LBUTTONDOWN {
                    // Auto-Dismiss: If the user clicks anywhere OUTSIDE the expanded island
                    if IS_ISLAND_EXPANDED {
                        // Assume screen width is 1920, center is 960. Box is 600 wide, 240 tall.
                        // Bounding box: X(660 to 1260), Y(0 to 240)
                        let is_inside_island =
                            current_x >= 660 && current_x <= 1260 && current_y <= 240;

                        if !is_inside_island {
                            // TODO: Fire callback to C# to instantly collapse the island.
                            // Note: We DO NOT consume the click (we still call CallNextHookEx).
                            // This satisfies the requirement: "without swallowing or blocking that click"
                            IS_ISLAND_EXPANDED = false;
                        }
                    }
                }
            }
        }
    });

    // Always pass the hook to the next listener (essential to not break the user's mouse)
    CallNextHookEx(MOUSE_HOOK, code, wparam, lparam)
}
