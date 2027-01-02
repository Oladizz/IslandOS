use std::collections::VecDeque;
use std::sync::atomic::{AtomicBool, AtomicU32, AtomicU64, Ordering};
use std::sync::{mpsc, Arc, Mutex};
use std::thread::JoinHandle;
use std::time::Duration;

use crate::ffi::lock_or_recover;
use crate::recorder_dsp::RECORDER_SAMPLE_RATE;

/// RAII wrapper around a Win32 Event kernel object (`CreateEventW` / `CloseHandle`).
/// Used for zero-polling event-driven WASAPI capture and immediate stop signaling.
#[cfg(target_os = "windows")]
pub(crate) struct WinEvent(windows::Win32::Foundation::HANDLE);

#[cfg(target_os = "windows")]
unsafe impl Send for WinEvent {}
#[cfg(target_os = "windows")]
unsafe impl Sync for WinEvent {}

#[cfg(target_os = "windows")]
impl WinEvent {
    pub(crate) fn new(manual_reset: bool) -> windows::core::Result<Self> {
        use windows::core::PCWSTR;
        use windows::Win32::System::Threading::CreateEventW;
        let handle = unsafe { CreateEventW(None, manual_reset, false, PCWSTR::null())? };
        Ok(Self(handle))
    }

    pub(crate) fn handle(&self) -> windows::Win32::Foundation::HANDLE {
        self.0
    }

    pub(crate) fn set(&self) {
        use windows::Win32::System::Threading::SetEvent;
        if !self.0.is_invalid() {
            unsafe {
                let _ = SetEvent(self.0);
            }
        }
    }
}

#[cfg(target_os = "windows")]
impl Drop for WinEvent {
    fn drop(&mut self) {
        use windows::Win32::Foundation::CloseHandle;
        if !self.0.is_invalid() {
            unsafe {
                let _ = CloseHandle(self.0);
            }
        }
    }
}

/// Maximum buffered interleaved stereo samples (~1 second at 48 kHz stereo).
pub const MAX_AUDIO_QUEUE_SAMPLES: usize = (RECORDER_SAMPLE_RATE as usize) * 2;

static MIC_LIVE_LEVEL_MILLI: AtomicU32 = AtomicU32::new(0);
static MIC_TEST_PEAK_MILLI: AtomicU32 = AtomicU32::new(0);

lazy_static::lazy_static! {
    static ref PREFERRED_MIC_DEVICE_ID: Mutex<String> = Mutex::new(String::new());
    static ref LAST_MIC_DIAGNOSTIC: Mutex<String> = Mutex::new(String::new());
}

/// Exact remainder-accumulating audio frame scheduler.
///
/// Avoids cumulative A/V drift for frame rates that do not evenly divide
/// `sample_rate` (such as 29 FPS or 59 FPS at 48,000 Hz).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct AudioFrameScheduler {
    sample_rate: u32,
    fps: u32,
    remainder: u64,
    total_frames: u64,
}

impl AudioFrameScheduler {
    pub fn new(sample_rate: u32, fps: u32) -> Self {
        Self {
            sample_rate: sample_rate.max(1),
            fps: fps.max(1),
            remainder: 0,
            total_frames: 0,
        }
    }

    /// Returns the exact number of audio frames to emit on the next video tick.
    pub fn next_tick_frames(&mut self) -> usize {
        let total = (self.sample_rate as u64) + self.remainder;
        let frames = total / (self.fps as u64);
        self.remainder = total % (self.fps as u64);
        self.total_frames = self.total_frames.saturating_add(frames);
        frames.max(1) as usize
    }

    /// Total audio frames scheduled across all ticks so far.
    pub fn total_frames(&self) -> u64 {
        self.total_frames
    }
}

