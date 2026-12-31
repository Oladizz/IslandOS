use std::ffi::{c_char, CStr};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
#[cfg(target_os = "windows")]
use std::thread::{self, JoinHandle};
#[cfg(target_os = "windows")]
use std::time::{Duration, Instant};

#[cfg(target_os = "windows")]
use tinyasr::{Event, Session};
use tinyasr::{Models, Transcription, Word};

static VOICE_NOISE_CANCELLATION: AtomicBool = AtomicBool::new(true);

lazy_static::lazy_static! {
    static ref LOADED_MODELS: Mutex<Option<Arc<Models>>> = Mutex::new(None);
    static ref ASR_LAST_ERROR: Mutex<String> = Mutex::new(String::new());
    static ref LAST_RECORDING_AUDIO_16K: Mutex<Vec<f32>> = Mutex::new(Vec::new());
}

fn set_asr_error(msg: impl Into<String>) {
    if let Ok(mut g) = ASR_LAST_ERROR.lock() {
        *g = msg.into();
    }
}

fn clear_asr_error() {
    set_asr_error(String::new());
}

/// Exact 3:1 box-filter decimation from 48 kHz mono to 16 kHz mono for TinyASR.
pub fn resample_48k_to_16k(samples_48k: &[f32]) -> Vec<f32> {
    let out_len = samples_48k.len() / 3;
    let mut out = Vec::with_capacity(out_len);
    for chunk in samples_48k.chunks_exact(3) {
        out.push(((chunk[0] + chunk[1] + chunk[2]) / 3.0).clamp(-1.0, 1.0));
    }
    out
}

/// Runs RNNoise suppression (when enabled) on 48 kHz mono samples and decimates to 16 kHz for TinyASR.
/// Returns an empty Vec when fewer than 3 denoised samples are emitted (e.g. while buffering a 10 ms frame).
pub fn denoise_and_resample_48k_to_16k(
    denoiser: &mut crate::recorder_dsp::AudioDenoiser,
    mono_48k: &[f32],
    denoise_enabled: bool,
    denoised_48k: &mut Vec<f32>,
) -> Vec<f32> {
    denoised_48k.clear();
    denoiser.process_chunk(mono_48k, denoise_enabled, denoised_48k);
    if denoised_48k.len() < 3 {
        return Vec::new();
    }
    resample_48k_to_16k(denoised_48k)
}

/// Stores captured 16 kHz mono audio from the active screen recording so TinyASR can
/// generate `.srt` captions when the recording finishes.
pub fn clear_recording_caption_audio() {
    if let Ok(mut buf) = LAST_RECORDING_AUDIO_16K.lock() {
        *buf = Vec::new();
    }
}

pub fn append_recording_caption_audio_48k(samples_48k: &[f32]) {
    if samples_48k.is_empty() {
        return;
    }
    let down = resample_48k_to_16k(samples_48k);
    if let Ok(mut buf) = LAST_RECORDING_AUDIO_16K.lock() {
        // Cap at ~60 minutes of 16 kHz mono f32 (~230 MB worst case)
        const MAX_SAMPLES: usize = 16_000 * 60 * 60;
        if buf.len() + down.len() <= MAX_SAMPLES {
            buf.extend_from_slice(&down);
        }
    }
}

/// Joins TinyASR words into clean natural text, honoring `word.join`.
pub fn format_words_text(words: &[Word]) -> String {
    let mut out = String::new();
    for w in words {
        let t = w.text.trim();
        if t.is_empty() {
            continue;
        }
        if !out.is_empty() && !w.join {
            out.push(' ');
        }
        out.push_str(t);
    }
    out
}

/// Formats seconds as an SRT timestamp (`HH:MM:SS,mmm`).
pub fn format_srt_timestamp(seconds: f32) -> String {
    let total_ms = (seconds.max(0.0) * 1000.0).round() as u64;
    let ms = total_ms % 1000;
    let total_sec = total_ms / 1000;
    let s = total_sec % 60;
    let m = (total_sec / 60) % 60;
    let h = total_sec / 3600;
    format!("{h:02}:{m:02}:{s:02},{ms:03}")
}

