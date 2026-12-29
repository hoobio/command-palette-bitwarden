using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace HoobiBitwardenCommandPaletteExtension.Services;

internal enum BiometricsStatus
{
  Available = 0,
  UnlockNeeded = 1,
  HardwareUnavailable = 2,
  AutoSetupNeeded = 3,
  ManualSetupNeeded = 4,
  PlatformUnsupported = 5,
  DesktopDisconnected = 6,
  NotEnabledLocally = 7,
  NotEnabledInConnectedDesktopApp = 8,
  NativeMessagingPermissionMissing = 9,
}

internal static partial class DesktopIpcService
{
  private const int ConnectTimeoutMs = 5_000;
  private const int ProbeTimeoutMs = 200;
  private const string DesktopNotRunningMessage = "Bitwarden Desktop app is not running (versions before 2026.11.1 also need 'Allow browser integration' turned on)";

  private static readonly TimeSpan ProbeCacheLifetime = TimeSpan.FromSeconds(5);
  private static readonly Lock ProbeLock = new();
  private static (string Pipe, DateTime At, bool Reachable)? _probe;

  internal static void ResetProbeCache()
  {
    lock (ProbeLock)
      _probe = null;
  }

  // Connect-and-close sends no message, so Desktop shows no fingerprint or Windows Hello prompt. The signer check only reads the server's file signature.
  internal static bool IsDesktopReachable(string? pipeName = null, Func<PipeStream, bool>? isTrusted = null, Func<DateTime>? utcNow = null)
  {
    var name = pipeName ?? GetWindowsPipeName();
    var now = (utcNow ?? (() => DateTime.UtcNow))();
    lock (ProbeLock)
    {
      if (_probe is { } cached && cached.Pipe == name && now - cached.At < ProbeCacheLifetime)
        return cached.Reachable;
      var reachable = Probe(name, isTrusted ?? IsPipeServerBitwarden);
      _probe = (name, now, reachable);
      return reachable;
    }
  }