/// Shared cross-thread recorder session state and audio sample queues.
pub struct RecorderShared {
    pub stop_requested: AtomicBool,
    #[cfg(target_os = "windows")]
    stop_event: Option<WinEvent>,
    pub is_recording: Arc<AtomicBool>,
    pub is_paused: AtomicBool,
    pub mic_enabled: AtomicBool,
    pub system_audio_enabled: AtomicBool,
    pub noise_cancellation_enabled: AtomicBool,
    pub captions_enabled: AtomicBool,
    pub had_caption_audio: AtomicBool,
    pub elapsed_ms: AtomicU64,
    pub sys_audio_queue: Mutex<VecDeque<i16>>,
    pub mic_audio_queue: Mutex<VecDeque<f32>>,
}

impl RecorderShared {
    pub fn new(mic_enabled: bool, system_audio_enabled: bool, noise_cancellation_enabled: bool) -> Self {
        Self {
            stop_requested: AtomicBool::new(false),
            #[cfg(target_os = "windows")]
            stop_event: WinEvent::new(true).ok(),
            is_recording: Arc::new(AtomicBool::new(true)),
            is_paused: AtomicBool::new(false),
            mic_enabled: AtomicBool::new(mic_enabled),
            system_audio_enabled: AtomicBool::new(system_audio_enabled),
            noise_cancellation_enabled: AtomicBool::new(noise_cancellation_enabled),
            captions_enabled: AtomicBool::new(false),
            had_caption_audio: AtomicBool::new(false),
            elapsed_ms: AtomicU64::new(0),
            sys_audio_queue: Mutex::new(VecDeque::new()),
            mic_audio_queue: Mutex::new(VecDeque::new()),
        }
    }

    /// Signals stop_requested and wakes any Windows threads waiting on `stop_event`.
    pub fn request_stop(&self) {
        self.stop_requested.store(true, Ordering::Release);
        #[cfg(target_os = "windows")]
        if let Some(ref ev) = self.stop_event {
            ev.set();
        }
    }

    #[cfg(target_os = "windows")]
    pub(crate) fn stop_event_handle(&self) -> Option<windows::Win32::Foundation::HANDLE> {
        self.stop_event.as_ref().map(|ev| ev.handle())
    }
}

/// RAII guard that guarantees all spawned audio capture threads receive a stop
/// signal and are joined on every exit path (normal stop, setup error, or panic).
pub struct AudioWorkersGuard {
    shared: Arc<RecorderShared>,
    workers: Vec<JoinHandle<()>>,
}

impl AudioWorkersGuard {
    pub fn new(shared: Arc<RecorderShared>, workers: Vec<JoinHandle<()>>) -> Self {
        Self { shared, workers }
    }

    /// Signals `stop_requested` (and `stop_event` on Windows) and joins all owned worker handles.
    pub fn stop_and_join(&mut self) {
        self.shared.request_stop();
        for handle in self.workers.drain(..) {
            let _ = handle.join();
        }
    }
}

impl Drop for AudioWorkersGuard {
    fn drop(&mut self) {
        self.stop_and_join();
    }
}

/// Executes a recording setup/capture step while managing spawned audio workers
/// under an `AudioWorkersGuard`, ensuring stop signaling and joins even on error.
pub fn run_with_audio_workers<T, E, F>(
    shared: Arc<RecorderShared>,
    workers: Vec<JoinHandle<()>>,
    session_fn: F,
) -> Result<T, E>
where
    F: FnOnce() -> Result<T, E>,
{
    let mut guard = AudioWorkersGuard::new(shared, workers);
    let result = session_fn();
    guard.stop_and_join();
    result
}

/// Active recorder session handle owned by `RecorderManager`.
pub struct ActiveRecorder {
    pub shared: Arc<RecorderShared>,
    pub worker: Option<JoinHandle<()>>,
}

/// Errors produced when attempting to start a recording session.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum StartError {
    AlreadyActive,
    WorkerFailed(String),
    Timeout,
    Disconnected,
}

impl StartError {
    /// Maps a startup error to the C FFI status code expected by `IslandOS.UI/NativeInterop.cs`.
    pub fn ffi_code(&self) -> i32 {
        match self {
            StartError::AlreadyActive => -4,
            StartError::WorkerFailed(_) => -5,
            StartError::Timeout => -6,
            StartError::Disconnected => -7,
        }
    }
}