/// Groups TinyASR timestamped words into crisp readable `.srt` subtitle cues.
pub fn words_to_srt(words: &[Word]) -> String {
    if words.is_empty() {
        return String::new();
    }

    let mut srt = String::new();
    let mut cue_idx = 1usize;
    let mut cue_words: Vec<&Word> = Vec::new();
    let mut cue_chars = 0usize;

    let flush_cue = |cue_idx: &mut usize, cue_words: &mut Vec<&Word>, srt: &mut String| {
        if cue_words.is_empty() {
            return;
        }
        let start = cue_words.first().map(|w| w.start).unwrap_or(0.0);
        let end = cue_words
            .last()
            .map(|w| w.end.max(start + 0.35))
            .unwrap_or(start + 0.5);

        let mut text = String::new();
        for w in cue_words.iter() {
            let t = w.text.trim();
            if t.is_empty() {
                continue;
            }
            if !text.is_empty() && !w.join {
                text.push(' ');
            }
            text.push_str(t);
        }

        if !text.trim().is_empty() {
            srt.push_str(&format!(
                "{}\r\n{} --> {}\r\n{}\r\n\r\n",
                *cue_idx,
                format_srt_timestamp(start),
                format_srt_timestamp(end),
                text.trim()
            ));
            *cue_idx += 1;
        }
        cue_words.clear();
    };

    for w in words {
        let prev_end = cue_words.last().map(|p| p.end).unwrap_or(w.start);
        let cue_start = cue_words.first().map(|p| p.start).unwrap_or(w.start);
        let pause_gap = w.start - prev_end;
        let span_dur = w.end - cue_start;

        if !cue_words.is_empty() && (pause_gap >= 0.85 || span_dur >= 4.2 || cue_chars >= 44) {
            flush_cue(&mut cue_idx, &mut cue_words, &mut srt);
            cue_chars = 0;
        }

        cue_chars += w.text.len() + 1;
        cue_words.push(w);

        let trimmed = w.text.trim();
        if (trimmed.ends_with('.') || trimmed.ends_with('?') || trimmed.ends_with('!'))
            && cue_chars >= 22
        {
            flush_cue(&mut cue_idx, &mut cue_words, &mut srt);
            cue_chars = 0;
        }
    }

    flush_cue(&mut cue_idx, &mut cue_words, &mut srt);
    srt
}

// ====================================================================
// LIVE DICTATION SESSION (WINDOWS WASAPI -> TINYASR STREAMING)
// ====================================================================

#[cfg(target_os = "windows")]
struct DictationShared {
    stop_requested: AtomicBool,
    is_active: AtomicBool,
    eou_triggered: AtomicBool,
    committed_queue: Mutex<String>,
    current_partial: Mutex<String>,
}

#[cfg(target_os = "windows")]
struct ActiveDictation {
    shared: Arc<DictationShared>,
    worker: Option<JoinHandle<()>>,
}

#[cfg(target_os = "windows")]
lazy_static::lazy_static! {
    static ref ACTIVE_DICTATION: Mutex<Option<ActiveDictation>> = Mutex::new(None);
}

