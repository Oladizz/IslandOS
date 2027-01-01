using System;
using System.Threading;
using System.Threading.Tasks;

namespace IslandOS.UI
{
    public readonly struct WifiConnectionSnapshot
    {
        public bool IsWifiConnected { get; init; }
        public string WifiSsid { get; init; }
        public bool IsEthernetConnected { get; init; }
        public string EthernetName { get; init; }
        public long EthernetSpeedMbps { get; init; }
    }

    /// <summary>
    /// Enforces single-flight execution and generation-based staleness rejection for
    /// background System Metrics collection.
    /// </summary>
    public sealed class SystemMetricsRefreshGate
    {
        private int _inFlight;
        private int _generation;

        public int CurrentGeneration => Volatile.Read(ref _generation);
        public bool IsInFlight => Volatile.Read(ref _inFlight) != 0;

        public int AdvanceGeneration()
        {
            return Interlocked.Increment(ref _generation);
        }

        public bool TryBegin(out int generation)
        {
            if (Interlocked.CompareExchange(ref _inFlight, 1, 0) != 0)
            {
                generation = Volatile.Read(ref _generation);
                return false;
            }

            generation = Volatile.Read(ref _generation);
            return true;
        }

        public void Complete()
        {
            Interlocked.Exchange(ref _inFlight, 0);
        }

        public bool ShouldApply(int capturedGeneration, bool isDisposed, bool isSystemPanelVisible)
        {
            return !isDisposed &&
                   isSystemPanelVisible &&
                   capturedGeneration == Volatile.Read(ref _generation);
        }
    }

    /// <summary>
    /// Debounces rapid NetworkStatusChanged bursts on background threads using a
    /// CancellationTokenSource and tracks startup baseline completion and sequence numbers
    /// so superseded or post-disposal probes never overwrite newer UI state or fire false alerts.
    /// </summary>
    public sealed class NetworkStatusDebouncer : IDisposable
    {
        public const int DefaultDebounceMs = 200;

        private readonly object _sync = new object();
        private readonly TimeSpan _debounceDelay;
        private CancellationTokenSource _activeCts;
        private long _sequence;
        private bool _baselineCompleted;
        private bool _isDisposed;

        public NetworkStatusDebouncer(int debounceMs = DefaultDebounceMs)
        {
            _debounceDelay = TimeSpan.FromMilliseconds(Math.Max(0, debounceMs));
        }

        public bool IsBaselineCompleted
        {
            get
            {
                lock (_sync)
                {
                    return _baselineCompleted;
                }
            }
        }

        public bool IsDisposed
        {
            get
            {
                lock (_sync)
                {
                    return _isDisposed;
                }
            }
        }

        public long CurrentSequence
        {
            get
            {
                lock (_sync)
                {
                    return _sequence;
                }
            }
        }

        public void MarkBaselineCompleted()
        {
            lock (_sync)
            {
                _baselineCompleted = true;
            }
        }

        public bool IsCurrent(long sequence)
        {
            lock (_sync)
            {
                return !_isDisposed && sequence == _sequence;
            }
        }

        /// <summary>
        /// Schedules a debounced background probe. Any previously pending debounce window is
        /// immediately cancelled. Returns false if the debouncer has already been disposed.
        /// </summary>
        public bool Schedule(
            bool allowAlert,
            Func<CancellationToken, WifiConnectionSnapshot?> probeOnBackground,
            Action<WifiConnectionSnapshot, bool, long, CancellationToken> onSnapshotReady)
        {
            if (probeOnBackground == null) throw new ArgumentNullException(nameof(probeOnBackground));
            if (onSnapshotReady == null) throw new ArgumentNullException(nameof(onSnapshotReady));

            CancellationTokenSource previousCts;
            CancellationTokenSource currentCts;
            CancellationToken token;
            long sequence;

            lock (_sync)
            {
                if (_isDisposed) return false;

                previousCts = _activeCts;
                currentCts = new CancellationTokenSource();
                _activeCts = currentCts;
                token = currentCts.Token;
                sequence = ++_sequence;
            }

            if (previousCts != null)
            {
                try { previousCts.Cancel(); } catch (ObjectDisposedException) { }
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    if (_debounceDelay > TimeSpan.Zero)
                    {
                        await Task.Delay(_debounceDelay, token).ConfigureAwait(false);
                    }

                    if (token.IsCancellationRequested || !IsCurrent(sequence))
                    {
                        return;
                    }

                    WifiConnectionSnapshot? snapshot = probeOnBackground(token);
                    if (!snapshot.HasValue || token.IsCancellationRequested || !IsCurrent(sequence))
                    {
                        return;
                    }

                    bool effectiveAllowAlert = allowAlert && IsBaselineCompleted;
                    onSnapshotReady(snapshot.Value, effectiveAllowAlert, sequence, token);
                }
                catch (OperationCanceledException)
                {
                    // Expected when superseded by a newer network status event or during shutdown.
                }
                catch (ObjectDisposedException)
                {
                    // Expected if cancelled concurrently during shutdown.
                }
                catch
                {
                    // Swallow transient WinRT/network probe failures on background thread.
                }
                finally
                {
                    lock (_sync)
                    {
                        if (ReferenceEquals(_activeCts, currentCts))
                        {
                            _activeCts = null;
                        }
                    }

                    try { currentCts.Dispose(); } catch { }
                }
            });

            return true;
        }

        public void Dispose()
        {
            CancellationTokenSource ctsToCancel;
            lock (_sync)
            {
                if (_isDisposed) return;
                _isDisposed = true;
                _sequence++;
                ctsToCancel = _activeCts;
                _activeCts = null;
            }

            if (ctsToCancel != null)
            {
                try { ctsToCancel.Cancel(); } catch (ObjectDisposedException) { }
            }
        }
    }
}
