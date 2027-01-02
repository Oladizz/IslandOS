use std::ffi::{c_char, CStr};
use std::os::windows::ffi::OsStrExt;
use std::path::{Path, PathBuf};
use std::sync::atomic::Ordering;
use std::sync::{mpsc, Arc, Mutex};
use std::thread::{self, JoinHandle};
use std::time::{Duration, Instant};

use windows::core::{ComInterface, PCWSTR, Result as WinResult};
use windows::Foundation::TypedEventHandler;
use windows::Graphics::Capture::{
    Direct3D11CaptureFramePool, GraphicsCaptureItem, GraphicsCaptureSession,
};
use windows::Graphics::DirectX::Direct3D11::IDirect3DDevice;
use windows::Graphics::DirectX::DirectXPixelFormat;
use windows::Graphics::SizeInt32;
use windows::Win32::Foundation::{
    E_INVALIDARG, E_POINTER, HANDLE, HWND, POINT, RECT, WAIT_OBJECT_0,
};
use windows::Win32::Graphics::Direct3D::{
    D3D_DRIVER_TYPE_HARDWARE, D3D_DRIVER_TYPE_WARP, D3D_FEATURE_LEVEL_10_0,
    D3D_FEATURE_LEVEL_10_1, D3D_FEATURE_LEVEL_11_0, D3D_FEATURE_LEVEL_11_1,
};
use windows::Win32::Graphics::Direct3D11::{
    D3D11CreateDevice, ID3D11Device, ID3D11DeviceContext, ID3D11Multithread, ID3D11RenderTargetView,
    ID3D11Texture2D, D3D11_BIND_RENDER_TARGET, D3D11_BIND_SHADER_RESOURCE, D3D11_BOX,
    D3D11_CPU_ACCESS_READ, D3D11_CREATE_DEVICE_BGRA_SUPPORT, D3D11_CREATE_DEVICE_FLAG,
    D3D11_CREATE_DEVICE_VIDEO_SUPPORT, D3D11_MAPPED_SUBRESOURCE, D3D11_MAP_READ, D3D11_SDK_VERSION,
    D3D11_TEXTURE2D_DESC, D3D11_USAGE_DEFAULT, D3D11_USAGE_STAGING,
};
use windows::Win32::Graphics::Dxgi::Common::{DXGI_FORMAT_B8G8R8A8_UNORM, DXGI_SAMPLE_DESC};
use windows::Win32::Graphics::Dxgi::{
    IDXGIDevice, DXGI_ERROR_DEVICE_REMOVED, DXGI_ERROR_DEVICE_RESET,
};
use windows::Win32::Graphics::Gdi::{MonitorFromPoint, HMONITOR, MONITOR_DEFAULTTOPRIMARY};
use windows::Win32::Media::Audio::{
    eCapture, eCommunications, eConsole, eRender, IAudioCaptureClient, IAudioClient, IMMDevice,
    IMMDeviceCollection, IMMDeviceEnumerator, MMDeviceEnumerator, AUDCLNT_BUFFERFLAGS_SILENT,
    AUDCLNT_E_DEVICE_INVALIDATED, AUDCLNT_SHAREMODE_SHARED, AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM,
    AUDCLNT_STREAMFLAGS_EVENTCALLBACK, AUDCLNT_STREAMFLAGS_LOOPBACK,
    AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY, DEVICE_STATE_ACTIVE, WAVEFORMATEX, WAVE_FORMAT_PCM,
};
use windows::Win32::Media::MediaFoundation::{
    IMF2DBuffer, IMFAttributes, IMFDXGIDeviceManager, IMFMediaBuffer, IMFMediaType, IMFSample,
    IMFSinkWriter, MFAudioFormat_AAC, MFAudioFormat_PCM, MFCreateAttributes,
    MFCreateDXGIDeviceManager, MFCreateDXGISurfaceBuffer, MFCreateMediaType, MFCreateMemoryBuffer,
    MFCreateSample, MFCreateSinkWriterFromURL, MFMediaType_Audio, MFMediaType_Video, MFShutdown,
    MFStartup, MFTranscodeContainerType_MPEG4, MFVideoFormat_ARGB32, MFVideoFormat_H264,
    MFVideoFormat_RGB32, MFVideoInterlace_Progressive, MFSTARTUP_NOSOCKET,
    MF_MT_AUDIO_AVG_BYTES_PER_SECOND, MF_MT_AUDIO_BITS_PER_SAMPLE, MF_MT_AUDIO_BLOCK_ALIGNMENT,
    MF_MT_AUDIO_NUM_CHANNELS, MF_MT_AUDIO_SAMPLES_PER_SECOND, MF_MT_AVG_BITRATE,
    MF_MT_DEFAULT_STRIDE, MF_MT_FRAME_RATE, MF_MT_FRAME_SIZE, MF_MT_INTERLACE_MODE,
    MF_MT_MAJOR_TYPE, MF_MT_PIXEL_ASPECT_RATIO, MF_MT_SUBTYPE,
    MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS, MF_SINK_WRITER_D3D_MANAGER,
    MF_TRANSCODE_CONTAINERTYPE, MF_VERSION,
};
use windows::Win32::System::Com::{
    CoCreateInstance, CoInitializeEx, CoTaskMemFree, CoUninitialize, CLSCTX_ALL,
    COINIT_MULTITHREADED,
};
use windows::Win32::System::Threading::{WaitForMultipleObjects, WaitForSingleObject};
use windows::Win32::System::WinRT::Direct3D11::{
    CreateDirect3D11DeviceFromDXGIDevice, IDirect3DDxgiInterfaceAccess,
};
use windows::Win32::System::WinRT::Graphics::Capture::IGraphicsCaptureItemInterop;
use windows::Win32::System::WinRT::{RoInitialize, RoUninitialize, RO_INIT_MULTITHREADED};
use windows::Win32::UI::WindowsAndMessaging::{
    GetSystemMetrics, GetWindowRect, IsWindow, SM_CXSCREEN, SM_CYSCREEN,
};

use crate::ffi::{
    catch_unwind_ffi, copy_c_utf8_to_buf, copy_to_raw_buf_checked, lock_or_recover,
    slice_from_raw_parts_checked,
};
pub(crate) use crate::recorder_core::{
    get_last_mic_diagnostic, get_preferred_mic_device_id, reset_live_mic_level,
    set_last_mic_diagnostic, set_preferred_mic_device_id, update_live_mic_level,
};
use crate::recorder_core::{
    get_live_mic_level, get_mic_test_peak, set_mic_test_peak, AudioFrameScheduler,
    AudioWorkersGuard, RecorderManager, RecorderShared, WinEvent, MAX_AUDIO_QUEUE_SAMPLES,
};
use crate::recorder_dsp::{
    convert_and_resample_to_48k_mono, even_dimension, mix_audio_to_stereo_i16, pack_u64_attr,
    AudioDenoiser, MicSampleFormat, RecorderDiagnostics, RecordingClock, RECORDER_CHANNELS,
    RECORDER_SAMPLE_RATE,
};
use crate::recorder_lifecycle::{RecordingFlagGuard, StagingFileGuard};

const WAVE_FORMAT_IEEE_FLOAT_TAG: u16 = 0x0003;
const WAVE_FORMAT_EXTENSIBLE_TAG: u16 = 0xFFFE;
const STARTUP_READY_TIMEOUT: Duration = Duration::from_secs(5);
const WASAPI_RECONNECT_INITIAL_MS: u64 = 100;
const WASAPI_RECONNECT_MAX_MS: u64 = 2_000;
const WGC_ENCODE_RING_LEN: usize = 3;
const WGC_INITIAL_FRAME_WAIT_MS: u32 = 250;
const CLEAR_BLACK_RGBA: [f32; 4] = [0.0, 0.0, 0.0, 1.0];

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

/// RAII guard for WinRT multithreaded apartment initialization (also initializes COM MTA).
struct WinRtGuard {
    initialized: bool,
}

impl WinRtGuard {
    fn new() -> Self {
        let ok = unsafe { RoInitialize(RO_INIT_MULTITHREADED).is_ok() };
        Self { initialized: ok }
    }
}