/// Manages recorder session lifecycle, worker handle joining, and last-error storage.
pub struct RecorderManager {
    active: Mutex<Option<ActiveRecorder>>,
    last_error: Mutex<String>,
}

impl RecorderManager {
    pub fn new() -> Self {
        Self {
            active: Mutex::new(None),
            last_error: Mutex::new(String::new()),
        }
    }

    pub fn set_last_error(&self, msg: impl Into<String>) {
        let mut guard = lock_or_recover(&self.last_error);
        *guard = msg.into();
    }

    pub fn clear_last_error(&self) {
        self.set_last_error(String::new());
    }

    pub fn last_error(&self) -> String {
        lock_or_recover(&self.last_error).clone()
    }

    /// Starts a new recording session after verifying no active session is running
    /// and joining any stale/finished worker handle left behind by an earlier session.
    pub fn start_session<F>(
        &self,
        mic_enabled: bool,
        sys_audio_enabled: bool,
        nc_enabled: bool,
        startup_timeout: Duration,
        spawn_worker: F,
    ) -> Result<(), StartError>
    where
        F: FnOnce(Arc<RecorderShared>, mpsc::SyncSender<Result<(), String>>) -> JoinHandle<()>,
    {
        let mut guard = lock_or_recover(&self.active);

        if let Some(ref existing) = *guard {
            if existing.shared.is_recording.load(Ordering::Acquire) {
                self.set_last_error("A recording is already active.");
                return Err(StartError::AlreadyActive);
            }
        }

        if let Some(mut stale) = guard.take() {
            stale.shared.request_stop();
            if let Some(handle) = stale.worker.take() {
                let _ = handle.join();
            }
        }

        let shared = Arc::new(RecorderShared::new(
            mic_enabled,
            sys_audio_enabled,
            nc_enabled,
        ));
        let (ready_tx, ready_rx) = mpsc::sync_channel::<Result<(), String>>(1);
        let worker = spawn_worker(Arc::clone(&shared), ready_tx);

        match ready_rx.recv_timeout(startup_timeout) {
            Ok(Ok(())) => {
                *guard = Some(ActiveRecorder {
                    shared,
                    worker: Some(worker),
                });
                Ok(())
            }
            Ok(Err(err)) => {
                shared.request_stop();
                let _ = worker.join();
                self.set_last_error(err.clone());
                Err(StartError::WorkerFailed(err))
            }
            Err(mpsc::RecvTimeoutError::Timeout) => {
                shared.request_stop();
                let _ = worker.join();
                self.set_last_error("Recorder startup timed out.");
                Err(StartError::Timeout)
            }
            Err(mpsc::RecvTimeoutError::Disconnected) => {
                shared.request_stop();
                let _ = worker.join();
                if self.last_error().is_empty() {
                    self.set_last_error("Recorder worker exited unexpectedly during startup.");
                }
                Err(StartError::Disconnected)
            }
        }
    }

    /// Stops and joins the active recording session (if any).
    /// Releases buffered caption PCM audio immediately when no caption audio was enabled
    /// during the session (or when no session was active).
    pub fn stop_session(&self) -> bool {
        let active = {
            let mut guard = lock_or_recover(&self.active);
            guard.take()
        };

        if let Some(mut rec) = active {
            rec.shared.request_stop();
            if let Some(handle) = rec.worker.take() {
                let _ = handle.join();
            }
            let keep_caption_audio = rec.shared.had_caption_audio.load(Ordering::Acquire)
                || (rec.shared.captions_enabled.load(Ordering::Acquire)
                    && rec.shared.mic_enabled.load(Ordering::Acquire));
            if !keep_caption_audio {
                crate::tinyasr_bridge::clear_recording_caption_audio();
            }
            return true;
        }
        crate::tinyasr_bridge::clear_recording_caption_audio();
        false
    }

    pub fn set_paused(&self, paused: bool) -> bool {
        let guard = lock_or_recover(&self.active);
        if let Some(ref rec) = *guard {
            rec.shared.is_paused.store(paused, Ordering::Release);
            return true;
        }
        false
    }

