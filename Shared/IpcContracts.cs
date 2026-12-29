using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace HoobiBitwarden.Ipc;

internal static class Ops
{
  public const string GetItem = "getItem";
  public const string Reveal = "reveal";
  public const string Copy = "copy";
  public const string GetTotp = "getTotp";
  public const string OpenUri = "openUri";
  public const string VerifyReprompt = "verifyReprompt";
  public const string ShowItem = "showItem";
  public const string NewItem = "newItem";
  public const string ShowGenerator = "showGenerator";
  public const string Locked = "locked";
  public const string ListFilters = "listFilters";
  public const string VaultChanged = "vaultChanged";
  public const string GetEditableItem = "getEditableItem";
  public const string GetPasswordHistory = "getPasswordHistory";
  public const string CreateItem = "createItem";
  public const string UpdateItem = "updateItem";
  public const string DeleteItem = "deleteItem";
  public const string ArchiveItem = "archiveItem";
  public const string MoveItem = "moveItem";
  public const string SetCollections = "setCollections";
  public const string DownloadAttachment = "downloadAttachment";
  public const string UploadAttachment = "uploadAttachment";
  public const string DeleteAttachment = "deleteAttachment";
  public const string Generate = "generate";
  public const string ListGeneratorHistory = "listGeneratorHistory";
  public const string CopyGenerated = "copyGenerated";
  public const string RotatePassword = "rotatePassword";
  public const string RotateItem = "rotateItem";
  public const string ShowApiKeyLogin = "showApiKeyLogin";
  public const string ApiKeyLogin = "apiKeyLogin";
  public const string ShowUnlock = "showUnlock";
  public const string Unlock = "unlock";
  public const string SetServer = "setServer";
  public const string ShowLogin = "showLogin";
  public const string Login = "login";
  public const string SubmitDeviceVerification = "submitDeviceVerification";
  public const string CancelLogin = "cancelLogin";
  public const string ShowReprompt = "showReprompt";
  public const string ConfirmReprompt = "confirmReprompt";
  public const string CancelReprompt = "cancelReprompt";
  public const string ShowSettings = "showSettings";
  public const string GetSettings = "getSettings";
  public const string SetSetting = "setSetting";
  public const string SettingsChanged = "settingsChanged";
  public const string GetAbout = "getAbout";
  public const string CheckUpdates = "checkUpdates";
  public const string InstallUpdate = "installUpdate";
  public const string GetHotkeys = "getHotkeys";
  public const string SetHotkey = "setHotkey";
  public const string SetEnterAction = "setEnterAction";
  public const string ResetHotkeys = "resetHotkeys";
}

internal static class SettingKinds
{
  public const string Section = "section";
  public const string Toggle = "toggle";
  public const string Choice = "choice";
  public const string Text = "text";
  public const string Link = "link";
  public const string Expander = "expander";
}

internal static class SettingStatuses
{
  public const string Ok = "ok";
  public const string Error = "error";
}

internal static class SettingKeys
{
  public const string OpenLogs = "openLogs";
  public const string Hotkeys = "hotkeys";
  public const string UseApiKeyAuthentication = "useApiKeyAuthentication";
  public const string ServerRegion = "serverRegion";
  public const string ServerUrl = "serverUrl";
  public const string ServerAdvanced = "serverAdvanced";
  public const string ServerWebVaultUrl = "serverWebVaultUrl";
  public const string ServerApiUrl = "serverApiUrl";
  public const string ServerIdentityUrl = "serverIdentityUrl";
  public const string ServerIconsUrl = "serverIconsUrl";
  public const string ServerNotificationsUrl = "serverNotificationsUrl";
  public const string ServerEventsUrl = "serverEventsUrl";
  public const string ServerKeyConnectorUrl = "serverKeyConnectorUrl";
}

internal static class ParentValues
{
  public const string NonEmpty = "*";
}

internal static class AppChannels
{
  public const string Dev = "Dev";
  public const string Prerelease = "Prerelease";
  public const string Release = "Release";
}

internal static class UpdateStates
{
  public const string Off = "off";
  public const string UpToDate = "upToDate";
  public const string Available = "available";
  public const string Failed = "failed";
}

internal static class InstallStates
{
  public const string Installed = "installed";
  public const string OpenStore = "openStore";
  public const string Failed = "failed";
}

internal static class ServerRegions
{
  public const string Cloud = "cloud";
  public const string Eu = "eu";
  public const string SelfHosted = "selfHosted";
}

internal static class GeneratorKinds
{
  public const string Password = "password";
  public const string Passphrase = "passphrase";
}

