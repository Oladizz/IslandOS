use std::ffi::c_void;
use windows::Win32::Media::Audio::{
    eConsole, eRender, IAudioClient, IMMDevice, IMMDeviceEnumerator,
    MMDeviceEnumerator, AUDCLNT_SHAREMODE_SHARED, AUDCLNT_STREAMFLAGS_LOOPBACK,
};
use windows::Win32::System::Com::{CoCreateInstance, CoInitialize, CLSCTX_ALL};

/// Initializes the Windows Core Audio (WASAPI) loopback to intercept system audio.
/// This allows us to read the exact audio playing from Spotify (or any app) in real-time.
pub fn init_audio_loopback() -> windows::core::Result<()> {
    unsafe {
        // Initialize COM library for the current thread
        CoInitialize(None)?;

        // Get the audio device enumerator
        let enumerator: IMMDeviceEnumerator =
            CoCreateInstance(&MMDeviceEnumerator, None, CLSCTX_ALL)?;

        // Get the default audio playback device (speakers/headphones)
        let device: IMMDevice = enumerator.GetDefaultAudioEndpoint(eRender, eConsole)?;

        // Activate the audio client
        let audio_client: IAudioClient = device.Activate(CLSCTX_ALL, None)?;

        // Get the mix format to understand the sample rate and channels
        let mix_format = audio_client.GetMixFormat()?;

        // Initialize the client in loopback mode (intercepting output instead of microphone)
        audio_client.Initialize(
            AUDCLNT_SHAREMODE_SHARED,
            AUDCLNT_STREAMFLAGS_LOOPBACK,
            0,
            0,
            mix_format,
            None,
        )?;
        
        // Start playing/capturing
        audio_client.Start()?;
    }
    Ok(())
}

/// Retrieves the current audio frequency bins using Fast Fourier Transform (FFT).
/// The C# UI will call this 60 times a second to animate the green bouncing bars.
#[allow(clippy::not_unsafe_ptr_arg_deref)]
pub fn get_fft_bins(out_buffer: *mut f32, max_len: usize) -> usize {
    // In a full implementation, we would read the raw PCM audio frames from the
    // WASAPI capture client, pass them through an FFT algorithm (like RustFFT),
    // and map the frequencies into visual bins (bass, mid, treble).

    // For this blueprint, we simulate returning the calculated FFT magnitudes.
    let slice = match unsafe { crate::ffi::slice_from_raw_parts_mut_checked(out_buffer, max_len) } {
        Ok(s) => s,
        Err(_) => return 0,
    };

    for (i, slot) in slice.iter_mut().enumerate() {
        // Simulated frequency bounce
        *slot = 0.5 + (0.5 * (i as f32).sin());
    }

    slice.len()
}
