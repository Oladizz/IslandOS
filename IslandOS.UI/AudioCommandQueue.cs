using System;
using System.Collections.Generic;
using System.Threading;

namespace IslandOS.UI
{
    public enum AudioEndpointChangeKind
    {
        Added = 0,
        Removed = 1,
        StateChanged = 2
    }

    public readonly struct AudioEndpointChangeWorkItem
    {
        public AudioEndpointChangeKind Kind { get; init; }
        public string DeviceId { get; init; }
        public uint NewState { get; init; }
    }

    public readonly struct AudioEndpointChangeEvent
    {
        public string DeviceId { get; init; }
        public string DeviceName { get; init; }
        public bool IsConnected { get; init; }
    }
    public readonly struct AudioStateSnapshot
    {
        public bool HasVolume { get; init; }
        public int VolumePercent { get; init; }
        public bool IsMuted { get; init; }
        public bool HasMicMute { get; init; }
        public bool IsMicMuted { get; init; }
        public string OutputDeviceName { get; init; }
    }

    public readonly struct AudioRebindResult
    {
        public int Flow { get; init; }
        public string OutputDeviceName { get; init; }
        public bool HasVolume { get; init; }
        public int VolumePercent { get; init; }
        public bool IsMuted { get; init; }
        public bool HasMicMute { get; init; }
        public bool IsMicMuted { get; init; }
    }

    public sealed class AudioCommandBackend
    {
        public Func<AudioStateSnapshot> StartMonitoring { get; init; }
        public Action StopMonitoring { get; init; }
        public Func<AudioStateSnapshot> Refresh { get; init; }
        public Func<int, AudioRebindResult> RebindFlow { get; init; }
        public Func<int, bool> SetVolume { get; init; }
        public Func<bool, bool> SetMute { get; init; }
        public Func<bool, bool> SetMicMute { get; init; }
        public Func<(bool Success, int Percent, bool IsMuted)> TryReadVolume { get; init; }
        public Func<(bool Success, bool IsMuted)> TryReadMicMute { get; init; }
        public Func<AudioEndpointChangeWorkItem, AudioEndpointChangeEvent?> ProcessEndpointChange { get; init; }

        public Action<int, bool> OnVolumeChanged { get; init; }
        public Action<bool> OnMicMuteChanged { get; init; }
        public Action<string> OnDefaultOutputDeviceChanged { get; init; }
        public Action<AudioEndpointChangeEvent> OnEndpointChanged { get; init; }
        public Action<AudioRebindResult> OnRebindCompleted { get; init; }
        public Action<string, Exception> OnError { get; init; }
    }

    public sealed class AudioCommandQueue : IDisposable
    {
        private const int FlowRender = 0;
        private const int FlowCapture = 1;

        private sealed class SnapshotBox
        {
            public readonly AudioStateSnapshot Value;

            public SnapshotBox(AudioStateSnapshot value)
            {
                Value = value;
            }
        }

        private readonly AudioCommandBackend _backend;
        private readonly string _workerThreadName;
        private readonly object _stateLock = new object();
        private readonly AutoResetEvent _workSignal = new AutoResetEvent(false);
        private readonly ManualResetEventSlim _idleEvent = new ManualResetEventSlim(true);

        private SnapshotBox _snapshotBox = new SnapshotBox(default);
        private AudioStateSnapshot _confirmedSnapshot;

        private Thread _workerThread;
        private bool _isMonitoringRequested;
        private bool _pendingStart;
        private bool _pendingStop;
        private bool _pendingRefresh;
        private bool _pendingRebindRender;
        private bool _pendingRebindCapture;
        private readonly Queue<AudioEndpointChangeWorkItem> _pendingEndpointChanges = new Queue<AudioEndpointChangeWorkItem>();
        private const int MaxPendingEndpointChanges = 64;

        private bool _hasPendingVolume;
        private int _pendingVolumePercent;
        private bool _hasPendingMute;
        private bool _pendingMute;
        private bool _hasPendingMicMute;
        private bool _pendingMicMute;

        private long _volumeWriteVersion;
        private long _micWriteVersion;
        private bool _disposed;

