using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Xml.Linq;
using Xunit;

namespace IslandOS.UI.Tests
{
    public class DeviceAndPrivacyCueTests
    {
        private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";

        private static string LocateUiFile(params string[] relativePathParts)
        {
            string dir = AppContext.BaseDirectory;
            while (!string.IsNullOrEmpty(dir))
            {
                string[] parts = new string[relativePathParts.Length + 2];
                parts[0] = dir;
                parts[1] = "IslandOS.UI";
                Array.Copy(relativePathParts, 0, parts, 2, relativePathParts.Length);

                string candidate = Path.Combine(parts);
                if (File.Exists(candidate))
                {
                    return candidate;
                }

                dir = Path.GetDirectoryName(dir);
            }

            throw new FileNotFoundException(
                $"Could not locate IslandOS.UI/{string.Join("/", relativePathParts)} from test base directory.");
        }

        [Fact]
        public void AudioCommandQueue_EnqueueEndpointChange_DispatchesOnWorkerThread()
        {
            var received = new List<AudioEndpointChangeEvent>();
            using var receivedEvent = new ManualResetEventSlim(false);
            int callerThreadId = Environment.CurrentManagedThreadId;
            int workerThreadId = -1;

            var backend = new AudioCommandBackend
            {
                StartMonitoring = () => new AudioStateSnapshot
                {
                    HasVolume = true,
                    VolumePercent = 50,
                    IsMuted = false,
                    HasMicMute = true,
                    IsMicMuted = false,
                    OutputDeviceName = "Speakers"
                },
                ProcessEndpointChange = item =>
                {
                    workerThreadId = Environment.CurrentManagedThreadId;
                    return new AudioEndpointChangeEvent
                    {
                        DeviceId = item.DeviceId,
                        DeviceName = "USB Headset",
                        IsConnected = item.Kind == AudioEndpointChangeKind.Added
                    };
                },
                OnEndpointChanged = evt =>
                {
                    received.Add(evt);
                    receivedEvent.Set();
                }
            };

            using var queue = new AudioCommandQueue(backend, "Test.AudioEndpointWorker");
            queue.EnqueueStartMonitoring();
            Assert.True(queue.WaitForIdle(TimeSpan.FromSeconds(2)));

            queue.EnqueueEndpointChange(AudioEndpointChangeKind.Added, "{0.0.0.00000000}.{1234}", 1);
            Assert.True(receivedEvent.Wait(TimeSpan.FromSeconds(2)));
            Assert.True(queue.WaitForIdle(TimeSpan.FromSeconds(2)));

            Assert.Single(received);
            Assert.Equal("USB Headset", received[0].DeviceName);
            Assert.True(received[0].IsConnected);
            Assert.NotEqual(callerThreadId, workerThreadId);
        }

        [Fact]
        public void UsbDeviceMonitor_TryParseDeviceInterfacePath_ParsesVidPidAndDirection()
        {
            string path = @"\\?\USB#VID_046D&PID_0A8F#6&1a2b3c4d&0&2#{a5dcbf10-6530-11d2-901f-00c04fb951ed}";

            bool ok = UsbDeviceMonitor.TryParseDeviceInterfacePath(path, isConnected: true, out var evt);
            Assert.True(ok);
            Assert.True(evt.IsConnected);
            Assert.Equal("046D", evt.VendorId);
            Assert.Equal("0A8F", evt.ProductId);
            Assert.Equal("6&1a2b3c4d&0&2", evt.InstanceId);
            Assert.Equal("USB Device (046D:0A8F)", evt.DeviceName);

            bool nonUsb = UsbDeviceMonitor.TryParseDeviceInterfacePath(@"\\?\HID#VID_046D&PID_0A8F#inst#{guid}", true, out _);
            Assert.False(nonUsb);
        }