internal static class IpcErrors
{
  public const string Reprompt = "reprompt";
  public const string Locked = "locked";
  public const string NotFound = "notFound";
  public const string Invalid = "invalid";
  public const string Failed = "failed";
  public const string Stale = "stale";
  public const string Conflict = "conflict";
  public const string Unknown = "unknown";
  public const string Premium = "premium";
  public const string TooLarge = "tooLarge";
  public const string NoStorage = "noStorage";
}

internal static class MessageTypes
{
  public const string Request = "req";
  public const string Response = "res";
  public const string Event = "evt";
}

internal static class ItemFields
{
  public const string Username = "username";
  public const string Password = "password";
  public const string Totp = "totp";
  public const string Notes = "notes";
  public const string CardholderName = "cardholderName";
  public const string CardBrand = "cardBrand";
  public const string CardNumber = "cardNumber";
  public const string CardExpiration = "cardExpiration";
  public const string CardCode = "cardCode";
  public const string IdentityName = "identityName";
  public const string IdentityUsername = "identityUsername";
  public const string IdentityCompany = "identityCompany";
  public const string IdentityEmail = "identityEmail";
  public const string IdentityPhone = "identityPhone";
  public const string IdentityAddress = "identityAddress";
  public const string SshPrivateKey = "sshPrivateKey";
  public const string SshPublicKey = "sshPublicKey";
  public const string SshFingerprint = "sshFingerprint";
  public const string UriPrefix = "uri:";
  public const string CustomPrefix = "custom:";
  public const string HistoryPrefix = "history:";
}

internal static class ItemRules
{
  public static readonly IReadOnlyDictionary<int, (int Id, string Label)[]> LinkTargets = new Dictionary<int, (int Id, string Label)[]>
  {
    [1] = [(100, "Username"), (101, "Password")],
    [3] = [(300, "Cardholder name"), (301, "Expiration month"), (302, "Expiration year"), (303, "Security code"), (304, "Brand"), (305, "Number")],
    [4] =
    [
      (400, "Title"), (416, "First name"), (401, "Middle name"), (417, "Last name"), (418, "Full name"), (413, "Username"), (409, "Company"),
      (412, "National insurance number"), (414, "Passport number"), (415, "Licence number"), (410, "Email"), (411, "Phone"),
      (402, "Address 1"), (403, "Address 2"), (404, "Address 3"), (405, "City / Town"), (406, "County / State"), (407, "Postcode"), (408, "Country"),
    ],
  };

  public static bool IsValidMonth(string? month) =>
    string.IsNullOrEmpty(month) || (int.TryParse(month, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value) && value is >= 1 and <= 12);

  public static bool IsValidLink(int type, int? linkedId) =>
    linkedId is { } id && LinkTargets.TryGetValue(type, out var targets) && targets.Any(t => t.Id == id);
}

internal sealed class IpcException : Exception
{
  public IpcException() : this(IpcErrors.Failed) { }

  public IpcException(string code) : base(code) { }

  public IpcException(string code, Exception innerException) : base(code, innerException) { }

  public string Code => Message;
}

internal sealed record Envelope(long Id, string Type, string? Op = null, JsonElement? Payload = null, string? Error = null);

internal sealed record ItemRequest(string Id);

internal sealed record FieldRequest(string Id, string Field, DateTime RevisionDate, int? Start = null, int? Length = null);

internal sealed record UriRequest(string Id, string Field, DateTime RevisionDate);

internal sealed record RepromptRequest(string Id, string? Password, string? Op = null, JsonElement? Payload = null, bool Biometric = false);

internal sealed record DialogRequest(long ReturnWindow, bool Force = false, SetServerRequest? Server = null);

internal sealed record ApiKeyLoginRequest(string ClientId, string ClientSecret);

internal sealed record ApiKeyLoginResponse(bool Success, string? Error);

internal sealed record UnlockDialogRequest(long ReturnWindow, bool RememberSession, bool WindowsHello);

internal sealed record UnlockRequest(string Password, bool RememberSession, bool Biometric = false);

internal sealed record UnlockResponse(bool Success, string? Error, bool LoggedOut = false);

internal sealed record SetServerRequest(
  string Region,
  string? BaseUrl,
  string? WebVaultUrl = null,
  string? ApiUrl = null,
  string? IdentityUrl = null,
  string? IconsUrl = null,
  string? NotificationsUrl = null,
  string? EventsUrl = null,
  string? KeyConnectorUrl = null);

internal sealed record SetServerResponse(bool Success, string? Error);

internal sealed record LoginDialogRequest(long ReturnWindow, bool RememberSession, string? CustomDataDir, SetServerRequest? Server = null);

internal sealed record LoginRequest(string Email, string Password, int? Method, string? Code, bool RememberSession);

internal sealed record LoginResponse(bool Success, string? Error, bool TwoFactorRequired = false, bool DeviceVerificationRequired = false);

