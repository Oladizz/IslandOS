use std::ffi::{c_char, CStr};
use std::os::windows::ffi::OsStrExt;
use std::path::{Path, PathBuf};
use std::sync::atomic::Ordering;
use std::sync::{mpsc, Arc, Mutex};
use std::thread::{self, JoinHandle};
use std::time::{Duration, Instant};

use windows::core::{PCWSTR, Result as WinResult};
use windows::Win32::Foundation::{E_INVALIDARG, E_POINTER, HANDLE, HWND, RECT};
use windows::Win32::Graphics::Gdi::{
    BitBlt, CreateCompatibleDC, CreateDIBSection, CreatedHDC, DeleteDC, DeleteObject, GetDC,
    ReleaseDC, SelectObject, BITMAPINFO, BITMAPINFOHEADER, BI_RGB, CAPTUREBLT, DIB_RGB_COLORS,
    HBITMAP, HBRUSH, HDC, HGDIOBJ, SRCCOPY,
};
use windows::Win32::Media::Audio::{
    eCapture, eCommunications, eConsole, eRender, IAudioCaptureClient, IAudioClient, IMMDevice,
    IMMDeviceEnumerator, MMDeviceEnumerator, AUDCLNT_BUFFERFLAGS_SILENT,
    AUDCLNT_E_DEVICE_INVALIDATED, AUDCLNT_SHAREMODE_SHARED, AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM,
    AUDCLNT_STREAMFLAGS_LOOPBACK, AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY, WAVEFORMATEX,
    WAVE_FORMAT_PCM,
};
use windows::Win32::Media::MediaFoundation::{
    IMFAttributes, IMFMediaBuffer, IMFMediaType, IMFSample, IMFSinkWriter, MFAudioFormat_AAC,
    MFAudioFormat_PCM, MFCreateAttributes, MFCreateMediaType, MFCreateMemoryBuffer,
    MFCreateSample, MFCreateSinkWriterFromURL, MFMediaType_Audio, MFMediaType_Video, MFShutdown,
    MFStartup, MFTranscodeContainerType_MPEG4, MFVideoFormat_H264, MFVideoFormat_RGB32,
    MFVideoInterlace_Progressive, MFSTARTUP_NOSOCKET, MF_MT_AUDIO_AVG_BYTES_PER_SECOND,
    MF_MT_AUDIO_BITS_PER_SAMPLE, MF_MT_AUDIO_BLOCK_ALIGNMENT, MF_MT_AUDIO_NUM_CHANNELS,
    MF_MT_AUDIO_SAMPLES_PER_SECOND, MF_MT_AVG_BITRATE, MF_MT_FRAME_RATE, MF_MT_FRAME_SIZE,
    MF_MT_INTERLACE_MODE, MF_MT_MAJOR_TYPE, MF_MT_PIXEL_ASPECT_RATIO, MF_MT_SUBTYPE,
    MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS, MF_TRANSCODE_CONTAINERTYPE, MF_VERSION,
};
use windows::Win32::Storage::Xps::{PrintWindow, PRINT_WINDOW_FLAGS};
use windows::Win32::System::Com::{
    CoCreateInstance, CoInitializeEx, CoTaskMemFree, CoUninitialize, CLSCTX_ALL,
    COINIT_MULTITHREADED,
};
use windows::Win32::UI::WindowsAndMessaging::{
    DrawIconEx, GetCursorInfo, GetIconInfo, GetSystemMetrics, GetWindowRect, IsWindow, CURSORINFO,
    CURSOR_SHOWING, DI_NORMAL, HICON, ICONINFO, SM_CXSCREEN, SM_CYSCREEN,
};

use crate::ffi::{
    catch_unwind_ffi, copy_c_utf8_to_buf, copy_to_raw_buf_checked, lock_or_recover,
    slice_from_raw_parts_checked,
};
pub(crate) use crate::recorder_core::{reset_live_mic_level, update_live_mic_level};
use crate::recorder_core::{
    get_live_mic_level, get_mic_test_peak, set_mic_test_peak, AudioFrameScheduler,
    AudioWorkersGuard, RecorderManager, RecorderShared, MAX_AUDIO_QUEUE_SAMPLES,
};
use crate::recorder_dsp::{
    convert_and_resample_to_48k_mono, even_dimension, mix_audio_to_stereo_i16, pack_u64_attr,
    select_capture_action, AudioDenoiser, MicSampleFormat, RecorderDiagnostics, RecordingClock,
    WindowCaptureAction, RECORDER_CHANNELS, RECORDER_SAMPLE_RATE,
};
use crate::recorder_lifecycle::{RecordingFlagGuard, StagingFileGuard};

const WAVE_FORMAT_IEEE_FLOAT_TAG: u16 = 0x0003;
const WAVE_FORMAT_EXTENSIBLE_TAG: u16 = 0xFFFE;
const PW_RENDERFULLCONTENT_FLAG: u32 = 2;
const STARTUP_READY_TIMEOUT: Duration = Duration::from_secs(5);
const WASAPI_RECONNECT_INITIAL_MS: u64 = 100;
const WASAPI_RECONNECT_MAX_MS: u64 = 2_000;

lazy_static::lazy_static! {
    static ref RECORDER_MANAGER: RecorderManager = RecorderManager::new();
    static ref RECORDER_DIAGNOSTICS: Mutex<RecorderDiagnostics> =
        Mutex::new(RecorderDiagnostics::new());
}

fn set_last_error(msg: impl Into<String>) {
    let text = msg.into();
    RECORDER_MANAGER.set_last_error(text.clone());
    let mut guard = lock_or_recover(&RECORDER_DIAGNOSTICS);
    guard.set_error(text);
}

fn set_last_error_str(msg: String) {
    set_last_error(msg);
}

fn set_last_warning(msg: impl Into<String>) {
    let mut guard = lock_or_recover(&RECORDER_DIAGNOSTICS);
    guard.set_warning(msg);
}

fn set_last_warning_str(msg: String) {
    set_last_warning(msg);
}

fn clear_last_error() {
    RECORDER_MANAGER.clear_last_error();
    let mut guard = lock_or_recover(&RECORDER_DIAGNOSTICS);
    guard.clear_all();
}

fn clear_diagnostics() {
    clear_last_error();
}

fn to_wide_null_path(path: &Path) -> Vec<u16> {
    path.as_os_str().encode_wide().chain(Some(0)).collect()
}

fn create_com_guard() -> bool {
    unsafe { CoInitializeEx(None, COINIT_MULTITHREADED).is_ok() }
}

pub(crate) fn create_com_guard_pub() -> bool {
    create_com_guard()
}

/// RAII guard for COM initialization on a worker thread.
struct ComGuard {
    initialized: bool,
}

impl ComGuard {
    fn new() -> Self {
        Self {
            initialized: create_com_guard(),
        }
    }
}

impl Drop for ComGuard {
    fn drop(&mut self) {
        if self.initialized {
            unsafe {
                CoUninitialize();
            }
        }
    }
}

/// RAII guard for Windows Media Foundation startup/shutdown.
struct MediaFoundationGuard;

impl MediaFoundationGuard {
    fn new() -> Result<Self, String> {
        let ok = unsafe { MFStartup(MF_VERSION, MFSTARTUP_NOSOCKET).is_ok() };
        if ok {
            Ok(Self)
        } else {
            Err("Failed to initialize Windows Media Foundation.".to_string())
        }
    }
}

impl Drop for MediaFoundationGuard {
    fn drop(&mut self) {
        unsafe {
            let _ = MFShutdown();
        }
    }
}

/// RAII guard owning desktop DC, compatible memory DC, and bottom-up RGB32 DIB section.
/// Partial allocation failures and panics cleanly release all acquired GDI handles in reverse order.
struct GdiCaptureSurface {
    screen_dc: HDC,
    mem_dc: CreatedHDC,
    dib: HBITMAP,
    old_obj: HGDIOBJ,
    bits_ptr: *mut core::ffi::c_void,
}

