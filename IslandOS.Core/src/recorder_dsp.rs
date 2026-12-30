use nnnoiseless::DenoiseState;

/// RNNoise operates on 48 kHz mono 10 ms frames (480 samples).
pub const RNNOISE_FRAME_SIZE: usize = DenoiseState::FRAME_SIZE;
pub const RECORDER_SAMPLE_RATE: u32 = 48_000;
pub const RECORDER_CHANNELS: u16 = 2;

const RNNOISE_SCALE: f32 = 32_768.0;
const INV_RNNOISE_SCALE: f32 = 1.0 / 32_768.0;

const VAD_SPEECH_THRESHOLD: f32 = 0.15;
const VAD_HANGOVER_FRAMES: u32 = 25; // 250 ms smooth hangover so quiet speech & word endings stay natural
const VAD_NOISE_FLOOR_GAIN: f32 = 0.12; // Gentle -18 dB floor during non-speech pauses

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

    for f in 0..available_frames {
        let frame_base = f * frame_stride;
        let mut sum = 0.0f32;
        for ch in 0..channels {
            let off = frame_base + ch * bytes_per_sample;
            let sample = match format {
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
            };
            sum += sample;
        }
        scratch_mono.push((sum * inv_ch).clamp(-1.0, 1.0));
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

    fn rms(samples: &[f32]) -> f32 {
        let sum: f32 = samples.iter().map(|s| s * s).sum();
        (sum / samples.len().max(1) as f32).sqrt()
    }
}
