use std::any::Any;
use std::fmt;
use std::panic::{self, AssertUnwindSafe};
use std::sync::{Mutex, MutexGuard};

/// Validation errors returned by checked raw-pointer helpers before any unsafe dereference.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum PointerError {
    Null,
    ZeroLength,
    Misaligned,
    SizeOverflow,
    DestinationTooSmall,
}

impl fmt::Display for PointerError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            PointerError::Null => write!(f, "raw pointer is null"),
            PointerError::ZeroLength => write!(f, "buffer length is zero"),
            PointerError::Misaligned => write!(f, "raw pointer is misaligned"),
            PointerError::SizeOverflow => write!(f, "buffer byte size overflow"),
            PointerError::DestinationTooSmall => write!(f, "destination buffer is too small"),
        }
    }
}

/// Extracts a human-readable message from a caught Rust panic payload.
pub fn panic_payload_to_string(payload: Box<dyn Any + Send>) -> String {
    if let Some(s) = payload.downcast_ref::<&str>() {
        (*s).to_string()
    } else if let Some(s) = payload.downcast_ref::<String>() {
        s.clone()
    } else {
        "unknown panic payload".to_string()
    }
}

/// Executes `f` inside `std::panic::catch_unwind` so panics never unwind across an FFI boundary.
///
/// When a panic is caught, `on_panic` (if provided) is invoked with a formatted diagnostic string
/// and `default_on_panic` is returned to the foreign caller.
pub fn catch_unwind_ffi<T, F>(
    default_on_panic: T,
    on_panic: Option<fn(String)>,
    f: F,
) -> T
where
    F: FnOnce() -> T,
{
    match panic::catch_unwind(AssertUnwindSafe(f)) {
        Ok(value) => value,
        Err(payload) => {
            if let Some(record_error) = on_panic {
                let message = format!("Internal native panic: {}", panic_payload_to_string(payload));
                let _ = panic::catch_unwind(AssertUnwindSafe(|| record_error(message)));
            }
            default_on_panic
        }
    }
}

/// Acquires a `Mutex`, recovering the inner value if a previous panic poisoned the lock.
pub fn lock_or_recover<T>(mutex: &Mutex<T>) -> MutexGuard<'_, T> {
    match mutex.lock() {
        Ok(guard) => guard,
        Err(poisoned) => poisoned.into_inner(),
    }
}

/// Validates nullness, non-zero length, alignment, and byte-size bounds before creating an immutable slice.
///
/// # Safety
/// The caller must guarantee that when `ptr` is non-null, properly aligned, and `len > 0`,
/// `ptr` points to `len` initialized, readable values of type `T` valid for lifetime `'a`.
pub unsafe fn slice_from_raw_parts_checked<'a, T>(
    ptr: *const T,
    len: usize,
) -> Result<&'a [T], PointerError> {
    if ptr.is_null() {
        return Err(PointerError::Null);
    }
    if len == 0 {
        return Err(PointerError::ZeroLength);
    }
    let align = std::mem::align_of::<T>();
    if align > 1 && ptr.align_offset(align) != 0 {
        return Err(PointerError::Misaligned);
    }
    let byte_len = len
        .checked_mul(std::mem::size_of::<T>())
        .ok_or(PointerError::SizeOverflow)?;
    if byte_len > isize::MAX as usize {
        return Err(PointerError::SizeOverflow);
    }
    Ok(std::slice::from_raw_parts(ptr, len))
}