#[cfg(target_os = "windows")]
fn run_dictation_loop(
    shared: Arc<DictationShared>,
    models: Arc<Models>,
    lang: String,
    auto_stop_on_silence: bool,
) -> Result<(), String> {
    use crate::recorder::{
        create_com_guard_pub, open_default_mic_capture_pub, reset_live_mic_level,
        update_live_mic_level,
    };
    use crate::recorder_dsp::convert_and_resample_to_48k_mono;
    use windows::Win32::Media::Audio::AUDCLNT_BUFFERFLAGS_SILENT;
    use windows::Win32::System::Com::CoUninitialize;

    let com_ok = create_com_guard_pub();
    reset_live_mic_level();
    let res = (|| -> Result<(), String> {
        let mut session = Session::new(&models, &lang, Default::default())
            .map_err(|e| format!("TinyASR session error: {e}"))?;
        let mic = unsafe { open_default_mic_capture_pub()? };

        let mut scratch_mono = Vec::with_capacity(4096);
        let mut mono_48k = Vec::with_capacity(4096);
        let mut denoised_48k = Vec::with_capacity(4096);
        let mut denoiser = crate::recorder_dsp::AudioDenoiser::new();
        let mut heard_any_words = false;
        let mut last_activity = Instant::now();

        while !shared.stop_requested.load(Ordering::Acquire) {
            let mut packet_len = unsafe { mic.capture_client.GetNextPacketSize().unwrap_or(0) };
            if packet_len == 0 {
                if auto_stop_on_silence && heard_any_words && last_activity.elapsed() > Duration::from_millis(1800) {
                    shared.eou_triggered.store(true, Ordering::Release);
                    break;
                }
                thread::sleep(Duration::from_millis(10));
                continue;
            }

            while packet_len > 0 && !shared.stop_requested.load(Ordering::Acquire) {
                let mut data_ptr: *mut u8 = std::ptr::null_mut();
                let mut num_frames: u32 = 0;
                let mut buf_flags: u32 = 0;

                let ok = unsafe {
                    mic.capture_client
                        .GetBuffer(&mut data_ptr, &mut num_frames, &mut buf_flags, None, None)
                        .is_ok()
                };
                if !ok {
                    break;
                }

                let frame_count = num_frames as usize;
                let silent = (buf_flags & (AUDCLNT_BUFFERFLAGS_SILENT.0 as u32)) != 0
                    || data_ptr.is_null();
                let nc_enabled = VOICE_NOISE_CANCELLATION.load(Ordering::Acquire);

                let pcm_16k = if silent {
                    let out_48k_frames = (((frame_count as u64) * 48_000u64)
                        / (mic.sample_rate as u64))
                        .max(3) as usize;
                    mono_48k.clear();
                    mono_48k.resize(out_48k_frames, 0.0f32);
                    if nc_enabled {
                        denoise_and_resample_48k_to_16k(
                            &mut denoiser,
                            &mono_48k,
                            true,
                            &mut denoised_48k,
                        )
                    } else {
                        vec![0.0f32; out_48k_frames / 3]
                    }
                } else {
                    let byte_len = frame_count * mic.block_align;
                    let raw = unsafe { std::slice::from_raw_parts(data_ptr, byte_len) };
                    convert_and_resample_to_48k_mono(
                        raw,
                        frame_count,
                        mic.channels,
                        mic.sample_rate,
                        mic.format,
                        &mut scratch_mono,
                        &mut mono_48k,
                    );
                    denoise_and_resample_48k_to_16k(
                        &mut denoiser,
                        &mono_48k,
                        nc_enabled,
                        &mut denoised_48k,
                    )
                };

                unsafe {
                    let _ = mic.capture_client.ReleaseBuffer(num_frames);
                }

                if pcm_16k.is_empty() {
                    packet_len = unsafe { mic.capture_client.GetNextPacketSize().unwrap_or(0) };
                    continue;
                }

                update_live_mic_level(&pcm_16k);

                for ev in session.push(&pcm_16k) {
                    match ev {
                        Event::Commit(words) => {
                            let text = format_words_text(&words);
                            if !text.is_empty() {
                                heard_any_words = true;
                                last_activity = Instant::now();
                                if let Ok(mut q) = shared.committed_queue.lock() {
                                    if !q.is_empty() {
                                        q.push(' ');
                                    }
                                    q.push_str(&text);
                                }
                            }
                        }
                        Event::Partial { open, tail } => {
                            let mut combined = open;
                            combined.extend(tail);
                            let ptext = format_words_text(&combined);
                            if !ptext.is_empty() {
                                heard_any_words = true;
                                last_activity = Instant::now();
                            }
                            if let Ok(mut p) = shared.current_partial.lock() {
                                *p = ptext;
                            }
                        }
                        Event::Eou { at: _, p } => {
                            if auto_stop_on_silence && heard_any_words && p > 0.55 {
                                shared.eou_triggered.store(true, Ordering::Release);
                                shared.stop_requested.store(true, Ordering::Release);
                            }
                        }
                        Event::Replace(_) => {}
                    }
                }

                packet_len = unsafe { mic.capture_client.GetNextPacketSize().unwrap_or(0) };
            }
        }

        unsafe {
            let _ = mic.audio_client.Stop();
        }

        // Flush remaining words from TinyASR full-context second pass
        for ev in session.finish() {
            if let Event::Commit(words) = ev {
                let text = format_words_text(&words);
                if !text.is_empty() {
                    if let Ok(mut q) = shared.committed_queue.lock() {
                        if !q.is_empty() {
                            q.push(' ');
                        }
                        q.push_str(&text);
                    }
                }
            }
        }
        if let Ok(mut p) = shared.current_partial.lock() {
            p.clear();
        }
        Ok(())
    })();

    reset_live_mic_level();
    shared.is_active.store(false, Ordering::Release);
    if com_ok {
        unsafe {
            CoUninitialize();
        }
    }
    res
}

