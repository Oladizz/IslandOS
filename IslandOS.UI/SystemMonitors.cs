using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace IslandOS.UI
{
    public sealed class SystemMetricsSnapshot
    {
        public int CpuPercent { get; set; }
        public int RamPercent { get; set; }
        public double RamUsedGb { get; set; }
        public double RamTotalGb { get; set; }
        public double NetDownBytesPerSec { get; set; }
        public double NetUpBytesPerSec { get; set; }
        public bool IsEthernetConnected { get; set; }
        public string EthernetName { get; set; } = "";
        public long EthernetSpeedMbps { get; set; }
        public bool IsWifiConnected { get; set; }
        public string WifiName { get; set; } = "";
        public TimeSpan Uptime { get; set; }
    }

    public sealed class SystemMetricsCollector
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FILETIME
        {
            public uint dwLowDateTime;
            public uint dwHighDateTime;
            public ulong ToUInt64() => ((ulong)dwHighDateTime << 32) | dwLowDateTime;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetSystemTimes(out FILETIME lpIdleTime, out FILETIME lpKernelTime, out FILETIME lpUserTime);

        private ulong _prevIdle;
        private ulong _prevKernel;
        private ulong _prevUser;
        private bool _hasCpuSample;

        private long _prevBytesRecv;
        private long _prevBytesSent;
        private long _prevNetTick;
        private bool _hasNetSample;

        public SystemMetricsSnapshot Collect()
        {
            var snap = new SystemMetricsSnapshot
            {
                Uptime = TimeSpan.FromMilliseconds(Environment.TickCount64)
            };

            // 1. RAM
            try
            {
                var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
                if (GlobalMemoryStatusEx(ref mem))
                {
                    snap.RamPercent = (int)Math.Clamp(mem.dwMemoryLoad, 0u, 100u);
                    snap.RamTotalGb = mem.ullTotalPhys / (1024.0 * 1024.0 * 1024.0);
                    snap.RamUsedGb = (mem.ullTotalPhys - mem.ullAvailPhys) / (1024.0 * 1024.0 * 1024.0);
                }
            }
            catch { }

            // 2. CPU
            try
            {
                if (GetSystemTimes(out FILETIME idleFt, out FILETIME kernelFt, out FILETIME userFt))
                {
                    ulong idle = idleFt.ToUInt64();
                    ulong kernel = kernelFt.ToUInt64();
                    ulong user = userFt.ToUInt64();

                    if (_hasCpuSample)
                    {
                        ulong dIdle = idle - _prevIdle;
                        ulong dKernel = kernel - _prevKernel;
                        ulong dUser = user - _prevUser;
                        ulong total = dKernel + dUser;
                        if (total > 0)
                        {
                            double busy = (double)(total - dIdle) / total * 100.0;
                            snap.CpuPercent = (int)Math.Clamp(Math.Round(busy), 0, 100);
                        }
                    }

                    _prevIdle = idle;
                    _prevKernel = kernel;
                    _prevUser = user;
                    _hasCpuSample = true;
                }
            }
            catch { }

            // 3. Network Interfaces (Ethernet, Wi-Fi, Throughput)
            try
            {
                long totalRecv = 0;
                long totalSent = 0;

                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up)
                        continue;

                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                        nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
                        continue;

                    string descLower = (nic.Description ?? "").ToLowerInvariant();
                    string nameLower = (nic.Name ?? "").ToLowerInvariant();
                    if (descLower.Contains("virtual") || descLower.Contains("vethernet") ||
                        descLower.Contains("vmware") || descLower.Contains("vbox") ||
                        descLower.Contains("hyper-v") || descLower.Contains("loopback") ||
                        descLower.Contains("bluetooth") || nameLower.Contains("vethernet"))
                        continue;

                    try
                    {
                        var stats = nic.GetIPStatistics();
                        totalRecv += stats.BytesReceived;
                        totalSent += stats.BytesSent;
                    }
                    catch { }

                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
                    {
                        snap.IsWifiConnected = true;
                        if (string.IsNullOrWhiteSpace(snap.WifiName))
                            snap.WifiName = nic.Name;
                    }
                    else if (nic.NetworkInterfaceType == NetworkInterfaceType.Ethernet ||
                             nic.NetworkInterfaceType == NetworkInterfaceType.GigabitEthernet ||
                             nic.NetworkInterfaceType == NetworkInterfaceType.FastEthernetT ||
                             nic.NetworkInterfaceType == NetworkInterfaceType.Ethernet3Megabit)
                    {
                        snap.IsEthernetConnected = true;
                        if (string.IsNullOrWhiteSpace(snap.EthernetName))
                        {
                            snap.EthernetName = nic.Name;
                            snap.EthernetSpeedMbps = nic.Speed > 0 ? nic.Speed / 1_000_000 : 0;
                        }
                    }
                }

                long nowTick = Environment.TickCount64;
                if (_hasNetSample && nowTick > _prevNetTick)
                {
                    double dtSec = (nowTick - _prevNetTick) / 1000.0;
                    if (dtSec > 0.05)
                    {
                        snap.NetDownBytesPerSec = Math.Max(0, (totalRecv - _prevBytesRecv) / dtSec);
                        snap.NetUpBytesPerSec = Math.Max(0, (totalSent - _prevBytesSent) / dtSec);
                    }
                }

                _prevBytesRecv = totalRecv;
                _prevBytesSent = totalSent;
                _prevNetTick = nowTick;
                _hasNetSample = true;
            }
            catch { }

            return snap;
        }

        public static string FormatSpeed(double bytesPerSec)
        {
            if (bytesPerSec >= 1024 * 1024)
                return $"{bytesPerSec / (1024.0 * 1024.0):F1} MB/s";
            if (bytesPerSec >= 1024)
                return $"{bytesPerSec / 1024.0:F0} KB/s";
            return $"{bytesPerSec:F0} B/s";
        }
    }

    public static class AudioVolumeController
    {
        private static readonly Guid CLSID_MMDeviceEnumerator = new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E");
        private static readonly Guid IID_IAudioEndpointVolume = new Guid("5CDF2C82-841E-4546-9722-0CF74078229A");

        [ComImport]
        [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            [PreserveSig]
            int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IntPtr ppDevices);

            [PreserveSig]
            int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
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

        [ComImport]
        [Guid("5CDF2C82-841E-4546-9722-0CF74078229A")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioEndpointVolume
        {
            [PreserveSig] int RegisterControlChangeNotify(IntPtr pNotify);
            [PreserveSig] int UnregisterControlChangeNotify(IntPtr pNotify);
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

        private static IAudioEndpointVolume GetEndpointVolume(out IMMDeviceEnumerator enumerator, out IMMDevice device, int dataFlow = 0, int role = 1)
        {
            enumerator = null;
            device = null;
            try
            {
                Type enumType = Type.GetTypeFromCLSID(CLSID_MMDeviceEnumerator);
                if (enumType == null) return null;

                enumerator = Activator.CreateInstance(enumType) as IMMDeviceEnumerator;
                if (enumerator == null) return null;

                // dataFlow: eRender = 0, eCapture = 1; role: eConsole = 0, eMultimedia = 1, eCommunications = 2
                int hr = enumerator.GetDefaultAudioEndpoint(dataFlow, role, out device);
                if (hr != 0 || device == null) return null;

                Guid iid = IID_IAudioEndpointVolume;
                hr = device.Activate(ref iid, 23 /* CLSCTX_ALL */, IntPtr.Zero, out object volObj);
                if (hr != 0 || volObj == null) return null;

                return volObj as IAudioEndpointVolume;
            }
            catch
            {
                return null;
            }
        }

        private static void SafeRelease(object comObj)
        {
            try
            {
                if (comObj != null && Marshal.IsComObject(comObj))
                    Marshal.ReleaseComObject(comObj);
            }
            catch { }
        }

        public static bool TryGetVolume(out int percent, out bool isMuted)
        {
            percent = 0;
            isMuted = false;
            IMMDeviceEnumerator enumerator = null;
            IMMDevice device = null;
            IAudioEndpointVolume vol = null;
            try
            {
                vol = GetEndpointVolume(out enumerator, out device);
                if (vol == null) return false;

                if (vol.GetMasterVolumeLevelScalar(out float scalar) != 0) return false;
                vol.GetMute(out bool muted);

                percent = (int)Math.Clamp(Math.Round(scalar * 100.0f), 0, 100);
                isMuted = muted;
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                SafeRelease(vol);
                SafeRelease(device);
                SafeRelease(enumerator);
            }
        }

        public static bool TrySetVolume(int percent)
        {
            IMMDeviceEnumerator enumerator = null;
            IMMDevice device = null;
            IAudioEndpointVolume vol = null;
            try
            {
                vol = GetEndpointVolume(out enumerator, out device);
                if (vol == null) return false;

                float scalar = Math.Clamp(percent, 0, 100) / 100.0f;
                Guid ctx = Guid.Empty;
                int hr = vol.SetMasterVolumeLevelScalar(scalar, ref ctx);
                if (percent > 0)
                {
                    vol.SetMute(false, ref ctx);
                }
                return hr == 0;
            }
            catch
            {
                return false;
            }
            finally
            {
                SafeRelease(vol);
                SafeRelease(device);
                SafeRelease(enumerator);
            }
        }

        public static bool TrySetMute(bool mute)
        {
            IMMDeviceEnumerator enumerator = null;
            IMMDevice device = null;
            IAudioEndpointVolume vol = null;
            try
            {
                vol = GetEndpointVolume(out enumerator, out device);
                if (vol == null) return false;

                Guid ctx = Guid.Empty;
                return vol.SetMute(mute, ref ctx) == 0;
            }
            catch
            {
                return false;
            }
            finally
            {
                SafeRelease(vol);
                SafeRelease(device);
                SafeRelease(enumerator);
            }
        }

        public static string GetDefaultOutputDeviceName()
        {
            IMMDeviceEnumerator enumerator = null;
            IMMDevice device = null;
            IPropertyStore store = null;
            PROPVARIANT pv = default;
            try
            {
                Type enumType = Type.GetTypeFromCLSID(CLSID_MMDeviceEnumerator);
                if (enumType == null) return "";

                enumerator = Activator.CreateInstance(enumType) as IMMDeviceEnumerator;
                if (enumerator == null) return "";

                if (enumerator.GetDefaultAudioEndpoint(0, 1, out device) != 0 || device == null)
                    return "";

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
                SafeRelease(device);
                SafeRelease(enumerator);
            }
        }

        public static bool TryGetMicMute(out bool isMuted)
        {
            isMuted = false;
            IMMDeviceEnumerator enumerator = null;
            IMMDevice device = null;
            IAudioEndpointVolume vol = null;
            try
            {
                vol = GetEndpointVolume(out enumerator, out device, dataFlow: 1, role: 2);
                if (vol == null) vol = GetEndpointVolume(out enumerator, out device, dataFlow: 1, role: 0);
                if (vol == null) return false;
                return vol.GetMute(out isMuted) == 0;
            }
            catch
            {
                return false;
            }
            finally
            {
                SafeRelease(vol);
                SafeRelease(device);
                SafeRelease(enumerator);
            }
        }

        public static bool TrySetMicMute(bool mute)
        {
            IMMDeviceEnumerator enumerator = null;
            IMMDevice device = null;
            IAudioEndpointVolume vol = null;
            try
            {
                vol = GetEndpointVolume(out enumerator, out device, dataFlow: 1, role: 2);
                if (vol == null) vol = GetEndpointVolume(out enumerator, out device, dataFlow: 1, role: 0);
                if (vol == null) return false;
                Guid ctx = Guid.Empty;
                return vol.SetMute(mute, ref ctx) == 0;
            }
            catch
            {
                return false;
            }
            finally
            {
                SafeRelease(vol);
                SafeRelease(device);
                SafeRelease(enumerator);
            }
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
        private static bool _lcdSupported = true;

        public static bool TryGetBrightness(IntPtr hwnd, out int percent, bool allowDdcFallback = false)
        {
            percent = -1;

            // 1. Fast path: \\.\LCD (works on all Windows laptops & tablets in < 1ms)
            if (_lcdSupported)
            {
                IntPtr hLcd = CreateFile(@"\\.\LCD", GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
                if (hLcd != IntPtr.Zero && hLcd != INVALID_HANDLE_VALUE)
                {
                    try
                    {
                        if (DeviceIoControl(hLcd, IOCTL_VIDEO_QUERY_DISPLAY_BRIGHTNESS, IntPtr.Zero, 0,
                            out DISPLAY_BRIGHTNESS db, (uint)Marshal.SizeOf<DISPLAY_BRIGHTNESS>(), out _, IntPtr.Zero))
                        {
                            // ucDisplayPolicy: 1 = AC, 2 = DC, 3 = Both
                            byte val = (db.ucDisplayPolicy == 2) ? db.ucDCBrightness : db.ucACBrightness;
                            percent = Math.Clamp((int)val, 0, 100);
                            return true;
                        }
                    }
                    catch { }
                    finally
                    {
                        CloseHandle(hLcd);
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
                    IntPtr hMon = MonitorFromWindow(hwnd, 1 /* MONITOR_DEFAULTTOPRIMARY */);
                    if (hMon != IntPtr.Zero && GetNumberOfPhysicalMonitorsFromHMONITOR(hMon, out uint count) && count > 0)
                    {
                        var mons = new PHYSICAL_MONITOR[count];
                        if (GetPhysicalMonitorsFromHMONITOR(hMon, count, mons))
                        {
                            try
                            {
                                if (GetMonitorBrightness(mons[0].hPhysicalMonitor, out uint min, out uint cur, out uint max) && max > min)
                                {
                                    percent = (int)Math.Clamp(Math.Round((cur - min) * 100.0 / (max - min)), 0, 100);
                                    return true;
                                }
                            }
                            finally
                            {
                                DestroyPhysicalMonitors(count, mons);
                            }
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

            // 1. Try \\.\LCD first
            IntPtr hLcd = CreateFile(@"\\.\LCD", GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            if (hLcd != IntPtr.Zero && hLcd != INVALID_HANDLE_VALUE)
            {
                try
                {
                    var db = new DISPLAY_BRIGHTNESS
                    {
                        ucDisplayPolicy = 3, // Both AC & DC
                        ucACBrightness = clamped,
                        ucDCBrightness = clamped
                    };
                    if (DeviceIoControl(hLcd, IOCTL_VIDEO_SET_DISPLAY_BRIGHTNESS, ref db, (uint)Marshal.SizeOf<DISPLAY_BRIGHTNESS>(),
                        IntPtr.Zero, 0, out _, IntPtr.Zero))
                    {
                        _lcdSupported = true;
                        return true;
                    }
                }
                catch { }
                finally
                {
                    CloseHandle(hLcd);
                }
            }

            // 2. Fallback: External monitor DDC/CI
            if (hwnd != IntPtr.Zero)
            {
                try
                {
                    IntPtr hMon = MonitorFromWindow(hwnd, 1);
                    if (hMon != IntPtr.Zero && GetNumberOfPhysicalMonitorsFromHMONITOR(hMon, out uint count) && count > 0)
                    {
                        var mons = new PHYSICAL_MONITOR[count];
                        if (GetPhysicalMonitorsFromHMONITOR(hMon, count, mons))
                        {
                            try
                            {
                                if (GetMonitorBrightness(mons[0].hPhysicalMonitor, out uint min, out _, out uint max) && max > min)
                                {
                                    uint target = min + (uint)Math.Round(clamped / 100.0 * (max - min));
                                    return SetMonitorBrightness(mons[0].hPhysicalMonitor, target);
                                }
                            }
                            finally
                            {
                                DestroyPhysicalMonitors(count, mons);
                            }
                        }
                    }
                }
                catch { }
            }

            return false;
        }
    }

    public static class BluetoothMonitor
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct BLUETOOTH_DEVICE_SEARCH_PARAMS
        {
            public uint dwSize;
            [MarshalAs(UnmanagedType.Bool)] public bool fReturnAuthenticated;
            [MarshalAs(UnmanagedType.Bool)] public bool fReturnRemembered;
            [MarshalAs(UnmanagedType.Bool)] public bool fReturnUnknown;
            [MarshalAs(UnmanagedType.Bool)] public bool fReturnConnected;
            [MarshalAs(UnmanagedType.Bool)] public bool fIssueInquiry;
            public byte cTimeoutMultiplier;
            public IntPtr hRadio;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SYSTEMTIME
        {
            public ushort wYear, wMonth, wDayOfWeek, wDay, wHour, wMinute, wSecond, wMilliseconds;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct BLUETOOTH_DEVICE_INFO
        {
            public uint dwSize;
            public ulong Address;
            public uint ulClassofDevice;
            [MarshalAs(UnmanagedType.Bool)] public bool fConnected;
            [MarshalAs(UnmanagedType.Bool)] public bool fRemembered;
            [MarshalAs(UnmanagedType.Bool)] public bool fAuthenticated;
            public SYSTEMTIME stLastSeen;
            public SYSTEMTIME stLastUsed;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)]
            public string szName;
        }

        [DllImport("BluetoothAPIs.dll", SetLastError = true)]
        private static extern IntPtr BluetoothFindFirstDevice(ref BLUETOOTH_DEVICE_SEARCH_PARAMS pbtsp, ref BLUETOOTH_DEVICE_INFO pbtdi);

        [DllImport("BluetoothAPIs.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool BluetoothFindNextDevice(IntPtr hFind, ref BLUETOOTH_DEVICE_INFO pbtdi);

        [DllImport("BluetoothAPIs.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool BluetoothFindDeviceClose(IntPtr hFind);

        public static List<string> GetConnectedDeviceNames()
        {
            var connected = new List<string>();
            try
            {
                var search = new BLUETOOTH_DEVICE_SEARCH_PARAMS
                {
                    dwSize = (uint)Marshal.SizeOf<BLUETOOTH_DEVICE_SEARCH_PARAMS>(),
                    fReturnAuthenticated = true,
                    fReturnRemembered = true,
                    fReturnUnknown = false,
                    fReturnConnected = true,
                    fIssueInquiry = false,
                    cTimeoutMultiplier = 0,
                    hRadio = IntPtr.Zero
                };

                var info = new BLUETOOTH_DEVICE_INFO
                {
                    dwSize = (uint)Marshal.SizeOf<BLUETOOTH_DEVICE_INFO>()
                };

                IntPtr hFind = BluetoothFindFirstDevice(ref search, ref info);
                if (hFind != IntPtr.Zero)
                {
                    try
                    {
                        do
                        {
                            if (info.fConnected && !string.IsNullOrWhiteSpace(info.szName))
                            {
                                connected.Add(info.szName.Trim());
                            }
                        } while (BluetoothFindNextDevice(hFind, ref info));
                    }
                    finally
                    {
                        BluetoothFindDeviceClose(hFind);
                    }
                }
            }
            catch { }

            return connected.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
    }
}
