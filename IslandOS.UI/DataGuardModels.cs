using System;
using System.Collections.Generic;
using System.ComponentModel;

namespace IslandOS.UI
{
    public class DataGuardAppEntry : INotifyPropertyChanged
    {
        private string _id = "";
        private string _displayName = "";
        private string _executablePath = "";
        private string _processName = "";
        private bool _isAllowed;
        private bool _isRunning;
        private bool _isUserAdded;
        private int _helperCount;
        private List<string> _resolvedExecutablePaths = new List<string>();

        public string Id
        {
            get => _id;
            set
            {
                string next = value ?? "";
                if (string.Equals(_id, next, StringComparison.Ordinal)) return;
                _id = next;
                Notify(nameof(Id));
            }
        }

        public string DisplayName
        {
            get => _displayName;
            set
            {
                string next = value ?? "";
                if (string.Equals(_displayName, next, StringComparison.Ordinal)) return;
                _displayName = next;
                Notify(nameof(DisplayName));
            }
        }

        public string ExecutablePath
        {
            get => _executablePath;
            set
            {
                string next = value ?? "";
                if (string.Equals(_executablePath, next, StringComparison.Ordinal)) return;
                _executablePath = next;
                Notify(nameof(ExecutablePath));
            }
        }

        public string ProcessName
        {
            get => _processName;
            set
            {
                string next = value ?? "";
                if (string.Equals(_processName, next, StringComparison.Ordinal)) return;
                _processName = next;
                Notify(nameof(ProcessName));
                Notify(nameof(Subtitle));
            }
        }

        public bool IsAllowed
        {
            get => _isAllowed;
            set
            {
                if (_isAllowed == value) return;
                _isAllowed = value;
                Notify(nameof(IsAllowed));
                Notify(nameof(CheckedOpacity));
                Notify(nameof(UncheckedOpacity));
                Notify(nameof(Subtitle));
                Notify(nameof(StatusColorHex));
            }
        }

        public double CheckedOpacity => _isAllowed ? 1.0 : 0.0;
        public double UncheckedOpacity => _isAllowed ? 0.0 : 1.0;

        public bool IsRunning
        {
            get => _isRunning;
            set
            {
                if (_isRunning == value) return;
                _isRunning = value;
                Notify(nameof(IsRunning));
                Notify(nameof(Subtitle));
                Notify(nameof(StatusColorHex));
            }
        }

        public bool IsUserAdded
        {
            get => _isUserAdded;
            set
            {
                if (_isUserAdded == value) return;
                _isUserAdded = value;
                Notify(nameof(IsUserAdded));
                Notify(nameof(Subtitle));
            }
        }

        public int HelperCount
        {
            get => _helperCount;
            set
            {
                int next = value < 0 ? 0 : value;
                if (_helperCount == next) return;
                _helperCount = next;
                Notify(nameof(HelperCount));
                Notify(nameof(Subtitle));
            }
        }

        public List<string> ResolvedExecutablePaths
        {
            get => _resolvedExecutablePaths;
            set
            {
                _resolvedExecutablePaths = value ?? new List<string>();
                Notify(nameof(ResolvedExecutablePaths));
            }
        }

        public string Subtitle
        {
            get
            {
                if (_helperCount > 0)
                {
                    string helperSuffix = _isAllowed
                        ? (_helperCount == 1 ? "+1 helper allowed" : $"+{_helperCount} helpers allowed")
                        : (_helperCount == 1 ? "+1 helper" : $"+{_helperCount} helpers");
                    string stateLabel = _isRunning
                        ? "Running"
                        : ((_isUserAdded || _isAllowed) ? "Saved app" : "Not running");
                    return $"{stateLabel} \u2022 {helperSuffix}";
                }

                string state = _isRunning
                    ? "Running"
                    : ((_isUserAdded || _isAllowed) ? "Saved app" : "Not running");
                if (!string.IsNullOrWhiteSpace(_processName))
                {
                    return $"{_processName} \u2022 {state}";
                }

                return state;
            }
        }

        public string StatusColorHex => _isAllowed
            ? "#22C55E"
            : (_isRunning ? "#F59E0B" : "#64748B");

        public event PropertyChangedEventHandler PropertyChanged;

        private void Notify(string propertyName)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }

    public class DataGuardSavedApp
    {
        public string DisplayName { get; set; } = "";
        public string ExecutablePath { get; set; } = "";
        public bool IsAllowed { get; set; } = true;
        public bool IsUserAdded { get; set; }
    }

    public class DataGuardSettings
    {
        public List<DataGuardSavedApp> AllowedApps { get; set; } = new List<DataGuardSavedApp>();
        public bool AutoAllowEssentials { get; set; } = true;
    }

    public class DataGuardStatus : INotifyPropertyChanged
    {
        private bool _isEnabled;
        private bool _isHelperRunning;
        private bool _isBusy;
        private int _allowedAppCount;
        private int _allowedExecutableCount;
        private string _message = "Off \u2014 all apps can use data.";
        private string _lastError = "";

