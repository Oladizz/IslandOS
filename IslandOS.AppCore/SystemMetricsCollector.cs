using System;
using System.Collections.Generic;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Threading;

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
        public bool HasDiskMetrics { get; set; }
        public string DiskLabel { get; set; } = "";
        public double DiskFreeGb { get; set; }
        public double DiskTotalGb { get; set; }
        public int DiskUsedPercent { get; set; }
    }

    public readonly struct DiskMetricsSnapshot
    {
        public bool Available { get; init; }
        public string DriveLabel { get; init; }
        public double FreeGb { get; init; }
        public double TotalGb { get; init; }
        public int UsedPercent { get; init; }
    }

    public readonly struct RamMetricsSnapshot
    {
        public int RamPercent { get; init; }
        public double RamUsedGb { get; init; }
        public double RamTotalGb { get; init; }
    }

    internal readonly struct SystemCpuTimes
    {
        public ulong Idle { get; init; }
        public ulong Kernel { get; init; }
        public ulong User { get; init; }
    }

    internal readonly struct NetworkInterfaceSample
    {
        public OperationalStatus OperationalStatus { get; init; }
        public NetworkInterfaceType NetworkInterfaceType { get; init; }
        public string Name { get; init; }
        public string Description { get; init; }
        public long Speed { get; init; }
        public long BytesReceived { get; init; }
        public long BytesSent { get; init; }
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
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetSystemTimes(out FILETIME lpIdleTime, out FILETIME lpKernelTime, out FILETIME lpUserTime);

        private readonly Func<RamMetricsSnapshot> _readRam;
        private readonly Func<SystemCpuTimes?> _readCpuTimes;
        private readonly Func<long> _getTickCount64;
        private readonly Func<IEnumerable<NetworkInterfaceSample>> _getNetworkInterfaces;
        private readonly Func<DiskMetricsSnapshot> _readDisk;

        private readonly object _sampleLock = new object();
        private int _sampleEpoch;

        private ulong _prevIdle;
        private ulong _prevKernel;
        private ulong _prevUser;
        private bool _hasCpuSample;

        private long _prevBytesRecv;
        private long _prevBytesSent;
        private long _prevNetTick;
        private bool _hasNetSample;

        private long _fullCollectCount;
        private long _ramOnlyCollectCount;

        public long FullCollectCount => Volatile.Read(ref _fullCollectCount);
        public long RamOnlyCollectCount => Volatile.Read(ref _ramOnlyCollectCount);

        public SystemMetricsCollector()
            : this(
                ReadRamMetricsSnapshot,
                ReadCpuTimesNative,
                () => Environment.TickCount64,
                ReadNetworkInterfacesNative,
                ReadSystemDriveSnapshot)
        {
        }

        internal SystemMetricsCollector(
            Func<RamMetricsSnapshot> readRam,
            Func<SystemCpuTimes?> readCpuTimes,
            Func<long> getTickCount64,
            Func<IEnumerable<NetworkInterfaceSample>> getNetworkInterfaces,
            Func<DiskMetricsSnapshot> readDisk = null)
        {
            _readRam = readRam ?? throw new ArgumentNullException(nameof(readRam));
            _readCpuTimes = readCpuTimes ?? throw new ArgumentNullException(nameof(readCpuTimes));
            _getTickCount64 = getTickCount64 ?? throw new ArgumentNullException(nameof(getTickCount64));
            _getNetworkInterfaces = getNetworkInterfaces ?? throw new ArgumentNullException(nameof(getNetworkInterfaces));
            _readDisk = readDisk ?? (() => default);
        }

        public void ResetSamples()
        {
            lock (_sampleLock)
            {
                _hasCpuSample = false;
                _hasNetSample = false;
                _sampleEpoch++;
            }
        }

        private static RamMetricsSnapshot ReadRamMetricsSnapshot()
        {
            try
            {
                var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
                if (GlobalMemoryStatusEx(ref mem))
                {
                    return new RamMetricsSnapshot
                    {
                        RamPercent = (int)Math.Clamp(mem.dwMemoryLoad, 0u, 100u),
                        RamTotalGb = mem.ullTotalPhys / (1024.0 * 1024.0 * 1024.0),
                        RamUsedGb = (mem.ullTotalPhys - mem.ullAvailPhys) / (1024.0 * 1024.0 * 1024.0)
                    };
                }
            }
            catch { }

            return default;
        }

        private static SystemCpuTimes? ReadCpuTimesNative()
        {
            if (GetSystemTimes(out FILETIME idleFt, out FILETIME kernelFt, out FILETIME userFt))
            {
                return new SystemCpuTimes
                {
                    Idle = idleFt.ToUInt64(),
                    Kernel = kernelFt.ToUInt64(),
                    User = userFt.ToUInt64()
                };
            }

            return null;
        }

        private static IEnumerable<NetworkInterfaceSample> ReadNetworkInterfacesNative()
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                long bytesRecv = 0;
                long bytesSent = 0;
                try
                {
                    var stats = nic.GetIPStatistics();
                    bytesRecv = stats.BytesReceived;
                    bytesSent = stats.BytesSent;
                }
                catch { }

                yield return new NetworkInterfaceSample
                {
                    OperationalStatus = nic.OperationalStatus,
                    NetworkInterfaceType = nic.NetworkInterfaceType,
                    Name = nic.Name,
                    Description = nic.Description,
                    Speed = nic.Speed,
                    BytesReceived = bytesRecv,
                    BytesSent = bytesSent
                };
            }
        }

        /// <summary>
        /// Lightweight RAM-only probe using GlobalMemoryStatusEx (no CPU delta, no NIC scan).
        /// Safe for low-frequency collapsed idle checks.
        /// </summary>
        public RamMetricsSnapshot CollectRamOnly()
        {
            Interlocked.Increment(ref _ramOnlyCollectCount);
            try
            {
                return _readRam();
            }
            catch
            {
                return default;
            }
        }

        /// <summary>
        /// Full system telemetry (RAM, CPU, uptime, NIC throughput & status).
        /// Should only be invoked while the expanded System tab is actively visible.
        /// Thread-safe for background execution alongside concurrent ResetSamples / CollectRamOnly calls.
        /// </summary>
        public SystemMetricsSnapshot Collect()
        {
            Interlocked.Increment(ref _fullCollectCount);

            int startEpoch;
            lock (_sampleLock)
            {
                startEpoch = _sampleEpoch;
            }

            RamMetricsSnapshot ram;
            try
            {
                ram = _readRam();
            }
            catch
            {
                ram = default;
            }

            var snap = new SystemMetricsSnapshot
            {
                Uptime = TimeSpan.FromMilliseconds(_getTickCount64()),
                RamPercent = ram.RamPercent,
                RamTotalGb = ram.RamTotalGb,
                RamUsedGb = ram.RamUsedGb
            };

            // 2. CPU
            try
            {
                SystemCpuTimes? cpuSample = _readCpuTimes();
                if (cpuSample.HasValue)
                {
                    ulong idle = cpuSample.Value.Idle;
                    ulong kernel = cpuSample.Value.Kernel;
                    ulong user = cpuSample.Value.User;

                    lock (_sampleLock)
                    {
                        if (_sampleEpoch == startEpoch)
                        {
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
                }
            }
            catch { }

            // 3. Network Interfaces (Ethernet, Wi-Fi, Throughput)
            try
            {
                long totalRecv = 0;
                long totalSent = 0;

                foreach (var nic in _getNetworkInterfaces() ?? Array.Empty<NetworkInterfaceSample>())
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

                    totalRecv += nic.BytesReceived;
                    totalSent += nic.BytesSent;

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

                long nowTick = _getTickCount64();
                lock (_sampleLock)
                {
                    if (_sampleEpoch == startEpoch)
                    {
                        if (_hasNetSample && nowTick > _prevNetTick)
                        {
                            double dtSec = (nowTick - _prevNetTick) / 1000.0;
                            if (dtSec > 0.05 && dtSec < 10.0)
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
                }
            }
            catch { }

            // 4. System Drive Storage
            try
            {
                DiskMetricsSnapshot disk = _readDisk();
                if (disk.Available && disk.TotalGb > 0)
                {
                    snap.HasDiskMetrics = true;
                    snap.DiskLabel = string.IsNullOrWhiteSpace(disk.DriveLabel) ? "C:" : disk.DriveLabel;
                    snap.DiskFreeGb = disk.FreeGb;
                    snap.DiskTotalGb = disk.TotalGb;
                    snap.DiskUsedPercent = Math.Clamp(disk.UsedPercent, 0, 100);
                }
            }
            catch { }

            return snap;
        }

        private static DiskMetricsSnapshot ReadSystemDriveSnapshot()
        {
            try
            {
                string root = System.IO.Path.GetPathRoot(Environment.SystemDirectory);
                if (string.IsNullOrWhiteSpace(root)) root = "C:\\";
                var drive = new System.IO.DriveInfo(root);
                if (!drive.IsReady || drive.TotalSize <= 0) return default;

                double totalGb = drive.TotalSize / (1024.0 * 1024.0 * 1024.0);
                double freeGb = drive.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0);
                int usedPct = (int)Math.Clamp(Math.Round((totalGb - freeGb) / totalGb * 100.0), 0, 100);
                string label = root.TrimEnd('\\', '/');
                if (string.IsNullOrWhiteSpace(label)) label = "OS";

                return new DiskMetricsSnapshot
                {
                    Available = true,
                    DriveLabel = label,
                    FreeGb = freeGb,
                    TotalGb = totalGb,
                    UsedPercent = usedPct
                };
            }
            catch
            {
                return default;
            }
        }

        public static string FormatStorageGb(double gb)
        {
            if (gb >= 1000.0)
                return $"{gb / 1024.0:F1} TB";
            if (gb >= 100.0)
                return $"{gb:F0} GB";
            return $"{Math.Max(0.0, gb):F1} GB";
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
}
