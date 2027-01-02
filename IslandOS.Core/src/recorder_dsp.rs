use nnnoiseless::DenoiseState;

/// RNNoise operates on 48 kHz mono 10 ms frames (480 samples).
pub const RNNOISE_FRAME_SIZE: usize = DenoiseState::FRAME_SIZE;
pub const RECORDER_SAMPLE_RATE: u32 = 48_000;
pub const RECORDER_CHANNELS: u16 = 2;

const RNNOISE_SCALE: f32 = 32_768.0;
const INV_RNNOISE_SCALE: f32 = 1.0 / 32_768.0;

const VAD_SPEECH_THRESHOLD: f32 = 0.10;
const VAD_HANGOVER_FRAMES: u32 = 25; // 250 ms smooth hangover so quiet speech & word endings stay natural
const VAD_NOISE_FLOOR_GAIN: f32 = 0.22; // Gentle -13 dB floor during non-speech pauses so quiet mics remain audible

/// Streaming 48 kHz mono neural noise suppressor backed by RNNoise (`nnnoiseless`)
/// with a gentle VAD soft-gate to suppress steady fan/room hum between words.
pub struct AudioDenoiser {
    state: Box<DenoiseState<'static>>,
    pending: Vec<f32>,
    in_buf: [f32; RNNOISE_FRAME_SIZE],
    out_buf: [f32; RNNOISE_FRAME_SIZE],
    hangover_frames: u32,
    gate_gain: f32,
}

impl AudioDenoiser {
    pub fn new() -> Self {
        Self {
            state: DenoiseState::new(),
            pending: Vec::with_capacity(RNNOISE_FRAME_SIZE * 2),
            in_buf: [0.0; RNNOISE_FRAME_SIZE],
            out_buf: [0.0; RNNOISE_FRAME_SIZE],
            hangover_frames: 0,
            gate_gain: 1.0,
        }
    }

    /// Processes normalized `[-1.0, 1.0]` 48 kHz mono samples.
    /// When `enabled` is true, chunks into 480-sample frames and runs RNNoise + VAD soft-gate.
    /// When `enabled` is false, flushes any buffered samples and passes audio straight through.
    pub fn process_chunk(&mut self, input: &[f32], enabled: bool, output: &mut Vec<f32>) {
        if !enabled {
            if !self.pending.is_empty() {
                output.extend_from_slice(&self.pending);
                self.pending.clear();
            }
            self.gate_gain = 1.0;
            self.hangover_frames = 0;
            output.extend_from_slice(input);
            return;
        }

        self.pending.extend_from_slice(input);
        let mut offset = 0usize;
        while self.pending.len().saturating_sub(offset) >= RNNOISE_FRAME_SIZE {
            for i in 0..RNNOISE_FRAME_SIZE {
                self.in_buf[i] = self.pending[offset + i].clamp(-1.0, 1.0) * RNNOISE_SCALE;
            }
            let vad = self.state.process_frame(&mut self.out_buf, &self.in_buf);
            let target_gain = if vad >= VAD_SPEECH_THRESHOLD {
                self.hangover_frames = VAD_HANGOVER_FRAMES;
                1.0
            } else if self.hangover_frames > 0 {
                self.hangover_frames -= 1;
                1.0
            } else {
                VAD_NOISE_FLOOR_GAIN
            };

            let coeff = if target_gain > self.gate_gain { 0.08 } else { 0.004 };
            for i in 0..RNNOISE_FRAME_SIZE {
                self.gate_gain += (target_gain - self.gate_gain) * coeff;
                let sample = (self.out_buf[i] * INV_RNNOISE_SCALE * self.gate_gain).clamp(-1.0, 1.0);
                output.push(sample);
            }
            offset += RNNOISE_FRAME_SIZE;
        }

        if offset > 0 {
            self.pending.drain(..offset);
        }
    }

    pub fn clear(&mut self) {
        self.pending.clear();
        self.hangover_frames = 0;
        self.gate_gain = 1.0;
    }
}

impl Default for AudioDenoiser {
    fn default() -> Self {
        Self::new()
    }
}

/// Native WASAPI capture sample formats returned by `IAudioClient::GetMixFormat`.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum MicSampleFormat {
    Float32,
    Int16,
    Int24,
    Int32,
}