/// Validates nullness, non-zero length, alignment, and byte-size bounds before creating a mutable slice.
///
/// # Safety
/// The caller must guarantee that when `ptr` is non-null, properly aligned, and `len > 0`,
/// `ptr` points to `len` exclusively accessible, initialized values of type `T` valid for lifetime `'a`.
pub unsafe fn slice_from_raw_parts_mut_checked<'a, T>(
    ptr: *mut T,
    len: usize,
) -> Result<&'a mut [T], PointerError> {
    if ptr.is_null() {
        return Err(PointerError::Null);
    }
    if len == 0 {
        return Err(PointerError::ZeroLength);
    }
    let align = std::mem::align_of::<T>();
    if align > 1 && ptr.align_offset(align) != 0 {
        return Err(PointerError::Misaligned);
    }
    let byte_len = len
        .checked_mul(std::mem::size_of::<T>())
        .ok_or(PointerError::SizeOverflow)?;
    if byte_len > isize::MAX as usize {
        return Err(PointerError::SizeOverflow);
    }
    Ok(std::slice::from_raw_parts_mut(ptr, len))
}

/// Validates destination pointer and capacity before copying `src` bytes into `dst`.
///
/// # Safety
/// `dst` must be writable for at least `dst_capacity` bytes and must not overlap `src`.
pub unsafe fn copy_to_raw_buf_checked(
    src: &[u8],
    dst: *mut u8,
    dst_capacity: usize,
) -> Result<usize, PointerError> {
    if dst.is_null() {
        return Err(PointerError::Null);
    }
    if src.len() > dst_capacity {
        return Err(PointerError::DestinationTooSmall);
    }
    if src.len() > isize::MAX as usize {
        return Err(PointerError::SizeOverflow);
    }
    if !src.is_empty() {
        std::ptr::copy_nonoverlapping(src.as_ptr(), dst, src.len());
    }
    Ok(src.len())
}

/// Validates nullness and alignment before creating a shared reference to `*ptr`.
///
/// # Safety
/// When non-null and properly aligned, `ptr` must point to a valid, initialized `T` for `'a`.
pub unsafe fn read_ref_checked<'a, T>(ptr: *const T) -> Result<&'a T, PointerError> {
    if ptr.is_null() {
        return Err(PointerError::Null);
    }
    let align = std::mem::align_of::<T>();
    if align > 1 && ptr.align_offset(align) != 0 {
        return Err(PointerError::Misaligned);
    }
    Ok(&*ptr)
}

/// Validates nullness and alignment before writing `value` to `*ptr`.
///
/// # Safety
/// When non-null and properly aligned, `ptr` must be valid for writes of `T`.
pub unsafe fn write_ptr_checked<T>(ptr: *mut T, value: T) -> Result<(), PointerError> {
    if ptr.is_null() {
        return Err(PointerError::Null);
    }
    let align = std::mem::align_of::<T>();
    if align > 1 && ptr.align_offset(align) != 0 {
        return Err(PointerError::Misaligned);
    }
    *ptr = value;
    Ok(())
}

