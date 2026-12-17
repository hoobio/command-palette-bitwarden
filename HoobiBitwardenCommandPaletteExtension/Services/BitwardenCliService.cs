using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using HoobiBitwardenCommandPaletteExtension.Models;

namespace HoobiBitwardenCommandPaletteExtension.Services;

internal enum VaultStatus { Unlocked, Locked, Unauthenticated, CliNotFound }

#pragma warning disable CA1001 // singleton-lifetime; timer disposed when lock fires
internal sealed partial class BitwardenCliService
{
  private readonly BitwardenSettingsManager? _settings;
  private readonly CliProcessFactory _processFactory;
  private volatile ProtectedSecret? _sessionKey;
  private readonly System.Collections.Concurrent.ConcurrentDictionary<int, (ICliProcess Process, string Args)> _runningProcesses = new();
  // Held until the detached `bw sync` exits: overlapping syncs interleave data.json writes, and killing one mid-flush half-writes it.
  private readonly SemaphoreSlim _syncGate = new(1, 1);
  private ICliProcess? _pendingDeviceVerificationProcess;
  private CancellationTokenSource? _pendingDeviceVerificationCts;
  private Task<(string Content, bool Detected)>? _pendingStdoutTask;
  private Task<(string Content, bool Detected)>? _pendingStderrTask;

#pragma warning disable CA1859 // delegate CliProcessFactory requires ICliProcess return type
  private static ICliProcess DefaultProcessFactory(ProcessStartInfo psi) =>
    new RealCliProcess(Process.Start(psi)!);
#pragma warning restore CA1859

  private List<BitwardenItem> _cache = [];
  private readonly Lock _cacheLock = new();
  private string? _lastRegexQuery;
  private Regex? _lastRegex;
  private bool _cacheLoaded;
  private int _sessionGeneration;
  private DateTime _lastRefresh;
  private DataFileStamp? _refreshedDataStamp;
  private DateTime _refreshedDataAt;
  private int _refreshing;
  private int _refreshPending;
  private readonly Lock _statusLock = new();
  private Task<VaultStatus>? _statusCheckInFlight;
  private TimeSpan RefreshInterval
  {
    get
    {
      var minutes = int.TryParse(_settings?.BackgroundRefresh.Value, out var m) ? m : 5;
      return minutes > 0 ? TimeSpan.FromMinutes(minutes) : Timeout.InfiniteTimeSpan;
    }
  }

  public DateTime LastRefresh { get => _lastRefresh; internal set => _lastRefresh = value; }

  private VaultStatus? _lastStatus;
  private Dictionary<string, string> _folders = [];
  private Dictionary<string, string> _organizations = [];
  private Dictionary<string, string> _collections = [];

  private Timer? _autoLockTimer;
  private TimeSpan _autoLockTimeout;

  public bool IsUnlocked => _sessionKey != null;