// ====================================================================
// C FFI EXPORTS FOR IslandOS.UI
// ====================================================================

#[no_mangle]
pub extern "C" fn islandos_asr_load_models(
    asr_path_utf8: *const c_char,
    vad_path_utf8: *const c_char,
    threads: u32,
) -> i32 {
    clear_asr_error();
    if asr_path_utf8.is_null() || vad_path_utf8.is_null() {
        set_asr_error("TinyASR model path is null.");
        return -1;
    }

    let asr_path = match unsafe { CStr::from_ptr(asr_path_utf8) }.to_str() {
        Ok(s) if !s.trim().is_empty() => s.trim(),
        _ => {
            set_asr_error("Invalid UTF-8 ASR model path.");
            return -2;
        }
    };
    let vad_path = match unsafe { CStr::from_ptr(vad_path_utf8) }.to_str() {
        Ok(s) if !s.trim().is_empty() => s.trim(),
        _ => {
            set_asr_error("Invalid UTF-8 VAD model path.");
            return -3;
        }
    };

    let mut models = match Models::load_file(asr_path, vad_path) {
        Ok(m) => m,
        Err(e) => {
            set_asr_error(format!("TinyASR load failed: {e}"));
            return -4;
        }
    };
    models.set_threads((threads as usize).clamp(1, 4));

    if let Ok(mut g) = LOADED_MODELS.lock() {
        *g = Some(Arc::new(models));
        return 0;
    }
    set_asr_error("TinyASR model lock poisoned.");
    -5
}

#[no_mangle]
pub extern "C" fn islandos_asr_is_loaded() -> i32 {
    if let Ok(g) = LOADED_MODELS.lock() {
        return if g.is_some() { 1 } else { 0 };
    }
    0
}

#[no_mangle]
pub extern "C" fn islandos_asr_unload_models() -> i32 {
    #[cfg(target_os = "windows")]
    {
        if let Ok(guard) = ACTIVE_DICTATION.lock() {
            if let Some(ref active) = *guard {
                if active.shared.is_active.load(Ordering::Acquire) {
                    return 0;
                }
            }
        }
    }

    if let Ok(mut g) = LOADED_MODELS.lock() {
        *g = None;
        return 1;
    }
    0
}

#[no_mangle]
pub extern "C" fn islandos_asr_set_noise_cancellation(enabled: i32) -> i32 {
    let on = enabled != 0;
    VOICE_NOISE_CANCELLATION.store(on, Ordering::Release);
    if on { 1 } else { 0 }
}

#[no_mangle]
pub extern "C" fn islandos_asr_get_noise_cancellation() -> i32 {
    if VOICE_NOISE_CANCELLATION.load(Ordering::Acquire) { 1 } else { 0 }
}