/// Copies a UTF-8 string into a caller-allocated NUL-terminated buffer.
/// Returns the number of UTF-8 bytes copied (excluding the trailing NUL byte).
///
/// # Safety
/// When `buf` is non-null and `max_len > 0`, `buf` must be writable for at least `max_len` bytes.
pub unsafe fn copy_c_utf8_to_buf(text: &str, buf: *mut u8, max_len: usize) -> usize {
    if buf.is_null() || max_len == 0 {
        return 0;
    }
    let bytes = text.as_bytes();
    let copy_len = bytes.len().min(max_len.saturating_sub(1));
    if copy_len > 0 {
        std::ptr::copy_nonoverlapping(bytes.as_ptr(), buf, copy_len);
    }
    *buf.add(copy_len) = 0;
    copy_len
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::Mutex;

    lazy_static::lazy_static! {
        static ref TEST_LAST_ERROR: Mutex<String> = Mutex::new(String::new());
    }

    fn record_test_error(msg: String) {
        let mut guard = lock_or_recover(&TEST_LAST_ERROR);
        *guard = msg;
    }

    #[test]
    fn catch_unwind_ffi_captures_panic_and_records_last_error() {
        record_test_error(String::new());

        let code = catch_unwind_ffi(-99, Some(record_test_error), || -> i32 {
            panic!("simulated FFI failure");
        });

        assert_eq!(code, -99);
        let err = lock_or_recover(&TEST_LAST_ERROR).clone();
        assert!(
            err.contains("simulated FFI failure"),
            "expected recorded panic message, got: {err}"
        );
    }

    #[test]
    fn lock_or_recover_survives_poisoned_mutex() {
        let mutex = Mutex::new(41u32);
        let _ = panic::catch_unwind(AssertUnwindSafe(|| {
            let mut guard = mutex.lock().unwrap();
            *guard = 42;
            panic!("poison mutex");
        }));

        assert!(mutex.is_poisoned());
        let guard = lock_or_recover(&mutex);
        assert_eq!(*guard, 42);
    }

    #[test]
    fn pointer_helpers_reject_null_zero_length_misaligned_and_overflow() {
        unsafe {
            assert_eq!(
                slice_from_raw_parts_checked::<u8>(std::ptr::null(), 4),
                Err(PointerError::Null)
            );
            assert_eq!(
                slice_from_raw_parts_mut_checked::<f32>(std::ptr::null_mut(), 4),
                Err(PointerError::Null)
            );

            let mut buf = [1.0f32, 2.0, 3.0, 4.0];
            assert_eq!(
                slice_from_raw_parts_checked(buf.as_ptr(), 0),
                Err(PointerError::ZeroLength)
            );
            assert_eq!(
                slice_from_raw_parts_mut_checked(buf.as_mut_ptr(), 0),
                Err(PointerError::ZeroLength)
            );
            assert_eq!(
                slice_from_raw_parts_checked(buf.as_ptr(), usize::MAX),
                Err(PointerError::SizeOverflow)
            );

            let aligned_base = [0u32; 2];
            let unaligned_u32 = (aligned_base.as_ptr() as *const u8).add(1) as *const u32;
            assert_eq!(
                slice_from_raw_parts_checked(unaligned_u32, 1),
                Err(PointerError::Misaligned)
            );
            assert_eq!(read_ref_checked(unaligned_u32), Err(PointerError::Misaligned));
            assert_eq!(
                read_ref_checked::<u32>(std::ptr::null()),
                Err(PointerError::Null)
            );
            assert_eq!(
                write_ptr_checked::<u32>(std::ptr::null_mut(), 7),
                Err(PointerError::Null)
            );

            let mut aligned_base_mut = [0u32; 2];
            let unaligned_u32_mut =
                (aligned_base_mut.as_mut_ptr() as *mut u8).add(1) as *mut u32;
            assert_eq!(
                write_ptr_checked(unaligned_u32_mut, 7),
                Err(PointerError::Misaligned)
            );

            assert_eq!(
                copy_to_raw_buf_checked(&[1, 2, 3], std::ptr::null_mut(), 3),
                Err(PointerError::Null)
            );
            let mut small = [0u8; 2];
            assert_eq!(
                copy_to_raw_buf_checked(&[1, 2, 3], small.as_mut_ptr(), small.len()),
                Err(PointerError::DestinationTooSmall)
            );

            // Valid copy succeeds
            let mut dst = [0u8; 4];
            assert_eq!(
                copy_to_raw_buf_checked(&[9, 8, 7], dst.as_mut_ptr(), dst.len()),
                Ok(3)
            );
            assert_eq!(&dst[..3], &[9, 8, 7]);
        }
    }

    #[test]
    fn copy_c_utf8_to_buf_handles_null_and_truncation() {
        unsafe {
            assert_eq!(copy_c_utf8_to_buf("hello", std::ptr::null_mut(), 10), 0);
            let mut buf = [0xAAu8; 4];
            assert_eq!(copy_c_utf8_to_buf("hello", buf.as_mut_ptr(), 0), 0);
            let written = copy_c_utf8_to_buf("hello", buf.as_mut_ptr(), buf.len());
            assert_eq!(written, 3);
            assert_eq!(&buf, b"hel\0");
        }
    }
}
