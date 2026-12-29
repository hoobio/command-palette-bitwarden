using System.IO;
using HoobiBitwardenCommandPaletteExtension.Services;

namespace HoobiBitwardenCommandPaletteExtension.Tests;

[Collection("SessionStore")]
public sealed class BitwardenCliServiceBiometricsTests : IDisposable
{
  private const string Started = "Unlocking with biometrics...\n";
  private const string Prompt = "? Master password: [input is hidden] ";

  private readonly string _dir = Directory.CreateTempSubdirectory("bw_biometric_").FullName;
  private readonly FakeProcessFactory _factory = new();
  private readonly BitwardenCliService _svc;

  public BitwardenCliServiceBiometricsTests()
  {
    var dataFile = Path.Combine(_dir, "data.json");
    File.WriteAllText(dataFile, """{"global_account_activeAccountId":"u1"}""");
    _svc = new BitwardenCliService(processFactory: _factory.Create)
    {
      DataFileOverride = dataFile,
      DesktopVersionLookup = () => Task.FromResult<Version?>(new Version(2026, 11, 2)),
    };
  }

  public void Dispose() => Directory.Delete(_dir, true);

  private void EnqueueVersion(string version = "2026.11.2") => _factory.Enqueue(new FakeCliProcess(stdout: version + "\n"));

  private static FakeCliProcess StillRunning(params string[] stderrChunks)
  {
    var process = new FakeCliProcess(0);
    foreach (var chunk in stderrChunks)
      process.StderrStream.Enqueue(chunk);
    return process;
  }

  [Theory]
  [InlineData("2026.11.2", "2026.11.1", "Cli")]
  [InlineData("2026.11.2", "2026.11.2", "Cli")]
  [InlineData("2026.12.0", null, "Cli")]
  [InlineData("2026.11.2", "2026.11.0", "LegacyIpc")]
  [InlineData("2026.5.0", "2026.11.0", "LegacyIpc")]
  [InlineData("2026.5.0", null, "LegacyIpc")]
  [InlineData("2026.11.1", "2026.11.1", "CliTooOld")]
  [InlineData(null, "2026.11.1", "CliTooOld")]
  public void ChooseBiometricRoute_FollowsTheVersions(string? cli, string? desktop, string expected) =>
    Assert.Equal(expected, BitwardenCliService.ChooseBiometricRoute(cli == null ? null : Version.Parse(cli), desktop == null ? null : Version.Parse(desktop)).ToString());

  [Fact]
  public async Task Unlock_Approved_AcceptsTheKey()
  {
    EnqueueVersion();
    var process = new FakeCliProcess(stdout: "session_key\n", stderr: Started);
    _factory.Enqueue(process);
    var statuses = new List<string>();

    Assert.Equal((true, null), await _svc.UnlockWithBiometricsAsync(statuses.Add));

    Assert.True(_svc.IsUnlocked);
    Assert.Contains("unlock --raw", _factory.AllArgs);
    Assert.Contains("Waiting for Windows Hello...", statuses);
    Assert.True(process.Killed);
  }

  [Fact]
  public async Task Unlock_DoesNotInheritNoInteraction()
  {
    Environment.SetEnvironmentVariable("BW_NOINTERACTION", "true");
    try
    {
      EnqueueVersion();
      _factory.Enqueue(StillRunning(Prompt));

      await _svc.UnlockWithBiometricsAsync();

      Assert.Equal("unlock --raw", _factory.LastArgs);
      Assert.False(_factory.LastPsi!.Environment.ContainsKey("BW_NOINTERACTION"));
    }
    finally
    {
      Environment.SetEnvironmentVariable("BW_NOINTERACTION", null);
    }
  }

  [Fact]
  public async Task Unlock_Cancelled_KillsTheCliAtItsPasswordPrompt()
  {
    EnqueueVersion();
    var process = StillRunning(Started, Prompt);
    _factory.Enqueue(process);

    Assert.Equal((false, null), await _svc.UnlockWithBiometricsAsync());
    Assert.True(process.Killed);
    Assert.False(_svc.IsUnlocked);
  }

  [Fact]
  public async Task Unlock_DesktopOffersNoWindowsHello_SaysWhatToCheck()
  {
    EnqueueVersion();
    var process = StillRunning(Prompt);
    _factory.Enqueue(process);

    var (success, error) = await _svc.UnlockWithBiometricsAsync();

    Assert.False(success);
    Assert.StartsWith("Windows Hello is not available from Bitwarden Desktop", error);
    Assert.Contains("Microsoft Store or portable", error);
    Assert.True(process.Killed);
  }

  [Fact]
  public async Task Unlock_CliError_IsReported()
  {
    EnqueueVersion();
    _factory.Enqueue(new FakeCliProcess(stderr: "You are not logged in.\n", exitCode: 1));

    Assert.Equal((false, "You are not logged in."), await _svc.UnlockWithBiometricsAsync());
    Assert.Equal(VaultStatus.Unauthenticated, _svc.LastStatus);
  }

  [Fact]
  public async Task Verify_NotLoggedInError_LeavesTheSession()
  {
    _svc.SetSession("old_key");
    EnqueueVersion();
    _factory.Enqueue(new FakeCliProcess(stderr: "You are not logged in.\n", exitCode: 1));

    Assert.Equal((false, "You are not logged in."), await _svc.VerifyWithBiometricsAsync());
    Assert.True(_svc.IsUnlocked);
  }