        [Fact]
        public void UsbDeviceMonitor_TryParseDeviceChange_ReadsBroadcastBuffer()
        {
            string devicePath = @"\\?\USB#VID_1234&PID_5678#ABC123#{a5dcbf10-6530-11d2-901f-00c04fb951ed}";
            byte[] pathBytes = Encoding.Unicode.GetBytes(devicePath + "\0");
            const int headerBytes = 28;
            int totalSize = headerBytes + pathBytes.Length;

            IntPtr buffer = Marshal.AllocHGlobal(totalSize);
            try
            {
                Marshal.WriteInt32(buffer, 0, totalSize);
                Marshal.WriteInt32(buffer, 4, 5); // DBT_DEVTYP_DEVICEINTERFACE
                Marshal.WriteInt32(buffer, 8, 0);
                byte[] guidBytes = UsbDeviceMonitor.GUID_DEVINTERFACE_USB_DEVICE.ToByteArray();
                Marshal.Copy(guidBytes, 0, IntPtr.Add(buffer, 12), guidBytes.Length);
                Marshal.Copy(pathBytes, 0, IntPtr.Add(buffer, headerBytes), pathBytes.Length);

                bool arrivalOk = UsbDeviceMonitor.TryParseDeviceChange(
                    (IntPtr)UsbDeviceMonitor.DBT_DEVICEARRIVAL,
                    buffer,
                    out var arrival);
                Assert.True(arrivalOk);
                Assert.True(arrival.IsConnected);
                Assert.Equal("1234", arrival.VendorId);
                Assert.Equal("5678", arrival.ProductId);

                bool removeOk = UsbDeviceMonitor.TryParseDeviceChange(
                    (IntPtr)UsbDeviceMonitor.DBT_DEVICEREMOVECOMPLETE,
                    buffer,
                    out var removal);
                Assert.True(removeOk);
                Assert.False(removal.IsConnected);
                Assert.Equal("ABC123", removal.InstanceId);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        [Fact]
        public void UsbDeviceMonitor_CleanDeviceDescription_StripsInfPrefix()
        {
            Assert.Equal("HyperX Cloud II Wireless", UsbDeviceMonitor.CleanDeviceDescription("@oem42.inf,%usb.devicedesc%;HyperX Cloud II Wireless"));
            Assert.Equal("Logitech Brio", UsbDeviceMonitor.CleanDeviceDescription("Logitech Brio"));
            Assert.Equal("", UsbDeviceMonitor.CleanDeviceDescription("   "));
        }

        [Fact]
        public void PrivacyIndicatorMonitor_EvaluateConsentStoreEntries_DetectsPackagedAndNonPackagedAndIgnoresSelf()
        {
            var micEntries = new List<ConsentStoreEntry>
            {
                new ConsentStoreEntry(@"C:#Program Files#IslandOS#IslandOS.exe", IsNonPackaged: true, LastUsedTimeStart: 133000000000000000, LastUsedTimeStop: 0),
                new ConsentStoreEntry(@"C:#Program Files#Google#Chrome#Application#chrome.exe", IsNonPackaged: true, LastUsedTimeStart: 133000000000000500, LastUsedTimeStop: 0),
                new ConsentStoreEntry(@"C:#Users#dev#AppData#Local#Discord#app#Discord.exe", IsNonPackaged: true, LastUsedTimeStart: 133000000000000200, LastUsedTimeStop: 133000000000000300)
            };

            var camEntries = new List<ConsentStoreEntry>
            {
                new ConsentStoreEntry("Microsoft.WindowsCamera_8wekyb3d8bbwe", IsNonPackaged: false, LastUsedTimeStart: 133000000000000900, LastUsedTimeStop: 0)
            };

            PrivacyUsageState state = PrivacyIndicatorMonitor.EvaluateConsentStoreEntries(
                micEntries,
                camEntries,
                @"C:\Program Files\IslandOS\IslandOS.exe");

            Assert.True(state.IsMicInUse);
            Assert.Equal("Chrome", state.MicAppName);
            Assert.True(state.IsCameraInUse);
            Assert.Equal("WindowsCamera", state.CameraAppName);
        }

        [Fact]
        public void PrivacyIndicatorMonitor_EvaluateConsentStoreEntries_IgnoresSelfOnlyCaptureAndReleasedDevices()
        {
            var micEntries = new List<ConsentStoreEntry>
            {
                new ConsentStoreEntry(@"C:#Users#dev#IslandOS#IslandOS.exe", IsNonPackaged: true, LastUsedTimeStart: 133000000000000000, LastUsedTimeStop: 0),
                new ConsentStoreEntry(@"C:#Program Files#Zoom#bin#Zoom.exe", IsNonPackaged: true, LastUsedTimeStart: 133000000000000100, LastUsedTimeStop: 133000000000000200)
            };

            PrivacyUsageState state = PrivacyIndicatorMonitor.EvaluateConsentStoreEntries(
                micEntries,
                Array.Empty<ConsentStoreEntry>(),
                @"C:\Users\dev\IslandOS\IslandOS.exe");

            Assert.False(state.IsMicInUse);
            Assert.False(state.IsCameraInUse);
        }

        [Fact]
        public void DeviceAlertDeduplicator_CoalescesUsbAndCoreAudioHeadsetArrivalIntoSingleAlert()
        {
            var dedup = new DeviceAlertDeduplicator(coalesceWindowMs: 180, dedupWindowMs: 1500);

            // 1. Generic USB arrival fires first
            var usbRes = dedup.Submit(new DeviceAlertCandidate(DeviceAlertSource.UsbDevice, "USB Audio Device", IsConnected: true, TimestampMs: 1000));
            Assert.False(usbRes.EmitImmediately);
            Assert.True(usbRes.ScheduleCoalesceFlush);

            // 2. Non-default CoreAudio endpoint arrives 40ms later with friendly name
            var audioRes = dedup.Submit(new DeviceAlertCandidate(DeviceAlertSource.AudioEndpoint, "Headset Earphone (HyperX Cloud II)", IsConnected: true, TimestampMs: 1040));
            Assert.False(audioRes.EmitImmediately);
            Assert.False(audioRes.ScheduleCoalesceFlush);

            // 3. Default output switches 60ms later -> supersedes pending USB/AudioEndpoint and emits immediately
            var defaultRes = dedup.Submit(new DeviceAlertCandidate(DeviceAlertSource.DefaultAudioOutput, "HyperX Cloud II", IsConnected: true, TimestampMs: 1100));
            Assert.True(defaultRes.EmitImmediately);
            Assert.Equal("HyperX Cloud II", defaultRes.ImmediateAlert?.DeviceName);
            Assert.Equal(DeviceAlertSource.DefaultAudioOutput, defaultRes.ImmediateAlert?.Source);

            // 4. Scheduled flush finds nothing pending -> only 1 alert shown total!
            Assert.Null(dedup.FlushPending(1200));

            // 5. Trailing duplicate USB or AudioEndpoint event within dedup window is suppressed
            var trailingUsb = dedup.Submit(new DeviceAlertCandidate(DeviceAlertSource.UsbDevice, "USB Composite Device", IsConnected: true, TimestampMs: 1250));
            Assert.False(trailingUsb.EmitImmediately);
            Assert.False(trailingUsb.ScheduleCoalesceFlush);
        }

        [Fact]
        public void DeviceAlertDeduplicator_EmitsSingleAlertForNonAudioUsbPeripheral()
        {
            var dedup = new DeviceAlertDeduplicator(coalesceWindowMs: 180, dedupWindowMs: 1500);

            var usbRes = dedup.Submit(new DeviceAlertCandidate(DeviceAlertSource.UsbDevice, "SanDisk Ultra USB 3.0", IsConnected: true, TimestampMs: 5000));
            Assert.False(usbRes.EmitImmediately);
            Assert.True(usbRes.ScheduleCoalesceFlush);

            var flushed = dedup.FlushPending(5200);
            Assert.True(flushed.HasValue);
            Assert.Equal(DeviceAlertSource.UsbDevice, flushed.Value.Source);
            Assert.Equal("SanDisk Ultra USB 3.0", flushed.Value.DeviceName);
        }

        [Fact]
        public void CollapsedStatusBadgesState_IncludesMutedMicAndPrivacyDotsInCountAndWidth()
        {
            var badges = new CollapsedStatusBadgesState(
                ShowRamBadge: false,
                ShowDataGuardBadge: false,
                ShowVoicePromptBadge: false,
                ShowUpdateBadge: false,
                ShowPomodoroBadge: false,
                ShowTaskBadge: false,
                ShowMeetingBadge: false,
                ShowKeepAwakeBadge: false,
                ShowMicMutedBadge: true,
                ShowMicPrivacyBadge: true,
                ShowCameraPrivacyBadge: true);

            Assert.Equal(3, badges.VisibleCount);
            Assert.True(badges.HasAnyVisible);

            double expectedWidth =
                IslandLayoutMath.MicMutedBadgeWidthDip
                + IslandLayoutMath.PrivacyDotBadgeWidthDip
                + IslandLayoutMath.PrivacyDotBadgeWidthDip
                + (2 * IslandLayoutMath.BadgeRailItemSpacingDip);

            Assert.Equal(expectedWidth, IslandLayoutMath.ComputeBadgeRailWidth(badges));
        }

        [Fact]
        public void MainWindowXamlAndCodeBehind_WireDeviceAndPrivacyCuesCleanly()
        {
            var xaml = XDocument.Load(LocateUiFile("MainWindow.xaml"));
            var badgeRail = xaml.Descendants().FirstOrDefault(e => e.Attribute(XamlNs + "Name")?.Value == "CollapsedStatusBadgeRail");
            Assert.NotNull(badgeRail);

            var micMuteBadge = badgeRail.Descendants().FirstOrDefault(e => e.Attribute(XamlNs + "Name")?.Value == "CollapsedMicMuteIndicator");
            var micPrivacyDot = badgeRail.Descendants().FirstOrDefault(e => e.Attribute(XamlNs + "Name")?.Value == "CollapsedMicPrivacyIndicator");
            var camPrivacyDot = badgeRail.Descendants().FirstOrDefault(e => e.Attribute(XamlNs + "Name")?.Value == "CollapsedCameraPrivacyIndicator");

            Assert.NotNull(micMuteBadge);
            Assert.NotNull(micPrivacyDot);
            Assert.NotNull(camPrivacyDot);

            string mainWindowCs = File.ReadAllText(LocateUiFile("MainWindow.xaml.cs"));
            Assert.Contains("OnCoreAudioMicMuteChanged", mainWindowCs);
            Assert.Contains("OnCoreAudioOutputDeviceChanged", mainWindowCs);
            Assert.Contains("OnCoreAudioEndpointChanged", mainWindowCs);
            Assert.Contains("UsbDeviceMonitor.WM_DEVICECHANGE", mainWindowCs);
            Assert.Contains("UsbDeviceMonitor.RegisterUsbDeviceNotification", mainWindowCs);
            Assert.Contains("UsbDeviceMonitor.UnregisterUsbDeviceNotification", mainWindowCs);
            Assert.Contains("PrivacyIndicatorMonitor", mainWindowCs);
            Assert.Contains("CollapsedMicMuteIndicator", mainWindowCs);
            Assert.Contains("CollapsedMicPrivacyIndicator", mainWindowCs);
            Assert.Contains("CollapsedCameraPrivacyIndicator", mainWindowCs);

            string systemMonitorsCs = File.ReadAllText(LocateUiFile("SystemMonitors.cs"));
            Assert.Contains("RegisterDeviceNotification", systemMonitorsCs);
            Assert.Contains("RegNotifyChangeKeyValue", systemMonitorsCs);
            Assert.Contains(@"CapabilityAccessManager\ConsentStore\microphone", systemMonitorsCs);
            Assert.Contains(@"CapabilityAccessManager\ConsentStore\webcam", systemMonitorsCs);
            Assert.Contains("EnqueueEndpointChange", systemMonitorsCs);
        }
    }
}
