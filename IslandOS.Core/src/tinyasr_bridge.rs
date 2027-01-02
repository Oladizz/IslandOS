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

use crate::ffi::{catch_unwind_ffi, copy_c_utf8_to_buf, lock_or_recover};
#[cfg(target_os = "windows")]
use crate::ffi::{drain_c_utf8_from_string, slice_from_raw_parts_checked, write_ptr_checked};

static VOICE_NOISE_CANCELLATION: AtomicBool = AtomicBool::new(true);

lazy_static::lazy_static! {
    static ref LOADED_MODELS: Mutex<Option<Arc<Models>>> = Mutex::new(None);
    static ref ASR_LAST_ERROR: Mutex<String> = Mutex::new(String::new());
    static ref LAST_RECORDING_AUDIO_16K: Mutex<Vec<f32>> = Mutex::new(Vec::new());
}

#[cfg(test)]
pub(crate) static CAPTION_AUDIO_TEST_LOCK: Mutex<()> = Mutex::new(());

#[cfg(test)]
pub(crate) fn recording_caption_audio_len_and_capacity() -> (usize, usize) {
    let buf = lock_or_recover(&LAST_RECORDING_AUDIO_16K);
    (buf.len(), buf.capacity())
}

fn set_asr_error(msg: impl Into<String>) {
    let mut g = lock_or_recover(&ASR_LAST_ERROR);
    *g = msg.into();
}

fn set_asr_error_str(msg: String) {
    set_asr_error(msg);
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
    let mut buf = lock_or_recover(&LAST_RECORDING_AUDIO_16K);
    *buf = Vec::new();
}

