use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::Arc;
use std::thread::JoinHandle;

/// Returns the sibling temporary staging path for a recording output file
/// (e.g. `C:\Videos\clip.mp4` -> `C:\Videos\clip.mp4.tmp`) so that renaming
/// after `Finalize()` stays on the same filesystem and is atomic.
pub fn staging_path_for(final_path: &Path) -> PathBuf {
    let mut os = final_path.as_os_str().to_os_string();
    os.push(".tmp");
    PathBuf::from(os)
}

/// RAII guard that resets `is_recording` to `false` on any exit path or panic unwind.
pub struct RecordingFlagGuard {
    is_recording: Arc<AtomicBool>,
}

impl RecordingFlagGuard {
    pub fn new(is_recording: Arc<AtomicBool>) -> Self {
        Self { is_recording }
    }
}

impl Drop for RecordingFlagGuard {
    fn drop(&mut self) {
        self.is_recording.store(false, Ordering::Release);
    }
}

/// RAII guard that owns the sibling `.mp4.tmp` staging file.
///
/// If [`StagingFileGuard::commit`] is not called (or fails), [`Drop`] deletes the
/// temporary staging file without panicking so interrupted or failed recordings
/// never leave a corrupt file at the final destination or an orphaned `.tmp` file.
pub struct StagingFileGuard {
    staging_path: PathBuf,
    final_path: PathBuf,
    committed: bool,
}

impl StagingFileGuard {
    pub fn new(final_path: PathBuf) -> Self {
        let staging_path = staging_path_for(&final_path);
        Self {
            staging_path,
            final_path,
            committed: false,
        }
    }

    pub fn staging_path(&self) -> &Path {
        &self.staging_path
    }

    pub fn final_path(&self) -> &Path {
        &self.final_path
    }

    /// Atomically moves the finalized staging file to the final `.mp4` destination.
    ///
    /// Must only be called after `IMFSinkWriter::Finalize()` succeeds and the
    /// sink writer handle has been dropped/closed.
    pub fn commit(mut self) -> Result<(), String> {
        std::fs::rename(&self.staging_path, &self.final_path).map_err(|e| {
            format!(
                "Failed to move finalized recording into place ({} -> {}): {e}",
                self.staging_path.display(),
                self.final_path.display()
            )
        })?;
        self.committed = true;
        Ok(())
    }
}

impl Drop for StagingFileGuard {
    fn drop(&mut self) {
        if !self.committed {
            let _ = std::fs::remove_file(&self.staging_path);
        }
    }
}

/// RAII guard that signals `stop_requested` and joins both audio capture threads
/// on normal exit, early error return, or panic unwind without panicking in `Drop`.
pub struct AudioThreadsGuard {
    stop_requested: Arc<AtomicBool>,
    sys_thread: Option<JoinHandle<()>>,
    mic_thread: Option<JoinHandle<()>>,
}

impl AudioThreadsGuard {
    pub fn new(
        stop_requested: Arc<AtomicBool>,
        sys_thread: JoinHandle<()>,
        mic_thread: JoinHandle<()>,
    ) -> Self {
        Self {
            stop_requested,
            sys_thread: Some(sys_thread),
            mic_thread: Some(mic_thread),
        }
    }
}

