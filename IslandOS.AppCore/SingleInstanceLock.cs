using System;
using System.Threading;

namespace IslandOS.UI
{
    /// <summary>
    /// Coordinates the single-instance named mutex with optional bounded wait for post-update relaunches
    /// and clean release/re-acquire around installer handoff.
    /// </summary>
    internal sealed class SingleInstanceLock : IDisposable
    {
        public const string DefaultMutexName = @"Local\IslandOS_SingleInstance_Mutex_v1";

        private readonly string _mutexName;
        private Mutex _mutex;
        private bool _ownsMutex;

        public SingleInstanceLock(string mutexName = DefaultMutexName)
        {
            _mutexName = string.IsNullOrWhiteSpace(mutexName) ? DefaultMutexName : mutexName;
        }

        public bool IsOwned => _ownsMutex;

        public bool TryAcquire(TimeSpan waitTimeout)
        {
            if (_ownsMutex && _mutex != null)
            {
                return true;
            }

            if (waitTimeout < TimeSpan.Zero)
            {
                waitTimeout = TimeSpan.Zero;
            }

            Mutex candidate = null;
            try
            {
                candidate = new Mutex(initiallyOwned: true, name: _mutexName, out bool createdNew);
                if (createdNew)
                {
                    _mutex = candidate;
                    _ownsMutex = true;
                    candidate = null;
                    return true;
                }

                try
                {
                    if (candidate.WaitOne(waitTimeout, exitContext: false))
                    {
                        _mutex = candidate;
                        _ownsMutex = true;
                        candidate = null;
                        return true;
                    }

                    return false;
                }
                catch (AbandonedMutexException)
                {
                    // Previous instance exited abnormally; we now own the mutex.
                    _mutex = candidate;
                    _ownsMutex = true;
                    candidate = null;
                    return true;
                }
            }
            catch (UnauthorizedAccessException)
            {
                // Another instance at a different elevation owns the mutex.
                return false;
            }
            catch
            {
                return true;
            }
            finally
            {
                if (candidate != null)
                {
                    try { candidate.Dispose(); } catch { }
                }
            }
        }

        public void Release()
        {
            var mutex = _mutex;
            bool owned = _ownsMutex;
            _mutex = null;
            _ownsMutex = false;

            if (mutex == null)
            {
                return;
            }

            if (owned)
            {
                try { mutex.ReleaseMutex(); } catch { }
            }

            try { mutex.Dispose(); } catch { }
            GC.KeepAlive(mutex);
        }

        public void Dispose()
        {
            Release();
        }
    }
}