impl GdiCaptureSurface {
    unsafe fn new(width: u32, height: u32) -> Result<Self, String> {
        let mut surface = Self {
            screen_dc: HDC::default(),
            mem_dc: CreatedHDC::default(),
            dib: HBITMAP::default(),
            old_obj: HGDIOBJ::default(),
            bits_ptr: std::ptr::null_mut(),
        };

        let screen_dc = GetDC(HWND(0));
        if screen_dc.is_invalid() {
            return Err("Failed to acquire desktop graphics context.".to_string());
        }
        surface.screen_dc = screen_dc;

        let mem_dc = CreateCompatibleDC(screen_dc);
        if mem_dc.is_invalid() {
            return Err("Failed to create compatible capture graphics context.".to_string());
        }
        surface.mem_dc = mem_dc;

        let bmi = BITMAPINFO {
            bmiHeader: BITMAPINFOHEADER {
                biSize: std::mem::size_of::<BITMAPINFOHEADER>() as u32,
                biWidth: width as i32,
                biHeight: height as i32, // Positive height = bottom-up DIB matching MFVideoFormat_RGB32
                biPlanes: 1,
                biBitCount: 32,
                biCompression: BI_RGB.0 as u32,
                biSizeImage: width.saturating_mul(height).saturating_mul(4),
                ..Default::default()
            },
            ..Default::default()
        };

        let mut bits_ptr: *mut core::ffi::c_void = std::ptr::null_mut();
        let dib = CreateDIBSection(mem_dc, &bmi, DIB_RGB_COLORS, &mut bits_ptr, HANDLE(0), 0)
            .map_err(|e| format!("Failed to allocate capture bitmap: {e}"))?;
        if dib.is_invalid() || bits_ptr.is_null() {
            return Err("Failed to allocate capture bitmap: null DIB buffer.".to_string());
        }
        surface.dib = dib;
        surface.bits_ptr = bits_ptr;
        surface.old_obj = SelectObject(mem_dc, dib);

        Ok(surface)
    }
}

impl Drop for GdiCaptureSurface {
    fn drop(&mut self) {
        unsafe {
            if !self.mem_dc.is_invalid() && !self.old_obj.is_invalid() {
                let _ = SelectObject(self.mem_dc, self.old_obj);
            }
            if !self.dib.is_invalid() {
                let _ = DeleteObject(self.dib);
            }
            if !self.mem_dc.is_invalid() {
                let _ = DeleteDC(self.mem_dc);
            }
            if !self.screen_dc.is_invalid() {
                let _ = ReleaseDC(HWND(0), self.screen_dc);
            }
        }
    }
}

fn spawn_system_audio_thread(shared: Arc<RecorderShared>) -> JoinHandle<()> {
    thread::spawn(move || {
        catch_unwind_ffi((), Some(set_last_warning_str), || {
            let _com_guard = ComGuard::new();
            let _ = run_system_audio_loop(&shared);
        });
    })
}

fn sleep_interruptible(shared: &RecorderShared, total: Duration) {
    let deadline = Instant::now() + total;
    while !shared.stop_requested.load(Ordering::Acquire) {
        let now = Instant::now();
        if now >= deadline {
            break;
        }
        let step = (deadline - now).min(Duration::from_millis(25));
        thread::sleep(step);
    }
}

fn is_wasapi_reconnect_error(err: &windows::core::Error) -> bool {
    err.code() == AUDCLNT_E_DEVICE_INVALIDATED || err.code().is_err()
}

unsafe fn open_default_system_audio_capture() -> WinResult<(IAudioClient, IAudioCaptureClient)> {
    let enumerator: IMMDeviceEnumerator =
        CoCreateInstance(&MMDeviceEnumerator, None, CLSCTX_ALL)?;
    let device: IMMDevice = enumerator.GetDefaultAudioEndpoint(eRender, eConsole)?;
    let audio_client: IAudioClient = device.Activate(CLSCTX_ALL, None)?;

    let fmt = WAVEFORMATEX {
        wFormatTag: WAVE_FORMAT_PCM as u16,
        nChannels: RECORDER_CHANNELS,
        nSamplesPerSec: RECORDER_SAMPLE_RATE,
        nAvgBytesPerSec: RECORDER_SAMPLE_RATE * (RECORDER_CHANNELS as u32) * 2,
        nBlockAlign: RECORDER_CHANNELS * 2,
        wBitsPerSample: 16,
        cbSize: 0,
    };

    let flags = AUDCLNT_STREAMFLAGS_LOOPBACK
        | AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM
        | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;

    audio_client.Initialize(
        AUDCLNT_SHAREMODE_SHARED,
        flags,
        1_000_000, // 100 ms
        0,
        &fmt,
        None,
    )?;

    let capture_client: IAudioCaptureClient = audio_client.GetService()?;
    audio_client.Start()?;
    Ok((audio_client, capture_client))
}

fn run_system_audio_loop(shared: &RecorderShared) -> WinResult<()> {
    unsafe {
        let mut backoff_ms = WASAPI_RECONNECT_INITIAL_MS;

        while !shared.stop_requested.load(Ordering::Acquire) {
            let (audio_client, capture_client) = match open_default_system_audio_capture() {
                Ok(pair) => pair,
                Err(_) => {
                    sleep_interruptible(shared, Duration::from_millis(backoff_ms));
                    backoff_ms = (backoff_ms * 2).min(WASAPI_RECONNECT_MAX_MS);
                    continue;
                }
            };

            let mut needs_reconnect = false;

            while !shared.stop_requested.load(Ordering::Acquire) {
                let mut packet_len = match capture_client.GetNextPacketSize() {
                    Ok(len) => len,
                    Err(e) if is_wasapi_reconnect_error(&e) => {
                        if e.code() == AUDCLNT_E_DEVICE_INVALIDATED {
                            set_last_warning("System audio device invalidated; reconnecting...");
                        }
                        needs_reconnect = true;
                        break;
                    }
                    Err(_) => {
                        needs_reconnect = true;
                        break;
                    }
                };

                if packet_len == 0 {
                    thread::sleep(Duration::from_millis(5));
                    continue;
                }

                backoff_ms = WASAPI_RECONNECT_INITIAL_MS;

                while packet_len > 0 && !shared.stop_requested.load(Ordering::Acquire) {
                    let mut data_ptr: *mut u8 = std::ptr::null_mut();
                    let mut num_frames: u32 = 0;
                    let mut buf_flags: u32 = 0;

                    if let Err(e) = capture_client.GetBuffer(
                        &mut data_ptr,
                        &mut num_frames,
                        &mut buf_flags,
                        None,
                        None,
                    ) {
                        if e.code() == AUDCLNT_E_DEVICE_INVALIDATED {
                            set_last_warning("System audio device invalidated; reconnecting...");
                        }
                        if is_wasapi_reconnect_error(&e) {
                            needs_reconnect = true;
                        }
                        break;
                    }

                    let Some(sample_count) = (num_frames as usize).checked_mul(2) else {
                        let _ = capture_client.ReleaseBuffer(num_frames);
                        break;
                    };
                    let silent = (buf_flags & (AUDCLNT_BUFFERFLAGS_SILENT.0 as u32)) != 0
                        || data_ptr.is_null()
                        || sample_count == 0;

                    if !shared.is_paused.load(Ordering::Acquire) {
                        let mut q = lock_or_recover(&shared.sys_audio_queue);
                        if silent {
                            for _ in 0..sample_count {
                                q.push_back(0);
                            }
                        } else if let Some(byte_len) =
                            sample_count.checked_mul(std::mem::size_of::<i16>())
                        {
                            if let Ok(raw_bytes) =
                                slice_from_raw_parts_checked(data_ptr as *const u8, byte_len)
                            {
                                for chunk in raw_bytes.chunks_exact(2) {
                                    q.push_back(i16::from_le_bytes([chunk[0], chunk[1]]));
                                }
                            }
                        }
                        if q.len() > MAX_AUDIO_QUEUE_SAMPLES {
                            let excess = q.len() - MAX_AUDIO_QUEUE_SAMPLES;
                            q.drain(..excess);
                        }
                    }

                    let _ = capture_client.ReleaseBuffer(num_frames);

                    match capture_client.GetNextPacketSize() {
                        Ok(next_len) => packet_len = next_len,
                        Err(e) if is_wasapi_reconnect_error(&e) => {
                            if e.code() == AUDCLNT_E_DEVICE_INVALIDATED {
                                set_last_warning("System audio device invalidated; reconnecting...");
                            }
                            needs_reconnect = true;
                            break;
                        }
                        Err(_) => {
                            needs_reconnect = true;
                            break;
                        }
                    }
                }

                if needs_reconnect {
                    break;
                }
            }

            let _ = audio_client.Stop();

            if needs_reconnect && !shared.stop_requested.load(Ordering::Acquire) {
                sleep_interruptible(shared, Duration::from_millis(backoff_ms));
                backoff_ms = (backoff_ms * 2).min(WASAPI_RECONNECT_MAX_MS);
            }
        }

        Ok(())
    }
}