  [Fact]
  public async Task Verify_LockedDuringThePrompt_StaysLocked()
  {
    _svc.SetSession("old_key");
    EnqueueVersion();
    var process = StillRunning(Started);
    _factory.Enqueue(process);
    var verification = _svc.VerifyWithBiometricsAsync();
    await WaitForUnlockCommandAsync();

    _svc.ClearSession();
    Finish(process, "new_key\n");

    Assert.Equal((false, null), await verification);
    Assert.False(_svc.IsUnlocked);
  }

  [Fact]
  public async Task VerifyMasterPassword_LockedWhileTheCliRuns_StaysLocked()
  {
    _svc.SetSession("old_key");
    var process = StillRunning();
    _factory.Enqueue(process);
    var verification = _svc.VerifyMasterPasswordAsync("pass");
    await WaitForUnlockCommandAsync();

    _svc.ClearSession();
    Finish(process, "new_key\n");

    Assert.False(await verification);
    Assert.False(_svc.IsUnlocked);
  }

  [Fact]
  public async Task SessionError_FromAnOlderKey_KeepsTheNewerKey()
  {
    _svc.SetSession("old_key");
    var process = StillRunning();
    _factory.Enqueue(process);

    await Assert.ThrowsAsync<InvalidOperationException>(async () =>
    {
      var load = _svc.LoadCollectionsAsync();
      _svc.SetSession("new_key");
      process.StderrStream.Enqueue("Vault is locked.\n");
      Finish(process, "");
      await load;
    });

    Assert.True(_svc.IsUnlocked);
  }

  [Fact]
  public async Task SessionError_FromTheCurrentKey_LocksTheVault()
  {
    _svc.SetSession("old_key");
    _factory.Enqueue(new FakeCliProcess(stderr: "Vault is locked.\n", exitCode: 1));

    await Assert.ThrowsAsync<InvalidOperationException>(() => _svc.LoadCollectionsAsync());
    Assert.False(_svc.IsUnlocked);
  }

  private async Task WaitForUnlockCommandAsync()
  {
    var deadline = DateTime.UtcNow.AddSeconds(30);
    while (_factory.LastArgs?.StartsWith("unlock", StringComparison.Ordinal) != true)
    {
      Assert.True(DateTime.UtcNow < deadline, "The CLI unlock never started");
      await Task.Delay(10);
    }
  }

  private static void Finish(FakeCliProcess process, string stdout)
  {
    if (stdout.Length > 0)
      process.StdoutStream.Enqueue(stdout);
    process.StdoutStream.Complete();
    process.StderrStream.Complete();
  }

  [Fact]
  public async Task Unlock_NoAnswer_TimesOutAndKillsTheCli()
  {
    _svc.BiometricCliTimeout = TimeSpan.FromMilliseconds(50);
    EnqueueVersion();
    var process = StillRunning(Started);
    _factory.Enqueue(process);

    Assert.Equal((false, "Windows Hello timed out"), await _svc.UnlockWithBiometricsAsync());
    Assert.True(process.Killed);
  }

  [Fact]
  public async Task Unlock_OldCliWithNewDesktop_AsksForACliUpdate()
  {
    EnqueueVersion("2026.5.0");
    EnqueueVersion("2026.5.0");

    var (success, error) = await _svc.UnlockWithBiometricsAsync();

    Assert.False(success);
    Assert.StartsWith("Update the Bitwarden CLI to 2026.11.2 or later", error);
    Assert.DoesNotContain("unlock --raw", _factory.AllArgs);
  }

  [Fact]
  public async Task Unlock_DesktopNotRunning_ReportsIt()
  {
    _svc.DesktopVersionLookup = () => throw new IOException("Bitwarden Desktop app is not running");

    Assert.Equal((false, "Bitwarden Desktop app is not running"), await _svc.UnlockWithBiometricsAsync());
  }

  [Fact]
  public async Task Verify_Approved_AdoptsTheNewSessionKey()
  {
    _svc.SetSession("old_key");
    EnqueueVersion();
    _factory.Enqueue(new FakeCliProcess(stdout: "new_key\n", stderr: Started));

    Assert.Equal((true, null), await _svc.VerifyWithBiometricsAsync());

    EnqueueVersion();
    _factory.Enqueue(StillRunning(Prompt));
    await _svc.VerifyWithBiometricsAsync();
    Assert.Equal("new_key", _factory.LastPsi!.Environment["BW_SESSION"]);
  }

  [Fact]
  public async Task Verify_SessionChangesBeforeTheCliStarts_Fails()
  {
    _svc.SetSession("old_key");
    _svc.DesktopVersionLookup = () =>
    {
      _svc.SetSession("newer_key");
      return Task.FromResult<Version?>(new Version(2026, 11, 2));
    };
    EnqueueVersion();
    _factory.Enqueue(new FakeCliProcess(stdout: "late_key\n", stderr: Started));

    Assert.Equal((false, null), await _svc.VerifyWithBiometricsAsync());
    Assert.Equal("newer_key", _factory.LastPsi!.Environment["BW_SESSION"]);
  }

  [Fact]
  public async Task Verify_Cancelled_KeepsTheSession()
  {
    _svc.SetSession("old_key");
    EnqueueVersion();
    _factory.Enqueue(StillRunning(Started, Prompt));

    Assert.Equal((false, null), await _svc.VerifyWithBiometricsAsync());
    Assert.True(_svc.IsUnlocked);
  }
}