  internal bool HasRestorableSession =>
    !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("BW_SESSION"))
    || (_settings?.RememberSession.Value == true && !string.IsNullOrEmpty(SessionStore.Load()));

  public bool IsCacheLoaded => _cacheLoaded;

  public bool IsRefreshing => Volatile.Read(ref _refreshing) != 0;

  internal int CacheCount { get { lock (_cacheLock) return _cache.Count; } }

  public VaultStatus? LastStatus => _lastStatus;

  internal static string? ServerUrl { get; private set; }
  internal static string? IconsUrl { get; private set; }

  // Null ServerUrl means cloud only once resolved; guessing cloud sends self-hosted hostnames to icons.bitwarden.net (issue #194).
  internal static bool ServerUrlResolved { get; private set; }

  internal static void ResetStaticState()
  {
    ServerUrl = null;
    IconsUrl = null;
    ServerUrlResolved = false;
  }

  // The override wins even if broken and is stored apart from the auto-installed path so an install never overwrites it (issue #178).
  internal static string ResolveCliExecutable(string? pathOverride, string? autoInstalledPath = null)
  {
    var explicitPath = NormalizeCliPath(pathOverride);
    if (explicitPath != null)
      return explicitPath;

    var auto = NormalizeCliPath(autoInstalledPath);
    if (auto != null && File.Exists(auto))
      return auto;

    return "bw";
  }

  private static string? NormalizeCliPath(string? path)
  {
    if (string.IsNullOrWhiteSpace(path))
      return null;

    var trimmed = path.Trim();
    var name = Path.GetFileName(trimmed);
    if (name.Equals("bw", StringComparison.OrdinalIgnoreCase)
        || name.Equals("bw.exe", StringComparison.OrdinalIgnoreCase))
      return trimmed;

    return Path.Combine(trimmed, "bw");
  }

  internal static string? ResolveDataDirectory(string? cliPathOverride, bool usePortableDir, string? dataDirOverride)
  {
    if (!string.IsNullOrWhiteSpace(dataDirOverride))
      return dataDirOverride.Trim();

    if (usePortableDir && !string.IsNullOrWhiteSpace(cliPathOverride))
    {
      var trimmed = cliPathOverride.Trim();
      var name = Path.GetFileName(trimmed);
      if (name.Equals("bw", StringComparison.OrdinalIgnoreCase)
          || name.Equals("bw.exe", StringComparison.OrdinalIgnoreCase))
        return Path.GetDirectoryName(trimmed);
      return trimmed;
    }

    return null;
  }

  internal string CliExecutable => ResolveCliExecutable(
    _settings?.EffectiveCliDirectoryOverride,
    _settings?.AutoInstalledCliPath);

  internal string? DataDirectory => ResolveDataDirectory(
    _settings?.EffectiveCliDirectoryOverride,
    _settings?.UsePortableDataDirectory.Value ?? false,
    _settings?.EffectiveCliDataDirectoryOverride);

  internal string? DataFileOverride { get; set; }

  private string DataFile => DataFileOverride ?? HubProtocol.CliDataFile(DataDirectory);

  internal string? DataFileFolder => Path.GetDirectoryName(DataFile);

  internal ServerConfig? ReadServerUrls()
  {
    try
    {
      return HubProtocol.ReadServerUrls(DataFile);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Text.Json.JsonException)
    {
      DebugLogService.Log("Status", $"CLI data file unreadable: {ex.GetType().Name}");
      return null;
    }
  }

  private sealed record DataFileStamp(DateTime WriteTimeUtc, long Length);

  // FAT32 keeps write times to 2 seconds, so an unchanged stamp is trusted only for a bounded time.
  internal TimeSpan UnchangedDataMaxAge { get; set; } = TimeSpan.FromMinutes(30);

  private DataFileStamp? ReadDataFileStamp()
  {
    try
    {
      var info = new FileInfo(DataFile);
      return info.Exists ? new DataFileStamp(info.LastWriteTimeUtc, info.Length) : null;
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
    {
      return null;
    }
  }

  private void ReplaceSessionKey(string? sessionKey)
  {
    Interlocked.Exchange(ref _sessionKey, ProtectedSecret.From(sessionKey))?.Dispose();
    UpdateLiveSync();
  }

  private string? RevealSessionKey()
  {
    while (_sessionKey is { } session)
    {
      try { return session.Reveal(); }
      catch (ObjectDisposedException) when (!ReferenceEquals(session, _sessionKey)) { }
    }
    return null;
  }

  private void ApplyEnvironment(ProcessStartInfo psi)
  {
    if (RevealSessionKey() is { } sessionKey)
      psi.Environment["BW_SESSION"] = sessionKey;

    var dataDir = DataDirectory;
    if (dataDir != null)
      psi.Environment["BITWARDENCLI_APPDATA_DIR"] = dataDir;
  }

  internal int OrganizationCount { get { lock (_cacheLock) return _organizations.Count; } }

  public event Action? CacheUpdated;
  public event Action? StatusChanged;
  public event Action? WarmupCompleted;
  public event Action? AutoLocking;
  public event Action? AutoLocked;
  public event Action? CliConfigChanged;
  private readonly Lock _configChangeLock = new();
  private string _lastCliExecutable;
  private string? _lastDataDirectory;
  private bool _lastRememberSession;
  private bool _lastUseApiKey;
  private string? _cliVersion;
  private volatile CliProbeKey? _cliProbe;

  internal sealed record CliProbeKey(string Path, DateTime WriteTimeUtc)
  {
    public static CliProbeKey? For(string executable)
    {
      try
      {
        var withExe = System.IO.Path.HasExtension(executable) ? executable : executable + ".exe";
        var dirs = System.IO.Path.IsPathRooted(executable)
          ? [""]
          : (Environment.GetEnvironmentVariable("PATH") ?? "").Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var dir in dirs)
        {
          foreach (var name in new[] { executable, withExe })
          {
            var candidate = System.IO.Path.Combine(dir, name);
            if (File.Exists(candidate))
              return new CliProbeKey(candidate, File.GetLastWriteTimeUtc(candidate));
          }
        }
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
      return null;
    }
  }

  public BitwardenCliService(BitwardenSettingsManager? settings = null, CliProcessFactory? processFactory = null)
  {
    _settings = settings;
    _processFactory = processFactory ?? DefaultProcessFactory;
    _lastCliExecutable = CliExecutable;
    _lastDataDirectory = DataDirectory;
    _lastRememberSession = _settings?.RememberSession.Value ?? false;
    _lastUseApiKey = UseApiKey;
    ApplyAutoLockSetting();
    AccessTracker.ItemAccessed += ResetAutoLockTimer;
    if (_settings != null)
    {
      _settings.Settings.SettingsChanged += (_, _) => ApplyAutoLockSetting();
      _settings.Settings.SettingsChanged += (_, _) => CheckCliConfigChanged();
      _settings.Settings.SettingsChanged += (_, _) => CheckRememberSessionDisabled();
      _settings.Settings.SettingsChanged += (_, _) => CheckApiKeyModeChanged();
      _settings.Settings.SettingsChanged += (_, _) => UpdateLiveSync();
    }
  }

  private bool UseApiKey => _settings?.UseApiKeyAuthentication.Value ?? false;

  private void CheckApiKeyModeChanged()
  {
    var current = UseApiKey;
    if (current == _lastUseApiKey) return;
    _lastUseApiKey = current;
    DebugLogService.Log("Auth", $"API key authentication {(current ? "enabled" : "disabled")}, logging out to switch method");
    _ = LogoutAsync();
  }

  internal void LoadTestData(List<BitwardenItem> items, Dictionary<string, string> folders, Dictionary<string, string>? organizations = null, Dictionary<string, string>? collections = null)
  {
    lock (_cacheLock) { _cache = items; _folders = folders; _organizations = organizations ?? []; _collections = collections ?? []; _cacheLoaded = true; }
  }

  private void ApplyAutoLockSetting()
  {
    var minutes = int.TryParse(_settings?.AutoLockTimeout.Value, out var m) ? m : 0;
    _autoLockTimeout = minutes > 0 ? TimeSpan.FromMinutes(minutes) : Timeout.InfiniteTimeSpan;
    ResetAutoLockTimer();
  }

  private void CheckCliConfigChanged()
  {
    lock (_configChangeLock)
    {
      var newExe = CliExecutable;
      var newData = DataDirectory;
      if (newExe == _lastCliExecutable && newData == _lastDataDirectory) return;
      _lastCliExecutable = newExe;
      _lastDataDirectory = newData;
    }
    ResetForCliConfigChange();
  }

  public void ApplyInstalledCli(string path)
  {
    _settings?.PersistCliPath(path);
    CheckCliConfigChanged();
  }

  private void CheckRememberSessionDisabled()
  {
    var current = _settings?.RememberSession.Value ?? false;
    if (_lastRememberSession && !current)
    {
      _lastRememberSession = false;
      _ = LockAsync();
    }
    else if (!_lastRememberSession && current)
    {
      _lastRememberSession = true;
      // Unlock only saves the key when RememberSession was already on, so persist the active key now.
      var key = RevealSessionKey();
      if (!string.IsNullOrEmpty(key))
      {
        SessionStore.Save(key);
        DebugLogService.Log("Session", "RememberSession enabled with active session; persisted credential");
      }
    }
    else
    {
      _lastRememberSession = current;
    }
  }

  private void ResetForCliConfigChange()
  {
    DebugLogService.Log("Config", "CLI config changed, resetting all state");
    DisposeDeviceVerificationProcess();
    KillAllRunning();
    ReplaceSessionKey(null);
    WriteStatus(null);
    _cliProbe = null;
    // Drop the in-flight check so the next status call does not coalesce onto one run against the old CLI path.
    lock (_statusLock) { _statusCheckInFlight = null; }
    ResetStaticState();
    InvalidateCache();
    SessionStore.Clear();
    _autoLockTimer?.Dispose();
    _autoLockTimer = null;
    CliConfigChanged?.Invoke();
  }

  public void ResetAutoLockTimer()
  {
    if (_autoLockTimeout == Timeout.InfiniteTimeSpan || !IsUnlocked)
    {
      _autoLockTimer?.Dispose();
      _autoLockTimer = null;
      return;
    }
    if (_autoLockTimer == null)
      _autoLockTimer = new Timer(OnAutoLockTick, null, _autoLockTimeout, Timeout.InfiniteTimeSpan);
    else
      _autoLockTimer.Change(_autoLockTimeout, Timeout.InfiniteTimeSpan);
  }

  private void OnAutoLockTick(object? _)
  {
    DebugLogService.Log("AutoLock", "Auto-lock timer fired");
    _ = Task.Run(async () =>
    {
      try
      {
        AutoLocking?.Invoke();
        await LockAsync();
      }
      catch (Exception ex)
      {
        DebugLogService.Log("AutoLock", $"Auto-lock exception: {ex.GetType().Name}: {ex.Message}");
      }
      finally
      {
        AutoLocked?.Invoke();
      }
    });
  }

  public void SetSession(string sessionKey) => ReplaceSessionKey(sessionKey);

  public void ClearSession()
  {
    ReplaceSessionKey(null);
    WriteStatus(null);
    InvalidateCache();
  }

  private void InvalidateCache()
  {
    lock (_cacheLock)
    {
      foreach (var item in _cache)
        item.DisposeSecrets();
      _cache = [];
      _cacheLoaded = false;
      _refreshedDataStamp = null;
      _sessionGeneration++;
    }
  }

  public Task<VaultStatus> GetVaultStatusAsync()
  {
    lock (_statusLock)
    {
      // Handing back a completed or faulted task served a stale "CliNotFound" forever after a CLI install.
      if (_statusCheckInFlight is { IsCompleted: false })
      {
        DebugLogService.Log("Status", "GetVaultStatusAsync coalesced with in-flight check");
        return _statusCheckInFlight;
      }

      DebugLogService.Log("Status", $"GetVaultStatusAsync starting fresh check (exe: {CliExecutable})");
      _statusCheckInFlight = GetVaultStatusCoreAsync();
      return _statusCheckInFlight;
    }
  }

  // Completion must not null _statusCheckInFlight: a finishing check would clobber a newer one started after a CLI-config reset.
  private async Task<VaultStatus> GetVaultStatusCoreAsync()
  {
    DebugLogService.Log("Status", "GetVaultStatusAsync started");
    var own = _sessionKey;
    if (!await IsCliAvailableAsync())
    {
      DebugLogService.Log("Status", $"CLI not available (exe: {CliExecutable})");
      ClearSessionKey(own);
      return SetStatusIfKeyAgrees(VaultStatus.CliNotFound);
    }
    DebugLogService.Log("Status", $"CLI available (exe: {CliExecutable}), version: {_cliVersion ?? "unknown"}");

    if (HasNewerSessionKey(own))
      return VaultStatus.Unlocked;

    if (own != null && ReferenceEquals(_sessionKey, own))
    {
      DebugLogService.Log("Status", "In-memory session key present, verifying...");
      if (await VerifySessionAsync())
        return SetStatusIfKeyAgrees(VaultStatus.Unlocked);
      DebugLogService.Log("Status", "In-memory session verification failed");
      if (HasNewerSessionKey(own))
        return VaultStatus.Unlocked;
    }

    var envSession = Environment.GetEnvironmentVariable("BW_SESSION");
    if (!string.IsNullOrWhiteSpace(envSession))
    {
      DebugLogService.Log("Status", "BW_SESSION env var found, verifying...");
      if (!TryInstallSessionKey(envSession))
        return VaultStatus.Unlocked;
      if (await VerifySessionAsync())
        return SetStatusIfKeyAgrees(VaultStatus.Unlocked);
      DebugLogService.Log("Status", "BW_SESSION env var verification failed");
      if (HasNewerSessionKey(null))
        return VaultStatus.Unlocked;
    }

    if (_settings?.RememberSession.Value == true)
    {
      var stored = SessionStore.Load();
      if (!string.IsNullOrEmpty(stored))
      {
        DebugLogService.Log("Status", "Stored session found in Credential Manager, verifying...");
        if (!TryInstallSessionKey(stored))
          return VaultStatus.Unlocked;
        if (await VerifySessionAsync())
          return SetStatusIfKeyAgrees(VaultStatus.Unlocked);
        // Keep the credential: one sync failure can be transient; HandleInvalidSession clears it on confirmed errors.
        DebugLogService.Log("Status", "Stored session verification failed (preserving credential for retry)");
        if (HasNewerSessionKey(null))
          return VaultStatus.Unlocked;
      }
      else
      {
        DebugLogService.Log("Status", "RememberSession enabled but no stored session found");
      }
    }

    var fallback = await FetchStatusAsync();
    DebugLogService.Log("Status", $"Falling back to bw status: {fallback}");
    if (fallback == VaultStatus.Unauthenticated && UseApiKey && ApiKeyStore.Load() is { } apiKey)
    {
      DebugLogService.Log("Status", "Unauthenticated with a stored API key, logging in silently");
      if ((await LoginWithApiKeyAsync(apiKey.ClientId, apiKey.ClientSecret)).Success)
        fallback = VaultStatus.Locked;
    }
    return SetStatusIfKeyAgrees(fallback);
  }

  // The live key is the unlock truth (IsUnlocked); a check result that disagrees with it is stale, e.g. CliNotFound landing after a Windows Hello unlock.
  private VaultStatus SetStatusIfKeyAgrees(VaultStatus status)
  {
    lock (_statusLock)
    {
      if ((status == VaultStatus.Unlocked) != (_sessionKey != null))
      {
        DebugLogService.Log("Status", $"Status check result {status} disagrees with the live session key, kept {_lastStatus?.ToString() ?? "none"}");
        return _lastStatus ?? status;
      }
      _lastStatus = status;
    }
    ApplyStatus(status);
    return status;
  }

  private bool HasNewerSessionKey(ProtectedSecret? own) => _sessionKey is { } key && !ReferenceEquals(key, own);

  private bool TryInstallSessionKey(string sessionKey)
  {
    var secret = ProtectedSecret.From(sessionKey);
    if (Interlocked.CompareExchange(ref _sessionKey, secret, null) != null)
    {
      secret?.Dispose();
      return false;
    }
    UpdateLiveSync();
    return true;
  }

  private void WriteStatus(VaultStatus? status)
  {
    lock (_statusLock)
      _lastStatus = status;
  }

  private void AcceptSession(string sessionKey)
  {
    ReplaceSessionKey(sessionKey);
    SetStatus(VaultStatus.Unlocked);
    if (_settings?.RememberSession.Value == true)
      SessionStore.Save(sessionKey);
  }

  private VaultStatus SetStatus(VaultStatus status)
  {
    WriteStatus(status);
    ApplyStatus(status);
    return status;
  }

  private void ApplyStatus(VaultStatus status)
  {
    if (status == VaultStatus.Unlocked)
    {
      ResetAutoLockTimer();
      _ = Task.Run(FetchServerUrlAsync);
    }
    else
    {
      _autoLockTimer?.Dispose();
      _autoLockTimer = null;
    }
    UpdateLiveSync();
  }

  private int CliVersionTimeoutMs => _settings?.CliDetectionTimeoutMs ?? BitwardenSettingsManager.DefaultCliDetectionTimeoutSeconds * 1000;

  private async Task<bool> IsCliAvailableAsync()
  {
    var key = CliProbeKey.For(CliExecutable);
    if (key != null && key == _cliProbe)
      return true;
    _cliProbe = null;
    try
    {
      var psi = CliStartInfo("--version", redirectInput: false);
      psi.Environment["BW_NOINTERACTION"] = "true";
      psi.Environment["NO_COLOR"] = "1";
      using var process = _processFactory(psi);

      // A CancellationToken will not interrupt a blocking pipe read; the timeout kill closes the pipe and unblocks it.
      var readTask = process.StandardOutput.ReadLineAsync();
      using var timeout = new CancellationTokenSource();
      var finished = await Task.WhenAny(readTask, Task.Delay(CliVersionTimeoutMs, timeout.Token));
      await timeout.CancelAsync();
      if (finished != readTask)
      {
        DebugLogService.Log("Status", $"bw --version timed out after {CliVersionTimeoutMs / 1000}s (exe: {CliExecutable})");
        try { process.Kill(true); } catch { }
        return false;
      }

      var line = (await readTask)?.Trim();
      _cliVersion = line;
      try { process.Kill(true); } catch { }
      var available = !string.IsNullOrEmpty(line);
      if (available)
        _cliProbe = key;
      DebugLogService.Log("Status", $"bw --version => '{line ?? "(none)"}', available={available} (exe: {CliExecutable})");
      return available;
    }
    catch (Exception ex)
    {
      DebugLogService.Log("Status", $"IsCliAvailable failed: {ex.GetType().Name}: {ex.Message} (exe: {CliExecutable})");
      return false;
    }
  }

  private async Task<bool> VerifySessionAsync()
  {
    var verifying = _sessionKey;
    try
    {
      // `bw status` gates the session first: inferring a dead session from an empty list showed "No items found" on an apparently-unlocked vault.
      DebugLogService.Log("Verify", "Running bw status to gate session");
      var statusJson = await RunCliAsync("status");
      var status = JsonNode.Parse(statusJson)?["status"]?.GetValue<string>();
      if (!string.Equals(status, "unlocked", StringComparison.OrdinalIgnoreCase))
      {
        DebugLogService.Log("Verify", $"bw status reports '{status ?? "null"}', session not unlocked");
        ClearSessionKey(verifying);
        return false;
      }

      // status can still report "unlocked" for a key made stale by server-side key rotation, so confirm with sync plus a decrypting list.
      DebugLogService.Log("Verify", "Running bw sync");
      await RunCliAsync("sync", CliTimeoutMs, "Syncing complete.");
      DebugLogService.Log("Verify", "Running bw list folders to confirm decryption");
      await RunCliAsync("list folders");
      DebugLogService.Log("Verify", "Session verified successfully");
      return true;
    }
    catch (Exception ex)
    {
      DebugLogService.Log("Verify", $"Session verification exception: {ex.GetType().Name}: {ex.Message}");
    }
    ClearSessionKey(verifying);
    return false;
  }

  // An unlock can replace the key while verify runs; clearing only the verified key keeps the newer one.
  private void ClearSessionKey(ProtectedSecret? verified)
  {
    if (verified is null || Interlocked.CompareExchange(ref _sessionKey, null, verified) != verified)
      return;
    verified.Dispose();
    UpdateLiveSync();
  }

  private (bool LoggedIn, string? ServerUrl)? ReadDataFileLoginState()
  {
    try
    {
      if (HubProtocol.ReadLoginState(DataFile) is { } state)
        return state;
      DebugLogService.Log("Status", $"CLI data file state version is missing or below {HubProtocol.MinLoginStateVersion}");
      return null;
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Text.Json.JsonException)
    {
      DebugLogService.Log("Status", $"CLI data file unreadable: {ex.GetType().Name}");
      return null;
    }
  }

  private async Task<VaultStatus> FetchStatusAsync(VaultStatus onError = VaultStatus.Locked)
  {
    if (ReadDataFileLoginState() is { } state)
    {
      ServerUrl ??= state.ServerUrl;
      ServerUrlResolved = true;
      var fromFile = state.LoggedIn ? VaultStatus.Locked : VaultStatus.Unauthenticated;
      DebugLogService.Log("Status", $"CLI data file: loggedIn={state.LoggedIn}, server={SanitizeServerUrl(state.ServerUrl)} -> {fromFile}");
      return fromFile;
    }

    try
    {
      DebugLogService.Log("Status", "Running bw status");
      var output = await RunCliAsync("status");
      var json = JsonNode.Parse(output);
      var rawServerUrl = json?["serverUrl"]?.GetValue<string>()?.TrimEnd('/');
      ServerUrl ??= rawServerUrl;
      ServerUrlResolved = true;
      var status = json?["status"]?.GetValue<string>();
      var result = status == "unauthenticated" ? VaultStatus.Unauthenticated : VaultStatus.Locked;
      var safeServer = SanitizeServerUrl(rawServerUrl);
      DebugLogService.Log("Status", $"bw status: status='{status}', server={safeServer}, lastSync={json?["lastSync"]?.GetValue<string>()}");
      DebugLogService.Log("Status", $"Parsed status: '{status}' -> {result}");
      return result;
    }
    catch (Exception ex)
    {
      DebugLogService.Log("Status", $"FetchStatusAsync exception: {ex.GetType().Name}: {ex.Message}");
      return onError;
    }
  }

  public async Task<bool> TryRestoreSessionAsync()
  {
    if (_settings?.RememberSession.Value != true) return false;
    if (_lastStatus == VaultStatus.Unlocked && _sessionKey != null) return true;

    var stored = SessionStore.Load();
    if (string.IsNullOrEmpty(stored)) return false;

    DebugLogService.Log("Restore", "Attempting silent session restore from Credential Manager");
    ReplaceSessionKey(stored);
    if (!await VerifySessionAsync())
    {
      // Keep the credential: a transient verify failure must not burn it; HandleInvalidSession clears it on confirmed errors.
      DebugLogService.Log("Restore", "Stored session verification failed (preserving credential for retry)");
      return false;
    }

    // A concurrent HandleInvalidSession may have nulled _sessionKey during verify; without re-asserting it the cache refresh skips and the page sticks on "Retrieving items from vault...".
    ReplaceSessionKey(stored);
    SetStatus(VaultStatus.Unlocked);
    var refresh = RefreshCacheAsync();
    StatusChanged?.Invoke();
    try { await refresh; }
    catch (Exception ex) { DebugLogService.Log("Restore", $"RefreshCacheAsync after restore failed: {ex.GetType().Name}: {ex.Message}"); }
    return true;
  }

  public async Task<(bool Success, string? Error)> UnlockWithBiometricsAsync(Action<string>? onStatus = null)
  {
    DebugLogService.Log("Unlock", "UnlockWithBiometricsAsync started");
    try
    {
      var sessionKey = await DesktopIpcService.TryBiometricUnlockAsync(DataDirectory, onStatus);
      if (string.IsNullOrEmpty(sessionKey))
        return (false, "Biometric unlock was cancelled or unavailable");

      AcceptSession(sessionKey);
      DebugLogService.Log("Unlock", "Biometric unlock successful, session key obtained");
      BitwardenSettingsManager.RecordBiometricSuccess();
      return (true, null);
    }
    catch (Exception ex)
    {
      DebugLogService.Log("Unlock", $"UnlockWithBiometricsAsync exception: {ex.GetType().Name}: {ex.Message}");
      return (false, ex.Message);
    }
  }

  public Task<(bool Success, string? Error)> UnlockAsync(string masterPassword) => UnlockAsync(masterPassword, allowApiKeyRelogin: true);

  private async Task<(bool Success, string? Error)> UnlockAsync(string masterPassword, bool allowApiKeyRelogin)
  {
    DebugLogService.Log("Unlock", "UnlockAsync started");
    try
    {
      var psi = CliStartInfo("unlock --passwordenv BW_MP --raw");
      psi.Environment["BW_MP"] = masterPassword;
      psi.Environment["BW_NOINTERACTION"] = "true";

      using var process = _processFactory(psi);
      string stdout, stderr;
      try
      {
        process.StandardInput.Close();
        using var cts = new CancellationTokenSource(CliTimeoutMs);
        var stdoutTask = process.StandardOutput.ReadToEndAsync(cts.Token);
        var stderrTask = process.StandardError.ReadToEndAsync(cts.Token);
        stdout = await stdoutTask;
        stderr = await stderrTask;
      }
      finally
      {
        try { process.Kill(true); } catch { }
      }

      var key = stdout.Trim();
      if (!string.IsNullOrEmpty(key) && !key.Contains(' '))
      {
        AcceptSession(key);
        DebugLogService.Log("Unlock", "Unlock successful, session key obtained");
        return (true, null);
      }

      var error = stderr.Trim();
      DebugLogService.Log("Unlock", $"Unlock failed: {(string.IsNullOrEmpty(error) ? "(no stderr)" : error)}");

      if (error.Contains("not logged in", StringComparison.OrdinalIgnoreCase))
      {
        if (allowApiKeyRelogin && UseApiKey && ApiKeyStore.Load() is { } apiKey
            && (await LoginWithApiKeyAsync(apiKey.ClientId, apiKey.ClientSecret)).Success)
        {
          DebugLogService.Log("Unlock", "Not logged in, logged in again with stored API key, retrying unlock");
          return await UnlockAsync(masterPassword, allowApiKeyRelogin: false);
        }

        DebugLogService.Log("Unlock", "Not logged in detected, resetting to logged out");
        ResetToLoggedOut();
      }

      return (false, string.IsNullOrEmpty(error) ? "Unlock failed" : error);
    }
    catch (Exception ex)
    {
      DebugLogService.Log("Unlock", $"UnlockAsync exception: {ex.GetType().Name}: {ex.Message}");
      return (false, ex.Message);
    }
  }

  internal BitwardenSettingsManager? Settings => _settings;

  internal void NotifyStatusChanged() => StatusChanged?.Invoke();

  public async Task<(bool Success, string? Error)> VerifyWithBiometricsAsync(Action<string>? onStatus = null)
  {
    DebugLogService.Log("Reprompt", "Verifying via biometrics");
    try
    {
      var success = await DesktopIpcService.TryBiometricVerifyAsync(DataDirectory, onStatus);
      return success
        ? (true, null)
        : (false, "Biometric verification was cancelled or denied");
    }
    catch (Exception ex)
    {
      DebugLogService.Log("Reprompt", $"Biometric verify exception: {ex.GetType().Name}: {ex.Message}");
      return (false, ex.Message);
    }
  }

  public async Task<bool> VerifyMasterPasswordAsync(string password)
  {
    DebugLogService.Log("Reprompt", "Verifying master password for re-prompt");
    try
    {
      var psi = CliStartInfo("unlock --passwordenv BW_MP --raw");
      psi.Environment["BW_MP"] = password;
      psi.Environment["BW_NOINTERACTION"] = "true";

      using var process = _processFactory(psi);
      try
      {
        process.StandardInput.Close();
        using var cts = new CancellationTokenSource(CliTimeoutMs);
        var stdoutTask = process.StandardOutput.ReadToEndAsync(cts.Token);
        var stderrTask = process.StandardError.ReadToEndAsync(cts.Token);
        var stdout = await stdoutTask;
        _ = await stderrTask;

        var key = stdout.Trim();
        var valid = !string.IsNullOrEmpty(key) && !key.Contains(' ');
        DebugLogService.Log("Reprompt", $"Password verification: {(valid ? "success" : "failed")}");
        if (valid)
        {
          ReplaceSessionKey(key);
          if (_settings?.RememberSession.Value == true)
            SessionStore.Save(key);
        }
        return valid;
      }
      finally
      {
        try { process.Kill(true); } catch { }
      }
    }
    catch (Exception ex)
    {
      DebugLogService.Log("Reprompt", $"Password verification exception: {ex.GetType().Name}: {ex.Message}");
      return false;
    }
  }

  private void ResetToLoggedOut()
  {
    DebugLogService.Log("Auth", "ResetToLoggedOut: clearing session and cache");
    ReplaceSessionKey(null);
    SetStatus(VaultStatus.Unauthenticated);
    InvalidateCache();
    SessionStore.Clear();
    RepromptGrace.ClearGracePeriod();
    StatusChanged?.Invoke();
  }

  private async Task FetchServerUrlAsync()
  {
    if (ServerUrlResolved)
      return;

    try
    {
      var url = ReadDataFileLoginState() is { } state
        ? state.ServerUrl
        : JsonNode.Parse(await RunCliAsync("status"))?["serverUrl"]?.GetValue<string>()?.TrimEnd('/');
      if (!string.IsNullOrWhiteSpace(url))
        ServerUrl = url;
      ServerUrlResolved = true;

      // Items rendered before the server was known have generic icons; re-raise so the list rebuilds against the right host.
      StatusChanged?.Invoke();
    }
    catch (Exception ex)
    {
      DebugLogService.Log("Status", $"FetchServerUrlAsync failed: {ex.GetType().Name}: {ex.Message}");
    }
  }

  internal const int EmailTwoFactorMethod = 1;

  // Default method 0 (TOTP): self-hosted servers may default to email when --method is omitted and reject valid TOTP codes (issue #139).
  public async Task<(bool Success, string? Error, bool TwoFactorRequired, bool DeviceVerificationRequired)> LoginAsync(string email, string password, string? twoFactorCode = null, int? twoFactorMethod = 0)
  {
    DebugLogService.Log("Auth", "LoginAsync started");
    DisposeDeviceVerificationProcess();
    ICliProcess? process = null;
    CancellationTokenSource? cts = null;
    var pending = false;
    try
    {
      var sanitizedEmail = email.Replace("\"", "");
      var args = $"login \"{sanitizedEmail}\" --passwordenv BW_MP";
      // No --method on the first attempt except Email: the CLI only sends the email code when --method 1 is given (issues #139/#158/#157).
      if (!string.IsNullOrEmpty(twoFactorCode))
      {
        var sanitizedCode = twoFactorCode.Replace("\"", "");
        args += twoFactorMethod.HasValue
            ? $" --method {twoFactorMethod.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)} --code \"{sanitizedCode}\""
            : $" --code \"{sanitizedCode}\"";
      }
      else if (twoFactorMethod == EmailTwoFactorMethod)
      {
        args += $" --method {EmailTwoFactorMethod.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
      }
      args += " --raw";

      var psi = CliStartInfo(args);
      psi.Environment["BW_MP"] = password;

      process = _processFactory(psi);
      cts = new CancellationTokenSource(CliTimeoutMs);

      var allPrompts = new[] { "device verification", "Two-step" };
      var stdoutTask = ReadStreamWithPromptDetectionAsync(process.StandardOutput, allPrompts, cts.Token);
      var stderrTask = ReadStreamWithPromptDetectionAsync(process.StandardError, allPrompts, cts.Token);

      var completed = await Task.WhenAny(stdoutTask, stderrTask);
      var result = await completed;
      if (!result.Detected)
        result = await (completed == stdoutTask ? stderrTask : stdoutTask);

      if (result.Detected)
      {
        if (result.Content.Contains("device verification", StringComparison.OrdinalIgnoreCase))
        {
          _pendingDeviceVerificationProcess = process;
          _pendingDeviceVerificationCts = cts;
          _pendingStdoutTask = stdoutTask;
          _pendingStderrTask = stderrTask;
          pending = true;
          return (false, "New device verification required - enter OTP sent to your email", false, true);
        }
        return (false, "Two-factor authentication required - enter your 2FA code", true, false);
      }

      try { process.StandardInput.Close(); } catch { }
      await process.WaitForExitAsync(cts.Token);

      var stdout = (await stdoutTask).Content.Trim();
      var stderr = (await stderrTask).Content.Trim();
      var exitCode = process.ExitCode;

      if (exitCode == 0 && !string.IsNullOrEmpty(stdout) && !stdout.Contains(' '))
      {
        AcceptSession(stdout);
        return (true, null, false, false);
      }

      // vaultwarden before the #7225 fix 422s send-email-login (it requires a deviceIdentifier the bw CLI never sends), so no code is emailed.
      var combined = stdout + "\n" + stderr;
      if (twoFactorMethod == EmailTwoFactorMethod && string.IsNullOrEmpty(twoFactorCode)
          && combined.Contains("422", StringComparison.Ordinal)
          && combined.Contains("statusCode", StringComparison.OrdinalIgnoreCase))
      {
        DebugLogService.Log("Auth", "Email 2FA send rejected with 422 - server lacks the send-email-login fix (#157)");
        return (false,
            "Email 2FA isn't supported by this server yet (requires new Vaultwarden release #157).",
            false, false);
      }

      var needs2fa = stderr.Contains("Two-step", StringComparison.OrdinalIgnoreCase)
          || stderr.Contains("two-factor", StringComparison.OrdinalIgnoreCase);

      var error = stderr;
      DebugLogService.Log("Auth", $"Login failed (exit {exitCode}): {(string.IsNullOrEmpty(error) ? "(no stderr)" : error)}");
      return (false, string.IsNullOrEmpty(error) ? "Login failed" : error, needs2fa, false);
    }
    catch (Exception ex)
    {
      DisposeDeviceVerificationProcess();
      return (false, ex.Message, false, false);
    }
    finally
    {
      if (!pending)
      {
        try { process?.Kill(true); } catch { }
        process?.Dispose();
        cts?.Dispose();
      }
    }
  }

  // The API key cannot decrypt the vault, so the login ends Locked and any session key the CLI prints is ignored until `bw unlock`.
  public async Task<(bool Success, string? Error)> LoginWithApiKeyAsync(string clientId, string clientSecret)
  {
    DebugLogService.Log("Auth", "LoginWithApiKeyAsync started");
    DisposeDeviceVerificationProcess();
    try
    {
      var psi = CliStartInfo("login --apikey");
      psi.Environment["BW_CLIENTID"] = clientId;
      psi.Environment["BW_CLIENTSECRET"] = clientSecret;
      psi.Environment["BW_NOINTERACTION"] = "true";

      using var process = _processFactory(psi);
      string stderr;
      int exitCode;
      try
      {
        process.StandardInput.Close();
        using var cts = new CancellationTokenSource(CliTimeoutMs);
        var stdoutTask = process.StandardOutput.ReadToEndAsync(cts.Token);
        var stderrTask = process.StandardError.ReadToEndAsync(cts.Token);
        await stdoutTask;
        stderr = (await stderrTask).Trim();
        await process.WaitForExitAsync(cts.Token);
        exitCode = process.ExitCode;
      }
      finally
      {
        try { process.Kill(true); } catch { }
      }

      if (exitCode == 0 || stderr.Contains("already logged in", StringComparison.OrdinalIgnoreCase))
      {
        ApiKeyStore.Save(clientId, clientSecret);
        SetStatus(VaultStatus.Locked);
        StatusChanged?.Invoke();
        DebugLogService.Log("Auth", "API key login successful, vault locked");
        return (true, null);
      }

      DebugLogService.Log("Auth", $"API key login failed (exit {exitCode}): {(string.IsNullOrEmpty(stderr) ? "(no stderr)" : stderr)}");
      if (IsRejectedApiKeyError(stderr))
        ApiKeyStore.Clear();
      return (false, string.IsNullOrEmpty(stderr) ? "Login failed" : stderr);
    }
    catch (Exception ex)
    {
      DebugLogService.Log("Auth", $"LoginWithApiKeyAsync exception: {ex.GetType().Name}: {ex.Message}");
      return (false, ex.Message);
    }
  }

  internal static bool IsRejectedApiKeyError(string error) =>
    error.Contains("client_secret is incorrect", StringComparison.OrdinalIgnoreCase)
    || error.Contains("Invalid API Key", StringComparison.OrdinalIgnoreCase);

  public async Task<(bool Success, string? Error)> SubmitDeviceVerificationAsync(string otpCode)
  {
    var process = _pendingDeviceVerificationProcess;
    var oldCts = _pendingDeviceVerificationCts;
    var existingStdoutTask = _pendingStdoutTask;
    var existingStderrTask = _pendingStderrTask;
    _pendingDeviceVerificationProcess = null;
    _pendingDeviceVerificationCts = null;
    _pendingStdoutTask = null;
    _pendingStderrTask = null;

    if (process == null)
      return (false, "No pending device verification - please log in again");

    oldCts?.Dispose();
    using var cts = new CancellationTokenSource(CliTimeoutMs);

    try
    {
      await process.StandardInput.WriteLineAsync(otpCode.AsMemory(), cts.Token);
      process.StandardInput.Close();

      var stdoutRead = FinishRead(existingStdoutTask, process.StandardOutput.ReadToEndAsync, cts.Token);
      var stderrRead = FinishRead(existingStderrTask, process.StandardError.ReadToEndAsync, cts.Token);

      await Task.WhenAll(stdoutRead, stderrRead);
      await process.WaitForExitAsync(cts.Token);

      var stdout = (await stdoutRead).Trim();
      var stderr = (await stderrRead).Trim();

      if (process.ExitCode == 0 && !string.IsNullOrEmpty(stdout) && !stdout.Contains(' '))
      {
        AcceptSession(stdout);
        return (true, null);
      }

      return (false, string.IsNullOrEmpty(stderr) ? "Verification failed" : stderr);
    }
    catch (Exception ex)
    {
      return (false, ex.Message);
    }
    finally
    {
      try { process.Kill(); } catch { }
      process.Dispose();
    }
  }

  private static Task<string> FinishRead(Task<(string Content, bool Detected)>? existing, Func<CancellationToken, Task<string>> readRemainder, CancellationToken token)
  {
    if (existing == null)
      return Task.FromResult("");
    var alreadyCompleted = existing.IsCompleted;
    return existing.ContinueWith(
      // A reader that finished without detecting a prompt consumed the whole stream, so a new read returns empty.
      t => alreadyCompleted && t.Result.Detected ? readRemainder(token) : Task.FromResult(t.Result.Content),
      token, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default).Unwrap();
  }

  internal void DisposeDeviceVerificationProcess()
  {
    var process = _pendingDeviceVerificationProcess;
    var cts = _pendingDeviceVerificationCts;
    _pendingDeviceVerificationProcess = null;
    _pendingDeviceVerificationCts = null;
    _pendingStdoutTask = null;
    _pendingStderrTask = null;
    if (process != null)
    {
      try { process.Kill(); } catch { }
      process.Dispose();
    }
    cts?.Dispose();
  }

  public async Task LogoutAsync()
  {
    DebugLogService.Log("Auth", "LogoutAsync called");
    DisposeDeviceVerificationProcess();
    KillAllRunning();
    ReplaceSessionKey(null);
    SetStatus(VaultStatus.Locked);
    InvalidateCache();
    FaviconService.ClearMemCache();
    FaviconService.ClearDiskCache();
    SessionStore.Clear();
    ApiKeyStore.Clear();

    // A short timeout killed bw logout mid-write and left the account in data.json while the app showed signed out.
    var loggedOut = false;
    try { loggedOut = (await RunCliAsync("logout", CliTimeoutMs, "You have logged out.")).Contains("You have logged out.", StringComparison.OrdinalIgnoreCase); }
    catch (Exception ex) { DebugLogService.Log("Auth", $"ERROR: bw logout failed: {ex.GetType().Name}: {ex.Message}"); }

    var status = await FetchStatusAsync(loggedOut ? VaultStatus.Unauthenticated : VaultStatus.Locked);
    if (status != VaultStatus.Unauthenticated)
      DebugLogService.Log("Auth", $"ERROR: the CLI still holds the account after bw logout, status {status}");
    SetStatus(status);
    StatusChanged?.Invoke();
  }

  public async Task LockAsync(bool userInitiated = false)
  {
    // Auto-lock and user lock are both hard locks; RememberSession only governs restore at warmup, never after a lock.
    DebugLogService.Log("Lock", userInitiated ? "LockAsync (user-initiated)" : "LockAsync (auto-lock)");
    KillAllRunning(spareSync: true);
    ReplaceSessionKey(null);
    SetStatus(VaultStatus.Locked);
    InvalidateCache();
    FaviconService.ClearMemCache();
    SessionStore.Clear();
    RepromptGrace.ClearGracePeriod();
    StatusChanged?.Invoke();

    try { await RunCliAsync("lock", CliTimeoutMs, "Your vault is locked."); }
    catch (Exception ex) { DebugLogService.Log("Auth", $"bw lock failed (non-critical): {ex.GetType().Name}: {ex.Message}"); }
  }

  public async Task<string?> SetServerUrlAsync(ServerConfig config)
  {
    if (_lastStatus is VaultStatus.Locked or VaultStatus.Unlocked)
      await LogoutAsync();

    var error = await ConfigServerAsync(config);
    // LastStatus can say signed out while data.json still holds an account, e.g. after a failed bw logout.
    if (error?.Contains("Logout required", StringComparison.OrdinalIgnoreCase) != true)
      return error;

    DebugLogService.Log("Auth", "bw config server needs a logout, logging out and retrying");
    await LogoutAsync();
    return await ConfigServerAsync(config);
  }

  private async Task<string?> ConfigServerAsync(ServerConfig config)
  {
    DisposeDeviceVerificationProcess();
    KillAllRunning();
    static string Sanitize(string url) => url.Replace("\"", "");
    var args = "config server \"" + Sanitize(config.BaseUrl) + "\"";
    if (config.WebVaultUrl != null) args += " --web-vault \"" + Sanitize(config.WebVaultUrl) + "\"";
    if (config.ApiUrl != null) args += " --api \"" + Sanitize(config.ApiUrl) + "\"";
    if (config.IdentityUrl != null) args += " --identity \"" + Sanitize(config.IdentityUrl) + "\"";
    if (config.IconsUrl != null) args += " --icons \"" + Sanitize(config.IconsUrl) + "\"";
    if (config.NotificationsUrl != null) args += " --notifications \"" + Sanitize(config.NotificationsUrl) + "\"";
    if (config.EventsUrl != null) args += " --events \"" + Sanitize(config.EventsUrl) + "\"";
    if (config.KeyConnectorUrl != null) args += " --key-connector \"" + Sanitize(config.KeyConnectorUrl) + "\"";

    using var process = StartProcess(args);
    using var cts = new CancellationTokenSource(CliTimeoutMs);
    var stderrTask = process.StandardError.ReadToEndAsync(cts.Token);
    try
    {
      string? line;
      while ((line = await process.StandardOutput.ReadLineAsync(cts.Token)) != null)
      {
        if (line.Contains("Saved", StringComparison.OrdinalIgnoreCase))
        {
          try { process.Kill(true); } catch { }
          ServerUrl = config.BaseUrl.TrimEnd('/');
          IconsUrl = config.IconsUrl?.TrimEnd('/');
          ServerUrlResolved = true;
          SetStatus(VaultStatus.Unauthenticated);
          StatusChanged?.Invoke();
          return null;
        }
      }
    }
    catch (OperationCanceledException) { }
    try { process.Kill(true); } catch { }

    var stderr = (await stderrTask.WaitAsync(TimeSpan.FromSeconds(2))).Trim();
    return string.IsNullOrEmpty(stderr) ? "Failed to set server URL" : stderr;
  }

  public List<BitwardenItem> SearchCached(string? query = null, ForegroundContext? context = null, int maxContextItems = 0, (string Key, string Value)? extraFilter = null)
  {
    lock (_cacheLock)
    {
      var (filters, textQuery) = ParseSearchFilters(query);
      if (extraFilter is { } extra)
        filters.Add(extra);

      IEnumerable<BitwardenItem> results = _cache;

      foreach (var filter in filters)
        results = ApplyFilter(results, filter);

      if (string.IsNullOrWhiteSpace(textQuery))
      {
        var sorted = results
            .OrderByDescending(i => AccessTracker.IsLastCopied(i.Id) ? 1 : 0)
            .ThenByDescending(i => i.Favorite ? 1 : 0)
            .ThenByDescending(i => ContextBoost(i, context))
            .ThenByDescending(i => AccessTracker.GetLastAccess(i.Id))
            .ThenByDescending(i => i.RevisionDate)
            .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (maxContextItems > 0 && context != null)
        {
          var contextMatches = sorted.Where(i => ContextBoost(i, context) > 0).Take(maxContextItems).ToList();
          if (contextMatches.Count > 0)
          {
            var recentItem = sorted.FirstOrDefault(i => AccessTracker.IsLastCopied(i.Id));
            var pinnedIds = contextMatches.Select(i => i.Id).ToHashSet();
            if (recentItem != null)
              pinnedIds.Add(recentItem.Id);

            var hasOverflowContext = sorted.Any(i => ContextBoost(i, context) > 0 && !pinnedIds.Contains(i.Id));
            IEnumerable<BitwardenItem> remainder = sorted.Where(i => !pinnedIds.Contains(i.Id));
            if (hasOverflowContext)
            {
              remainder = remainder
                  .OrderByDescending(i => i.Favorite ? 1 : 0)
                  .ThenByDescending(i => AccessTracker.GetLastAccess(i.Id))
                  .ThenByDescending(i => i.RevisionDate)
                  .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase);
            }

            var contextWithoutRecent = recentItem != null
                ? contextMatches.Where(i => i.Id != recentItem.Id)
                : contextMatches;

            return recentItem != null
                ? [recentItem, .. contextWithoutRecent, .. remainder]
                : [.. contextMatches, .. remainder];
          }
        }

        return sorted;
      }

      if (_lastRegexQuery != textQuery)
      {
        _lastRegexQuery = textQuery;
        _lastRegex = new Regex(@"\b" + Regex.Escape(textQuery) + @"\b", RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);
      }
      var wordBoundaryRegex = _lastRegex!;
      return results
          .Where(i => Matches(i, textQuery))
          .OrderBy(i => Relevance(i, textQuery, wordBoundaryRegex))
          .ThenByDescending(i => AccessTracker.IsLastCopied(i.Id) ? 1 : 0)
          .ThenByDescending(i => i.Favorite ? 1 : 0)
          .ThenByDescending(i => ContextBoost(i, context))
          .ThenByDescending(i => AccessTracker.GetLastAccess(i.Id))
          .ThenByDescending(i => i.RevisionDate)
          .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
          .ToList();
    }
  }

  internal string? GetFolderName(string? folderId)
  {
    if (folderId == null) return null;
    lock (_cacheLock)
      return _folders.GetValueOrDefault(folderId);
  }

  internal BitwardenItem? GetCachedItem(string id)
  {
    lock (_cacheLock)
      return _cache.Find(i => string.Equals(i.Id, id, StringComparison.OrdinalIgnoreCase));
  }

  internal string? GetOrganizationName(string? organizationId)
  {
    if (organizationId == null) return null;
    lock (_cacheLock)
      return _organizations.GetValueOrDefault(organizationId);
  }

  internal List<string> GetCollectionNames(IReadOnlyList<string> collectionIds)
  {
    if (collectionIds.Count == 0) return [];
    lock (_cacheLock)
      return [.. collectionIds.Select(id => _collections.GetValueOrDefault(id)).OfType<string>().Order(StringComparer.OrdinalIgnoreCase)];
  }

  private static int ContextBoost(BitwardenItem item, ForegroundContext? context)
  {
    if (context == null)
      return 0;

    return ContextAwarenessService.ContextScore(context, item);
  }

  internal static (List<(string Key, string Value)> Filters, string? TextQuery) ParseSearchFilters(string? query)
  {
    var filters = new List<(string Key, string Value)>();
    if (string.IsNullOrWhiteSpace(query))
      return (filters, null);

    if (!query.Contains(':'))
      return (filters, query.Trim());

    var remaining = new System.Text.StringBuilder();
    foreach (var token in TokenizeRespectingQuotes(query))
    {
      var colonIdx = token.IndexOf(':');
      if (colonIdx > 0)
      {
        var key = token[..colonIdx].ToLowerInvariant();
        var value = colonIdx < token.Length - 1 ? token[(colonIdx + 1)..] : "";
        if (IsKnownFilter(key))
        {
          filters.Add((key, value));
          continue;
        }
        if (key == "has")
        {
          filters.Add(("has", value.ToLowerInvariant()));
          continue;
        }
      }

      if (remaining.Length > 0) remaining.Append(' ');
      remaining.Append(token);
    }

    var text = remaining.Length > 0 ? remaining.ToString() : null;
    return (filters, text);
  }

  internal static IEnumerable<string> TokenizeRespectingQuotes(string query)
  {
    var buffer = new System.Text.StringBuilder();
    var quoteChar = '\0';
    foreach (var c in query)
    {
      if (quoteChar != '\0')
      {
        if (c == quoteChar) quoteChar = '\0';
        else buffer.Append(c);
      }
      else if (c == '"' || c == '\'')
      {
        quoteChar = c;
      }
      else if (c == ' ')
      {
        if (buffer.Length > 0)
        {
          yield return buffer.ToString();
          buffer.Clear();
        }
      }
      else
      {
        buffer.Append(c);
      }
    }
    if (buffer.Length > 0)
      yield return buffer.ToString();
  }

  internal static bool IsKnownFilter(string key) => key is "folder" or "url" or "host" or "type" or "org" or "collection" or "is";

  internal IEnumerable<BitwardenItem> ApplyOrgFilter(IEnumerable<BitwardenItem> items, string value)
  {
    DebugLogService.Log("Filter", $"ApplyOrgFilter: value length={value.Length}, orgs cached={OrganizationCount}");
    var matches = 0;
    foreach (var i in items)
    {
      if (i.OrganizationId == null) continue;
      var name = GetOrganizationName(i.OrganizationId);
      var matched = (name != null && name.Contains(value, StringComparison.OrdinalIgnoreCase))
        || i.OrganizationId.Contains(value, StringComparison.OrdinalIgnoreCase);
      if (matched)
      {
        matches++;
        yield return i;
      }
    }
    DebugLogService.Log("Filter", $"ApplyOrgFilter: returned {matches} items");
  }

  internal IEnumerable<BitwardenItem> ApplyFilter(IEnumerable<BitwardenItem> items, (string Key, string Value) filter) => filter.Key switch
  {
    "folder" when filter.Value.Equals("none", StringComparison.OrdinalIgnoreCase) => items.Where(i => i.FolderId == null),
    "folder" => items.Where(i =>
    {
      if (i.FolderId != null && i.FolderId == filter.Value) return true;
      var name = GetFolderName(i.FolderId);
      return name != null && name.Contains(filter.Value, StringComparison.OrdinalIgnoreCase);
    }),
    "url" or "host" => items.Where(i =>
        i.Type == BitwardenItemType.Login && i.Uris.Any(u => u.Uri.Contains(filter.Value, StringComparison.OrdinalIgnoreCase))),
    "type" => items.Where(i => i.Type.ToString().Equals(filter.Value, StringComparison.OrdinalIgnoreCase)
        || ((int)i.Type).ToString(System.Globalization.CultureInfo.InvariantCulture) == filter.Value),
    "org" when filter.Value.Equals("none", StringComparison.OrdinalIgnoreCase) => items.Where(i => i.OrganizationId == null),
    "org" => ApplyOrgFilter(items, filter.Value),
    "collection" => items.Where(i => i.CollectionIds.Contains(filter.Value, StringComparer.OrdinalIgnoreCase)
        || GetCollectionNames(i.CollectionIds).Any(n => n.Contains(filter.Value, StringComparison.OrdinalIgnoreCase))),
    "has" => filter.Value switch
    {
      "totp" or "otp" or "2fa" or "mfa" => items.Where(i => i.HasTotp),
      "passkey" or "fido2" or "webauthn" or "passwordless" => items.Where(i => i.HasPasskey),
      "password" or "pw" => items.Where(i => i.Password != null),
      "url" or "uri" => items.Where(i => i.Uris.Count > 0),
      "notes" or "note" => items.Where(i => i.Notes != null),
      "folder" => items.Where(i => i.FolderId != null),
      "attachment" or "attachments" => items,
      _ => items,
    },
    "is" => filter.Value switch
    {
      "favorite" or "fav" => items.Where(i => i.Favorite),
      "weak" => items.Where(i => i.Type == BitwardenItemType.Login && i.HasWeakPassword),
      "old" or "stale" => items.Where(i => i.Type == BitwardenItemType.Login
          && i.Password != null
          && DateTime.UtcNow - (i.PasswordRevisionDate ?? i.RevisionDate) > TimeSpan.FromDays(365)),
      "insecure" or "http" => items.Where(i => i.Type == BitwardenItemType.Login
          && i.Uris.Any(u => u.Uri.StartsWith("http://", StringComparison.OrdinalIgnoreCase))),
      "watchtower" or "flagged" => items.Where(i => i.Type == BitwardenItemType.Login && (
          i.HasWeakPassword
          || (i.Password != null && DateTime.UtcNow - (i.PasswordRevisionDate ?? i.RevisionDate) > TimeSpan.FromDays(365))
          || i.Uris.Any(u => u.Uri.StartsWith("http://", StringComparison.OrdinalIgnoreCase)))),
      "protected" or "locked" or "reprompt" => items.Where(i => i.Reprompt == 1),
      _ => items,
    },
    _ => items,
  };

  internal static int Relevance(BitwardenItem item, string query, Regex wordBoundaryRegex)
  {
    if (item.Name.Equals(query, StringComparison.OrdinalIgnoreCase)) return 0;
    if (item.Name.StartsWith(query, StringComparison.OrdinalIgnoreCase)) return 1;
    if (wordBoundaryRegex.IsMatch(item.Name)) return 2;
    if (item.Name.Contains(query, StringComparison.OrdinalIgnoreCase)) return 3;
    return 4;
  }

  public async Task RefreshCacheAsync()
  {
    int generation;
    lock (_cacheLock) generation = _sessionGeneration;
    if (!IsUnlocked)
    {
      DebugLogService.Log("Cache", "RefreshCacheAsync skipped: vault not unlocked");
      return;
    }
    if (Interlocked.CompareExchange(ref _refreshing, 1, 0) != 0)
    {
      Interlocked.Exchange(ref _refreshPending, 1);
      DebugLogService.Log("Cache", "RefreshCacheAsync queued: already refreshing");
      return;
    }

    DebugLogService.Log("Cache", "RefreshCacheAsync started");
    var failed = false;
    var writeVersion = WriteVersion;
    var dataStamp = ReadDataFileStamp();
    Task<SecretBuffer>? itemsTask = null;
    try
    {
      var foldersTask = RunCliAsync("list folders");
      itemsTask = RunCliBufferAsync("list items");
      var organizationsTask = RunCliAsync("list organizations");
      var collectionsTask = RunCliAsync("list collections");
      await Task.WhenAll(foldersTask, itemsTask, organizationsTask, collectionsTask);

      var folders = ParseFolders(await foldersTask);
      var items = ParseItems((await itemsTask).Json);
      var organizations = ParseOrganizations(await organizationsTask);
      var collections = ParseIdNameMap(await collectionsTask, "ParseCollections");
      lock (_cacheLock)
      {
        if (generation != _sessionGeneration)
        {
          DebugLogService.Log("Cache", "RefreshCacheAsync dropped: vault locked or logged out during refresh");
          foreach (var item in items)
            item.DisposeSecrets();
          return;
        }
        if (writeVersion != WriteVersion)
        {
          DebugLogService.Log("Cache", "RefreshCacheAsync dropped: a write completed during refresh");
          foreach (var item in items)
            item.DisposeSecrets();
          Interlocked.Exchange(ref _refreshPending, 1);
          return;
        }
        DebugLogService.Log("Cache", $"Cache refreshed: {items.Count} items, {folders.Count} folders, {organizations.Count} organizations, {collections.Count} collections");
        _folders = folders;
        _organizations = organizations;
        _collections = collections;
        _cache = items;
        _cacheLoaded = true;
        _lastRefresh = DateTime.UtcNow;
        _refreshedDataStamp = dataStamp;
        _refreshedDataAt = _lastRefresh;
      }

      CacheUpdated?.Invoke();
    }
    catch (InvalidOperationException ex)
    {
      DebugLogService.Log("Cache", $"RefreshCacheAsync session expired: {ex.Message}");
      throw;
    }
    catch (Exception ex)
    {
      DebugLogService.Log("Cache", $"RefreshCacheAsync failed (keeping existing cache): {ex.GetType().Name}: {ex.Message}");
      failed = true;
    }
    finally
    {
      if (itemsTask is { IsCompletedSuccessfully: true })
        (await itemsTask).Dispose();
      Interlocked.Exchange(ref _refreshing, 0);
      if (Interlocked.Exchange(ref _refreshPending, 0) == 1 && IsUnlocked)
        await RefreshCacheAsync();
      else if (failed && !_cacheLoaded)
        StatusChanged?.Invoke();
    }
  }

  public async Task<bool> SyncVaultAsync()
  {
    DebugLogService.Log("Sync", "SyncVaultAsync started");
    var synced = (await RunCliAsync("sync", CliTimeoutMs, "Syncing complete.")).Contains("Syncing complete", StringComparison.OrdinalIgnoreCase);
    if (!synced)
      DebugLogService.Log("Sync", "SyncVaultAsync: bw sync did not report completion");
    if (!IsUnlocked)
    {
      DebugLogService.Log("Sync", "SyncVaultAsync: session lost during sync, skipping cache refresh");
      return false;
    }
    await RefreshCacheAsync();
    DebugLogService.Log("Sync", "SyncVaultAsync completed");
    return synced;
  }

  public void TriggerBackgroundRefreshIfStale()
  {
    var interval = RefreshInterval;
    if (interval == Timeout.InfiniteTimeSpan) return;
    if (_refreshing == 0 && DateTime.UtcNow - _lastRefresh > interval)
    {
      // `bw list` only reads data.json, so an unchanged file returns the cached data again.
      if (_refreshedDataStamp is { } recorded && DateTime.UtcNow - _refreshedDataAt < UnchangedDataMaxAge && ReadDataFileStamp() == recorded)
      {
        _lastRefresh = DateTime.UtcNow;
        DebugLogService.Log("Cache", "Background refresh skipped: CLI data file unchanged");
        return;
      }
      DebugLogService.Log("Cache", $"Background refresh triggered (stale for {(DateTime.UtcNow - _lastRefresh).TotalSeconds:F0}s)");
      _ = Task.Run(async () =>
      {
        try { await RefreshCacheAsync(); }
        catch (Exception ex) { DebugLogService.Log("Cache", $"Background refresh failed: {ex.GetType().Name}: {ex.Message}"); }
      });
    }
  }

  public Task WarmupTask { get; private set; } = Task.CompletedTask;

  public Task WarmCacheAsync()
  {
    // Run on the ThreadPool so the COM activation thread is not blocked.
    WarmupTask = Task.Run(RunWarmupAsync);
    _ = Task.Run(() => { try { LogEnvironmentInfo(); } catch (Exception ex) { DebugLogService.Log("Env", $"Environment info logging failed: {ex.GetType().Name}: {ex.Message}"); } });
    return WarmupTask;
  }

  private static void LogEnvironmentInfo()
  {
    var appVersion = Assembly.GetExecutingAssembly()
        .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>()
        ?.InformationalVersion?.Split('+')[0] ?? "unknown";
    var windowsVersion = Environment.OSVersion.Version.ToString();

    string powerToysVersion = "not found";
    try
    {
      var processes = Process.GetProcessesByName("PowerToys");
      try
      {
        var pt = processes.FirstOrDefault();
        if (pt?.MainModule is { } m)
          powerToysVersion = FileVersionInfo.GetVersionInfo(m.FileName).ProductVersion ?? "unknown";
      }
      finally
      {
        foreach (var p in processes)
          p.Dispose();
      }
    }
    catch (Exception) { }

    DebugLogService.Log("Env", $"Extension={appVersion}, Windows={windowsVersion}, PowerToys={powerToysVersion}");
  }

  private async Task RunWarmupAsync()
  {
    DebugLogService.Log("Warmup", "RunWarmupAsync started");

    if (_settings?.RememberSession.Value == true)
    {
      var stored = SessionStore.Load();
      if (!string.IsNullOrEmpty(stored))
      {
        DebugLogService.Log("Warmup", "Fast session restore: loading items with stored credential");
        ReplaceSessionKey(stored);
        _lastStatus = VaultStatus.Unlocked;
        try
        {
          await RefreshCacheAsync();
          if (IsCacheLoaded && CacheCount > 0)
          {
            SetStatus(VaultStatus.Unlocked);
            _ = Task.Run(async () =>
            {
              try { await RunCliAsync("sync", CliTimeoutMs, "Syncing complete."); DebugLogService.Log("Sync", "Background sync completed"); }
              catch (Exception ex) { DebugLogService.Log("Sync", $"Background sync failed: {ex.GetType().Name}: {ex.Message}"); }
            });
            DebugLogService.Log("Warmup", "RunWarmupAsync completed (fast path)");
            WarmupCompleted?.Invoke();
            return;
          }

          // A stale session can return an empty `list` with exit 0 ("No items found" on an unlocked-looking vault), so fall through to the status check.
          DebugLogService.Log("Warmup", $"Fast restore cache empty/unloaded (loaded={IsCacheLoaded}, count={CacheCount}); verifying authoritatively");
        }
        catch (InvalidOperationException)
        {
          // Do not clear the credential here: it races with TryRestoreSessionAsync, which may already be verifying the same one.
          DebugLogService.Log("Warmup", "Fast session restore failed (session expired), falling back to status check");
        }
      }
    }

    var status = await GetVaultStatusAsync();
    DebugLogService.Log("Warmup", $"Vault status: {status}");
    if (status == VaultStatus.Unlocked)
      await RefreshCacheAsync();
    DebugLogService.Log("Warmup", "RunWarmupAsync completed");
    WarmupCompleted?.Invoke();
  }



  internal static bool Matches(BitwardenItem item, string query)
  {
    if (item.Name.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
    var secretsHidden = item.Reprompt == 1 && !RepromptGrace.IsWithinGracePeriod(item.Id);
    if (!secretsHidden && item.Notes?.UseOrDefault(notes => notes.Contains(query, StringComparison.OrdinalIgnoreCase)) == true) return true;

    return item.Type switch
    {
      BitwardenItemType.Login =>
          (item.Username?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
          || item.Uris.Any(u => u.Uri.Contains(query, StringComparison.OrdinalIgnoreCase)),
      BitwardenItemType.Card =>
          (item.CardholderName?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
          || (item.CardBrand?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
          || (item.CardLast4?.Contains(query, StringComparison.Ordinal) ?? false),
      BitwardenItemType.Identity =>
          (item.IdentityFullName?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
          || (item.IdentityEmail?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
          || (item.IdentityUsername?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
          || (item.IdentityCompany?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false),
      BitwardenItemType.SshKey =>
          (item.SshFingerprint?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
          || (!secretsHidden && (item.SshHost?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)),
      _ => false,
    };
  }

  private ICliProcess StartProcess(string args, bool keepInput = false)
  {
    var psi = CliStartInfo(args);
    psi.Environment["BW_NOINTERACTION"] = "true";
    psi.Environment["NO_COLOR"] = "1";

    var process = _processFactory(psi);
    if (!keepInput)
      process.StandardInput.Close();
    _runningProcesses[process.Id] = (process, args);
    process.Exited += (_, _) => _runningProcesses.TryRemove(process.Id, out _);
    process.EnableRaisingEvents = true;
    return process;
  }

  private ProcessStartInfo CliStartInfo(string args, bool redirectInput = true)
  {
    var psi = new ProcessStartInfo(CliExecutable, args)
    {
      UseShellExecute = false,
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      RedirectStandardInput = redirectInput,
      CreateNoWindow = true,
      StandardOutputEncoding = System.Text.Encoding.UTF8,
      StandardErrorEncoding = System.Text.Encoding.UTF8,
    };
    ApplyEnvironment(psi);
    return psi;
  }

  private void KillAllRunning(bool spareSync = false)
  {
    foreach (var kvp in _runningProcesses)
    {
      if (spareSync && IsDataWrite(kvp.Value.Args))
        continue;
      try { kvp.Value.Process.Kill(true); } catch { }
      _runningProcesses.TryRemove(kvp.Key, out _);
    }
  }

  private static async Task<(string Content, bool Detected)> ReadStreamWithPromptDetectionAsync(System.IO.StreamReader reader, string[] prompts, CancellationToken token)
  {
    var sb = new System.Text.StringBuilder();
    var buffer = new char[256];
    while (true)
    {
      var count = await reader.ReadAsync(buffer.AsMemory(), token);
      if (count == 0) break;
      sb.Append(buffer, 0, count);
      var text = sb.ToString();
      foreach (var prompt in prompts)
      {
        if (text.Contains(prompt, StringComparison.OrdinalIgnoreCase))
          return (text, true);
      }
    }
    return (sb.ToString(), false);
  }

  private const int CliTimeoutMs = 30_000;

  internal const int CliReadBufferBytes = 16 * 1024;
  private const int CliReadChunkBytes = 4096;

  private async Task<string> RunCliAsync(string args, int timeoutMs = CliTimeoutMs, string? earlyExitText = null, string? stdin = null, bool verbOnlyLog = false)
  {
    using var output = await RunCliBufferAsync(args, timeoutMs, earlyExitText, stdin, verbOnlyLog);
    return output.Text ?? System.Text.Encoding.UTF8.GetString(output.Json.Span);
  }

  private async Task<SecretBuffer> RunCliBufferAsync(string args, int timeoutMs = CliTimeoutMs, string? earlyExitText = null, string? stdin = null, bool verbOnlyLog = false)
  {
    if (!IsDataWrite(args))
      return await RunCliUnsyncedAsync(args, timeoutMs, earlyExitText, null, stdin, verbOnlyLog);

    await _syncGate.WaitAsync();
    var released = 0;
    void ReleaseOnce()
    {
      if (Interlocked.Exchange(ref released, 1) == 0) _syncGate.Release();
    }

    try { return await RunCliUnsyncedAsync(args, timeoutMs, earlyExitText, ReleaseOnce, stdin, verbOnlyLog); }
    catch (Exception ex) when (ex is not TimeoutException || !IsItemWrite(args)) { ReleaseOnce(); throw; }
  }

  private async Task<SecretBuffer> RunCliUnsyncedAsync(string args, int timeoutMs, string? earlyExitText, Action? onProcessEnd, string? stdin = null, bool verbOnlyLog = false)
  {
    var logged = verbOnlyLog ? args.Split(' ')[0] : args;
    DebugLogService.Log("CLI", $"RunCliAsync: bw {logged}");
    var sw = System.Diagnostics.Stopwatch.StartNew();
    using var lease = NewCliLease(args, timeoutMs, onProcessEnd, stdin != null, logged);
    var buffer = GC.AllocateUninitializedArray<byte>(CliReadBufferBytes, pinned: true);
    var owned = true;
    try
    {
      if (stdin != null)
      {
        await lease.Process.StandardInput.WriteAsync(stdin.AsMemory(), lease.Token);
        lease.Process.StandardInput.Close();
      }

      var stdout = lease.Process.StandardOutput.BaseStream;
      // Node pkg does not flush stdout, so ReadLineAsync blocks until bw exits (~3s); chunked ReadAsync with brace tracking instead.
      int length = 0;
      int depth = 0;
      int jsonStartIdx = -1;
      bool inJsonString = false;
      bool jsonEscape = false;

      while (true)
      {
        if (buffer.Length - length < CliReadChunkBytes)
          buffer = GrowZeroingOld(buffer, length);
        var n = await stdout.ReadAsync(buffer.AsMemory(length, CliReadChunkBytes), lease.Token);
        if (n <= 0) break;

        var end = length + n;
        for (int i = length; i < end; i++)
        {
          byte c = buffer[i];
          if (c == '\n' || c == '\r')
            continue;

          buffer[length++] = c;

          if (jsonStartIdx >= 0)
          {
            if (jsonEscape) { jsonEscape = false; continue; }
            if (c == '\\' && inJsonString) { jsonEscape = true; continue; }
            if (c == '"') { inJsonString = !inJsonString; continue; }
            if (inJsonString) continue;

            if (c == '{' || c == '[') depth++;
            else if (c == '}' || c == ']')
            {
              depth--;
              if (depth == 0)
              {
                DebugLogService.Log("CLI", $"RunCliAsync: bw {logged} JSON early-exit ({sw.ElapsedMilliseconds}ms), detaching for graceful drain");
                lease.Detach();
                owned = false;
                return new SecretBuffer(buffer, jsonStartIdx, length - jsonStartIdx);
              }
            }
          }
          else if (c == '{' || c == '[')
          {
            jsonStartIdx = length - 1;
            depth = 1;
          }
        }

        if (earlyExitText != null)
        {
          var text = System.Text.Encoding.UTF8.GetString(buffer, 0, length);
          if (text.Contains(earlyExitText, StringComparison.OrdinalIgnoreCase))
          {
            DebugLogService.Log("CLI", $"RunCliAsync: bw {logged} text early-exit ({sw.ElapsedMilliseconds}ms), detaching for graceful drain");
            lease.Detach();
            return new SecretBuffer(text.Trim());
          }
        }
      }

      if (jsonStartIdx >= 0)
      {
        DebugLogService.Log("CLI", $"RunCliAsync: bw {logged} JSON EOF-exit ({sw.ElapsedMilliseconds}ms)");
        var jsonEnd = length;
        while (jsonEnd > jsonStartIdx && buffer[jsonEnd - 1] is 0x20 or 0x09 or 0x0B or 0x0C)
          jsonEnd--;
        owned = false;
        return new SecretBuffer(buffer, jsonStartIdx, jsonEnd - jsonStartIdx);
      }

      var stderr = (await lease.StderrTask).Trim();
      var fallbackStr = System.Text.Encoding.UTF8.GetString(buffer, 0, length).Trim();
      var errorText = !string.IsNullOrEmpty(stderr) ? stderr : fallbackStr;
      if (IsSessionInvalidError(errorText))
      {
        DebugLogService.Log("CLI", verbOnlyLog ? $"Session invalid detected in bw {logged}" : $"Session invalid detected in bw {args}: '{errorText}'");
        HandleInvalidSession();
        throw new InvalidOperationException("Session expired - vault is locked");
      }

      var syncError = args == "sync" && stderr.Length > 0 ? $", stderr: {stderr[..Math.Min(stderr.Length, 300)]}" : "";
      DebugLogService.Log("CLI", $"RunCliAsync completed: bw {logged} (fallback, {fallbackStr.Length} chars, {sw.ElapsedMilliseconds}ms{syncError})");
      return new SecretBuffer(verbOnlyLog ? errorText : fallbackStr);
    }
    catch (OperationCanceledException ex)
    {
      DebugLogService.Log("CLI", $"RunCliAsync TIMEOUT: bw {logged} after {timeoutMs / 1000}s");
      // ponytail: a hung bw write keeps _syncGate until it exits; add a long backstop if that is ever seen.
      if (IsItemWrite(args) || IsAttachmentDownload(args))
        lease.Detach(backstop: false);
      else
        try { lease.Process.Kill(); } catch { }
      throw new TimeoutException($"Bitwarden CLI timed out after {timeoutMs / 1000}s running: bw {args.Split(' ')[0]}", ex);
    }
    finally
    {
      if (owned)
        CryptographicOperations.ZeroMemory(buffer);
    }
  }

  private static byte[] GrowZeroingOld(byte[] buffer, int length)
  {
    var grown = GC.AllocateUninitializedArray<byte>(buffer.Length * 2, pinned: true);
    buffer.AsSpan(0, length).CopyTo(grown);
    CryptographicOperations.ZeroMemory(buffer);
    return grown;
  }

  private CliProcessLease NewCliLease(string args, int timeoutMs, Action? onProcessEnd, bool keepInput = false, string? logged = null) =>
      new(logged ?? args, StartProcess(args, keepInput), new CancellationTokenSource(timeoutMs), onProcessEnd);

  private sealed partial class CliProcessLease(string args, ICliProcess process, CancellationTokenSource cts, Action? onProcessEnd) : IDisposable
  {
    private bool _detached;
    public ICliProcess Process => process;
    public CancellationToken Token => cts.Token;
    public Task<string> StderrTask { get; } = process.StandardError.ReadToEndAsync(cts.Token);

    public void Detach(bool backstop = true)
    {
      _detached = true;
      DetachForBackgroundExit(args, process, StderrTask, cts, onProcessEnd, backstop);
    }

    public void Dispose()
    {
      if (_detached) return;
      try { process.Dispose(); } catch { }
      cts.Dispose();
      onProcessEnd?.Invoke();
    }
  }

  // Detach rather than kill on early exit: killing `bw sync` mid-flush half-writes data.json and a later `bw list` emits "Vault is locked."
  private const int DetachExitGraceMs = 30_000;
  private static void DetachForBackgroundExit(string args, ICliProcess process, Task<string> stderrTask, CancellationTokenSource cts, Action? onProcessEnd, bool backstop = true)
  {
    _ = Task.Run(async () =>
    {
      var sw = System.Diagnostics.Stopwatch.StartNew();
      try
      {
        using var killCts = new CancellationTokenSource(backstop ? TimeSpan.FromMilliseconds(DetachExitGraceMs) : Timeout.InfiniteTimeSpan);
        var stdoutDrain = process.StandardOutput.ReadToEndAsync();
#pragma warning disable VSTHRD003 // stderrTask was started by the caller; safe to await here as both run on the ThreadPool
        try { await Task.WhenAll(stdoutDrain, stderrTask).WaitAsync(killCts.Token).ConfigureAwait(false); }
        catch { /* one side may have been canceled if the outer timeout fired first */ }
#pragma warning restore VSTHRD003

        await process.WaitForExitAsync(killCts.Token).ConfigureAwait(false);
        DebugLogService.Log("CLI", $"Detached bw {args} exited naturally ({sw.ElapsedMilliseconds}ms post-detach)");
      }
      catch (Exception ex)
      {
        DebugLogService.Log("CLI", $"Detached bw {args} drain/wait failed after {sw.ElapsedMilliseconds}ms: {ex.GetType().Name}: {ex.Message}");
      }
      finally
      {
        try { if (backstop && !process.HasExited) { process.Kill(true); DebugLogService.Log("CLI", $"Detached bw {args} backstop-killed after {sw.ElapsedMilliseconds}ms"); } } catch { }
        try { process.Dispose(); } catch { }
        cts.Dispose();
        onProcessEnd?.Invoke();
      }
    });
  }

  internal static bool IsSessionInvalidError(string error) =>
      error.Contains("not logged in", StringComparison.OrdinalIgnoreCase)
      || error.Contains("vault is locked", StringComparison.OrdinalIgnoreCase)
      || error.Contains("invalid session", StringComparison.OrdinalIgnoreCase)
      || error.Contains("session key is invalid", StringComparison.OrdinalIgnoreCase);

  private static readonly HashSet<string> KnownPublicServers = new(StringComparer.OrdinalIgnoreCase)
  {
    "https://vault.bitwarden.com",
    "https://vault.bitwarden.eu",
    "bitwarden.com",
    "bitwarden.eu",
  };

  internal static string SanitizeServerUrl(string? url)
  {
    if (string.IsNullOrWhiteSpace(url)) return "(default)";
    var trimmed = url.TrimEnd('/');
    return KnownPublicServers.Contains(trimmed) ? trimmed : "[custom server]";
  }

  private void HandleInvalidSession()
  {
    var rememberSession = _settings?.RememberSession.Value == true;
    DebugLogService.Log("Session", rememberSession
      ? "HandleInvalidSession: clearing session and cache (preserving stored credential, rememberSession=True)"
      : "HandleInvalidSession: clearing session, cache, and locking vault");
    ReplaceSessionKey(null);
    if (!rememberSession)
      SessionStore.Clear();
    InvalidateCache();
    SetStatus(VaultStatus.Locked);
    StatusChanged?.Invoke();
  }

  internal static List<BitwardenItem> ParseItems(ReadOnlyMemory<byte> json)
  {
    var items = new List<BitwardenItem>();

    try
    {
      using var document = JsonDocument.Parse(json);
      if (document.RootElement.ValueKind != JsonValueKind.Array)
      {
        DebugLogService.Log("Cache", $"ParseItems: unexpected output (not a JSON array), {json.Length} bytes");
        return items;
      }

      foreach (var node in document.RootElement.EnumerateArray())
      {
        var item = TryParseItemNode(node);
        if (item != null)
          items.Add(item);
      }
    }
    catch (Exception ex)
    {
      DebugLogService.Log("Cache", $"ParseItems exception after {items.Count} items: {ex.GetType().Name}: {ex.Message}");
    }

    return items;
  }

  private static BitwardenItem? TryParseItemNode(JsonElement node)
  {
    var typeInt = Prop(node, "type")?.GetInt32() ?? 0;
    if (typeInt < 1 || typeInt > 5) return null;

    var type = (BitwardenItemType)typeInt;
    var login = type == BitwardenItemType.Login ? Prop(node, "login") : null;
    var card = type == BitwardenItemType.Card ? Prop(node, "card") : null;
    var identity = type == BitwardenItemType.Identity ? Prop(node, "identity") : null;
    var ssh = type == BitwardenItemType.SshKey ? Prop(node, "sshKey") : null;
    var totp = Secret(login, "totp");
    var address = JoinNonEmpty("\n",
      JoinNonEmpty(", ", Text(identity, "address1"), Text(identity, "address2"), Text(identity, "address3")),
      JoinNonEmpty(", ", Text(identity, "city"), Text(identity, "state"), Text(identity, "postalCode")),
      Text(identity, "country"));

    return new BitwardenItem
    {
      Id = Text(node, "id") ?? string.Empty,
      Name = Text(node, "name") ?? string.Empty,
      Type = type,
      Notes = Secret(node, "notes"),
      RevisionDate = DateTime.TryParse(Text(node, "revisionDate"), out var rd) ? rd.ToUniversalTime() : DateTime.MinValue,
      CreationDate = DateTime.TryParse(Text(node, "creationDate"), out var cd) ? cd.ToUniversalTime() : null,
      CustomFields = ParseCustomFields(Prop(node, "fields")),
      Favorite = Prop(node, "favorite")?.GetBoolean() ?? false,
      FolderId = Text(node, "folderId"),
      OrganizationId = Text(node, "organizationId"),
      Reprompt = Prop(node, "reprompt")?.GetInt32() ?? 0,
      CollectionIds = (string[])[.. Elements(Prop(node, "collectionIds")).Where(c => c.ValueKind == JsonValueKind.String).Select(c => c.GetString()!)],
      DeletedDate = DateTime.TryParse(Text(node, "deletedDate"), out var dd) ? dd.ToUniversalTime() : null,
      ArchivedDate = DateTime.TryParse(Text(node, "archivedDate"), out var ad) ? ad.ToUniversalTime() : null,
      Attachments = ParseAttachments(Prop(node, "attachments") is { ValueKind: JsonValueKind.Array } attachments ? JsonArray.Create(attachments) : null),
      EditableFromCache = IsEditableFromCache(type, Prop(node, "fields"), login),
      Username = Text(login, "username"),
      Password = Secret(login, "password"),
      HasTotp = totp != null,
      TotpSecret = totp,
      HasPasskey = Prop(login, "fido2Credentials") is { ValueKind: JsonValueKind.Array } fido && fido.GetArrayLength() > 0,
      Uris = ParseUris(login),
      PasswordRevisionDate = DateTime.TryParse(Text(login, "passwordRevisionDate"), out var prd) ? prd.ToUniversalTime() : null,
      PasswordHistory = node.TryGetProperty("passwordHistory", out var history) ? ParsePasswordHistory(history) : null,
      CardholderName = Text(card, "cardholderName"),
      CardBrand = Text(card, "brand"),
      CardNumber = Secret(card, "number"),
      CardExpMonth = Text(card, "expMonth"),
      CardExpYear = Text(card, "expYear"),
      CardCode = Secret(card, "code"),
      IdentityFullName = JoinNonEmpty(" ", Text(identity, "firstName"), Text(identity, "middleName"), Text(identity, "lastName")),
      IdentityEmail = Text(identity, "email"),
      IdentityPhone = Text(identity, "phone"),
      IdentityUsername = Text(identity, "username"),
      IdentityCompany = Text(identity, "company"),
      IdentityAddress = address,
      SshPublicKey = Text(ssh, "publicKey"),
      SshFingerprint = Text(ssh, "keyFingerprint"),
      SshPrivateKey = Secret(ssh, "privateKey"),
    };
  }

  private static JsonElement? Prop(JsonElement? element, string key) =>
    element is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty(key, out var value) && value.ValueKind != JsonValueKind.Null ? value : null;

  private static IEnumerable<JsonElement> Elements(JsonElement? array) =>
    array is { ValueKind: JsonValueKind.Array } items ? items.EnumerateArray() : Enumerable.Empty<JsonElement>();

  private static string? Text(JsonElement? element, string key) => Prop(element, key)?.GetString();

  private static ProtectedSecret? Secret(JsonElement? element, string key) => Prop(element, key) is { } value ? ProtectedSecret.FromJson(value) : null;

  private static bool HasText(JsonElement? value) =>
    value is { ValueKind: JsonValueKind.String } text && System.Runtime.InteropServices.JsonMarshal.GetRawUtf8Value(text).Length > 2;

  internal static List<PasswordHistoryEntry> ParsePasswordHistory(JsonElement? history) =>
    [.. Elements(history)
      .Select(h => (Password: Secret(h, "password"), Used: Text(h, "lastUsedDate")))
      .Where(h => h.Password != null)
      .Select(h => new PasswordHistoryEntry(h.Password!, DateTime.TryParse(h.Used, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var used) ? used : default))];

  private static string? JoinNonEmpty(string separator, params string?[] parts)
  {
    var joined = string.Join(separator, parts.Where(p => !string.IsNullOrEmpty(p)));
    return joined.Length == 0 ? null : joined;
  }

  private static List<ItemUri> ParseUris(JsonElement? login) =>
    [.. Elements(Prop(login, "uris"))
      .Select(u => Text(u, "uri") is { Length: > 0 } uri
        ? new ItemUri(uri, Prop(u, "match") is { } match ? (UriMatchType)match.GetInt32() : UriMatchType.Default)
        : null)
      .OfType<ItemUri>()];

  // The cache drops identity parts, boolean and linked fields, empty values, duplicate names and empty URIs, so those items are edited from the live item.
  internal static bool IsEditableFromCache(BitwardenItemType type, JsonElement? fields, JsonElement? login)
  {
    if (type == BitwardenItemType.Identity) return false;
    var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    return Elements(fields).All(f => Text(f, "name") is { Length: > 0 } name && HasText(Prop(f, "value")) && (Prop(f, "type")?.GetInt32() ?? 0) is 0 or 1 && names.Add(name))
      && Elements(Prop(login, "uris")).All(u => !string.IsNullOrEmpty(Text(u, "uri")));
  }

  internal static Dictionary<string, CustomField> ParseCustomFields(JsonElement? fields)
  {
    var result = new Dictionary<string, CustomField>(StringComparer.OrdinalIgnoreCase);
    foreach (var field in Elements(fields))
    {
      var fieldName = Text(field, "name");
      if (string.IsNullOrEmpty(fieldName) || Prop(field, "value") is not { ValueKind: JsonValueKind.String } value)
        continue;
      result.TryAdd(fieldName, (Prop(field, "type")?.GetInt32() ?? 0) == 1 ? new CustomField(null, ProtectedSecret.FromJson(value)) : new CustomField(value.GetString()));
    }

    return result;
  }

  internal static Dictionary<string, string> ParseFolders(string json) => ParseIdNameMap(json, "ParseFolders");

  internal static Dictionary<string, string> ParseOrganizations(string json) => ParseIdNameMap(json, "ParseOrganizations");

  private static Dictionary<string, string> ParseIdNameMap(string json, string caller)
  {
    var result = new Dictionary<string, string>(StringComparer.Ordinal);
    try
    {
      var array = JsonNode.Parse(json)?.AsArray();
      if (array == null) return result;

      foreach (var node in array)
      {
        var id = node?["id"]?.GetValue<string>();
        var name = node?["name"]?.GetValue<string>();
        if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(name))
          result[id] = name;
      }
    }
    catch (Exception ex)
    {
      DebugLogService.Log("Cache", $"{caller} failed: {ex.GetType().Name}: {ex.Message}");
    }
    return result;
  }
}