pub(crate) struct OpenedMicCapture {
    pub(crate) audio_client: IAudioClient,
    pub(crate) capture_client: IAudioCaptureClient,
    pub(crate) channels: usize,
    pub(crate) sample_rate: u32,
    pub(crate) block_align: usize,
    pub(crate) format: MicSampleFormat,
}

unsafe fn detect_mic_sample_format(mix_ptr: *const WAVEFORMATEX, wf: &WAVEFORMATEX) -> MicSampleFormat {
    let tag = wf.wFormatTag;
    let bits = wf.wBitsPerSample;

    if tag == WAVE_FORMAT_IEEE_FLOAT_TAG {
        return MicSampleFormat::Float32;
    }

    if tag == WAVE_FORMAT_EXTENSIBLE_TAG && wf.cbSize >= 22 {
        // WAVEFORMATEXTENSIBLE layout: 18-byte WAVEFORMATEX + 2-byte Samples + 4-byte dwChannelMask + 16-byte SubFormat GUID
        if let Ok(raw_bytes) = slice_from_raw_parts_checked(mix_ptr as *const u8, 40) {
            let subformat_data1 =
                u32::from_le_bytes([raw_bytes[24], raw_bytes[25], raw_bytes[26], raw_bytes[27]]);
            if subformat_data1 == 3 {
                return MicSampleFormat::Float32;
            }
        }
    }

    match bits {
        16 => MicSampleFormat::Int16,
        24 => MicSampleFormat::Int24,
        32 => MicSampleFormat::Int32,
        _ => MicSampleFormat::Float32,
    }
}

pub(crate) unsafe fn open_default_mic_capture_pub() -> Result<OpenedMicCapture, String> {
    open_default_mic_capture()
}

unsafe fn open_default_mic_capture() -> Result<OpenedMicCapture, String> {
    let enumerator: IMMDeviceEnumerator = CoCreateInstance(&MMDeviceEnumerator, None, CLSCTX_ALL)
        .map_err(|e| format!("Audio enumerator error: {e}"))?;
    let device: IMMDevice = enumerator
        .GetDefaultAudioEndpoint(eCapture, eConsole)
        .or_else(|_| enumerator.GetDefaultAudioEndpoint(eCapture, eCommunications))
        .map_err(|e| format!("No default microphone found: {e}"))?;

    // Path 1 (Preferred): Ask Windows WASAPI audio engine to auto-convert & downmix any mic
    // (1ch/2ch/4ch laptop mic array, Bluetooth HFP, USB mic) into clean 48 kHz mono 16-bit PCM.
    let pcm_fmt = WAVEFORMATEX {
        wFormatTag: WAVE_FORMAT_PCM as u16,
        nChannels: 1,
        nSamplesPerSec: RECORDER_SAMPLE_RATE,
        nAvgBytesPerSec: RECORDER_SAMPLE_RATE * 2,
        nBlockAlign: 2,
        wBitsPerSample: 16,
        cbSize: 0,
    };
    let auto_flags = AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;

    if let Ok(auto_client) = device.Activate::<IAudioClient>(CLSCTX_ALL, None) {
        if auto_client
            .Initialize(
                AUDCLNT_SHAREMODE_SHARED,
                auto_flags,
                1_000_000, // 100 ms buffer
                0,
                &pcm_fmt,
                None,
            )
            .is_ok()
        {
            if let Ok(capture_client) = auto_client.GetService::<IAudioCaptureClient>() {
                if auto_client.Start().is_ok() {
                    return Ok(OpenedMicCapture {
                        audio_client: auto_client,
                        capture_client,
                        channels: 1,
                        sample_rate: RECORDER_SAMPLE_RATE,
                        block_align: 2,
                        format: MicSampleFormat::Int16,
                    });
                }
            }
        }
    }

    // Path 2 (Fallback): Activate a fresh IAudioClient and open with the device's native mix format.
    let audio_client: IAudioClient = device
        .Activate(CLSCTX_ALL, None)
        .map_err(|e| format!("Mic activation error: {e}"))?;

    let mix_ptr = audio_client
        .GetMixFormat()
        .map_err(|e| format!("Mic GetMixFormat error: {e}"))?;
    if mix_ptr.is_null() {
        return Err("Mic returned null mix format.".to_string());
    }

    let wf = std::ptr::read_unaligned(mix_ptr);
    let channels = (wf.nChannels as usize).max(1);
    let sample_rate = wf.nSamplesPerSec.max(8_000);
    let block_align = (wf.nBlockAlign as usize).max(channels * 2);
    let format = detect_mic_sample_format(mix_ptr, &wf);

    let init_res = audio_client.Initialize(
        AUDCLNT_SHAREMODE_SHARED,
        0,
        1_000_000, // 100 ms buffer
        0,
        mix_ptr,
        None,
    );
    CoTaskMemFree(Some(mix_ptr as *const core::ffi::c_void));
    init_res.map_err(|e| format!("Mic initialize error: {e}"))?;

    let capture_client: IAudioCaptureClient = audio_client
        .GetService()
        .map_err(|e| format!("Mic capture service error: {e}"))?;
    audio_client
        .Start()
        .map_err(|e| format!("Mic start error: {e}"))?;

    Ok(OpenedMicCapture {
        audio_client,
        capture_client,
        channels,
        sample_rate,
        block_align,
        format,
    })
}

fn spawn_mic_audio_thread(shared: Arc<RecorderShared>) -> JoinHandle<()> {
    thread::spawn(move || {
        catch_unwind_ffi((), Some(set_last_warning_str), || {
            let _com_guard = ComGuard::new();
            if let Err(err) = run_mic_audio_loop(&shared) {
                if shared.mic_enabled.load(Ordering::Acquire) {
                    set_last_warning(format!("Mic warning: {err}"));
                }
            }
            reset_live_mic_level();
        });
    })
}

