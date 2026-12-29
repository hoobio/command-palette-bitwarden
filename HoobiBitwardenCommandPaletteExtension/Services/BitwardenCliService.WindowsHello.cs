using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace HoobiBitwardenCommandPaletteExtension.Services;

internal sealed partial class BitwardenCliService
{
  internal enum BiometricRoute { Cli, LegacyIpc, CliTooOld }

  // Desktop 2026.11.1 removed the legacy protocol (bitwarden/clients#24587); CLI 2026.11.2 is the first without the server-side BiometricsSDKIPC flag.
  private static readonly Version SdkIpcOnlyDesktop = new(2026, 11, 1);
  private static readonly Version BiometricCli = new(2026, 11, 2);

  private const string BiometricStartedText = "Unlocking with biometrics";
  private const string MasterPasswordPromptText = "Master password";

  internal Func<Task<Version?>> DesktopVersionLookup { get; set; } = DesktopIpcService.GetDesktopVersionAsync;

  internal TimeSpan BiometricCliTimeout { get; set; } = TimeSpan.FromSeconds(90);

  internal static BiometricRoute ChooseBiometricRoute(Version? cli, Version? desktop)
  {
    if (desktop != null && desktop < SdkIpcOnlyDesktop)
      return BiometricRoute.LegacyIpc;
    if (cli != null && cli >= BiometricCli)
      return BiometricRoute.Cli;
    return desktop == null ? BiometricRoute.LegacyIpc : BiometricRoute.CliTooOld;
  }

  public async Task<(bool Success, string? Error)> UnlockWithBiometricsAsync(Action<string>? onStatus = null)
  {
    DebugLogService.Log("Unlock", "UnlockWithBiometricsAsync started");
    try
    {
      var sessionKey = await UseCliForBiometricsAsync()
        ? await RunBiometricCliUnlockAsync(onStatus)
        : await DesktopIpcService.TryBiometricUnlockAsync(DataFileFolder, onStatus);
      if (string.IsNullOrEmpty(sessionKey))
        return (false, null);

      AcceptSession(sessionKey);
      DebugLogService.Log("Unlock", "Biometric unlock successful, session key obtained");
      BitwardenSettingsManager.RecordBiometricSuccess();
      return (true, null);
    }
    catch (Exception ex)
    {
      DebugLogService.Log("Unlock", $"UnlockWithBiometricsAsync exception: {ex.GetType().Name}: {ex.Message}");
      if (ex.Message.Contains("not logged in", StringComparison.OrdinalIgnoreCase))
        ResetToLoggedOut();
      return (false, ex.Message);
    }
  }

  public async Task<(bool Success, string? Error)> VerifyWithBiometricsAsync(Action<string>? onStatus = null)
  {
    DebugLogService.Log("Reprompt", "Verifying via biometrics");
    try
    {
      bool success;
      if (await UseCliForBiometricsAsync())
      {
        var before = _sessionKey;
        var sessionKey = await RunBiometricCliUnlockAsync(onStatus);
        success = sessionKey != null && ReplaceVerifiedSession(sessionKey, before);
      }
      else
      {
        success = await DesktopIpcService.TryBiometricVerifyAsync(DataFileFolder, onStatus);
      }

      return (success, null);
    }
    catch (Exception ex)
    {
      DebugLogService.Log("Reprompt", $"Biometric verify exception: {ex.GetType().Name}: {ex.Message}");
      return (false, ex.Message);
    }
  }

  private async Task<bool> UseCliForBiometricsAsync()
  {
    if (DesktopIpcService.GetActiveUserId(DataFileFolder) == null)
      throw new InvalidOperationException("No Bitwarden account is signed in to the CLI");

    var desktop = await DesktopVersionLookup();
    await IsCliAvailableAsync();
    var route = ChooseBiometricRoute(ParsedCliVersion, desktop);
    if (route == BiometricRoute.CliTooOld)
    {
      _cliProbe = null;
      await IsCliAvailableAsync();
      route = ChooseBiometricRoute(ParsedCliVersion, desktop);
    }

    DebugLogService.Log("Biometric", $"Desktop {desktop?.ToString() ?? "unknown"}, CLI {_cliVersion ?? "unknown"} -> {route}");
    if (route == BiometricRoute.CliTooOld)
      throw new InvalidOperationException($"Update the Bitwarden CLI to {BiometricCli} or later to use Windows Hello with Bitwarden Desktop {desktop} (installed CLI: {_cliVersion ?? "unknown"})");
    return route == BiometricRoute.Cli;
  }

  private Version? ParsedCliVersion => Version.TryParse(_cliVersion, out var version) ? version : null;

  private async Task<string?> RunBiometricCliUnlockAsync(Action<string>? onStatus)
  {
    onStatus?.Invoke("Connecting to Bitwarden Desktop app...");
    var psi = CliStartInfo("unlock --raw");
    psi.Environment["NO_COLOR"] = "1";
    psi.Environment.Remove("BW_NOINTERACTION");
    psi.Environment.Remove("BW_QUIET");
    psi.Environment.Remove("BW_RESPONSE");

    using var process = _processFactory(psi);
    using var cts = new CancellationTokenSource(BiometricCliTimeout);
    try
    {
      process.StandardInput.Close();
      var stdoutTask = process.StandardOutput.ReadToEndAsync(cts.Token);
      var (stderr, _) = await ReadStreamWithPromptDetectionAsync(process.StandardError, [BiometricStartedText, MasterPasswordPromptText], cts.Token);
      var started = stderr.Contains(BiometricStartedText, StringComparison.OrdinalIgnoreCase);
      var declined = stderr.Contains(MasterPasswordPromptText, StringComparison.OrdinalIgnoreCase);
      if (started && !declined)
      {
        onStatus?.Invoke("Waiting for Windows Hello...");
        using var modal = CommandPaletteModalScope.Enter();
        (stderr, declined) = await ReadStreamWithPromptDetectionAsync(process.StandardError, [MasterPasswordPromptText], cts.Token);
      }

      if (!declined)
      {
        var key = (await stdoutTask).Trim();
        if (key.Length > 0 && !key.Contains(' '))
          return key;
      }

      DebugLogService.Log("Biometric", $"CLI returned no key: started={started}, declined={declined}, stderr={stderr.Trim()}");
      if (started)
        return null;
      throw new InvalidOperationException(declined
        ? "Windows Hello is not available from Bitwarden Desktop - unlock the Desktop app, sign in to the same account and turn on its Windows Hello unlock (the CLI finds only a standard Desktop install, not Microsoft Store or portable)"
        : stderr.Trim() is { Length: > 0 } error ? error : "Windows Hello unlock failed");
    }
    catch (OperationCanceledException ex)
    {
      throw new TimeoutException("Windows Hello timed out", ex);
    }
    finally
    {
      try { process.Kill(true); } catch { }
    }
  }
}