/// Converts raw interleaved microphone bytes (any channel count, format, and sample rate)
/// into mono `f32` samples in `[-1.0, 1.0]` resampled to `RECORDER_SAMPLE_RATE` (48 kHz).
pub fn convert_and_resample_to_48k_mono(
    raw: &[u8],
    frame_count: usize,
    channels: usize,
    src_sample_rate: u32,
    format: MicSampleFormat,
    scratch_mono: &mut Vec<f32>,
    out_48k: &mut Vec<f32>,
) {
    scratch_mono.clear();
    out_48k.clear();
    if frame_count == 0 || channels == 0 || src_sample_rate == 0 {
        return;
    }

    let bytes_per_sample = match format {
        MicSampleFormat::Int16 => 2,
        MicSampleFormat::Int24 => 3,
        MicSampleFormat::Int32 | MicSampleFormat::Float32 => 4,
    };
    let frame_stride = channels * bytes_per_sample;
    let available_frames = frame_count.min(raw.len() / frame_stride);
    if available_frames == 0 {
        return;
    }

    scratch_mono.reserve(available_frames);
    let inv_ch = 1.0 / (channels as f32);

    #[inline]
    fn decode_sample(raw: &[u8], off: usize, format: MicSampleFormat) -> f32 {
        match format {
            MicSampleFormat::Float32 => {
                let s = f32::from_le_bytes([raw[off], raw[off + 1], raw[off + 2], raw[off + 3]]);
                if s.is_finite() { s.clamp(-1.0, 1.0) } else { 0.0 }
            }
            MicSampleFormat::Int16 => {
                let s = i16::from_le_bytes([raw[off], raw[off + 1]]);
                (s as f32) / 32_768.0
            }
            MicSampleFormat::Int24 => {
                let b0 = raw[off] as i32;
                let b1 = (raw[off + 1] as i32) << 8;
                let b2 = (raw[off + 2] as i8 as i32) << 16;
                let s = b0 | b1 | b2;
                (s as f32) / 8_388_608.0
            }
            MicSampleFormat::Int32 => {
                let s = i32::from_le_bytes([raw[off], raw[off + 1], raw[off + 2], raw[off + 3]]);
                (s as f32) / 2_147_483_648.0
            }
        }
    }

    if channels == 1 {
        for f in 0..available_frames {
            let off = f * frame_stride;
            scratch_mono.push(decode_sample(raw, off, format).clamp(-1.0, 1.0));
        }
    } else {
        let mut stack_energy = [0.0f64; 16];
        let mut heap_energy: Vec<f64> = Vec::new();
        let ch_energy: &mut [f64] = if channels <= stack_energy.len() {
            &mut stack_energy[..channels]
        } else {
            heap_energy.resize(channels, 0.0);
            &mut heap_energy[..]
        };

        let mut avg_energy = 0.0f64;
        for f in 0..available_frames {
            let frame_base = f * frame_stride;
            let mut sum = 0.0f32;
            for (ch, energy) in ch_energy.iter_mut().enumerate() {
                let off = frame_base + ch * bytes_per_sample;
                let sample = decode_sample(raw, off, format);
                *energy += (sample.abs()) as f64;
                sum += sample;
            }
            let avg = (sum * inv_ch).clamp(-1.0, 1.0);
            avg_energy += (avg.abs()) as f64;
            scratch_mono.push(avg);
        }

        let mut best_ch = 0usize;
        let mut max_ch_energy = 0.0f64;
        for (ch, &energy) in ch_energy.iter().enumerate() {
            if energy > max_ch_energy {
                max_ch_energy = energy;
                best_ch = ch;
            }
        }

        if available_frames >= 16 && max_ch_energy > 1e-4 && avg_energy < max_ch_energy * 0.35 {
            scratch_mono.clear();
            for f in 0..available_frames {
                let off = f * frame_stride + best_ch * bytes_per_sample;
                scratch_mono.push(decode_sample(raw, off, format).clamp(-1.0, 1.0));
            }
        }
    }

    if src_sample_rate == RECORDER_SAMPLE_RATE {
        out_48k.extend_from_slice(scratch_mono);
        return;
    }

    let out_len = (((available_frames as u64) * (RECORDER_SAMPLE_RATE as u64))
        / (src_sample_rate as u64))
        .max(1) as usize;
    out_48k.reserve(out_len);

    let ratio = (src_sample_rate as f64) / (RECORDER_SAMPLE_RATE as f64);
    let last_idx = available_frames - 1;
    for i in 0..out_len {
        let src_pos = (i as f64) * ratio;
        let idx = (src_pos as usize).min(last_idx);
        let next_idx = (idx + 1).min(last_idx);
        let frac = (src_pos - (idx as f64)) as f32;
        let v = scratch_mono[idx] * (1.0 - frac) + scratch_mono[next_idx] * frac;
        out_48k.push(v.clamp(-1.0, 1.0));
    }
}

/// Encodes mono f32 samples in `[-1.0, 1.0]` into a standard 16-bit PCM WAV byte buffer.
pub fn encode_mono_wav_16bit(samples: &[f32], sample_rate: u32) -> Vec<u8> {
    let data_bytes = (samples.len() * 2) as u32;
    let riff_size = 36u32.saturating_add(data_bytes);
    let byte_rate = sample_rate * 2;
    let mut wav = Vec::with_capacity(44 + samples.len() * 2);

    wav.extend_from_slice(b"RIFF");
    wav.extend_from_slice(&riff_size.to_le_bytes());
    wav.extend_from_slice(b"WAVE");
    wav.extend_from_slice(b"fmt ");
    wav.extend_from_slice(&16u32.to_le_bytes()); // PCM chunk size
    wav.extend_from_slice(&1u16.to_le_bytes()); // PCM format
    wav.extend_from_slice(&1u16.to_le_bytes()); // Mono
    wav.extend_from_slice(&sample_rate.to_le_bytes());
    wav.extend_from_slice(&byte_rate.to_le_bytes());
    wav.extend_from_slice(&2u16.to_le_bytes()); // Block align
    wav.extend_from_slice(&16u16.to_le_bytes()); // Bits per sample
    wav.extend_from_slice(b"data");
    wav.extend_from_slice(&data_bytes.to_le_bytes());

    for &s in samples {
        let i16_val = float_to_i16(s);
        wav.extend_from_slice(&i16_val.to_le_bytes());
    }
    wav
}