        public AudioCommandQueue(AudioCommandBackend backend, string workerThreadName = "IslandOS.AudioMtaWorker")
        {
            _backend = backend ?? throw new ArgumentNullException(nameof(backend));
            _workerThreadName = string.IsNullOrWhiteSpace(workerThreadName)
                ? "IslandOS.AudioMtaWorker"
                : workerThreadName;
        }

        public AudioStateSnapshot GetSnapshot()
        {
            return Volatile.Read(ref _snapshotBox).Value;
        }

        public void EnqueueStartMonitoring()
        {
            lock (_stateLock)
            {
                if (_disposed || _isMonitoringRequested) return;
                _isMonitoringRequested = true;
                _pendingStop = false;
                _pendingStart = true;
                MarkBusyAndEnsureWorkerLocked();
            }
            SignalWorker();
        }

        public void EnqueueStopMonitoring()
        {
            lock (_stateLock)
            {
                if (_disposed) return;
                _isMonitoringRequested = false;
                _pendingStart = false;
                _pendingRefresh = false;
                _pendingRebindRender = false;
                _pendingRebindCapture = false;
                _pendingEndpointChanges.Clear();
                _hasPendingVolume = false;
                _hasPendingMute = false;
                _hasPendingMicMute = false;
                _pendingStop = true;

                PublishSnapshotLocked(default);
                _confirmedSnapshot = default;

                if (_workerThread == null)
                {
                    _pendingStop = false;
                    return;
                }

                _idleEvent.Reset();
            }
            SignalWorker();
        }

        public void EnqueueRefresh()
        {
            lock (_stateLock)
            {
                if (_disposed) return;
                if (_pendingStart || _pendingRefresh) return;
                _pendingRefresh = true;
                MarkBusyAndEnsureWorkerLocked();
            }
            SignalWorker();
        }

        public void EnqueueRebindFlow(int flow)
        {
            lock (_stateLock)
            {
                if (_disposed || !_isMonitoringRequested) return;
                if (flow == FlowRender)
                {
                    _pendingRebindRender = true;
                }
                else if (flow == FlowCapture)
                {
                    _pendingRebindCapture = true;
                }
                else
                {
                    return;
                }
                MarkBusyAndEnsureWorkerLocked();
            }
            SignalWorker();
        }

        public void EnqueueEndpointChange(AudioEndpointChangeKind kind, string deviceId, uint newState = 0)
        {
            if (string.IsNullOrWhiteSpace(deviceId)) return;
            lock (_stateLock)
            {
                if (_disposed || !_isMonitoringRequested) return;
                if (_pendingEndpointChanges.Count >= MaxPendingEndpointChanges)
                {
                    _pendingEndpointChanges.Dequeue();
                }
                _pendingEndpointChanges.Enqueue(new AudioEndpointChangeWorkItem
                {
                    Kind = kind,
                    DeviceId = deviceId,
                    NewState = newState
                });
                MarkBusyAndEnsureWorkerLocked();
            }
            SignalWorker();
        }

        public bool TryGetVolume(out int percent, out bool isMuted)
        {
            AudioStateSnapshot snap = GetSnapshot();
            if (snap.HasVolume)
            {
                percent = snap.VolumePercent;
                isMuted = snap.IsMuted;
                return true;
            }

            percent = 0;
            isMuted = false;
            EnqueueRefresh();
            return false;
        }

        public bool TryGetMicMute(out bool isMuted)
        {
            AudioStateSnapshot snap = GetSnapshot();
            if (snap.HasMicMute)
            {
                isMuted = snap.IsMicMuted;
                return true;
            }

            isMuted = false;
            EnqueueRefresh();
            return false;
        }

        public string GetDefaultOutputDeviceName()
        {
            AudioStateSnapshot snap = GetSnapshot();
            if (!string.IsNullOrWhiteSpace(snap.OutputDeviceName))
            {
                return snap.OutputDeviceName;
            }

            EnqueueRefresh();
            return snap.OutputDeviceName ?? "";
        }