#[no_mangle]
pub extern "C" fn islandos_asr_transcribe_recording_to_srt(
    srt_path_utf8: *const c_char,
    lang_utf8: *const c_char,
) -> i32 {
    clear_asr_error();
    if srt_path_utf8.is_null() {
        set_asr_error("SRT path is null.");
        return -1;
    }

    let srt_path = match unsafe { CStr::from_ptr(srt_path_utf8) }.to_str() {
        Ok(s) if !s.trim().is_empty() => s.trim().to_string(),
        _ => {
            set_asr_error("Invalid UTF-8 SRT path.");
            return -2;
        }
    };

    let lang = if lang_utf8.is_null() {
        "en".to_string()
    } else {
        unsafe { CStr::from_ptr(lang_utf8) }
            .to_str()
            .unwrap_or("en")
            .trim()
            .to_string()
    };

    let models = match LOADED_MODELS.lock().ok().and_then(|g| g.clone()) {
        Some(m) => m,
        None => {
            set_asr_error("TinyASR model is not loaded yet.");
            return -3;
        }
    };

    let audio_16k = match LAST_RECORDING_AUDIO_16K.lock() {
        Ok(mut buf) => std::mem::take(&mut *buf),
        Err(_) => {
            set_asr_error("Caption audio buffer lock poisoned.");
            return -4;
        }
    };

    if audio_16k.len() < 1600 {
        set_asr_error("No microphone speech captured for captions.");
        return -5;
    }

    let mut trans = match Transcription::new(&models, &lang, 2) {
        Ok(t) => t,
        Err(e) => {
            set_asr_error(format!("TinyASR caption error: {e}"));
            return -6;
        }
    };

    for chunk in audio_16k.chunks(16_000 * 4) {
        trans.push(chunk);
    }
    trans.finish();

    let mut all_words: Vec<Word> = Vec::new();
    for piece in trans {
        all_words.extend(piece);
    }

    let srt_text = words_to_srt(&all_words);
    if srt_text.trim().is_empty() {
        set_asr_error("No speech detected in recording for captions.");
        return -7;
    }

    if let Err(e) = std::fs::write(&srt_path, srt_text.as_bytes()) {
        set_asr_error(format!("Failed to write SRT captions: {e}"));
        return -8;
    }

    0
}

#[no_mangle]
pub extern "C" fn islandos_asr_dictation_start(
    lang_utf8: *const c_char,
    auto_stop_on_silence: i32,
) -> i32 {
    clear_asr_error();
    #[cfg(not(target_os = "windows"))]
    {
        let _ = (lang_utf8, auto_stop_on_silence);
        set_asr_error("Live dictation is only supported on Windows.");
        return -1;
    }

    #[cfg(target_os = "windows")]
    {
        let models = match LOADED_MODELS.lock().ok().and_then(|g| g.clone()) {
            Some(m) => m,
            None => {
                set_asr_error("TinyASR model not downloaded/loaded yet.");
                return -2;
            }
        };

        let lang = if lang_utf8.is_null() {
            "en".to_string()
        } else {
            unsafe { CStr::from_ptr(lang_utf8) }
                .to_str()
                .unwrap_or("en")
                .trim()
                .to_string()
        };

        let mut guard = match ACTIVE_DICTATION.lock() {
            Ok(g) => g,
            Err(_) => {
                set_asr_error("Dictation lock poisoned.");
                return -3;
            }
        };

        if let Some(ref existing) = *guard {
            if existing.shared.is_active.load(Ordering::Acquire) {
                return 0;
            }
        }

        let shared = Arc::new(DictationShared {
            stop_requested: AtomicBool::new(false),
            is_active: AtomicBool::new(true),
            eou_triggered: AtomicBool::new(false),
            committed_queue: Mutex::new(String::new()),
            current_partial: Mutex::new(String::new()),
        });

        let worker_shared = Arc::clone(&shared);
        let worker = thread::spawn(move || {
            if let Err(err) =
                run_dictation_loop(worker_shared, models, lang, auto_stop_on_silence != 0)
            {
                set_asr_error(err);
            }
        });

        *guard = Some(ActiveDictation {
            shared,
            worker: Some(worker),
        });
        0
    }
}