impl Drop for AudioThreadsGuard {
    fn drop(&mut self) {
        self.stop_requested.store(true, Ordering::Release);
        if let Some(handle) = self.sys_thread.take() {
            let _ = handle.join();
        }
        if let Some(handle) = self.mic_thread.take() {
            let _ = handle.join();
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::panic::{catch_unwind, AssertUnwindSafe};
    use std::sync::atomic::AtomicUsize;
    use std::sync::Mutex;
    use std::thread;
    use std::time::Duration;

    fn unique_temp_path(label: &str) -> PathBuf {
        let nanos = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .map(|d| d.as_nanos())
            .unwrap_or(0);
        std::env::temp_dir().join(format!(
            "islandos_recorder_lifecycle_{label}_{}_{nanos}.mp4",
            std::process::id()
        ))
    }

    struct OrderGuard {
        name: &'static str,
        log: Arc<Mutex<Vec<&'static str>>>,
    }

    impl Drop for OrderGuard {
        fn drop(&mut self) {
            if let Ok(mut guard) = self.log.lock() {
                guard.push(self.name);
            }
        }
    }

    #[test]
    fn staging_path_for_creates_sibling_tmp_path() {
        let final_path = Path::new("/tmp/videos/IslandOS-Recording-2026-12-31.mp4");
        let staging = staging_path_for(final_path);
        assert_eq!(
            staging,
            PathBuf::from("/tmp/videos/IslandOS-Recording-2026-12-31.mp4.tmp")
        );
        assert_eq!(staging.parent(), final_path.parent());
    }

    #[test]
    fn staging_guard_commit_renames_tmp_to_final_without_leftover() {
        let final_path = unique_temp_path("commit");
        let staging_path = staging_path_for(&final_path);
        let guard = StagingFileGuard::new(final_path.clone());

        std::fs::write(guard.staging_path(), b"ftypmp42valid").unwrap();
        assert!(staging_path.exists());
        assert!(!final_path.exists());

        guard.commit().unwrap();

        assert!(final_path.exists());
        assert!(!staging_path.exists());
        assert_eq!(std::fs::read(&final_path).unwrap(), b"ftypmp42valid");

        let _ = std::fs::remove_file(&final_path);
    }

    #[test]
    fn staging_guard_drop_without_commit_deletes_tmp_and_leaves_no_final() {
        let final_path = unique_temp_path("drop_no_commit");
        let staging_path = staging_path_for(&final_path);

        {
            let guard = StagingFileGuard::new(final_path.clone());
            std::fs::write(guard.staging_path(), b"partial-unfinalized").unwrap();
            assert!(staging_path.exists());
        }

        assert!(!staging_path.exists());
        assert!(!final_path.exists());
    }

    #[test]
    fn simulated_dib_allocation_failure_skips_audio_threads_and_clears_is_recording() {
        let is_recording = Arc::new(AtomicBool::new(true));
        let spawned_threads = Arc::new(AtomicUsize::new(0));
        let final_path = unique_temp_path("dib_fail");
        let staging_path = staging_path_for(&final_path);

        let result: Result<(), String> = (|| {
            let _flag_guard = RecordingFlagGuard::new(Arc::clone(&is_recording));
            let staging_guard = StagingFileGuard::new(final_path.clone());
            std::fs::write(staging_guard.staging_path(), b"empty-header").unwrap();

            // Simulate CreateDIBSection failure BEFORE spawning sys/mic threads.
            let dib_result: Result<(), String> = Err("Failed to allocate capture bitmap".into());
            dib_result?;

            // Must be unreachable on DIB failure.
            spawned_threads.fetch_add(2, Ordering::SeqCst);
            Ok(())
        })();

        assert!(result.is_err());
        assert_eq!(spawned_threads.load(Ordering::SeqCst), 0);
        assert!(!is_recording.load(Ordering::Acquire));
        assert!(!staging_path.exists());
        assert!(!final_path.exists());
    }

    #[test]
    fn forced_panic_in_capture_loop_unwinds_all_guards_joins_threads_and_allows_restart() {
        let is_recording = Arc::new(AtomicBool::new(true));
        let stop_requested = Arc::new(AtomicBool::new(false));
        let sys_exited = Arc::new(AtomicBool::new(false));
        let mic_exited = Arc::new(AtomicBool::new(false));
        let cleanup_order = Arc::new(Mutex::new(Vec::<&'static str>::new()));

        let final_path = unique_temp_path("panic_unwind");
        let staging_path = staging_path_for(&final_path);

        let panic_res = catch_unwind(AssertUnwindSafe(|| {
            let _flag_guard = RecordingFlagGuard::new(Arc::clone(&is_recording));
            let _com_guard = OrderGuard {
                name: "com",
                log: Arc::clone(&cleanup_order),
            };
            let _mf_guard = OrderGuard {
                name: "mf",
                log: Arc::clone(&cleanup_order),
            };
            let staging_guard = StagingFileGuard::new(final_path.clone());
            std::fs::write(staging_guard.staging_path(), b"unfinalized-mp4").unwrap();
            let _sink_guard = OrderGuard {
                name: "sink_writer",
                log: Arc::clone(&cleanup_order),
            };
            let _gdi_guard = OrderGuard {
                name: "gdi",
                log: Arc::clone(&cleanup_order),
            };

            let stop_sys = Arc::clone(&stop_requested);
            let exited_sys = Arc::clone(&sys_exited);
            let sys_thread = thread::spawn(move || {
                while !stop_sys.load(Ordering::Acquire) {
                    thread::sleep(Duration::from_millis(5));
                }
                exited_sys.store(true, Ordering::Release);
            });

            let stop_mic = Arc::clone(&stop_requested);
            let exited_mic = Arc::clone(&mic_exited);
            let mic_thread = thread::spawn(move || {
                while !stop_mic.load(Ordering::Acquire) {
                    thread::sleep(Duration::from_millis(5));
                }
                exited_mic.store(true, Ordering::Release);
            });

            let _audio_threads =
                AudioThreadsGuard::new(Arc::clone(&stop_requested), sys_thread, mic_thread);

            panic!("forced capture loop panic");
        }));

        assert!(panic_res.is_err());
        assert!(stop_requested.load(Ordering::Acquire));
        assert!(sys_exited.load(Ordering::Acquire));
        assert!(mic_exited.load(Ordering::Acquire));
        assert!(!is_recording.load(Ordering::Acquire));
        assert!(!staging_path.exists());
        assert!(!final_path.exists());

        let order = cleanup_order.lock().unwrap().clone();
        assert_eq!(order, vec!["gdi", "sink_writer", "mf", "com"]);

        // Subsequent recording can start cleanly because is_recording was reset to false.
        assert!(!is_recording.load(Ordering::Acquire));
        is_recording.store(true, Ordering::Release);
        {
            let _flag_guard = RecordingFlagGuard::new(Arc::clone(&is_recording));
            let staging_guard = StagingFileGuard::new(final_path.clone());
            std::fs::write(staging_guard.staging_path(), b"second-recording-ok").unwrap();
            staging_guard.commit().unwrap();
        }
        assert!(!is_recording.load(Ordering::Acquire));
        assert!(final_path.exists());
        assert!(!staging_path.exists());

        let _ = std::fs::remove_file(&final_path);
    }
}