/// Mixes `frame_count` stereo 48 kHz frames from optional system audio (interleaved stereo i16)
/// and optional microphone audio (mono f32 in `[-1.0, 1.0]`) into interleaved stereo i16 PCM.
pub fn mix_audio_to_stereo_i16(
    sys_stereo_i16: &[i16],
    mic_mono_f32: &[f32],
    frame_count: usize,
    sys_enabled: bool,
    mic_enabled: bool,
    out_stereo_i16: &mut Vec<i16>,
) {
    out_stereo_i16.clear();
    out_stereo_i16.reserve(frame_count * 2);

    for i in 0..frame_count {
        let (sys_l, sys_r) = if sys_enabled && (i * 2 + 1) < sys_stereo_i16.len() {
            (
                sys_stereo_i16[i * 2] as f32 * INV_RNNOISE_SCALE,
                sys_stereo_i16[i * 2 + 1] as f32 * INV_RNNOISE_SCALE,
            )
        } else {
            (0.0, 0.0)
        };

        let mic = if mic_enabled && i < mic_mono_f32.len() {
            mic_mono_f32[i].clamp(-1.0, 1.0)
        } else {
            0.0
        };

        let mixed_l = soft_clip(sys_l + mic);
        let mixed_r = soft_clip(sys_r + mic);

        out_stereo_i16.push(float_to_i16(mixed_l));
        out_stereo_i16.push(float_to_i16(mixed_r));
    }
}

#[inline]
fn soft_clip(sample: f32) -> f32 {
    if sample.abs() <= 0.9 {
        sample
    } else {
        sample.tanh()
    }
}

#[inline]
fn float_to_i16(sample: f32) -> i16 {
    let clamped = sample.clamp(-1.0, 1.0);
    (clamped * 32_767.0).round() as i16
}

/// H.264 requires even width and height (>= 2).
pub fn even_dimension(value: i32) -> u32 {
    let clamped = value.max(2) as u32;
    clamped & !1
}

/// Packs two 32-bit values into a single 64-bit Media Foundation attribute
/// (equivalent to `MFSetAttributeSize` / `MFSetAttributeRatio`).
pub fn pack_u64_attr(high: u32, low: u32) -> u64 {
    ((high as u64) << 32) | (low as u64)
}

/// Decision for how a video capture tick should populate the capture bitmap
/// and whether to overlay the mouse cursor.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum WindowCaptureAction {
    /// Full-screen mode: capture primary desktop from `(0, 0)` and draw cursor.
    CapturePrimaryDesktop,
    /// Window mode and target window capture succeeded: draw cursor at window origin.
    UseCapturedWindowFrame,
    /// Window mode and capture failed, but a previous valid frame exists in `mem_dc`:
    /// reuse that frame without drawing cursor or falling back to the desktop.
    ReusePreviousFrame,
    /// Window mode and capture failed with no prior frame: zero-fill DIB to black
    /// and skip cursor overlay.
    EmitBlankBlackFrame,
}

/// Selects how to populate the video frame for a capture tick without ever falling back
/// to the primary desktop when recording a specific window.
pub fn select_capture_action(
    is_window_mode: bool,
    window_captured: bool,
    has_previous_frame: bool,
) -> WindowCaptureAction {
    if !is_window_mode {
        WindowCaptureAction::CapturePrimaryDesktop
    } else if window_captured {
        WindowCaptureAction::UseCapturedWindowFrame
    } else if has_previous_frame {
        WindowCaptureAction::ReusePreviousFrame
    } else {
        WindowCaptureAction::EmitBlankBlackFrame
    }
}

/// Converts a `Duration` to Media Foundation 100-nanosecond units.
#[inline]
pub fn duration_to_100ns(d: std::time::Duration) -> i64 {
    let ticks = d.as_nanos() / 100;
    ticks.min(i64::MAX as u128) as i64
}

/// Tracks active (unpaused) recording duration and computes strictly monotonic
/// video PTS/durations and audio-frame-aligned audio PTS/durations.
#[derive(Debug, Clone)]
pub struct RecordingClock {
    nominal_frame_dur_100ns: i64,
    active_elapsed: std::time::Duration,
    last_active_at: Option<std::time::Duration>,
    paused: bool,
    last_video_pts_100ns: Option<i64>,
    written_audio_frames: u64,
}

impl RecordingClock {
    pub fn new(fps: u32) -> Self {
        let safe_fps = fps.max(1) as i64;
        let nominal_frame_dur_100ns = (10_000_000i64 / safe_fps).max(1);
        Self {
            nominal_frame_dur_100ns,
            active_elapsed: std::time::Duration::ZERO,
            last_active_at: None,
            paused: false,
            last_video_pts_100ns: None,
            written_audio_frames: 0,
        }
    }

    /// Marks the current tick as paused so elapsed time during pause is excluded.
    pub fn on_pause_tick(&mut self) {
        self.paused = true;
        self.last_active_at = None;
    }

    /// Advances the active clock to `now_since_start` and returns
    /// `(video_pts_100ns, frame_dur_100ns, active_elapsed_ms)`.
    pub fn advance_video_frame(&mut self, now_since_start: std::time::Duration) -> (i64, i64, u64) {
        if self.last_video_pts_100ns.is_none() {
            self.paused = false;
            self.last_active_at = Some(now_since_start);
            self.last_video_pts_100ns = Some(0);
            return (0, self.nominal_frame_dur_100ns, 0);
        }

        if self.paused || self.last_active_at.is_none() {
            // Resuming after a pause: advance by one nominal frame interval so the
            // resumed frame is strictly after the pre-pause frame without including
            // the paused interval.
            self.paused = false;
            self.last_active_at = Some(now_since_start);
            let step = std::time::Duration::from_nanos((self.nominal_frame_dur_100ns as u64) * 100);
            self.active_elapsed = self.active_elapsed.saturating_add(step);
        } else if let Some(prev_at) = self.last_active_at {
            let delta = now_since_start.saturating_sub(prev_at);
            self.last_active_at = Some(now_since_start);
            self.active_elapsed = self.active_elapsed.saturating_add(delta);
        }

        let prev_pts = self.last_video_pts_100ns.unwrap_or(0);
        let raw_pts = duration_to_100ns(self.active_elapsed);
        let pts = raw_pts.max(prev_pts.saturating_add(1));
        let dur = (pts - prev_pts).max(1);
        self.last_video_pts_100ns = Some(pts);
        let elapsed_ms = (self.active_elapsed.as_millis()).min(u64::MAX as u128) as u64;
        (pts, dur, elapsed_ms)
    }