fn run_mic_audio_loop(shared: &RecorderShared) -> Result<(), String> {
    unsafe {
        let mut denoiser = AudioDenoiser::new();
        let mut scratch_mono = Vec::with_capacity(4096);
        let mut mono_48k = Vec::with_capacity(4096);
        let mut processed = Vec::with_capacity(4096);
        let mut backoff_ms = WASAPI_RECONNECT_INITIAL_MS;

        while !shared.stop_requested.load(Ordering::Acquire) {
            let mic = match open_default_mic_capture() {
                Ok(opened) => {
                    denoiser.clear();
                    opened
                }
                Err(_) => {
                    reset_live_mic_level();
                    sleep_interruptible(shared, Duration::from_millis(backoff_ms));
                    backoff_ms = (backoff_ms * 2).min(WASAPI_RECONNECT_MAX_MS);
                    continue;
                }
            };

            let mut needs_reconnect = false;

            while !shared.stop_requested.load(Ordering::Acquire) {
                let mut packet_len = match mic.capture_client.GetNextPacketSize() {
                    Ok(len) => len,
                    Err(e) if is_wasapi_reconnect_error(&e) => {
                        if e.code() == AUDCLNT_E_DEVICE_INVALIDATED {
                            set_last_warning("Microphone device invalidated; reconnecting...");
                        }
                        needs_reconnect = true;
                        break;
                    }
                    Err(_) => {
                        needs_reconnect = true;
                        break;
                    }
                };

                if packet_len == 0 {
                    thread::sleep(Duration::from_millis(5));
                    continue;
                }

                backoff_ms = WASAPI_RECONNECT_INITIAL_MS;

                while packet_len > 0 && !shared.stop_requested.load(Ordering::Acquire) {
                    let mut data_ptr: *mut u8 = std::ptr::null_mut();
                    let mut num_frames: u32 = 0;
                    let mut buf_flags: u32 = 0;

                    if let Err(e) = mic.capture_client.GetBuffer(
                        &mut data_ptr,
                        &mut num_frames,
                        &mut buf_flags,
                        None,
                        None,
                    ) {
                        if e.code() == AUDCLNT_E_DEVICE_INVALIDATED {
                            set_last_warning("Microphone device invalidated; reconnecting...");
                        }
                        if is_wasapi_reconnect_error(&e) {
                            needs_reconnect = true;
                        }
                        break;
                    }

                    let frame_count = num_frames as usize;
                    let silent = (buf_flags & (AUDCLNT_BUFFERFLAGS_SILENT.0 as u32)) != 0
                        || data_ptr.is_null()
                        || frame_count == 0;

                    if !shared.is_paused.load(Ordering::Acquire) {
                        processed.clear();
                        let nc_on = shared.noise_cancellation_enabled.load(Ordering::Acquire);
                        if silent {
                            let out_48k_frames = (((frame_count as u64)
                                * (RECORDER_SAMPLE_RATE as u64))
                                / (mic.sample_rate as u64))
                                .max(1) as usize;
                            mono_48k.clear();
                            mono_48k.resize(out_48k_frames, 0.0);
                            denoiser.process_chunk(&mono_48k, nc_on, &mut processed);
                        } else if let Some(byte_len) = frame_count.checked_mul(mic.block_align) {
                            if let Ok(raw) = slice_from_raw_parts_checked(data_ptr, byte_len) {
                                convert_and_resample_to_48k_mono(
                                    raw,
                                    frame_count,
                                    mic.channels,
                                    mic.sample_rate,
                                    mic.format,
                                    &mut scratch_mono,
                                    &mut mono_48k,
                                );
                                denoiser.process_chunk(&mono_48k, nc_on, &mut processed);
                            }
                        }

                        if !processed.is_empty() {
                            if shared.mic_enabled.load(Ordering::Acquire) {
                                update_live_mic_level(&processed);
                            } else {
                                reset_live_mic_level();
                            }
                            if shared.captions_enabled.load(Ordering::Acquire)
                                && shared.mic_enabled.load(Ordering::Acquire)
                            {
                                crate::tinyasr_bridge::append_recording_caption_audio_48k(
                                    &processed,
                                );
                            }
                            let mut q = lock_or_recover(&shared.mic_audio_queue);
                            q.extend(processed.iter().copied());
                            let max_mono = MAX_AUDIO_QUEUE_SAMPLES / 2;
                            if q.len() > max_mono {
                                let excess = q.len() - max_mono;
                                q.drain(..excess);
                            }
                        }
                    } else {
                        denoiser.clear();
                        reset_live_mic_level();
                    }

                    let _ = mic.capture_client.ReleaseBuffer(num_frames);

                    match mic.capture_client.GetNextPacketSize() {
                        Ok(next_len) => packet_len = next_len,
                        Err(e) if is_wasapi_reconnect_error(&e) => {
                            if e.code() == AUDCLNT_E_DEVICE_INVALIDATED {
                                set_last_warning("Microphone device invalidated; reconnecting...");
                            }
                            needs_reconnect = true;
                            break;
                        }
                        Err(_) => {
                            needs_reconnect = true;
                            break;
                        }
                    }
                }

                if needs_reconnect {
                    break;
                }
            }

            let _ = mic.audio_client.Stop();
            denoiser.clear();
            reset_live_mic_level();

            if needs_reconnect && !shared.stop_requested.load(Ordering::Acquire) {
                sleep_interruptible(shared, Duration::from_millis(backoff_ms));
                backoff_ms = (backoff_ms * 2).min(WASAPI_RECONNECT_MAX_MS);
            }
        }

        Ok(())
    }
}

fn determine_capture_size(target_hwnd: HWND) -> (u32, u32) {
    unsafe {
        if target_hwnd.0 != 0 && IsWindow(target_hwnd).as_bool() {
            let mut rc = RECT::default();
            if GetWindowRect(target_hwnd, &mut rc).as_bool() {
                let w = rc.right - rc.left;
                let h = rc.bottom - rc.top;
                if w >= 64 && h >= 64 {
                    return (even_dimension(w), even_dimension(h));
                }
            }
        }
        let screen_w = GetSystemMetrics(SM_CXSCREEN);
        let screen_h = GetSystemMetrics(SM_CYSCREEN);
        (even_dimension(screen_w), even_dimension(screen_h))
    }
}

fn draw_cursor_on_dc(mem_dc: HDC, origin_x: i32, origin_y: i32) {
    unsafe {
        let mut ci = CURSORINFO {
            cbSize: std::mem::size_of::<CURSORINFO>() as u32,
            ..Default::default()
        };
        if !GetCursorInfo(&mut ci).as_bool() {
            return;
        }
        if (ci.flags.0 & CURSOR_SHOWING.0) == 0 || ci.hCursor.is_invalid() {
            return;
        }

        let mut draw_x = ci.ptScreenPos.x - origin_x;
        let mut draw_y = ci.ptScreenPos.y - origin_y;

        let cursor_icon = HICON(ci.hCursor.0);
        let mut icon_info = ICONINFO::default();
        if GetIconInfo(cursor_icon, &mut icon_info).as_bool() {
            draw_x -= icon_info.xHotspot as i32;
            draw_y -= icon_info.yHotspot as i32;
            if !icon_info.hbmColor.is_invalid() {
                let _ = DeleteObject(icon_info.hbmColor);
            }
            if !icon_info.hbmMask.is_invalid() {
                let _ = DeleteObject(icon_info.hbmMask);
            }
        }

        let _ = DrawIconEx(
            mem_dc,
            draw_x,
            draw_y,
            cursor_icon,
            0,
            0,
            0,
            HBRUSH(0),
            DI_NORMAL,
        );
    }
}