pub fn append_recording_caption_audio_48k(samples_48k: &[f32]) {
    if samples_48k.is_empty() {
        return;
    }
    let down = resample_48k_to_16k(samples_48k);
    let mut buf = lock_or_recover(&LAST_RECORDING_AUDIO_16K);
    // Cap at ~60 minutes of 16 kHz mono f32 (~230 MB worst case)
    const MAX_SAMPLES: usize = 16_000 * 60 * 60;
    if buf.len() + down.len() <= MAX_SAMPLES {
        buf.extend_from_slice(&down);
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
    stop_event: Option<crate::recorder_core::WinEvent>,
    is_active: AtomicBool,
    eou_triggered: AtomicBool,
    committed_queue: Mutex<String>,
    current_partial: Mutex<String>,
}

#[cfg(target_os = "windows")]
impl DictationShared {
    fn request_stop(&self) {
        self.stop_requested.store(true, Ordering::Release);
        if let Some(ref ev) = self.stop_event {
            ev.set();
        }
    }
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
        create_com_guard_pub, open_default_mic_capture_pub, open_fallback_mic_capture_pub,
        reset_live_mic_level, set_last_mic_diagnostic, update_live_mic_level,
    };
    use crate::recorder_dsp::convert_and_resample_to_48k_mono;
    use windows::Win32::Foundation::WAIT_OBJECT_0;
    use windows::Win32::Media::Audio::AUDCLNT_BUFFERFLAGS_SILENT;
    use windows::Win32::System::Com::CoUninitialize;
    use windows::Win32::System::Threading::{WaitForMultipleObjects, WaitForSingleObject};

    let com_ok = create_com_guard_pub();
    reset_live_mic_level();
    set_last_mic_diagnostic("");
    let res = (|| -> Result<(), String> {
        let mut session = Session::new(&models, &lang, Default::default())
            .map_err(|e| format!("TinyASR session error: {e}"))?;
        let mut mic = unsafe { open_default_mic_capture_pub()? };

        let mut scratch_mono = Vec::with_capacity(4096);
        let mut mono_48k = Vec::with_capacity(4096);
        let mut denoised_48k = Vec::with_capacity(4096);
        let mut denoiser = crate::recorder_dsp::AudioDenoiser::new();
        let mut heard_any_words = false;
        let session_started = Instant::now();
        let mut probe_started = session_started;
        let mut last_activity = session_started;
        let mut packets_total: u64 = 0;
        let mut silent_packets: u64 = 0;
        let mut non_silent_packets: u64 = 0;
        let mut raw_peak_max: f32 = 0.0;
        let mut did_failover = false;
        const SILENCE_AUTO_STOP: Duration = Duration::from_millis(1800);
        const NO_SPEECH_AUTO_STOP: Duration = Duration::from_secs(10);

        while !shared.stop_requested.load(Ordering::Acquire) {
            if !did_failover
                && non_silent_packets == 0
                && probe_started.elapsed() >= Duration::from_millis(750)
            {
                did_failover = true;
                let prev_id = mic.device_id.clone();
                let prev_mode = mic.mode;
                unsafe {
                    let _ = mic.audio_client.Stop();
                    if let Ok(alt) = open_fallback_mic_capture_pub(&prev_id, prev_mode) {
                        mic = alt;
                        denoiser.clear();
                        packets_total = 0;
                        silent_packets = 0;
                        non_silent_packets = 0;
                        raw_peak_max = 0.0;
                        probe_started = Instant::now();
                        continue;
                    } else if let Ok(reopened) = open_default_mic_capture_pub() {
                        mic = reopened;
                    } else {
                        break;
                    }
                }
            }

            let mut packet_len = match unsafe { mic.capture_client.GetNextPacketSize() } {
                Ok(len) => len,
                Err(e) => {
                    set_last_mic_diagnostic(format!(
                        "{} | error={e} | pkts={} (silent={}, audio={}) | raw_peak={:.0}%",
                        mic.mode_label,
                        packets_total,
                        silent_packets,
                        non_silent_packets,
                        raw_peak_max * 100.0
                    ));
                    return Err(format!("Microphone capture error: {e}"));
                }
            };
            if packet_len == 0 {
                let wait_ms = if auto_stop_on_silence && heard_any_words {
                    let elapsed = last_activity.elapsed();
                    if elapsed >= SILENCE_AUTO_STOP {
                        shared.eou_triggered.store(true, Ordering::Release);
                        break;
                    }
                    let remaining = SILENCE_AUTO_STOP.saturating_sub(elapsed);
                    u32::try_from(remaining.as_millis()).unwrap_or(10).clamp(1, 10)
                } else if auto_stop_on_silence {
                    let elapsed = session_started.elapsed();
                    if elapsed >= NO_SPEECH_AUTO_STOP {
                        shared.eou_triggered.store(true, Ordering::Release);
                        break;
                    }
                    let remaining = NO_SPEECH_AUTO_STOP.saturating_sub(elapsed);
                    u32::try_from(remaining.as_millis()).unwrap_or(10).clamp(1, 10)
                } else {
                    10
                };

                let wait_res = if let Some(ref stop_ev) = shared.stop_event {
                    let handles = [stop_ev.handle(), mic.sample_ready_event.handle()];
                    unsafe { WaitForMultipleObjects(&handles, false, wait_ms) }
                } else {
                    unsafe { WaitForSingleObject(mic.sample_ready_event.handle(), wait_ms) }
                };

                if shared.stop_event.is_some() && wait_res == WAIT_OBJECT_0 {
                    // Stop event was signaled; exit immediately without sleeping.
                    break;
                }
                if auto_stop_on_silence {
                    let timed_out = if heard_any_words {
                        last_activity.elapsed() >= SILENCE_AUTO_STOP
                    } else {
                        session_started.elapsed() >= NO_SPEECH_AUTO_STOP
                    };
                    if timed_out {
                        shared.eou_triggered.store(true, Ordering::Release);
                        break;
                    }
                }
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

                packets_total += 1;
                let frame_count = num_frames as usize;
                let silent = (buf_flags & (AUDCLNT_BUFFERFLAGS_SILENT.0 as u32)) != 0
                    || data_ptr.is_null();
                let nc_enabled = VOICE_NOISE_CANCELLATION.load(Ordering::Acquire);

                let mut raw_peak = 0.0f32;
                let pcm_16k = if silent {
                    silent_packets += 1;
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
                    let raw = frame_count
                        .checked_mul(mic.block_align)
                        .and_then(|byte_len| {
                            unsafe { slice_from_raw_parts_checked(data_ptr, byte_len) }.ok()
                        });
                    if let Some(raw) = raw {
                        convert_and_resample_to_48k_mono(
                            raw,
                            frame_count,
                            mic.channels,
                            mic.sample_rate,
                            mic.format,
                            &mut scratch_mono,
                            &mut mono_48k,
                        );
                        raw_peak = mono_48k.iter().fold(0.0f32, |m, &s| m.max(s.abs()));
                        if raw_peak > raw_peak_max {
                            raw_peak_max = raw_peak;
                        }
                        if raw_peak >= 0.0005 {
                            non_silent_packets += 1;
                        } else {
                            silent_packets += 1;
                        }
                        denoise_and_resample_48k_to_16k(
                            &mut denoiser,
                            &mono_48k,
                            nc_enabled,
                            &mut denoised_48k,
                        )
                    } else {
                        Vec::new()
                    }
                };

                unsafe {
                    let _ = mic.capture_client.ReleaseBuffer(num_frames);
                }

                if pcm_16k.is_empty() {
                    if raw_peak > 0.03 {
                        let _ = update_live_mic_level(&mono_48k);
                        if heard_any_words {
                            last_activity = Instant::now();
                        }
                    }
                    packet_len = unsafe { mic.capture_client.GetNextPacketSize().unwrap_or(0) };
                    continue;
                }

                let denoised_lvl = update_live_mic_level(&pcm_16k);
                if raw_peak > denoised_lvl && denoised_lvl < 0.01 {
                    let _ = update_live_mic_level(&mono_48k);
                }
                if heard_any_words && (denoised_lvl > 0.05 || raw_peak > 0.03) {
                    last_activity = Instant::now();
                }

                for ev in session.push(&pcm_16k) {
                    match ev {
                        Event::Commit(words) => {
                            let text = format_words_text(&words);
                            if !text.is_empty() {
                                heard_any_words = true;
                                last_activity = Instant::now();
                                let mut q = lock_or_recover(&shared.committed_queue);
                                if !q.is_empty() {
                                    q.push(' ');
                                }
                                q.push_str(&text);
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
                            let mut p = lock_or_recover(&shared.current_partial);
                            *p = ptext;
                        }
                        Event::Eou { at: _, p } => {
                            if auto_stop_on_silence && heard_any_words && p > 0.55 {
                                shared.eou_triggered.store(true, Ordering::Release);
                                shared.request_stop();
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
        set_last_mic_diagnostic(format!(
            "{} | pkts={} (silent={}, audio={}) | raw_peak={:.0}%",
            mic.mode_label,
            packets_total,
            silent_packets,
            non_silent_packets,
            raw_peak_max * 100.0
        ));

        // Flush remaining words from TinyASR full-context second pass
        for ev in session.finish() {
            if let Event::Commit(words) = ev {
                let text = format_words_text(&words);
                if !text.is_empty() {
                    let mut q = lock_or_recover(&shared.committed_queue);
                    if !q.is_empty() {
                        q.push(' ');
                    }
                    q.push_str(&text);
                }
            }
        }
        lock_or_recover(&shared.current_partial).clear();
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
#[allow(clippy::not_unsafe_ptr_arg_deref)]
pub extern "C" fn islandos_asr_load_models(
    asr_path_utf8: *const c_char,
    vad_path_utf8: *const c_char,
    threads: u32,
) -> i32 {
    catch_unwind_ffi(-99, Some(set_asr_error_str), || {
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

        let mut g = lock_or_recover(&LOADED_MODELS);
        *g = Some(Arc::new(models));
        0
    })
}

#[no_mangle]
pub extern "C" fn islandos_asr_is_loaded() -> i32 {
    catch_unwind_ffi(0, Some(set_asr_error_str), || {
        let g = lock_or_recover(&LOADED_MODELS);
        if g.is_some() { 1 } else { 0 }
    })
}

#[no_mangle]
pub extern "C" fn islandos_asr_unload_models() -> i32 {
    catch_unwind_ffi(0, Some(set_asr_error_str), || {
        #[cfg(target_os = "windows")]
        {
            let guard = lock_or_recover(&ACTIVE_DICTATION);
            if let Some(ref active) = *guard {
                if active.shared.is_active.load(Ordering::Acquire) {
                    return 0;
                }
            }
        }

        let mut g = lock_or_recover(&LOADED_MODELS);
        *g = None;
        1
    })
}

#[no_mangle]
pub extern "C" fn islandos_asr_set_noise_cancellation(enabled: i32) -> i32 {
    catch_unwind_ffi(0, Some(set_asr_error_str), || {
        let on = enabled != 0;
        VOICE_NOISE_CANCELLATION.store(on, Ordering::Release);
        if on { 1 } else { 0 }
    })
}

#[no_mangle]
pub extern "C" fn islandos_asr_get_noise_cancellation() -> i32 {
    catch_unwind_ffi(0, Some(set_asr_error_str), || {
        if VOICE_NOISE_CANCELLATION.load(Ordering::Acquire) { 1 } else { 0 }
    })
}

#[no_mangle]
pub extern "C" fn islandos_asr_clear_recording_caption_audio() -> i32 {
    catch_unwind_ffi(-1, Some(set_asr_error_str), || {
        clear_recording_caption_audio();
        0
    })
}

#[no_mangle]
#[allow(clippy::not_unsafe_ptr_arg_deref)]
pub extern "C" fn islandos_asr_transcribe_recording_to_srt(
    srt_path_utf8: *const c_char,
    lang_utf8: *const c_char,
) -> i32 {
    catch_unwind_ffi(-99, Some(set_asr_error_str), || {
        clear_asr_error();
        // Unconditionally take ownership of the buffered PCM up front so every early
        // error return or panic releases the heap allocation rather than pinning RAM.
        let audio_16k = {
            let mut buf = lock_or_recover(&LAST_RECORDING_AUDIO_16K);
            std::mem::take(&mut *buf)
        };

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

        let models = match lock_or_recover(&LOADED_MODELS).clone() {
            Some(m) => m,
            None => {
                set_asr_error("TinyASR model is not loaded yet.");
                return -3;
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
    })
}

#[no_mangle]
#[allow(clippy::not_unsafe_ptr_arg_deref)]
pub extern "C" fn islandos_asr_dictation_start(
    lang_utf8: *const c_char,
    auto_stop_on_silence: i32,
) -> i32 {
    catch_unwind_ffi(-99, Some(set_asr_error_str), || {
        clear_asr_error();
        #[cfg(not(target_os = "windows"))]
        {
            let _ = (lang_utf8, auto_stop_on_silence);
            set_asr_error("Live dictation is only supported on Windows.");
            -1
        }

        #[cfg(target_os = "windows")]
        {
            let models = match lock_or_recover(&LOADED_MODELS).clone() {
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

            let mut guard = lock_or_recover(&ACTIVE_DICTATION);

            if let Some(ref existing) = *guard {
                if existing.shared.is_active.load(Ordering::Acquire) {
                    return 0;
                }
            }

            let shared = Arc::new(DictationShared {
                stop_requested: AtomicBool::new(false),
                stop_event: crate::recorder_core::WinEvent::new(true).ok(),
                is_active: AtomicBool::new(true),
                eou_triggered: AtomicBool::new(false),
                committed_queue: Mutex::new(String::new()),
                current_partial: Mutex::new(String::new()),
            });

            let worker_shared = Arc::clone(&shared);
            let worker = thread::spawn(move || {
                let flag_shared = Arc::clone(&worker_shared);
                catch_unwind_ffi((), Some(set_asr_error_str), || {
                    if let Err(err) =
                        run_dictation_loop(worker_shared, models, lang, auto_stop_on_silence != 0)
                    {
                        set_asr_error(err);
                    }
                });
                flag_shared.is_active.store(false, Ordering::Release);
            });

            *guard = Some(ActiveDictation {
                shared,
                worker: Some(worker),
            });
            0
        }
    })
}

#[no_mangle]
#[allow(clippy::not_unsafe_ptr_arg_deref)]
pub extern "C" fn islandos_asr_dictation_poll(
    committed_buf: *mut u8,
    committed_max: usize,
    partial_buf: *mut u8,
    partial_max: usize,
    out_is_active: *mut i32,
    out_eou_triggered: *mut i32,
) -> i32 {
    catch_unwind_ffi(-1, Some(set_asr_error_str), || {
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
            -1
        }

        #[cfg(target_os = "windows")]
        {
            let guard = lock_or_recover(&ACTIVE_DICTATION);
            let Some(ref active) = *guard else {
                unsafe {
                    let _ = write_ptr_checked(out_is_active, 0);
                    let _ = write_ptr_checked(out_eou_triggered, 0);
                    let _ = copy_c_utf8_to_buf("", committed_buf, committed_max);
                    let _ = copy_c_utf8_to_buf("", partial_buf, partial_max);
                }
                return 0;
            };

            let is_act = active.shared.is_active.load(Ordering::Acquire);
            let eou = active.shared.eou_triggered.load(Ordering::Acquire);
            unsafe {
                let _ = write_ptr_checked(out_is_active, if is_act { 1 } else { 0 });
                let _ = write_ptr_checked(out_eou_triggered, if eou { 1 } else { 0 });
            }

            if !committed_buf.is_null() && committed_max > 0 {
                let mut q = lock_or_recover(&active.shared.committed_queue);
                unsafe {
                    let _ = drain_c_utf8_from_string(&mut q, committed_buf, committed_max);
                }
            }

            if !partial_buf.is_null() && partial_max > 0 {
                let p = lock_or_recover(&active.shared.current_partial);
                unsafe {
                    let _ = copy_c_utf8_to_buf(&p, partial_buf, partial_max);
                }
            }

            0
        }
    })
}

#[no_mangle]
#[allow(clippy::not_unsafe_ptr_arg_deref)]
pub extern "C" fn islandos_asr_dictation_stop(final_buf: *mut u8, final_max: usize) -> i32 {
    catch_unwind_ffi(-1, Some(set_asr_error_str), || {
        #[cfg(not(target_os = "windows"))]
        {
            let _ = (final_buf, final_max);
            0
        }

        #[cfg(target_os = "windows")]
        {
            let active = {
                let mut guard = lock_or_recover(&ACTIVE_DICTATION);
                guard.take()
            };

            if let Some(mut d) = active {
                d.shared.request_stop();
                if let Some(h) = d.worker.take() {
                    let _ = h.join();
                }
                d.shared.is_active.store(false, Ordering::Release);

                let has_remaining = {
                    let mut q = lock_or_recover(&d.shared.committed_queue);
                    if !final_buf.is_null() && final_max > 0 {
                        unsafe {
                            let _ = drain_c_utf8_from_string(&mut q, final_buf, final_max);
                        }
                    }
                    !q.is_empty()
                };

                if has_remaining {
                    let mut guard = lock_or_recover(&ACTIVE_DICTATION);
                    if guard.is_none() {
                        *guard = Some(d);
                    }
                }
            } else if !final_buf.is_null() && final_max > 0 {
                unsafe {
                    let _ = copy_c_utf8_to_buf("", final_buf, final_max);
                }
            }
            0
        }
    })
}

#[no_mangle]
#[allow(clippy::not_unsafe_ptr_arg_deref)]
pub extern "C" fn islandos_asr_get_last_error(buf: *mut u8, max_len: usize) -> usize {
    catch_unwind_ffi(0, None, || {
        let guard = lock_or_recover(&ASR_LAST_ERROR);
        unsafe { copy_c_utf8_to_buf(&guard, buf, max_len) }
    })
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

    #[test]
    fn asr_ffi_panic_guard_populates_last_error_without_aborting() {
        clear_asr_error();
        let rc = catch_unwind_ffi(-99, Some(set_asr_error_str), || -> i32 {
            panic!("simulated tinyasr inference panic");
        });
        assert_eq!(rc, -99);

        let mut buf = [0u8; 256];
        let written = islandos_asr_get_last_error(buf.as_mut_ptr(), buf.len());
        let msg = std::str::from_utf8(&buf[..written]).unwrap_or("");
        assert!(
            msg.contains("simulated tinyasr inference panic"),
            "expected panic message in ASR last error, got: {msg}"
        );
    }

    #[test]
    fn asr_ffi_handles_null_and_zero_length_pointers() {
        let _caption_guard = lock_or_recover(&CAPTION_AUDIO_TEST_LOCK);
        assert_eq!(islandos_asr_load_models(std::ptr::null(), std::ptr::null(), 1), -1);
        assert_eq!(
            islandos_asr_transcribe_recording_to_srt(std::ptr::null(), std::ptr::null()),
            -1
        );
        assert_eq!(islandos_asr_get_last_error(std::ptr::null_mut(), 64), 0);
        let mut buf = [0u8; 16];
        assert_eq!(islandos_asr_get_last_error(buf.as_mut_ptr(), 0), 0);
    }

    #[test]
    fn transcribe_recording_to_srt_drains_caption_audio_on_all_early_errors() {
        let _caption_guard = lock_or_recover(&CAPTION_AUDIO_TEST_LOCK);
        let sample_chunk = vec![0.25f32; 4800];

        // 1. Null SRT path (-1) must drain and release capacity.
        clear_recording_caption_audio();
        append_recording_caption_audio_48k(&sample_chunk);
        assert!(recording_caption_audio_len_and_capacity().0 > 0);
        assert_eq!(
            islandos_asr_transcribe_recording_to_srt(std::ptr::null(), std::ptr::null()),
            -1
        );
        assert_eq!(recording_caption_audio_len_and_capacity(), (0, 0));

        // 2. Invalid UTF-8 SRT path (-2) must drain and release capacity.
        append_recording_caption_audio_48k(&sample_chunk);
        assert!(recording_caption_audio_len_and_capacity().0 > 0);
        let invalid_utf8: [u8; 3] = [0xFF, 0xFE, 0x00];
        assert_eq!(
            islandos_asr_transcribe_recording_to_srt(
                invalid_utf8.as_ptr() as *const c_char,
                std::ptr::null()
            ),
            -2
        );
        assert_eq!(recording_caption_audio_len_and_capacity(), (0, 0));

        // 3. Unloaded model (-3) must drain and release capacity.
        {
            let mut models = lock_or_recover(&LOADED_MODELS);
            *models = None;
        }
        append_recording_caption_audio_48k(&sample_chunk);
        assert!(recording_caption_audio_len_and_capacity().0 > 0);
        let valid_path = std::ffi::CString::new("test_captions.srt").unwrap();
        let valid_lang = std::ffi::CString::new("en").unwrap();
        assert_eq!(
            islandos_asr_transcribe_recording_to_srt(valid_path.as_ptr(), valid_lang.as_ptr()),
            -3
        );
        assert_eq!(recording_caption_audio_len_and_capacity(), (0, 0));
    }

    #[test]
    fn clear_recording_caption_audio_ffi_resets_len_and_capacity_to_zero() {
        let _caption_guard = lock_or_recover(&CAPTION_AUDIO_TEST_LOCK);
        clear_recording_caption_audio();
        append_recording_caption_audio_48k(&vec![0.1f32; 9600]);
        let (len_before, cap_before) = recording_caption_audio_len_and_capacity();
        assert_eq!(len_before, 3200);
        assert!(cap_before >= 3200);

        assert_eq!(islandos_asr_clear_recording_caption_audio(), 0);
        assert_eq!(recording_caption_audio_len_and_capacity(), (0, 0));
    }

    fn read_asr_last_error_str(buf_len: usize) -> String {
        let mut buf = vec![0xFFu8; buf_len];
        let written = islandos_asr_get_last_error(buf.as_mut_ptr(), buf.len());
        if buf_len > 0 {
            assert_eq!(buf[written], 0);
        }
        std::str::from_utf8(&buf[..written])
            .expect("ASR last error must be valid UTF-8")
            .to_string()
    }

    #[test]
    fn asr_load_models_and_lifecycle_ffi_error_codes() {
        let _guard = lock_or_recover(&CAPTION_AUDIO_TEST_LOCK);
        {
            let mut models = lock_or_recover(&LOADED_MODELS);
            *models = None;
        }
        assert_eq!(islandos_asr_is_loaded(), 0);
        assert_eq!(islandos_asr_unload_models(), 1);
        assert_eq!(islandos_asr_is_loaded(), 0);

        let valid_asr = std::ffi::CString::new("missing_asr_model.bin").unwrap();
        let valid_vad = std::ffi::CString::new("missing_vad_model.bin").unwrap();
        let whitespace = std::ffi::CString::new("   ").unwrap();
        let invalid_utf8: [u8; 3] = [0xFF, 0xFE, 0x00];

        // Null pointers -> -1
        assert_eq!(islandos_asr_load_models(std::ptr::null(), valid_vad.as_ptr(), 1), -1);
        assert!(read_asr_last_error_str(128).contains("null"));
        assert_eq!(islandos_asr_load_models(valid_asr.as_ptr(), std::ptr::null(), 1), -1);

        // Invalid UTF-8 or empty ASR path -> -2
        assert_eq!(
            islandos_asr_load_models(invalid_utf8.as_ptr() as *const c_char, valid_vad.as_ptr(), 1),
            -2
        );
        assert_eq!(islandos_asr_load_models(whitespace.as_ptr(), valid_vad.as_ptr(), 1), -2);

        // Invalid UTF-8 or empty VAD path -> -3
        assert_eq!(
            islandos_asr_load_models(valid_asr.as_ptr(), invalid_utf8.as_ptr() as *const c_char, 1),
            -3
        );
        assert_eq!(islandos_asr_load_models(valid_asr.as_ptr(), whitespace.as_ptr(), 1), -3);

        // Missing files -> -4
        assert_eq!(islandos_asr_load_models(valid_asr.as_ptr(), valid_vad.as_ptr(), 2), -4);
        assert!(read_asr_last_error_str(256).contains("TinyASR load failed"));
        assert_eq!(islandos_asr_is_loaded(), 0);
    }

    #[test]
    fn asr_get_last_error_truncates_at_utf8_char_boundary() {
        let _guard = lock_or_recover(&CAPTION_AUDIO_TEST_LOCK);
        set_asr_error("Error: 日本語 😀 fail");

        // Zero-length and 1-byte buffers
        let mut one = [0xAAu8; 1];
        assert_eq!(islandos_asr_get_last_error(one.as_mut_ptr(), 0), 0);
        assert_eq!(one[0], 0xAA);
        assert_eq!(islandos_asr_get_last_error(one.as_mut_ptr(), 1), 0);
        assert_eq!(one[0], 0);

        // "Error: " is 7 bytes, "日" is 3 bytes (bytes 7..10).
        // max_len = 10 -> max 9 payload bytes -> byte 9 splits '日', so must back up to 7 ("Error: ").
        assert_eq!(read_asr_last_error_str(10), "Error: ");
        // max_len = 11 -> max 10 payload bytes -> fits "Error: 日" exactly.
        assert_eq!(read_asr_last_error_str(11), "Error: 日");
    }

    #[test]
    fn asr_dictation_start_without_loaded_models_returns_error() {
        let _guard = lock_or_recover(&CAPTION_AUDIO_TEST_LOCK);
        {
            let mut models = lock_or_recover(&LOADED_MODELS);
            *models = None;
        }
        let lang = std::ffi::CString::new("en").unwrap();
        let rc = islandos_asr_dictation_start(lang.as_ptr(), 1);
        #[cfg(target_os = "windows")]
        assert_eq!(rc, -2);
        #[cfg(not(target_os = "windows"))]
        assert_eq!(rc, -1);
        assert!(!read_asr_last_error_str(128).is_empty());
    }

    #[cfg(not(target_os = "windows"))]
    #[test]
    fn asr_dictation_poll_and_stop_non_windows_stubs_handle_null_safely() {
        let mut is_active = -1i32;
        let mut eou = -1i32;
        assert_eq!(
            islandos_asr_dictation_poll(
                std::ptr::null_mut(),
                0,
                std::ptr::null_mut(),
                0,
                &mut is_active,
                &mut eou
            ),
            -1
        );
        assert_eq!(islandos_asr_dictation_stop(std::ptr::null_mut(), 0), 0);
    }

    #[cfg(target_os = "windows")]
    #[test]
    fn asr_dictation_poll_and_stop_preserve_overflow_and_utf8_boundaries() {
        let _guard = lock_or_recover(&CAPTION_AUDIO_TEST_LOCK);
        {
            let mut active = lock_or_recover(&ACTIVE_DICTATION);
            *active = None;
        }

        // Idle poll & stop with null and non-null buffers
        let mut is_active = 99i32;
        let mut eou = 99i32;
        let mut committed = [0xAAu8; 8];
        let mut partial = [0xBBu8; 8];
        assert_eq!(
            islandos_asr_dictation_poll(
                committed.as_mut_ptr(),
                committed.len(),
                partial.as_mut_ptr(),
                partial.len(),
                &mut is_active,
                &mut eou
            ),
            0
        );
        assert_eq!(is_active, 0);
        assert_eq!(eou, 0);
        assert_eq!(committed[0], 0);
        assert_eq!(partial[0], 0);
        assert_eq!(
            islandos_asr_dictation_poll(
                std::ptr::null_mut(),
                0,
                std::ptr::null_mut(),
                0,
                std::ptr::null_mut(),
                std::ptr::null_mut()
            ),
            0
        );
        assert_eq!(islandos_asr_dictation_stop(committed.as_mut_ptr(), committed.len()), 0);
        assert_eq!(committed[0], 0);

        // Inject a mock dictation session with multi-byte UTF-8 committed & partial text
        let expected_committed = "café 日本語 😀 done";
        let shared = Arc::new(DictationShared {
            stop_requested: AtomicBool::new(false),
            stop_event: None,
            is_active: AtomicBool::new(true),
            eou_triggered: AtomicBool::new(true),
            committed_queue: Mutex::new(expected_committed.to_string()),
            current_partial: Mutex::new("部分😀text".to_string()),
        });
        {
            let mut active = lock_or_recover(&ACTIVE_DICTATION);
            *active = Some(ActiveDictation {
                shared: Arc::clone(&shared),
                worker: None,
            });
        }

        // Null / zero-length committed buffer must NOT drop queued text
        assert_eq!(
            islandos_asr_dictation_poll(
                std::ptr::null_mut(),
                0,
                partial.as_mut_ptr(),
                6, // room for 5 bytes + NUL -> "部" (3 bytes), never splits "分"
                &mut is_active,
                &mut eou
            ),
            0
        );
        assert_eq!(is_active, 1);
        assert_eq!(eou, 1);
        let partial_str = unsafe { CStr::from_ptr(partial.as_ptr() as *const c_char) }
            .to_str()
            .expect("partial must be valid UTF-8");
        assert_eq!(partial_str, "部");

        // Drain committed text via consecutive small polls (5 bytes = 4 payload + NUL)
        let mut collected = String::new();
        let mut poll_buf = [0u8; 5];
        for _ in 0..32 {
            assert_eq!(
                islandos_asr_dictation_poll(
                    poll_buf.as_mut_ptr(),
                    poll_buf.len(),
                    std::ptr::null_mut(),
                    0,
                    &mut is_active,
                    &mut eou
                ),
                0
            );
            let chunk = unsafe { CStr::from_ptr(poll_buf.as_ptr() as *const c_char) }
                .to_str()
                .expect("committed poll chunk must be valid UTF-8");
            if chunk.is_empty() {
                break;
            }
            collected.push_str(chunk);
        }
        assert_eq!(collected, expected_committed);

        // Now enqueue new UTF-8 text and drain via consecutive islandos_asr_dictation_stop calls
        let expected_final = "終了😀メッセージ";
        {
            let mut q = lock_or_recover(&shared.committed_queue);
            *q = expected_final.to_string();
        }
        let mut final_collected = String::new();
        let mut stop_buf = [0u8; 5]; // 4 payload bytes + NUL
        for _ in 0..32 {
            assert_eq!(islandos_asr_dictation_stop(stop_buf.as_mut_ptr(), stop_buf.len()), 0);
            let chunk = unsafe { CStr::from_ptr(stop_buf.as_ptr() as *const c_char) }
                .to_str()
                .expect("stop chunk must be valid UTF-8");
            if chunk.is_empty() {
                break;
            }
            final_collected.push_str(chunk);
        }
        assert_eq!(final_collected, expected_final);
        assert!(lock_or_recover(&ACTIVE_DICTATION).is_none());
    }
}