        public bool IsEnabled
        {
            get => _isEnabled;
            set
            {
                if (_isEnabled == value) return;
                _isEnabled = value;
                Notify(nameof(IsEnabled));
            }
        }

        public bool IsHelperRunning
        {
            get => _isHelperRunning;
            set
            {
                if (_isHelperRunning == value) return;
                _isHelperRunning = value;
                Notify(nameof(IsHelperRunning));
            }
        }

        public bool IsBusy
        {
            get => _isBusy;
            set
            {
                if (_isBusy == value) return;
                _isBusy = value;
                Notify(nameof(IsBusy));
            }
        }

        public int AllowedAppCount
        {
            get => _allowedAppCount;
            set
            {
                if (_allowedAppCount == value) return;
                _allowedAppCount = value;
                Notify(nameof(AllowedAppCount));
            }
        }

        public int AllowedExecutableCount
        {
            get => _allowedExecutableCount;
            set
            {
                if (_allowedExecutableCount == value) return;
                _allowedExecutableCount = value;
                Notify(nameof(AllowedExecutableCount));
            }
        }

        public string Message
        {
            get => _message;
            set
            {
                string next = value ?? "";
                if (string.Equals(_message, next, StringComparison.Ordinal)) return;
                _message = next;
                Notify(nameof(Message));
            }
        }

        public string LastError
        {
            get => _lastError;
            set
            {
                string next = value ?? "";
                if (string.Equals(_lastError, next, StringComparison.Ordinal)) return;
                _lastError = next;
                Notify(nameof(LastError));
            }
        }

        public event PropertyChangedEventHandler PropertyChanged;

        private void Notify(string propertyName)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }

    public class RunningAppProcessInfo
    {
        public int ProcessId { get; set; }
        public string ProcessName { get; set; } = "";
        public string ExecutablePath { get; set; } = "";
        public string FileDescription { get; set; } = "";
    }

    public class DataGuardCommand
    {
        public string Command { get; set; } = "";
        public List<string> AllowedExecutablePaths { get; set; } = new List<string>();
        public bool AllowEssentials { get; set; } = true;
    }

    public class DataGuardResponse
    {
        public bool Ok { get; set; }
        public string Error { get; set; } = "";
        public bool IsActive { get; set; }
        public int AppliedRuleCount { get; set; }
        public int AllowedExecutableCount { get; set; }
        public List<string> SkippedPaths { get; set; } = new List<string>();
        public List<DataGuardBlockedEvent> BlockedEvents { get; set; } = new List<DataGuardBlockedEvent>();
    }

    public sealed class DataGuardBlockedEvent
    {
        public string ExecutablePath { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public DateTime LastBlockedUtc { get; set; }
        public int BlockCount { get; set; } = 1;

        public string Subtitle
        {
            get
            {
                string countLabel = BlockCount <= 1 ? "Blocked" : $"Blocked {BlockCount}x";
                string fileName = "";
                if (!string.IsNullOrWhiteSpace(ExecutablePath))
                {
                    int idx = ExecutablePath.LastIndexOfAny(new[] { '\\', '/' });
                    fileName = idx >= 0 && idx + 1 < ExecutablePath.Length
                        ? ExecutablePath.Substring(idx + 1)
                        : ExecutablePath;
                }

                return string.IsNullOrWhiteSpace(fileName)
                    ? countLabel
                    : $"{fileName} \u2022 {countLabel}";
            }
        }

        public string AllowAccessibleName => string.IsNullOrWhiteSpace(DisplayName)
            ? "Allow blocked app"
            : $"Allow {DisplayName}";
    }

    /// <summary>
    /// Thread-safe, bounded in-memory ring buffer of recent deduplicated blocked executables.
    /// Never persists blocked-app telemetry to disk.
    /// </summary>
    public sealed class DataGuardBlockedEventBuffer
    {
        public const int DefaultCapacity = 50;

        private readonly object _lock = new object();
        private readonly int _capacity;
        private readonly LinkedList<DataGuardBlockedEvent> _entries = new LinkedList<DataGuardBlockedEvent>();
        private readonly Dictionary<string, LinkedListNode<DataGuardBlockedEvent>> _byKey =
            new Dictionary<string, LinkedListNode<DataGuardBlockedEvent>>(StringComparer.Ordinal);

        public DataGuardBlockedEventBuffer(int capacity = DefaultCapacity)
        {
            _capacity = capacity > 0 ? capacity : DefaultCapacity;
        }

        public int Capacity => _capacity;

        public int Count
        {
            get
            {
                lock (_lock)
                {
                    return _entries.Count;
                }
            }
        }