fn create_sink_writer(
    output_path: &Path,
    width: u32,
    height: u32,
    fps: u32,
) -> WinResult<(IMFSinkWriter, u32, u32)> {
    unsafe {
        let mut attrs: Option<IMFAttributes> = None;
        MFCreateAttributes(&mut attrs, 2)?;
        let attrs = attrs.ok_or_else(|| windows::core::Error::from(E_POINTER))?;
        let _ = attrs.SetUINT32(&MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS, 1);
        attrs.SetGUID(&MF_TRANSCODE_CONTAINERTYPE, &MFTranscodeContainerType_MPEG4)?;

        let wide_path = to_wide_null_path(output_path);
        let sink_writer =
            MFCreateSinkWriterFromURL(PCWSTR(wide_path.as_ptr()), None, Some(&attrs))?;

        // 1. Video output type (H.264)
        let video_out: IMFMediaType = MFCreateMediaType()?;
        video_out.SetGUID(&MF_MT_MAJOR_TYPE, &MFMediaType_Video)?;
        video_out.SetGUID(&MF_MT_SUBTYPE, &MFVideoFormat_H264)?;
        video_out.SetUINT32(&MF_MT_AVG_BITRATE, 6_000_000)?;
        video_out.SetUINT32(
            &MF_MT_INTERLACE_MODE,
            MFVideoInterlace_Progressive.0 as u32,
        )?;
        video_out.SetUINT64(&MF_MT_FRAME_SIZE, pack_u64_attr(width, height))?;
        video_out.SetUINT64(&MF_MT_FRAME_RATE, pack_u64_attr(fps, 1))?;
        video_out.SetUINT64(&MF_MT_PIXEL_ASPECT_RATIO, pack_u64_attr(1, 1))?;
        let video_stream = sink_writer.AddStream(&video_out)?;

        // Video input type (RGB32 bottom-up DIB)
        let video_in: IMFMediaType = MFCreateMediaType()?;
        video_in.SetGUID(&MF_MT_MAJOR_TYPE, &MFMediaType_Video)?;
        video_in.SetGUID(&MF_MT_SUBTYPE, &MFVideoFormat_RGB32)?;
        video_in.SetUINT32(
            &MF_MT_INTERLACE_MODE,
            MFVideoInterlace_Progressive.0 as u32,
        )?;
        video_in.SetUINT64(&MF_MT_FRAME_SIZE, pack_u64_attr(width, height))?;
        video_in.SetUINT64(&MF_MT_FRAME_RATE, pack_u64_attr(fps, 1))?;
        video_in.SetUINT64(&MF_MT_PIXEL_ASPECT_RATIO, pack_u64_attr(1, 1))?;
        sink_writer.SetInputMediaType(video_stream, &video_in, None)?;

        // 2. Audio output type (AAC 48 kHz stereo 160 kbps)
        let audio_out: IMFMediaType = MFCreateMediaType()?;
        audio_out.SetGUID(&MF_MT_MAJOR_TYPE, &MFMediaType_Audio)?;
        audio_out.SetGUID(&MF_MT_SUBTYPE, &MFAudioFormat_AAC)?;
        audio_out.SetUINT32(&MF_MT_AUDIO_BITS_PER_SAMPLE, 16)?;
        audio_out.SetUINT32(&MF_MT_AUDIO_SAMPLES_PER_SECOND, RECORDER_SAMPLE_RATE)?;
        audio_out.SetUINT32(&MF_MT_AUDIO_NUM_CHANNELS, RECORDER_CHANNELS as u32)?;
        audio_out.SetUINT32(&MF_MT_AUDIO_AVG_BYTES_PER_SECOND, 20_000)?;
        let audio_stream = sink_writer.AddStream(&audio_out)?;

        // Audio input type (PCM 48 kHz stereo 16-bit)
        let audio_in: IMFMediaType = MFCreateMediaType()?;
        audio_in.SetGUID(&MF_MT_MAJOR_TYPE, &MFMediaType_Audio)?;
        audio_in.SetGUID(&MF_MT_SUBTYPE, &MFAudioFormat_PCM)?;
        audio_in.SetUINT32(&MF_MT_AUDIO_BITS_PER_SAMPLE, 16)?;
        audio_in.SetUINT32(&MF_MT_AUDIO_SAMPLES_PER_SECOND, RECORDER_SAMPLE_RATE)?;
        audio_in.SetUINT32(&MF_MT_AUDIO_NUM_CHANNELS, RECORDER_CHANNELS as u32)?;
        audio_in.SetUINT32(&MF_MT_AUDIO_BLOCK_ALIGNMENT, (RECORDER_CHANNELS as u32) * 2)?;
        audio_in.SetUINT32(
            &MF_MT_AUDIO_AVG_BYTES_PER_SECOND,
            RECORDER_SAMPLE_RATE * (RECORDER_CHANNELS as u32) * 2,
        )?;
        sink_writer.SetInputMediaType(audio_stream, &audio_in, None)?;

        sink_writer.BeginWriting()?;
        Ok((sink_writer, video_stream, audio_stream))
    }
}

fn write_video_frame(
    sink_writer: &IMFSinkWriter,
    stream_idx: u32,
    pixels: &[u8],
    pts_100ns: i64,
    dur_100ns: i64,
) -> WinResult<()> {
    unsafe {
        let byte_len_u32 = u32::try_from(pixels.len())
            .map_err(|_| windows::core::Error::from(E_INVALIDARG))?;
        let buffer: IMFMediaBuffer = MFCreateMemoryBuffer(byte_len_u32)?;
        let mut dst: *mut u8 = std::ptr::null_mut();
        let mut max_len: u32 = 0;
        buffer.Lock(&mut dst, Some(&mut max_len), None)?;
        let copy_res = copy_to_raw_buf_checked(pixels, dst, max_len as usize);
        buffer.Unlock()?;
        copy_res.map_err(|_| windows::core::Error::from(E_POINTER))?;
        buffer.SetCurrentLength(byte_len_u32)?;

        let sample: IMFSample = MFCreateSample()?;
        sample.AddBuffer(&buffer)?;
        sample.SetSampleTime(pts_100ns)?;
        sample.SetSampleDuration(dur_100ns)?;
        sink_writer.WriteSample(stream_idx, &sample)?;
        Ok(())
    }
}

fn write_audio_frame(
    sink_writer: &IMFSinkWriter,
    stream_idx: u32,
    stereo_i16: &[i16],
    pts_100ns: i64,
    dur_100ns: i64,
) -> WinResult<()> {
    unsafe {
        let byte_len = stereo_i16
            .len()
            .checked_mul(std::mem::size_of::<i16>())
            .ok_or_else(|| windows::core::Error::from(E_INVALIDARG))?;
        let byte_len_u32 =
            u32::try_from(byte_len).map_err(|_| windows::core::Error::from(E_INVALIDARG))?;
        let buffer: IMFMediaBuffer = MFCreateMemoryBuffer(byte_len_u32)?;
        let mut dst: *mut u8 = std::ptr::null_mut();
        let mut max_len: u32 = 0;
        buffer.Lock(&mut dst, Some(&mut max_len), None)?;
        let copy_res = if byte_len == 0 {
            if dst.is_null() {
                Err(crate::ffi::PointerError::Null)
            } else {
                Ok(0)
            }
        } else {
            slice_from_raw_parts_checked(stereo_i16.as_ptr() as *const u8, byte_len)
                .and_then(|src_bytes| copy_to_raw_buf_checked(src_bytes, dst, max_len as usize))
        };
        buffer.Unlock()?;
        copy_res.map_err(|_| windows::core::Error::from(E_POINTER))?;
        buffer.SetCurrentLength(byte_len_u32)?;

        let sample: IMFSample = MFCreateSample()?;
        sample.AddBuffer(&buffer)?;
        sample.SetSampleTime(pts_100ns)?;
        sample.SetSampleDuration(dur_100ns)?;
        sink_writer.WriteSample(stream_idx, &sample)?;
        Ok(())
    }
}