#[no_mangle]
pub extern "C" fn islandos_asr_dictation_poll(
    committed_buf: *mut u8,
    committed_max: usize,
    partial_buf: *mut u8,
    partial_max: usize,
    out_is_active: *mut i32,
    out_eou_triggered: *mut i32,
) -> i32 {
    #[cfg(not(target_os = "windows"))]
    {
        let _ = (
            committed_buf,
            committed_max,
            partial_buf,
            partial_max,
            out_is_active,
            out_eou_triggered,
        );
        return -1;
    }

    #[cfg(target_os = "windows")]
    {
        let guard = match ACTIVE_DICTATION.lock() {
            Ok(g) => g,
            Err(_) => return -1,
        };
        let Some(ref active) = *guard else {
            unsafe {
                if !out_is_active.is_null() {
                    *out_is_active = 0;
                }
                if !out_eou_triggered.is_null() {
                    *out_eou_triggered = 0;
                }
            }
            return 0;
        };

        let is_act = active.shared.is_active.load(Ordering::Acquire);
        let eou = active.shared.eou_triggered.load(Ordering::Acquire);
        unsafe {
            if !out_is_active.is_null() {
                *out_is_active = if is_act { 1 } else { 0 };
            }
            if !out_eou_triggered.is_null() {
                *out_eou_triggered = if eou { 1 } else { 0 };
            }
        }

        if !committed_buf.is_null() && committed_max > 0 {
            if let Ok(mut q) = active.shared.committed_queue.lock() {
                let bytes = q.as_bytes();
                let n = bytes.len().min(committed_max.saturating_sub(1));
                unsafe {
                    std::ptr::copy_nonoverlapping(bytes.as_ptr(), committed_buf, n);
                    *committed_buf.add(n) = 0;
                }
                q.clear();
            }
        }

        if !partial_buf.is_null() && partial_max > 0 {
            if let Ok(p) = active.shared.current_partial.lock() {
                let bytes = p.as_bytes();
                let n = bytes.len().min(partial_max.saturating_sub(1));
                unsafe {
                    std::ptr::copy_nonoverlapping(bytes.as_ptr(), partial_buf, n);
                    *partial_buf.add(n) = 0;
                }
            }
        }

        0
    }
}

#[no_mangle]
pub extern "C" fn islandos_asr_dictation_stop(final_buf: *mut u8, final_max: usize) -> i32 {
    #[cfg(not(target_os = "windows"))]
    {
        let _ = (final_buf, final_max);
        return 0;
    }

    #[cfg(target_os = "windows")]
    {
        let active = {
            let mut guard = match ACTIVE_DICTATION.lock() {
                Ok(g) => g,
                Err(_) => return -1,
            };
            guard.take()
        };

        if let Some(mut d) = active {
            d.shared.stop_requested.store(true, Ordering::Release);
            if let Some(h) = d.worker.take() {
                let _ = h.join();
            }
            if !final_buf.is_null() && final_max > 0 {
                if let Ok(mut q) = d.shared.committed_queue.lock() {
                    let bytes = q.as_bytes();
                    let n = bytes.len().min(final_max.saturating_sub(1));
                    unsafe {
                        std::ptr::copy_nonoverlapping(bytes.as_ptr(), final_buf, n);
                        *final_buf.add(n) = 0;
                    }
                    q.clear();
                }
            }
        }
        0
    }
}

