using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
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
        private readonly SemaphoreSlim _checkGate = new SemaphoreSlim(1, 1);
        private CancellationTokenSource _cts = new CancellationTokenSource();
        private PendingUpdateState _pending;
        private bool _autoUpdateEnabled = true;
        private bool _disposed;

        internal string UpdatesDirectoryOverride { get; set; }
        internal Func<string, CancellationToken, Task<HttpResponseMessage>> HttpGetOverride { get; set; }
        internal Func<ProcessStartInfo, bool> ProcessStartOverride { get; set; }
        internal Func<string, bool> SignatureVerifyOverride { get; set; }

        public event Action<UpdateStatusSnapshot> StatusChanged;

        public Func<bool> IsDataGuardActive { get; set; }

        public UpdateStatusSnapshot CurrentStatus { get; private set; }

        public Version CurrentVersion { get; }

        public bool IsInstalledCopy { get; }

        public bool AutoUpdateEnabled
        {
            get => _autoUpdateEnabled;
            set => _autoUpdateEnabled = value;
        }

        public AppUpdateService()
            : this(GetCurrentAppVersion(), DetectInstalledCopy())
        {
        }

        internal AppUpdateService(Version currentVersion, bool isInstalledCopy)
        {
            CurrentVersion = AppUpdatePolicy.Normalize(currentVersion ?? new Version(1, 0, 0, 0));
            IsInstalledCopy = isInstalledCopy;
            CurrentStatus = new UpdateStatusSnapshot
            {
                Stage = UpdateStage.Idle,
                CurrentVersion = AppUpdatePolicy.FormatVersion(CurrentVersion),
                Message = $"v{AppUpdatePolicy.FormatVersion(CurrentVersion)}",
                IsInstalledCopy = IsInstalledCopy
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

        private static async Task<HttpResponseMessage> SendWithFallbackAsync(string url, CancellationToken ct)
        {
            try
            {
                return await SharedHttpClient.Value.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException)
            {
                // Retry once bypassing any stale Windows system proxy / WPAD configuration.
                return await DirectHttpClient.Value.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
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

        public static bool DetectInstalledCopy()
        {
            try
            {
                string baseDir = AppContext.BaseDirectory;
                return !string.IsNullOrWhiteSpace(baseDir) &&
                       File.Exists(Path.Combine(baseDir, "unins000.exe"));
            }
            catch
            {
                return false;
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
            try
            {
                if (!DetectInstalledCopy()) return false;
                if (!ReadAutoUpdateSettingFromDisk()) return false;

                return TryApplyPendingUpdateOnLaunchCore(
                    GetUpdatesDirectory(),
                    GetCurrentAppVersion(),
                    VerifyAuthenticodeSignature,
                    startOverride: null);
            }
            catch
            {
                return false;
            }
        }

        internal static bool TryApplyPendingUpdateOnLaunchCore(
            string updatesDir,
            Version currentVersion,
            Func<string, bool> signatureVerifier,
            Func<ProcessStartInfo, bool> startOverride)
        {
            try
            {
                var pending = ReadPendingStateFromDisk(updatesDir);
                if (pending == null) return false;

                // Clean up stale installers if we are already on that version or newer.
                if (AppUpdatePolicy.TryParseVersion(pending.Version, out var pv) &&
                    !AppUpdatePolicy.IsNewer(currentVersion, pv))
                {
                    CleanupStaleUpdates(pending.InstallerPath, updatesDir);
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
                    CleanupStaleUpdates(null, updatesDir);
                    return false;
                }

                if (!VerifyFileSha256(pending.InstallerPath, pending.Sha256) ||
                    !(signatureVerifier ?? VerifyAuthenticodeSignature)(pending.InstallerPath))
                {
                    CleanupStaleUpdates(pending.InstallerPath, updatesDir);
                    return false;
                }

                // Persist attempt count BEFORE launching so a failed installer can never cause a restart loop.
                pending.LaunchInstallAttempts++;
                WritePendingStateToDisk(pending, updatesDir);

                return LaunchInstallerProcess(pending.InstallerPath, relaunchAfterInstall: true, startOverride);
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
                if (!File.Exists(settingsPath)) return true;

                string json = File.ReadAllText(settingsPath);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("AutoUpdateEnabled", out var prop) &&
                    (prop.ValueKind == JsonValueKind.True || prop.ValueKind == JsonValueKind.False))
                {
                    return prop.GetBoolean();
                }
            }
            catch { }

            return true;
        }

        internal void LoadExistingPendingState()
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
                        File.Exists(pending.InstallerPath))
                    {
                        if (VerifyFileSha256(pending.InstallerPath, pending.Sha256) &&
                            VerifyInstallerSignature(pending.InstallerPath))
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
                        else
                        {
                            CleanupStaleUpdates(pending.InstallerPath, updatesDir);
                        }
                    }
                }
            }
            catch { }
        }

        public void StartBackgroundChecks()
        {
            var token = _cts.Token;
            _ = Task.Run(async () =>
            {
                try
                {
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
            }, token);
        }

        public async Task<UpdateStatusSnapshot> CheckAndDownloadAsync(bool manual, CancellationToken cancellationToken = default)
        {
            if (_disposed) return CurrentStatus;

            if (!manual && !_autoUpdateEnabled)
            {
                return CurrentStatus;
            }

            if (!await _checkGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            {
                return CurrentStatus;
            }

            string tempPath = null;
            bool movedToFinal = false;

            try
            {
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
                    cancellationToken).ConfigureAwait(false);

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
                    VerifyFileSha256(_pending.InstallerPath, manifest.Sha256) &&
                    VerifyInstallerSignature(_pending.InstallerPath))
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
                    cancellationToken).ConfigureAwait(false);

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

                if (!VerifyInstallerSignature(tempPath))
                {
                    TryDeleteFile(tempPath);
                    PublishStatus(new UpdateStatusSnapshot
                    {
                        Stage = UpdateStage.Failed,
                        CurrentVersion = currentVerText,
                        AvailableVersion = remoteVerText,
                        Message = "Update signature verification failed — download discarded.",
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
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                ResetStageToRestingState();
                return CurrentStatus;
            }
            catch (Exception ex)
            {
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
                _checkGate.Release();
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
                !VerifyFileSha256(validPending.InstallerPath, validPending.Sha256) ||
                !VerifyInstallerSignature(validPending.InstallerPath))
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

                if (!VerifyInstallerSignature(_pending.InstallerPath))
                {
                    CleanupStaleUpdates(_pending.InstallerPath, GetEffectiveUpdatesDirectory());
                    _pending = null;
                    errorMessage = "Downloaded installer failed signature verification. Please check for updates again.";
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

        private bool VerifyInstallerSignature(string filePath)
        {
            return SignatureVerifyOverride != null
                ? SignatureVerifyOverride(filePath)
                : VerifyAuthenticodeSignature(filePath);
        }

        private const uint WtdUiNone = 2;
        private const uint WtdRevokeWholeChain = 1;
        private const uint WtdChoiceFile = 1;
        private const uint WtdStateActionVerify = 1;
        private const uint WtdStateActionClose = 2;
        private const uint WtdRevocationCheckChainExcludeRoot = 0x00000080;
        private static readonly IntPtr InvalidHandleValue = new IntPtr(-1);
        private static readonly Guid WinTrustActionGenericVerifyV2 = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WINTRUST_FILE_INFO
        {
            public uint cbStruct;
            public IntPtr pcwszFilePath;
            public IntPtr hFile;
            public IntPtr pgKnownSubject;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WINTRUST_DATA
        {
            public uint cbStruct;
            public IntPtr pPolicyCallbackData;
            public IntPtr pSIPClientData;
            public uint dwUIChoice;
            public uint fdwRevocationChecks;
            public uint dwUnionChoice;
            public IntPtr pFile;
            public uint dwStateAction;
            public IntPtr hWVTStateData;
            public IntPtr pwszURLReference;
            public uint dwProvFlags;
            public uint dwUIContext;
            public IntPtr pSignatureSettings;
        }

        [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false, CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint WinVerifyTrust(
            IntPtr hwnd,
            [MarshalAs(UnmanagedType.LPStruct)] Guid pgActionID,
            ref WINTRUST_DATA pWVTData);

        /// <summary>
        /// Verifies the Windows Authenticode signature via WinVerifyTrust (WINTRUST_ACTION_GENERIC_VERIFY_V2)
        /// and validates the signer certificate identity against AppUpdatePolicy.
        /// Fails closed on non-Windows platforms or any verification error.
        /// </summary>
        internal static bool VerifyAuthenticodeSignature(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath) || !OperatingSystem.IsWindows())
            {
                return false;
            }

            IntPtr filePathPtr = IntPtr.Zero;
            IntPtr fileInfoPtr = IntPtr.Zero;
            bool verifyCalled = false;
            var wvtData = new WINTRUST_DATA();

            try
            {
                filePathPtr = Marshal.StringToCoTaskMemUni(filePath);
                var fileInfo = new WINTRUST_FILE_INFO
                {
                    cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(),
                    pcwszFilePath = filePathPtr,
                    hFile = IntPtr.Zero,
                    pgKnownSubject = IntPtr.Zero
                };

                fileInfoPtr = Marshal.AllocCoTaskMem(Marshal.SizeOf<WINTRUST_FILE_INFO>());
                Marshal.StructureToPtr(fileInfo, fileInfoPtr, fDeleteOld: false);

                wvtData = new WINTRUST_DATA
                {
                    cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
                    pPolicyCallbackData = IntPtr.Zero,
                    pSIPClientData = IntPtr.Zero,
                    dwUIChoice = WtdUiNone,
                    fdwRevocationChecks = WtdRevokeWholeChain,
                    dwUnionChoice = WtdChoiceFile,
                    pFile = fileInfoPtr,
                    dwStateAction = WtdStateActionVerify,
                    hWVTStateData = IntPtr.Zero,
                    pwszURLReference = IntPtr.Zero,
                    dwProvFlags = WtdRevocationCheckChainExcludeRoot,
                    dwUIContext = 0,
                    pSignatureSettings = IntPtr.Zero
                };

                uint status = WinVerifyTrust(InvalidHandleValue, WinTrustActionGenericVerifyV2, ref wvtData);
                verifyCalled = true;
                if (status != 0)
                {
                    return false;
                }

                using var baseCert = X509Certificate.CreateFromSignedFile(filePath);
                using var cert = new X509Certificate2(baseCert);
                return AppUpdatePolicy.IsTrustedSignerCertificate(cert.Subject, cert.Thumbprint);
            }
            catch
            {
                return false;
            }
            finally
            {
                if (verifyCalled)
                {
                    try
                    {
                        wvtData.dwStateAction = WtdStateActionClose;
                        _ = WinVerifyTrust(InvalidHandleValue, WinTrustActionGenericVerifyV2, ref wvtData);
                    }
                    catch { }
                }

                if (fileInfoPtr != IntPtr.Zero)
                {
                    Marshal.FreeCoTaskMem(fileInfoPtr);
                }

                if (filePathPtr != IntPtr.Zero)
                {
                    Marshal.FreeCoTaskMem(filePathPtr);
                }
            }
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
                return JsonSerializer.Deserialize<PendingUpdateState>(json);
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
                File.WriteAllText(tmp, JsonSerializer.Serialize(state));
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

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _cts.Cancel(); } catch { }
            try { _cts.Dispose(); } catch { }
            try { _checkGate.Dispose(); } catch { }
        }
    }
}