    pub fn set_mic(&self, enabled: bool) -> bool {
        let guard = lock_or_recover(&self.active);
        if let Some(ref rec) = *guard {
            rec.shared.mic_enabled.store(enabled, Ordering::Release);
            if enabled && rec.shared.captions_enabled.load(Ordering::Acquire) {
                rec.shared.had_caption_audio.store(true, Ordering::Release);
            }
            return true;
        }
        false
    }

    pub fn set_system_audio(&self, enabled: bool) -> bool {
        let guard = lock_or_recover(&self.active);
        if let Some(ref rec) = *guard {
            rec.shared
                .system_audio_enabled
                .store(enabled, Ordering::Release);
            return true;
        }
        false
    }

    pub fn set_noise_cancellation(&self, enabled: bool) -> bool {
        let guard = lock_or_recover(&self.active);
        if let Some(ref rec) = *guard {
            rec.shared
                .noise_cancellation_enabled
                .store(enabled, Ordering::Release);
            return true;
        }
        false
    }

    pub fn set_captions(&self, enabled: bool) -> bool {
        let guard = lock_or_recover(&self.active);
        if let Some(ref rec) = *guard {
            rec.shared
                .captions_enabled
                .store(enabled, Ordering::Release);
            if enabled && rec.shared.mic_enabled.load(Ordering::Acquire) {
                rec.shared.had_caption_audio.store(true, Ordering::Release);
            }
            return true;
        }
        false
    }

    pub fn elapsed_ms(&self) -> u64 {
        let guard = lock_or_recover(&self.active);
        if let Some(ref rec) = *guard {
            return rec.shared.elapsed_ms.load(Ordering::Acquire);
        }
        0
    }

    pub fn is_recording(&self) -> bool {
        let guard = lock_or_recover(&self.active);
        if let Some(ref rec) = *guard {
            return rec.shared.is_recording.load(Ordering::Acquire);
        }
        false
    }
}

impl Default for RecorderManager {
    fn default() -> Self {
        Self::new()
    }
}

/// Computes a perceptually boosted normalized `[0.0, 1.0]` microphone level from mono samples.
pub fn compute_live_mic_level(samples: &[f32]) -> f32 {
    if samples.is_empty() {
        return 0.0;
    }
    let mut sum_sq = 0.0f64;
    let mut peak = 0.0f32;
    for &raw in samples {
        let s = if raw.is_finite() { raw } else { 0.0 };
        let a = s.abs();
        if a > peak {
            peak = a;
        }
        sum_sq += (s as f64) * (s as f64);
    }
    let rms = (sum_sq / (samples.len() as f64)).sqrt() as f32;
    // Perceptual boost so normal conversational speech (RMS ~0.03..0.20) drives 0.25..0.95 smoothly
    (rms * 4.5).max(peak * 1.1).clamp(0.0, 1.0)
}

pub fn update_live_mic_level(samples: &[f32]) -> f32 {
    if samples.is_empty() {
        return 0.0;
    }
    let level = compute_live_mic_level(samples);
    let milli = (level * 1000.0).round() as u32;
    MIC_LIVE_LEVEL_MILLI.store(milli, Ordering::Relaxed);
    level
}

pub fn reset_live_mic_level() {
    MIC_LIVE_LEVEL_MILLI.store(0, Ordering::Relaxed);
}

pub fn get_live_mic_level() -> f32 {
    (MIC_LIVE_LEVEL_MILLI.load(Ordering::Relaxed) as f32) / 1000.0
}

pub fn set_mic_test_peak(peak: f32) {
    let clamped = if peak.is_finite() {
        peak.clamp(0.0, 1.0)
    } else {
        0.0
    };
    MIC_TEST_PEAK_MILLI.store((clamped * 1000.0).round() as u32, Ordering::Relaxed);
}

pub fn get_mic_test_peak() -> f32 {
    (MIC_TEST_PEAK_MILLI.load(Ordering::Relaxed) as f32) / 1000.0
}

