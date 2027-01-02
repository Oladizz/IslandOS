using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
#if !ISLANDOS_NO_WINRT
using Windows.Devices.Enumeration;
#endif

namespace IslandOS.UI
{
    /// <summary>
    /// Event-driven low-memory pressure monitor backed by Win32
    /// <c>CreateMemoryResourceNotification(LowMemoryResourceNotification)</c>.
    /// Blocks on a kernel notification handle with zero periodic polling while memory is healthy.
    /// </summary>
    public sealed partial class MemoryPressureMonitor : IDisposable
    {
        private const int LowMemoryResourceNotification = 0;
        private const uint WAIT_OBJECT_0 = 0x00000000;
        private const uint WAIT_TIMEOUT = 0x00000102;
        private const uint INFINITE = 0xFFFFFFFF;
        private const uint DefaultSignalCooldownMs = 45_000;

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr CreateMemoryResourceNotification(int notificationType);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr CreateEventW(
            IntPtr lpEventAttributes,
            [MarshalAs(UnmanagedType.Bool)] bool bManualReset,
            [MarshalAs(UnmanagedType.Bool)] bool bInitialState,
            string lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetEvent(IntPtr hEvent);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint WaitForMultipleObjects(
            uint nCount,
            IntPtr[] lpHandles,
            [MarshalAs(UnmanagedType.Bool)] bool bWaitAll,
            uint dwMilliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr hObject);

        private readonly object _sync = new object();
        private readonly MonitorLifecycleState _lifecycle = new MonitorLifecycleState();
        private readonly uint _cooldownMs;

        private IntPtr _memoryHandle;
        private IntPtr _stopEvent;
        private Thread _waitThread;
        private int _disposed;

        public MemoryPressureMonitor(uint cooldownMs = DefaultSignalCooldownMs)
        {
            _cooldownMs = cooldownMs > 0 ? cooldownMs : DefaultSignalCooldownMs;
        }

        /// <summary>
        /// Raised on a background thread when Windows signals low physical memory pressure.
        /// </summary>
        public event Action LowMemoryDetected;

        public bool IsRunning => _lifecycle.IsRunning;

        public void Start()
        {
            if (Volatile.Read(ref _disposed) != 0) return;

            lock (_sync)
            {
                if (!_lifecycle.TryStart())
                {
                    return;
                }

                if (!OperatingSystem.IsWindows())
                {
                    return;
                }

                IntPtr memHandle = CreateMemoryResourceNotification(LowMemoryResourceNotification);
                if (memHandle == IntPtr.Zero)
                {
                    _lifecycle.ResetForFailure();
                    return;
                }

                IntPtr stopEvent = CreateEventW(IntPtr.Zero, bManualReset: true, bInitialState: false, lpName: null);
                if (stopEvent == IntPtr.Zero)
                {
                    CloseHandle(memHandle);
                    _lifecycle.ResetForFailure();
                    return;
                }

                _memoryHandle = memHandle;
                _stopEvent = stopEvent;
                _waitThread = new Thread(() => WaitLoop(memHandle, stopEvent))
                {
                    IsBackground = true,
                    Name = "IslandOS.LowMemoryNotificationWorker"
                };
                _waitThread.Start();
            }
        }

        public void Stop()
        {
            IntPtr memHandle;
            IntPtr stopEvent;
            Thread waitThread;

            lock (_sync)
            {
                if (!_lifecycle.TryStop())
                {
                    return;
                }

                memHandle = _memoryHandle;
                stopEvent = _stopEvent;
                waitThread = _waitThread;
                _memoryHandle = IntPtr.Zero;
                _stopEvent = IntPtr.Zero;
                _waitThread = null;
            }

            if (OperatingSystem.IsWindows())
            {
                if (stopEvent != IntPtr.Zero)
                {
                    try { SetEvent(stopEvent); } catch { }
                }

                if (waitThread != null && waitThread != Thread.CurrentThread)
                {
                    try { waitThread.Join(500); } catch { }
                }

                if (memHandle != IntPtr.Zero)
                {
                    try { CloseHandle(memHandle); } catch { }
                }
                if (stopEvent != IntPtr.Zero)
                {
                    try { CloseHandle(stopEvent); } catch { }
                }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            Stop();
        }

        private void WaitLoop(IntPtr memHandle, IntPtr stopEvent)
        {
            var handles = new[] { stopEvent, memHandle };
            try
            {
                while (_lifecycle.IsRunning && Volatile.Read(ref _disposed) == 0)
                {
                    // Index 0 = stopEvent (checked first), Index 1 = low-memory notification handle.
                    uint waitResult = WaitForMultipleObjects(2, handles, bWaitAll: false, dwMilliseconds: INFINITE);
                    if (waitResult == WAIT_OBJECT_0)
                    {
                        // Stop signaled.
                        break;
                    }

                    if (waitResult == WAIT_OBJECT_0 + 1)
                    {
                        if (!_lifecycle.IsRunning || Volatile.Read(ref _disposed) != 0)
                        {
                            break;
                        }

                        UiExceptionGuard.RaiseSafely("MemoryPressureMonitor.LowMemoryDetected", LowMemoryDetected);

                        // LowMemoryResourceNotification stays signaled while pressure persists;
                        // wait interruptibly on stopEvent for the cooldown window before re-arming.
                        uint cooldownWait = WaitForSingleObject(stopEvent, _cooldownMs);
                        if (cooldownWait != WAIT_TIMEOUT)
                        {
                            break;
                        }
                    }
                    else
                    {
                        // WAIT_FAILED or unexpected handle state — exit cleanly instead of spinning.
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                UiExceptionGuard.LogException("MemoryPressureMonitor.WaitLoop failed", ex);
            }
        }
    }

    public static class AudioVolumeController
    {
        private static readonly Guid CLSID_MMDeviceEnumerator = new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E");
        private static readonly Guid IID_IAudioEndpointVolume = new Guid("5CDF2C82-841E-4546-9722-0CF74078229A");

        private const int eRender = 0;
        private const int eCapture = 1;
        private const int eConsole = 0;
        private const int eMultimedia = 1;
        private const int eCommunications = 2;
        private const int CLSCTX_ALL = 23;
        private const uint DEVICE_STATE_ACTIVE = 0x00000001;
        private const uint DEVICE_STATE_NOTPRESENT = 0x00000004;

        [ComImport]
        [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            [PreserveSig]
            int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IntPtr ppDevices);

            [PreserveSig]
            int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);

            [PreserveSig]
            int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice ppDevice);

            [PreserveSig]
            int RegisterEndpointNotificationCallback(IMMNotificationClient pClient);

            [PreserveSig]
            int UnregisterEndpointNotificationCallback(IMMNotificationClient pClient);
        }

        [ComImport]
        [Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceCollection
        {
            [PreserveSig]
            int GetCount(out uint pcDevices);

            [PreserveSig]
            int Item(uint nDevice, out IMMDevice ppDevice);
        }

        public readonly record struct AudioCaptureDeviceInfo(
            string Id,
            string FriendlyName,
            bool IsDefault,
            bool IsMuted);

        [ComImport]
        [Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMNotificationClient
        {
            [PreserveSig]
            int OnDeviceStateChanged([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId, uint dwNewState);

            [PreserveSig]
            int OnDeviceAdded([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId);

            [PreserveSig]
            int OnDeviceRemoved([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId);

            [PreserveSig]
            int OnDefaultDeviceChanged(int flow, int role, [MarshalAs(UnmanagedType.LPWStr)] string pwstrDefaultDeviceId);

            [PreserveSig]
            int OnPropertyValueChanged([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId, PROPERTYKEY key);
        }

        [ComImport]
        [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDevice
        {
            [PreserveSig]
            int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);

            [PreserveSig]
            int OpenPropertyStore(uint stgmAccess, out IPropertyStore ppProperties);

            [PreserveSig]
            int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROPERTYKEY
        {
            public Guid fmtid;
            public uint pid;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROPVARIANT
        {
            public ushort vt;
            public ushort wReserved1;
            public ushort wReserved2;
            public ushort wReserved3;
            public IntPtr pwszVal;
            public IntPtr p2;
        }

        [ComImport]
        [Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPropertyStore
        {
            [PreserveSig] int GetCount(out uint cProps);
            [PreserveSig] int GetAt(uint iProp, out PROPERTYKEY pkey);
            [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT pv);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct AUDIO_VOLUME_NOTIFICATION_DATA
        {
            public Guid guidEventContext;
            [MarshalAs(UnmanagedType.Bool)]
            public bool bMuted;
            public float fMasterVolume;
            public uint nChannels;
            public float afChannelVolumes;
        }

        [ComImport]
        [Guid("657804FA-D6AD-4496-8A60-352752AF4F89")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioEndpointVolumeCallback
        {
            [PreserveSig]
            int OnNotify(IntPtr pNotify);
        }

        [ComImport]
        [Guid("5CDF2C82-841E-4546-9722-0CF74078229A")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioEndpointVolume
        {
            [PreserveSig] int RegisterControlChangeNotify(IAudioEndpointVolumeCallback pNotify);
            [PreserveSig] int UnregisterControlChangeNotify(IAudioEndpointVolumeCallback pNotify);
            [PreserveSig] int GetChannelCount(out uint pnChannelCount);
            [PreserveSig] int SetMasterVolumeLevel(float fLevelDB, ref Guid pguidEventContext);
            [PreserveSig] int SetMasterVolumeLevelScalar(float fLevel, ref Guid pguidEventContext);
            [PreserveSig] int GetMasterVolumeLevel(out float pfLevelDB);
            [PreserveSig] int GetMasterVolumeLevelScalar(out float pfLevel);
            [PreserveSig] int SetChannelVolumeLevel(uint nChannel, float fLevelDB, ref Guid pguidEventContext);
            [PreserveSig] int SetChannelVolumeLevelScalar(uint nChannel, float fLevel, ref Guid pguidEventContext);
            [PreserveSig] int GetChannelVolumeLevel(uint nChannel, out float pfLevelDB);
            [PreserveSig] int GetChannelVolumeLevelScalar(uint nChannel, out float pfLevel);
            [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid pguidEventContext);
            [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
        }

        [ComVisible(true)]
        private sealed class EndpointVolumeCallbackSink : IAudioEndpointVolumeCallback
        {
            private readonly bool _isCapture;

            public EndpointVolumeCallbackSink(bool isCapture)
            {
                _isCapture = isCapture;
            }

            public int OnNotify(IntPtr pNotify)
            {
                if (pNotify == IntPtr.Zero) return 0;
                try
                {
                    var data = Marshal.PtrToStructure<AUDIO_VOLUME_NOTIFICATION_DATA>(pNotify);
                    if (IsSelfEventContext(data.guidEventContext))
                    {
                        return 0;
                    }

                    if (_isCapture)
                    {
                        _commandQueue.ApplyExternalMicMuteNotification(data.bMuted);
                        UiExceptionGuard.RaiseSafely("AudioVolumeController.MicMuteChanged", MicMuteChanged, data.bMuted);
                    }
                    else
                    {
                        int percent = (int)Math.Clamp(Math.Round(data.fMasterVolume * 100.0f), 0, 100);
                        _commandQueue.ApplyExternalVolumeNotification(percent, data.bMuted);
                        UiExceptionGuard.RaiseSafely("AudioVolumeController.VolumeChanged", VolumeChanged, percent, data.bMuted);
                    }
                }
                catch (Exception ex)
                {
                    UiExceptionGuard.LogException("AudioVolumeController.EndpointVolumeCallbackSink.OnNotify failed", ex);
                }
                return 0;
            }
        }

        [ComVisible(true)]
        private sealed class DeviceNotificationClientSink : IMMNotificationClient
        {
            public int OnDeviceStateChanged(string pwstrDeviceId, uint dwNewState)
            {
                try
                {
                    if (!string.IsNullOrWhiteSpace(pwstrDeviceId))
                    {
                        _commandQueue.EnqueueEndpointChange(AudioEndpointChangeKind.StateChanged, pwstrDeviceId, dwNewState);
                    }
                }
                catch { }
                return 0;
            }

            public int OnDeviceAdded(string pwstrDeviceId)
            {
                try
                {
                    if (!string.IsNullOrWhiteSpace(pwstrDeviceId))
                    {
                        _commandQueue.EnqueueEndpointChange(AudioEndpointChangeKind.Added, pwstrDeviceId, DEVICE_STATE_ACTIVE);
                    }
                }
                catch { }
                return 0;
            }

            public int OnDeviceRemoved(string pwstrDeviceId)
            {
                try
                {
                    if (!string.IsNullOrWhiteSpace(pwstrDeviceId))
                    {
                        _commandQueue.EnqueueEndpointChange(AudioEndpointChangeKind.Removed, pwstrDeviceId, DEVICE_STATE_NOTPRESENT);
                    }
                }
                catch { }
                return 0;
            }

            public int OnDefaultDeviceChanged(int flow, int role, string pwstrDefaultDeviceId)
            {
                try
                {
                    if ((flow == eRender && (role == eMultimedia || role == eConsole)) ||
                        (flow == eCapture && (role == eCommunications || role == eConsole)))
                    {
                        // Rebind on the dedicated MTA worker queue to avoid COM reentrancy/deadlocks.
                        _commandQueue.EnqueueRebindFlow(flow);
                    }
                }
                catch { }
                return 0;
            }

            public int OnPropertyValueChanged(string pwstrDeviceId, PROPERTYKEY key) => 0;
        }

        [DllImport("ole32.dll")]
        private static extern int PropVariantClear(ref PROPVARIANT pvar);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

        private const byte VK_MEDIA_PLAY_PAUSE = 0xB3;
        private const uint KEYEVENTF_KEYUP = 0x0002;
        private static readonly PROPERTYKEY PKEY_Device_FriendlyName = new PROPERTYKEY
        {
            fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
            pid = 14
        };

        internal static readonly Guid SelfEventContext = new Guid("7E4F2C8A-9B31-4D5E-A612-8C3F5B1D9E42");

        // All CoreAudio COM references below are owned exclusively by _commandQueue's dedicated MTA worker thread.
        private static IMMDeviceEnumerator _enumerator;
        private static IMMDevice _renderDevice;
        private static IAudioEndpointVolume _renderVolume;
        private static IMMDevice _captureDevice;
        private static IAudioEndpointVolume _captureVolume;

        private static EndpointVolumeCallbackSink _renderVolumeCallback;
        private static EndpointVolumeCallbackSink _captureVolumeCallback;
        private static DeviceNotificationClientSink _notificationClient;

        private static bool _isMonitoring;
        private static string _cachedOutputDeviceName = "";
        private static long _comActivationCount;
        private static readonly Dictionary<string, string> _knownEndpointNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, bool> _endpointActiveStates = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        private static readonly AudioCommandQueue _commandQueue = new AudioCommandQueue(
            new AudioCommandBackend
            {
                StartMonitoring = StartMonitoringWorker,
                StopMonitoring = StopMonitoringWorker,
                Refresh = RefreshSnapshotWorker,
                RebindFlow = RebindEndpointsForFlowWorker,
                SetVolume = SetVolumeWorker,
                SetMute = SetMuteWorker,
                SetMicMute = SetMicMuteWorker,
                TryReadVolume = TryReadVolumeWorker,
                TryReadMicMute = TryReadMicMuteWorker,
                ProcessEndpointChange = ProcessEndpointChangeWorker,
                OnVolumeChanged = (vol, muted) =>
                    UiExceptionGuard.RaiseSafely("AudioVolumeController.VolumeChanged", VolumeChanged, vol, muted),
                OnMicMuteChanged = muted =>
                    UiExceptionGuard.RaiseSafely("AudioVolumeController.MicMuteChanged", MicMuteChanged, muted),
                OnDefaultOutputDeviceChanged = deviceName =>
                    UiExceptionGuard.RaiseSafely("AudioVolumeController.DefaultOutputDeviceChanged", DefaultOutputDeviceChanged, deviceName),
                OnEndpointChanged = evt =>
                    UiExceptionGuard.RaiseSafely("AudioVolumeController.AudioEndpointChanged", AudioEndpointChanged, evt),
                OnRebindCompleted = result =>
                    DispatchReboundEndpoints(
                        result.Flow,
                        result.OutputDeviceName,
                        result.HasVolume,
                        result.VolumePercent,
                        result.IsMuted,
                        result.HasMicMute,
                        result.IsMicMuted),
                OnError = (stage, ex) => UiExceptionGuard.LogException(stage, ex)
            },
            workerThreadName: "IslandOS.CoreAudioMtaWorker");

        internal static bool IsSelfEventContext(Guid eventContext) => eventContext == SelfEventContext;

        public static long ComActivationCount => Interlocked.Read(ref _comActivationCount);

        public static event Action<int, bool> VolumeChanged;
        public static event Action<bool> MicMuteChanged;
        public static event Action<string> DefaultOutputDeviceChanged;
        public static event Action<AudioEndpointChangeEvent> AudioEndpointChanged;

        private static readonly MonitorLifecycleState _lifecycle = new MonitorLifecycleState();

        public static void StartMonitoring()
        {
            _commandQueue.EnqueueStartMonitoring();
        }

        public static void StopMonitoring()
        {
            _commandQueue.EnqueueStopMonitoring();
        }

        private static AudioStateSnapshot StartMonitoringWorker()
        {
            if (!_isMonitoring)
            {
                _lifecycle.TryStart();
                _isMonitoring = true;

                try
                {
                    EnsureEnumeratorWorker();
                    if (_enumerator != null && _notificationClient == null)
                    {
                        _notificationClient = new DeviceNotificationClientSink();
                        _enumerator.RegisterEndpointNotificationCallback(_notificationClient);
                    }

                    BindRenderEndpointWorker(registerCallback: true);
                    BindCaptureEndpointWorker(registerCallback: true);
                }
                catch
                {
                    // Safe fallback: future device changes or on-demand System tab opens will re-initialize.
                }
            }

            return ReadCurrentSnapshotWorker();
        }

        private static void StopMonitoringWorker()
        {
            _lifecycle.TryStop();
            _isMonitoring = false;
            ReleaseRenderEndpointWorker();
            ReleaseCaptureEndpointWorker();

            if (_enumerator != null && _notificationClient != null)
            {
                try { _enumerator.UnregisterEndpointNotificationCallback(_notificationClient); } catch { }
            }
            _notificationClient = null;

            SafeRelease(_enumerator);
            _enumerator = null;
            _cachedOutputDeviceName = "";
            _knownEndpointNames.Clear();
            _endpointActiveStates.Clear();
        }

        private static AudioStateSnapshot RefreshSnapshotWorker()
        {
            if (_renderDevice == null || _renderVolume == null)
            {
                BindRenderEndpointWorker(registerCallback: _isMonitoring);
            }
            if (_captureDevice == null || _captureVolume == null)
            {
                BindCaptureEndpointWorker(registerCallback: _isMonitoring);
            }

            return ReadCurrentSnapshotWorker();
        }

        private static AudioStateSnapshot ReadCurrentSnapshotWorker()
        {
            if (string.IsNullOrWhiteSpace(_cachedOutputDeviceName) && _renderDevice != null)
            {
                _cachedOutputDeviceName = ReadFriendlyNameWorker(_renderDevice);
            }

            var vol = TryReadVolumeWorker();
            var mic = TryReadMicMuteWorker();

            return new AudioStateSnapshot
            {
                HasVolume = vol.Success,
                VolumePercent = vol.Percent,
                IsMuted = vol.IsMuted,
                HasMicMute = mic.Success,
                IsMicMuted = mic.IsMuted,
                OutputDeviceName = _cachedOutputDeviceName ?? ""
            };
        }

        [UnconditionalSuppressMessage(
            "Trimming",
            "IL2072",
            Justification = "CoreAudio MMDeviceEnumerator is activated from its Windows COM CLSID with BuiltInComInteropSupport=true; all managed COM interfaces and callback sinks are explicitly preserved via DynamicDependency.")]
        [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(IMMDeviceEnumerator))]
        [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(IMMNotificationClient))]
        [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(IMMDevice))]
        [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(IPropertyStore))]
        [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(IAudioEndpointVolumeCallback))]
        [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(IAudioEndpointVolume))]
        [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(EndpointVolumeCallbackSink))]
        [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(DeviceNotificationClientSink))]
        private static void EnsureEnumeratorWorker()
        {
            if (_enumerator != null) return;
            try
            {
                Type enumType = Type.GetTypeFromCLSID(CLSID_MMDeviceEnumerator);
                if (enumType == null) return;

                _enumerator = Activator.CreateInstance(enumType) as IMMDeviceEnumerator;
                if (_enumerator != null)
                {
                    Interlocked.Increment(ref _comActivationCount);
                }
            }
            catch
            {
                _enumerator = null;
            }
        }

        private static void BindRenderEndpointWorker(bool registerCallback)
        {
            ReleaseRenderEndpointWorker();
            EnsureEnumeratorWorker();
            if (_enumerator == null) return;

            try
            {
                int hr = _enumerator.GetDefaultAudioEndpoint(eRender, eMultimedia, out IMMDevice device);
                if (hr != 0 || device == null)
                {
                    hr = _enumerator.GetDefaultAudioEndpoint(eRender, eConsole, out device);
                }
                if (hr != 0 || device == null) return;

                _renderDevice = device;
                _cachedOutputDeviceName = ReadFriendlyNameWorker(device);
                CacheEndpointMetadataWorker(device, _cachedOutputDeviceName, isActive: true);

                Guid iid = IID_IAudioEndpointVolume;
                hr = device.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out object volObj);
                if (hr != 0 || volObj is not IAudioEndpointVolume vol) return;

                _renderVolume = vol;
                if (registerCallback && _isMonitoring)
                {
                    _renderVolumeCallback = new EndpointVolumeCallbackSink(isCapture: false);
                    _renderVolume.RegisterControlChangeNotify(_renderVolumeCallback);
                }
            }
            catch
            {
                ReleaseRenderEndpointWorker();
            }
        }

        private static void BindCaptureEndpointWorker(bool registerCallback)
        {
            ReleaseCaptureEndpointWorker();
            EnsureEnumeratorWorker();
            if (_enumerator == null) return;

            try
            {
                int hr = _enumerator.GetDefaultAudioEndpoint(eCapture, eCommunications, out IMMDevice device);
                if (hr != 0 || device == null)
                {
                    hr = _enumerator.GetDefaultAudioEndpoint(eCapture, eConsole, out device);
                }
                if (hr != 0 || device == null) return;

                _captureDevice = device;
                CacheEndpointMetadataWorker(device, ReadFriendlyNameWorker(device), isActive: true);

                Guid iid = IID_IAudioEndpointVolume;
                hr = device.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out object volObj);
                if (hr != 0 || volObj is not IAudioEndpointVolume vol) return;

                _captureVolume = vol;
                if (registerCallback && _isMonitoring)
                {
                    _captureVolumeCallback = new EndpointVolumeCallbackSink(isCapture: true);
                    _captureVolume.RegisterControlChangeNotify(_captureVolumeCallback);
                }
            }
            catch
            {
                ReleaseCaptureEndpointWorker();
            }
        }

        private static void ReleaseRenderEndpointWorker()
        {
            if (_renderVolume != null && _renderVolumeCallback != null)
            {
                try { _renderVolume.UnregisterControlChangeNotify(_renderVolumeCallback); } catch { }
            }
            _renderVolumeCallback = null;
            SafeRelease(_renderVolume);
            _renderVolume = null;
            SafeRelease(_renderDevice);
            _renderDevice = null;
        }

        private static void ReleaseCaptureEndpointWorker()
        {
            if (_captureVolume != null && _captureVolumeCallback != null)
            {
                try { _captureVolume.UnregisterControlChangeNotify(_captureVolumeCallback); } catch { }
            }
            _captureVolumeCallback = null;
            SafeRelease(_captureVolume);
            _captureVolume = null;
            SafeRelease(_captureDevice);
            _captureDevice = null;
        }

        private static AudioRebindResult RebindEndpointsForFlowWorker(int flow)
        {
            string newDeviceName = null;
            bool hasVolume = false;
            int volPercent = 0;
            bool volMuted = false;
            bool hasMic = false;
            bool micMuted = false;

            if (!_isMonitoring)
            {
                return new AudioRebindResult { Flow = flow };
            }

            if (flow == eRender)
            {
                BindRenderEndpointWorker(registerCallback: true);
                newDeviceName = _cachedOutputDeviceName;
                if (_renderVolume != null)
                {
                    try
                    {
                        if (_renderVolume.GetMasterVolumeLevelScalar(out float scalar) == 0)
                        {
                            _renderVolume.GetMute(out volMuted);
                            volPercent = (int)Math.Clamp(Math.Round(scalar * 100.0f), 0, 100);
                            hasVolume = true;
                        }
                    }
                    catch { }
                }
            }
            else if (flow == eCapture)
            {
                BindCaptureEndpointWorker(registerCallback: true);
                if (_captureVolume != null)
                {
                    try
                    {
                        if (_captureVolume.GetMute(out micMuted) == 0)
                        {
                            hasMic = true;
                        }
                    }
                    catch { }
                }
            }

            return new AudioRebindResult
            {
                Flow = flow,
                OutputDeviceName = newDeviceName,
                HasVolume = hasVolume,
                VolumePercent = volPercent,
                IsMuted = volMuted,
                HasMicMute = hasMic,
                IsMicMuted = micMuted
            };
        }

        internal static void DispatchReboundEndpoints(
            int flow,
            string newDeviceName,
            bool hasVolume,
            int volPercent,
            bool volMuted,
            bool hasMic,
            bool micMuted,
            Action<string, Exception> logger = null)
        {
            if (flow == eRender)
            {
                if (!string.IsNullOrWhiteSpace(newDeviceName))
                {
                    UiExceptionGuard.RaiseSafely(
                        "AudioVolumeController.DefaultOutputDeviceChanged",
                        DefaultOutputDeviceChanged,
                        newDeviceName,
                        logger);
                }
                if (hasVolume)
                {
                    UiExceptionGuard.RaiseSafely(
                        "AudioVolumeController.VolumeChanged",
                        VolumeChanged,
                        volPercent,
                        volMuted,
                        logger);
                }
            }
            else if (flow == eCapture && hasMic)
            {
                UiExceptionGuard.RaiseSafely(
                    "AudioVolumeController.MicMuteChanged",
                    MicMuteChanged,
                    micMuted,
                    logger);
            }
        }

        private static void CacheEndpointMetadataWorker(IMMDevice device, string friendlyName, bool isActive)
        {
            if (device == null) return;
            try
            {
                if (device.GetId(out string deviceId) == 0 && !string.IsNullOrWhiteSpace(deviceId))
                {
                    if (!string.IsNullOrWhiteSpace(friendlyName))
                    {
                        _knownEndpointNames[deviceId] = friendlyName;
                    }
                    _endpointActiveStates[deviceId] = isActive;
                }
            }
            catch { }
        }

        private static AudioEndpointChangeEvent? ProcessEndpointChangeWorker(AudioEndpointChangeWorkItem item)
        {
            if (!_isMonitoring || string.IsNullOrWhiteSpace(item.DeviceId))
            {
                return null;
            }

            bool isConnected = item.Kind switch
            {
                AudioEndpointChangeKind.Added => true,
                AudioEndpointChangeKind.Removed => false,
                AudioEndpointChangeKind.StateChanged => item.NewState == DEVICE_STATE_ACTIVE,
                _ => false
            };

            if (_endpointActiveStates.TryGetValue(item.DeviceId, out bool prevActive) && prevActive == isConnected)
            {
                return null;
            }

            if (item.Kind == AudioEndpointChangeKind.Removed)
            {
                _endpointActiveStates.Remove(item.DeviceId);
            }
            else
            {
                _endpointActiveStates[item.DeviceId] = isConnected;
            }

            string friendlyName = "";
            if (_enumerator != null)
            {
                IMMDevice device = null;
                try
                {
                    if (_enumerator.GetDevice(item.DeviceId, out device) == 0 && device != null)
                    {
                        friendlyName = ReadFriendlyNameWorker(device);
                    }
                }
                catch { }
                finally
                {
                    SafeRelease(device);
                }
            }

            if (!string.IsNullOrWhiteSpace(friendlyName))
            {
                _knownEndpointNames[item.DeviceId] = friendlyName;
            }
            else if (_knownEndpointNames.TryGetValue(item.DeviceId, out string cachedName))
            {
                friendlyName = cachedName;
            }

            if (item.Kind == AudioEndpointChangeKind.Removed)
            {
                _knownEndpointNames.Remove(item.DeviceId);
            }

            return new AudioEndpointChangeEvent
            {
                DeviceId = item.DeviceId,
                DeviceName = string.IsNullOrWhiteSpace(friendlyName) ? "Audio Device" : friendlyName,
                IsConnected = isConnected
            };
        }

        private static string ReadFriendlyNameWorker(IMMDevice device)
        {
            if (device == null) return "";
            IPropertyStore store = null;
            PROPVARIANT pv = default;
            try
            {
                if (device.OpenPropertyStore(0 /* STGM_READ */, out store) != 0 || store == null)
                    return "";

                var key = PKEY_Device_FriendlyName;
                if (store.GetValue(ref key, out pv) == 0 && pv.vt == 31 /* VT_LPWSTR */ && pv.pwszVal != IntPtr.Zero)
                {
                    return Marshal.PtrToStringUni(pv.pwszVal) ?? "";
                }
                return "";
            }
            catch
            {
                return "";
            }
            finally
            {
                try { PropVariantClear(ref pv); } catch { }
                SafeRelease(store);
            }
        }

        private static void SafeRelease(object comObj)
        {
            if (!OperatingSystem.IsWindows()) return;
            try
            {
                if (comObj != null && Marshal.IsComObject(comObj))
                    Marshal.ReleaseComObject(comObj);
            }
            catch { }
        }

        private static (bool Success, int Percent, bool IsMuted) TryReadVolumeWorker()
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    if (_renderVolume == null)
                        BindRenderEndpointWorker(registerCallback: _isMonitoring);
                    if (_renderVolume == null) return (false, 0, false);

                    if (_renderVolume.GetMasterVolumeLevelScalar(out float scalar) == 0)
                    {
                        _renderVolume.GetMute(out bool muted);
                        int percent = (int)Math.Clamp(Math.Round(scalar * 100.0f), 0, 100);
                        return (true, percent, muted);
                    }
                }
                catch { }

                // Endpoint invalidated or driver reset: drop cached render endpoint and retry once.
                ReleaseRenderEndpointWorker();
            }
            return (false, 0, false);
        }

        private static bool SetVolumeWorker(int percent)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    if (_renderVolume == null)
                        BindRenderEndpointWorker(registerCallback: _isMonitoring);
                    if (_renderVolume == null) return false;

                    float scalar = Math.Clamp(percent, 0, 100) / 100.0f;
                    Guid ctx = SelfEventContext;
                    int hr = _renderVolume.SetMasterVolumeLevelScalar(scalar, ref ctx);
                    if (hr == 0)
                    {
                        if (percent > 0)
                        {
                            Guid unmuteCtx = SelfEventContext;
                            _renderVolume.SetMute(false, ref unmuteCtx);
                        }
                        return true;
                    }
                }
                catch { }