        public bool TrySetVolume(int percent)
        {
            int clamped = Math.Clamp(percent, 0, 100);
            lock (_stateLock)
            {
                if (_disposed) return false;

                AudioStateSnapshot current = _snapshotBox.Value;
                bool nextMuted = clamped > 0 ? false : current.IsMuted;
                PublishSnapshotLocked(new AudioStateSnapshot
                {
                    HasVolume = true,
                    VolumePercent = clamped,
                    IsMuted = nextMuted,
                    HasMicMute = current.HasMicMute,
                    IsMicMuted = current.IsMicMuted,
                    OutputDeviceName = current.OutputDeviceName
                });

                _hasPendingVolume = true;
                _pendingVolumePercent = clamped;
                if (clamped > 0)
                {
                    // Positive volume implicitly unmutes, superseding any earlier pending mute toggle.
                    _hasPendingMute = false;
                }
                _volumeWriteVersion++;

                MarkBusyAndEnsureWorkerLocked();
            }
            SignalWorker();
            return true;
        }

        public bool TrySetMute(bool mute)
        {
            lock (_stateLock)
            {
                if (_disposed) return false;

                AudioStateSnapshot current = _snapshotBox.Value;
                PublishSnapshotLocked(new AudioStateSnapshot
                {
                    HasVolume = current.HasVolume,
                    VolumePercent = current.VolumePercent,
                    IsMuted = mute,
                    HasMicMute = current.HasMicMute,
                    IsMicMuted = current.IsMicMuted,
                    OutputDeviceName = current.OutputDeviceName
                });

                _hasPendingMute = true;
                _pendingMute = mute;
                _volumeWriteVersion++;

                MarkBusyAndEnsureWorkerLocked();
            }
            SignalWorker();
            return true;
        }

        public bool TrySetMicMute(bool mute)
        {
            lock (_stateLock)
            {
                if (_disposed) return false;

                AudioStateSnapshot current = _snapshotBox.Value;
                PublishSnapshotLocked(new AudioStateSnapshot
                {
                    HasVolume = current.HasVolume,
                    VolumePercent = current.VolumePercent,
                    IsMuted = current.IsMuted,
                    HasMicMute = true,
                    IsMicMuted = mute,
                    OutputDeviceName = current.OutputDeviceName
                });

                _hasPendingMicMute = true;
                _pendingMicMute = mute;
                _micWriteVersion++;

                MarkBusyAndEnsureWorkerLocked();
            }
            SignalWorker();
            return true;
        }

        public void ApplyExternalVolumeNotification(int percent, bool isMuted)
        {
            int clamped = Math.Clamp(percent, 0, 100);
            lock (_stateLock)
            {
                if (_disposed) return;

                AudioStateSnapshot current = _snapshotBox.Value;
                PublishSnapshotLocked(new AudioStateSnapshot
                {
                    HasVolume = true,
                    VolumePercent = clamped,
                    IsMuted = isMuted,
                    HasMicMute = current.HasMicMute,
                    IsMicMuted = current.IsMicMuted,
                    OutputDeviceName = current.OutputDeviceName
                });

                _confirmedSnapshot = new AudioStateSnapshot
                {
                    HasVolume = true,
                    VolumePercent = clamped,
                    IsMuted = isMuted,
                    HasMicMute = _confirmedSnapshot.HasMicMute,
                    IsMicMuted = _confirmedSnapshot.IsMicMuted,
                    OutputDeviceName = _confirmedSnapshot.OutputDeviceName
                };
            }
        }

        public void ApplyExternalMicMuteNotification(bool isMuted)
        {
            lock (_stateLock)
            {
                if (_disposed) return;

                AudioStateSnapshot current = _snapshotBox.Value;
                PublishSnapshotLocked(new AudioStateSnapshot
                {
                    HasVolume = current.HasVolume,
                    VolumePercent = current.VolumePercent,
                    IsMuted = current.IsMuted,
                    HasMicMute = true,
                    IsMicMuted = isMuted,
                    OutputDeviceName = current.OutputDeviceName
                });

                _confirmedSnapshot = new AudioStateSnapshot
                {
                    HasVolume = _confirmedSnapshot.HasVolume,
                    VolumePercent = _confirmedSnapshot.VolumePercent,
                    IsMuted = _confirmedSnapshot.IsMuted,
                    HasMicMute = true,
                    IsMicMuted = isMuted,
                    OutputDeviceName = _confirmedSnapshot.OutputDeviceName
                };
            }
        }