fn run_recording_session(
    shared: Arc<RecorderShared>,
    output_path: String,
    target_hwnd_raw: isize,
    fps: u32,
    ready_tx: mpsc::SyncSender<Result<(), String>>,
) -> Result<(), String> {
    let mut ready_tx = Some(ready_tx);

    // Drop order (reverse of declaration):
    // 1. AudioThreadsGuard -> signals stop and joins sys/mic threads
    // 2. GdiCaptureSurface -> restores old object, deletes DIB & mem_dc, releases screen_dc
    // 3. IMFSinkWriter     -> closes the open handle on the .mp4.tmp staging file
    // 4. StagingFileGuard  -> deletes .mp4.tmp if not committed via rename after Finalize()
    // 5. MediaFoundationGuard -> MFShutdown()
    // 6. ComGuard          -> CoUninitialize()
    // 7. RecordingFlagGuard -> resets shared.is_recording = false
    let _recording_flag_guard = RecordingFlagGuard::new(Arc::clone(&shared.is_recording));
    let _com_guard = ComGuard::new();

    let result = (|| -> Result<(), String> {
        let _mf_guard = MediaFoundationGuard::new()?;
        let staging_guard = StagingFileGuard::new(PathBuf::from(&output_path));

        let target_hwnd = HWND(target_hwnd_raw);
        let (width, height) = determine_capture_size(target_hwnd);
        let (sink_writer, video_stream, audio_stream) =
            create_sink_writer(staging_guard.staging_path(), width, height, fps)
                .map_err(|e| format!("Failed to create MP4 writer: {e}"))?;

        unsafe {
            // Allocate all GDI resources BEFORE spawning audio capture threads so
            // allocation failures never spawn or leak background threads.
            let gdi_surface = GdiCaptureSurface::new(width, height)?;

            // Startup readiness achieved: Media Foundation, SinkWriter, and DIBSection all succeeded.
            if let Some(tx) = ready_tx.take() {
                let _ = tx.send(Ok(()));
            }

            let sys_thread = spawn_system_audio_thread(Arc::clone(&shared));
            let mic_thread = spawn_mic_audio_thread(Arc::clone(&shared));
            let mut audio_workers =
                AudioWorkersGuard::new(Arc::clone(&shared), vec![sys_thread, mic_thread]);

            let frame_interval = Duration::from_nanos(1_000_000_000 / (fps as u64));
            let mut audio_scheduler = AudioFrameScheduler::new(RECORDER_SAMPLE_RATE, fps);
            let initial_audio_frames = (RECORDER_SAMPLE_RATE / fps).max(1) as usize;
            let max_audio_frames_per_tick = RECORDER_SAMPLE_RATE as usize;
            let frame_byte_len = (width as usize) * (height as usize) * 4;

            let mut clock = RecordingClock::new(fps);
            let mut sys_buf = Vec::with_capacity(initial_audio_frames * 2);
            let mut mic_buf = Vec::with_capacity(initial_audio_frames);
            let mut mixed_buf = Vec::with_capacity(initial_audio_frames * 2);
            let mut has_previous_window_frame = false;

            let session_start = Instant::now();
            let mut next_tick = session_start;

            while !shared.stop_requested.load(Ordering::Acquire) {
                let now = Instant::now();
                if now < next_tick {
                    thread::sleep(next_tick - now);
                }
                let tick_now = Instant::now();
                next_tick += frame_interval;
                if next_tick < tick_now {
                    next_tick = tick_now;
                }

                if shared.is_paused.load(Ordering::Acquire) {
                    clock.on_pause_tick();
                    lock_or_recover(&shared.sys_audio_queue).clear();
                    lock_or_recover(&shared.mic_audio_queue).clear();
                    continue;
                }

                // Capture frame (target window or primary screen)
                let is_window_mode = target_hwnd.0 != 0;
                let mut origin_x = 0i32;
                let mut origin_y = 0i32;
                let mut window_captured = false;

                if is_window_mode && IsWindow(target_hwnd).as_bool() {
                    let mut rc = RECT::default();
                    if GetWindowRect(target_hwnd, &mut rc).as_bool() {
                        origin_x = rc.left;
                        origin_y = rc.top;
                        if PrintWindow(
                            target_hwnd,
                            gdi_surface.mem_dc,
                            PRINT_WINDOW_FLAGS(PW_RENDERFULLCONTENT_FLAG),
                        )
                        .as_bool()
                        {
                            window_captured = true;
                        } else {
                            window_captured = BitBlt(
                                gdi_surface.mem_dc,
                                0,
                                0,
                                width as i32,
                                height as i32,
                                gdi_surface.screen_dc,
                                rc.left,
                                rc.top,
                                SRCCOPY | CAPTUREBLT,
                            )
                            .as_bool();
                        }
                    }
                }

                match select_capture_action(
                    is_window_mode,
                    window_captured,
                    has_previous_window_frame,
                ) {
                    WindowCaptureAction::CapturePrimaryDesktop => {
                        let _ = BitBlt(
                            gdi_surface.mem_dc,
                            0,
                            0,
                            width as i32,
                            height as i32,
                            gdi_surface.screen_dc,
                            0,
                            0,
                            SRCCOPY | CAPTUREBLT,
                        );
                        draw_cursor_on_dc(HDC(gdi_surface.mem_dc.0), 0, 0);
                    }
                    WindowCaptureAction::UseCapturedWindowFrame => {
                        has_previous_window_frame = true;
                        draw_cursor_on_dc(HDC(gdi_surface.mem_dc.0), origin_x, origin_y);
                    }
                    WindowCaptureAction::ReusePreviousFrame => {
                        // Reuse the last captured target window frame in mem_dc without
                        // falling back to desktop or drawing a cursor overlay.
                    }
                    WindowCaptureAction::EmitBlankBlackFrame => {
                        if !gdi_surface.bits_ptr.is_null() {
                            std::ptr::write_bytes(
                                gdi_surface.bits_ptr as *mut u8,
                                0,
                                frame_byte_len,
                            );
                        }
                    }
                }

                let (video_pts, frame_dur_100ns, active_elapsed_ms) =
                    clock.advance_video_frame(tick_now.saturating_duration_since(session_start));

                let Some(pixel_byte_len) = (width as usize)
                    .checked_mul(height as usize)
                    .and_then(|n| n.checked_mul(4))
                else {
                    return Err("Capture frame byte size overflow.".to_string());
                };
                let pixel_bytes = slice_from_raw_parts_checked(
                    gdi_surface.bits_ptr as *const u8,
                    pixel_byte_len,
                )
                .map_err(|e| format!("Invalid capture bitmap buffer: {e}"))?;
                write_video_frame(
                    &sink_writer,
                    video_stream,
                    pixel_bytes,
                    video_pts,
                    frame_dur_100ns,
                )
                .map_err(|e| format!("Video encode error: {e}"))?;
                shared
                    .elapsed_ms
                    .store(active_elapsed_ms, Ordering::Release);

                // Drain and mix matching audio slice aligned to active elapsed time
                let scheduled_audio_frames = audio_scheduler.next_tick_frames();
                let audio_frames_to_write = clock.audio_frames_for_tick(
                    RECORDER_SAMPLE_RATE,
                    scheduled_audio_frames,
                    max_audio_frames_per_tick,
                );

                sys_buf.clear();
                {
                    let mut q = lock_or_recover(&shared.sys_audio_queue);
                    let needed = audio_frames_to_write * 2;
                    let take = q.len().min(needed);
                    for _ in 0..take {
                        if let Some(s) = q.pop_front() {
                            sys_buf.push(s);
                        }
                    }
                }

                mic_buf.clear();
                {
                    let mut q = lock_or_recover(&shared.mic_audio_queue);
                    let take = q.len().min(audio_frames_to_write);
                    for _ in 0..take {
                        if let Some(s) = q.pop_front() {
                            mic_buf.push(s);
                        }
                    }
                }

                mix_audio_to_stereo_i16(
                    &sys_buf,
                    &mic_buf,
                    audio_frames_to_write,
                    shared.system_audio_enabled.load(Ordering::Acquire),
                    shared.mic_enabled.load(Ordering::Acquire),
                    &mut mixed_buf,
                );

                let (audio_pts, audio_dur_100ns) =
                    clock.next_audio_sample_timing(audio_frames_to_write, RECORDER_SAMPLE_RATE);

                write_audio_frame(
                    &sink_writer,
                    audio_stream,
                    &mixed_buf,
                    audio_pts,
                    audio_dur_100ns,
                )
                .map_err(|e| format!("Audio encode error: {e}"))?;
            }

            audio_workers.stop_and_join();
            drop(gdi_surface);
        }

        unsafe {
            sink_writer
                .Finalize()
                .map_err(|e| format!("Failed to finalize MP4 file: {e}"))?;
        }
        // Drop the sink writer before renaming so Windows releases the file handle on `.mp4.tmp`.
        drop(sink_writer);
        staging_guard.commit()?;
        Ok(())
    })();

    if let Err(ref err) = result {
        if let Some(tx) = ready_tx.take() {
            let _ = tx.send(Err(err.clone()));
        }
    }

    result
}