impl Drop for WinRtGuard {
    fn drop(&mut self) {
        if self.initialized {
            unsafe {
                RoUninitialize();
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

fn is_device_removed_error(err: &windows::core::Error) -> bool {
    err.code() == DXGI_ERROR_DEVICE_REMOVED || err.code() == DXGI_ERROR_DEVICE_RESET
}

unsafe fn create_d3d11_device() -> WinResult<(ID3D11Device, ID3D11DeviceContext, IDirect3DDevice)> {
    let feature_levels = [
        D3D_FEATURE_LEVEL_11_1,
        D3D_FEATURE_LEVEL_11_0,
        D3D_FEATURE_LEVEL_10_1,
        D3D_FEATURE_LEVEL_10_0,
    ];

    let attempts = [
        (
            D3D_DRIVER_TYPE_HARDWARE,
            D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_VIDEO_SUPPORT,
        ),
        (D3D_DRIVER_TYPE_HARDWARE, D3D11_CREATE_DEVICE_BGRA_SUPPORT),
        (D3D_DRIVER_TYPE_WARP, D3D11_CREATE_DEVICE_BGRA_SUPPORT),
    ];

    let mut last_err: Option<windows::core::Error> = None;
    let mut created: Option<(ID3D11Device, ID3D11DeviceContext)> = None;

    for (driver_type, flags) in attempts {
        let mut device: Option<ID3D11Device> = None;
        let mut context: Option<ID3D11DeviceContext> = None;
        match D3D11CreateDevice(
            None,
            driver_type,
            None,
            D3D11_CREATE_DEVICE_FLAG(flags.0),
            Some(&feature_levels),
            D3D11_SDK_VERSION,
            Some(&mut device),
            None,
            Some(&mut context),
        ) {
            Ok(()) => {
                if let (Some(d), Some(c)) = (device, context) {
                    created = Some((d, c));
                    break;
                }
            }
            Err(e) => {
                last_err = Some(e);
            }
        }
    }

    let (device, context) = match created {
        Some(pair) => pair,
        None => {
            return Err(last_err.unwrap_or_else(|| windows::core::Error::from(E_POINTER)));
        }
    };

    if let Ok(mt) = device.cast::<ID3D11Multithread>() {
        let _ = mt.SetMultithreadProtected(true);
    }

    let dxgi_device: IDXGIDevice = device.cast()?;
    let inspectable = CreateDirect3D11DeviceFromDXGIDevice(&dxgi_device)?;
    let winrt_device: IDirect3DDevice = inspectable.cast()?;
    Ok((device, context, winrt_device))
}

unsafe fn create_gpu_encode_texture(
    device: &ID3D11Device,
    width: u32,
    height: u32,
) -> WinResult<(ID3D11Texture2D, Option<ID3D11RenderTargetView>)> {
    let desc = D3D11_TEXTURE2D_DESC {
        Width: width,
        Height: height,
        MipLevels: 1,
        ArraySize: 1,
        Format: DXGI_FORMAT_B8G8R8A8_UNORM,
        SampleDesc: DXGI_SAMPLE_DESC {
            Count: 1,
            Quality: 0,
        },
        Usage: D3D11_USAGE_DEFAULT,
        BindFlags: D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET,
        CPUAccessFlags: Default::default(),
        MiscFlags: Default::default(),
    };

    let mut tex: Option<ID3D11Texture2D> = None;
    device.CreateTexture2D(&desc, None, Some(&mut tex))?;
    let tex = tex.ok_or_else(|| windows::core::Error::from(E_POINTER))?;

    let mut rtv: Option<ID3D11RenderTargetView> = None;
    let _ = device.CreateRenderTargetView(&tex, None, Some(&mut rtv));
    Ok((tex, rtv))
}

unsafe fn create_cpu_staging_texture(
    device: &ID3D11Device,
    width: u32,
    height: u32,
) -> WinResult<ID3D11Texture2D> {
    let desc = D3D11_TEXTURE2D_DESC {
        Width: width,
        Height: height,
        MipLevels: 1,
        ArraySize: 1,
        Format: DXGI_FORMAT_B8G8R8A8_UNORM,
        SampleDesc: DXGI_SAMPLE_DESC {
            Count: 1,
            Quality: 0,
        },
        Usage: D3D11_USAGE_STAGING,
        BindFlags: Default::default(),
        CPUAccessFlags: D3D11_CPU_ACCESS_READ,
        MiscFlags: Default::default(),
    };
    let mut tex: Option<ID3D11Texture2D> = None;
    device.CreateTexture2D(&desc, None, Some(&mut tex))?;
    tex.ok_or_else(|| windows::core::Error::from(E_POINTER))
}

unsafe fn create_capture_item(target_hwnd: HWND) -> WinResult<GraphicsCaptureItem> {
    let interop = windows::core::factory::<GraphicsCaptureItem, IGraphicsCaptureItemInterop>()?;
    if target_hwnd.0 != 0 && IsWindow(target_hwnd).as_bool() {
        interop.CreateForWindow(target_hwnd)
    } else {
        let hmonitor: HMONITOR =
            MonitorFromPoint(POINT { x: 0, y: 0 }, MONITOR_DEFAULTTOPRIMARY);
        interop.CreateForMonitor(hmonitor)
    }
}

/// GPU-native Windows Graphics Capture session targeting either a monitor or single HWND.
/// Copies captured frames GPU-to-GPU into a ring of `ID3D11Texture2D` surfaces sized to
/// the SinkWriter dimensions, recovering cleanly from window resize and device removal.
struct WgcCapturer {
    target_hwnd: HWND,
    encode_width: u32,
    encode_height: u32,
    d3d_device: ID3D11Device,
    d3d_context: ID3D11DeviceContext,
    winrt_device: IDirect3DDevice,
    _item: GraphicsCaptureItem,
    frame_pool: Direct3D11CaptureFramePool,
    session: GraphicsCaptureSession,
    pool_size: SizeInt32,
    encode_textures: Vec<(ID3D11Texture2D, Option<ID3D11RenderTargetView>)>,
    current_tex_idx: usize,
    has_frame: bool,
    frame_arrived_event: Arc<WinEvent>,
}

impl WgcCapturer {
    unsafe fn new(target_hwnd: HWND) -> Result<Self, String> {
        let (d3d_device, d3d_context, winrt_device) =
            create_d3d11_device().map_err(|e| format!("Failed to create D3D11 device: {e}"))?;

        let item = create_capture_item(target_hwnd)
            .map_err(|e| format!("Failed to create Windows Graphics Capture item: {e}"))?;
        let item_size = item
            .Size()
            .map_err(|e| format!("Failed to query capture item size: {e}"))?;

        let (encode_width, encode_height) = if item_size.Width >= 64 && item_size.Height >= 64 {
            (even_dimension(item_size.Width), even_dimension(item_size.Height))
        } else {
            determine_capture_size(target_hwnd)
        };

        let pool_size = SizeInt32 {
            Width: item_size.Width.max(1),
            Height: item_size.Height.max(1),
        };

        let frame_arrived_event = Arc::new(
            WinEvent::new(false)
                .map_err(|e| format!("Failed to create WGC frame arrival event: {e}"))?,
        );

        let (frame_pool, session) =
            Self::build_pool_and_session(&winrt_device, &item, pool_size, &frame_arrived_event)?;

        let mut encode_textures = Vec::with_capacity(WGC_ENCODE_RING_LEN);
        for _ in 0..WGC_ENCODE_RING_LEN {
            let pair = create_gpu_encode_texture(&d3d_device, encode_width, encode_height)
                .map_err(|e| format!("Failed to allocate GPU encode texture: {e}"))?;
            if let Some(ref rtv) = pair.1 {
                d3d_context.ClearRenderTargetView(rtv, CLEAR_BLACK_RGBA.as_ptr());
            }
            encode_textures.push(pair);
        }

        session
            .StartCapture()
            .map_err(|e| format!("Failed to start Windows Graphics Capture session: {e}"))?;

        Ok(Self {
            target_hwnd,
            encode_width,
            encode_height,
            d3d_device,
            d3d_context,
            winrt_device,
            _item: item,
            frame_pool,
            session,
            pool_size,
            encode_textures,
            current_tex_idx: 0,
            has_frame: false,
            frame_arrived_event,
        })
    }

    unsafe fn build_pool_and_session(
        winrt_device: &IDirect3DDevice,
        item: &GraphicsCaptureItem,
        pool_size: SizeInt32,
        frame_arrived_event: &Arc<WinEvent>,
    ) -> Result<(Direct3D11CaptureFramePool, GraphicsCaptureSession), String> {
        let frame_pool = Direct3D11CaptureFramePool::CreateFreeThreaded(
            winrt_device,
            DirectXPixelFormat::B8G8R8A8UIntNormalized,
            2,
            pool_size,
        )
        .map_err(|e| format!("Failed to create Direct3D11CaptureFramePool: {e}"))?;

        let ev_clone = Arc::clone(frame_arrived_event);
        let handler = TypedEventHandler::<
            Direct3D11CaptureFramePool,
            windows::core::IInspectable,
        >::new(move |_, _| {
            ev_clone.set();
            Ok(())
        });
        let _ = frame_pool.FrameArrived(&handler);

        let session = frame_pool
            .CreateCaptureSession(item)
            .map_err(|e| format!("Failed to create GraphicsCaptureSession: {e}"))?;

        // Disable the yellow capture border on Windows 11 when supported.
        let _ = session.SetIsBorderRequired(false);
        // Capture hardware cursor natively on the GPU.
        let _ = session.SetIsCursorCaptureEnabled(true);

        Ok((frame_pool, session))
    }

    fn dimensions(&self) -> (u32, u32) {
        (self.encode_width, self.encode_height)
    }

    fn device(&self) -> &ID3D11Device {
        &self.d3d_device
    }

    fn context(&self) -> &ID3D11DeviceContext {
        &self.d3d_context
    }

    fn current_texture(&self) -> &ID3D11Texture2D {
        &self.encode_textures[self.current_tex_idx].0
    }

    unsafe fn wait_for_initial_frame(&self, timeout_ms: u32) {
        let _ = WaitForSingleObject(self.frame_arrived_event.handle(), timeout_ms);
    }

    unsafe fn poll_and_copy_latest_frame(&mut self) -> WinResult<bool> {
        // Check for device removal before touching the frame pool.
        let reason = self.d3d_device.GetDeviceRemovedReason();
        if reason.is_err() {
            return Err(windows::core::Error::from(DXGI_ERROR_DEVICE_REMOVED));
        }

        // Drain queued frames so we always encode the freshest GPU surface.
        let mut latest_frame = None;
        while let Ok(frame) = self.frame_pool.TryGetNextFrame() {
            latest_frame = Some(frame);
        }

        let Some(frame) = latest_frame else {
            return Ok(self.has_frame);
        };

        let content_size = frame.ContentSize()?;
        let surface = frame.Surface()?;
        let access: IDirect3DDxgiInterfaceAccess = surface.cast()?;
        let src_tex: ID3D11Texture2D = access.GetInterface()?;

        let mut src_desc = D3D11_TEXTURE2D_DESC::default();
        src_tex.GetDesc(&mut src_desc);

        let copy_w = src_desc
            .Width
            .min(content_size.Width.max(0) as u32)
            .min(self.encode_width);
        let copy_h = src_desc
            .Height
            .min(content_size.Height.max(0) as u32)
            .min(self.encode_height);

        if copy_w > 0 && copy_h > 0 {
            self.current_tex_idx = (self.current_tex_idx + 1) % self.encode_textures.len();
            let (ref dst_tex, ref dst_rtv) = self.encode_textures[self.current_tex_idx];
            if copy_w < self.encode_width || copy_h < self.encode_height {
                if let Some(ref rtv) = dst_rtv {
                    self.d3d_context
                        .ClearRenderTargetView(rtv, CLEAR_BLACK_RGBA.as_ptr());
                }
            }
            let src_box = D3D11_BOX {
                left: 0,
                top: 0,
                front: 0,
                right: copy_w,
                bottom: copy_h,
                back: 1,
            };
            self.d3d_context.CopySubresourceRegion(
                dst_tex,
                0,
                0,
                0,
                0,
                &src_tex,
                0,
                Some(&src_box),
            );
            self.has_frame = true;
        }

        // Release the WGC frame back to the pool before potentially recreating the pool.
        drop(src_tex);
        drop(access);
        drop(surface);
        drop(frame);

        if content_size.Width > 0
            && content_size.Height > 0
            && (content_size.Width != self.pool_size.Width
                || content_size.Height != self.pool_size.Height)
        {
            self.frame_pool.Recreate(
                &self.winrt_device,
                DirectXPixelFormat::B8G8R8A8UIntNormalized,
                2,
                content_size,
            )?;
            self.pool_size = content_size;
        }

        Ok(self.has_frame)
    }

    unsafe fn recover_device(
        &mut self,
        dxgi_manager: Option<(&IMFDXGIDeviceManager, u32)>,
    ) -> Result<(), String> {
        let _ = self.session.Close();
        let _ = self.frame_pool.Close();

        let (d3d_device, d3d_context, winrt_device) =
            create_d3d11_device().map_err(|e| format!("Failed to recreate D3D11 device: {e}"))?;

        if let Some((mgr, reset_token)) = dxgi_manager {
            mgr.ResetDevice(&d3d_device, reset_token)
                .map_err(|e| format!("Failed to reset IMFDXGIDeviceManager: {e}"))?;
        }

        let item = create_capture_item(self.target_hwnd)
            .map_err(|e| format!("Failed to recreate capture item: {e}"))?;
        let item_size = item
            .Size()
            .unwrap_or(SizeInt32 {
                Width: self.encode_width as i32,
                Height: self.encode_height as i32,
            });
        let pool_size = SizeInt32 {
            Width: item_size.Width.max(1),
            Height: item_size.Height.max(1),
        };

        let (frame_pool, session) = Self::build_pool_and_session(
            &winrt_device,
            &item,
            pool_size,
            &self.frame_arrived_event,
        )?;

        let mut encode_textures = Vec::with_capacity(WGC_ENCODE_RING_LEN);
        for _ in 0..WGC_ENCODE_RING_LEN {
            let pair =
                create_gpu_encode_texture(&d3d_device, self.encode_width, self.encode_height)
                    .map_err(|e| format!("Failed to recreate GPU encode texture: {e}"))?;
            if let Some(ref rtv) = pair.1 {
                d3d_context.ClearRenderTargetView(rtv, CLEAR_BLACK_RGBA.as_ptr());
            }
            encode_textures.push(pair);
        }

        session
            .StartCapture()
            .map_err(|e| format!("Failed to restart WGC session after device reset: {e}"))?;

        self.d3d_device = d3d_device;
        self.d3d_context = d3d_context;
        self.winrt_device = winrt_device;
        self._item = item;
        self.frame_pool = frame_pool;
        self.session = session;
        self.pool_size = pool_size;
        self.encode_textures = encode_textures;
        self.current_tex_idx = 0;
        self.has_frame = false;

        Ok(())
    }
}

impl Drop for WgcCapturer {
    fn drop(&mut self) {
        let _ = self.session.Close();
        let _ = self.frame_pool.Close();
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
    if shared.stop_requested.load(Ordering::Acquire) {
        return;
    }
    if let Some(stop_handle) = shared.stop_event_handle() {
        let ms = u32::try_from(total.as_millis()).unwrap_or(u32::MAX - 1);
        unsafe {
            let _ = WaitForSingleObject(stop_handle, ms);
        }
    } else {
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
}

/// Waits on both the manual-reset stop event and the WASAPI audio buffer event.
/// Returns `true` if stop was requested, `false` if audio data (or device invalidation) arrived.
unsafe fn wait_for_audio_or_stop(shared: &RecorderShared, audio_event: HANDLE) -> bool {
    if shared.stop_requested.load(Ordering::Acquire) {
        return true;
    }
    if let Some(stop_handle) = shared.stop_event_handle() {
        let handles = [stop_handle, audio_event];
        let wait_res = WaitForMultipleObjects(&handles, false, 10);
        wait_res == WAIT_OBJECT_0 || shared.stop_requested.load(Ordering::Acquire)
    } else {
        let _ = WaitForSingleObject(audio_event, 10);
        shared.stop_requested.load(Ordering::Acquire)
    }
}

fn is_wasapi_reconnect_error(err: &windows::core::Error) -> bool {
    err.code() == AUDCLNT_E_DEVICE_INVALIDATED || err.code().is_err()
}

struct OpenedSystemAudioCapture {
    // Drop order matters: capture_client & audio_client must drop before sample_ready_event closes.
    capture_client: IAudioCaptureClient,
    audio_client: IAudioClient,
    sample_ready_event: WinEvent,
}

unsafe fn open_default_system_audio_capture() -> WinResult<OpenedSystemAudioCapture> {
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
        | AUDCLNT_STREAMFLAGS_EVENTCALLBACK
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

    let sample_ready_event = WinEvent::new(false)?;
    audio_client.SetEventHandle(sample_ready_event.handle())?;

    let capture_client: IAudioCaptureClient = audio_client.GetService()?;
    audio_client.Start()?;
    Ok(OpenedSystemAudioCapture {
        capture_client,
        audio_client,
        sample_ready_event,
    })
}

fn run_system_audio_loop(shared: &RecorderShared) -> WinResult<()> {
    unsafe {
        let mut backoff_ms = WASAPI_RECONNECT_INITIAL_MS;

        while !shared.stop_requested.load(Ordering::Acquire) {
            let sys = match open_default_system_audio_capture() {
                Ok(opened) => opened,
                Err(_) => {
                    sleep_interruptible(shared, Duration::from_millis(backoff_ms));
                    backoff_ms = (backoff_ms * 2).min(WASAPI_RECONNECT_MAX_MS);
                    continue;
                }
            };

            let mut needs_reconnect = false;

            while !shared.stop_requested.load(Ordering::Acquire) {
                let mut packet_len = match sys.capture_client.GetNextPacketSize() {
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
                    if wait_for_audio_or_stop(shared, sys.sample_ready_event.handle()) {
                        break;
                    }
                    continue;
                }

                backoff_ms = WASAPI_RECONNECT_INITIAL_MS;

                while packet_len > 0 && !shared.stop_requested.load(Ordering::Acquire) {
                    let mut data_ptr: *mut u8 = std::ptr::null_mut();
                    let mut num_frames: u32 = 0;
                    let mut buf_flags: u32 = 0;

                    if let Err(e) = sys.capture_client.GetBuffer(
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
                        let _ = sys.capture_client.ReleaseBuffer(num_frames);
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

                    let _ = sys.capture_client.ReleaseBuffer(num_frames);

                    match sys.capture_client.GetNextPacketSize() {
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

            let _ = sys.audio_client.Stop();

            if needs_reconnect && !shared.stop_requested.load(Ordering::Acquire) {
                sleep_interruptible(shared, Duration::from_millis(backoff_ms));
                backoff_ms = (backoff_ms * 2).min(WASAPI_RECONNECT_MAX_MS);
            }
        }

        Ok(())
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum MicOpenMode {
    AutoPcmPoll,
    NativePoll,
    AutoPcmEvent,
    NativeEvent,
}

pub(crate) struct OpenedMicCapture {
    // Drop order matters: capture_client & audio_client must drop before sample_ready_event closes.
    pub(crate) capture_client: IAudioCaptureClient,
    pub(crate) audio_client: IAudioClient,
    pub(crate) sample_ready_event: WinEvent,
    pub(crate) channels: usize,
    pub(crate) sample_rate: u32,
    pub(crate) block_align: usize,
    pub(crate) format: MicSampleFormat,
    pub(crate) mode: MicOpenMode,
    pub(crate) mode_label: String,
    pub(crate) device_id: String,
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

unsafe fn get_device_id_string(device: &IMMDevice) -> String {
    match device.GetId() {
        Ok(pwstr) => {
            let id = pwstr.to_string().unwrap_or_default();
            if !pwstr.0.is_null() {
                CoTaskMemFree(Some(pwstr.0 as *const core::ffi::c_void));
            }
            id
        }
        Err(_) => String::new(),
    }
}

unsafe fn try_open_mic_device_with_mode(
    device: &IMMDevice,
    device_id: &str,
    mode: MicOpenMode,
) -> Result<OpenedMicCapture, String> {
    let audio_client: IAudioClient = device
        .Activate(CLSCTX_ALL, None)
        .map_err(|e| format!("Mic activation error: {e}"))?;

    match mode {
        MicOpenMode::AutoPcmPoll | MicOpenMode::AutoPcmEvent => {
            let use_event = matches!(mode, MicOpenMode::AutoPcmEvent);
            let pcm_fmt = WAVEFORMATEX {
                wFormatTag: WAVE_FORMAT_PCM as u16,
                nChannels: 1,
                nSamplesPerSec: RECORDER_SAMPLE_RATE,
                nAvgBytesPerSec: RECORDER_SAMPLE_RATE * 2,
                nBlockAlign: 2,
                wBitsPerSample: 16,
                cbSize: 0,
            };
            let mut flags =
                AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
            if use_event {
                flags |= AUDCLNT_STREAMFLAGS_EVENTCALLBACK;
            }

            audio_client
                .Initialize(AUDCLNT_SHAREMODE_SHARED, flags, 1_000_000, 0, &pcm_fmt, None)
                .map_err(|e| format!("Mic AutoPCM init error: {e}"))?;

            let sample_ready_event = WinEvent::new(false)
                .map_err(|e| format!("Mic event creation error: {e}"))?;
            if use_event {
                audio_client
                    .SetEventHandle(sample_ready_event.handle())
                    .map_err(|e| format!("Mic SetEventHandle error: {e}"))?;
            }

            let capture_client: IAudioCaptureClient = audio_client
                .GetService()
                .map_err(|e| format!("Mic capture service error: {e}"))?;
            audio_client
                .Start()
                .map_err(|e| format!("Mic start error: {e}"))?;

            let mode_label = if use_event {
                "AutoPCM-Event 48k mono".to_string()
            } else {
                "AutoPCM 48k mono".to_string()
            };

            Ok(OpenedMicCapture {
                capture_client,
                audio_client,
                sample_ready_event,
                channels: 1,
                sample_rate: RECORDER_SAMPLE_RATE,
                block_align: 2,
                format: MicSampleFormat::Int16,
                mode,
                mode_label,
                device_id: device_id.to_string(),
            })
        }
        MicOpenMode::NativePoll | MicOpenMode::NativeEvent => {
            let use_event = matches!(mode, MicOpenMode::NativeEvent);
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
            let flags = if use_event {
                AUDCLNT_STREAMFLAGS_EVENTCALLBACK
            } else {
                0
            };

            let init_res =
                audio_client.Initialize(AUDCLNT_SHAREMODE_SHARED, flags, 1_000_000, 0, mix_ptr, None);
            CoTaskMemFree(Some(mix_ptr as *const core::ffi::c_void));
            init_res.map_err(|e| format!("Mic native init error: {e}"))?;

            let sample_ready_event = WinEvent::new(false)
                .map_err(|e| format!("Mic event creation error: {e}"))?;
            if use_event {
                audio_client
                    .SetEventHandle(sample_ready_event.handle())
                    .map_err(|e| format!("Mic SetEventHandle error: {e}"))?;
            }

            let capture_client: IAudioCaptureClient = audio_client
                .GetService()
                .map_err(|e| format!("Mic capture service error: {e}"))?;
            audio_client
                .Start()
                .map_err(|e| format!("Mic start error: {e}"))?;

            let prefix = if use_event { "Native-Event" } else { "Native" };
            let mode_label = format!("{prefix} {sample_rate}Hz {channels}ch {format:?}");

            Ok(OpenedMicCapture {
                capture_client,
                audio_client,
                sample_ready_event,
                channels,
                sample_rate,
                block_align,
                format,
                mode,
                mode_label,
                device_id: device_id.to_string(),
            })
        }
    }
}

unsafe fn try_open_mic_device(
    device: &IMMDevice,
    device_id: &str,
    preferred_order: &[MicOpenMode],
) -> Result<OpenedMicCapture, String> {
    let mut last_err = String::new();
    for &mode in preferred_order {
        match try_open_mic_device_with_mode(device, device_id, mode) {
            Ok(opened) => return Ok(opened),
            Err(err) => last_err = err,
        }
    }
    Err(if last_err.is_empty() {
        "Mic initialize failed on all capture modes.".to_string()
    } else {
        last_err
    })
}

unsafe fn collect_candidate_mic_devices(enumerator: &IMMDeviceEnumerator) -> Vec<(String, IMMDevice)> {
    let mut out: Vec<(String, IMMDevice)> = Vec::new();
    let mut push_unique = |device: IMMDevice| {
        let id = get_device_id_string(&device);
        if !id.is_empty()
            && out
                .iter()
                .any(|(existing, _)| existing.eq_ignore_ascii_case(&id))
        {
            return;
        }
        out.push((id, device));
    };

    let preferred_id = get_preferred_mic_device_id();
    if !preferred_id.is_empty() {
        let mut wide: Vec<u16> = preferred_id.encode_utf16().collect();
        wide.push(0);
        if let Ok(device) = enumerator.GetDevice(PCWSTR(wide.as_ptr())) {
            push_unique(device);
        }
    }

    for role in [eConsole, eCommunications] {
        if let Ok(device) = enumerator.GetDefaultAudioEndpoint(eCapture, role) {
            push_unique(device);
        }
    }

    let collection_res: WinResult<IMMDeviceCollection> =
        enumerator.EnumAudioEndpoints(eCapture, DEVICE_STATE_ACTIVE);
    if let Ok(collection) = collection_res {
        if let Ok(count) = collection.GetCount() {
            for idx in 0..count {
                if let Ok(device) = collection.Item(idx) {
                    push_unique(device);
                }
            }
        }
    }

    out
}

pub(crate) unsafe fn open_default_mic_capture_pub() -> Result<OpenedMicCapture, String> {
    open_default_mic_capture()
}

pub(crate) unsafe fn open_fallback_mic_capture_pub(
    prev_device_id: &str,
    prev_mode: MicOpenMode,
) -> Result<OpenedMicCapture, String> {
    let enumerator: IMMDeviceEnumerator = CoCreateInstance(&MMDeviceEnumerator, None, CLSCTX_ALL)
        .map_err(|e| format!("Audio enumerator error: {e}"))?;
    let candidates = collect_candidate_mic_devices(&enumerator);
    if candidates.is_empty() {
        return Err("No active microphone found.".to_string());
    }

    let alt_modes: &[MicOpenMode] = match prev_mode {
        MicOpenMode::AutoPcmPoll => &[
            MicOpenMode::NativePoll,
            MicOpenMode::AutoPcmEvent,
            MicOpenMode::NativeEvent,
        ],
        MicOpenMode::NativePoll => &[
            MicOpenMode::AutoPcmPoll,
            MicOpenMode::NativeEvent,
            MicOpenMode::AutoPcmEvent,
        ],
        MicOpenMode::AutoPcmEvent => &[
            MicOpenMode::NativePoll,
            MicOpenMode::AutoPcmPoll,
            MicOpenMode::NativeEvent,
        ],
        MicOpenMode::NativeEvent => &[
            MicOpenMode::AutoPcmPoll,
            MicOpenMode::NativePoll,
            MicOpenMode::AutoPcmEvent,
        ],
    };

    let mut last_err = String::new();

    // First try alternate capture mode on the same device.
    if let Some((id, dev)) = candidates
        .iter()
        .find(|(id, _)| !prev_device_id.is_empty() && id.eq_ignore_ascii_case(prev_device_id))
    {
        match try_open_mic_device(dev, id, alt_modes) {
            Ok(opened) => return Ok(opened),
            Err(e) => last_err = e,
        }
    }

    // Next try other active microphones (e.g. eCommunications when eConsole is silent).
    let primary_modes = [
        MicOpenMode::AutoPcmPoll,
        MicOpenMode::NativePoll,
        MicOpenMode::AutoPcmEvent,
        MicOpenMode::NativeEvent,
    ];
    for (id, dev) in &candidates {
        if !prev_device_id.is_empty() && id.eq_ignore_ascii_case(prev_device_id) {
            continue;
        }
        match try_open_mic_device(dev, id, &primary_modes) {
            Ok(opened) => return Ok(opened),
            Err(e) => last_err = e,
        }
    }

    Err(if last_err.is_empty() {
        "No fallback microphone capture mode available.".to_string()
    } else {
        last_err
    })
}

unsafe fn open_default_mic_capture() -> Result<OpenedMicCapture, String> {
    let enumerator: IMMDeviceEnumerator = CoCreateInstance(&MMDeviceEnumerator, None, CLSCTX_ALL)
        .map_err(|e| format!("Audio enumerator error: {e}"))?;

    let candidates = collect_candidate_mic_devices(&enumerator);
    if candidates.is_empty() {
        return Err("No default microphone found.".to_string());
    }

    // Path 1 (Preferred): exact proven 62e0873 AutoPCM poll mode first, then NativePoll, then Event modes.
    let mode_order = [
        MicOpenMode::AutoPcmPoll,
        MicOpenMode::NativePoll,
        MicOpenMode::AutoPcmEvent,
        MicOpenMode::NativeEvent,
    ];

    let mut last_err = String::new();
    for (id, device) in &candidates {
        match try_open_mic_device(device, id, &mode_order) {
            Ok(opened) => return Ok(opened),
            Err(e) => last_err = e,
        }
    }

    Err(if last_err.is_empty() {
        "No default microphone found.".to_string()
    } else {
        last_err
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
                    if wait_for_audio_or_stop(shared, mic.sample_ready_event.handle()) {
                        break;
                    }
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
                                shared.had_caption_audio.store(true, Ordering::Release);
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

struct SinkWriterBundle {
    sink_writer: IMFSinkWriter,
    video_stream: u32,
    audio_stream: u32,
    dxgi_manager: Option<(IMFDXGIDeviceManager, u32)>,
}

unsafe fn configure_sink_writer(
    output_path: &Path,
    width: u32,
    height: u32,
    fps: u32,
    dxgi_manager: Option<&IMFDXGIDeviceManager>,
) -> WinResult<(IMFSinkWriter, u32, u32)> {
    let mut attrs: Option<IMFAttributes> = None;
    MFCreateAttributes(&mut attrs, 3)?;
    let attrs = attrs.ok_or_else(|| windows::core::Error::from(E_POINTER))?;
    let enable_hw = if dxgi_manager.is_some() { 1u32 } else { 0u32 };
    let _ = attrs.SetUINT32(&MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS, enable_hw);
    attrs.SetGUID(&MF_TRANSCODE_CONTAINERTYPE, &MFTranscodeContainerType_MPEG4)?;
    if let Some(mgr) = dxgi_manager {
        attrs.SetUnknown(&MF_SINK_WRITER_D3D_MANAGER, mgr)?;
    }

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

    // Video input type (top-down BGRA / ARGB32 GPU surface or CPU RGB32 fallback)
    let primary_subtype = if dxgi_manager.is_some() {
        &MFVideoFormat_ARGB32
    } else {
        &MFVideoFormat_RGB32
    };
    let set_input = |subtype: &windows::core::GUID| -> WinResult<()> {
        let video_in: IMFMediaType = MFCreateMediaType()?;
        video_in.SetGUID(&MF_MT_MAJOR_TYPE, &MFMediaType_Video)?;
        video_in.SetGUID(&MF_MT_SUBTYPE, subtype)?;
        video_in.SetUINT32(
            &MF_MT_INTERLACE_MODE,
            MFVideoInterlace_Progressive.0 as u32,
        )?;
        video_in.SetUINT64(&MF_MT_FRAME_SIZE, pack_u64_attr(width, height))?;
        video_in.SetUINT64(&MF_MT_FRAME_RATE, pack_u64_attr(fps, 1))?;
        video_in.SetUINT64(&MF_MT_PIXEL_ASPECT_RATIO, pack_u64_attr(1, 1))?;
        // Positive stride = top-down layout matching DXGI_FORMAT_B8G8R8A8_UNORM.
        let _ = video_in.SetUINT32(&MF_MT_DEFAULT_STRIDE, width.saturating_mul(4));
        sink_writer.SetInputMediaType(video_stream, &video_in, None)
    };
    if set_input(primary_subtype).is_err() {
        set_input(&MFVideoFormat_RGB32)?;
    }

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

/// Creates a GPU-accelerated `IMFSinkWriter` bound to `IMFDXGIDeviceManager`,
/// automatically falling back to a safe CPU software H.264 encoder if the machine
/// lacks a hardware H.264 MFT.
fn create_sink_writer(
    output_path: &Path,
    d3d_device: &ID3D11Device,
    width: u32,
    height: u32,
    fps: u32,
) -> WinResult<SinkWriterBundle> {
    unsafe {
        let mut reset_token: u32 = 0;
        let mut dxgi_mgr: Option<IMFDXGIDeviceManager> = None;
        if MFCreateDXGIDeviceManager(&mut reset_token, &mut dxgi_mgr).is_ok() {
            if let Some(mgr) = dxgi_mgr {
                if mgr.ResetDevice(d3d_device, reset_token).is_ok() {
                    if let Ok((sink_writer, video_stream, audio_stream)) =
                        configure_sink_writer(output_path, width, height, fps, Some(&mgr))
                    {
                        return Ok(SinkWriterBundle {
                            sink_writer,
                            video_stream,
                            audio_stream,
                            dxgi_manager: Some((mgr, reset_token)),
                        });
                    }
                }
            }
        }

        // Safe CPU fallback path when no hardware H.264 MFT is available.
        let _ = std::fs::remove_file(output_path);
        let (sink_writer, video_stream, audio_stream) =
            configure_sink_writer(output_path, width, height, fps, None)?;
        Ok(SinkWriterBundle {
            sink_writer,
            video_stream,
            audio_stream,
            dxgi_manager: None,
        })
    }
}

/// Submits a captured GPU `ID3D11Texture2D` directly to Media Foundation via
/// `MFCreateDXGISurfaceBuffer` with zero per-frame CPU RGB32 allocations or copies.
fn write_video_frame_dxgi(
    sink_writer: &IMFSinkWriter,
    stream_idx: u32,
    texture: &ID3D11Texture2D,
    pts_100ns: i64,
    dur_100ns: i64,
) -> WinResult<()> {
    unsafe {
        let buffer: IMFMediaBuffer =
            MFCreateDXGISurfaceBuffer(&ID3D11Texture2D::IID, texture, 0, false)?;
        if let Ok(buf2d) = buffer.cast::<IMF2DBuffer>() {
            if let Ok(len) = buf2d.GetContiguousLength() {
                let _ = buffer.SetCurrentLength(len);
            }
        }

        let sample: IMFSample = MFCreateSample()?;
        sample.AddBuffer(&buffer)?;
        sample.SetSampleTime(pts_100ns)?;
        sample.SetSampleDuration(dur_100ns)?;
        sink_writer.WriteSample(stream_idx, &sample)?;
        Ok(())
    }
}

/// Safe CPU fallback encoder path used only when the system lacks a hardware H.264 MFT.
fn write_video_frame_cpu_fallback(
    sink_writer: &IMFSinkWriter,
    stream_idx: u32,
    wgc: &WgcCapturer,
    staging_slot: &mut Option<ID3D11Texture2D>,
    pts_100ns: i64,
    dur_100ns: i64,
) -> WinResult<()> {
    let (width, height) = wgc.dimensions();
    let device = wgc.device();
    let context = wgc.context();
    let gpu_texture = wgc.current_texture();
    unsafe {
        if staging_slot.is_none() {
            *staging_slot = Some(create_cpu_staging_texture(device, width, height)?);
        }
        let staging = staging_slot
            .as_ref()
            .ok_or_else(|| windows::core::Error::from(E_POINTER))?;

        context.CopyResource(staging, gpu_texture);

        let mut mapped = D3D11_MAPPED_SUBRESOURCE::default();
        context.Map(staging, 0, D3D11_MAP_READ, 0, Some(&mut mapped))?;

        let row_bytes = (width as usize)
            .checked_mul(4)
            .ok_or_else(|| windows::core::Error::from(E_INVALIDARG))?;
        let total_bytes = row_bytes
            .checked_mul(height as usize)
            .ok_or_else(|| windows::core::Error::from(E_INVALIDARG))?;
        let total_bytes_u32 =
            u32::try_from(total_bytes).map_err(|_| windows::core::Error::from(E_INVALIDARG))?;

        let write_res = (|| -> WinResult<()> {
            let buffer: IMFMediaBuffer = MFCreateMemoryBuffer(total_bytes_u32)?;
            let mut dst: *mut u8 = std::ptr::null_mut();
            let mut max_len: u32 = 0;
            buffer.Lock(&mut dst, Some(&mut max_len), None)?;

            let copy_ok = if dst.is_null()
                || mapped.pData.is_null()
                || (max_len as usize) < total_bytes
                || (mapped.RowPitch as usize) < row_bytes
            {
                Err(windows::core::Error::from(E_POINTER))
            } else {
                let src_base = mapped.pData as *const u8;
                let src_pitch = mapped.RowPitch as usize;
                for row in 0..(height as usize) {
                    let src_row = src_base.add(row * src_pitch);
                    let dst_row = dst.add(row * row_bytes);
                    std::ptr::copy_nonoverlapping(src_row, dst_row, row_bytes);
                }
                Ok(())
            };

            buffer.Unlock()?;
            copy_ok?;
            buffer.SetCurrentLength(total_bytes_u32)?;

            let sample: IMFSample = MFCreateSample()?;
            sample.AddBuffer(&buffer)?;
            sample.SetSampleTime(pts_100ns)?;
            sample.SetSampleDuration(dur_100ns)?;
            sink_writer.WriteSample(stream_idx, &sample)?;
            Ok(())
        })();

        context.Unmap(staging, 0);
        write_res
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
    // 1. AudioWorkersGuard -> signals stop_event and joins sys/mic threads
    // 2. WgcCapturer       -> closes GraphicsCaptureSession & Direct3D11CaptureFramePool
    // 3. IMFSinkWriter     -> closes the open handle on the .mp4.tmp staging file
    // 4. StagingFileGuard  -> deletes .mp4.tmp if not committed via rename after Finalize()
    // 5. MediaFoundationGuard -> MFShutdown()
    // 6. WinRtGuard        -> RoUninitialize()
    // 7. RecordingFlagGuard -> resets shared.is_recording = false
    let _recording_flag_guard = RecordingFlagGuard::new(Arc::clone(&shared.is_recording));
    let _winrt_guard = WinRtGuard::new();

    let result = (|| -> Result<(), String> {
        let _mf_guard = MediaFoundationGuard::new()?;
        let staging_guard = StagingFileGuard::new(PathBuf::from(&output_path));

        let target_hwnd = HWND(target_hwnd_raw);

        // Initialize Windows Graphics Capture + D3D11 BEFORE SinkWriter and audio threads
        // so setup failures never spawn or leak background threads.
        let mut wgc = unsafe { WgcCapturer::new(target_hwnd)? };
        let (width, height) = wgc.dimensions();

        let writer_bundle = create_sink_writer(
            staging_guard.staging_path(),
            wgc.device(),
            width,
            height,
            fps,
        )
        .map_err(|e| format!("Failed to create MP4 writer: {e}"))?;
        let SinkWriterBundle {
            sink_writer,
            video_stream,
            audio_stream,
            dxgi_manager,
        } = writer_bundle;

        unsafe {
            // Wait briefly for the first GPU frame so frame #0 is never blank.
            wgc.wait_for_initial_frame(WGC_INITIAL_FRAME_WAIT_MS);

            // Startup readiness achieved: Media Foundation, D3D11/WGC, and SinkWriter succeeded.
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

            let mut clock = RecordingClock::new(fps);
            let mut sys_buf = Vec::with_capacity(initial_audio_frames * 2);
            let mut mic_buf = Vec::with_capacity(initial_audio_frames);
            let mut mixed_buf = Vec::with_capacity(initial_audio_frames * 2);
            let mut cpu_staging_tex: Option<ID3D11Texture2D> = None;

            let session_start = Instant::now();
            let mut next_tick = session_start;

            while !shared.stop_requested.load(Ordering::Acquire) {
                let now = Instant::now();
                if now < next_tick {
                    sleep_interruptible(&shared, next_tick - now);
                    if shared.stop_requested.load(Ordering::Acquire) {
                        break;
                    }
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

                // Poll latest WGC GPU frame; recover cleanly on DXGI_ERROR_DEVICE_REMOVED.
                if let Err(err) = wgc.poll_and_copy_latest_frame() {
                    if is_device_removed_error(&err) {
                        set_last_warning("Graphics device reset detected; recovering capture...");
                        cpu_staging_tex = None;
                        let mgr_ref = dxgi_manager.as_ref().map(|(m, t)| (m, *t));
                        wgc.recover_device(mgr_ref)?;
                        wgc.wait_for_initial_frame(WGC_INITIAL_FRAME_WAIT_MS);
                        let _ = wgc.poll_and_copy_latest_frame();
                    }
                }

                let (video_pts, frame_dur_100ns, active_elapsed_ms) =
                    clock.advance_video_frame(tick_now.saturating_duration_since(session_start));

                let encode_res = if dxgi_manager.is_some() {
                    write_video_frame_dxgi(
                        &sink_writer,
                        video_stream,
                        wgc.current_texture(),
                        video_pts,
                        frame_dur_100ns,
                    )
                } else {
                    write_video_frame_cpu_fallback(
                        &sink_writer,
                        video_stream,
                        &wgc,
                        &mut cpu_staging_tex,
                        video_pts,
                        frame_dur_100ns,
                    )
                };

                if let Err(err) = encode_res {
                    if is_device_removed_error(&err) {
                        set_last_warning("Graphics device reset during encode; recovering...");
                        cpu_staging_tex = None;
                        let mgr_ref = dxgi_manager.as_ref().map(|(m, t)| (m, *t));
                        wgc.recover_device(mgr_ref)?;
                        continue;
                    }
                    return Err(format!("Video encode error: {err}"));
                }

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
            drop(cpu_staging_tex);
            drop(wgc);
        }

        unsafe {
            sink_writer
                .Finalize()
                .map_err(|e| format!("Failed to finalize MP4 file: {e}"))?;
        }
        // Drop the sink writer before renaming so Windows releases the file handle on `.mp4.tmp`.
        drop(sink_writer);
        drop(dxgi_manager);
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
                            crate::tinyasr_bridge::clear_recording_caption_audio();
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
        set_last_mic_diagnostic("");
        reset_live_mic_level();

        let result = (|| -> Result<(), String> {
            let _com_guard = ComGuard::new();
            let capture_res = unsafe {
                let mut mic = open_default_mic_capture()?;
                let mut denoiser = AudioDenoiser::new();
                let mut scratch_mono = Vec::with_capacity(4096);
                let mut mono_48k = Vec::with_capacity(4096);
                let mut chunk_out = Vec::with_capacity(4096);
                let mut recorded =
                    Vec::with_capacity((RECORDER_SAMPLE_RATE as usize) * (dur_ms as usize) / 1000);
                let mut max_level = 0.0f32;
                let mut raw_peak = 0.0f32;
                let mut packets_total: u64 = 0;
                let mut silent_packets: u64 = 0;
                let mut non_silent_packets: u64 = 0;
                let mut did_failover = false;
                let mut phase_started = Instant::now();
                let deadline = phase_started + Duration::from_millis(dur_ms as u64);

                while Instant::now() < deadline {
                    if !did_failover
                        && non_silent_packets == 0
                        && phase_started.elapsed() >= Duration::from_millis(500)
                    {
                        did_failover = true;
                        let prev_id = mic.device_id.clone();
                        let prev_mode = mic.mode;
                        let _ = mic.audio_client.Stop();
                        if let Ok(alt) = open_fallback_mic_capture_pub(&prev_id, prev_mode) {
                            mic = alt;
                            denoiser.clear();
                            packets_total = 0;
                            silent_packets = 0;
                            non_silent_packets = 0;
                            raw_peak = 0.0;
                            phase_started = Instant::now();
                            continue;
                        } else {
                            // Re-open default path if alternate failed so we keep recording/diagnosing.
                            if let Ok(reopened) = open_default_mic_capture() {
                                mic = reopened;
                            } else {
                                break;
                            }
                        }
                    }

                    let mut packet_len = match mic.capture_client.GetNextPacketSize() {
                        Ok(len) => len,
                        Err(e) if e.code() == AUDCLNT_E_DEVICE_INVALIDATED => {
                            let _ = mic.audio_client.Stop();
                            set_last_mic_diagnostic(format!(
                                "{} | invalidated | pkts={} (silent={}, audio={}) | raw_peak={:.0}%",
                                mic.mode_label,
                                packets_total,
                                silent_packets,
                                non_silent_packets,
                                raw_peak * 100.0
                            ));
                            return Err("Microphone device was disconnected during test.".to_string());
                        }
                        Err(e) => {
                            let _ = mic.audio_client.Stop();
                            set_last_mic_diagnostic(format!(
                                "{} | error={e} | pkts={} (silent={}, audio={}) | raw_peak={:.0}%",
                                mic.mode_label,
                                packets_total,
                                silent_packets,
                                non_silent_packets,
                                raw_peak * 100.0
                            ));
                            return Err(format!("Microphone capture error: {e}"));
                        }
                    };
                    if packet_len == 0 {
                        let remaining = deadline.saturating_duration_since(Instant::now());
                        let rem_ms = u32::try_from(remaining.as_millis()).unwrap_or(10);
                        if rem_ms == 0 {
                            break;
                        }
                        let wait_ms = rem_ms.clamp(1, 10);
                        let _ = WaitForSingleObject(mic.sample_ready_event.handle(), wait_ms);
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
                                set_last_mic_diagnostic(format!(
                                    "{} | invalidated | pkts={} (silent={}, audio={}) | raw_peak={:.0}%",
                                    mic.mode_label,
                                    packets_total,
                                    silent_packets,
                                    non_silent_packets,
                                    raw_peak * 100.0
                                ));
                                return Err("Microphone device was disconnected during test.".to_string());
                            }
                            break;
                        }

                        packets_total += 1;
                        let frame_count = num_frames as usize;
                        let silent = (buf_flags & (AUDCLNT_BUFFERFLAGS_SILENT.0 as u32)) != 0
                            || data_ptr.is_null();

                        chunk_out.clear();
                        let mut pkt_raw_lvl = 0.0f32;
                        if silent {
                            silent_packets += 1;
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
                                pkt_raw_lvl = mono_48k.iter().fold(0.0f32, |m, &s| m.max(s.abs()));
                                if pkt_raw_lvl > raw_peak {
                                    raw_peak = pkt_raw_lvl;
                                }
                                if pkt_raw_lvl >= 0.0005 {
                                    non_silent_packets += 1;
                                } else {
                                    silent_packets += 1;
                                }
                                denoiser.process_chunk(&mono_48k, use_nc, &mut chunk_out);
                            }
                        }

                        if !chunk_out.is_empty() {
                            let denoised_lvl = update_live_mic_level(&chunk_out);
                            let effective_lvl = if pkt_raw_lvl > denoised_lvl && denoised_lvl < 0.01 {
                                pkt_raw_lvl
                            } else {
                                denoised_lvl
                            };
                            if pkt_raw_lvl > denoised_lvl && denoised_lvl < 0.01 {
                                let _ = update_live_mic_level(&mono_48k);
                            }
                            if effective_lvl > max_level {
                                max_level = effective_lvl;
                            }
                            recorded.extend_from_slice(&chunk_out);
                        } else if pkt_raw_lvl > max_level {
                            max_level = pkt_raw_lvl;
                        }

                        let _ = mic.capture_client.ReleaseBuffer(num_frames);
                        packet_len = match mic.capture_client.GetNextPacketSize() {
                            Ok(next_len) => next_len,
                            Err(e) if e.code() == AUDCLNT_E_DEVICE_INVALIDATED => {
                                let _ = mic.audio_client.Stop();
                                set_last_mic_diagnostic(format!(
                                    "{} | invalidated | pkts={} (silent={}, audio={}) | raw_peak={:.0}%",
                                    mic.mode_label,
                                    packets_total,
                                    silent_packets,
                                    non_silent_packets,
                                    raw_peak * 100.0
                                ));
                                return Err("Microphone device was disconnected during test.".to_string());
                            }
                            Err(e) => {
                                let _ = mic.audio_client.Stop();
                                set_last_mic_diagnostic(format!(
                                    "{} | error={e} | pkts={} (silent={}, audio={}) | raw_peak={:.0}%",
                                    mic.mode_label,
                                    packets_total,
                                    silent_packets,
                                    non_silent_packets,
                                    raw_peak * 100.0
                                ));
                                return Err(format!("Microphone capture error: {e}"));
                            }
                        };
                    }
                }

                let _ = mic.audio_client.Stop();
                set_mic_test_peak(max_level);
                set_last_mic_diagnostic(format!(
                    "{} | pkts={} (silent={}, audio={}) | raw_peak={:.0}%",
                    mic.mode_label,
                    packets_total,
                    silent_packets,
                    non_silent_packets,
                    raw_peak * 100.0
                ));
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
#[allow(clippy::not_unsafe_ptr_arg_deref)]
pub extern "C" fn islandos_recorder_set_mic_device(device_id_utf8: *const c_char) -> i32 {
    catch_unwind_ffi(-1, Some(set_last_error_str), || {
        if device_id_utf8.is_null() {
            set_preferred_mic_device_id("");
            return 0;
        }
        match unsafe { CStr::from_ptr(device_id_utf8) }.to_str() {
            Ok(s) => {
                set_preferred_mic_device_id(s);
                0
            }
            Err(_) => {
                set_last_error("Invalid UTF-8 microphone device ID.");
                -2
            }
        }
    })
}

#[no_mangle]
#[allow(clippy::not_unsafe_ptr_arg_deref)]
pub extern "C" fn islandos_recorder_get_last_mic_diagnostic(buf: *mut u8, max_len: usize) -> usize {
    catch_unwind_ffi(0, Some(set_last_error_str), || {
        let diag = get_last_mic_diagnostic();
        unsafe { copy_c_utf8_to_buf(&diag, buf, max_len) }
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

    lazy_static::lazy_static! {
        static ref RECORDER_TEST_LOCK: Mutex<()> = Mutex::new(());
    }

    #[test]
    fn non_fatal_warning_does_not_overwrite_fatal_error() {
        let _test_guard = lock_or_recover(&RECORDER_TEST_LOCK);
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

    #[test]
    fn islandos_recorder_stop_succeeds_promptly_when_worker_exits() {
        let _test_guard = lock_or_recover(&RECORDER_TEST_LOCK);
        clear_diagnostics();

        let started = RECORDER_MANAGER.start_session(
            false,
            false,
            false,
            Duration::from_secs(2),
            |worker_shared, ready_tx| {
                thread::spawn(move || {
                    let _ = ready_tx.send(Ok(()));
                    while !worker_shared.stop_requested.load(Ordering::Acquire) {
                        thread::sleep(Duration::from_millis(5));
                    }
                    worker_shared.is_recording.store(false, Ordering::Release);
                })
            },
        );
        assert!(started.is_ok());

        let start = Instant::now();
        let rc = islandos_recorder_stop();
        assert_eq!(rc, 0);
        assert!(start.elapsed() < Duration::from_secs(2));
        assert_eq!(islandos_recorder_is_recording(), 0);
        assert!(RECORDER_MANAGER.last_error().is_empty());
    }

    #[test]
    fn recorder_start_and_test_mic_reject_null_empty_and_invalid_utf8_paths() {
        let _test_guard = lock_or_recover(&RECORDER_TEST_LOCK);
        clear_diagnostics();

        let invalid_utf8: [u8; 3] = [0xFF, 0xFE, 0x00];
        let whitespace = std::ffi::CString::new("   ").unwrap();

        // islandos_recorder_start
        assert_eq!(islandos_recorder_start(std::ptr::null(), 0, 30, 0, 0, 0), -1);
        assert_eq!(
            islandos_recorder_start(invalid_utf8.as_ptr() as *const c_char, 0, 30, 0, 0, 0),
            -2
        );
        assert_eq!(islandos_recorder_start(whitespace.as_ptr(), 0, 30, 0, 0, 0), -2);
        assert_eq!(islandos_recorder_is_recording(), 0);

        // islandos_recorder_test_mic
        assert_eq!(islandos_recorder_test_mic(std::ptr::null(), 1000, 1), -1);
        assert_eq!(
            islandos_recorder_test_mic(invalid_utf8.as_ptr() as *const c_char, 1000, 1),
            -2
        );
        assert_eq!(islandos_recorder_test_mic(whitespace.as_ptr(), 1000, 1), -2);
    }

    #[test]
    fn recorder_error_and_warning_ffi_handle_null_zero_len_and_multibyte_utf8() {
        let _test_guard = lock_or_recover(&RECORDER_TEST_LOCK);
        clear_diagnostics();

        set_last_error("Err: 日本語 😀");
        set_last_warning("Warn: café 😀");

        // Null and zero-length buffers
        assert_eq!(islandos_recorder_get_last_error(std::ptr::null_mut(), 64), 0);
        assert_eq!(islandos_recorder_get_last_warning(std::ptr::null_mut(), 64), 0);
        let mut one = [0xAAu8; 1];
        assert_eq!(islandos_recorder_get_last_error(one.as_mut_ptr(), 0), 0);
        assert_eq!(islandos_recorder_get_last_warning(one.as_mut_ptr(), 0), 0);
        assert_eq!(one[0], 0xAA);

        // 1-byte buffer writes only NUL
        assert_eq!(islandos_recorder_get_last_error(one.as_mut_ptr(), 1), 0);
        assert_eq!(one[0], 0);
        one[0] = 0xAA;
        assert_eq!(islandos_recorder_get_last_warning(one.as_mut_ptr(), 1), 0);
        assert_eq!(one[0], 0);

        // "Err: " (5 bytes) + "日" (3 bytes). max_len = 8 -> max 7 payload bytes -> backs up to 5 ("Err: ").
        let mut err_buf = [0xFFu8; 8];
        let err_len = islandos_recorder_get_last_error(err_buf.as_mut_ptr(), err_buf.len());
        assert_eq!(err_len, 5);
        assert_eq!(err_buf[err_len], 0);
        assert_eq!(std::str::from_utf8(&err_buf[..err_len]).unwrap(), "Err: ");

        // "Warn: caf" (9 bytes) + "é" (2 bytes). max_len = 11 -> max 10 payload bytes -> backs up to 9 ("Warn: caf").
        let mut warn_buf = [0xFFu8; 11];
        let warn_len = islandos_recorder_get_last_warning(warn_buf.as_mut_ptr(), warn_buf.len());
        assert_eq!(warn_len, 9);
        assert_eq!(warn_buf[warn_len], 0);
        assert_eq!(std::str::from_utf8(&warn_buf[..warn_len]).unwrap(), "Warn: caf");
    }

    #[test]
    fn recorder_controls_and_metering_ffi_behave_correctly_when_idle_and_active() {
        let _test_guard = lock_or_recover(&RECORDER_TEST_LOCK);
        clear_diagnostics();
        let _ = islandos_recorder_stop();

        // Idle state checks
        assert_eq!(islandos_recorder_is_recording(), 0);
        assert_eq!(islandos_recorder_get_elapsed_ms(), 0);
        assert_eq!(islandos_recorder_set_paused(1), -1);
        assert_eq!(islandos_recorder_set_mic(1), -1);
        assert_eq!(islandos_recorder_set_system_audio(1), -1);
        assert_eq!(islandos_recorder_set_noise_cancellation(1), -1);
        assert_eq!(islandos_recorder_set_captions(1), -1);
        assert_eq!(islandos_recorder_stop(), 0);

        // Live mic level & test peak metering
        reset_live_mic_level();
        assert_eq!(islandos_get_live_mic_level(), 0.0);
        set_mic_test_peak(0.42);
        assert!((islandos_recorder_get_last_test_peak() - 0.42).abs() < 1e-6);
        set_mic_test_peak(0.0);
        assert_eq!(islandos_recorder_get_last_test_peak(), 0.0);

        // Active mock session (no audio/video hardware required)
        let started = RECORDER_MANAGER.start_session(
            true,
            false,
            true,
            Duration::from_secs(2),
            |worker_shared, ready_tx| {
                thread::spawn(move || {
                    let _ = ready_tx.send(Ok(()));
                    while !worker_shared.stop_requested.load(Ordering::Acquire) {
                        thread::sleep(Duration::from_millis(5));
                    }
                    worker_shared.is_recording.store(false, Ordering::Release);
                })
            },
        );
        assert!(started.is_ok());
        assert_eq!(islandos_recorder_is_recording(), 1);
        assert_eq!(islandos_recorder_set_paused(1), 0);
        assert_eq!(islandos_recorder_set_paused(0), 0);
        assert_eq!(islandos_recorder_set_mic(0), 0);
        assert_eq!(islandos_recorder_set_system_audio(1), 0);
        assert_eq!(islandos_recorder_set_noise_cancellation(0), 0);
        assert_eq!(islandos_recorder_set_captions(1), 0);

        assert_eq!(islandos_recorder_stop(), 0);
        assert_eq!(islandos_recorder_is_recording(), 0);
    }
}