        public bool WaitForIdle(TimeSpan timeout)
        {
            try
            {
                return _idleEvent.Wait(timeout);
            }
            catch (ObjectDisposedException)
            {
                return true;
            }
        }

        public void Dispose()
        {
            Thread workerToJoin;
            lock (_stateLock)
            {
                if (_disposed) return;
                _disposed = true;
                _isMonitoringRequested = false;
                _pendingStart = false;
                _pendingRefresh = false;
                _pendingRebindRender = false;
                _pendingRebindCapture = false;
                _pendingEndpointChanges.Clear();
                _hasPendingVolume = false;
                _hasPendingMute = false;
                _hasPendingMicMute = false;
                _pendingStop = true;
                workerToJoin = _workerThread;
            }

            SignalWorker();

            if (workerToJoin != null && workerToJoin != Thread.CurrentThread)
            {
                workerToJoin.Join(TimeSpan.FromSeconds(2));
            }

            if (workerToJoin == null || !workerToJoin.IsAlive)
            {
                try { _workSignal.Dispose(); } catch { }
                try { _idleEvent.Dispose(); } catch { }
            }
        }

        private void MarkBusyAndEnsureWorkerLocked()
        {
            _idleEvent.Reset();
            if (_workerThread != null) return;

            var thread = new Thread(WorkerLoop)
            {
                Name = _workerThreadName,
                IsBackground = true
            };
            if (OperatingSystem.IsWindows())
            {
                thread.SetApartmentState(ApartmentState.MTA);
            }
            _workerThread = thread;
            thread.Start();
        }

