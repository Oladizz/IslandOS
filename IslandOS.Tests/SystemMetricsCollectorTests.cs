using System;
using System.Collections.Generic;
using System.Net.NetworkInformation;
using IslandOS.UI;
using Xunit;

namespace IslandOS.Tests
{
    public sealed class SystemMetricsCollectorTests
    {
        [Fact]
        public void CollectRamOnly_ProbesOnlyMemoryWithoutInvokingCpuOrNetworkProbes()
        {
            int ramCalls = 0;
            int cpuCalls = 0;
            int nicCalls = 0;

            var collector = new SystemMetricsCollector(
                readRam: () =>
                {
                    ramCalls++;
                    return new RamMetricsSnapshot { RamPercent = 64, RamUsedGb = 10.24, RamTotalGb = 16.0 };
                },
                readCpuTimes: () =>
                {
                    cpuCalls++;
                    return new SystemCpuTimes { Idle = 100, Kernel = 200, User = 100 };
                },
                getTickCount64: () => 10_000,
                getNetworkInterfaces: () =>
                {
                    nicCalls++;
                    return Array.Empty<NetworkInterfaceSample>();
                });

            var ram = collector.CollectRamOnly();

            Assert.Equal(64, ram.RamPercent);
            Assert.Equal(10.24, ram.RamUsedGb, 2);
            Assert.Equal(16.0, ram.RamTotalGb, 2);
            Assert.Equal(1, ramCalls);
            Assert.Equal(0, cpuCalls);
            Assert.Equal(0, nicCalls);
            Assert.Equal(1, collector.RamOnlyCollectCount);
            Assert.Equal(0, collector.FullCollectCount);
        }

        [Fact]
        public void Collect_ComputesCpuDeltaClampsToBoundsAndResetsOnResetSamples()
        {
            var cpuSequence = new Queue<SystemCpuTimes>(new[]
            {
                // Baseline: idle=100, kernel=200, user=100
                new SystemCpuTimes { Idle = 100, Kernel = 200, User = 100 },
                // +25 idle, +50 kernel, +50 user => total=100, busy=75%
                new SystemCpuTimes { Idle = 125, Kernel = 250, User = 150 },
                // +0 idle, +60 kernel, +40 user => total=100, busy=100%
                new SystemCpuTimes { Idle = 125, Kernel = 310, User = 190 },
                // After ResetSamples: new baseline
                new SystemCpuTimes { Idle = 500, Kernel = 700, User = 300 },
                // +100 idle, +100 kernel, +0 user => total=100, busy=0%
                new SystemCpuTimes { Idle = 600, Kernel = 800, User = 300 }
            });

            var collector = new SystemMetricsCollector(
                readRam: () => new RamMetricsSnapshot { RamPercent = 50, RamUsedGb = 8, RamTotalGb = 16 },
                readCpuTimes: () => cpuSequence.Dequeue(),
                getTickCount64: () => 5000,
                getNetworkInterfaces: () => Array.Empty<NetworkInterfaceSample>());

            // 1. Baseline sample produces 0% CPU
            var s1 = collector.Collect();
            Assert.Equal(0, s1.CpuPercent);
            Assert.Equal(TimeSpan.FromSeconds(5), s1.Uptime);

            // 2. 75% busy
            var s2 = collector.Collect();
            Assert.Equal(75, s2.CpuPercent);

            // 3. 100% busy
            var s3 = collector.Collect();
            Assert.Equal(100, s3.CpuPercent);

            // 4. ResetSamples invalidates previous baseline
            collector.ResetSamples();
            var s4 = collector.Collect();
            Assert.Equal(0, s4.CpuPercent);

            // 5. 0% busy
            var s5 = collector.Collect();
            Assert.Equal(0, s5.CpuPercent);
            Assert.Equal(5, collector.FullCollectCount);
        }