// ====================================================================
// C FFI EXPORTS FOR IslandOS.UI
// ====================================================================

#[no_mangle]
#[allow(clippy::not_unsafe_ptr_arg_deref)]
pub extern "C" fn islandos_recorder_start(
    output_path_utf8: *const c_char,
    target_hwnd: isize,
    fps: u32,
    mic_enabled: i32,
    sys_audio_enabled: i32,
    nc_enabled: i32,
) -> i32 {
    catch_unwind_ffi(-99, Some(set_last_error_str), || {
        clear_diagnostics();

        if output_path_utf8.is_null() {
            set_last_error("Output path is null.");
            return -1;
        }

        let output_path = match unsafe { CStr::from_ptr(output_path_utf8) }.to_str() {
            Ok(s) if !s.trim().is_empty() => s.trim().to_string(),
            _ => {
                set_last_error("Invalid UTF-8 output path.");
                return -2;
            }
        };

        let safe_fps = fps.clamp(15, 60);
        match RECORDER_MANAGER.start_session(
            mic_enabled != 0,
            sys_audio_enabled != 0,
            nc_enabled != 0,
            STARTUP_READY_TIMEOUT,
            move |worker_shared, ready_tx| {
                crate::tinyasr_bridge::clear_recording_caption_audio();
                thread::spawn(move || {
                    let flag_shared = Arc::clone(&worker_shared);
                    catch_unwind_ffi((), Some(set_last_error_str), || {
                        if let Err(err) = run_recording_session(
                            worker_shared,
                            output_path,
                            target_hwnd,
                            safe_fps,
                            ready_tx,
                        ) {
                            set_last_error(err);
                        }
                    });
                    flag_shared.is_recording.store(false, Ordering::Release);
                })
            },
        ) {
            Ok(()) => 0,
            Err(err) => err.ffi_code(),
        }
    })
}

#[no_mangle]
pub extern "C" fn islandos_recorder_set_captions(enabled: i32) -> i32 {
    catch_unwind_ffi(-1, Some(set_last_error_str), || {
        if RECORDER_MANAGER.set_captions(enabled != 0) {
            0
        } else {
            -1
        }
    })
}

#[no_mangle]
pub extern "C" fn islandos_recorder_stop() -> i32 {
    catch_unwind_ffi(-1, Some(set_last_error_str), || {
        RECORDER_MANAGER.stop_session();
        0
    })
}

#[no_mangle]
pub extern "C" fn islandos_recorder_set_paused(paused: i32) -> i32 {
    catch_unwind_ffi(-1, Some(set_last_error_str), || {
        if RECORDER_MANAGER.set_paused(paused != 0) {
            0
        } else {
            -1
        }
    })
}

#[no_mangle]
pub extern "C" fn islandos_recorder_set_mic(enabled: i32) -> i32 {
    catch_unwind_ffi(-1, Some(set_last_error_str), || {
        if RECORDER_MANAGER.set_mic(enabled != 0) {
            0
        } else {
            -1
        }
    })
}

#[no_mangle]
pub extern "C" fn islandos_recorder_set_system_audio(enabled: i32) -> i32 {
    catch_unwind_ffi(-1, Some(set_last_error_str), || {
        if RECORDER_MANAGER.set_system_audio(enabled != 0) {
            0
        } else {
            -1
        }
    })
}

#[no_mangle]
pub extern "C" fn islandos_recorder_set_noise_cancellation(enabled: i32) -> i32 {
    catch_unwind_ffi(-1, Some(set_last_error_str), || {
        if RECORDER_MANAGER.set_noise_cancellation(enabled != 0) {
            0
        } else {
            -1
        }
    })
}

#[no_mangle]
pub extern "C" fn islandos_recorder_get_elapsed_ms() -> u64 {
    catch_unwind_ffi(0, Some(set_last_error_str), || {
        RECORDER_MANAGER.elapsed_ms()
    })
}

#[no_mangle]
pub extern "C" fn islandos_recorder_is_recording() -> i32 {
    catch_unwind_ffi(0, Some(set_last_error_str), || {
        if RECORDER_MANAGER.is_recording() {
            1
        } else {
            0
        }
    })
}

#[no_mangle]
#[allow(clippy::not_unsafe_ptr_arg_deref)]
pub extern "C" fn islandos_recorder_get_last_error(buf: *mut u8, max_len: usize) -> usize {
    catch_unwind_ffi(0, None, || {
        let err = RECORDER_MANAGER.last_error();
        unsafe { copy_c_utf8_to_buf(&err, buf, max_len) }
    })
}

#[no_mangle]
#[allow(clippy::not_unsafe_ptr_arg_deref)]
pub extern "C" fn islandos_recorder_get_last_warning(buf: *mut u8, max_len: usize) -> usize {
    catch_unwind_ffi(0, None, || {
        let guard = lock_or_recover(&RECORDER_DIAGNOSTICS);
        unsafe { copy_c_utf8_to_buf(guard.warning(), buf, max_len) }
    })
}

/// Captures `duration_ms` (1000..=8000 ms) from the default WASAPI microphone,
/// runs it through the live RNNoise AudioDenoiser when `nc_enabled != 0`,
/// and writes a 48 kHz 16-bit mono WAV file to `output_wav_utf8` for instant playback testing.
#[no_mangle]
#[allow(clippy::not_unsafe_ptr_arg_deref)]
pub extern "C" fn islandos_recorder_test_mic(
    output_wav_utf8: *const c_char,
    duration_ms: u32,
    nc_enabled: i32,
) -> i32 {
    catch_unwind_ffi(-99, Some(set_last_error_str), || {
        clear_diagnostics();

        if output_wav_utf8.is_null() {
            set_last_error("Test WAV path is null.");
            return -1;
        }

        let output_path = match unsafe { CStr::from_ptr(output_wav_utf8) }.to_str() {
            Ok(s) if !s.trim().is_empty() => s.trim().to_string(),
            _ => {
                set_last_error("Invalid UTF-8 test WAV path.");
                return -2;
            }
        };

        let dur_ms = duration_ms.clamp(1000, 8000);
        let use_nc = nc_enabled != 0;
        set_mic_test_peak(0.0);
        reset_live_mic_level();

        let result = (|| -> Result<(), String> {
            let _com_guard = ComGuard::new();
            let capture_res = unsafe {
                let mic = open_default_mic_capture()?;
                let mut denoiser = AudioDenoiser::new();
                let mut scratch_mono = Vec::with_capacity(4096);
                let mut mono_48k = Vec::with_capacity(4096);
                let mut chunk_out = Vec::with_capacity(4096);
                let mut recorded =
                    Vec::with_capacity((RECORDER_SAMPLE_RATE as usize) * (dur_ms as usize) / 1000);
                let mut max_level = 0.0f32;
                let deadline = Instant::now() + Duration::from_millis(dur_ms as u64);

                while Instant::now() < deadline {
                    let mut packet_len = match mic.capture_client.GetNextPacketSize() {
                        Ok(len) => len,
                        Err(e) if e.code() == AUDCLNT_E_DEVICE_INVALIDATED => {
                            let _ = mic.audio_client.Stop();
                            return Err("Microphone device was disconnected during test.".to_string());
                        }
                        Err(e) => {
                            let _ = mic.audio_client.Stop();
                            return Err(format!("Microphone capture error: {e}"));
                        }
                    };
                    if packet_len == 0 {
                        thread::sleep(Duration::from_millis(5));
                        continue;
                    }

                    while packet_len > 0 && Instant::now() < deadline {
                        let mut data_ptr: *mut u8 = std::ptr::null_mut();
                        let mut num_frames: u32 = 0;
                        let mut buf_flags: u32 = 0;

                        if let Err(e) = mic
                            .capture_client
                            .GetBuffer(&mut data_ptr, &mut num_frames, &mut buf_flags, None, None)
                        {
                            if e.code() == AUDCLNT_E_DEVICE_INVALIDATED {
                                let _ = mic.audio_client.Stop();
                                return Err("Microphone device was disconnected during test.".to_string());
                            }
                            break;
                        }

                        let frame_count = num_frames as usize;
                        let silent = (buf_flags & (AUDCLNT_BUFFERFLAGS_SILENT.0 as u32)) != 0
                            || data_ptr.is_null();

                        chunk_out.clear();
                        if silent {
                            let out_48k_frames =
                                (((frame_count as u64) * (RECORDER_SAMPLE_RATE as u64))
                                    / (mic.sample_rate as u64))
                                    .max(1) as usize;
                            mono_48k.clear();
                            mono_48k.resize(out_48k_frames, 0.0);
                            denoiser.process_chunk(&mono_48k, use_nc, &mut chunk_out);
                        } else if let Some(byte_len) = frame_count.checked_mul(mic.block_align) {
                            if let Ok(raw) = slice_from_raw_parts_checked(data_ptr, byte_len) {
                                convert_and_resample_to_48k_mono(
                                    raw,
                                    frame_count,
                                    mic.channels,
                                    mic.sample_rate,
                                    mic.format,
                                    &mut scratch_mono,
                                    &mut mono_48k,
                                );
                                denoiser.process_chunk(&mono_48k, use_nc, &mut chunk_out);
                            }
                        }

                        if !chunk_out.is_empty() {
                            let lvl = update_live_mic_level(&chunk_out);
                            if lvl > max_level {
                                max_level = lvl;
                            }
                            recorded.extend_from_slice(&chunk_out);
                        }

                        let _ = mic.capture_client.ReleaseBuffer(num_frames);
                        packet_len = match mic.capture_client.GetNextPacketSize() {
                            Ok(next_len) => next_len,
                            Err(e) if e.code() == AUDCLNT_E_DEVICE_INVALIDATED => {
                                let _ = mic.audio_client.Stop();
                                return Err("Microphone device was disconnected during test.".to_string());
                            }
                            Err(e) => {
                                let _ = mic.audio_client.Stop();
                                return Err(format!("Microphone capture error: {e}"));
                            }
                        };
                    }
                }

                let _ = mic.audio_client.Stop();
                set_mic_test_peak(max_level);
                Ok::<Vec<f32>, String>(recorded)
            };

            reset_live_mic_level();

            let samples = capture_res?;
            let wav_bytes =
                crate::recorder_dsp::encode_mono_wav_16bit(&samples, RECORDER_SAMPLE_RATE);
            std::fs::write(&output_path, &wav_bytes)
                .map_err(|e| format!("Failed to write test WAV: {e}"))?;
            Ok(())
        })();

        match result {
            Ok(()) => 0,
            Err(err) => {
                set_last_error(err);
                -3
            }
        }
    })
}

