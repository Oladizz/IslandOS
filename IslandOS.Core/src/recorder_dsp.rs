use nnnoiseless::DenoiseState;

/// RNNoise operates on 48 kHz mono 10 ms frames (480 samples).
pub const RNNOISE_FRAME_SIZE: usize = DenoiseState::FRAME_SIZE;
pub const RECORDER_SAMPLE_RATE: u32 = 48_000;
pub const RECORDER_CHANNELS: u16 = 2;

const RNNOISE_SCALE: f32 = 32_768.0;
const INV_RNNOISE_SCALE: f32 = 1.0 / 32_768.0;

/// Streaming 48 kHz mono neural noise suppressor backed by RNNoise (`nnnoiseless`).
pub struct AudioDenoiser {
    state: Box<DenoiseState<'static>>,
    pending: Vec<f32>,
    in_buf: [f32; RNNOISE_FRAME_SIZE],
    out_buf: [f32; RNNOISE_FRAME_SIZE],
}

impl AudioDenoiser {
    pub fn new() -> Self {
        Self {
            state: DenoiseState::new(),
            pending: Vec::with_capacity(RNNOISE_FRAME_SIZE * 2),
            in_buf: [0.0; RNNOISE_FRAME_SIZE],
            out_buf: [0.0; RNNOISE_FRAME_SIZE],
        }
    }

    /// Processes normalized `[-1.0, 1.0]` 48 kHz mono samples.
    /// When `enabled` is true, chunks into 480-sample frames and runs RNNoise.
    /// When `enabled` is false, flushes any buffered samples and passes audio straight through.
    pub fn process_chunk(&mut self, input: &[f32], enabled: bool, output: &mut Vec<f32>) {
        if !enabled {
            if !self.pending.is_empty() {
                output.extend_from_slice(&self.pending);
                self.pending.clear();
            }
            output.extend_from_slice(input);
            return;
        }

        self.pending.extend_from_slice(input);
        let mut offset = 0usize;
        while self.pending.len().saturating_sub(offset) >= RNNOISE_FRAME_SIZE {
            for i in 0..RNNOISE_FRAME_SIZE {
                self.in_buf[i] = self.pending[offset + i].clamp(-1.0, 1.0) * RNNOISE_SCALE;
            }
            let _vad = self.state.process_frame(&mut self.out_buf, &self.in_buf);
            for i in 0..RNNOISE_FRAME_SIZE {
                output.push((self.out_buf[i] * INV_RNNOISE_SCALE).clamp(-1.0, 1.0));
            }
            offset += RNNOISE_FRAME_SIZE;
        }

        if offset > 0 {
            self.pending.drain(..offset);
        }
    }

    pub fn clear(&mut self) {
        self.pending.clear();
    }
}

impl Default for AudioDenoiser {
    fn default() -> Self {
        Self::new()
    }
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

    fn rms(samples: &[f32]) -> f32 {
        let sum: f32 = samples.iter().map(|s| s * s).sum();
        (sum / samples.len().max(1) as f32).sqrt()
    }
}