        [Fact]
        public void Collect_FiltersVirtualLoopbackTunnelAndDownAdaptersAndComputesThroughput()
        {
            long nowTick = 10_000;
            long ethRecv = 1_000_000;
            long ethSent = 500_000;
            long wifiRecv = 200_000;
            long wifiSent = 100_000;

            var collector = new SystemMetricsCollector(
                readRam: () => default,
                readCpuTimes: () => null,
                getTickCount64: () => nowTick,
                getNetworkInterfaces: () => new[]
                {
                    new NetworkInterfaceSample
                    {
                        OperationalStatus = OperationalStatus.Down,
                        NetworkInterfaceType = NetworkInterfaceType.Ethernet,
                        Name = "DownEth",
                        Description = "Intel Ethernet",
                        Speed = 1_000_000_000,
                        BytesReceived = 9_999_999,
                        BytesSent = 9_999_999
                    },
                    new NetworkInterfaceSample
                    {
                        OperationalStatus = OperationalStatus.Up,
                        NetworkInterfaceType = NetworkInterfaceType.Loopback,
                        Name = "Loopback",
                        Description = "Software Loopback",
                        BytesReceived = 9_999_999,
                        BytesSent = 9_999_999
                    },
                    new NetworkInterfaceSample
                    {
                        OperationalStatus = OperationalStatus.Up,
                        NetworkInterfaceType = NetworkInterfaceType.Tunnel,
                        Name = "VPNTunnel",
                        Description = "WireGuard Tunnel",
                        BytesReceived = 9_999_999,
                        BytesSent = 9_999_999
                    },
                    new NetworkInterfaceSample
                    {
                        OperationalStatus = OperationalStatus.Up,
                        NetworkInterfaceType = NetworkInterfaceType.Ethernet,
                        Name = "vEthernet (WSL)",
                        Description = "Hyper-V Virtual Ethernet Adapter",
                        Speed = 10_000_000_000,
                        BytesReceived = 9_999_999,
                        BytesSent = 9_999_999
                    },
                    new NetworkInterfaceSample
                    {
                        OperationalStatus = OperationalStatus.Up,
                        NetworkInterfaceType = NetworkInterfaceType.Ethernet,
                        Name = "Ethernet",
                        Description = "Realtek PCIe GbE Family Controller",
                        Speed = 1_000_000_000,
                        BytesReceived = ethRecv,
                        BytesSent = ethSent
                    },
                    new NetworkInterfaceSample
                    {
                        OperationalStatus = OperationalStatus.Up,
                        NetworkInterfaceType = NetworkInterfaceType.Wireless80211,
                        Name = "Wi-Fi",
                        Description = "Intel Wi-Fi 6E AX211",
                        Speed = 866_000_000,
                        BytesReceived = wifiRecv,
                        BytesSent = wifiSent
                    }
                });

            // 1. Baseline sample
            var s1 = collector.Collect();
            Assert.True(s1.IsEthernetConnected);
            Assert.Equal("Ethernet", s1.EthernetName);
            Assert.Equal(1000, s1.EthernetSpeedMbps);
            Assert.True(s1.IsWifiConnected);
            Assert.Equal("Wi-Fi", s1.WifiName);
            Assert.Equal(0, s1.NetDownBytesPerSec);
            Assert.Equal(0, s1.NetUpBytesPerSec);

            // 2. Advance 2.0 seconds, +200 KB down total, +100 KB up total
            nowTick += 2_000;
            ethRecv += 150_000;
            wifiRecv += 50_000;
            ethSent += 60_000;
            wifiSent += 40_000;

            var s2 = collector.Collect();
            Assert.Equal(100_000.0, s2.NetDownBytesPerSec, 1);
            Assert.Equal(50_000.0, s2.NetUpBytesPerSec, 1);

            // 3. Interval >= 10s is ignored as stale
            nowTick += 12_000;
            ethRecv += 500_000;
            var s3 = collector.Collect();
            Assert.Equal(0, s3.NetDownBytesPerSec);
            Assert.Equal(0, s3.NetUpBytesPerSec);

            // 4. Negative byte delta (adapter reset) clamps to 0
            nowTick += 1_000;
            ethRecv = 0;
            wifiRecv = 0;
            ethSent = 0;
            wifiSent = 0;
            var s4 = collector.Collect();
            Assert.Equal(0, s4.NetDownBytesPerSec);
            Assert.Equal(0, s4.NetUpBytesPerSec);
        }

        [Theory]
        [InlineData(0, "0 B/s")]
        [InlineData(512, "512 B/s")]
        [InlineData(2048, "2 KB/s")]
        [InlineData(2 * 1024 * 1024, "2.0 MB/s")]
        public void FormatSpeed_FormatsBytesKilobytesAndMegabytes(double bytesPerSec, string expected)
        {
            Assert.Equal(expected, SystemMetricsCollector.FormatSpeed(bytesPerSec));
        }

        [Fact]
        public void Collect_PopulatesDiskMetricsAndLeavesUnavailableWhenAbsent()
        {
            var withDisk = new SystemMetricsCollector(
                readRam: () => default,
                readCpuTimes: () => null,
                getTickCount64: () => 1000,
                getNetworkInterfaces: () => Array.Empty<NetworkInterfaceSample>(),
                readDisk: () => new DiskMetricsSnapshot
                {
                    Available = true,
                    DriveLabel = "C:",
                    FreeGb = 128.4,
                    TotalGb = 512.0,
                    UsedPercent = 75
                });

            var snap = withDisk.Collect();
            Assert.True(snap.HasDiskMetrics);
            Assert.Equal("C:", snap.DiskLabel);
            Assert.Equal(128.4, snap.DiskFreeGb, 1);
            Assert.Equal(512.0, snap.DiskTotalGb, 1);
            Assert.Equal(75, snap.DiskUsedPercent);
            Assert.False(snap.IsWifiConnected);
            Assert.False(snap.IsEthernetConnected);

            var withoutDisk = new SystemMetricsCollector(
                readRam: () => default,
                readCpuTimes: () => null,
                getTickCount64: () => 1000,
                getNetworkInterfaces: () => Array.Empty<NetworkInterfaceSample>(),
                readDisk: () => default);

            Assert.False(withoutDisk.Collect().HasDiskMetrics);
        }

        [Theory]
        [InlineData(42.5, "42.5 GB")]
        [InlineData(128.4, "128 GB")]
        [InlineData(1536.0, "1.5 TB")]
        public void FormatStorageGb_FormatsGigabytesAndTerabytes(double gb, string expected)
        {
            Assert.Equal(expected, SystemMetricsCollector.FormatStorageGb(gb));
        }
    }
}
