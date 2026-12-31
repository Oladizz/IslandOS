using System;
using System.Collections.Generic;
using System.IO;

namespace IslandOS.UI
{
    /// <summary>
    /// Thread-safe, bounded, per-executable coalesced ring buffer for Data Guard blocked-app events.
    /// Enforces a minimum cooldown per normalized executable path so chatty background processes
    /// cannot flood the elevated helper named pipe or UI banner.
    /// </summary>
    public sealed class DataGuardBlockedEventBuffer
    {
        public const int DefaultMaxCapacity = 32;
        public static readonly TimeSpan MinimumCooldown = TimeSpan.FromSeconds(30);

        private readonly object _lock = new object();
        private readonly int _maxCapacity;
        private readonly TimeSpan _cooldown;
        private readonly Queue<DataGuardBlockedEvent> _pending = new Queue<DataGuardBlockedEvent>();
        private readonly Dictionary<string, DateTime> _lastRecordedByKey = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        public DataGuardBlockedEventBuffer(int maxCapacity = DefaultMaxCapacity, TimeSpan? cooldown = null)
        {
            _maxCapacity = Math.Clamp(maxCapacity, 1, DataGuardPipeProtocol.MaxBlockedEventsPerResponse);
            TimeSpan requested = cooldown ?? MinimumCooldown;
            _cooldown = requested < MinimumCooldown ? MinimumCooldown : requested;
        }

        public bool TryRecord(string executablePath, DateTime utcNow, out DataGuardBlockedEvent recorded)
        {
            recorded = null;
            if (string.IsNullOrWhiteSpace(executablePath))
            {
                return false;
            }

            string trimmedPath = executablePath.Trim();
            string key = DataGuardAppResolver.NormalizePathKey(trimmedPath);
            if (string.IsNullOrEmpty(key))
            {
                key = trimmedPath.ToLowerInvariant();
            }

            string displayName = DeriveDisplayName(trimmedPath);

            lock (_lock)
            {
                if (_lastRecordedByKey.TryGetValue(key, out DateTime lastSeenUtc) &&
                    (utcNow - lastSeenUtc) < _cooldown)
                {
                    return false;
                }

                _lastRecordedByKey[key] = utcNow;
                PruneExpiredCooldownsLocked(utcNow);

                recorded = new DataGuardBlockedEvent
                {
                    ExecutablePath = trimmedPath,
                    DisplayName = displayName,
                    BlockedAtUtc = utcNow
                };

                while (_pending.Count >= _maxCapacity)
                {
                    _pending.Dequeue();
                }

                _pending.Enqueue(recorded);
                return true;
            }
        }

        public List<DataGuardBlockedEvent> Drain(int maxCount = DefaultMaxCapacity)
        {
            int limit = Math.Clamp(maxCount, 1, _maxCapacity);
            var result = new List<DataGuardBlockedEvent>();

            lock (_lock)
            {
                while (_pending.Count > 0 && result.Count < limit)
                {
                    result.Add(_pending.Dequeue());
                }
            }

            return result;
        }

        public void Clear()
        {
            lock (_lock)
            {
                _pending.Clear();
                _lastRecordedByKey.Clear();
            }
        }

        public static string ConvertNtDevicePathToDosPath(
            string ntPath,
            IReadOnlyDictionary<string, string> devicePrefixToDriveMap)
        {
            if (string.IsNullOrWhiteSpace(ntPath))
            {
                return "";
            }

            string trimmed = ntPath.Trim().TrimEnd('\0');
            if (trimmed.Length == 0)
            {
                return "";
            }

            if (devicePrefixToDriveMap != null)
            {
                foreach (var kv in devicePrefixToDriveMap)
                {
                    string prefix = kv.Key;
                    string drive = kv.Value;
                    if (string.IsNullOrEmpty(prefix) || string.IsNullOrEmpty(drive))
                    {
                        continue;
                    }

                    if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        int prefixLen = prefix.Length;
                        if (trimmed.Length == prefixLen || trimmed[prefixLen] == '\\')
                        {
                            return drive + trimmed.Substring(prefixLen);
                        }
                    }
                }
            }

            return trimmed;
        }

        public static string DeriveDisplayName(string executablePath)
        {
            if (string.IsNullOrWhiteSpace(executablePath))
            {
                return "Blocked App";
            }

            string trimmed = executablePath.Trim().TrimEnd('\\', '/');
            if (string.IsNullOrWhiteSpace(trimmed))
            {
                return "Blocked App";
            }

            int lastSep = trimmed.LastIndexOfAny(new[] { '\\', '/' });
            string fileName = lastSep >= 0 ? trimmed.Substring(lastSep + 1) : trimmed;
            if (string.IsNullOrWhiteSpace(fileName))
            {
                return "Blocked App";
            }

            string withoutExt = Path.GetFileNameWithoutExtension(fileName);
            return string.IsNullOrWhiteSpace(withoutExt) ? fileName : withoutExt;
        }

        private void PruneExpiredCooldownsLocked(DateTime utcNow)
        {
            if (_lastRecordedByKey.Count <= 256)
            {
                return;
            }

            List<string> expired = null;
            foreach (var kv in _lastRecordedByKey)
            {
                if ((utcNow - kv.Value) >= _cooldown)
                {
                    expired ??= new List<string>();
                    expired.Add(kv.Key);
                }
            }

            if (expired != null)
            {
                for (int i = 0; i < expired.Count; i++)
                {
                    _lastRecordedByKey.Remove(expired[i]);
                }
            }
        }
    }
}