#[no_mangle]
pub extern "C" fn islandos_get_live_mic_level() -> f32 {
    catch_unwind_ffi(0.0, Some(set_last_error_str), get_live_mic_level)
}

#[no_mangle]
pub extern "C" fn islandos_recorder_get_last_test_peak() -> f32 {
    catch_unwind_ffi(0.0, Some(set_last_error_str), get_mic_test_peak)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn non_fatal_warning_does_not_overwrite_fatal_error() {
        clear_diagnostics();
        set_last_error("Video encode error: fatal");
        set_last_warning("Mic warning: device invalidated");

        let mut err_buf = [0u8; 128];
        let err_len = islandos_recorder_get_last_error(err_buf.as_mut_ptr(), err_buf.len());
        let err_str = std::str::from_utf8(&err_buf[..err_len]).unwrap_or("");

        let mut warn_buf = [0u8; 128];
        let warn_len = islandos_recorder_get_last_warning(warn_buf.as_mut_ptr(), warn_buf.len());
        let warn_str = std::str::from_utf8(&warn_buf[..warn_len]).unwrap_or("");

        assert_eq!(err_str, "Video encode error: fatal");
        assert_eq!(warn_str, "Mic warning: device invalidated");

        clear_diagnostics();
        assert_eq!(
            islandos_recorder_get_last_error(err_buf.as_mut_ptr(), err_buf.len()),
            0
        );
        assert_eq!(
            islandos_recorder_get_last_warning(warn_buf.as_mut_ptr(), warn_buf.len()),
            0
        );
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    lazy_static::lazy_static! {
        static ref RECORDER_TEST_LOCK: Mutex<()> = Mutex::new(());
    }

    fn make_test_shared() -> Arc<RecorderShared> {
        Arc::new(RecorderShared {
            stop_requested: AtomicBool::new(false),
            is_recording: AtomicBool::new(true),
            is_paused: AtomicBool::new(false),
            mic_enabled: AtomicBool::new(false),
            system_audio_enabled: AtomicBool::new(false),
            noise_cancellation_enabled: AtomicBool::new(false),
            captions_enabled: AtomicBool::new(false),
            elapsed_ms: AtomicU64::new(0),
            sys_audio_queue: Mutex::new(VecDeque::new()),
            mic_audio_queue: Mutex::new(VecDeque::new()),
        })
    }

    #[test]
    fn stop_active_recorder_returns_timeout_error_when_worker_stalls() {
        let _test_guard = lock_or_recover(&RECORDER_TEST_LOCK);
        clear_last_error();

        let shared = make_test_shared();
        let (release_tx, release_rx) = mpsc::sync_channel::<()>(1);
        let (done_tx, done_rx) = mpsc::sync_channel::<()>(1);
        let worker_shared = Arc::clone(&shared);
        let worker = thread::spawn(move || {
            let _done_guard = SignalOnDrop::new(done_tx);
            // Simulate a stalled audio thread join or Media Foundation Finalize().
            let _ = release_rx.recv_timeout(Duration::from_secs(2));
            worker_shared.is_recording.store(false, Ordering::Release);
        });

        {
            let mut active = lock_or_recover(&ACTIVE_RECORDER);
            *active = Some(ActiveRecorder {
                shared: Arc::clone(&shared),
                worker: Some(worker),
                done_rx: Some(done_rx),
            });
        }

        let start = Instant::now();
        let rc = stop_active_recorder_with_timeout(Duration::from_millis(80));
        let elapsed = start.elapsed();
        let _ = release_tx.try_send(());

        assert_eq!(rc, STOP_TIMEOUT_ERROR_CODE);
        assert!(shared.stop_requested.load(Ordering::Acquire));
        assert!(!shared.is_recording.load(Ordering::Acquire));
        assert!(
            elapsed < Duration::from_millis(500),
            "Expected stop to return near timeout bound, took {elapsed:?}"
        );
        let last_err = lock_or_recover(&LAST_ERROR).clone();
        assert!(
            last_err.to_lowercase().contains("timed out"),
            "Expected timeout error message, got: {last_err}"
        );
    }

    #[test]
    fn islandos_recorder_stop_succeeds_promptly_when_worker_exits() {
        let _test_guard = lock_or_recover(&RECORDER_TEST_LOCK);
        clear_last_error();

        let shared = make_test_shared();
        let (done_tx, done_rx) = mpsc::sync_channel::<()>(1);
        let worker_shared = Arc::clone(&shared);
        let worker = thread::spawn(move || {
            let _done_guard = SignalOnDrop::new(done_tx);
            while !worker_shared.stop_requested.load(Ordering::Acquire) {
                thread::sleep(Duration::from_millis(5));
            }
            worker_shared.is_recording.store(false, Ordering::Release);
        });

        {
            let mut active = lock_or_recover(&ACTIVE_RECORDER);
            *active = Some(ActiveRecorder {
                shared: Arc::clone(&shared),
                worker: Some(worker),
                done_rx: Some(done_rx),
            });
        }

        let start = Instant::now();
        let rc = islandos_recorder_stop();
        assert_eq!(rc, 0);
        assert!(start.elapsed() < Duration::from_millis(500));
        assert!(!shared.is_recording.load(Ordering::Acquire));
        assert!(lock_or_recover(&LAST_ERROR).is_empty());
    }
}