pub fn set_preferred_mic_device_id(id: impl Into<String>) {
    let mut guard = lock_or_recover(&PREFERRED_MIC_DEVICE_ID);
    *guard = id.into().trim().to_string();
}

pub fn get_preferred_mic_device_id() -> String {
    lock_or_recover(&PREFERRED_MIC_DEVICE_ID).clone()
}

pub fn set_last_mic_diagnostic(msg: impl Into<String>) {
    let mut guard = lock_or_recover(&LAST_MIC_DIAGNOSTIC);
    *guard = msg.into();
}

pub fn get_last_mic_diagnostic() -> String {
    lock_or_recover(&LAST_MIC_DIAGNOSTIC).clone()
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::atomic::AtomicUsize;
    use std::thread;

    #[test]
    fn audio_frame_scheduler_has_zero_cumulative_drift_over_60_seconds() {
        for fps in [24u32, 29, 30, 59] {
            let mut scheduler = AudioFrameScheduler::new(RECORDER_SAMPLE_RATE, fps);
            let total_ticks = (fps as usize) * 60;
            let expected_min = (RECORDER_SAMPLE_RATE / fps) as usize;
            let expected_max = expected_min + usize::from(RECORDER_SAMPLE_RATE % fps != 0);

            let mut sum = 0u64;
            for _ in 0..total_ticks {
                let frames = scheduler.next_tick_frames();
                assert!(
                    (expected_min..=expected_max).contains(&frames),
                    "fps={fps}: tick frames {frames} outside [{expected_min}, {expected_max}]"
                );
                sum += frames as u64;
            }

            let expected_total = (RECORDER_SAMPLE_RATE as u64) * 60;
            assert_eq!(
                sum, expected_total,
                "fps={fps}: expected exact 60s sample count {expected_total}, got {sum}"
            );
            assert_eq!(scheduler.total_frames(), expected_total);
        }
    }

    #[test]
    fn failed_bitmap_setup_signals_stop_and_joins_audio_workers() {
        let shared = Arc::new(RecorderShared::new(true, true, false));
        let exited_count = Arc::new(AtomicUsize::new(0));

        let spawn_fake_audio_worker = |shared: Arc<RecorderShared>, exited: Arc<AtomicUsize>| {
            thread::spawn(move || {
                while !shared.stop_requested.load(Ordering::Acquire) {
                    thread::sleep(Duration::from_millis(2));
                }
                exited.fetch_add(1, Ordering::AcqRel);
            })
        };

        let sys_worker = spawn_fake_audio_worker(Arc::clone(&shared), Arc::clone(&exited_count));
        let mic_worker = spawn_fake_audio_worker(Arc::clone(&shared), Arc::clone(&exited_count));

        let res: Result<(), &str> = run_with_audio_workers(
            Arc::clone(&shared),
            vec![sys_worker, mic_worker],
            || Err("Simulated CreateDIBSection failure"),
        );

        assert_eq!(res, Err("Simulated CreateDIBSection failure"));
        assert!(shared.stop_requested.load(Ordering::Acquire));
        assert_eq!(
            exited_count.load(Ordering::Acquire),
            2,
            "Both audio workers must be signaled and joined on bitmap setup failure"
        );
    }

    #[test]
    fn starting_new_session_after_unstopped_prior_session_joins_finished_worker() {
        let manager = RecorderManager::new();
        let first_worker_finished = Arc::new(AtomicBool::new(false));
        let first_done_flag = Arc::clone(&first_worker_finished);

        // Start first session whose worker exits on its own without calling stop_session().
        let start1 = manager.start_session(
            true,
            true,
            false,
            Duration::from_secs(2),
            move |shared, ready_tx| {
                thread::spawn(move || {
                    let _ = ready_tx.send(Ok(()));
                    // Simulate unexpected session exit without explicit stop.
                    shared.is_recording.store(false, Ordering::Release);
                    // Small delay so joining is observable if not waited on.
                    thread::sleep(Duration::from_millis(25));
                    first_done_flag.store(true, Ordering::Release);
                })
            },
        );
        assert_eq!(start1, Ok(()));

        // Wait until the first session marks itself as no longer recording.
        let deadline = std::time::Instant::now() + Duration::from_secs(2);
        while manager.is_recording() && std::time::Instant::now() < deadline {
            thread::sleep(Duration::from_millis(2));
        }
        assert!(!manager.is_recording());

        // Starting a second session must join the stale first worker before storing the new one.
        let start2 = manager.start_session(
            true,
            false,
            true,
            Duration::from_secs(2),
            |shared, ready_tx| {
                thread::spawn(move || {
                    let _ = ready_tx.send(Ok(()));
                    while !shared.stop_requested.load(Ordering::Acquire) {
                        thread::sleep(Duration::from_millis(2));
                    }
                    shared.is_recording.store(false, Ordering::Release);
                })
            },
        );
        assert_eq!(start2, Ok(()));
        assert!(
            first_worker_finished.load(Ordering::Acquire),
            "Prior finished worker thread must be joined before replacing active recorder state"
        );
        assert!(manager.is_recording());

        // Attempting a third start while active must fail with AlreadyActive.
        let start3 = manager.start_session(
            true,
            true,
            false,
            Duration::from_secs(1),
            |_shared, ready_tx| {
                thread::spawn(move || {
                    let _ = ready_tx.send(Ok(()));
                })
            },
        );
        assert_eq!(start3, Err(StartError::AlreadyActive));
        assert_eq!(StartError::AlreadyActive.ffi_code(), -4);

        // Toggle controls and stop cleanly.
        let _caption_guard = lock_or_recover(&crate::tinyasr_bridge::CAPTION_AUDIO_TEST_LOCK);
        assert!(manager.set_paused(true));
        assert!(manager.set_mic(false));
        assert!(manager.set_system_audio(true));
        assert!(manager.set_noise_cancellation(false));
        assert!(manager.set_captions(true));
        assert!(manager.stop_session());
        assert!(!manager.is_recording());
    }

    #[test]
    fn start_session_cleans_up_worker_on_startup_failure() {
        let manager = RecorderManager::new();
        let worker_exited = Arc::new(AtomicBool::new(false));
        let exited_clone = Arc::clone(&worker_exited);

        let res = manager.start_session(
            true,
            true,
            false,
            Duration::from_secs(2),
            move |shared, ready_tx| {
                thread::spawn(move || {
                    let _ = ready_tx.send(Err("Simulated MFStartup failure".to_string()));
                    shared.is_recording.store(false, Ordering::Release);
                    exited_clone.store(true, Ordering::Release);
                })
            },
        );

        assert_eq!(
            res,
            Err(StartError::WorkerFailed(
                "Simulated MFStartup failure".to_string()
            ))
        );
        assert!(worker_exited.load(Ordering::Acquire));
        assert!(!manager.is_recording());
        assert_eq!(manager.last_error(), "Simulated MFStartup failure");
    }

    #[test]
    fn live_mic_level_metering_computes_clamps_sanitizes_and_resets() {
        assert_eq!(compute_live_mic_level(&[]), 0.0);
        assert_eq!(compute_live_mic_level(&[0.0; 16]), 0.0);

        let speech_level = compute_live_mic_level(&[0.1, -0.1, 0.1, -0.1]);
        assert!(
            (0.4..=0.5).contains(&speech_level),
            "Expected boosted speech level around 0.45, got {speech_level}"
        );

        // Non-finite samples must be sanitized to 0.0 rather than producing NaN
        let sanitized = compute_live_mic_level(&[f32::NAN, f32::INFINITY, f32::NEG_INFINITY]);
        assert_eq!(sanitized, 0.0);

        // Loud signal clamps to 1.0
        assert_eq!(compute_live_mic_level(&[1.0, -1.0]), 1.0);

        let stored = update_live_mic_level(&[0.2, -0.2]);
        assert!(stored > 0.8);
        assert!((get_live_mic_level() - stored).abs() < 0.01);

        reset_live_mic_level();
        assert_eq!(get_live_mic_level(), 0.0);
    }

    #[test]
    fn request_stop_sets_stop_requested_flag() {
        let shared = RecorderShared::new(true, true, false);
        assert!(!shared.stop_requested.load(Ordering::Acquire));
        shared.request_stop();
        assert!(shared.stop_requested.load(Ordering::Acquire));
    }

    #[test]
    fn stop_session_clears_caption_audio_when_captions_or_mic_never_jointly_enabled() {
        let _caption_guard = lock_or_recover(&crate::tinyasr_bridge::CAPTION_AUDIO_TEST_LOCK);
        let manager = RecorderManager::new();

        let started = manager.start_session(
            false,
            true,
            false,
            Duration::from_secs(2),
            |shared, ready_tx| {
                thread::spawn(move || {
                    let _ = ready_tx.send(Ok(()));
                    while !shared.stop_requested.load(Ordering::Acquire) {
                        thread::sleep(Duration::from_millis(5));
                    }
                    shared.is_recording.store(false, Ordering::Release);
                })
            },
        );
        assert!(started.is_ok());

        // Seed stray PCM and enable captions while mic remains disabled.
        crate::tinyasr_bridge::clear_recording_caption_audio();
        crate::tinyasr_bridge::append_recording_caption_audio_48k(&vec![0.2f32; 4800]);
        assert!(manager.set_captions(true));
        assert!(crate::tinyasr_bridge::recording_caption_audio_len_and_capacity().0 > 0);

        assert!(manager.stop_session());
        assert_eq!(
            crate::tinyasr_bridge::recording_caption_audio_len_and_capacity(),
            (0, 0)
        );
    }

    #[test]
    fn stop_session_preserves_caption_audio_when_enabled_and_set_captions_false_does_not_clear() {
        let _caption_guard = lock_or_recover(&crate::tinyasr_bridge::CAPTION_AUDIO_TEST_LOCK);
        let manager = RecorderManager::new();

        let started = manager.start_session(
            true,
            false,
            false,
            Duration::from_secs(2),
            |shared, ready_tx| {
                thread::spawn(move || {
                    let _ = ready_tx.send(Ok(()));
                    while !shared.stop_requested.load(Ordering::Acquire) {
                        thread::sleep(Duration::from_millis(5));
                    }
                    shared.is_recording.store(false, Ordering::Release);
                })
            },
        );
        assert!(started.is_ok());

        crate::tinyasr_bridge::clear_recording_caption_audio();
        assert!(manager.set_captions(true));
        crate::tinyasr_bridge::append_recording_caption_audio_48k(&vec![0.3f32; 4800]);

        // Toggling captions off mid-recording must not clear buffered PCM.
        assert!(manager.set_captions(false));
        assert_eq!(
            crate::tinyasr_bridge::recording_caption_audio_len_and_capacity().0,
            1600
        );

        // Stopping preserves the captured caption audio for post-stop transcription.
        assert!(manager.stop_session());
        assert_eq!(
            crate::tinyasr_bridge::recording_caption_audio_len_and_capacity().0,
            1600
        );

        crate::tinyasr_bridge::clear_recording_caption_audio();
    }

    #[test]
    fn preferred_mic_and_diagnostic_helpers_round_trip() {
        set_preferred_mic_device_id("  {0.0.1.00000000}.{mic-123}  ");
        assert_eq!(get_preferred_mic_device_id(), "{0.0.1.00000000}.{mic-123}");
        set_preferred_mic_device_id("");
        assert!(get_preferred_mic_device_id().is_empty());

        set_last_mic_diagnostic("AutoPCM 48k mono | pkts=42 (silent=0, audio=42) | raw_peak=35%");
        assert_eq!(
            get_last_mic_diagnostic(),
            "AutoPCM 48k mono | pkts=42 (silent=0, audio=42) | raw_peak=35%"
        );
        set_last_mic_diagnostic("");
        assert!(get_last_mic_diagnostic().is_empty());
    }
}