internal sealed record DeviceVerificationRequest(string Code);

internal sealed record RepromptDialogRequest(long ReturnWindow, string Token, string ItemName, bool WindowsHello);

internal sealed record RepromptConfirmRequest(string Token, string? Password, bool Biometric = false);

internal sealed record RepromptConfirmResponse(bool Success, string? Error);

internal sealed record RepromptCancelRequest(string Token);

internal sealed record SecretResponse(string Value);

internal sealed record TotpResponse(string Code, int Remaining, int Period);

internal sealed record GraceDto(DateTime ExpiresUtc, int Seconds);

internal sealed record RepromptResponse(bool Verified, int CooldownSeconds, JsonElement? Result = null, GraceDto? Grace = null, string? Error = null);

internal sealed record FieldDto(string Key, string Label, string Group, string? Value, bool IsSecret, bool CanOpen = false, bool IsMultiline = false);

internal sealed record ItemDto(
  string Id,
  string Name,
  int Type,
  string? FolderName,
  string? OrganizationName,
  bool Favorite,
  bool Reprompt,
  bool RepromptRequired,
  DateTime? CreationDate,
  DateTime RevisionDate,
  DateTime? PasswordRevisionDate,
  IReadOnlyList<FieldDto> Fields,
  IReadOnlyList<AttachmentDto>? Attachments = null,
  string? IconPath = null,
  GraceDto? Grace = null,
  bool HasPassword = false,
  bool BiometricAvailable = false,
  int? PasswordHistoryCount = null);

internal sealed record AttachmentDto(string Id, string FileName, string? SizeName);

internal sealed record AttachmentRequest(string Id, DateTime RevisionDate, string? AttachmentId = null, string? Path = null);

internal sealed record GeneratorOptions(
  string Kind = GeneratorKinds.Password,
  int Length = 20,
  bool Uppercase = true,
  bool Lowercase = true,
  bool Numbers = true,
  bool Special = true,
  int MinNumber = 1,
  int MinSpecial = 1,
  bool AvoidAmbiguous = true,
  int Words = 4,
  string Separator = "-",
  bool Capitalize = false,
  bool IncludeNumber = false);

internal sealed record GeneratedResponse(string Value, long EntryId);

internal sealed record GeneratedEntry(long Id, string Kind, DateTime Created);

internal sealed record GeneratorHistoryResponse(IReadOnlyList<GeneratedEntry> Entries);

internal sealed record HistoryEntryRequest(long Id);

internal sealed record RotateRequest(string Id, DateTime RevisionDate, GeneratorOptions? Options = null, long? EntryId = null);

internal sealed record FilterRef(string Id, string Name, string? OrganizationId = null);

internal sealed record FiltersResponse(IReadOnlyList<FilterRef> Folders, IReadOnlyList<FilterRef> Collections, IReadOnlyList<FilterRef> Organizations);

internal sealed record UriEdit(string? Uri, int? Match = null);

internal sealed record CustomFieldEdit(string Name, string? Value, int Type, int? LinkedId = null);

internal sealed record LoginEdit(string? Username, string? Password, string? Totp, IReadOnlyList<UriEdit> Uris);

internal sealed record CardEdit(string? CardholderName, string? Brand, string? Number, string? ExpMonth, string? ExpYear, string? Code);

internal sealed record IdentityEdit(
  string? Title,
  string? FirstName,
  string? MiddleName,
  string? LastName,
  string? Address1,
  string? Address2,
  string? Address3,
  string? City,
  string? State,
  string? PostalCode,
  string? Country,
  string? Company,
  string? Email,
  string? Phone,
  string? Ssn,
  string? Username,
  string? PassportNumber,
  string? LicenseNumber);

internal sealed record SshKeyEdit(string? PrivateKey, string? PublicKey, string? Fingerprint);

internal sealed record EditableItem(
  string? Id,
  int Type,
  string Name,
  string? FolderId,
  string? OrganizationId,
  IReadOnlyList<string> CollectionIds,
  bool Favorite,
  bool Reprompt,
  string? Notes,
  DateTime? RevisionDate,
  IReadOnlyList<CustomFieldEdit> Fields,
  LoginEdit? Login = null,
  CardEdit? Card = null,
  IdentityEdit? Identity = null,
  SshKeyEdit? SshKey = null);

internal sealed record WriteRequest(string Id, DateTime RevisionDate, bool Permanent = false, string? OrganizationId = null, IReadOnlyList<string>? CollectionIds = null);

internal sealed record SavedResponse(string Id, DateTime RevisionDate);

internal sealed record PasswordHistoryResponse(IReadOnlyList<DateTime> LastUsed);

internal sealed record ChoiceDto(string Title, string Value, string? Description = null);