#[no_mangle]
pub extern "C" fn islandos_asr_get_last_error(buf: *mut u8, max_len: usize) -> usize {
    if buf.is_null() || max_len == 0 {
        return 0;
    }
    if let Ok(guard) = ASR_LAST_ERROR.lock() {
        let bytes = guard.as_bytes();
        let n = bytes.len().min(max_len.saturating_sub(1));
        unsafe {
            std::ptr::copy_nonoverlapping(bytes.as_ptr(), buf, n);
            *buf.add(n) = 0;
        }
        return n;
    }
    0
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn resample_48k_to_16k_decimates_three_to_one() {
        let input = vec![0.3f32, 0.6, 0.9, -0.3, -0.6, -0.9];
        let out = resample_48k_to_16k(&input);
        assert_eq!(out.len(), 2);
        assert!((out[0] - 0.6).abs() < 1e-5);
        assert!((out[1] + 0.6).abs() < 1e-5);
    }

    #[test]
    fn format_srt_timestamp_handles_hours_minutes_millis() {
        assert_eq!(format_srt_timestamp(0.0), "00:00:00,000");
        assert_eq!(format_srt_timestamp(1.25), "00:00:01,250");
        assert_eq!(format_srt_timestamp(3661.5), "01:01:01,500");
    }

    #[test]
    fn words_to_srt_groups_pauses_and_formats_valid_cues() {
        let words = vec![
            Word { text: "Hello".into(), start: 0.2, end: 0.6, join: false },
            Word { text: "world.".into(), start: 0.65, end: 1.1, join: false },
            Word { text: "Second".into(), start: 2.5, end: 2.9, join: false },
            Word { text: "line!".into(), start: 2.95, end: 3.4, join: false },
        ];
        let srt = words_to_srt(&words);
        assert!(srt.contains("1\r\n00:00:00,200 --> 00:00:01,100\r\nHello world."));
        assert!(srt.contains("2\r\n00:00:02,500 --> 00:00:03,400\r\nSecond line!"));
    }

    #[test]
    fn denoise_and_resample_48k_to_16k_attenuates_steady_noise_and_respects_bypass() {
        let mut denoiser_on = crate::recorder_dsp::AudioDenoiser::new();
        let mut denoiser_off = crate::recorder_dsp::AudioDenoiser::new();
        let mut scratch_on = Vec::new();
        let mut scratch_off = Vec::new();

        let mut seed: u32 = 0xCAFE_BABEu32;
        let frame_len = crate::recorder_dsp::RNNOISE_FRAME_SIZE;
        let mut noisy = Vec::with_capacity(frame_len * 100);
        for _ in 0..(frame_len * 100) {
            seed = seed.wrapping_mul(1664525).wrapping_add(1013904223);
            let u = ((seed >> 8) as f32 / ((1u32 << 24) as f32)) * 2.0 - 1.0;
            noisy.push(u * 0.08);
        }

        let out_on = denoise_and_resample_48k_to_16k(&mut denoiser_on, &noisy, true, &mut scratch_on);
        let out_off = denoise_and_resample_48k_to_16k(&mut denoiser_off, &noisy, false, &mut scratch_off);

        assert_eq!(out_on.len(), noisy.len() / 3);
        assert_eq!(out_off.len(), noisy.len() / 3);

        let tail_start = (frame_len * 80) / 3;
        let rms = |s: &[f32]| -> f32 {
            let sum_sq: f32 = s.iter().map(|v| v * v).sum();
            (sum_sq / (s.len() as f32)).sqrt()
        };
        let on_rms = rms(&out_on[tail_start..]);
        let off_rms = rms(&out_off[tail_start..]);
        assert!(
            on_rms < off_rms * 0.75,
            "Expected RNNoise voice path to attenuate steady noise (on_rms={on_rms}, off_rms={off_rms})"
        );
    }

    #[test]
    fn voice_noise_cancellation_ffi_defaults_on_and_toggles() {
        assert_eq!(islandos_asr_get_noise_cancellation(), 1);
        assert_eq!(islandos_asr_set_noise_cancellation(0), 0);
        assert_eq!(islandos_asr_get_noise_cancellation(), 0);
        assert_eq!(islandos_asr_set_noise_cancellation(1), 1);
        assert_eq!(islandos_asr_get_noise_cancellation(), 1);
    }
}