  private static bool Probe(string pipeName, Func<PipeStream, bool> isTrusted)
  {
    try
    {
      using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut);
      pipe.Connect(ProbeTimeoutMs);
      return isTrusted(pipe);
    }
    catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
    {
      return false;
    }
  }

  internal static async Task<Version?> GetDesktopVersionAsync()
  {
    using var pipe = new NamedPipeClientStream(".", GetWindowsPipeName(), PipeDirection.InOut, PipeOptions.Asynchronous);
    try
    {
      await pipe.ConnectAsync(ConnectTimeoutMs);
    }
    catch (TimeoutException ex)
    {
      throw new IOException(DesktopNotRunningMessage, ex);
    }

    try
    {
      if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var pid))
        throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
      return Version.TryParse(FileVersionInfo.GetVersionInfo(GetProcessImagePath(pid)!).FileVersion, out var version) ? version : null;
    }
    catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException)
    {
      DebugLogService.Log("Biometric", $"Could not read the Desktop version: {ex.GetType().Name}: {ex.Message}");
      return null;
    }
  }

  public static async Task<string?> TryBiometricUnlockAsync(string? dataDirectory, Action<string>? onStatus = null)
  {
    var userId = GetActiveUserId(dataDirectory);
    if (userId == null)
    {
      DebugLogService.Log("Biometric", "No active user ID found in CLI data.json");
      return null;
    }

    DebugLogService.Log("Biometric", $"Attempting biometric unlock for user {userId[..Math.Min(8, userId.Length)]}...");

    try
    {
      var userKeyB64 = await PromptBiometricsAsync(userId, onStatus);
      if (userKeyB64 == null)
      {
        DebugLogService.Log("Biometric", "Biometric unlock denied or failed");
        return null;
      }

      var sessionKey = GenerateSessionKey();
      StoreUserKey(userKeyB64, userId, sessionKey, dataDirectory);
      DebugLogService.Log("Biometric", "Biometric unlock successful, session key stored");
      return sessionKey;
    }
    catch (TimeoutException ex)
    {
      DebugLogService.Log("Biometric", $"Biometric unlock timed out: {ex.Message}");
      throw;
    }
    catch (InvalidOperationException)
    {
      throw;
    }
    catch (Exception ex)
    {
      DebugLogService.Log("Biometric", $"Biometric unlock failed: {ex.GetType().Name}: {ex.Message}");
      throw new IOException($"Cannot connect to Bitwarden Desktop app: {ex.Message}", ex);
    }
  }

  public static async Task<bool> TryBiometricVerifyAsync(string? dataDirectory, Action<string>? onStatus = null)
  {
    var userId = GetActiveUserId(dataDirectory);
    if (userId == null)
    {
      DebugLogService.Log("Biometric", "No active user ID found in CLI data.json");
      return false;
    }

    DebugLogService.Log("Biometric", $"Attempting biometric verify for user {userId[..Math.Min(8, userId.Length)]}...");

    var success = !string.IsNullOrEmpty(await PromptBiometricsAsync(userId, onStatus));
    DebugLogService.Log("Biometric", success ? "Biometric verify successful" : "Biometric verify denied or failed");
    return success;
  }

  private static async Task<string?> PromptBiometricsAsync(string userId, Action<string>? onStatus)
  {
    using var client = new IpcClient();
    onStatus?.Invoke("Connecting to Bitwarden Desktop app...");
    await client.ConnectAsync(userId, onStatus);

    onStatus?.Invoke("Checking biometrics availability...");
    var status = await client.GetBiometricsStatusForUserAsync(userId);
    if (status != BiometricsStatus.Available)
    {
      DebugLogService.Log("Biometric", $"Biometrics not available: {status}");
      var reason = status switch
      {
        BiometricsStatus.UnlockNeeded => "Bitwarden Desktop app is locked - unlock it first",
        BiometricsStatus.HardwareUnavailable => "Windows Hello hardware not available",
        BiometricsStatus.AutoSetupNeeded or BiometricsStatus.ManualSetupNeeded => "Biometrics not set up in Bitwarden Desktop app",
        BiometricsStatus.NotEnabledLocally or BiometricsStatus.NotEnabledInConnectedDesktopApp => "Enable 'Unlock with biometrics' in Bitwarden Desktop settings",
        BiometricsStatus.DesktopDisconnected => "Bitwarden Desktop app disconnected",
        _ => $"Biometrics unavailable (status: {status})",
      };
      throw new InvalidOperationException(reason);
    }

    DebugLogService.Log("Biometric", "Requesting Windows Hello prompt from Desktop app...");
    onStatus?.Invoke("Waiting for Windows Hello...");
    using var modal = CommandPaletteModalScope.Enter();
    return await client.UnlockWithBiometricsForUserAsync(userId);
  }

  private static string GenerateSessionKey() =>
    Convert.ToBase64String(RandomNumberGenerator.GetBytes(64));

  internal static void StoreUserKey(string userKeyB64, string userId, string sessionKey, string? dataDirectory)
  {
    var dataPath = GetCliDataPath(dataDirectory);
    var storageKey = $"__PROTECTED__{userId}_user_auto";

    JsonObject data;
    try
    {
      var content = File.ReadAllText(dataPath, Encoding.UTF8);
      data = JsonNode.Parse(content)?.AsObject() ?? throw new InvalidDataException("data.json is empty");
    }
    catch (Exception ex)
    {
      throw new InvalidOperationException($"Cannot read Bitwarden CLI data file, unlock aborted: {ex.Message}", ex);
    }

    var userKeyBytes = Convert.FromBase64String(userKeyB64);
    data[storageKey] = EncryptWithSessionKey(userKeyBytes, sessionKey);

    var tempPath = Path.Combine(Path.GetDirectoryName(dataPath)!, $"data.{Guid.NewGuid():N}.tmp");
    File.WriteAllText(tempPath, data.ToJsonString(), Encoding.UTF8);
    try
    {
      if (File.Exists(dataPath))
        File.Replace(tempPath, dataPath, null);
      else
        File.Move(tempPath, dataPath, overwrite: true);
    }
    finally
    {
      File.Delete(tempPath);
    }
  }

  internal static string EncryptWithSessionKey(byte[] data, string sessionKey)
  {
    var keyBytes = Convert.FromBase64String(sessionKey);
    if (keyBytes.Length != 64)
      throw new ArgumentException("Session key must be 64 bytes when decoded", nameof(sessionKey));

    var (iv, ciphertext, mac) = EncryptAesCbcHmac(keyBytes, data);
    return Convert.ToBase64String([2, .. iv, .. mac, .. ciphertext]);
  }

  private static (byte[] Iv, byte[] Ciphertext, byte[] Mac) EncryptAesCbcHmac(byte[] key, byte[] plaintext)
  {
    var iv = RandomNumberGenerator.GetBytes(16);
    using var aes = Aes.Create();
    aes.Key = key[..32];
    var ciphertext = aes.EncryptCbc(plaintext, iv);
    return (iv, ciphertext, HMACSHA256.HashData(key.AsSpan(32, 32), [.. iv, .. ciphertext]));
  }

  internal static string? GetActiveUserId(string? dataDirectory)
  {
    try
    {
      var dataPath = GetCliDataPath(dataDirectory);
      var content = File.ReadAllText(dataPath, Encoding.UTF8);
      var data = JsonNode.Parse(content)?.AsObject();
      return data?["global_account_activeAccountId"]?.GetValue<string>();
    }
    catch
    {
      return null;
    }
  }

  private static string GetCliDataPath(string? dataDirectory)
  {
    var dir = dataDirectory
      ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Bitwarden CLI");
    return Path.Combine(dir, "data.json");
  }

  internal static string GetWindowsPipeName()
  {
    var homeDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    var hash = SHA256.HashData(Encoding.UTF8.GetBytes(homeDir));
    var hashB64 = Convert.ToBase64String(hash)
      .Replace('+', '-')
      .Replace('/', '_')
      .TrimEnd('=');
    return $"{hashB64}.s.bw";
  }

  internal static bool IsPipeServerBitwarden(PipeStream pipe)
  {
    try
    {
      if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var pid))
      {
        DebugLogService.Log("Biometric", $"Could not read pipe server process id (Win32 error {Marshal.GetLastPInvokeError()})");
        return false;
      }

      var path = GetProcessImagePath(pid);
      var trusted = path != null && SignatureVerifier.IsTrustedBitwardenBinary(path);
      DebugLogService.Log("Biometric", trusted
        ? $"Pipe server pid {pid} is signed by Bitwarden"
        : $"Pipe server pid {pid} ({path}) is not a Bitwarden-signed binary");
      return trusted;
    }
    catch (Exception ex)
    {
      DebugLogService.Log("Biometric", $"Pipe server check failed: {ex.GetType().Name}: {ex.Message}");
      return false;
    }
  }

  // Process.MainModule needs PROCESS_VM_READ, which Bitwarden Desktop's process DACL denies; the limited query right is still granted.
  internal static string? GetProcessImagePath(uint pid)
  {
    using var process = OpenProcess(ProcessQueryLimitedInformation, false, pid);
    if (process.IsInvalid)
      throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
    var buffer = new char[32_768];
    var length = buffer.Length;
    if (!QueryFullProcessImageName(process, 0, buffer, ref length))
      throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
    return new string(buffer, 0, length);
  }

  private const uint ProcessQueryLimitedInformation = 0x1000;

  [LibraryImport("kernel32.dll", SetLastError = true)]
  private static partial SafeProcessHandle OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);

  [LibraryImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static partial bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, [Out] char[] exeName, ref int size);

  [LibraryImport("kernel32.dll", SetLastError = true)]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static partial bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);

  private sealed partial class IpcClient : IDisposable
  {
    private const int ProtocolTimeoutMs = 10_000;
    private const int BiometricTimeoutMs = 60_000;
    // Stable app ID: Desktop whitelists this once; a random ID would force approval on every run
    private const string AppId = "hoobi-bitwarden-cmdpal";

    private static readonly string KeyFilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "HoobiBitwardenCommandPalette",
        "ipc_key.pem");

    private NamedPipeClientStream? _pipe;
    private RSA? _rsa;
    private byte[]? _publicKeyDer;
    private byte[]? _sharedSecret;
    private int _nextMessageId;
    private Action<string>? _onStatus;
    private string? _userId;
    private readonly Lock _sendLock = new();

    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonObject>> _pending = new();
    private TaskCompletionSource<bool>? _encryptionReady;

    private CancellationTokenSource? _readCts;
    private Task? _readLoop;

    public async Task ConnectAsync(string? userId = null, Action<string>? onStatus = null)
    {
      _onStatus = onStatus;
      _userId = userId;
      var pipeName = GetWindowsPipeName();
      DebugLogService.Log("Biometric", "Connecting to Desktop app pipe");

      _pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
      try
      {
        using var cts = new CancellationTokenSource(ConnectTimeoutMs);
        await _pipe.ConnectAsync(cts.Token);
      }
      catch (OperationCanceledException ex)
      {
        throw new IOException(DesktopNotRunningMessage, ex);
      }

      // ponytail: log-only, Store (MSIX) and portable Desktop signers are unverified; block once they are known
      var pipe = _pipe;
      _ = Task.Run(() => IsPipeServerBitwarden(pipe));
      DebugLogService.Log("Biometric", "Pipe connected, initiating encrypted handshake");
      onStatus?.Invoke("Establishing secure channel with Bitwarden Desktop...");

      _readCts = new CancellationTokenSource();
      _readLoop = Task.Run(() => ReadLoopAsync(_readCts.Token));

      // Desktop 2026.10.2+ drops a client whose first frame is not an announcement (bitwarden/clients#23275); "cli" routes to a different handler
      SendRaw(new JsonObject { ["clientType"] = "unknown" });
      await SetupEncryptionAsync();
    }

    private async Task SetupEncryptionAsync()
    {
      _rsa = LoadOrCreateRsaKey();
      _publicKeyDer = _rsa.ExportSubjectPublicKeyInfo();
      var publicKeyB64 = Convert.ToBase64String(_publicKeyDer);

      _encryptionReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

      var msgId = Interlocked.Increment(ref _nextMessageId);
      var setupMsg = new JsonObject
      {
        ["appId"] = AppId,
        ["message"] = new JsonObject
        {
          ["command"] = "setupEncryption",
          ["publicKey"] = publicKeyB64,
          ["userId"] = _userId,
          ["messageId"] = msgId,
          ["timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        }
      };

      SendRaw(setupMsg);

      // Desktop can show a fingerprint dialog without notifying the client.
      _ = Task.Delay(2000).ContinueWith(_ =>
      {
        if (_encryptionReady is { Task.IsCompleted: false })
          _onStatus?.Invoke("Check Bitwarden Desktop app - you may need to approve the connection");
      }, TaskScheduler.Default);

      // The x6 timeout leaves time for fingerprint approval.
      using var cts = new CancellationTokenSource(ProtocolTimeoutMs * 6);
      cts.Token.Register(() => _encryptionReady.TrySetException(new TimeoutException("IPC key exchange timed out - check Bitwarden Desktop app is running with 'Allow browser integration' enabled")));
#pragma warning disable VSTHRD003 // _encryptionReady is a ThreadPool-based TCS; awaiter is on Task.Run thread
      await _encryptionReady.Task.ConfigureAwait(false);
#pragma warning restore VSTHRD003
      DebugLogService.Log("Biometric", "Encrypted IPC channel established");
    }

    public async Task<BiometricsStatus> GetBiometricsStatusForUserAsync(string userId)
    {
      var response = await CallCommandAsync(new JsonObject
      {
        ["command"] = "getBiometricsStatusForUser",
        ["userId"] = userId,
      }, ProtocolTimeoutMs);

      var val = response["response"];
      if (val == null) return BiometricsStatus.DesktopDisconnected;
      return (BiometricsStatus)(int)val;
    }

    public async Task<string?> UnlockWithBiometricsForUserAsync(string userId)
    {
      var response = await CallCommandAsync(new JsonObject
      {
        ["command"] = "unlockWithBiometricsForUser",
        ["userId"] = userId,
      }, BiometricTimeoutMs);

      var success = response["response"]?.GetValue<bool>() ?? false;
      return success ? response["userKeyB64"]?.GetValue<string>() : null;
    }

    private async Task<JsonObject> CallCommandAsync(JsonObject message, int timeoutMs)
    {
      if (_sharedSecret == null)
        throw new InvalidOperationException("Encrypted channel not established");

      var msgId = Interlocked.Increment(ref _nextMessageId);
      message["messageId"] = msgId;
      message["timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

      var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);

      using var cts = new CancellationTokenSource(timeoutMs);
      cts.Token.Register(() =>
      {
        if (_pending.TryRemove(msgId, out _))
          tcs.TrySetException(new TimeoutException($"IPC command '{message["command"]}' timed out"));
      });

      _pending[msgId] = tcs;

      var encryptedMsg = EncryptMessage(message);
      var outer = new JsonObject
      {
        ["appId"] = AppId,
        ["message"] = encryptedMsg
      };
      SendRaw(outer);

      return await tcs.Task;
    }

    private JsonObject EncryptMessage(JsonObject message)
    {
      var (iv, ciphertext, mac) = EncryptAesCbcHmac(_sharedSecret!, Encoding.UTF8.GetBytes(message.ToJsonString()));

      return new JsonObject
      {
        ["encryptionType"] = 2,
        ["encryptedString"] = $"2.{Convert.ToBase64String(iv)}|{Convert.ToBase64String(ciphertext)}|{Convert.ToBase64String(mac)}",
        ["iv"] = Convert.ToBase64String(iv),
        ["data"] = Convert.ToBase64String(ciphertext),
        ["mac"] = Convert.ToBase64String(mac),
      };
    }

    private JsonObject? DecryptMessage(JsonObject encrypted)
    {
      var secret = _sharedSecret;
      if (secret == null) return null;

      try
      {
        var iv = Convert.FromBase64String(encrypted["iv"]!.GetValue<string>());
        var data = Convert.FromBase64String(encrypted["data"]!.GetValue<string>());
        var mac = Convert.FromBase64String(encrypted["mac"]!.GetValue<string>());

        if (!CryptographicOperations.FixedTimeEquals(mac, HMACSHA256.HashData(secret.AsSpan(32, 32), [.. iv, .. data])))
          throw new CryptographicException("IPC message MAC verification failed");

        using var aes = Aes.Create();
        aes.Key = secret[..32];
        var decrypted = aes.DecryptCbc(data, iv);

        return JsonNode.Parse(Encoding.UTF8.GetString(decrypted))?.AsObject();
      }
      catch (Exception ex)
      {
        DebugLogService.Log("Biometric", $"IPC message decryption failed: {ex.GetType().Name}: {ex.Message}");
        return null;
      }
    }

    private void SendRaw(JsonObject message)
    {
      if (_pipe == null || !_pipe.IsConnected)
        throw new InvalidOperationException("Not connected to Bitwarden Desktop app");

      var json = message.ToJsonString();
      var payload = Encoding.UTF8.GetBytes(json);
      var buffer = new byte[4 + payload.Length];
      BinaryPrimitives.WriteInt32LittleEndian(buffer, payload.Length);
      Buffer.BlockCopy(payload, 0, buffer, 4, payload.Length);
      lock (_sendLock)
      {
        _pipe.Write(buffer, 0, buffer.Length);
        _pipe.Flush();
      }
      DebugLogService.Log("Biometric", $"IPC sent: {SummarizeIpcMessage(message)} ({payload.Length} bytes)");
    }

    private async Task ReadLoopAsync(CancellationToken ct)
    {
      var lenBuf = new byte[4];
      try
      {
        while (!ct.IsCancellationRequested && _pipe?.IsConnected == true)
        {
          if (!await ReadExactAsync(lenBuf, 4, ct)) break;

          var msgLen = lenBuf[0] | (lenBuf[1] << 8) | (lenBuf[2] << 16) | (lenBuf[3] << 24);
          if (msgLen <= 0 || msgLen > 1024 * 1024) break;

          var msgBuf = new byte[msgLen];
          if (!await ReadExactAsync(msgBuf, msgLen, ct)) break;

          var json = Encoding.UTF8.GetString(msgBuf);
          var msg = JsonNode.Parse(json)?.AsObject();
          if (msg != null)
          {
            DebugLogService.Log("Biometric", $"IPC received: {SummarizeIpcMessage(msg)} ({msgBuf.Length} bytes)");
            HandleMessage(msg);
          }
        }
      }
      catch (OperationCanceledException) { }
      catch (Exception ex)
      {
        DebugLogService.Log("Biometric", $"IPC read loop error: {ex.GetType().Name}: {ex.Message}");
      }

      FailAll(new IOException("Disconnected from Bitwarden Desktop app"));
    }

    private void FailAll(Exception error)
    {
      _encryptionReady?.TrySetException(error);
      foreach (var key in _pending.Keys)
        if (_pending.TryRemove(key, out var tcs)) tcs.TrySetException(error);
    }

    private static string SummarizeIpcMessage(JsonObject msg)
    {
      var command = msg["command"]?.GetValue<string>();
      var messageId = msg["messageId"]?.GetValue<int>();

      if (command != null)
        return $"command={command}, messageId={messageId}";

      var innerMsg = msg["message"]?.AsObject();
      if (innerMsg != null)
      {
        var innerCommand = innerMsg["command"]?.GetValue<string>();
        if (innerCommand != null)
          return $"command={innerCommand}, messageId={innerMsg["messageId"]}";

        if (innerMsg["encryptionType"] != null)
          return $"encrypted, messageId={messageId}";
      }

      if (msg["sharedSecret"] != null)
        return $"sharedSecret (key exchange), messageId={messageId}";

      return $"messageId={messageId}";
    }

    private async Task<bool> ReadExactAsync(byte[] buffer, int count, CancellationToken ct)
    {
      var offset = 0;
      while (offset < count)
      {
        var read = await _pipe!.ReadAsync(buffer.AsMemory(offset, count - offset), ct);
        if (read == 0) return false;
        offset += read;
      }
      return true;
    }

    private void HandleMessage(JsonObject msg)
    {
      var command = msg["command"]?.GetValue<string>();
      var appId = msg["appId"]?.GetValue<string>();

      // Desktop may deliver sharedSecret under a different command structure during the handshake.
      if (_encryptionReady is { Task.IsCompleted: false } && msg["sharedSecret"] != null)
      {
        DebugLogService.Log("Biometric", "Received sharedSecret, completing key exchange");
        HandleSetupEncryption(msg);
        return;
      }

      switch (command)
      {
        case "setupEncryption":
          HandleSetupEncryption(msg);
          break;

        case "invalidateEncryption":
          if (appId != AppId) return;
          FailAll(new InvalidOperationException("IPC encryption invalidated by Desktop app"));
          break;

        case "wrongUserId":
          if (appId != AppId) return;
          FailAll(new InvalidOperationException("Account mismatch: CLI and Desktop app are logged into different accounts"));
          break;

        case "verifyDesktopIPCFingerprint":
          var fingerprint = _publicKeyDer != null
            ? Helpers.FingerprintHelper.ComputeFingerprint(AppId, _publicKeyDer)
            : "unknown";
          DebugLogService.Log("Biometric", $"Desktop requests fingerprint verification: {fingerprint}");
          _onStatus?.Invoke($"Verify fingerprint: {fingerprint}");
          break;

        default:
          if (appId != AppId) return;
          var innerMsg = msg["message"]?.AsObject();
          if (innerMsg != null)
            HandleEncryptedResponse(innerMsg);
          else
            HandleSetupEncryption(msg);
          break;
      }
    }

    private void HandleSetupEncryption(JsonObject msg)
    {
      try
      {
        var sharedSecretB64 = msg["sharedSecret"]?.GetValue<string>();
        if (string.IsNullOrEmpty(sharedSecretB64) || _rsa == null)
          return;

        var encrypted = Convert.FromBase64String(sharedSecretB64);
        var decrypted = _rsa.Decrypt(encrypted, RSAEncryptionPadding.OaepSHA1);
        _sharedSecret = decrypted;
        _encryptionReady?.TrySetResult(true);
      }
      catch (Exception ex)
      {
        DebugLogService.Log("Biometric", $"Key exchange failed: {ex.GetType().Name}: {ex.Message}");
        _encryptionReady?.TrySetException(ex);
      }
    }

    private void HandleEncryptedResponse(JsonObject rawMsg)
    {
      if (rawMsg["encryptionType"] == null && rawMsg["encryptedString"] == null)
      {
        DebugLogService.Log("Biometric", "Dropping unencrypted IPC command response");
        return;
      }

      var decrypted = DecryptMessage(rawMsg);
      if (decrypted == null) return;

      var timestamp = decrypted["timestamp"]?.GetValue<long>() ?? 0;
      if (Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - timestamp) > 10_000)
      {
        DebugLogService.Log("Biometric", "Dropping IPC message: timestamp out of window");
        return;
      }

      var msgId = decrypted["messageId"]?.GetValue<int>() ?? -1;
      if (_pending.TryRemove(msgId, out var tcs))
        tcs.TrySetResult(decrypted);
    }

    private static RSA LoadOrCreateRsaKey()
    {
      try
      {
        if (File.Exists(KeyFilePath))
        {
          var pem = File.ReadAllText(KeyFilePath, Encoding.UTF8);
          var rsa = RSA.Create();
          rsa.ImportFromPem(pem);
          DebugLogService.Log("Biometric", "Loaded persisted IPC RSA key");
          return rsa;
        }
      }
      catch (Exception ex)
      {
        DebugLogService.Log("Biometric", $"Failed to load IPC RSA key, generating new one: {ex.Message}");
      }

      var newRsa = RSA.Create(2048);
      try
      {
        Directory.CreateDirectory(Path.GetDirectoryName(KeyFilePath)!);
        var pem = newRsa.ExportRSAPrivateKeyPem();
        File.WriteAllText(KeyFilePath, pem, Encoding.UTF8);
        DebugLogService.Log("Biometric", "Generated and saved new IPC RSA key");
      }
      catch (Exception ex)
      {
        DebugLogService.Log("Biometric", $"Could not persist IPC RSA key: {ex.Message}");
      }

      return newRsa;
    }

    public void Dispose()
    {
      _readCts?.Cancel();
      try { ((IAsyncResult?)_readLoop)?.AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(2)); } catch { }
      _readCts?.Dispose();
      _pipe?.Dispose();
      _rsa?.Dispose();
    }
  }
}