        private void SignalWorker()
        {
            try
            {
                _workSignal.Set();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private void PublishSnapshotLocked(AudioStateSnapshot next)
        {
            Volatile.Write(ref _snapshotBox, new SnapshotBox(next));
        }

        private bool HasPendingWorkLocked()
        {
            return _pendingStop
                || _pendingStart
                || _pendingRefresh
                || _pendingRebindRender
                || _pendingRebindCapture
                || _pendingEndpointChanges.Count > 0
                || _hasPendingVolume
                || _hasPendingMute
                || _hasPendingMicMute;
        }

        private void WorkerLoop()
        {
            while (true)
            {
                bool runStop = false;
                bool runStart = false;
                bool runRefresh = false;
                bool runRebindRender = false;
                bool runRebindCapture = false;
                bool runEndpointChange = false;
                AudioEndpointChangeWorkItem endpointChangeItem = default;
                bool runSetVolume = false;
                int volumeToSet = 0;
                bool runSetMute = false;
                bool muteToSet = false;
                bool runSetMicMute = false;
                bool micMuteToSet = false;
                long capturedVolVersion = 0;
                long capturedMicVersion = 0;
                bool shouldExit = false;

                lock (_stateLock)
                {
                    if (!HasPendingWorkLocked())
                    {
                        if (_disposed)
                        {
                            _idleEvent.Set();
                            shouldExit = true;
                        }
                        else
                        {
                            _idleEvent.Set();
                        }
                    }
                    else if (_pendingStop)
                    {
                        _pendingStop = false;
                        runStop = true;
                    }
                    else if (_pendingStart)
                    {
                        _pendingStart = false;
                        _pendingRefresh = false;
                        capturedVolVersion = _volumeWriteVersion;
                        capturedMicVersion = _micWriteVersion;
                        runStart = true;
                    }
                    else if (_pendingRebindRender)
                    {
                        _pendingRebindRender = false;
                        capturedVolVersion = _volumeWriteVersion;
                        runRebindRender = true;
                    }
                    else if (_pendingRebindCapture)
                    {
                        _pendingRebindCapture = false;
                        capturedMicVersion = _micWriteVersion;
                        runRebindCapture = true;
                    }
                    else if (_pendingEndpointChanges.Count > 0)
                    {
                        endpointChangeItem = _pendingEndpointChanges.Dequeue();
                        runEndpointChange = true;
                    }
                    else if (_hasPendingVolume || _hasPendingMute)
                    {
                        if (_hasPendingVolume)
                        {
                            runSetVolume = true;
                            volumeToSet = _pendingVolumePercent;
                            _hasPendingVolume = false;
                        }
                        if (_hasPendingMute)
                        {
                            runSetMute = true;
                            muteToSet = _pendingMute;
                            _hasPendingMute = false;
                        }
                        capturedVolVersion = _volumeWriteVersion;
                    }
                    else if (_hasPendingMicMute)
                    {
                        runSetMicMute = true;
                        micMuteToSet = _pendingMicMute;
                        _hasPendingMicMute = false;
                        capturedMicVersion = _micWriteVersion;
                    }
                    else if (_pendingRefresh)
                    {
                        _pendingRefresh = false;
                        capturedVolVersion = _volumeWriteVersion;
                        capturedMicVersion = _micWriteVersion;
                        runRefresh = true;
                    }
                }

                if (shouldExit)
                {
                    return;
                }

                if (!runStop && !runStart && !runRefresh && !runRebindRender && !runRebindCapture
                    && !runEndpointChange && !runSetVolume && !runSetMute && !runSetMicMute)
                {
                    try
                    {
                        _workSignal.WaitOne();
                    }
                    catch (ObjectDisposedException)
                    {
                        return;
                    }
                    continue;
                }

                try
                {
                    if (runStop)
                    {
                        _backend.StopMonitoring?.Invoke();
                    }
                    else if (runStart)
                    {
                        ExecuteStartOrRefresh(isStart: true, capturedVolVersion, capturedMicVersion);
                    }
                    else if (runRebindRender)
                    {
                        ExecuteRebind(FlowRender, capturedVolVersion, capturedMicVersion);
                    }
                    else if (runRebindCapture)
                    {
                        ExecuteRebind(FlowCapture, capturedVolVersion, capturedMicVersion);
                    }
                    else if (runEndpointChange)
                    {
                        ExecuteEndpointChange(endpointChangeItem);
                    }
                    else if (runSetVolume || runSetMute)
                    {
                        ExecuteVolumeAndMuteWrites(runSetVolume, volumeToSet, runSetMute, muteToSet, capturedVolVersion);
                    }
                    else if (runSetMicMute)
                    {
                        ExecuteMicMuteWrite(micMuteToSet, capturedMicVersion);
                    }
                    else if (runRefresh)
                    {
                        ExecuteStartOrRefresh(isStart: false, capturedVolVersion, capturedMicVersion);
                    }
                }
                catch (Exception ex)
                {
                    _backend.OnError?.Invoke("AudioCommandQueue.WorkerLoop", ex);
                }
            }
        }

        private void ExecuteStartOrRefresh(bool isStart, long capturedVolVersion, long capturedMicVersion)
        {
            Func<AudioStateSnapshot> op = isStart ? _backend.StartMonitoring : _backend.Refresh;
            if (op == null) return;

            AudioStateSnapshot fetched = op();

            bool emitDevice = false;
            string deviceName = null;
            bool emitVolume = false;
            int volPercent = 0;
            bool volMuted = false;
            bool emitMic = false;
            bool micMuted = false;

            lock (_stateLock)
            {
                if (_disposed || _pendingStop || (isStart && !_isMonitoringRequested))
                {
                    return;
                }

                AudioStateSnapshot current = _snapshotBox.Value;
                bool canApplyVol = fetched.HasVolume && !_hasPendingVolume && !_hasPendingMute && _volumeWriteVersion == capturedVolVersion;
                bool canApplyMic = fetched.HasMicMute && !_hasPendingMicMute && _micWriteVersion == capturedMicVersion;
                bool hasDevice = !string.IsNullOrWhiteSpace(fetched.OutputDeviceName);

                AudioStateSnapshot merged = new AudioStateSnapshot
                {
                    HasVolume = canApplyVol ? true : current.HasVolume,
                    VolumePercent = canApplyVol ? Math.Clamp(fetched.VolumePercent, 0, 100) : current.VolumePercent,
                    IsMuted = canApplyVol ? fetched.IsMuted : current.IsMuted,
                    HasMicMute = canApplyMic ? true : current.HasMicMute,
                    IsMicMuted = canApplyMic ? fetched.IsMicMuted : current.IsMicMuted,
                    OutputDeviceName = hasDevice ? fetched.OutputDeviceName : current.OutputDeviceName
                };
                PublishSnapshotLocked(merged);

                _confirmedSnapshot = new AudioStateSnapshot
                {
                    HasVolume = fetched.HasVolume ? true : _confirmedSnapshot.HasVolume,
                    VolumePercent = fetched.HasVolume ? Math.Clamp(fetched.VolumePercent, 0, 100) : _confirmedSnapshot.VolumePercent,
                    IsMuted = fetched.HasVolume ? fetched.IsMuted : _confirmedSnapshot.IsMuted,
                    HasMicMute = fetched.HasMicMute ? true : _confirmedSnapshot.HasMicMute,
                    IsMicMuted = fetched.HasMicMute ? fetched.IsMicMuted : _confirmedSnapshot.IsMicMuted,
                    OutputDeviceName = hasDevice ? fetched.OutputDeviceName : _confirmedSnapshot.OutputDeviceName
                };

                if (hasDevice)
                {
                    emitDevice = true;
                    deviceName = fetched.OutputDeviceName;
                }
                if (canApplyVol)
                {
                    emitVolume = true;
                    volPercent = merged.VolumePercent;
                    volMuted = merged.IsMuted;
                }
                if (canApplyMic)
                {
                    emitMic = true;
                    micMuted = merged.IsMicMuted;
                }
            }

            if (emitDevice)
            {
                _backend.OnDefaultOutputDeviceChanged?.Invoke(deviceName);
            }
            if (emitVolume)
            {
                _backend.OnVolumeChanged?.Invoke(volPercent, volMuted);
            }
            if (emitMic)
            {
                _backend.OnMicMuteChanged?.Invoke(micMuted);
            }
        }

        private void ExecuteEndpointChange(AudioEndpointChangeWorkItem item)
        {
            if (_backend.ProcessEndpointChange == null) return;

            AudioEndpointChangeEvent? resolved = _backend.ProcessEndpointChange(item);
            if (!resolved.HasValue) return;

            lock (_stateLock)
            {
                if (_disposed || _pendingStop || !_isMonitoringRequested)
                {
                    return;
                }
            }

            _backend.OnEndpointChanged?.Invoke(resolved.Value);
        }

        private void ExecuteRebind(int flow, long capturedVolVersion, long capturedMicVersion)
        {
            if (_backend.RebindFlow == null) return;

            AudioRebindResult result = _backend.RebindFlow(flow);
            AudioRebindResult toDispatch;

            lock (_stateLock)
            {
                if (_disposed || _pendingStop || !_isMonitoringRequested)
                {
                    return;
                }

                AudioStateSnapshot current = _snapshotBox.Value;
                bool hasDevice = !string.IsNullOrWhiteSpace(result.OutputDeviceName);
                bool canApplyVol = flow == FlowRender && result.HasVolume && !_hasPendingVolume && !_hasPendingMute && _volumeWriteVersion == capturedVolVersion;
                bool canApplyMic = flow == FlowCapture && result.HasMicMute && !_hasPendingMicMute && _micWriteVersion == capturedMicVersion;

                AudioStateSnapshot merged = new AudioStateSnapshot
                {
                    HasVolume = canApplyVol ? true : current.HasVolume,
                    VolumePercent = canApplyVol ? Math.Clamp(result.VolumePercent, 0, 100) : current.VolumePercent,
                    IsMuted = canApplyVol ? result.IsMuted : current.IsMuted,
                    HasMicMute = canApplyMic ? true : current.HasMicMute,
                    IsMicMuted = canApplyMic ? result.IsMicMuted : current.IsMicMuted,
                    OutputDeviceName = flow == FlowRender && hasDevice ? result.OutputDeviceName : current.OutputDeviceName
                };
                PublishSnapshotLocked(merged);

                _confirmedSnapshot = new AudioStateSnapshot
                {
                    HasVolume = flow == FlowRender && result.HasVolume ? true : _confirmedSnapshot.HasVolume,
                    VolumePercent = flow == FlowRender && result.HasVolume ? Math.Clamp(result.VolumePercent, 0, 100) : _confirmedSnapshot.VolumePercent,
                    IsMuted = flow == FlowRender && result.HasVolume ? result.IsMuted : _confirmedSnapshot.IsMuted,
                    HasMicMute = flow == FlowCapture && result.HasMicMute ? true : _confirmedSnapshot.HasMicMute,
                    IsMicMuted = flow == FlowCapture && result.HasMicMute ? result.IsMicMuted : _confirmedSnapshot.IsMicMuted,
                    OutputDeviceName = flow == FlowRender && hasDevice ? result.OutputDeviceName : _confirmedSnapshot.OutputDeviceName
                };

                toDispatch = new AudioRebindResult
                {
                    Flow = flow,
                    OutputDeviceName = hasDevice ? result.OutputDeviceName : null,
                    HasVolume = canApplyVol,
                    VolumePercent = canApplyVol ? merged.VolumePercent : 0,
                    IsMuted = canApplyVol && merged.IsMuted,
                    HasMicMute = canApplyMic,
                    IsMicMuted = canApplyMic && merged.IsMicMuted
                };
            }

            if (_backend.OnRebindCompleted != null)
            {
                _backend.OnRebindCompleted(toDispatch);
            }
            else
            {
                if (flow == FlowRender)
                {
                    if (!string.IsNullOrWhiteSpace(toDispatch.OutputDeviceName))
                    {
                        _backend.OnDefaultOutputDeviceChanged?.Invoke(toDispatch.OutputDeviceName);
                    }
                    if (toDispatch.HasVolume)
                    {
                        _backend.OnVolumeChanged?.Invoke(toDispatch.VolumePercent, toDispatch.IsMuted);
                    }
                }
                else if (flow == FlowCapture && toDispatch.HasMicMute)
                {
                    _backend.OnMicMuteChanged?.Invoke(toDispatch.IsMicMuted);
                }
            }
        }

        private void ExecuteVolumeAndMuteWrites(bool runSetVolume, int volumeToSet, bool runSetMute, bool muteToSet, long capturedVolVersion)
        {
            bool volumeOk = true;
            if (runSetVolume && _backend.SetVolume != null)
            {
                volumeOk = _backend.SetVolume(volumeToSet);
            }

            bool muteOk = true;
            if (runSetMute && _backend.SetMute != null)
            {
                muteOk = _backend.SetMute(muteToSet);
            }

            if (volumeOk && muteOk)
            {
                lock (_stateLock)
                {
                    if (_disposed || _pendingStop) return;
                    bool nextMuted = runSetMute
                        ? muteToSet
                        : (runSetVolume && volumeToSet > 0 ? false : _confirmedSnapshot.IsMuted);
                    int nextPercent = runSetVolume ? volumeToSet : _confirmedSnapshot.VolumePercent;
                    bool nextHasVol = runSetVolume || _confirmedSnapshot.HasVolume;

                    _confirmedSnapshot = new AudioStateSnapshot
                    {
                        HasVolume = nextHasVol,
                        VolumePercent = nextPercent,
                        IsMuted = nextMuted,
                        HasMicMute = _confirmedSnapshot.HasMicMute,
                        IsMicMuted = _confirmedSnapshot.IsMicMuted,
                        OutputDeviceName = _confirmedSnapshot.OutputDeviceName
                    };
                }
                return;
            }

            // Write failed: if a newer volume/mute write is already queued, let that supersede reconciliation.
            lock (_stateLock)
            {
                if (_disposed || _pendingStop || _hasPendingVolume || _hasPendingMute || _volumeWriteVersion != capturedVolVersion)
                {
                    return;
                }
            }

            bool hasActual = false;
            int actualPercent = 0;
            bool actualMuted = false;

            if (_backend.TryReadVolume != null)
            {
                var read = _backend.TryReadVolume();
                if (read.Success)
                {
                    hasActual = true;
                    actualPercent = Math.Clamp(read.Percent, 0, 100);
                    actualMuted = read.IsMuted;
                }
            }

            bool shouldEmit = false;
            lock (_stateLock)
            {
                if (_disposed || _pendingStop || _hasPendingVolume || _hasPendingMute || _volumeWriteVersion != capturedVolVersion)
                {
                    return;
                }

                if (!hasActual && _confirmedSnapshot.HasVolume)
                {
                    hasActual = true;
                    actualPercent = _confirmedSnapshot.VolumePercent;
                    actualMuted = _confirmedSnapshot.IsMuted;
                }

                if (hasActual)
                {
                    AudioStateSnapshot current = _snapshotBox.Value;
                    PublishSnapshotLocked(new AudioStateSnapshot
                    {
                        HasVolume = true,
                        VolumePercent = actualPercent,
                        IsMuted = actualMuted,
                        HasMicMute = current.HasMicMute,
                        IsMicMuted = current.IsMicMuted,
                        OutputDeviceName = current.OutputDeviceName
                    });

                    _confirmedSnapshot = new AudioStateSnapshot
                    {
                        HasVolume = true,
                        VolumePercent = actualPercent,
                        IsMuted = actualMuted,
                        HasMicMute = _confirmedSnapshot.HasMicMute,
                        IsMicMuted = _confirmedSnapshot.IsMicMuted,
                        OutputDeviceName = _confirmedSnapshot.OutputDeviceName
                    };
                    shouldEmit = true;
                }
            }

            if (shouldEmit)
            {
                _backend.OnVolumeChanged?.Invoke(actualPercent, actualMuted);
            }
        }

        private void ExecuteMicMuteWrite(bool micMuteToSet, long capturedMicVersion)
        {
            bool micOk = true;
            if (_backend.SetMicMute != null)
            {
                micOk = _backend.SetMicMute(micMuteToSet);
            }

            if (micOk)
            {
                lock (_stateLock)
                {
                    if (_disposed || _pendingStop) return;
                    _confirmedSnapshot = new AudioStateSnapshot
                    {
                        HasVolume = _confirmedSnapshot.HasVolume,
                        VolumePercent = _confirmedSnapshot.VolumePercent,
                        IsMuted = _confirmedSnapshot.IsMuted,
                        HasMicMute = true,
                        IsMicMuted = micMuteToSet,
                        OutputDeviceName = _confirmedSnapshot.OutputDeviceName
                    };
                }
                return;
            }

            lock (_stateLock)
            {
                if (_disposed || _pendingStop || _hasPendingMicMute || _micWriteVersion != capturedMicVersion)
                {
                    return;
                }
            }

            bool hasActual = false;
            bool actualMicMuted = false;

            if (_backend.TryReadMicMute != null)
            {
                var read = _backend.TryReadMicMute();
                if (read.Success)
                {
                    hasActual = true;
                    actualMicMuted = read.IsMuted;
                }
            }

            bool shouldEmit = false;
            lock (_stateLock)
            {
                if (_disposed || _pendingStop || _hasPendingMicMute || _micWriteVersion != capturedMicVersion)
                {
                    return;
                }

                if (!hasActual && _confirmedSnapshot.HasMicMute)
                {
                    hasActual = true;
                    actualMicMuted = _confirmedSnapshot.IsMicMuted;
                }

                if (hasActual)
                {
                    AudioStateSnapshot current = _snapshotBox.Value;
                    PublishSnapshotLocked(new AudioStateSnapshot
                    {
                        HasVolume = current.HasVolume,
                        VolumePercent = current.VolumePercent,
                        IsMuted = current.IsMuted,
                        HasMicMute = true,
                        IsMicMuted = actualMicMuted,
                        OutputDeviceName = current.OutputDeviceName
                    });

                    _confirmedSnapshot = new AudioStateSnapshot
                    {
                        HasVolume = _confirmedSnapshot.HasVolume,
                        VolumePercent = _confirmedSnapshot.VolumePercent,
                        IsMuted = _confirmedSnapshot.IsMuted,
                        HasMicMute = true,
                        IsMicMuted = actualMicMuted,
                        OutputDeviceName = _confirmedSnapshot.OutputDeviceName
                    };
                    shouldEmit = true;
                }
            }

            if (shouldEmit)
            {
                _backend.OnMicMuteChanged?.Invoke(actualMicMuted);
            }
        }
    }
}
