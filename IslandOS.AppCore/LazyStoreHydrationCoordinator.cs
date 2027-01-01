using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace IslandOS.UI
{
    /// <summary>
    /// Secondary persisted JSON stores hydrated lazily on first tab visit or background write
    /// instead of eagerly during Wave 2 collapsed startup.
    /// </summary>
    public enum SecondaryStoreKind
    {
        Tasks,
        Clipboard,
        Shelf,
        Calendar,
        MediaHistory,
        WifiSession
    }

    /// <summary>
    /// Coordinates idempotent, concurrency-safe lazy hydration for secondary JSON stores.
    /// Concurrent callers for the same store share the single in-flight hydration task.
    /// </summary>
    public sealed class LazyStoreHydrationCoordinator
    {
        private readonly object _sync = new object();
        private readonly HashSet<SecondaryStoreKind> _hydrated = new HashSet<SecondaryStoreKind>();
        private readonly Dictionary<SecondaryStoreKind, Task> _inFlight = new Dictionary<SecondaryStoreKind, Task>();

        public bool IsHydrated(SecondaryStoreKind store)
        {
            lock (_sync)
            {
                return _hydrated.Contains(store);
            }
        }

        public bool IsStarted(SecondaryStoreKind store)
        {
            lock (_sync)
            {
                return _hydrated.Contains(store) || _inFlight.ContainsKey(store);
            }
        }

        public int HydratedStoreCount
        {
            get
            {
                lock (_sync)
                {
                    return _hydrated.Count;
                }
            }
        }

        public int StartedStoreCount
        {
            get
            {
                lock (_sync)
                {
                    return _hydrated.Count + _inFlight.Count;
                }
            }
        }

        /// <summary>
        /// Ensures the specified store is hydrated at most once. Concurrent callers receive
        /// the same in-flight task, and subsequent callers after completion return immediately.
        /// </summary>
        public Task EnsureHydratedAsync(SecondaryStoreKind store, Func<Task> loader)
        {
            if (loader == null)
            {
                throw new ArgumentNullException(nameof(loader));
            }

            Task sharedTask;
            lock (_sync)
            {
                if (_hydrated.Contains(store))
                {
                    return Task.CompletedTask;
                }

                if (_inFlight.TryGetValue(store, out var existing))
                {
                    return existing;
                }

                sharedTask = RunLoaderAsync(store, loader);
                _inFlight[store] = sharedTask;
            }

            return sharedTask;
        }

        private async Task RunLoaderAsync(SecondaryStoreKind store, Func<Task> loader)
        {
            try
            {
                await loader().ConfigureAwait(false);
                lock (_sync)
                {
                    _inFlight.Remove(store);
                    _hydrated.Add(store);
                }
            }
            catch
            {
                lock (_sync)
                {
                    _inFlight.Remove(store);
                }
                throw;
            }
        }
    }
}
