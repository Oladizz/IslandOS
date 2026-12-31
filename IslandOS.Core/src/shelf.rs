use std::collections::HashMap;
use std::sync::Mutex;
use windows::Win32::System::Com::{IDataObject, FORMATETC, STGMEDIUM, TYMED_HGLOBAL};
use windows::Win32::System::Ole::{RevokeDragDrop, RegisterDragDrop, IDropTarget, IDropTarget_Impl, DROPEFFECT};
use windows::Win32::System::SystemServices::MODIFIERKEYS_FLAGS;
use windows::Win32::Foundation::{E_POINTER, HWND, POINTL};

use crate::ffi::write_ptr_checked;

::lazy_static::lazy_static! {
    /// The Virtual File System (VFS) holding area in RAM.
    /// Maps a unique ID to the raw file/image bytes being held in the Shelf.
    static ref SHELF_MEMORY: Mutex<HashMap<String, Vec<u8>>> = Mutex::new(HashMap::new());
}

/// Represents the COM DropTarget for the Island OS Shelf.
/// This allows the Shelf to intercept files dragged from other applications (e.g., Photoshop).
#[windows::core::implement(IDropTarget)]
pub struct ShelfDropTarget {
    hwnd: HWND,
}

impl IDropTarget_Impl for ShelfDropTarget {
    fn DragEnter(&self, _pdataobj: Option<&IDataObject>, _grfkeystate: MODIFIERKEYS_FLAGS, _pt: &POINTL, pdweffect: *mut DROPEFFECT) -> windows::core::Result<()> {
        // Tell Windows we accept the dragged item (e.g., show the '+' copy cursor)
        unsafe {
            write_ptr_checked(pdweffect, DROPEFFECT(1))
                .map_err(|_| windows::core::Error::from(E_POINTER))?;
        }
        Ok(())
    }

    fn DragOver(&self, _grfkeystate: MODIFIERKEYS_FLAGS, _pt: &POINTL, pdweffect: *mut DROPEFFECT) -> windows::core::Result<()> {
        unsafe {
            write_ptr_checked(pdweffect, DROPEFFECT(1))
                .map_err(|_| windows::core::Error::from(E_POINTER))?;
        }
        Ok(())
    }

    fn DragLeave(&self) -> windows::core::Result<()> {
        Ok(())
    }

    fn Drop(&self, pdataobj: Option<&IDataObject>, _grfkeystate: MODIFIERKEYS_FLAGS, _pt: &POINTL, pdweffect: *mut DROPEFFECT) -> windows::core::Result<()> {
        if let Some(_data_obj) = pdataobj {
            // In a real implementation, we would query the IDataObject for CF_HDROP (file paths) 
            // or CF_DIB (raw images from Photoshop) and copy the bytes into our SHELF_MEMORY.
            
            println!("File successfully dropped into the Island Shelf!");
            
            // Generate a thumbnail and send a signal to the C# UI to render the new item in the grid.
        }
        
        unsafe {
            write_ptr_checked(pdweffect, DROPEFFECT(1))
                .map_err(|_| windows::core::Error::from(E_POINTER))?;
        }
        Ok(())
    }
}

/// Registers the C# UI Window to receive native Windows drag-and-drop events.
pub fn register_shelf_drop_target(hwnd_ptr: isize) {
    let hwnd = HWND(hwnd_ptr);
    let target = ShelfDropTarget { hwnd };
    
    unsafe {
        // Connects our Rust COM object to the Windows OS drag-and-drop subsystem
        let target_interface: IDropTarget = target.into();
        let _ = RegisterDragDrop(hwnd, &target_interface);
    }
}

/// Adds a registry key for the Windows Explorer "Right-Click -> Send to Island Shelf" feature.
pub fn install_shell_extension() {
    // In production, this writes to:
    // HKEY_CLASSES_ROOT\*\shell\IslandShelf\command
    // When clicked, Windows passes the file path via command line to the Island OS background process.
}