                ReleaseRenderEndpointWorker();
            }
            return false;
        }

        private static bool SetMuteWorker(bool mute)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    if (_renderVolume == null)
                        BindRenderEndpointWorker(registerCallback: _isMonitoring);
                    if (_renderVolume == null) return false;

                    Guid ctx = SelfEventContext;
                    if (_renderVolume.SetMute(mute, ref ctx) == 0)
                        return true;
                }
                catch { }

                ReleaseRenderEndpointWorker();
            }
            return false;
        }

        private static (bool Success, bool IsMuted) TryReadMicMuteWorker()
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    if (_captureVolume == null)
                        BindCaptureEndpointWorker(registerCallback: _isMonitoring);
                    if (_captureVolume == null) return (false, false);

                    if (_captureVolume.GetMute(out bool isMuted) == 0)
                        return (true, isMuted);
                }
                catch { }

                ReleaseCaptureEndpointWorker();
            }
            return (false, false);
        }

        private static bool SetMicMuteWorker(bool mute)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    if (_captureVolume == null)
                        BindCaptureEndpointWorker(registerCallback: _isMonitoring);
                    if (_captureVolume == null) return false;

                    Guid ctx = SelfEventContext;
                    if (_captureVolume.SetMute(mute, ref ctx) == 0)
                        return true;
                }
                catch { }

                ReleaseCaptureEndpointWorker();
            }
            return false;
        }

        public static bool TryGetVolume(out int percent, out bool isMuted)
        {
            return _commandQueue.TryGetVolume(out percent, out isMuted);
        }

        public static bool TrySetVolume(int percent)
        {
            return _commandQueue.TrySetVolume(percent);
        }

        public static bool TrySetMute(bool mute)
        {
            return _commandQueue.TrySetMute(mute);
        }

        public static string GetDefaultOutputDeviceName()
        {
            return _commandQueue.GetDefaultOutputDeviceName();
        }

        public static bool TryGetMicMute(out bool isMuted)
        {
            return _commandQueue.TryGetMicMute(out isMuted);
        }

        public static bool TrySetMicMute(bool mute)
        {
            return _commandQueue.TrySetMicMute(mute);
        }

        [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(IMMDeviceEnumerator))]
        [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(IMMDeviceCollection))]
        [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(IMMDevice))]
        [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(IAudioEndpointVolume))]
        public static List<AudioCaptureDeviceInfo> GetActiveCaptureDevices()
        {
            var results = new List<AudioCaptureDeviceInfo>();
            if (!OperatingSystem.IsWindows()) return results;
            IMMDeviceEnumerator enumerator = null;
            IMMDevice defaultDevice = null;
            IntPtr collectionPtr = IntPtr.Zero;
            IMMDeviceCollection collection = null;
            try
            {
                Type enumType = Type.GetTypeFromCLSID(CLSID_MMDeviceEnumerator);
                if (enumType == null) return results;
                enumerator = Activator.CreateInstance(enumType) as IMMDeviceEnumerator;
                if (enumerator == null) return results;

                string defaultId = "";
                if (enumerator.GetDefaultAudioEndpoint(eCapture, eConsole, out defaultDevice) == 0 && defaultDevice != null)
                {
                    if (defaultDevice.GetId(out string dId) == 0 && !string.IsNullOrWhiteSpace(dId))
                    {
                        defaultId = dId;
                    }
                }

                if (enumerator.EnumAudioEndpoints(eCapture, (int)DEVICE_STATE_ACTIVE, out collectionPtr) != 0 || collectionPtr == IntPtr.Zero)
                {
                    return results;
                }

                collection = Marshal.GetObjectForIUnknown(collectionPtr) as IMMDeviceCollection;
                if (collection == null || collection.GetCount(out uint count) != 0)
                {
                    return results;
                }

                Guid volIid = IID_IAudioEndpointVolume;
                for (uint i = 0; i < count; i++)
                {
                    IMMDevice dev = null;
                    IAudioEndpointVolume vol = null;
                    try
                    {
                        if (collection.Item(i, out dev) != 0 || dev == null) continue;
                        if (dev.GetId(out string devId) != 0 || string.IsNullOrWhiteSpace(devId)) continue;

                        string name = ReadFriendlyNameWorker(dev);
                        if (string.IsNullOrWhiteSpace(name)) name = "Microphone";

                        bool isMuted = false;
                        if (dev.Activate(ref volIid, CLSCTX_ALL, IntPtr.Zero, out object volObj) == 0 && volObj is IAudioEndpointVolume endpointVol)
                        {
                            vol = endpointVol;
                            _ = vol.GetMute(out isMuted);
                        }

                        bool isDefault = !string.IsNullOrEmpty(defaultId) &&
                                         string.Equals(devId, defaultId, StringComparison.OrdinalIgnoreCase);

                        results.Add(new AudioCaptureDeviceInfo(devId, name, isDefault, isMuted));
                    }
                    catch { }
                    finally
                    {
                        SafeRelease(vol);
                        SafeRelease(dev);
                    }
                }
            }
            catch { }
            finally
            {
                SafeRelease(collection);
                if (collectionPtr != IntPtr.Zero)
                {
                    try { Marshal.Release(collectionPtr); } catch { }
                }
                SafeRelease(defaultDevice);
                SafeRelease(enumerator);
            }
            return results;
        }

        public static void SendMediaPlayPauseKey()
        {
            try
            {
                keybd_event(VK_MEDIA_PLAY_PAUSE, 0, 0, UIntPtr.Zero);
                keybd_event(VK_MEDIA_PLAY_PAUSE, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
            }
            catch { }
        }
    }

    public static class BrightnessController
    {
        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint FILE_SHARE_READ = 0x00000001;
        private const uint FILE_SHARE_WRITE = 0x00000002;
        private const uint OPEN_EXISTING = 3;
        private const uint IOCTL_VIDEO_QUERY_DISPLAY_BRIGHTNESS = 0x00230498;
        private const uint IOCTL_VIDEO_SET_DISPLAY_BRIGHTNESS = 0x0023049C;
        private const uint DEVICE_NOTIFY_WINDOW_HANDLE = 0x00000000;

        // GUID_DEVICE_POWER_POLICY_VIDEO_BRIGHTNESS
        public static readonly Guid GUID_VIDEO_BRIGHTNESS = new Guid("aded5e82-b909-4619-9949-f5d71dac0bcb");

        [StructLayout(LayoutKind.Sequential)]
        private struct POWERBROADCAST_SETTING
        {
            public Guid PowerSetting;
            public uint DataLength;
            public byte Data;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DISPLAY_BRIGHTNESS
        {
            public byte ucDisplayPolicy;
            public byte ucACBrightness;
            public byte ucDCBrightness;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct PHYSICAL_MONITOR
        {
            public IntPtr hPhysicalMonitor;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string szPhysicalMonitorDescription;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr RegisterPowerSettingNotification(IntPtr hRecipient, ref Guid PowerSettingGuid, uint Flags);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnregisterPowerSettingNotification(IntPtr Handle);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateFile(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeviceIoControl(
            IntPtr hDevice,
            uint dwIoControlCode,
            IntPtr lpInBuffer,
            uint nInBufferSize,
            out DISPLAY_BRIGHTNESS lpOutBuffer,
            uint nOutBufferSize,
            out uint lpBytesReturned,
            IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeviceIoControl(
            IntPtr hDevice,
            uint dwIoControlCode,
            ref DISPLAY_BRIGHTNESS lpInBuffer,
            uint nInBufferSize,
            IntPtr lpOutBuffer,
            uint nOutBufferSize,
            out uint lpBytesReturned,
            IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

        [DllImport("dxva2.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, out uint pdwNumberOfPhysicalMonitors);

        [DllImport("dxva2.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, uint dwPhysicalMonitorArraySize, [Out] PHYSICAL_MONITOR[] pPhysicalMonitorArray);

        [DllImport("dxva2.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetMonitorBrightness(IntPtr hMonitor, out uint pdwMinimumBrightness, out uint pdwCurrentBrightness, out uint pdwMaximumBrightness);

        [DllImport("dxva2.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetMonitorBrightness(IntPtr hMonitor, uint dwNewBrightness);

        [DllImport("dxva2.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DestroyPhysicalMonitors(uint dwPhysicalMonitorArraySize, [In] PHYSICAL_MONITOR[] pPhysicalMonitorArray);

        private static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);
        private static volatile bool _lcdSupported = true;
        private static long _lcdQueryCount;
        private static readonly ConcurrentDictionary<IntPtr, (uint Min, uint Max)> _ddcBoundsCache = new ConcurrentDictionary<IntPtr, (uint Min, uint Max)>();

        public static long LcdQueryCount => Interlocked.Read(ref _lcdQueryCount);

        internal interface IBrightnessPlatform
        {
            IntPtr CreateLcdHandle(uint desiredAccess);
            bool QueryLcdBrightness(IntPtr hLcd, out byte displayPolicy, out byte acBrightness, out byte dcBrightness);
            bool SetLcdBrightness(IntPtr hLcd, byte displayPolicy, byte acBrightness, byte dcBrightness);
            void CloseLcdHandle(IntPtr hLcd);
            IntPtr GetMonitorFromWindow(IntPtr hwnd);
            bool TryOpenPhysicalMonitor(IntPtr hMonitor, out IntPtr[] physicalMonitors);
            bool GetDdcBrightness(IntPtr hPhysicalMonitor, out uint min, out uint current, out uint max);
            bool SetDdcBrightness(IntPtr hPhysicalMonitor, uint newBrightness);
            void ClosePhysicalMonitors(IntPtr[] physicalMonitors);
        }

        private sealed class Win32BrightnessPlatform : IBrightnessPlatform
        {
            public IntPtr CreateLcdHandle(uint desiredAccess)
            {
                return CreateFile(@"\\.\LCD", desiredAccess, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            }

            public bool QueryLcdBrightness(IntPtr hLcd, out byte displayPolicy, out byte acBrightness, out byte dcBrightness)
            {
                if (DeviceIoControl(hLcd, IOCTL_VIDEO_QUERY_DISPLAY_BRIGHTNESS, IntPtr.Zero, 0,
                    out DISPLAY_BRIGHTNESS db, (uint)Marshal.SizeOf<DISPLAY_BRIGHTNESS>(), out _, IntPtr.Zero))
                {
                    displayPolicy = db.ucDisplayPolicy;
                    acBrightness = db.ucACBrightness;
                    dcBrightness = db.ucDCBrightness;
                    return true;
                }

                displayPolicy = 0;
                acBrightness = 0;
                dcBrightness = 0;
                return false;
            }

            public bool SetLcdBrightness(IntPtr hLcd, byte displayPolicy, byte acBrightness, byte dcBrightness)
            {
                var db = new DISPLAY_BRIGHTNESS
                {
                    ucDisplayPolicy = displayPolicy,
                    ucACBrightness = acBrightness,
                    ucDCBrightness = dcBrightness
                };
                return DeviceIoControl(hLcd, IOCTL_VIDEO_SET_DISPLAY_BRIGHTNESS, ref db, (uint)Marshal.SizeOf<DISPLAY_BRIGHTNESS>(),
                    IntPtr.Zero, 0, out _, IntPtr.Zero);
            }

            public void CloseLcdHandle(IntPtr hLcd)
            {
                CloseHandle(hLcd);
            }

            public IntPtr GetMonitorFromWindow(IntPtr hwnd)
            {
                return MonitorFromWindow(hwnd, 1 /* MONITOR_DEFAULTTOPRIMARY */);
            }

            public bool TryOpenPhysicalMonitor(IntPtr hMonitor, out IntPtr[] physicalMonitors)
            {
                physicalMonitors = null;
                if (hMonitor == IntPtr.Zero || !GetNumberOfPhysicalMonitorsFromHMONITOR(hMonitor, out uint count) || count == 0)
                {
                    return false;
                }

                var mons = new PHYSICAL_MONITOR[count];
                if (!GetPhysicalMonitorsFromHMONITOR(hMonitor, count, mons))
                {
                    return false;
                }

                var handles = new IntPtr[count];
                for (int i = 0; i < count; i++)
                {
                    handles[i] = mons[i].hPhysicalMonitor;
                }
                physicalMonitors = handles;
                return true;
            }

            public bool GetDdcBrightness(IntPtr hPhysicalMonitor, out uint min, out uint current, out uint max)
            {
                return GetMonitorBrightness(hPhysicalMonitor, out min, out current, out max);
            }

            public bool SetDdcBrightness(IntPtr hPhysicalMonitor, uint newBrightness)
            {
                return SetMonitorBrightness(hPhysicalMonitor, newBrightness);
            }

            public void ClosePhysicalMonitors(IntPtr[] physicalMonitors)
            {
                if (physicalMonitors == null || physicalMonitors.Length == 0) return;
                var mons = new PHYSICAL_MONITOR[physicalMonitors.Length];
                for (int i = 0; i < physicalMonitors.Length; i++)
                {
                    mons[i].hPhysicalMonitor = physicalMonitors[i];
                }
                DestroyPhysicalMonitors((uint)mons.Length, mons);
            }
        }

        private static readonly IBrightnessPlatform _defaultPlatform = new Win32BrightnessPlatform();
        private static IBrightnessPlatform _platform = _defaultPlatform;

        internal static bool IsLcdSupported => _lcdSupported;

        internal static void ResetStateForTests(IBrightnessPlatform platform = null)
        {
            _platform = platform ?? _defaultPlatform;
            _lcdSupported = true;
            Interlocked.Exchange(ref _lcdQueryCount, 0);
            _ddcBoundsCache.Clear();
        }

        public static IntPtr RegisterBrightnessNotification(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return IntPtr.Zero;
            try
            {
                Guid guid = GUID_VIDEO_BRIGHTNESS;
                return RegisterPowerSettingNotification(hwnd, ref guid, DEVICE_NOTIFY_WINDOW_HANDLE);
            }
            catch
            {
                return IntPtr.Zero;
            }
        }

        public static void UnregisterBrightnessNotification(IntPtr handle)
        {
            if (handle == IntPtr.Zero) return;
            try
            {
                UnregisterPowerSettingNotification(handle);
            }
            catch { }
        }

        public static bool TryParsePowerBroadcastBrightness(IntPtr lParam, out int percent)
        {
            percent = -1;
            if (lParam == IntPtr.Zero) return false;
            try
            {
                var setting = Marshal.PtrToStructure<POWERBROADCAST_SETTING>(lParam);
                if (setting.PowerSetting == GUID_VIDEO_BRIGHTNESS && setting.DataLength >= 4)
                {
                    int dataOffset = (int)Marshal.OffsetOf<POWERBROADCAST_SETTING>(nameof(POWERBROADCAST_SETTING.Data));
                    int rawValue = Marshal.ReadInt32(lParam, dataOffset);
                    percent = Math.Clamp(rawValue, 0, 100);
                    return true;
                }
            }
            catch { }
            return false;
        }

        public static bool TryGetBrightness(IntPtr hwnd, out int percent, bool allowDdcFallback = false)
        {
            percent = -1;
            var platform = _platform;

            // 1. Fast path: \\.\LCD (works on all Windows laptops & tablets in < 1ms)
            if (_lcdSupported)
            {
                Interlocked.Increment(ref _lcdQueryCount);
                IntPtr hLcd = platform.CreateLcdHandle(GENERIC_READ);
                if (hLcd != IntPtr.Zero && hLcd != INVALID_HANDLE_VALUE)
                {
                    try
                    {
                        if (platform.QueryLcdBrightness(hLcd, out byte policy, out byte ac, out byte dc))
                        {
                            // ucDisplayPolicy: 1 = AC, 2 = DC, 3 = Both
                            byte val = (policy == 2) ? dc : ac;
                            percent = Math.Clamp((int)val, 0, 100);
                            return true;
                        }
                    }
                    catch { }
                    finally
                    {
                        platform.CloseLcdHandle(hLcd);
                    }
                }
                else
                {
                    _lcdSupported = false;
                }
            }

            // 2. Fallback: External monitor DDC/CI (only when explicitly requested, e.g. off UI thread)
            if (allowDdcFallback && hwnd != IntPtr.Zero)
            {
                try
                {
                    IntPtr hMon = platform.GetMonitorFromWindow(hwnd);
                    if (hMon != IntPtr.Zero && platform.TryOpenPhysicalMonitor(hMon, out IntPtr[] mons) && mons != null && mons.Length > 0)
                    {
                        try
                        {
                            if (platform.GetDdcBrightness(mons[0], out uint min, out uint cur, out uint max) && max > min)
                            {
                                _ddcBoundsCache[hMon] = (min, max);
                                percent = (int)Math.Clamp(Math.Round((cur - min) * 100.0 / (max - min)), 0, 100);
                                return true;
                            }
                        }
                        finally
                        {
                            platform.ClosePhysicalMonitors(mons);
                        }
                    }
                }
                catch { }
            }

            return false;
        }

        public static bool TrySetBrightness(IntPtr hwnd, int percent)
        {
            byte clamped = (byte)Math.Clamp(percent, 0, 100);
            var platform = _platform;

            // 1. Try \\.\LCD first (skip when already known unsupported on desktop/external-only displays)
            if (_lcdSupported)
            {
                IntPtr hLcd = platform.CreateLcdHandle(GENERIC_READ | GENERIC_WRITE);
                if (hLcd != IntPtr.Zero && hLcd != INVALID_HANDLE_VALUE)
                {
                    try
                    {
                        // ucDisplayPolicy: 3 = Both AC & DC
                        if (platform.SetLcdBrightness(hLcd, 3, clamped, clamped))
                        {
                            _lcdSupported = true;
                            return true;
                        }
                    }
                    catch { }
                    finally
                    {
                        platform.CloseLcdHandle(hLcd);
                    }
                }
                else
                {
                    _lcdSupported = false;
                }
            }

            // 2. Fallback: External monitor DDC/CI
            if (hwnd != IntPtr.Zero)
            {
                IntPtr hMon = IntPtr.Zero;
                try
                {
                    hMon = platform.GetMonitorFromWindow(hwnd);
                    if (hMon != IntPtr.Zero && platform.TryOpenPhysicalMonitor(hMon, out IntPtr[] mons) && mons != null && mons.Length > 0)
                    {
                        try
                        {
                            if (!_ddcBoundsCache.TryGetValue(hMon, out var bounds))
                            {
                                if (!platform.GetDdcBrightness(mons[0], out uint min, out _, out uint max) || max <= min)
                                {
                                    return false;
                                }
                                bounds = (min, max);
                                _ddcBoundsCache[hMon] = bounds;
                            }

                            uint target = bounds.Min + (uint)Math.Round(clamped / 100.0 * (bounds.Max - bounds.Min));
                            if (platform.SetDdcBrightness(mons[0], target))
                            {
                                return true;
                            }

                            // Evict stale bounds (e.g. monitor disconnected or HMONITOR reassigned) so next write re-queries.
                            _ddcBoundsCache.TryRemove(hMon, out _);
                            return false;
                        }
                        finally
                        {
                            platform.ClosePhysicalMonitors(mons);
                        }
                    }
                }
                catch
                {
                    if (hMon != IntPtr.Zero)
                    {
                        _ddcBoundsCache.TryRemove(hMon, out _);
                    }
                }
            }

            return false;
        }
    }

    internal sealed class BrightnessWriteCoalescer
    {
        private readonly object _lock = new object();
        private readonly Func<int, bool> _writeAction;
        private readonly Action<int> _onWriteSucceeded;
        private readonly Action<int, long> _onWriteFailedNoPending;

        private bool _hasPending;
        private int _pendingPercent;
        private long _pendingVersion;
        private long _latestVersion;
        private bool _workerActive;
        private TaskCompletionSource<bool> _idleTcs;

        public BrightnessWriteCoalescer(
            Func<int, bool> writeAction,
            Action<int> onWriteSucceeded = null,
            Action<int, long> onWriteFailedNoPending = null)
        {
            _writeAction = writeAction ?? throw new ArgumentNullException(nameof(writeAction));
            _onWriteSucceeded = onWriteSucceeded;
            _onWriteFailedNoPending = onWriteFailedNoPending;
        }

        public bool IsWriteInFlight
        {
            get
            {
                lock (_lock)
                {
                    return _workerActive || _hasPending;
                }
            }
        }

        public long LatestVersion
        {
            get
            {
                lock (_lock)
                {
                    return _latestVersion;
                }
            }
        }

        public long Enqueue(int percent)
        {
            int clamped = Math.Clamp(percent, 0, 100);
            bool startWorker = false;
            long version;

            lock (_lock)
            {
                version = ++_latestVersion;
                _pendingPercent = clamped;
                _pendingVersion = version;
                _hasPending = true;

                if (!_workerActive)
                {
                    _workerActive = true;
                    _idleTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    startWorker = true;
                }
            }

            if (startWorker)
            {
                _ = Task.Run(DrainLoop);
            }

            return version;
        }

        public Task WaitForIdleAsync()
        {
            lock (_lock)
            {
                if (!_workerActive && !_hasPending)
                {
                    return Task.CompletedTask;
                }
                return _idleTcs != null ? _idleTcs.Task : Task.CompletedTask;
            }
        }

        private void DrainLoop()
        {
            while (true)
            {
                int target;
                long version;

                lock (_lock)
                {
                    if (!_hasPending)
                    {
                        _workerActive = false;
                        var tcs = _idleTcs;
                        _idleTcs = null;
                        tcs?.TrySetResult(true);
                        return;
                    }

                    target = _pendingPercent;
                    version = _pendingVersion;
                    _hasPending = false;
                }

                bool ok;
                try
                {
                    ok = _writeAction(target);
                }
                catch
                {
                    ok = false;
                }

                if (ok)
                {
                    try
                    {
                        _onWriteSucceeded?.Invoke(target);
                    }
                    catch { }
                }
                else
                {
                    bool hasNewer;
                    lock (_lock)
                    {
                        hasNewer = _hasPending;
                    }

                    if (!hasNewer)
                    {
                        try
                        {
                            _onWriteFailedNoPending?.Invoke(target, version);
                        }
                        catch { }
                    }
                }
            }
        }
    }

    /// <summary>
    /// Privacy-safe input state monitor for Caps Lock toggles, Num Lock toggles,
    /// typing-burst ticks (only while Caps Lock is ON), foreground window switches,
    /// keyboard layout changes (via <c>SetWinEventHook(EVENT_SYSTEM_FOREGROUND)</c> and <c>GetKeyboardLayout</c>),
    /// and lazy off-thread UI Automation password field detection with Win32 <c>ES_PASSWORD</c> fallback.
    /// Never buffers, stores, transmits, or logs virtual key codes, scan codes, or character data.
    /// </summary>
    public static class InputStateCueMonitor
    {
        private const string WindowClassName = "IslandOS_InputStateCueRawInputWindow";
        private static readonly IntPtr HWND_MESSAGE = new IntPtr(-3);
        private static readonly IntPtr LayoutCheckTimerId = new IntPtr(1);
        private const uint LayoutCheckDelayMs = 60;

        private const uint WM_CLOSE = 0x0010;
        private const uint WM_QUIT = 0x0012;
        private const uint WM_INPUT = 0x00FF;
        private const uint WM_TIMER = 0x0113;

        private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
        private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
        private const uint WINEVENT_SKIPOWNPROCESS = 0x0002;

        private const uint RID_INPUT = 0x10000003;
        internal const uint RIM_TYPEKEYBOARD = InputStateCuePolicy.RIM_TYPEKEYBOARD;
        private const uint RIDEV_REMOVE = 0x00000001;
        private const uint RIDEV_INPUTSINK = 0x00000100;
        private const ushort HID_USAGE_PAGE_GENERIC = 0x01;
        private const ushort HID_USAGE_GENERIC_KEYBOARD = 0x06;
        internal const ushort VK_CAPITAL = InputStateCuePolicy.VK_CAPITAL;
        internal const ushort VK_NUMLOCK = InputStateCuePolicy.VK_NUMLOCK;
        private const int ERROR_CLASS_ALREADY_EXISTS = 1410;
        private const int GWL_STYLE = -16;

        private static readonly Guid CLSID_CUIAutomation = new Guid("ff48dba4-60ef-4201-aa87-54103eef594e");
        private const int UIA_ProcessIdPropertyId = 30002;
        private const int UIA_IsPasswordPropertyId = 30019; // IUIAutomationElement::CurrentIsPassword
        private const int UIA_NativeWindowHandlePropertyId = 30020;

        [StructLayout(LayoutKind.Sequential)]
        private struct RAWINPUTDEVICE
        {
            public ushort usUsagePage;
            public ushort usUsage;
            public uint dwFlags;
            public IntPtr hwndTarget;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RAWINPUTHEADER
        {
            public uint dwType;
            public uint dwSize;
            public IntPtr hDevice;
            public IntPtr wParam;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RAWKEYBOARD
        {
            public ushort MakeCode;
            public ushort Flags;
            public ushort Reserved;
            public ushort VKey;
            public uint Message;
            public uint ExtraInformation;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RAWINPUT_KEYBOARD
        {
            public RAWINPUTHEADER Header;
            public RAWKEYBOARD Keyboard;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WNDCLASSEX
        {
            public uint cbSize;
            public uint style;
            public IntPtr lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public IntPtr hInstance;
            public IntPtr hIcon;
            public IntPtr hCursor;
            public IntPtr hbrBackground;
            public string lpszMenuName;
            public string lpszClassName;
            public IntPtr hIconSm;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MSG
        {
            public IntPtr hwnd;
            public uint message;
            public IntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public int ptX;
            public int ptY;
            public uint lPrivate;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct GUITHREADINFO
        {
            public int cbSize;
            public uint flags;
            public IntPtr hwndActive;
            public IntPtr hwndFocus;
            public IntPtr hwndCapture;
            public IntPtr hwndMenuOwner;
            public IntPtr hwndMoveSize;
            public IntPtr hwndCaret;
            public RECT rcCaret;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct UiaPoint
        {
            public int X;
            public int Y;
        }

        [ComImport]
        [Guid("b32a92b5-bc25-4078-9c08-d7ee95c48e03")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationCacheRequest
        {
            [PreserveSig] int AddProperty(int propertyId);
            [PreserveSig] int AddPattern(int patternId);
            [PreserveSig] int Clone(out IUIAutomationCacheRequest clonedRequest);
            [PreserveSig] int get_TreeScope(out int scope);
            [PreserveSig] int put_TreeScope(int scope);
            [PreserveSig] int get_TreeFilter(out IntPtr filter);
            [PreserveSig] int put_TreeFilter(IntPtr filter);
            [PreserveSig] int get_AutomationElementMode(out int mode);
            [PreserveSig] int put_AutomationElementMode(int mode);
        }

        [ComImport]
        [Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationElement
        {
            [PreserveSig] int SetFocus();
            [PreserveSig] int GetRuntimeId(out IntPtr runtimeId);
            [PreserveSig] int FindFirst(int scope, IntPtr condition, out IUIAutomationElement found);
            [PreserveSig] int FindAll(int scope, IntPtr condition, out IntPtr found);
            [PreserveSig] int FindFirstBuildCache(int scope, IntPtr condition, IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement found);
            [PreserveSig] int FindAllBuildCache(int scope, IntPtr condition, IUIAutomationCacheRequest cacheRequest, out IntPtr found);
            [PreserveSig] int BuildUpdatedCache(IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement updatedElement);
            [PreserveSig] int GetCurrentPropertyValue(int propertyId, [MarshalAs(UnmanagedType.Struct)] out object retVal);
            [PreserveSig] int GetCurrentPropertyValueEx(int propertyId, int ignoreDefaultValue, [MarshalAs(UnmanagedType.Struct)] out object retVal);
            [PreserveSig] int GetCachedPropertyValue(int propertyId, [MarshalAs(UnmanagedType.Struct)] out object retVal);
            [PreserveSig] int GetCachedPropertyValueEx(int propertyId, int ignoreDefaultValue, [MarshalAs(UnmanagedType.Struct)] out object retVal);
        }

        [ComImport]
        [Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomation
        {
            [PreserveSig] int CompareElements(IUIAutomationElement el1, IUIAutomationElement el2, out int areSame);
            [PreserveSig] int CompareRuntimeIds(IntPtr runtimeId1, IntPtr runtimeId2, out int areSame);
            [PreserveSig] int GetRootElement(out IUIAutomationElement root);
            [PreserveSig] int ElementFromHandle(IntPtr hwnd, out IUIAutomationElement element);
            [PreserveSig] int ElementFromPoint(UiaPoint pt, out IUIAutomationElement element);
            [PreserveSig] int GetFocusedElement(out IUIAutomationElement element);
            [PreserveSig] int GetRootElementBuildCache(IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement root);
            [PreserveSig] int ElementFromHandleBuildCache(IntPtr hwnd, IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement element);
            [PreserveSig] int ElementFromPointBuildCache(UiaPoint pt, IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement element);
            [PreserveSig] int GetFocusedElementBuildCache(IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement element);
            [PreserveSig] int CreateTreeWalker(IntPtr pCondition, out IntPtr walker);
            [PreserveSig] int get_ControlViewWalker(out IntPtr walker);
            [PreserveSig] int get_ContentViewWalker(out IntPtr walker);
            [PreserveSig] int get_RawViewWalker(out IntPtr walker);
            [PreserveSig] int get_RawViewCondition(out IntPtr condition);
            [PreserveSig] int get_ControlViewCondition(out IntPtr condition);
            [PreserveSig] int get_ContentViewCondition(out IntPtr condition);
            [PreserveSig] int CreateCacheRequest(out IUIAutomationCacheRequest cacheRequest);
        }

        private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);
        private delegate void WinEventDelegate(
            IntPtr hWinEventHook,
            uint eventType,
            IntPtr hwnd,
            int idObject,
            int idChild,
            uint dwEventThread,
            uint dwmsEventTime);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr GetModuleHandle(string lpModuleName);

        [DllImport("kernel32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint GetCurrentThreadId();

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern ushort RegisterClassEx(ref WNDCLASSEX lpwcx);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnregisterClass(string lpClassName, IntPtr hInstance);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr CreateWindowEx(
            uint dwExStyle,
            string lpClassName,
            string lpWindowName,
            uint dwStyle,
            int x,
            int y,
            int nWidth,
            int nHeight,
            IntPtr hWndParent,
            IntPtr hMenu,
            IntPtr hInstance,
            IntPtr lpParam);

        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DestroyWindow(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr DefWindowProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool TranslateMessage(ref MSG lpMsg);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr DispatchMessage(ref MSG lpMsg);

        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PostThreadMessage(uint idThread, uint Msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern void PostQuitMessage(int nExitCode);

        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool RegisterRawInputDevices(
            [In] RAWINPUTDEVICE[] pRawInputDevices,
            uint uiNumDevices,
            uint cbSize);

        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint GetRawInputData(
            IntPtr hRawInput,
            uint uiCommand,
            ref RAWINPUT_KEYBOARD pData,
            ref uint pcbSize,
            uint cbSizeHeader);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern short GetKeyState(int nVirtKey);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern short GetAsyncKeyState(int vKey);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr GetKeyboardLayout(uint idThread);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr SetWinEventHook(
            uint eventMin,
            uint eventMax,
            IntPtr hmodWinEventProc,
            WinEventDelegate lpfnWinEventProc,
            uint idProcess,
            uint idThread,
            uint dwFlags);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr SetTimer(IntPtr hWnd, IntPtr nIDEvent, uint uElapse, IntPtr lpTimerFunc);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool KillTimer(IntPtr hWnd, IntPtr uIDEvent);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO lpgui);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int GetClassName(IntPtr hWnd, ref char lpClassName, int nMaxCount);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        private static readonly object _syncRoot = new object();
        private static readonly WndProcDelegate _wndProc = WindowProc;
        private static readonly WinEventDelegate _winEventProc = OnWinEvent;

        private static Thread _thread;
        private static ManualResetEventSlim _readyEvent;
        private static IntPtr _hwnd = IntPtr.Zero;
        private static uint _threadId;
        private static bool _isRunning;
        private static bool _stopRequested;

        public static event Action CapsLockKeyEvent;
        public static event Action NumLockKeyEvent;
        public static event Action TypingBurstTick;
        public static event Action<IntPtr> ForegroundChanged;
        public static event Action<string> KeyboardLayoutDetected;

        internal static bool ShouldDispatchCapsLock(uint rawInputType, ushort vKey)
        {
            return rawInputType == RIM_TYPEKEYBOARD && vKey == VK_CAPITAL;
        }

        internal static bool ShouldDispatchNumLock(uint rawInputType, ushort vKey)
        {
            return rawInputType == RIM_TYPEKEYBOARD && vKey == VK_NUMLOCK;
        }

        public static IntPtr GetCurrentForegroundWindow()
        {
            if (!OperatingSystem.IsWindows()) return IntPtr.Zero;
            try
            {
                return GetForegroundWindow();
            }
            catch
            {
                return IntPtr.Zero;
            }
        }

        public static bool TryGetCurrentKeyboardLayoutCode(out string isoCode)
        {
            isoCode = string.Empty;
            if (!OperatingSystem.IsWindows()) return false;
            return TryQueryKeyboardLayoutForWindow(IntPtr.Zero, out isoCode);
        }

        public static void StartMonitoring()
        {
            if (!OperatingSystem.IsWindows()) return;

            lock (_syncRoot)
            {
                if (_isRunning || (_thread != null && _thread.IsAlive)) return;

                _stopRequested = false;
                _isRunning = true;
                var readyEvent = new ManualResetEventSlim(false);
                _readyEvent = readyEvent;

                var thread = new Thread(() => RunMessageLoop(readyEvent))
                {
                    Name = "IslandOS.InputStateCueMonitor",
                    IsBackground = true,
                    Priority = ThreadPriority.BelowNormal
                };
                _thread = thread;
                thread.Start();
            }
        }

        public static void StopMonitoring()
        {
            Thread threadToJoin;
            ManualResetEventSlim readyEvent;
            IntPtr hwndToClose;
            uint threadIdToQuit;

            lock (_syncRoot)
            {
                if (!_isRunning && _thread == null) return;
                _stopRequested = true;
                threadToJoin = _thread;
                readyEvent = _readyEvent;
                hwndToClose = _hwnd;
                threadIdToQuit = _threadId;
            }

            if (readyEvent != null)
            {
                try { readyEvent.Wait(500); } catch { }
            }

            lock (_syncRoot)
            {
                hwndToClose = _hwnd;
                threadIdToQuit = _threadId;
            }

            if (hwndToClose != IntPtr.Zero)
            {
                try { PostMessage(hwndToClose, WM_CLOSE, IntPtr.Zero, IntPtr.Zero); } catch { }
            }
            if (threadIdToQuit != 0)
            {
                try { PostThreadMessage(threadIdToQuit, WM_QUIT, IntPtr.Zero, IntPtr.Zero); } catch { }
            }

            if (threadToJoin != null && threadToJoin != Thread.CurrentThread)
            {
                try { threadToJoin.Join(1000); } catch { }
            }

            lock (_syncRoot)
            {
                if (_thread == threadToJoin && (threadToJoin == null || !threadToJoin.IsAlive))
                {
                    _thread = null;
                    _hwnd = IntPtr.Zero;
                    _threadId = 0;
                    _isRunning = false;
                    try { _readyEvent?.Dispose(); } catch { }
                    _readyEvent = null;
                }
            }
        }

        /// <summary>
        /// Pure fallback orchestrator for password-field detection.
        /// Skips all UI Automation and Win32 probes when Caps Lock is OFF.
        /// </summary>
        internal static bool ResolvePasswordFieldWithFallback(
            bool isCapsLockOn,
            Func<(bool Resolved, bool IsPassword)> uiaProbe,
            Func<bool> win32Fallback)
        {
            if (!isCapsLockOn)
            {
                return false;
            }

            if (uiaProbe != null)
            {
                try
                {
                    var uiaResult = uiaProbe();
                    if (uiaResult.Resolved)
                    {
                        return uiaResult.IsPassword;
                    }
                }
                catch
                {
                    // Fall through to Win32 ES_PASSWORD fallback
                }
            }

            if (win32Fallback != null)
            {
                try
                {
                    return win32Fallback();
                }
                catch
                {
                    return false;
                }
            }

            return false;
        }

        /// <summary>
        /// Lazily checks whether the focused external element is a password field using UI Automation
        /// (<c>IUIAutomationElement::CurrentIsPassword</c>) on a background thread with a strict timeout,
        /// falling back to the Win32 <c>ES_PASSWORD</c> style check when UIA is unavailable or times out.
        /// Never runs when <paramref name="isCapsLockOn"/> is false.
        /// </summary>
        public static bool IsFocusedElementPasswordField(
            bool isCapsLockOn,
            IntPtr foregroundHwnd,
            IntPtr islandHwnd,
            int timeoutMs = InputStateCuePolicy.DefaultUiaTimeoutMs)
        {
            if (!isCapsLockOn || !OperatingSystem.IsWindows())
            {
                return false;
            }

            return ResolvePasswordFieldWithFallback(
                isCapsLockOn: true,
                uiaProbe: () => TryCheckPasswordViaUiaWithTimeout(foregroundHwnd, islandHwnd, timeoutMs),
                win32Fallback: () => DetectWin32PasswordField(foregroundHwnd, islandHwnd));
        }

        private static (bool Resolved, bool IsPassword) TryCheckPasswordViaUiaWithTimeout(
            IntPtr foregroundHwnd,
            IntPtr islandHwnd,
            int timeoutMs)
        {
            if (!OperatingSystem.IsWindows())
            {
                return (false, false);
            }

            int ownPid = Environment.ProcessId;
            int clampedTimeout = Math.Clamp(timeoutMs, 50, 1000);

            var probeTask = Task.Run(() =>
            {
                IUIAutomation automation = null;
                IUIAutomationCacheRequest cacheReq = null;
                IUIAutomationElement focused = null;
                try
                {
                    automation = CreateAutomationInstance();
                    if (automation == null)
                    {
                        return (Resolved: false, IsPassword: false);
                    }

                    if (automation.CreateCacheRequest(out cacheReq) == 0 && cacheReq != null)
                    {
                        cacheReq.AddProperty(UIA_ProcessIdPropertyId);
                        cacheReq.AddProperty(UIA_IsPasswordPropertyId);
                        cacheReq.AddProperty(UIA_NativeWindowHandlePropertyId);
                    }

                    int hr = cacheReq != null
                        ? automation.GetFocusedElementBuildCache(cacheReq, out focused)
                        : automation.GetFocusedElement(out focused);

                    if (hr != 0 || focused == null)
                    {
                        return (Resolved: false, IsPassword: false);
                    }

                    int pid = ReadUiaIntProperty(focused, UIA_ProcessIdPropertyId, 0);
                    if (pid == ownPid)
                    {
                        return (Resolved: true, IsPassword: false);
                    }

                    IntPtr nativeHwnd = ReadUiaHwndProperty(focused, UIA_NativeWindowHandlePropertyId);
                    IntPtr fg = foregroundHwnd != IntPtr.Zero ? foregroundHwnd : GetForegroundWindow();
                    if (nativeHwnd == islandHwnd || (nativeHwnd == IntPtr.Zero && (fg == IntPtr.Zero || fg == islandHwnd)))
                    {
                        return (Resolved: true, IsPassword: false);
                    }

                    bool isPassword = ReadUiaBoolProperty(focused, UIA_IsPasswordPropertyId, false);
                    return (Resolved: true, IsPassword: isPassword);
                }
                catch
                {
                    return (Resolved: false, IsPassword: false);
                }
                finally
                {
                    SafeReleaseCom(focused);
                    SafeReleaseCom(cacheReq);
                    SafeReleaseCom(automation);
                }
            });

            if (!probeTask.Wait(clampedTimeout))
            {
                return (false, false);
            }

            return probeTask.Result;
        }

        [UnconditionalSuppressMessage(
            "Trimming",
            "IL2072",
            Justification = "UI Automation CUIAutomation is activated lazily from its Windows COM CLSID; COM interfaces are preserved via DynamicDependency.")]
        [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(IUIAutomation))]
        [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(IUIAutomationElement))]
        [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(IUIAutomationCacheRequest))]
        private static IUIAutomation CreateAutomationInstance()
        {
            if (!OperatingSystem.IsWindows()) return null;
            try
            {
                Type uiaType = Type.GetTypeFromCLSID(CLSID_CUIAutomation);
                if (uiaType == null) return null;
                return Activator.CreateInstance(uiaType) as IUIAutomation;
            }
            catch
            {
                return null;
            }
        }

        private static object ReadUiaPropertyCore(IUIAutomationElement element, int propertyId)
        {
            if (element.GetCachedPropertyValue(propertyId, out object cached) == 0 && cached != null)
            {
                return cached;
            }

            if (element.GetCurrentPropertyValue(propertyId, out object current) == 0)
            {
                return current;
            }

            return null;
        }

        private static int ReadUiaIntProperty(IUIAutomationElement element, int propertyId, int defaultValue)
        {
            object val = ReadUiaPropertyCore(element, propertyId);
            return val is int i ? i : defaultValue;
        }

        private static bool ReadUiaBoolProperty(IUIAutomationElement element, int propertyId, bool defaultValue)
        {
            object val = ReadUiaPropertyCore(element, propertyId);
            return val is bool b ? b : defaultValue;
        }

        private static IntPtr ReadUiaHwndProperty(IUIAutomationElement element, int propertyId)
        {
            object val = ReadUiaPropertyCore(element, propertyId);
            if (val is IntPtr ptr) return ptr;
            if (val is int i) return new IntPtr(i);
            if (val is long l) return new IntPtr(l);
            return IntPtr.Zero;
        }

        private static void SafeReleaseCom(object comObj)
        {
            if (comObj == null || !OperatingSystem.IsWindows()) return;
            try
            {
                if (Marshal.IsComObject(comObj))
                {
                    Marshal.ReleaseComObject(comObj);
                }
            }
            catch { }
        }

        private static bool DetectWin32PasswordField(IntPtr foregroundHwnd, IntPtr islandHwnd)
        {
            if (!OperatingSystem.IsWindows()) return false;
            try
            {
                IntPtr fg = foregroundHwnd != IntPtr.Zero ? foregroundHwnd : GetForegroundWindow();
                if (fg == IntPtr.Zero || fg == islandHwnd) return false;

                uint tid = GetWindowThreadProcessId(fg, out _);
                if (tid == 0) return false;

                var info = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
                if (!GetGUIThreadInfo(tid, ref info)) return false;

                IntPtr focusHwnd = info.hwndFocus != IntPtr.Zero ? info.hwndFocus : fg;
                Span<char> classNameBuffer = stackalloc char[TinyAsrPolicy.ClassNameStackBufferLength];
                int len = GetClassName(focusHwnd, ref MemoryMarshal.GetReference(classNameBuffer), classNameBuffer.Length);
                if (len <= 0) return false;

                ReadOnlySpan<char> cls = classNameBuffer.Slice(0, Math.Min(len, classNameBuffer.Length));
                int style = GetWindowLong(focusHwnd, GWL_STYLE);
                return TinyAsrPolicy.IsWin32PasswordEditClass(cls, style);
            }
            catch
            {
                return false;
            }
        }

        private static bool TryQueryKeyboardLayoutForWindow(IntPtr hwnd, out string isoCode)
        {
            isoCode = string.Empty;
            if (!OperatingSystem.IsWindows()) return false;
            try
            {
                IntPtr target = hwnd != IntPtr.Zero ? hwnd : GetForegroundWindow();
                if (target == IntPtr.Zero) return false;

                uint tid = GetWindowThreadProcessId(target, out _);
                if (tid == 0) return false;

                IntPtr hkl = GetKeyboardLayout(tid);
                return InputStateCuePolicy.TryFormatKeyboardLayoutCode(hkl, out isoCode);
            }
            catch
            {
                return false;
            }
        }

        private static bool IsLayoutModifierHeldForKey(ushort vKey)
        {
            bool winHeld = (GetAsyncKeyState(InputStateCuePolicy.VK_LWIN) & 0x8000) != 0
                || (GetAsyncKeyState(InputStateCuePolicy.VK_RWIN) & 0x8000) != 0;
            if (vKey == InputStateCuePolicy.VK_SPACE)
            {
                return winHeld;
            }

            bool shiftHeld = (GetAsyncKeyState(InputStateCuePolicy.VK_SHIFT) & 0x8000) != 0;
            bool altHeld = (GetAsyncKeyState(InputStateCuePolicy.VK_MENU) & 0x8000) != 0;
            bool ctrlHeld = (GetAsyncKeyState(InputStateCuePolicy.VK_CONTROL) & 0x8000) != 0;

            if (vKey == InputStateCuePolicy.VK_SHIFT || vKey == InputStateCuePolicy.VK_LSHIFT || vKey == InputStateCuePolicy.VK_RSHIFT)
            {
                return altHeld || ctrlHeld;
            }

            if (vKey == InputStateCuePolicy.VK_MENU || vKey == InputStateCuePolicy.VK_LMENU || vKey == InputStateCuePolicy.VK_RMENU ||
                vKey == InputStateCuePolicy.VK_CONTROL || vKey == InputStateCuePolicy.VK_LCONTROL || vKey == InputStateCuePolicy.VK_RCONTROL)
            {
                return shiftHeld;
            }

            if (vKey == InputStateCuePolicy.VK_LWIN || vKey == InputStateCuePolicy.VK_RWIN)
            {
                return (GetAsyncKeyState(InputStateCuePolicy.VK_SPACE) & 0x8000) != 0;
            }

            return false;
        }

        private static void RunMessageLoop(ManualResetEventSlim readyEvent)
        {
            IntPtr hInstance = IntPtr.Zero;
            IntPtr hwnd = IntPtr.Zero;
            IntPtr foregroundHook = IntPtr.Zero;
            bool classRegistered = false;
            bool rawInputRegistered = false;

            try
            {
                hInstance = GetModuleHandle(null);
                uint tid = GetCurrentThreadId();

                var wc = new WNDCLASSEX
                {
                    cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                    lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
                    hInstance = hInstance,
                    lpszClassName = WindowClassName
                };

                ushort atom = RegisterClassEx(ref wc);
                if (atom != 0)
                {
                    classRegistered = true;
                }
                else if (Marshal.GetLastWin32Error() != ERROR_CLASS_ALREADY_EXISTS)
                {
                    return;
                }

                hwnd = CreateWindowEx(
                    0,
                    WindowClassName,
                    string.Empty,
                    0,
                    0, 0, 0, 0,
                    HWND_MESSAGE,
                    IntPtr.Zero,
                    hInstance,
                    IntPtr.Zero);

                if (hwnd == IntPtr.Zero)
                {
                    return;
                }

                var rid = new RAWINPUTDEVICE[]
                {
                    new RAWINPUTDEVICE
                    {
                        usUsagePage = HID_USAGE_PAGE_GENERIC,
                        usUsage = HID_USAGE_GENERIC_KEYBOARD,
                        dwFlags = RIDEV_INPUTSINK,
                        hwndTarget = hwnd
                    }
                };

                rawInputRegistered = RegisterRawInputDevices(rid, (uint)rid.Length, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
                if (!rawInputRegistered)
                {
                    return;
                }

                foregroundHook = SetWinEventHook(
                    EVENT_SYSTEM_FOREGROUND,
                    EVENT_SYSTEM_FOREGROUND,
                    IntPtr.Zero,
                    _winEventProc,
                    0,
                    0,
                    WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);

                bool shouldRun;
                lock (_syncRoot)
                {
                    _hwnd = hwnd;
                    _threadId = tid;
                    shouldRun = !_stopRequested;
                }

                readyEvent.Set();

                if (!shouldRun)
                {
                    return;
                }

                while (true)
                {
                    int ret = GetMessage(out MSG msg, IntPtr.Zero, 0, 0);
                    if (ret <= 0)
                    {
                        break;
                    }
                    TranslateMessage(ref msg);
                    DispatchMessage(ref msg);
                }
            }
            catch (Exception ex)
            {
                UiExceptionGuard.LogException("InputStateCueMonitor.RunMessageLoop failed", ex);
            }
            finally
            {
                if (foregroundHook != IntPtr.Zero)
                {
                    try { UnhookWinEvent(foregroundHook); } catch { }
                }

                if (rawInputRegistered)
                {
                    try
                    {
                        var removeRid = new RAWINPUTDEVICE[]
                        {
                            new RAWINPUTDEVICE
                            {
                                usUsagePage = HID_USAGE_PAGE_GENERIC,
                                usUsage = HID_USAGE_GENERIC_KEYBOARD,
                                dwFlags = RIDEV_REMOVE,
                                hwndTarget = IntPtr.Zero
                            }
                        };
                        RegisterRawInputDevices(removeRid, (uint)removeRid.Length, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
                    }
                    catch { }
                }

                if (hwnd != IntPtr.Zero)
                {
                    try { KillTimer(hwnd, LayoutCheckTimerId); } catch { }
                    try { DestroyWindow(hwnd); } catch { }
                }

                if (classRegistered)
                {
                    try { UnregisterClass(WindowClassName, hInstance); } catch { }
                }

                lock (_syncRoot)
                {
                    if (_hwnd == hwnd) _hwnd = IntPtr.Zero;
                    if (_thread == Thread.CurrentThread)
                    {
                        _threadId = 0;
                        _isRunning = false;
                        _thread = null;
                    }
                }

                try { readyEvent.Set(); } catch { }
            }
        }

        private static void OnWinEvent(
            IntPtr hWinEventHook,
            uint eventType,
            IntPtr hwnd,
            int idObject,
            int idChild,
            uint dwEventThread,
            uint dwmsEventTime)
        {
            if (eventType != EVENT_SYSTEM_FOREGROUND || hwnd == IntPtr.Zero)
            {
                return;
            }

            RaiseEventSafely(ForegroundChanged, hwnd, "InputStateCueMonitor.ForegroundChanged subscriber failed");

            if (TryQueryKeyboardLayoutForWindow(hwnd, out string isoCode))
            {
                RaiseEventSafely(KeyboardLayoutDetected, isoCode, "InputStateCueMonitor.KeyboardLayoutDetected subscriber failed");
            }
        }

        private static IntPtr WindowProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam)
        {
            if (uMsg == WM_CLOSE)
            {
                try { KillTimer(hWnd, LayoutCheckTimerId); } catch { }
                PostQuitMessage(0);
                return IntPtr.Zero;
            }

            if (uMsg == WM_TIMER && wParam == LayoutCheckTimerId)
            {
                try { KillTimer(hWnd, LayoutCheckTimerId); } catch { }
                if (TryQueryKeyboardLayoutForWindow(IntPtr.Zero, out string isoCode))
                {
                    RaiseEventSafely(KeyboardLayoutDetected, isoCode, "InputStateCueMonitor.KeyboardLayoutDetected subscriber failed");
                }
                return IntPtr.Zero;
            }

            if (uMsg == WM_INPUT && lParam != IntPtr.Zero)
            {
                try
                {
                    var raw = default(RAWINPUT_KEYBOARD);
                    uint size = (uint)Marshal.SizeOf<RAWINPUT_KEYBOARD>();
                    uint headerSize = (uint)Marshal.SizeOf<RAWINPUTHEADER>();
                    uint read = GetRawInputData(lParam, RID_INPUT, ref raw, ref size, headerSize);
                    if (read != uint.MaxValue)
                    {
                        bool isCapsLockOn = (GetKeyState(VK_CAPITAL) & 0x0001) != 0;
                        bool layoutModifierHeld = IsLayoutModifierHeldForKey(raw.Keyboard.VKey);
                        RawKeyboardCueAction action = InputStateCuePolicy.ClassifyRawKeyboardInput(
                            raw.Header.dwType,
                            raw.Keyboard.VKey,
                            raw.Keyboard.Flags,
                            isCapsLockOn,
                            layoutModifierHeld);

                        // Raw keyboard struct goes out of scope immediately; zero key codes or scan codes are retained.
                        switch (action)
                        {
                            case RawKeyboardCueAction.CapsLockToggle:
                                RaiseEventSafely(CapsLockKeyEvent, "InputStateCueMonitor.CapsLockKeyEvent subscriber failed");
                                break;
                            case RawKeyboardCueAction.NumLockToggle:
                                RaiseEventSafely(NumLockKeyEvent, "InputStateCueMonitor.NumLockKeyEvent subscriber failed");
                                break;
                            case RawKeyboardCueAction.TypingBurstTick:
                                RaiseEventSafely(TypingBurstTick, "InputStateCueMonitor.TypingBurstTick subscriber failed");
                                break;
                            case RawKeyboardCueAction.LayoutHotkeyCheck:
                                SetTimer(hWnd, LayoutCheckTimerId, LayoutCheckDelayMs, IntPtr.Zero);
                                break;
                        }
                    }
                }
                catch (Exception ex)
                {
                    UiExceptionGuard.LogException("InputStateCueMonitor.WindowProc WM_INPUT failed", ex);
                }
                return IntPtr.Zero;
            }

            return DefWindowProc(hWnd, uMsg, wParam, lParam);
        }

        private static void RaiseEventSafely(Action handler, string errorContext)
        {
            if (handler == null) return;

            foreach (Delegate subscriber in handler.GetInvocationList())
            {
                try
                {
                    ((Action)subscriber)();
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    UiExceptionGuard.LogException(errorContext, ex);
                }
            }
        }

        private static void RaiseEventSafely<T>(Action<T> handler, T arg, string errorContext)
        {
            if (handler == null) return;

            foreach (Delegate subscriber in handler.GetInvocationList())
            {
                try
                {
                    ((Action<T>)subscriber)(arg);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    UiExceptionGuard.LogException(errorContext, ex);
                }
            }
        }
    }

    /// <summary>
    /// Backward-compatible facade forwarding to <see cref="InputStateCueMonitor"/>.
    /// </summary>
    public static class CapsLockMonitor
    {
        internal const uint RIM_TYPEKEYBOARD = InputStateCueMonitor.RIM_TYPEKEYBOARD;
        internal const ushort VK_CAPITAL = InputStateCueMonitor.VK_CAPITAL;

        public static event Action CapsLockKeyEvent
        {
            add => InputStateCueMonitor.CapsLockKeyEvent += value;
            remove => InputStateCueMonitor.CapsLockKeyEvent -= value;
        }

        internal static bool ShouldDispatchCapsLock(uint rawInputType, ushort vKey)
        {
            return InputStateCueMonitor.ShouldDispatchCapsLock(rawInputType, vKey);
        }

        public static void StartMonitoring() => InputStateCueMonitor.StartMonitoring();
        public static void StopMonitoring() => InputStateCueMonitor.StopMonitoring();
    }

#if !ISLANDOS_NO_WINRT
    public static class BluetoothMonitor
    {
        private const string IsConnectedProperty = "System.Devices.Aep.IsConnected";
        // Paired Classic Bluetooth + Bluetooth LE Association Endpoints
        private const string BluetoothAepFilter =
            "(System.Devices.Aep.ProtocolId:=\"{e0cbf06c-cd8b-4647-bb8a-263b43f0f974}\" OR " +
            "System.Devices.Aep.ProtocolId:=\"{bb7bb05e-5972-42b5-94fc-76eaa7084d49}\") AND " +
            "System.Devices.Aep.IsPaired:=System.StructuredQueryType.Boolean#True";

        private static readonly object _syncRoot = new object();
        private static readonly Dictionary<string, (string Name, bool IsConnected)> _devices =
            new Dictionary<string, (string Name, bool IsConnected)>(StringComparer.OrdinalIgnoreCase);

        private static DeviceWatcher _watcher;
        private static bool _enumerationCompleted;

        /// <summary>
        /// Raised whenever connected Bluetooth devices change (or initial enumeration completes).
        /// Arguments: (allConnectedDeviceNames, newlyConnectedDeviceNameOrNull, newlyDisconnectedDeviceNameOrNull).
        /// </summary>
        public static event Action<IReadOnlyList<string>, string, string> ConnectedDevicesChanged;

        private static readonly MonitorLifecycleState _lifecycle = new MonitorLifecycleState();

        public static void StartWatching()
        {
            lock (_syncRoot)
            {
                if (_watcher != null || !_lifecycle.TryStart()) return;
                _devices.Clear();
                _enumerationCompleted = false;

                try
                {
                    string[] requestedProperties = { IsConnectedProperty };
                    _watcher = DeviceInformation.CreateWatcher(
                        BluetoothAepFilter,
                        requestedProperties,
                        DeviceInformationKind.AssociationEndpoint);

                    _watcher.Added += Watcher_Added;
                    _watcher.Updated += Watcher_Updated;
                    _watcher.Removed += Watcher_Removed;
                    _watcher.EnumerationCompleted += Watcher_EnumerationCompleted;
                    _watcher.Start();
                }
                catch
                {
                    _watcher = null;
                    _lifecycle.ResetForFailure();
                }
            }
        }

        public static void StopWatching()
        {
            DeviceWatcher watcher;
            lock (_syncRoot)
            {
                _lifecycle.TryStop();
                watcher = _watcher;
                _watcher = null;
                _enumerationCompleted = false;
                _devices.Clear();
            }

            if (watcher != null)
            {
                try
                {
                    watcher.Added -= Watcher_Added;
                    watcher.Updated -= Watcher_Updated;
                    watcher.Removed -= Watcher_Removed;
                    watcher.EnumerationCompleted -= Watcher_EnumerationCompleted;

                    if (watcher.Status == DeviceWatcherStatus.Started ||
                        watcher.Status == DeviceWatcherStatus.EnumerationCompleted)
                    {
                        watcher.Stop();
                    }
                }
                catch { }
            }
        }

        public static IReadOnlyList<string> GetCachedConnectedDeviceNames()
        {
            lock (_syncRoot)
            {
                return BuildConnectedListLocked();
            }
        }

        private static IReadOnlyList<string> BuildConnectedListLocked()
        {
            return _devices.Values
                .Where(d => d.IsConnected && !string.IsNullOrWhiteSpace(d.Name))
                .Select(d => d.Name)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static bool TryGetIsConnected(IReadOnlyDictionary<string, object> properties, out bool isConnected)
        {
            isConnected = false;
            if (properties != null && properties.TryGetValue(IsConnectedProperty, out object val) && val is bool b)
            {
                isConnected = b;
                return true;
            }
            return false;
        }

        private static void Watcher_Added(DeviceWatcher sender, DeviceInformation info)
        {
            IReadOnlyList<string> snapshot = null;
            string addedName = null;

            try
            {
                lock (_syncRoot)
                {
                    if (sender != _watcher || info == null) return;
                    string name = (info.Name ?? "").Trim();
                    bool connected = TryGetIsConnected(info.Properties, out bool c) && c;
                    _devices[info.Id] = (name, connected);

                    if (_enumerationCompleted && connected && !string.IsNullOrWhiteSpace(name))
                    {
                        addedName = name;
                        snapshot = BuildConnectedListLocked();
                    }
                }
            }
            catch (Exception ex)
            {
                UiExceptionGuard.LogException("BluetoothMonitor.Watcher_Added failed", ex);
                return;
            }

            if (snapshot != null)
            {
                UiExceptionGuard.RaiseSafely(
                    "BluetoothMonitor.ConnectedDevicesChanged",
                    ConnectedDevicesChanged,
                    snapshot,
                    addedName,
                    (string)null);
            }
        }

        private static void Watcher_Updated(DeviceWatcher sender, DeviceInformationUpdate update)
        {
            IReadOnlyList<string> snapshot = null;
            string addedName = null;
            string removedName = null;

            try
            {
                lock (_syncRoot)
                {
                    if (sender != _watcher || update == null) return;
                    if (!_devices.TryGetValue(update.Id, out var existing)) return;
                    if (!TryGetIsConnected(update.Properties, out bool nowConnected)) return;
                    if (nowConnected == existing.IsConnected) return;

                    _devices[update.Id] = (existing.Name, nowConnected);

                    if (_enumerationCompleted && !string.IsNullOrWhiteSpace(existing.Name))
                    {
                        if (nowConnected) addedName = existing.Name;
                        else removedName = existing.Name;
                        snapshot = BuildConnectedListLocked();
                    }
                }
            }
            catch (Exception ex)
            {
                UiExceptionGuard.LogException("BluetoothMonitor.Watcher_Updated failed", ex);
                return;
            }

            if (snapshot != null)
            {
                UiExceptionGuard.RaiseSafely(
                    "BluetoothMonitor.ConnectedDevicesChanged",
                    ConnectedDevicesChanged,
                    snapshot,
                    addedName,
                    removedName);
            }
        }

        private static void Watcher_Removed(DeviceWatcher sender, DeviceInformationUpdate update)
        {
            IReadOnlyList<string> snapshot = null;
            string removedName = null;

            try
            {
                lock (_syncRoot)
                {
                    if (sender != _watcher || update == null) return;
                    if (!_devices.Remove(update.Id, out var existing)) return;

                    if (_enumerationCompleted && existing.IsConnected && !string.IsNullOrWhiteSpace(existing.Name))
                    {
                        removedName = existing.Name;
                        snapshot = BuildConnectedListLocked();
                    }
                }
            }
            catch (Exception ex)
            {
                UiExceptionGuard.LogException("BluetoothMonitor.Watcher_Removed failed", ex);
                return;
            }

            if (snapshot != null)
            {
                UiExceptionGuard.RaiseSafely(
                    "BluetoothMonitor.ConnectedDevicesChanged",
                    ConnectedDevicesChanged,
                    snapshot,
                    (string)null,
                    removedName);
            }
        }

        private static void Watcher_EnumerationCompleted(DeviceWatcher sender, object args)
        {
            IReadOnlyList<string> snapshot = null;

            try
            {
                lock (_syncRoot)
                {
                    if (sender != _watcher) return;
                    _enumerationCompleted = true;
                    snapshot = BuildConnectedListLocked();
                }
            }
            catch (Exception ex)
            {
                UiExceptionGuard.LogException("BluetoothMonitor.Watcher_EnumerationCompleted failed", ex);
                return;
            }

            if (snapshot != null)
            {
                UiExceptionGuard.RaiseSafely(
                    "BluetoothMonitor.ConnectedDevicesChanged",
                    ConnectedDevicesChanged,
                    snapshot,
                    (string)null,
                    (string)null);
            }
        }
    }
#endif

    public readonly struct UsbDeviceChangeEvent
    {
        public string DevicePath { get; init; }
        public string DeviceName { get; init; }
        public bool IsConnected { get; init; }
        public string VendorId { get; init; }
        public string ProductId { get; init; }
        public string InstanceId { get; init; }
    }

    public static class UsbDeviceMonitor
    {
        public const uint WM_DEVICECHANGE = 0x0219;
        public const int DBT_DEVICEARRIVAL = 0x8000;
        public const int DBT_DEVICEREMOVECOMPLETE = 0x8004;
        private const int DBT_DEVTYP_DEVICEINTERFACE = 0x00000005;
        private const uint DEVICE_NOTIFY_WINDOW_HANDLE = 0x00000000;
        private static readonly UIntPtr HKEY_LOCAL_MACHINE = new UIntPtr(0x80000002u);
        private const uint KEY_READ = 0x20019;
        private const uint REG_SZ = 1;
        private const uint REG_EXPAND_SZ = 2;

        // GUID_DEVINTERFACE_USB_DEVICE
        public static readonly Guid GUID_DEVINTERFACE_USB_DEVICE = new Guid("A5DCBF10-6530-11D2-901F-00C04FB951ED");

        [StructLayout(LayoutKind.Sequential)]
        private struct DEV_BROADCAST_HDR
        {
            public uint dbch_size;
            public uint dbch_devicetype;
            public uint dbch_reserved;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DEV_BROADCAST_DEVICEINTERFACE
        {
            public uint dbcc_size;
            public uint dbcc_devicetype;
            public uint dbcc_reserved;
            public Guid dbcc_classguid;
            public char dbcc_name;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr RegisterDeviceNotification(IntPtr hRecipient, IntPtr NotificationFilter, uint Flags);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnregisterDeviceNotification(IntPtr Handle);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegOpenKeyExW")]
        private static extern int RegOpenKeyEx(UIntPtr hKey, string lpSubKey, uint ulOptions, uint samDesired, out IntPtr phkResult);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegQueryValueExW")]
        private static extern int RegQueryValueEx(IntPtr hKey, string lpValueName, IntPtr lpReserved, out uint lpType, byte[] lpData, ref uint lpcbData);

        [DllImport("advapi32.dll")]
        private static extern int RegCloseKey(IntPtr hKey);

        private static readonly ConcurrentDictionary<string, string> _friendlyNameCache =
            new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public static IntPtr RegisterUsbDeviceNotification(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || !OperatingSystem.IsWindows())
            {
                return IntPtr.Zero;
            }

            IntPtr buffer = IntPtr.Zero;
            try
            {
                var filter = new DEV_BROADCAST_DEVICEINTERFACE
                {
                    dbcc_size = (uint)Marshal.SizeOf<DEV_BROADCAST_DEVICEINTERFACE>(),
                    dbcc_devicetype = DBT_DEVTYP_DEVICEINTERFACE,
                    dbcc_reserved = 0,
                    dbcc_classguid = GUID_DEVINTERFACE_USB_DEVICE,
                    dbcc_name = '\0'
                };

                buffer = Marshal.AllocHGlobal((int)filter.dbcc_size);
                Marshal.StructureToPtr(filter, buffer, false);
                return RegisterDeviceNotification(hwnd, buffer, DEVICE_NOTIFY_WINDOW_HANDLE);
            }
            catch
            {
                return IntPtr.Zero;
            }
            finally
            {
                if (buffer != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
        }

        public static void UnregisterUsbDeviceNotification(IntPtr handle)
        {
            if (handle == IntPtr.Zero || !OperatingSystem.IsWindows())
            {
                return;
            }

            try
            {
                UnregisterDeviceNotification(handle);
            }
            catch { }
        }

        public static bool TryParseDeviceChange(IntPtr wParam, IntPtr lParam, out UsbDeviceChangeEvent change)
        {
            change = default;
            if (lParam == IntPtr.Zero)
            {
                return false;
            }

            int eventCode = unchecked((int)wParam.ToInt64());
            if (eventCode != DBT_DEVICEARRIVAL && eventCode != DBT_DEVICEREMOVECOMPLETE)
            {
                return false;
            }

            try
            {
                var hdr = Marshal.PtrToStructure<DEV_BROADCAST_HDR>(lParam);
                if (hdr.dbch_devicetype != DBT_DEVTYP_DEVICEINTERFACE)
                {
                    return false;
                }

                const int nameOffset = 28; // sizeof(uint)*3 + sizeof(Guid)
                if (hdr.dbch_size <= nameOffset)
                {
                    return false;
                }

                int maxChars = (int)((hdr.dbch_size - nameOffset) / 2);
                string devicePath = Marshal.PtrToStringUni(IntPtr.Add(lParam, nameOffset), maxChars);
                if (devicePath != null)
                {
                    int nul = devicePath.IndexOf('\0');
                    if (nul >= 0)
                    {
                        devicePath = devicePath.Substring(0, nul);
                    }
                }

                return TryParseDeviceInterfacePath(devicePath, eventCode == DBT_DEVICEARRIVAL, out change);
            }
            catch
            {
                return false;
            }
        }

        public static bool TryParseDeviceInterfacePath(string devicePath, bool isConnected, out UsbDeviceChangeEvent change)
        {
            change = default;
            if (string.IsNullOrWhiteSpace(devicePath))
            {
                return false;
            }

            string normalized = devicePath.Trim();
            if (normalized.StartsWith(@"\\?\", StringComparison.Ordinal))
            {
                normalized = normalized.Substring(4);
            }

            string[] parts = normalized.Split('#', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2 || !string.Equals(parts[0], "USB", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string vidPid = parts[1];
            string vid = ExtractTokenValue(vidPid, "VID_");
            string pid = ExtractTokenValue(vidPid, "PID_");
            string instanceId = parts.Length >= 3 ? parts[2] : "";

            string fallbackName = !string.IsNullOrWhiteSpace(vid) && !string.IsNullOrWhiteSpace(pid)
                ? $"USB Device ({vid}:{pid})"
                : "USB Device";

            change = new UsbDeviceChangeEvent
            {
                DevicePath = devicePath,
                DeviceName = fallbackName,
                IsConnected = isConnected,
                VendorId = vid,
                ProductId = pid,
                InstanceId = instanceId
            };
            return true;
        }

        public static UsbDeviceChangeEvent ResolveFriendlyName(UsbDeviceChangeEvent rawEvent)
        {
            string cacheKey = BuildCacheKey(rawEvent);
            if (!rawEvent.IsConnected && !string.IsNullOrEmpty(cacheKey) &&
                _friendlyNameCache.TryGetValue(cacheKey, out string cachedName) &&
                !string.IsNullOrWhiteSpace(cachedName))
            {
                return new UsbDeviceChangeEvent
                {
                    DevicePath = rawEvent.DevicePath,
                    DeviceName = cachedName,
                    IsConnected = rawEvent.IsConnected,
                    VendorId = rawEvent.VendorId,
                    ProductId = rawEvent.ProductId,
                    InstanceId = rawEvent.InstanceId
                };
            }

            string resolved = null;
            if (OperatingSystem.IsWindows() &&
                !string.IsNullOrWhiteSpace(rawEvent.VendorId) &&
                !string.IsNullOrWhiteSpace(rawEvent.ProductId) &&
                !string.IsNullOrWhiteSpace(rawEvent.InstanceId))
            {
                string subKey = $@"SYSTEM\CurrentControlSet\Enum\USB\VID_{rawEvent.VendorId}&PID_{rawEvent.ProductId}\{rawEvent.InstanceId}";
                resolved = TryReadRegistryString(HKEY_LOCAL_MACHINE, subKey, "FriendlyName")
                    ?? TryReadRegistryString(HKEY_LOCAL_MACHINE, subKey, "DeviceDesc");
                resolved = CleanDeviceDescription(resolved);
            }

            if (!string.IsNullOrWhiteSpace(resolved))
            {
                if (!string.IsNullOrEmpty(cacheKey))
                {
                    _friendlyNameCache[cacheKey] = resolved;
                }

                return new UsbDeviceChangeEvent
                {
                    DevicePath = rawEvent.DevicePath,
                    DeviceName = resolved,
                    IsConnected = rawEvent.IsConnected,
                    VendorId = rawEvent.VendorId,
                    ProductId = rawEvent.ProductId,
                    InstanceId = rawEvent.InstanceId
                };
            }

            return rawEvent;
        }

        public static string CleanDeviceDescription(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return "";
            }

            string trimmed = raw.Trim();
            int semiIdx = trimmed.LastIndexOf(';');
            if (semiIdx >= 0 && semiIdx + 1 < trimmed.Length)
            {
                trimmed = trimmed.Substring(semiIdx + 1).Trim();
            }

            return trimmed;
        }

        private static string BuildCacheKey(UsbDeviceChangeEvent evt)
        {
            if (!string.IsNullOrWhiteSpace(evt.VendorId) && !string.IsNullOrWhiteSpace(evt.ProductId))
            {
                return $"{evt.VendorId}:{evt.ProductId}:{evt.InstanceId}";
            }
            return evt.DevicePath ?? "";
        }

        private static string ExtractTokenValue(string segment, string prefix)
        {
            if (string.IsNullOrWhiteSpace(segment)) return "";
            int idx = segment.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return "";
            int start = idx + prefix.Length;
            int end = segment.IndexOf('&', start);
            string value = end >= 0 ? segment.Substring(start, end - start) : segment.Substring(start);
            return value.Trim().ToUpperInvariant();
        }

        private static string TryReadRegistryString(UIntPtr root, string subKey, string valueName)
        {
            IntPtr hKey = IntPtr.Zero;
            try
            {
                if (RegOpenKeyEx(root, subKey, 0, KEY_READ, out hKey) != 0 || hKey == IntPtr.Zero)
                {
                    return null;
                }

                uint size = 0;
                int probe = RegQueryValueEx(hKey, valueName, IntPtr.Zero, out uint type, null, ref size);
                if (probe != 0 || size < 2 || (type != REG_SZ && type != REG_EXPAND_SZ))
                {
                    return null;
                }

                byte[] buf = new byte[size];
                if (RegQueryValueEx(hKey, valueName, IntPtr.Zero, out type, buf, ref size) != 0)
                {
                    return null;
                }

                return System.Text.Encoding.Unicode.GetString(buf, 0, (int)size).TrimEnd('\0');
            }
            catch
            {
                return null;
            }
            finally
            {
                if (hKey != IntPtr.Zero)
                {
                    try { RegCloseKey(hKey); } catch { }
                }
            }
        }
    }

    public readonly record struct PrivacyUsageState(
        bool IsMicInUse,
        bool IsCameraInUse,
        string MicAppName,
        string CameraAppName)
    {
        public static PrivacyUsageState None => new PrivacyUsageState(false, false, "", "");
    }

    public readonly record struct ConsentStoreEntry(
        string SubkeyName,
        bool IsNonPackaged,
        long LastUsedTimeStart,
        long LastUsedTimeStop);

    public sealed partial class PrivacyIndicatorMonitor : IDisposable
    {
        private const string MicConsentStoreSubKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";
        private const string CameraConsentStoreSubKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\webcam";
        private const string NonPackagedSubKeyName = "NonPackaged";

        private static readonly UIntPtr HKEY_CURRENT_USER = new UIntPtr(0x80000001u);
        private const uint KEY_READ = 0x20019;
        private const uint KEY_NOTIFY = 0x0010;
        private const uint REG_NOTIFY_CHANGE_NAME = 0x00000001;
        private const uint REG_NOTIFY_CHANGE_LAST_SET = 0x00000004;
        private const uint REG_QWORD = 11;
        private const int ERROR_NO_MORE_ITEMS = 259;

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegOpenKeyExW")]
        private static extern int RegOpenKeyEx(UIntPtr hKey, string lpSubKey, uint ulOptions, uint samDesired, out IntPtr phkResult);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegOpenKeyExW")]
        private static extern int RegOpenSubKeyEx(IntPtr hKey, string lpSubKey, uint ulOptions, uint samDesired, out IntPtr phkResult);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegEnumKeyExW")]
        private static extern int RegEnumKeyEx(
            IntPtr hKey,
            uint dwIndex,
            char[] lpName,
            ref uint lpcchName,
            IntPtr lpReserved,
            IntPtr lpClass,
            IntPtr lpcchClass,
            IntPtr lpftLastWriteTime);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegQueryValueExW")]
        private static extern int RegQueryValueEx(IntPtr hKey, string lpValueName, IntPtr lpReserved, out uint lpType, byte[] lpData, ref uint lpcbData);

        [DllImport("advapi32.dll")]
        private static extern int RegNotifyChangeKeyValue(
            IntPtr hKey,
            [MarshalAs(UnmanagedType.Bool)] bool bWatchSubtree,
            uint dwNotifyFilter,
            IntPtr hEvent,
            [MarshalAs(UnmanagedType.Bool)] bool fAsynchronous);

        [DllImport("advapi32.dll")]
        private static extern int RegCloseKey(IntPtr hKey);

        private readonly MonitorLifecycleState _lifecycle = new MonitorLifecycleState();
        private readonly string _currentProcessExePath;
        private ManualResetEvent _stopEvent;
        private AutoResetEvent _micNotifyEvent;
        private AutoResetEvent _cameraNotifyEvent;
        private Thread _workerThread;
        private PrivacyUsageState _lastState = PrivacyUsageState.None;

        public event Action<PrivacyUsageState> PrivacyUsageChanged;

        public PrivacyIndicatorMonitor(string currentProcessExePath = null)
        {
            _currentProcessExePath = currentProcessExePath ?? Environment.ProcessPath ?? "";
        }

        public void Start()
        {
            if (!OperatingSystem.IsWindows())
            {
                return;
            }

            if (!_lifecycle.TryStart())
            {
                return;
            }

            try
            {
                _stopEvent = new ManualResetEvent(false);
                _micNotifyEvent = new AutoResetEvent(false);
                _cameraNotifyEvent = new AutoResetEvent(false);

                _workerThread = new Thread(WatchLoop)
                {
                    Name = "IslandOS.PrivacyRegistryWatcher",
                    IsBackground = true
                };
                _workerThread.Start();
            }
            catch
            {
                _lifecycle.ResetForFailure();
                DisposeHandles();
            }
        }

        public void Dispose()
        {
            if (!_lifecycle.TryStop())
            {
                return;
            }

            try { _stopEvent?.Set(); } catch { }

            Thread worker = _workerThread;
            _workerThread = null;
            if (worker != null && worker != Thread.CurrentThread)
            {
                try { worker.Join(TimeSpan.FromSeconds(1)); } catch { }
            }

            DisposeHandles();
        }

        private void DisposeHandles()
        {
            try { _stopEvent?.Dispose(); } catch { }
            try { _micNotifyEvent?.Dispose(); } catch { }
            try { _cameraNotifyEvent?.Dispose(); } catch { }
            _stopEvent = null;
            _micNotifyEvent = null;
            _cameraNotifyEvent = null;
        }

        private void WatchLoop()
        {
            IntPtr micKey = IntPtr.Zero;
            IntPtr camKey = IntPtr.Zero;
            try
            {
                RegOpenKeyEx(HKEY_CURRENT_USER, MicConsentStoreSubKey, 0, KEY_READ | KEY_NOTIFY, out micKey);
                RegOpenKeyEx(HKEY_CURRENT_USER, CameraConsentStoreSubKey, 0, KEY_READ | KEY_NOTIFY, out camKey);

                if (micKey == IntPtr.Zero && camKey == IntPtr.Zero)
                {
                    return;
                }

                var waitHandles = new List<WaitHandle>(3) { _stopEvent };
                int micWaitIdx = -1;
                int camWaitIdx = -1;

                if (micKey != IntPtr.Zero && ArmRegistryWatcher(micKey, _micNotifyEvent))
                {
                    micWaitIdx = waitHandles.Count;
                    waitHandles.Add(_micNotifyEvent);
                }

                if (camKey != IntPtr.Zero && ArmRegistryWatcher(camKey, _cameraNotifyEvent))
                {
                    camWaitIdx = waitHandles.Count;
                    waitHandles.Add(_cameraNotifyEvent);
                }

                if (waitHandles.Count <= 1)
                {
                    return;
                }

                WaitHandle[] handleArray = waitHandles.ToArray();

                // Initial snapshot after arming so active external capture is visible immediately.
                RefreshAndPublish(micKey, camKey);

                while (_lifecycle.IsRunning)
                {
                    int signaled;
                    try
                    {
                        signaled = WaitHandle.WaitAny(handleArray);
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }

                    if (signaled == 0 || !_lifecycle.IsRunning)
                    {
                        break;
                    }

                    if (signaled == micWaitIdx && micKey != IntPtr.Zero)
                    {
                        ArmRegistryWatcher(micKey, _micNotifyEvent);
                    }
                    else if (signaled == camWaitIdx && camKey != IntPtr.Zero)
                    {
                        ArmRegistryWatcher(camKey, _cameraNotifyEvent);
                    }

                    RefreshAndPublish(micKey, camKey);
                }
            }
            catch
            {
                // Graceful shutdown / missing registry keys on headless systems.
            }
            finally
            {
                if (micKey != IntPtr.Zero)
                {
                    try { RegCloseKey(micKey); } catch { }
                }
                if (camKey != IntPtr.Zero)
                {
                    try { RegCloseKey(camKey); } catch { }
                }
            }
        }

        private static bool ArmRegistryWatcher(IntPtr hKey, EventWaitHandle waitEvent)
        {
            if (hKey == IntPtr.Zero || waitEvent == null) return false;
            try
            {
                IntPtr rawHandle = waitEvent.SafeWaitHandle.DangerousGetHandle();
                int result = RegNotifyChangeKeyValue(
                    hKey,
                    bWatchSubtree: true,
                    dwNotifyFilter: REG_NOTIFY_CHANGE_NAME | REG_NOTIFY_CHANGE_LAST_SET,
                    hEvent: rawHandle,
                    fAsynchronous: true);
                return result == 0;
            }
            catch
            {
                return false;
            }
        }

        private void RefreshAndPublish(IntPtr micKey, IntPtr camKey)
        {
            IReadOnlyList<ConsentStoreEntry> micEntries = micKey != IntPtr.Zero ? ReadConsentStoreEntries(micKey) : Array.Empty<ConsentStoreEntry>();
            IReadOnlyList<ConsentStoreEntry> camEntries = camKey != IntPtr.Zero ? ReadConsentStoreEntries(camKey) : Array.Empty<ConsentStoreEntry>();

            PrivacyUsageState next = EvaluateConsentStoreEntries(micEntries, camEntries, _currentProcessExePath);
            if (next != _lastState)
            {
                _lastState = next;
                UiExceptionGuard.RaiseSafely("PrivacyIndicatorMonitor.PrivacyUsageChanged", PrivacyUsageChanged, next);
            }
        }

        private static List<ConsentStoreEntry> ReadConsentStoreEntries(IntPtr rootKey)
        {
            var entries = new List<ConsentStoreEntry>();
            ReadSubkeysInto(rootKey, isNonPackaged: false, entries);

            IntPtr nonPackagedKey = IntPtr.Zero;
            try
            {
                if (RegOpenSubKeyEx(rootKey, NonPackagedSubKeyName, 0, KEY_READ, out nonPackagedKey) == 0 &&
                    nonPackagedKey != IntPtr.Zero)
                {
                    ReadSubkeysInto(nonPackagedKey, isNonPackaged: true, entries);
                }
            }
            catch { }
            finally
            {
                if (nonPackagedKey != IntPtr.Zero)
                {
                    try { RegCloseKey(nonPackagedKey); } catch { }
                }
            }

            return entries;
        }

        private static void ReadSubkeysInto(IntPtr parentKey, bool isNonPackaged, List<ConsentStoreEntry> destination)
        {
            char[] nameBuf = new char[512];
            for (uint index = 0; index < 2048; index++)
            {
                uint nameLen = (uint)nameBuf.Length;
                int enumRes = RegEnumKeyEx(parentKey, index, nameBuf, ref nameLen, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                if (enumRes == ERROR_NO_MORE_ITEMS)
                {
                    break;
                }
                if (enumRes != 0 || nameLen == 0)
                {
                    continue;
                }

                string subkeyName = new string(nameBuf, 0, (int)nameLen);
                if (!isNonPackaged && string.Equals(subkeyName, NonPackagedSubKeyName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                IntPtr childKey = IntPtr.Zero;
                try
                {
                    if (RegOpenSubKeyEx(parentKey, subkeyName, 0, KEY_READ, out childKey) == 0 && childKey != IntPtr.Zero)
                    {
                        long start = TryReadQword(childKey, "LastUsedTimeStart");
                        long stop = TryReadQword(childKey, "LastUsedTimeStop");
                        destination.Add(new ConsentStoreEntry(subkeyName, isNonPackaged, start, stop));
                    }
                }
                catch { }
                finally
                {
                    if (childKey != IntPtr.Zero)
                    {
                        try { RegCloseKey(childKey); } catch { }
                    }
                }
            }
        }

        private static long TryReadQword(IntPtr hKey, string valueName)
        {
            byte[] buf = new byte[8];
            uint size = 8;
            if (RegQueryValueEx(hKey, valueName, IntPtr.Zero, out uint type, buf, ref size) == 0 &&
                type == REG_QWORD &&
                size == 8)
            {
                return BitConverter.ToInt64(buf, 0);
            }
            return 0;
        }

        public static PrivacyUsageState EvaluateConsentStoreEntries(
            IReadOnlyList<ConsentStoreEntry> micEntries,
            IReadOnlyList<ConsentStoreEntry> cameraEntries,
            string currentProcessExePath = null)
        {
            bool micActive = TryFindActiveEntry(micEntries, currentProcessExePath, out string micApp);
            bool camActive = TryFindActiveEntry(cameraEntries, currentProcessExePath, out string camApp);
            return new PrivacyUsageState(micActive, camActive, micApp, camApp);
        }

        private static bool TryFindActiveEntry(
            IReadOnlyList<ConsentStoreEntry> entries,
            string currentProcessExePath,
            out string appName)
        {
            appName = "";
            if (entries == null || entries.Count == 0)
            {
                return false;
            }

            long latestStart = 0;
            bool found = false;

            for (int i = 0; i < entries.Count; i++)
            {
                ConsentStoreEntry entry = entries[i];
                if (entry.LastUsedTimeStart <= 0 || entry.LastUsedTimeStop != 0)
                {
                    continue;
                }

                if (IsSelfOwnedEntry(entry.SubkeyName, currentProcessExePath))
                {
                    continue;
                }

                if (!found || entry.LastUsedTimeStart >= latestStart)
                {
                    found = true;
                    latestStart = entry.LastUsedTimeStart;
                    appName = FormatAppDisplayName(entry.SubkeyName, entry.IsNonPackaged);
                }
            }

            return found;
        }

        public static bool IsSelfOwnedEntry(string subkeyName, string currentProcessExePath = null)
        {
            if (string.IsNullOrWhiteSpace(subkeyName))
            {
                return false;
            }

            if (subkeyName.EndsWith("#IslandOS.exe", StringComparison.OrdinalIgnoreCase) ||
                subkeyName.EndsWith(@"\IslandOS.exe", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(subkeyName, "IslandOS.exe", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (!string.IsNullOrWhiteSpace(currentProcessExePath))
            {
                string escapedCurrent = currentProcessExePath.Replace('\\', '#');
                if (string.Equals(subkeyName, escapedCurrent, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        public static string FormatAppDisplayName(string subkeyName, bool isNonPackaged)
        {
            if (string.IsNullOrWhiteSpace(subkeyName))
            {
                return "App";
            }

            if (isNonPackaged)
            {
                string normalized = subkeyName.Replace('#', '\\');
                int slashIdx = normalized.LastIndexOf('\\');
                string fileName = slashIdx >= 0 ? normalized.Substring(slashIdx + 1) : normalized;
                if (fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    fileName = fileName.Substring(0, fileName.Length - 4);
                }
                fileName = fileName.Trim();
                if (fileName.Length == 0)
                {
                    return "App";
                }
                return char.ToUpperInvariant(fileName[0]) + fileName.Substring(1);
            }

            // Packaged app (PackageFamilyName, e.g. Microsoft.WindowsCamera_8wekyb3d8bbwe)
            string name = subkeyName;
            int underscoreIdx = name.IndexOf('_');
            if (underscoreIdx > 0)
            {
                name = name.Substring(0, underscoreIdx);
            }
            int dotIdx = name.LastIndexOf('.');
            if (dotIdx >= 0 && dotIdx + 1 < name.Length)
            {
                name = name.Substring(dotIdx + 1);
            }
            return string.IsNullOrWhiteSpace(name) ? "App" : name;
        }
    }

    public enum DeviceAlertSource
    {
        UsbDevice = 0,
        AudioEndpoint = 1,
        DefaultAudioOutput = 2
    }

    public readonly record struct DeviceAlertCandidate(
        DeviceAlertSource Source,
        string DeviceName,
        bool IsConnected,
        long TimestampMs);

    public readonly record struct DeviceAlertSubmitResult(
        bool EmitImmediately,
        DeviceAlertCandidate? ImmediateAlert,
        bool ScheduleCoalesceFlush);

    /// <summary>
    /// Coalesces and deduplicates overlapping CoreAudio (default output, non-default endpoint)
    /// and Win32 USB WM_DEVICECHANGE alerts so plugging/unplugging a USB audio headset
    /// produces a single clear collapsed alert instead of duplicate alerts.
    /// </summary>
    public sealed class DeviceAlertDeduplicator
    {
        private readonly object _lock = new object();
        private readonly long _coalesceWindowMs;
        private readonly long _dedupWindowMs;
        private readonly List<DeviceAlertCandidate> _recentEmitted = new List<DeviceAlertCandidate>();
        private DeviceAlertCandidate? _pending;

        public long CoalesceWindowMs => _coalesceWindowMs;

        public DeviceAlertDeduplicator(long coalesceWindowMs = 180, long dedupWindowMs = 1500)
        {
            _coalesceWindowMs = Math.Max(0, coalesceWindowMs);
            _dedupWindowMs = Math.Max(100, dedupWindowMs);
        }

        public DeviceAlertSubmitResult Submit(DeviceAlertCandidate candidate)
        {
            lock (_lock)
            {
                PruneExpiredLocked(candidate.TimestampMs);

                if (candidate.Source == DeviceAlertSource.DefaultAudioOutput)
                {
                    // Default output switch supersedes any pending lower-priority audio/USB connect burst.
                    if (_pending.HasValue && _pending.Value.IsConnected == candidate.IsConnected)
                    {
                        _pending = null;
                    }

                    if (IsDuplicateOfRecentLocked(candidate))
                    {
                        return new DeviceAlertSubmitResult(false, null, false);
                    }

                    _recentEmitted.Add(candidate);
                    return new DeviceAlertSubmitResult(true, candidate, false);
                }

                if (IsDuplicateOfRecentLocked(candidate))
                {
                    return new DeviceAlertSubmitResult(false, null, false);
                }

                if (!_pending.HasValue)
                {
                    _pending = candidate;
                    return new DeviceAlertSubmitResult(false, null, true);
                }

                DeviceAlertCandidate current = _pending.Value;
                if (current.IsConnected == candidate.IsConnected)
                {
                    if (ShouldReplacePending(current, candidate))
                    {
                        _pending = candidate;
                    }
                    return new DeviceAlertSubmitResult(false, null, false);
                }

                // Direction changed (e.g. quick unplug -> replug): emit previous immediately and queue new.
                _pending = candidate;
                _recentEmitted.Add(current);
                return new DeviceAlertSubmitResult(true, current, true);
            }
        }

        public DeviceAlertCandidate? FlushPending(long nowMs)
        {
            lock (_lock)
            {
                PruneExpiredLocked(nowMs);
                if (!_pending.HasValue)
                {
                    return null;
                }

                DeviceAlertCandidate candidate = _pending.Value;
                _pending = null;

                if (IsDuplicateOfRecentLocked(candidate))
                {
                    return null;
                }

                _recentEmitted.Add(candidate);
                return candidate;
            }
        }

        public void Clear()
        {
            lock (_lock)
            {
                _pending = null;
                _recentEmitted.Clear();
            }
        }

        private void PruneExpiredLocked(long nowMs)
        {
            for (int i = _recentEmitted.Count - 1; i >= 0; i--)
            {
                if (nowMs - _recentEmitted[i].TimestampMs > _dedupWindowMs)
                {
                    _recentEmitted.RemoveAt(i);
                }
            }
        }

        private bool IsDuplicateOfRecentLocked(DeviceAlertCandidate candidate)
        {
            for (int i = 0; i < _recentEmitted.Count; i++)
            {
                DeviceAlertCandidate recent = _recentEmitted[i];
                if (candidate.TimestampMs - recent.TimestampMs > _dedupWindowMs)
                {
                    continue;
                }

                if (recent.IsConnected != candidate.IsConnected)
                {
                    continue;
                }

                // Same device name or overlapping device tokens (e.g. "Headset (HyperX)" vs "HyperX")
                if (AreDeviceNamesRelated(recent.DeviceName, candidate.DeviceName))
                {
                    return true;
                }

                // USB + CoreAudio overlap for the same USB audio headset where USB reports a generic name
                bool crossBusAudioUsb =
                    (recent.Source == DeviceAlertSource.DefaultAudioOutput || recent.Source == DeviceAlertSource.AudioEndpoint)
                    && candidate.Source == DeviceAlertSource.UsbDevice;
                bool crossBusUsbAudio =
                    recent.Source == DeviceAlertSource.UsbDevice
                    && (candidate.Source == DeviceAlertSource.AudioEndpoint || candidate.Source == DeviceAlertSource.DefaultAudioOutput);

                if (crossBusAudioUsb && IsGenericUsbName(candidate.DeviceName))
                {
                    return true;
                }

                if (crossBusUsbAudio && IsGenericUsbName(recent.DeviceName) &&
                    candidate.Source == DeviceAlertSource.AudioEndpoint)
                {
                    return true;
                }
            }

            return false;
        }

        private static bool ShouldReplacePending(DeviceAlertCandidate current, DeviceAlertCandidate incoming)
        {
            if (incoming.Source > current.Source)
            {
                return true;
            }
            if (incoming.Source < current.Source)
            {
                return false;
            }

            // Same source priority: prefer a specific friendly name over a generic placeholder.
            return IsGenericUsbName(current.DeviceName) && !IsGenericUsbName(incoming.DeviceName);
        }

        internal static bool IsGenericUsbName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return true;
            string n = name.Trim();
            return n.StartsWith("USB Device", StringComparison.OrdinalIgnoreCase)
                || string.Equals(n, "USB Composite Device", StringComparison.OrdinalIgnoreCase)
                || string.Equals(n, "USB Audio Device", StringComparison.OrdinalIgnoreCase)
                || string.Equals(n, "USB Input Device", StringComparison.OrdinalIgnoreCase)
                || string.Equals(n, "Audio Device", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool AreDeviceNamesRelated(string a, string b)
        {
            if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b))
            {
                return false;
            }

            string na = NormalizeName(a);
            string nb = NormalizeName(b);
            if (na.Length == 0 || nb.Length == 0)
            {
                return false;
            }

            if (string.Equals(na, nb, StringComparison.OrdinalIgnoreCase) ||
                na.Contains(nb, StringComparison.OrdinalIgnoreCase) ||
                nb.Contains(na, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            string[] tokensA = na.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            string[] tokensB = nb.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            int sharedMeaningful = 0;
            for (int i = 0; i < tokensA.Length; i++)
            {
                string t = tokensA[i];
                if (t.Length < 3 || IsStopWord(t)) continue;
                for (int j = 0; j < tokensB.Length; j++)
                {
                    if (string.Equals(t, tokensB[j], StringComparison.OrdinalIgnoreCase))
                    {
                        sharedMeaningful++;
                        break;
                    }
                }
            }

            return sharedMeaningful >= 1;
        }

        private static bool IsStopWord(string token)
        {
            return string.Equals(token, "usb", StringComparison.OrdinalIgnoreCase)
                || string.Equals(token, "audio", StringComparison.OrdinalIgnoreCase)
                || string.Equals(token, "device", StringComparison.OrdinalIgnoreCase)
                || string.Equals(token, "headset", StringComparison.OrdinalIgnoreCase)
                || string.Equals(token, "speakers", StringComparison.OrdinalIgnoreCase)
                || string.Equals(token, "microphone", StringComparison.OrdinalIgnoreCase)
                || string.Equals(token, "earphone", StringComparison.OrdinalIgnoreCase)
                || string.Equals(token, "composite", StringComparison.OrdinalIgnoreCase);
        }

        private static string NormalizeName(string name)
        {
            Span<char> buf = name.Length <= 256 ? stackalloc char[name.Length] : new char[name.Length];
            int len = 0;
            bool lastSpace = true;
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                if (char.IsLetterOrDigit(c))
                {
                    buf[len++] = char.ToLowerInvariant(c);
                    lastSpace = false;
                }
                else if (!lastSpace)
                {
                    buf[len++] = ' ';
                    lastSpace = true;
                }
            }
            if (len > 0 && buf[len - 1] == ' ') len--;
            return new string(buf.Slice(0, len));
        }
    }
}