internal sealed record SettingDto(string Key, string Kind, string Label, string? Description, string? Value, IReadOnlyList<ChoiceDto>? Choices, string? Parent = null, string? ParentValue = null, string? Placeholder = null, string? Tooltip = null, string? Status = null, string? Confirm = null, IReadOnlyDictionary<string, string>? ReadOnlyValues = null, bool RevealsChildren = false);

internal sealed record SettingsResponse(IReadOnlyList<SettingDto> Settings);

internal sealed record AboutResponse(string Version, string? Commit, string Channel, bool IsStore);

internal sealed record UpdateResponse(string State, string? LatestVersion, string? ReleaseUrl, bool IsStore);

internal sealed record InstallResponse(string State);

internal sealed record SetSettingRequest(string Key, string Value);

internal sealed record SetSettingResponse(bool Success, string? Error);

internal sealed record ChordDto(int Key, int Modifiers, string Display);

internal sealed record HotkeyActionDto(string Id, string Title, ChordDto? Default, ChordDto? Current);

internal sealed record HotkeyGroupDto(string ItemType, string Title, string InheritedEnter, string CurrentEnter, IReadOnlyList<ChoiceDto> EnterChoices, IReadOnlyList<HotkeyActionDto> Actions);

internal sealed record HotkeysResponse(IReadOnlyList<HotkeyGroupDto> Groups);

internal sealed record SetHotkeyRequest(string ActionId, ChordDto? Chord);

internal sealed record SetEnterActionRequest(string ItemType, string? ActionId);

internal sealed record HotkeyResponse(bool Success, string? Error);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(Envelope))]
[JsonSerializable(typeof(ItemRequest))]
[JsonSerializable(typeof(FieldRequest))]
[JsonSerializable(typeof(UriRequest))]
[JsonSerializable(typeof(DialogRequest))]
[JsonSerializable(typeof(ApiKeyLoginRequest))]
[JsonSerializable(typeof(ApiKeyLoginResponse))]
[JsonSerializable(typeof(UnlockDialogRequest))]
[JsonSerializable(typeof(UnlockRequest))]
[JsonSerializable(typeof(UnlockResponse))]
[JsonSerializable(typeof(SetServerRequest))]
[JsonSerializable(typeof(SetServerResponse))]
[JsonSerializable(typeof(LoginDialogRequest))]
[JsonSerializable(typeof(LoginRequest))]
[JsonSerializable(typeof(LoginResponse))]
[JsonSerializable(typeof(DeviceVerificationRequest))]
[JsonSerializable(typeof(RepromptDialogRequest))]
[JsonSerializable(typeof(RepromptConfirmRequest))]
[JsonSerializable(typeof(RepromptConfirmResponse))]
[JsonSerializable(typeof(RepromptCancelRequest))]
[JsonSerializable(typeof(RepromptRequest))]
[JsonSerializable(typeof(SecretResponse))]
[JsonSerializable(typeof(TotpResponse))]
[JsonSerializable(typeof(RepromptResponse))]
[JsonSerializable(typeof(ItemDto))]
[JsonSerializable(typeof(FiltersResponse))]
[JsonSerializable(typeof(EditableItem))]
[JsonSerializable(typeof(WriteRequest))]
[JsonSerializable(typeof(SavedResponse))]
[JsonSerializable(typeof(PasswordHistoryResponse))]
[JsonSerializable(typeof(AttachmentRequest))]
[JsonSerializable(typeof(GeneratorOptions))]
[JsonSerializable(typeof(GeneratedResponse))]
[JsonSerializable(typeof(GeneratorHistoryResponse))]
[JsonSerializable(typeof(HistoryEntryRequest))]
[JsonSerializable(typeof(RotateRequest))]
[JsonSerializable(typeof(SettingsResponse))]
[JsonSerializable(typeof(SetSettingRequest))]
[JsonSerializable(typeof(SetSettingResponse))]
[JsonSerializable(typeof(AboutResponse))]
[JsonSerializable(typeof(UpdateResponse))]
[JsonSerializable(typeof(InstallResponse))]
[JsonSerializable(typeof(HotkeysResponse))]
[JsonSerializable(typeof(SetHotkeyRequest))]
[JsonSerializable(typeof(SetEnterActionRequest))]
[JsonSerializable(typeof(HotkeyResponse))]
internal sealed partial class IpcJson : JsonSerializerContext
{
  public static JsonElement ToElement<T>(T value, JsonTypeInfo<T> info) => JsonSerializer.SerializeToElement(value, info);

  public static T Read<T>(JsonElement? payload, JsonTypeInfo<T> info) =>
    payload is { ValueKind: JsonValueKind.Object } element && element.Deserialize(info) is { } value
      ? value
      : throw new IpcException(IpcErrors.Invalid);
}