    /// Computes how many audio frames to write on this tick so audio stays aligned
    /// with active elapsed time even when video capture slows down.
    pub fn audio_frames_for_tick(&self, sample_rate: u32, min_frames: usize, max_frames: usize) -> usize {
        let sr = sample_rate.max(1) as u128;
        let active_plus_one_frame_100ns =
            (duration_to_100ns(self.active_elapsed) + self.nominal_frame_dur_100ns).max(0) as u128;
        let target_total_frames = ((active_plus_one_frame_100ns * sr) / 10_000_000u128) as u64;
        let needed = target_total_frames.saturating_sub(self.written_audio_frames) as usize;
        needed.clamp(min_frames.max(1), max_frames.max(min_frames.max(1)))
    }

    /// Advances the written audio frame counter by `frame_count` and returns
    /// `(audio_pts_100ns, audio_dur_100ns)` derived from exact written frame counts.
    pub fn next_audio_sample_timing(&mut self, frame_count: usize, sample_rate: u32) -> (i64, i64) {
        let sr = (sample_rate.max(1)) as i128;
        let start_frames = self.written_audio_frames as i128;
        let end_frames = start_frames + (frame_count as i128);
        let pts = ((start_frames * 10_000_000i128) / sr) as i64;
        let end_pts = ((end_frames * 10_000_000i128) / sr) as i64;
        let dur = (end_pts - pts).max(1);
        self.written_audio_frames = end_frames as u64;
        (pts, dur)
    }

    pub fn active_elapsed_ms(&self) -> u64 {
        (self.active_elapsed.as_millis()).min(u64::MAX as u128) as u64
    }

    pub fn written_audio_frames(&self) -> u64 {
        self.written_audio_frames
    }
}

/// Separates fatal recording errors from non-fatal audio/microphone warnings
/// so optional audio device warnings never overwrite or clear fatal errors.
#[derive(Debug, Default, Clone)]
pub struct RecorderDiagnostics {
    last_error: String,
    last_warning: String,
}

impl RecorderDiagnostics {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn set_error(&mut self, msg: impl Into<String>) {
        self.last_error = msg.into();
    }

    pub fn clear_error(&mut self) {
        self.last_error.clear();
    }

    pub fn error(&self) -> &str {
        &self.last_error
    }

    pub fn set_warning(&mut self, msg: impl Into<String>) {
        self.last_warning = msg.into();
    }

    pub fn clear_warning(&mut self) {
        self.last_warning.clear();
    }

    pub fn warning(&self) -> &str {
        &self.last_warning
    }

    pub fn clear_all(&mut self) {
        self.last_error.clear();
        self.last_warning.clear();
    }
}

use std::sync::mpsc;
use std::thread::{self, JoinHandle};
use std::time::{Duration, Instant};

/// Sends a completion signal when dropped, ensuring a worker thread notifies
/// waiters even if it exits early or unwinds.
pub struct SignalOnDrop {
    tx: Option<mpsc::SyncSender<()>>,
}

impl SignalOnDrop {
    pub fn new(tx: mpsc::SyncSender<()>) -> Self {
        Self { tx: Some(tx) }
    }
}

impl Drop for SignalOnDrop {
    fn drop(&mut self) {
        if let Some(tx) = self.tx.take() {
            let _ = tx.try_send(());
        }
    }
}

