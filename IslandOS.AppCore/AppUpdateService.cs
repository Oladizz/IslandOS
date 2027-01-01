using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace IslandOS.UI
{
    public sealed class UpdateStatusSnapshot
    {
        public UpdateStage Stage { get; init; } = UpdateStage.Idle;
        public string CurrentVersion { get; init; } = "1.0.0";
        public string AvailableVersion { get; init; } = "";
        public string Message { get; init; } = "";
        public int DownloadPercent { get; init; }
        public bool IsInstalledCopy { get; init; }
        public bool IsReadyToInstall => Stage == UpdateStage.ReadyToInstall;
    }

    /// <summary>
    /// Background auto-updater for IslandOS.
    /// - Fetches update.json from the GitHub "latest" release.
    /// - Downloads IslandOS-Setup.exe to %LOCALAPPDATA%\IslandOS\Updates\ and verifies SHA-256.
    /// - Supports both one-click "Restart & Update" and automatic apply on next launch.
    /// - For portable zip copies (no unins000.exe), notifies the user without running Inno Setup.
    /// </summary>
    public sealed class AppUpdateService : IDisposable
    {
        private const int ErrorElevationRequired = 740;
        private static readonly Lazy<HttpClient> SharedHttpClient = new Lazy<HttpClient>(() => CreateHttpClient(useProxy: true));
        private static readonly Lazy<HttpClient> DirectHttpClient = new Lazy<HttpClient>(() => CreateHttpClient(useProxy: false));
        private static int _cachedInstalledCopy = -1;
        private readonly SemaphoreSlim _checkGate = new SemaphoreSlim(1, 1);
        private readonly object _lifecycleLock = new object();
        private readonly HttpClient _proxyClient;
        private readonly HttpClient _directClient;
        private readonly Func<bool> _detectInstalledCopy;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private PendingUpdateState _pending;
        private volatile bool _isInstalledCopy;
        private volatile bool _installCopyResolved;
        private bool _autoUpdateEnabled = true;
        private int _activeOps;
        private bool _disposeRequested;
        private bool _resourcesDisposed;
        private int _disposed;

        internal string UpdatesDirectoryOverride { get; set; }
        internal Func<string, CancellationToken, Task<HttpResponseMessage>> HttpGetOverride { get; set; }
        internal Func<ProcessStartInfo, bool> ProcessStartOverride { get; set; }

        public event Action<UpdateStatusSnapshot> StatusChanged;

        public Func<bool> IsDataGuardActive { get; set; }

        public UpdateStatusSnapshot CurrentStatus { get; private set; }

        public Version CurrentVersion { get; }

        public bool IsInstalledCopy => _isInstalledCopy;

        public bool AutoUpdateEnabled
        {
            get => _autoUpdateEnabled;
            set => _autoUpdateEnabled = value;
        }

        public AppUpdateService()
            : this(GetCurrentAppVersion(), DetectInstalledCopy())
        {
        }

        /// <summary>
        /// Creates an <see cref="AppUpdateService"/> without running synchronous disk I/O
        /// (<see cref="DetectInstalledCopy"/>) on the UI thread. If the installed-copy status
        /// was not already cached during launch, it is resolved on a background thread when
        /// <see cref="StartBackgroundChecks"/> or <see cref="CheckAndDownloadAsync"/> runs.
        /// </summary>
        public static AppUpdateService CreateDeferredInstallCheck()
        {
            bool? cached = TryGetCachedInstalledCopy(out bool isInstalled) ? isInstalled : (bool?)null;
            return new AppUpdateService(GetCurrentAppVersion(), cached, DetectInstalledCopy);
        }

        internal AppUpdateService(
            Version currentVersion,
            bool isInstalledCopy,
            HttpMessageHandler proxyHandler = null,
            HttpMessageHandler directHandler = null)
            : this(currentVersion, (bool?)isInstalledCopy, null, proxyHandler, directHandler)
        {
        }

        internal AppUpdateService(
            Version currentVersion,
            bool? isInstalledCopy,
            Func<bool> detectInstalledCopy,
            HttpMessageHandler proxyHandler = null,
            HttpMessageHandler directHandler = null)
        {
            CurrentVersion = AppUpdatePolicy.Normalize(currentVersion ?? new Version(1, 0, 0, 0));
            _detectInstalledCopy = detectInstalledCopy ?? DetectInstalledCopy;
            if (isInstalledCopy.HasValue)
            {
                _isInstalledCopy = isInstalledCopy.Value;
                _installCopyResolved = true;
            }
            if (proxyHandler != null)
            {
                _proxyClient = new HttpClient(proxyHandler, disposeHandler: false)
                {
                    Timeout = TimeSpan.FromMinutes(3)
                };
            }
            if (directHandler != null)
            {
                _directClient = new HttpClient(directHandler, disposeHandler: false)
                {
                    Timeout = TimeSpan.FromMinutes(3)
                };
            }
            CurrentStatus = new UpdateStatusSnapshot
            {
                Stage = UpdateStage.Idle,
                CurrentVersion = AppUpdatePolicy.FormatVersion(CurrentVersion),
                Message = $"v{AppUpdatePolicy.FormatVersion(CurrentVersion)}",
                IsInstalledCopy = _isInstalledCopy
            };
        }

        internal void SetPendingUpdateForTest(PendingUpdateState pending)
        {
            _pending = pending;
        }

        private string GetEffectiveUpdatesDirectory()
        {
            return string.IsNullOrWhiteSpace(UpdatesDirectoryOverride)
                ? GetUpdatesDirectory()
                : UpdatesDirectoryOverride;
        }

        private static HttpClient CreateHttpClient(bool useProxy)
        {
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = true,
                MaxAutomaticRedirections = 10,
                UseProxy = useProxy,
                ConnectTimeout = TimeSpan.FromSeconds(15),
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate
            };
            var client = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromMinutes(3)
            };
            client.DefaultRequestHeaders.UserAgent.ParseAdd($"IslandOS/{AppUpdatePolicy.FormatVersion(GetCurrentAppVersion())}");
            client.DefaultRequestHeaders.Accept.ParseAdd("application/json, application/octet-stream, */*");
            return client;
        }

        private Task<HttpResponseMessage> SendRequestAsync(string url, CancellationToken ct)
        {
            if (HttpGetOverride != null)
            {
                return HttpGetOverride(url, ct);
            }
            return SendWithFallbackAsync(url, ct);
        }

        private async Task<HttpResponseMessage> SendWithFallbackAsync(string url, CancellationToken ct)
        {
            HttpClient proxyClient = _proxyClient ?? SharedHttpClient.Value;
            HttpClient directClient = _directClient ?? DirectHttpClient.Value;
            try
            {
                return await proxyClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException)
            {
                // Retry once bypassing any stale Windows system proxy / WPAD configuration.
                return await directClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            }
        }

        public static Version GetCurrentAppVersion()
        {
            try
            {
                var asm = Assembly.GetEntryAssembly() ?? Assembly.GetExecutingAssembly();
                var infoAttr = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
                if (infoAttr != null && AppUpdatePolicy.TryParseVersion(infoAttr.InformationalVersion, out var parsedInfo))
                {
                    return parsedInfo;
                }

                var asmVer = asm.GetName().Version;
                if (asmVer != null)
                {
                    return AppUpdatePolicy.Normalize(asmVer);
                }
            }
            catch { }

            return new Version(1, 0, 0, 0);
        }

        public static bool TryGetCachedInstalledCopy(out bool isInstalledCopy)
        {
            int cached = Volatile.Read(ref _cachedInstalledCopy);
            if (cached >= 0)
            {
                isInstalledCopy = cached == 1;
                return true;
            }

            isInstalledCopy = false;
            return false;
        }

        internal static void ResetInstalledCopyCacheForTest()
        {
            Volatile.Write(ref _cachedInstalledCopy, -1);
        }

        public static bool DetectInstalledCopy()
        {
            if (TryGetCachedInstalledCopy(out bool cached))
            {
                return cached;
            }

            bool result;
            try
            {
                string baseDir = AppContext.BaseDirectory;
                result = !string.IsNullOrWhiteSpace(baseDir) &&
                         File.Exists(Path.Combine(baseDir, "unins000.exe"));
            }
            catch
            {
                result = false;
            }

            Volatile.Write(ref _cachedInstalledCopy, result ? 1 : 0);
            return result;
        }

        private void EnsureInstalledCopyResolved()
        {
            if (_installCopyResolved) return;
            bool detected = false;
            try
            {
                detected = _detectInstalledCopy != null && _detectInstalledCopy();
            }
            catch { }

            _isInstalledCopy = detected;
            _installCopyResolved = true;

            var status = CurrentStatus;
            if (status != null && status.IsInstalledCopy != detected)
            {
                PublishStatus(new UpdateStatusSnapshot
                {
                    Stage = status.Stage,
                    CurrentVersion = status.CurrentVersion,
                    AvailableVersion = status.AvailableVersion,
                    Message = status.Message,
                    DownloadPercent = status.DownloadPercent,
                    IsInstalledCopy = detected
                });
            }
        }

        public static string GetUpdatesDirectory()
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(localAppData, "IslandOS", "Updates");
        }

        public static string GetPendingStatePath()
        {
            return Path.Combine(GetUpdatesDirectory(), "pending-update.json");
        }

        /// <summary>
        /// Called at the very start of Program.Main before WinUI initializes.
        /// If a verified newer installer is already downloaded and AutoUpdate is enabled,
        /// launches Inno Setup silently with /RELAUNCH=1 and returns true so this process exits.
        /// </summary>
        public static bool TryApplyPendingUpdateOnLaunch()
        {
            return TryApplyPendingUpdateOnLaunch(
                DetectInstalledCopy,
                ReadAutoUpdateSettingFromDisk,
                GetCurrentAppVersion,
                GetUpdatesDirectory(),
                (installerPath, relaunch) => LaunchInstallerProcess(installerPath, relaunch));
        }

        internal static bool TryApplyPendingUpdateOnLaunch(
            Func<bool> detectInstalledCopy,
            Func<bool> readAutoUpdateSetting,
            Func<Version> getCurrentVersion,
            string updatesDirectory,
            Func<string, bool, bool> launchInstaller)
        {
            try
            {
                if (detectInstalledCopy == null || !detectInstalledCopy()) return false;

                // Check pending-update.json BEFORE reading settings.json so normal launches
                // with no pending update skip pre-UI settings parsing entirely.
                var pending = ReadPendingStateFromDisk(updatesDirectory);
                if (pending == null) return false;

                if (readAutoUpdateSetting == null || !readAutoUpdateSetting()) return false;

                var currentVersion = getCurrentVersion != null
                    ? AppUpdatePolicy.Normalize(getCurrentVersion())
                    : new Version(1, 0, 0, 0);

                // Clean up stale installers if we are already on that version or newer.
                if (AppUpdatePolicy.TryParseVersion(pending.Version, out var pv) &&
                    !AppUpdatePolicy.IsNewer(currentVersion, pv))
                {
                    CleanupStaleUpdates(pending.InstallerPath, updatesDirectory);
                    return false;
                }

                if (!AppUpdatePolicy.ShouldInstallPendingOnLaunch(
                    pending,
                    currentVersion,
                    isInstalledCopy: true,
                    autoUpdateEnabled: true))
                {
                    return false;
                }

                if (!File.Exists(pending.InstallerPath))
                {
                    CleanupStaleUpdates(null, updatesDirectory);
                    return false;
                }

                if (!VerifyFileSha256(pending.InstallerPath, pending.Sha256))
                {
                    CleanupStaleUpdates(pending.InstallerPath, updatesDirectory);
                    return false;
                }

                // Persist attempt count BEFORE launching so a failed installer can never cause a restart loop.
                pending.LaunchInstallAttempts++;
                WritePendingStateToDisk(pending, updatesDirectory);

                return launchInstaller != null && launchInstaller(pending.InstallerPath, true);
            }
            catch
            {
                return false;
            }
        }

        private static bool ReadAutoUpdateSettingFromDisk()
        {
            try
            {
                string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                string settingsPath = Path.Combine(appData, "IslandOS", "settings.json");
                var parsed = StartupSettingsCache.ReadAndCacheSync(settingsPath);
                if (parsed != null)
                {
                    return parsed.AutoUpdateEnabled;
                }
            }
            catch { }

            return true;
        }

        private void LoadExistingPendingState()
        {
            try
            {
                string updatesDir = GetEffectiveUpdatesDirectory();
                var pending = ReadPendingStateFromDisk(updatesDir);
                if (pending == null) return;

                if (AppUpdatePolicy.TryParseVersion(pending.Version, out var pv))
                {
                    if (!AppUpdatePolicy.IsNewer(CurrentVersion, pv))
                    {
                        CleanupStaleUpdates(pending.InstallerPath, updatesDir);
                        return;
                    }

                    if (IsInstalledCopy &&
                        !string.IsNullOrWhiteSpace(pending.InstallerPath) &&
                        File.Exists(pending.InstallerPath) &&
                        VerifyFileSha256(pending.InstallerPath, pending.Sha256))
                    {
                        _pending = pending;
                        PublishStatus(new UpdateStatusSnapshot
                        {
                            Stage = UpdateStage.ReadyToInstall,
                            CurrentVersion = AppUpdatePolicy.FormatVersion(CurrentVersion),
                            AvailableVersion = AppUpdatePolicy.FormatVersion(pv),
                            Message = $"v{AppUpdatePolicy.FormatVersion(pv)} ready — restart to update",
                            DownloadPercent = 100,
                            IsInstalledCopy = IsInstalledCopy
                        });
                    }
                }
            }
            catch { }
        }

        public void StartBackgroundChecks()
        {
            if (!TryBeginOperation())
            {
                return;
            }

            var token = _cts.Token;
            _ = Task.Run(async () =>
            {
                try
                {
                    EnsureInstalledCopyResolved();
                    LoadExistingPendingState();
                    await Task.Delay(AppUpdatePolicy.InitialCheckDelay, token).ConfigureAwait(false);
                    while (!token.IsCancellationRequested)
                    {
                        if (_autoUpdateEnabled)
                        {
                            await CheckAndDownloadAsync(manual: false, token).ConfigureAwait(false);
                        }
                        await Task.Delay(AppUpdatePolicy.CheckInterval, token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) { }
                catch { }
                finally
                {
                    EndOperation();
                }
            });
        }

        public async Task<UpdateStatusSnapshot> CheckAndDownloadAsync(bool manual, CancellationToken cancellationToken = default)
        {
            if (!TryBeginOperation()) return CurrentStatus;

            bool gateAcquired = false;
            string tempPath = null;
            bool movedToFinal = false;

            try
            {
                if (!manual && !_autoUpdateEnabled)
                {
                    return CurrentStatus;
                }

                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, cancellationToken);
                CancellationToken effectiveToken = linkedCts.Token;

                if (!await _checkGate.WaitAsync(0, effectiveToken).ConfigureAwait(false))
                {
                    return CurrentStatus;
                }
                gateAcquired = true;

                if (Volatile.Read(ref _disposed) != 0)
                {
                    return CurrentStatus;
                }

                if (!_installCopyResolved)
                {
                    await Task.Run(EnsureInstalledCopyResolved, effectiveToken).ConfigureAwait(false);
                }

                string currentVerText = AppUpdatePolicy.FormatVersion(CurrentVersion);

                if (manual)
                {
                    PublishStatus(new UpdateStatusSnapshot
                    {
                        Stage = UpdateStage.Checking,
                        CurrentVersion = currentVerText,
                        Message = "Checking for updates...",
                        IsInstalledCopy = IsInstalledCopy
                    });
                }

                string manifestJson = await DownloadStringBoundedAsync(
                    AppUpdatePolicy.ManifestUrl,
                    AppUpdatePolicy.MaxManifestBytes,
                    effectiveToken).ConfigureAwait(false);

                var manifest = AppUpdatePolicy.ParseManifest(manifestJson, out var remoteVersion, out string parseErr);
                if (manifest == null)
                {
                    if (manual)
                    {
                        PublishStatus(new UpdateStatusSnapshot
                        {
                            Stage = UpdateStage.Failed,
                            CurrentVersion = currentVerText,
                            Message = string.IsNullOrWhiteSpace(parseErr) ? "Could not read update info." : parseErr,
                            IsInstalledCopy = IsInstalledCopy
                        });
                    }
                    return CurrentStatus;
                }

                string remoteVerText = AppUpdatePolicy.FormatVersion(remoteVersion);
                if (!AppUpdatePolicy.IsNewer(CurrentVersion, remoteVersion))
                {
                    PublishStatus(new UpdateStatusSnapshot
                    {
                        Stage = UpdateStage.UpToDate,
                        CurrentVersion = currentVerText,
                        Message = $"v{currentVerText} • Up to date",
                        IsInstalledCopy = IsInstalledCopy
                    });
                    return CurrentStatus;
                }

                // Portable zip build: notify only (do not silently run Inno Setup over a portable folder).
                if (!IsInstalledCopy)
                {
                    PublishStatus(new UpdateStatusSnapshot
                    {
                        Stage = UpdateStage.PortableNotifyOnly,
                        CurrentVersion = currentVerText,
                        AvailableVersion = remoteVerText,
                        Message = $"v{remoteVerText} available (portable zip — open Releases to update)",
                        IsInstalledCopy = false
                    });
                    return CurrentStatus;
                }

                // Already downloaded and verified this exact version?
                if (_pending != null &&
                    string.Equals(_pending.Sha256, manifest.Sha256, StringComparison.OrdinalIgnoreCase) &&
                    File.Exists(_pending.InstallerPath) &&
                    VerifyFileSha256(_pending.InstallerPath, manifest.Sha256))
                {
                    PublishStatus(new UpdateStatusSnapshot
                    {
                        Stage = UpdateStage.ReadyToInstall,
                        CurrentVersion = currentVerText,
                        AvailableVersion = remoteVerText,
                        Message = $"v{remoteVerText} ready — restart to update",
                        DownloadPercent = 100,
                        IsInstalledCopy = true
                    });
                    return CurrentStatus;
                }

                // Download installer to %LOCALAPPDATA%\IslandOS\Updates\
                string updatesDir = GetEffectiveUpdatesDirectory();
                Directory.CreateDirectory(updatesDir);
                string finalPath = Path.Combine(updatesDir, AppUpdatePolicy.BuildInstallerFileName(remoteVersion));
                tempPath = finalPath + ".tmp";

                PublishStatus(new UpdateStatusSnapshot
                {
                    Stage = UpdateStage.Downloading,
                    CurrentVersion = currentVerText,
                    AvailableVersion = remoteVerText,
                    Message = $"Downloading v{remoteVerText}...",
                    DownloadPercent = 0,
                    IsInstalledCopy = true
                });

                string actualSha256 = await DownloadInstallerAndHashAsync(
                    manifest.InstallerUrl,
                    tempPath,
                    remoteVerText,
                    currentVerText,
                    effectiveToken).ConfigureAwait(false);

                if (!string.Equals(actualSha256, manifest.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    TryDeleteFile(tempPath);
                    PublishStatus(new UpdateStatusSnapshot
                    {
                        Stage = UpdateStage.Failed,
                        CurrentVersion = currentVerText,
                        AvailableVersion = remoteVerText,
                        Message = "Update checksum mismatch — download discarded.",
                        IsInstalledCopy = true
                    });
                    return CurrentStatus;
                }

                File.Move(tempPath, finalPath, overwrite: true);
                movedToFinal = true;

                var newPending = new PendingUpdateState
                {
                    Version = remoteVerText,
                    Sha256 = manifest.Sha256,
                    InstallerPath = finalPath,
                    DownloadedAtUtc = DateTime.UtcNow,
                    LaunchInstallAttempts = 0
                };
                WritePendingStateToDisk(newPending, updatesDir);
                _pending = newPending;

                PublishStatus(new UpdateStatusSnapshot
                {
                    Stage = UpdateStage.ReadyToInstall,
                    CurrentVersion = currentVerText,
                    AvailableVersion = remoteVerText,
                    Message = $"v{remoteVerText} ready — restart to update",
                    DownloadPercent = 100,
                    IsInstalledCopy = true
                });

                return CurrentStatus;
            }
            catch (OperationCanceledException) when (Volatile.Read(ref _disposed) != 0)
            {
                return CurrentStatus;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                ResetStageToRestingState();
                return CurrentStatus;
            }
            catch (Exception ex)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return CurrentStatus;
                }

                if (manual)
                {
                    string reason = FormatUpdateError(ex);
                    PublishStatus(new UpdateStatusSnapshot
                    {
                        Stage = UpdateStage.Failed,
                        CurrentVersion = AppUpdatePolicy.FormatVersion(CurrentVersion),
                        Message = reason,
                        IsInstalledCopy = IsInstalledCopy
                    });
                }
                else
                {
                    ResetStageToRestingState();
                }
                return CurrentStatus;
            }
            finally
            {
                if (!movedToFinal && !string.IsNullOrEmpty(tempPath))
                {
                    TryDeleteFile(tempPath);
                }
                if (gateAcquired)
                {
                    _checkGate.Release();
                }
                EndOperation();
            }
        }

        private string FormatUpdateError(Exception ex)
        {
            bool guardOn = false;
            try { guardOn = IsDataGuardActive?.Invoke() == true; } catch { }

            if (guardOn)
            {
                return "Blocked by Data Guard — allow IslandOS or turn off Data Guard to update.";
            }

            if (ex is TaskCanceledException)
            {
                return "Update check timed out. Check your internet connection.";
            }

            if (ex is HttpRequestException hre)
            {
                if (hre.StatusCode.HasValue)
                {
                    return $"GitHub returned HTTP {(int)hre.StatusCode.Value}.";
                }
                string detail = hre.InnerException?.Message ?? hre.Message;
                if (!string.IsNullOrWhiteSpace(detail) && detail.Length > 72)
                {
                    detail = detail.Substring(0, 72) + "...";
                }
                return $"Update network error: {detail}";
            }

            string msg = ex?.Message ?? "Unknown error";
            if (msg.Length > 72) msg = msg.Substring(0, 72) + "...";
            return $"Update failed: {msg}";
        }

        private bool HasValidPendingUpdate(out PendingUpdateState validPending)
        {
            validPending = _pending;
            if (validPending == null ||
                string.IsNullOrWhiteSpace(validPending.InstallerPath) ||
                !File.Exists(validPending.InstallerPath) ||
                !VerifyFileSha256(validPending.InstallerPath, validPending.Sha256))
            {
                validPending = null;
                return false;
            }

            return true;
        }

        private void ResetStageToRestingState(string overrideMessage = null)
        {
            string currentVerText = AppUpdatePolicy.FormatVersion(CurrentVersion);
            if (HasValidPendingUpdate(out var pending))
            {
                string pendingVer = pending.Version;
                if (AppUpdatePolicy.TryParseVersion(pendingVer, out var pv))
                {
                    pendingVer = AppUpdatePolicy.FormatVersion(pv);
                }

                PublishStatus(new UpdateStatusSnapshot
                {
                    Stage = UpdateStage.ReadyToInstall,
                    CurrentVersion = currentVerText,
                    AvailableVersion = pendingVer,
                    Message = string.IsNullOrWhiteSpace(overrideMessage)
                        ? $"v{pendingVer} ready — restart to update"
                        : overrideMessage,
                    DownloadPercent = 100,
                    IsInstalledCopy = IsInstalledCopy
                });
                return;
            }

            PublishStatus(new UpdateStatusSnapshot
            {
                Stage = UpdateStage.Idle,
                CurrentVersion = currentVerText,
                Message = string.IsNullOrWhiteSpace(overrideMessage)
                    ? $"v{currentVerText}"
                    : overrideMessage,
                IsInstalledCopy = IsInstalledCopy
            });
        }

        /// <summary>
        /// Re-verifies the downloaded installer and launches Inno Setup silently with /RELAUNCH=1.
        /// Caller should exit IslandOS immediately when this returns true.
        /// </summary>
        public bool TryLaunchPendingUpdateNow(out string errorMessage)
        {
            errorMessage = "";
            if (Volatile.Read(ref _disposed) != 0)
            {
                errorMessage = "Update service is disposed.";
                return false;
            }

            try
            {
                if (_pending == null || string.IsNullOrWhiteSpace(_pending.InstallerPath) || !File.Exists(_pending.InstallerPath))
                {
                    _pending = null;
                    errorMessage = "No downloaded update is ready.";
                    ResetStageToRestingState(errorMessage);
                    return false;
                }

                if (!VerifyFileSha256(_pending.InstallerPath, _pending.Sha256))
                {
                    CleanupStaleUpdates(_pending.InstallerPath, GetEffectiveUpdatesDirectory());
                    _pending = null;
                    errorMessage = "Downloaded installer failed verification. Please check for updates again.";
                    ResetStageToRestingState(errorMessage);
                    return false;
                }

                PublishStatus(new UpdateStatusSnapshot
                {
                    Stage = UpdateStage.Installing,
                    CurrentVersion = AppUpdatePolicy.FormatVersion(CurrentVersion),
                    AvailableVersion = _pending.Version,
                    Message = $"Installing v{_pending.Version}...",
                    DownloadPercent = 100,
                    IsInstalledCopy = IsInstalledCopy
                });

                if (!LaunchInstallerProcess(_pending.InstallerPath, relaunchAfterInstall: true, ProcessStartOverride))
                {
                    errorMessage = "Could not start the installer.";
                    ResetStageToRestingState(errorMessage);
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                errorMessage = $"Update launch failed: {ex.Message}";
                ResetStageToRestingState(errorMessage);
                return false;
            }
        }

        internal static bool LaunchInstallerProcess(
            string installerPath,
            bool relaunchAfterInstall,
            Func<ProcessStartInfo, bool> startOverride = null)
        {
            string[] installerArgs = AppUpdatePolicy.BuildInstallerArguments(relaunchAfterInstall);
            var psi = new ProcessStartInfo
            {
                FileName = installerPath,
                UseShellExecute = false
            };
            foreach (string arg in installerArgs)
            {
                psi.ArgumentList.Add(arg);
            }

            try
            {
                return StartProcess(psi, startOverride);
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorElevationRequired)
            {
                var elevatedPsi = new ProcessStartInfo
                {
                    FileName = installerPath,
                    Arguments = string.Join(" ", installerArgs),
                    UseShellExecute = true,
                    Verb = "runas"
                };
                return StartProcess(elevatedPsi, startOverride);
            }
        }

        private static bool StartProcess(ProcessStartInfo psi, Func<ProcessStartInfo, bool> startOverride)
        {
            if (startOverride != null)
            {
                return startOverride(psi);
            }

            return ProcessLauncher.StartAndDispose(psi);
        }

        private async Task<string> DownloadStringBoundedAsync(string url, long maxBytes, CancellationToken ct)
        {
            using var resp = await SendRequestAsync(url, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();

            if (resp.Content.Headers.ContentLength.HasValue && resp.Content.Headers.ContentLength.Value > maxBytes)
            {
                throw new InvalidOperationException("Manifest exceeds size limit.");
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var ms = new MemoryStream();
            var buf = new byte[8192];
            int read;
            while ((read = await stream.ReadAsync(buf, 0, buf.Length, ct).ConfigureAwait(false)) > 0)
            {
                if (ms.Length + read > maxBytes)
                {
                    throw new InvalidOperationException("Manifest exceeds size limit.");
                }
                ms.Write(buf, 0, read);
            }
            return Encoding.UTF8.GetString(ms.ToArray());
        }

        private async Task<string> DownloadInstallerAndHashAsync(
            string url,
            string tempPath,
            string remoteVerText,
            string currentVerText,
            CancellationToken ct)
        {
            using var resp = await SendRequestAsync(url, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();

            long? totalBytes = resp.Content.Headers.ContentLength;
            if (totalBytes.HasValue && totalBytes.Value > AppUpdatePolicy.MaxInstallerBytes)
            {
                throw new InvalidOperationException("Installer exceeds size limit.");
            }

            await using var input = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using var output = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

            var buffer = new byte[65536];
            long received = 0;
            int lastReportedPct = -1;
            int read;

            while ((read = await input.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false)) > 0)
            {
                received += read;
                if (received > AppUpdatePolicy.MaxInstallerBytes)
                {
                    throw new InvalidOperationException("Installer exceeds size limit.");
                }

                await output.WriteAsync(buffer, 0, read, ct).ConfigureAwait(false);
                sha.AppendData(buffer, 0, read);

                if (totalBytes.HasValue && totalBytes.Value > 0)
                {
                    int pct = (int)Math.Clamp((received * 100) / totalBytes.Value, 0, 100);
                    if (pct >= lastReportedPct + 5)
                    {
                        lastReportedPct = pct;
                        PublishStatus(new UpdateStatusSnapshot
                        {
                            Stage = UpdateStage.Downloading,
                            CurrentVersion = currentVerText,
                            AvailableVersion = remoteVerText,
                            Message = $"Downloading v{remoteVerText}... {pct}%",
                            DownloadPercent = pct,
                            IsInstalledCopy = true
                        });
                    }
                }
            }

            await output.FlushAsync(ct).ConfigureAwait(false);
            return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
        }

        private static bool VerifyFileSha256(string filePath, string expectedHex)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath) || !AppUpdatePolicy.IsValidSha256Hex(expectedHex))
            {
                return false;
            }

            try
            {
                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var sha = SHA256.Create();
                byte[] actual = sha.ComputeHash(fs);
                byte[] expected = Convert.FromHexString(expectedHex);
                return actual.Length == expected.Length && CryptographicOperations.FixedTimeEquals(actual, expected);
            }
            catch
            {
                return false;
            }
        }

        private static PendingUpdateState ReadPendingStateFromDisk(string updatesDir = null)
        {
            try
            {
                string path = string.IsNullOrWhiteSpace(updatesDir)
                    ? GetPendingStatePath()
                    : Path.Combine(updatesDir, "pending-update.json");
                if (!File.Exists(path)) return null;
                string json = File.ReadAllText(path);
                return JsonSerializer.Deserialize(json, AppUpdateJsonContext.Default.PendingUpdateState);
            }
            catch
            {
                return null;
            }
        }

        private static void WritePendingStateToDisk(PendingUpdateState state, string updatesDir = null)
        {
            try
            {
                string dir = string.IsNullOrWhiteSpace(updatesDir) ? GetUpdatesDirectory() : updatesDir;
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, "pending-update.json");
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(state, AppUpdateJsonContext.Default.PendingUpdateState));
                File.Move(tmp, path, overwrite: true);
            }
            catch { }
        }

        private static void CleanupStaleUpdates(string installerPath, string updatesDir = null)
        {
            string dir = string.IsNullOrWhiteSpace(updatesDir) ? GetUpdatesDirectory() : updatesDir;
            TryDeleteFile(Path.Combine(dir, "pending-update.json"));
            if (!string.IsNullOrWhiteSpace(installerPath))
            {
                TryDeleteFile(installerPath);
            }

            try
            {
                if (Directory.Exists(dir))
                {
                    foreach (string file in Directory.GetFiles(dir, "IslandOS-Setup-*.exe*"))
                    {
                        TryDeleteFile(file);
                    }
                }
            }
            catch { }
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch { }
        }

        private void PublishStatus(UpdateStatusSnapshot snapshot)
        {
            CurrentStatus = snapshot;
            try
            {
                StatusChanged?.Invoke(snapshot);
            }
            catch { }
        }

        private bool TryBeginOperation()
        {
            lock (_lifecycleLock)
            {
                if (_disposeRequested || Volatile.Read(ref _disposed) != 0)
                {
                    return false;
                }

                _activeOps++;
                return true;
            }
        }

        private void EndOperation()
        {
            bool shouldDispose = false;
            lock (_lifecycleLock)
            {
                _activeOps--;
                if (_disposeRequested && _activeOps == 0 && !_resourcesDisposed)
                {
                    _resourcesDisposed = true;
                    shouldDispose = true;
                }
            }

            if (shouldDispose)
            {
                DisposeManagedResources();
            }
        }

        private void RequestDispose()
        {
            bool shouldDispose = false;
            lock (_lifecycleLock)
            {
                _disposeRequested = true;
                if (_activeOps == 0 && !_resourcesDisposed)
                {
                    _resourcesDisposed = true;
                    shouldDispose = true;
                }
            }

            if (shouldDispose)
            {
                DisposeManagedResources();
            }
        }

        private void DisposeManagedResources()
        {
            try { _cts.Dispose(); } catch { }
            try { _checkGate.Dispose(); } catch { }
            try { _proxyClient?.Dispose(); } catch { }
            try { _directClient?.Dispose(); } catch { }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { _cts.Cancel(); } catch { }
            RequestDispose();
        }
    }
}