        public bool RecordBlocked(string executablePath, DateTime timestampUtc)
        {
            if (!DataGuardAppResolver.IsValidWindowsExecutablePath(executablePath, out _))
            {
                return false;
            }

            string key = DataGuardAppResolver.NormalizePathKey(executablePath);
            if (string.IsNullOrEmpty(key))
            {
                return false;
            }

            DateTime utc = timestampUtc.Kind == DateTimeKind.Utc
                ? timestampUtc
                : timestampUtc.ToUniversalTime();

            lock (_lock)
            {
                if (_byKey.TryGetValue(key, out LinkedListNode<DataGuardBlockedEvent> existing))
                {
                    existing.Value.BlockCount = existing.Value.BlockCount < int.MaxValue
                        ? existing.Value.BlockCount + 1
                        : int.MaxValue;
                    existing.Value.LastBlockedUtc = utc;
                    _entries.Remove(existing);
                    _entries.AddFirst(existing);
                    return true;
                }

                var entry = new DataGuardBlockedEvent
                {
                    ExecutablePath = executablePath,
                    DisplayName = DataGuardAppResolver.GetFriendlyAppName(executablePath),
                    LastBlockedUtc = utc,
                    BlockCount = 1
                };

                LinkedListNode<DataGuardBlockedEvent> node = _entries.AddFirst(entry);
                _byKey[key] = node;

                while (_entries.Count > _capacity)
                {
                    LinkedListNode<DataGuardBlockedEvent> oldest = _entries.Last;
                    if (oldest == null)
                    {
                        break;
                    }

                    string oldestKey = DataGuardAppResolver.NormalizePathKey(oldest.Value.ExecutablePath);
                    _byKey.Remove(oldestKey);
                    _entries.RemoveLast();
                }

                return true;
            }
        }

        public void RemovePaths(IEnumerable<string> executablePaths)
        {
            if (executablePaths == null)
            {
                return;
            }

            lock (_lock)
            {
                foreach (string path in executablePaths)
                {
                    string key = DataGuardAppResolver.NormalizePathKey(path);
                    if (string.IsNullOrEmpty(key))
                    {
                        continue;
                    }

                    if (_byKey.TryGetValue(key, out LinkedListNode<DataGuardBlockedEvent> node))
                    {
                        _entries.Remove(node);
                        _byKey.Remove(key);
                    }
                }
            }
        }

        public List<DataGuardBlockedEvent> GetSnapshot()
        {
            lock (_lock)
            {
                var result = new List<DataGuardBlockedEvent>(_entries.Count);
                for (LinkedListNode<DataGuardBlockedEvent> node = _entries.First; node != null; node = node.Next)
                {
                    DataGuardBlockedEvent src = node.Value;
                    result.Add(new DataGuardBlockedEvent
                    {
                        ExecutablePath = src.ExecutablePath,
                        DisplayName = src.DisplayName,
                        LastBlockedUtc = src.LastBlockedUtc,
                        BlockCount = src.BlockCount
                    });
                }

                return result;
            }
        }

        public void Clear()
        {
            lock (_lock)
            {
                _entries.Clear();
                _byKey.Clear();
            }
        }
    }

    /// <summary>
    /// Pure formatter for Data Guard header status text so user-facing controller messages
    /// (UAC waits, UAC cancellations, skipped missing executables, and helper crashes)
    /// are consistently surfaced in the UI.
    /// </summary>
    public static class DataGuardStatusFormatter
    {
        public const string DefaultOffMessage = "Off \u2014 all apps can use data.";

        public static string FormatStatusText(DataGuardStatus status, int selectedAllowedAppsCount)
        {
            status ??= new DataGuardStatus();

            if (status.IsBusy)
            {
                return string.IsNullOrWhiteSpace(status.Message)
                    ? "Updating Data Guard rules..."
                    : status.Message;
            }

            if (!string.IsNullOrWhiteSpace(status.LastError))
            {
                return !string.IsNullOrWhiteSpace(status.Message)
                    ? status.Message
                    : status.LastError;
            }

            if (status.IsEnabled)
            {
                if (!string.IsNullOrWhiteSpace(status.Message))
                {
                    return status.Message;
                }

                return selectedAllowedAppsCount == 0
                    ? "Blocking all"
                    : $"{status.AllowedAppCount} allowed";
            }

            string trimmedMessage = status.Message?.Trim() ?? "";
            if (!string.IsNullOrEmpty(trimmedMessage) &&
                !string.Equals(trimmedMessage, DefaultOffMessage, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(trimmedMessage, "Data Guard is off.", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(trimmedMessage, "Off", StringComparison.OrdinalIgnoreCase))
            {
                return status.Message;
            }

            return selectedAllowedAppsCount > 0
                ? $"Off \u00b7 {selectedAllowedAppsCount} selected"
                : "Off";
        }
    }

    public readonly struct DataGuardValidationResult
    {
        public DataGuardValidationResult(bool isValid, string error = null)
        {
            IsValid = isValid;
            Error = error ?? "";
        }

        public bool IsValid { get; }
        public string Error { get; }

        public static DataGuardValidationResult Valid() => new DataGuardValidationResult(true, "");

        public static DataGuardValidationResult Invalid(string error) =>
            new DataGuardValidationResult(false, string.IsNullOrWhiteSpace(error) ? "Invalid request." : error);
    }
}