/// Waits up to `timeout` for a worker `JoinHandle` to finish, then joins it.
/// Returns `true` if the worker finished and was joined within `timeout`, or
/// `false` if the deadline expired (in which case the handle is detached so
/// the caller does not block indefinitely).
pub fn join_worker_with_timeout(
    handle: JoinHandle<()>,
    done_rx: Option<mpsc::Receiver<()>>,
    timeout: Duration,
) -> bool {
    if let Some(rx) = done_rx {
        match rx.recv_timeout(timeout) {
            Ok(()) | Err(mpsc::RecvTimeoutError::Disconnected) => {
                let _ = handle.join();
                true
            }
            Err(mpsc::RecvTimeoutError::Timeout) => {
                // Drop handle to detach the stalled thread without blocking.
                drop(handle);
                false
            }
        }
    } else {
        let deadline = Instant::now() + timeout;
        while !handle.is_finished() {
            let now = Instant::now();
            if now >= deadline {
                drop(handle);
                return false;
            }
            let step = (deadline - now).min(Duration::from_millis(5));
            thread::sleep(step);
        }
        let _ = handle.join();
        true
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn rnnoise_attenuates_steady_background_noise() {
        let mut denoiser = AudioDenoiser::new();
        // Deterministic pseudo-random stationary hiss (like a laptop fan).
        let mut seed: u32 = 0x1234_5678;
        let mut noisy = Vec::with_capacity(RNNOISE_FRAME_SIZE * 100);
        for _ in 0..(RNNOISE_FRAME_SIZE * 100) {
            seed = seed.wrapping_mul(1664525).wrapping_add(1013904223);
            let u = ((seed >> 8) as f32 / ((1u32 << 24) as f32)) * 2.0 - 1.0;
            noisy.push(u * 0.08);
        }

        let mut output = Vec::new();
        denoiser.process_chunk(&noisy, true, &mut output);
        assert_eq!(output.len(), noisy.len());

        // Compare RMS of the last 20 frames (after RNNoise adapts to the stationary noise floor).
        let tail_start = RNNOISE_FRAME_SIZE * 80;
        let in_rms = rms(&noisy[tail_start..]);
        let out_rms = rms(&output[tail_start..]);
        assert!(
            out_rms < in_rms * 0.75,
            "Expected RNNoise to attenuate steady background noise (in_rms={in_rms}, out_rms={out_rms})"
        );
    }

    #[test]
    fn denoiser_bypass_preserves_exact_samples() {
        let mut denoiser = AudioDenoiser::new();
        let input = vec![0.1, -0.25, 0.5, -0.75, 0.9];
        let mut output = Vec::new();
        denoiser.process_chunk(&input, false, &mut output);
        assert_eq!(output, input);
    }

    #[test]
    fn denoiser_handles_arbitrary_chunk_sizes_without_drift() {
        let mut denoiser = AudioDenoiser::new();
        let total = RNNOISE_FRAME_SIZE * 3;
        let mut output = Vec::new();
        let mut remaining = total;
        let mut step = 137usize;
        while remaining > 0 {
            let n = step.min(remaining);
            let chunk = vec![0.02f32; n];
            denoiser.process_chunk(&chunk, true, &mut output);
            remaining -= n;
            step = (step * 3) % 400 + 17;
        }
        assert_eq!(output.len(), total);
    }

    #[test]
    fn mix_audio_respects_enable_flags_and_prevents_overflow() {
        let sys = vec![20_000i16, -20_000i16, 16_000i16, 16_000i16];
        let mic = vec![0.8f32, 0.8f32];
        let mut out = Vec::new();

        // Both disabled -> silence
        mix_audio_to_stereo_i16(&sys, &mic, 2, false, false, &mut out);
        assert_eq!(out, vec![0, 0, 0, 0]);

        // Mic only -> mono duplicated to stereo
        mix_audio_to_stereo_i16(&sys, &mic, 2, false, true, &mut out);
        assert_eq!(out.len(), 4);
        assert_eq!(out[0], out[1]);
        assert!(out[0] > 20_000);

        // Both enabled -> no wrap-around clipping
        mix_audio_to_stereo_i16(&sys, &mic, 2, true, true, &mut out);
        assert_eq!(out.len(), 4);
        assert!(out[0] > 25_000 && out[0] <= i16::MAX);
        assert!(out[2] > 25_000 && out[2] <= i16::MAX);
    }

    #[test]
    fn even_dimension_and_pack_u64_attr_work() {
        assert_eq!(even_dimension(1920), 1920);
        assert_eq!(even_dimension(1365), 1364);
        assert_eq!(even_dimension(1), 2);
        assert_eq!(even_dimension(-50), 2);
        assert_eq!(pack_u64_attr(1920, 1080), (1920u64 << 32) | 1080u64);
    }

    #[test]
    fn encode_mono_wav_16bit_produces_valid_riff_header() {
        let wav = encode_mono_wav_16bit(&[0.0, 0.5, -0.5, 1.0], 48_000);
        assert_eq!(&wav[0..4], b"RIFF");
        assert_eq!(&wav[8..12], b"WAVE");
        assert_eq!(&wav[12..16], b"fmt ");
        assert_eq!(&wav[36..40], b"data");
        assert_eq!(wav.len(), 44 + 4 * 2);
    }

    #[test]
    fn convert_and_resample_handles_44k_stereo_float_and_48k_int16() {
        // 441 frames of stereo float32 (10 ms at 44.1 kHz) -> 480 frames at 48 kHz mono
        let mut raw_f32 = Vec::with_capacity(441 * 2 * 4);
        for _ in 0..441 {
            raw_f32.extend_from_slice(&0.6f32.to_le_bytes()); // L
            raw_f32.extend_from_slice(&0.2f32.to_le_bytes()); // R -> avg 0.4
        }
        let mut scratch = Vec::new();
        let mut out = Vec::new();
        convert_and_resample_to_48k_mono(
            &raw_f32,
            441,
            2,
            44_100,
            MicSampleFormat::Float32,
            &mut scratch,
            &mut out,
        );
        assert_eq!(out.len(), 480);
        assert!((out[100] - 0.4).abs() < 0.01);

        // 48 kHz mono int16
        let mut raw_i16 = Vec::new();
        raw_i16.extend_from_slice(&16_384i16.to_le_bytes()); // +0.5
        raw_i16.extend_from_slice(&(-16_384i16).to_le_bytes()); // -0.5
        convert_and_resample_to_48k_mono(
            &raw_i16,
            2,
            1,
            48_000,
            MicSampleFormat::Int16,
            &mut scratch,
            &mut out,
        );
        assert_eq!(out.len(), 2);
        assert!((out[0] - 0.5).abs() < 0.001);
        assert!((out[1] + 0.5).abs() < 0.001);
    }

    #[test]
    fn recording_clock_tracks_monotonic_pts_across_slow_captures_and_pause_gaps() {
        use std::time::Duration;

        let mut clock = RecordingClock::new(30);

        // First frame at t = 0
        let (pts0, dur0, ms0) = clock.advance_video_frame(Duration::from_millis(0));
        assert_eq!(pts0, 0);
        assert_eq!(dur0, 333_333);
        assert_eq!(ms0, 0);

        // Normal 33ms frame
        let (pts1, dur1, ms1) = clock.advance_video_frame(Duration::from_millis(33));
        assert_eq!(pts1, 330_000);
        assert_eq!(dur1, 330_000);
        assert_eq!(ms1, 33);

        // Slow capture: 150ms elapsed since previous frame (t = 183ms)
        let (pts2, dur2, ms2) = clock.advance_video_frame(Duration::from_millis(183));
        assert_eq!(pts2, 1_830_000);
        assert_eq!(dur2, 1_500_000);
        assert_eq!(ms2, 183);

        // Audio frame target expands to cover the 150ms slow capture without drifting behind video
        let (a_pts0, a_dur0) = clock.next_audio_sample_timing(1600, RECORDER_SAMPLE_RATE);
        assert_eq!(a_pts0, 0);
        assert_eq!(a_dur0, 333_333);
        let frames_needed = clock.audio_frames_for_tick(RECORDER_SAMPLE_RATE, 1600, RECORDER_SAMPLE_RATE as usize);
        assert!(frames_needed > 1600, "Expected expanded audio slice after slow capture, got {frames_needed}");
        let (a_pts1, a_dur1) = clock.next_audio_sample_timing(frames_needed, RECORDER_SAMPLE_RATE);
        assert_eq!(a_pts1, 333_333);
        assert!(a_dur1 > 333_333);

        // Pause for 5 seconds
        clock.on_pause_tick();
        clock.on_pause_tick();

        // Resume at t = 5183ms: pause gap must be excluded from active elapsed time and PTS
        let (pts3, dur3, ms3) = clock.advance_video_frame(Duration::from_millis(5_183));
        assert!(pts3 > pts2, "PTS must be strictly increasing across pause resume");
        assert_eq!(dur3, 333_333);
        assert!(ms3 < 250, "Paused 5s gap must not inflate active elapsed_ms (got {ms3})");

        // Zero-delta tick still advances PTS strictly monotonically
        let (pts4, dur4, _ms4) = clock.advance_video_frame(Duration::from_millis(5_183));
        assert!(pts4 > pts3);
        assert_eq!(dur4, 1);
    }

    #[test]
    fn select_capture_action_never_falls_back_to_desktop_in_window_mode() {
        // Full-screen mode always captures primary desktop
        assert_eq!(
            select_capture_action(false, false, false),
            WindowCaptureAction::CapturePrimaryDesktop
        );
        assert_eq!(
            select_capture_action(false, true, true),
            WindowCaptureAction::CapturePrimaryDesktop
        );

        // Window mode with successful capture uses captured window frame
        assert_eq!(
            select_capture_action(true, true, false),
            WindowCaptureAction::UseCapturedWindowFrame
        );
        assert_eq!(
            select_capture_action(true, true, true),
            WindowCaptureAction::UseCapturedWindowFrame
        );

        // Window mode with failed capture reuses previous frame when available
        assert_eq!(
            select_capture_action(true, false, true),
            WindowCaptureAction::ReusePreviousFrame
        );

        // Window mode with failed capture and no prior frame emits blank black frame
        assert_eq!(
            select_capture_action(true, false, false),
            WindowCaptureAction::EmitBlankBlackFrame
        );
    }

    #[test]
    fn convert_and_resample_decodes_int24_mono_and_stereo() {
        // Signed 24-bit little-endian samples:
        // +0x400000 (+4_194_304 -> +0.5), -0x400000 (-4_194_304 -> -0.5),
        // +0x7FFFFF (~+1.0), -0x800000 (-1.0), 0 (0.0)
        let mut raw_mono = Vec::new();
        raw_mono.extend_from_slice(&[0x00, 0x00, 0x40]); // +0.5
        raw_mono.extend_from_slice(&[0x00, 0x00, 0xC0]); // -0.5
        raw_mono.extend_from_slice(&[0xFF, 0xFF, 0x7F]); // ~+1.0
        raw_mono.extend_from_slice(&[0x00, 0x00, 0x80]); // -1.0
        raw_mono.extend_from_slice(&[0x00, 0x00, 0x00]); // 0.0

        let mut scratch = Vec::new();
        let mut out = Vec::new();
        convert_and_resample_to_48k_mono(
            &raw_mono,
            5,
            1,
            48_000,
            MicSampleFormat::Int24,
            &mut scratch,
            &mut out,
        );
        assert_eq!(out.len(), 5);
        assert!((out[0] - 0.5).abs() < 1e-5);
        assert!((out[1] + 0.5).abs() < 1e-5);
        assert!((out[2] - 1.0).abs() < 1e-5);
        assert!((out[3] + 1.0).abs() < 1e-5);
        assert_eq!(out[4], 0.0);

        // Stereo Int24 downmix: L = +0.5, R = 0.0 -> mono = +0.25
        let mut raw_stereo = Vec::new();
        raw_stereo.extend_from_slice(&[0x00, 0x00, 0x40]); // L = +0.5
        raw_stereo.extend_from_slice(&[0x00, 0x00, 0x00]); // R = 0.0
        convert_and_resample_to_48k_mono(
            &raw_stereo,
            1,
            2,
            48_000,
            MicSampleFormat::Int24,
            &mut scratch,
            &mut out,
        );
        assert_eq!(out.len(), 1);
        assert!((out[0] - 0.25).abs() < 1e-5);
    }

    #[test]
    fn convert_and_resample_decodes_int32_mono_and_stereo() {
        let mut raw_mono = Vec::new();
        raw_mono.extend_from_slice(&1_073_741_824i32.to_le_bytes()); // +0.5
        raw_mono.extend_from_slice(&(-1_073_741_824i32).to_le_bytes()); // -0.5
        raw_mono.extend_from_slice(&i32::MAX.to_le_bytes()); // ~+1.0
        raw_mono.extend_from_slice(&i32::MIN.to_le_bytes()); // -1.0
        raw_mono.extend_from_slice(&0i32.to_le_bytes()); // 0.0

        let mut scratch = Vec::new();
        let mut out = Vec::new();
        convert_and_resample_to_48k_mono(
            &raw_mono,
            5,
            1,
            48_000,
            MicSampleFormat::Int32,
            &mut scratch,
            &mut out,
        );
        assert_eq!(out.len(), 5);
        assert!((out[0] - 0.5).abs() < 1e-5);
        assert!((out[1] + 0.5).abs() < 1e-5);
        assert!((out[2] - 1.0).abs() < 1e-5);
        assert!((out[3] + 1.0).abs() < 1e-5);
        assert_eq!(out[4], 0.0);

        // Stereo Int32 downmix: L = +0.5, R = -0.5 -> mono = 0.0
        let mut raw_stereo = Vec::new();
        raw_stereo.extend_from_slice(&1_073_741_824i32.to_le_bytes());
        raw_stereo.extend_from_slice(&(-1_073_741_824i32).to_le_bytes());
        convert_and_resample_to_48k_mono(
            &raw_stereo,
            1,
            2,
            48_000,
            MicSampleFormat::Int32,
            &mut scratch,
            &mut out,
        );
        assert_eq!(out.len(), 1);
        assert!(out[0].abs() < 1e-6);
    }

    #[test]
    fn convert_and_resample_sanitizes_nan_inf_and_out_of_range_floats() {
        let samples = [
            f32::NAN,
            f32::INFINITY,
            f32::NEG_INFINITY,
            2.5f32,
            -3.5f32,
            0.25f32,
        ];
        let mut raw = Vec::with_capacity(samples.len() * 4);
        for s in samples {
            raw.extend_from_slice(&s.to_le_bytes());
        }

        let mut scratch = Vec::new();
        let mut out = Vec::new();
        convert_and_resample_to_48k_mono(
            &raw,
            samples.len(),
            1,
            48_000,
            MicSampleFormat::Float32,
            &mut scratch,
            &mut out,
        );

        assert_eq!(out, vec![0.0, 0.0, 0.0, 1.0, -1.0, 0.25]);
        assert!(out.iter().all(|s| s.is_finite()));
    }

    #[test]
    fn audio_denoiser_clear_discards_pending_samples_and_resets_gate_state() {
        let mut denoiser = AudioDenoiser::new();
        let mut out = Vec::new();

        // Feed a partial frame (< RNNOISE_FRAME_SIZE) so samples stay buffered in `pending`
        let partial = vec![0.42f32; RNNOISE_FRAME_SIZE / 2];
        denoiser.process_chunk(&partial, true, &mut out);
        assert!(out.is_empty(), "Partial frame should remain buffered");

        // Run silence frames (> VAD_HANGOVER_FRAMES) to drive gate_gain down toward noise floor
        let silence = vec![0.0f32; RNNOISE_FRAME_SIZE * 35];
        denoiser.process_chunk(&silence, true, &mut out);
        assert!(denoiser.gate_gain < 1.0);

        // Buffer another partial frame, then clear()
        denoiser.process_chunk(&partial, true, &mut out);
        denoiser.clear();

        assert!(denoiser.pending.is_empty());
        assert_eq!(denoiser.hangover_frames, 0);
        assert_eq!(denoiser.gate_gain, 1.0);

        // Bypass pass after clear() must only emit new input, not previously buffered samples
        out.clear();
        let fresh = vec![0.1, -0.2, 0.3];
        denoiser.process_chunk(&fresh, false, &mut out);
        assert_eq!(out, fresh);
    }

    #[test]
    fn recorder_diagnostics_keeps_warnings_separate_from_fatal_errors() {
        let mut diag = RecorderDiagnostics::new();
        assert!(diag.error().is_empty());
        assert!(diag.warning().is_empty());

        diag.set_error("Video encode error: E_FAIL");
        diag.set_warning("Mic warning: AUDCLNT_E_DEVICE_INVALIDATED");

        assert_eq!(diag.error(), "Video encode error: E_FAIL");
        assert_eq!(diag.warning(), "Mic warning: AUDCLNT_E_DEVICE_INVALIDATED");

        diag.clear_warning();
        assert_eq!(diag.error(), "Video encode error: E_FAIL");
        assert!(diag.warning().is_empty());

        diag.set_warning("System audio device invalidated; reconnecting...");
        diag.clear_error();
        assert!(diag.error().is_empty());
        assert_eq!(
            diag.warning(),
            "System audio device invalidated; reconnecting..."
        );

        diag.set_error("Failed to finalize MP4 file");
        diag.clear_all();
        assert!(diag.error().is_empty());
        assert!(diag.warning().is_empty());
    }

    #[test]
    fn join_worker_with_timeout_joins_fast_worker_and_times_out_stalled_worker() {
        // Fast worker completes well before deadline.
        let (done_tx, done_rx) = mpsc::sync_channel::<()>(1);
        let fast_handle = thread::spawn(move || {
            let _guard = SignalOnDrop::new(done_tx);
            thread::sleep(Duration::from_millis(10));
        });
        let fast_start = Instant::now();
        assert!(join_worker_with_timeout(
            fast_handle,
            Some(done_rx),
            Duration::from_secs(2)
        ));
        assert!(
            fast_start.elapsed() < Duration::from_millis(500),
            "Expected fast worker join to return promptly"
        );

        // Stalled worker exceeds timeout and returns false without blocking indefinitely.
        let (release_tx, release_rx) = mpsc::sync_channel::<()>(1);
        let (stalled_done_tx, stalled_done_rx) = mpsc::sync_channel::<()>(1);
        let stalled_handle = thread::spawn(move || {
            let _guard = SignalOnDrop::new(stalled_done_tx);
            let _ = release_rx.recv_timeout(Duration::from_secs(2));
        });
        let stalled_start = Instant::now();
        let joined = join_worker_with_timeout(
            stalled_handle,
            Some(stalled_done_rx),
            Duration::from_millis(60),
        );
        let elapsed = stalled_start.elapsed();
        let _ = release_tx.try_send(());
        assert!(!joined, "Expected stalled worker join to time out");
        assert!(
            elapsed < Duration::from_millis(500),
            "Expected stalled worker join to return near timeout, took {elapsed:?}"
        );
    }

    #[test]
    fn convert_and_resample_handles_multichannel_laptop_float32_arrays() {
        let mut scratch = Vec::new();
        let mut out = Vec::new();

        // 48 kHz stereo Float32 (L=0.4, R=0.2 -> mono=0.3)
        let mut stereo_48k = Vec::with_capacity(480 * 2 * 4);
        for _ in 0..480 {
            stereo_48k.extend_from_slice(&0.4f32.to_le_bytes());
            stereo_48k.extend_from_slice(&0.2f32.to_le_bytes());
        }
        convert_and_resample_to_48k_mono(
            &stereo_48k,
            480,
            2,
            48_000,
            MicSampleFormat::Float32,
            &mut scratch,
            &mut out,
        );
        assert_eq!(out.len(), 480);
        assert!((out[0] - 0.3).abs() < 1e-5);

        // 44.1 kHz stereo Float32 (L=0.5, R=0.1 -> mono=0.3)
        let mut stereo_44k = Vec::with_capacity(441 * 2 * 4);
        for _ in 0..441 {
            stereo_44k.extend_from_slice(&0.5f32.to_le_bytes());
            stereo_44k.extend_from_slice(&0.1f32.to_le_bytes());
        }
        convert_and_resample_to_48k_mono(
            &stereo_44k,
            441,
            2,
            44_100,
            MicSampleFormat::Float32,
            &mut scratch,
            &mut out,
        );
        assert_eq!(out.len(), 480);
        assert!((out[240] - 0.3).abs() < 0.01);

        // 48 kHz 4-channel laptop mic array Float32 (ch0=0.8, ch1=0.4, ch2=0.0, ch3=0.0 -> avg=0.3)
        let mut quad_48k = Vec::with_capacity(480 * 4 * 4);
        for _ in 0..480 {
            quad_48k.extend_from_slice(&0.8f32.to_le_bytes());
            quad_48k.extend_from_slice(&0.4f32.to_le_bytes());
            quad_48k.extend_from_slice(&0.0f32.to_le_bytes());
            quad_48k.extend_from_slice(&0.0f32.to_le_bytes());
        }
        convert_and_resample_to_48k_mono(
            &quad_48k,
            480,
            4,
            48_000,
            MicSampleFormat::Float32,
            &mut scratch,
            &mut out,
        );
        assert_eq!(out.len(), 480);
        assert!((out[10] - 0.3).abs() < 1e-5);
    }

    #[test]
    fn convert_and_resample_recovers_phase_inverted_and_single_active_channel_arrays() {
        let mut scratch = Vec::new();
        let mut out = Vec::new();

        // 2-channel opposite-phase (+0.5, -0.5) would cancel to 0.0 under naive averaging.
        let mut anti_phase = Vec::with_capacity(480 * 2 * 4);
        for _ in 0..480 {
            anti_phase.extend_from_slice(&0.5f32.to_le_bytes());
            anti_phase.extend_from_slice(&(-0.5f32).to_le_bytes());
        }
        convert_and_resample_to_48k_mono(
            &anti_phase,
            480,
            2,
            48_000,
            MicSampleFormat::Float32,
            &mut scratch,
            &mut out,
        );
        assert_eq!(out.len(), 480);
        assert!((out[10].abs() - 0.5).abs() < 1e-4, "expected recovered ~0.5, got {}", out[10]);

        // 4-channel interface with 1 active channel (0.6) and 3 silent channels (0.0).
        let mut single_active = Vec::with_capacity(480 * 4 * 4);
        for _ in 0..480 {
            single_active.extend_from_slice(&0.0f32.to_le_bytes());
            single_active.extend_from_slice(&0.0f32.to_le_bytes());
            single_active.extend_from_slice(&0.6f32.to_le_bytes());
            single_active.extend_from_slice(&0.0f32.to_le_bytes());
        }
        convert_and_resample_to_48k_mono(
            &single_active,
            480,
            4,
            48_000,
            MicSampleFormat::Float32,
            &mut scratch,
            &mut out,
        );
        assert_eq!(out.len(), 480);
        assert!((out[10] - 0.6).abs() < 1e-4, "expected recovered 0.6, got {}", out[10]);
    }

    fn rms(samples: &[f32]) -> f32 {
        let sum: f32 = samples.iter().map(|s| s * s).sum();
        (sum / samples.len().max(1) as f32).sqrt()
    }
}
