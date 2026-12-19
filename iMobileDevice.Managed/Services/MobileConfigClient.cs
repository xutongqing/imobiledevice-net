namespace iMobileDevice.Managed.Services;

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.Plist;

/// <summary>
/// Target screens for <see cref="MobileConfigClient.SetWallpaperAsync"/>.
/// </summary>
public enum MobileConfigWallpaperTarget
{
    LockScreen = 1,
    HomeScreen = 2,
    Both = 3,
}

/// <summary>
/// Metadata summary for a configuration profile returned by <c>com.apple.mobile.MCInstall</c> <c>GetProfileList</c>.
/// </summary>
public sealed record MobileConfigProfileSummary(
    string Identifier,
    string? DisplayName,
    string? Organization,
    string? Uuid,
    long? Version,
    string? Description,
    PlistDictionary RawMetadata);

/// <summary>
/// Complete profile list result from <see cref="MobileConfigClient.GetProfileListAsync"/>.
/// </summary>
public sealed record MobileConfigProfileList(
    IReadOnlyList<string> OrderedIdentifiers,
    IReadOnlyDictionary<string, MobileConfigProfileSummary> Profiles,
    PlistDictionary RawReply);

public sealed class MobileConfigException : Exception
{
    public MobileConfigException(string message, string? status = null, PlistDictionary? reply = null)
        : base(message)
    {
        Status = status;
        Reply = reply;
    }

    public string? Status { get; }
    public PlistDictionary? Reply { get; }
}

/// <summary>
/// Pure managed client for <c>com.apple.mobile.MCInstall</c> (configuration profiles, supervision escalation, cloud configuration, and device management settings).
/// </summary>
public sealed partial class MobileConfigClient : IAsyncDisposable
{
    public const string ServiceName = "com.apple.mobile.MCInstall";

    private readonly Stream stream;
    private readonly PlistServiceWire wire;
    private readonly SemaphoreSlim ioLock = new(1, 1);
    private int closed;

    public MobileConfigClient(Stream stream)
    {
        this.stream = stream ?? throw new ArgumentNullException(nameof(stream));
        wire = new PlistServiceWire(stream, PlistFormat.Xml);
    }

    public static async Task<MobileConfigClient> ConnectAsync(LockdownClient lockdown, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lockdown);
        Stream serviceStream = await lockdown.ConnectToServiceAsync(ServiceName, cancellationToken: cancellationToken).ConfigureAwait(false);
        return new MobileConfigClient(serviceStream);
    }

    public Task<PlistDictionary> HelloAsync(CancellationToken cancellationToken = default) =>
        SendAcknowledgedAsync(new PlistDictionary { ["RequestType"] = "Hello" }, cancellationToken);

    public Task<PlistDictionary> FlushAsync(CancellationToken cancellationToken = default) =>
        SendAcknowledgedAsync(new PlistDictionary { ["RequestType"] = "Flush" }, cancellationToken);

    /// <summary>
    /// Lists installed configuration profiles and their metadata (<c>GetProfileList</c>).
    /// </summary>
    public async Task<MobileConfigProfileList> GetProfileListAsync(CancellationToken cancellationToken = default)
    {
        PlistDictionary reply = await SendAcknowledgedAsync(new PlistDictionary
        {
            ["RequestType"] = "GetProfileList",
        }, cancellationToken).ConfigureAwait(false);

        var ordered = new List<string>();
        if (reply.GetArray("OrderedIdentifiers") is { } arr)
        {
            foreach (PlistNode node in arr)
            {
                if (node is PlistString s)
                {
                    ordered.Add(s.Value);
                }
            }
        }

        var profiles = new Dictionary<string, MobileConfigProfileSummary>(StringComparer.Ordinal);
        if (reply.GetDictionary("ProfileMetadata") is { } metadata)
        {
            foreach ((string identifier, PlistNode node) in metadata)
            {
                PlistDictionary dict = node as PlistDictionary ?? new PlistDictionary();
                profiles[identifier] = new MobileConfigProfileSummary(
                    Identifier: identifier,
                    DisplayName: dict.GetString("PayloadDisplayName"),
                    Organization: dict.GetString("PayloadOrganization"),
                    Uuid: dict.GetString("PayloadUUID"),
                    Version: dict.GetInt64("PayloadVersion"),
                    Description: dict.GetString("PayloadDescription"),
                    RawMetadata: dict);
            }
        }

        return new MobileConfigProfileList(ordered, profiles, reply);
    }

    /// <summary>
    /// Installs a <c>.mobileconfig</c> profile payload (<c>InstallProfile</c>).
    /// </summary>
    public Task<PlistDictionary> InstallProfileAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        if (payload.IsEmpty)
        {
            throw new ArgumentException("Configuration profile payload cannot be empty.", nameof(payload));
        }

        return SendAcknowledgedAsync(new PlistDictionary
        {
            ["RequestType"] = "InstallProfile",
            ["Payload"] = payload.ToArray(),
        }, cancellationToken);
    }

    /// <summary>
    /// Reads a <c>.mobileconfig</c> file from disk and installs it onto the device.
    /// </summary>
    public async Task<PlistDictionary> InstallProfileFileAsync(string filePath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        byte[] bytes = await File.ReadAllBytesAsync(filePath, cancellationToken).ConfigureAwait(false);
        return await InstallProfileAsync(bytes, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Removes an installed configuration profile by identifier, automatically looking up its UUID and version first.
    /// </summary>
    public async Task<PlistDictionary> RemoveProfileAsync(string profileIdentifier, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileIdentifier);
        MobileConfigProfileList list = await GetProfileListAsync(cancellationToken).ConfigureAwait(false);
        if (!list.Profiles.TryGetValue(profileIdentifier, out MobileConfigProfileSummary? summary))
        {
            throw new MobileConfigException($"Configuration profile '{profileIdentifier}' is not installed.", "NotFound");
        }

        string uuid = summary.Uuid ?? string.Empty;
        long version = summary.Version ?? 1L;
        return await RemoveProfileAsync(profileIdentifier, uuid, version, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Removes an installed configuration profile using explicit identifier, UUID, and version metadata.
    /// </summary>
    public Task<PlistDictionary> RemoveProfileAsync(
        string profileIdentifier,
        string payloadUuid,
        long payloadVersion = 1,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileIdentifier);

        var identifierDict = new PlistDictionary
        {
            ["PayloadType"] = "Configuration",
            ["PayloadIdentifier"] = profileIdentifier,
            ["PayloadUUID"] = payloadUuid ?? string.Empty,
            ["PayloadVersion"] = payloadVersion,
        };

        byte[] serializedIdentifier = PlistSerializer.WriteXml(identifierDict);
        return SendAcknowledgedAsync(new PlistDictionary
        {
            ["RequestType"] = "RemoveProfile",
            ["ProfileIdentifier"] = serializedIdentifier,
        }, cancellationToken);
    }

    /// <summary>
    /// Stores a profile for a specific purpose (<c>StoreProfile</c>).
    /// </summary>
    public Task<PlistDictionary> StoreProfileAsync(string purpose, ReadOnlyMemory<byte> profileData, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
        if (profileData.IsEmpty)
        {
            throw new ArgumentException("Profile data cannot be empty.", nameof(profileData));
        }

        return SendAcknowledgedAsync(new PlistDictionary
        {
            ["RequestType"] = "StoreProfile",
            ["Purpose"] = purpose,
            ["ProfileData"] = profileData.ToArray(),
        }, cancellationToken);
    }

    /// <summary>
    /// Retrieves a previously stored profile for a given purpose (<c>GetStoredProfile</c>).
    /// </summary>
    public async Task<byte[]?> GetStoredProfileAsync(string purpose, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
        PlistDictionary reply = await SendAcknowledgedAsync(new PlistDictionary
        {
            ["RequestType"] = "GetStoredProfile",
            ["Purpose"] = purpose,
        }, cancellationToken).ConfigureAwait(false);

        return reply.GetData("ProfileData");
    }

    /// <summary>
    /// Reads the device's DEP / Automated Device Enrollment cloud configuration (<c>GetCloudConfiguration</c>).
    /// </summary>
    public async Task<PlistDictionary> GetCloudConfigurationAsync(CancellationToken cancellationToken = default)
    {
        PlistDictionary reply = await SendAcknowledgedAsync(new PlistDictionary
        {
            ["RequestType"] = "GetCloudConfiguration",
        }, cancellationToken).ConfigureAwait(false);

        return reply.GetDictionary("CloudConfiguration") ?? new PlistDictionary();
    }

    /// <summary>
    /// Sets the device's cloud/supervision configuration (<c>SetCloudConfiguration</c>).
    /// </summary>
    public Task<PlistDictionary> SetCloudConfigurationAsync(PlistDictionary cloudConfiguration, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(cloudConfiguration);
        return SendAcknowledgedAsync(new PlistDictionary
        {
            ["RequestType"] = "SetCloudConfiguration",
            ["CloudConfiguration"] = cloudConfiguration,
        }, cancellationToken);
    }

    /// <summary>
    /// Instructs the device to download and apply its DEP cloud configuration (<c>DownloadAndApplyCloudConfiguration</c>).
    /// </summary>
    public Task<PlistDictionary> DownloadAndApplyCloudConfigurationAsync(CancellationToken cancellationToken = default) =>
        SendAcknowledgedAsync(new PlistDictionary
        {
            ["RequestType"] = "DownloadAndApplyCloudConfiguration",
        }, cancellationToken);

    public Task<PlistDictionary> DownloadAndApplyCloudConfigurationAsync(string username, string password, CancellationToken token = default) =>
        SendAcknowledgedAsync(new PlistDictionary
        {
            ["RequestType"] = "DownloadAndApplyCloudConfiguration", ["MDMUsername"] = username, ["MDMPassword"] = password,
        }, token);

    /// <summary>
    /// Toggles the device's Wi-Fi radio power state (<c>SetWiFiPowerState</c>).
    /// </summary>
    public Task<PlistDictionary> SetWiFiPowerStateAsync(bool enabled, CancellationToken cancellationToken = default) =>
        SendAcknowledgedAsync(new PlistDictionary
        {
            ["RequestType"] = "SetWiFiPowerState",
            ["PowerState"] = enabled,
        }, cancellationToken);

    /// <summary>
    /// Queries device security posture (<c>SecurityInfo</c>). Usually requires supervision escalation first.
    /// </summary>
    public async Task<PlistDictionary> GetSecurityInfoAsync(CancellationToken cancellationToken = default)
    {
        PlistDictionary reply = await SendAcknowledgedAsync(new PlistDictionary
        {
            ["RequestType"] = "SecurityInfo",
        }, cancellationToken).ConfigureAwait(false);

        return reply.GetDictionary("SecurityInfo") ?? reply;
    }

    /// <summary>
    /// Requests an escrow/unlock token from a supervised device (<c>RequestUnlockToken</c>).
    /// </summary>
    public async Task<byte[]?> RequestUnlockTokenAsync(CancellationToken cancellationToken = default)
    {
        PlistDictionary reply = await SendAcknowledgedAsync(new PlistDictionary
        {
            ["RequestType"] = "RequestUnlockToken",
        }, cancellationToken).ConfigureAwait(false);

        return reply.GetData("UnlockToken");
    }

    /// <summary>
    /// Clears the device passcode using an unlock token (<c>ClearPasscode</c>).
    /// </summary>
    public Task<PlistDictionary> ClearPasscodeAsync(ReadOnlyMemory<byte> unlockToken, CancellationToken cancellationToken = default)
    {
        if (unlockToken.IsEmpty)
        {
            throw new ArgumentException("Unlock token cannot be empty.", nameof(unlockToken));
        }

        return SendAcknowledgedAsync(new PlistDictionary
        {
            ["RequestType"] = "ClearPasscode",
            ["UnlockToken"] = unlockToken.ToArray(),
        }, cancellationToken);
    }

    /// <summary>
    /// Clears the restrictions passcode on a supervised device (<c>ClearRestrictionsPassword</c>).
    /// </summary>
    public Task<PlistDictionary> ClearRestrictionsPasswordAsync(CancellationToken cancellationToken = default) =>
        SendAcknowledgedAsync(new PlistDictionary
        {
            ["RequestType"] = "ClearRestrictionsPassword",
        }, cancellationToken);

    /// <summary>
    /// Sets the wallpaper on a supervised device via <c>ChangeSettings</c>.
    /// </summary>
    public Task<PlistDictionary> SetWallpaperAsync(
        ReadOnlyMemory<byte> imageData,
        MobileConfigWallpaperTarget target = MobileConfigWallpaperTarget.Both,
        CancellationToken cancellationToken = default)
    {
        if (imageData.IsEmpty)
        {
            throw new ArgumentException("Wallpaper image data cannot be empty.", nameof(imageData));
        }

        var settings = new PlistArray
        {
            new PlistDictionary
            {
                ["Item"] = "Wallpaper",
                ["Image"] = imageData.ToArray(),
                ["Where"] = (long)target,
            },
        };

        return SendAcknowledgedAsync(new PlistDictionary
        {
            ["RequestType"] = "ChangeSettings",
            ["Settings"] = settings,
        }, cancellationToken);
    }

    /// <summary>
    /// Erases the device (<c>EraseDevice</c>).
    /// </summary>
    public Task<PlistDictionary> EraseDeviceAsync(
        bool preserveDataPlan = false,
        bool disallowProximitySetup = false,
        CancellationToken cancellationToken = default) =>
        SendAcknowledgedAsync(new PlistDictionary
        {
            ["RequestType"] = "EraseDevice",
            ["PreserveDataPlan"] = preserveDataPlan,
            ["DisallowProximitySetup"] = disallowProximitySetup,
        }, cancellationToken);

    /// <summary>
    /// Performs supervision identity challenge-response escalation (<c>Escalate</c> / <c>EscalateResponse</c>)
    /// using an X.509 supervision identity with its RSA or EC private key.
    /// </summary>
    public async Task EscalateAsync(X509Certificate2 supervisorIdentity, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(supervisorIdentity);
        await ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { await EscalateLockedAsync(supervisorIdentity, cancellationToken).ConfigureAwait(false); }
        finally { ioLock.Release(); }
    }

    private async Task EscalateLockedAsync(X509Certificate2 supervisorIdentity, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref closed) != 0, this);
        if (!supervisorIdentity.HasPrivateKey) throw new ArgumentException("The supervision identity requires its private key.");
        PlistDictionary challengeReply = await wire.ExchangeDictionaryAsync(new PlistDictionary
        {
            ["RequestType"] = "Escalate",
            ["SupervisorCertificate"] = supervisorIdentity.RawData,
        }, cancellationToken).ConfigureAwait(false);

        EnsureAcknowledged(challengeReply, "Escalate");
        byte[]? challenge = challengeReply.GetData("Challenge");
        if (challenge is null || challenge.Length == 0)
        {
            throw new MobileConfigException("MCInstall Escalate reply did not include a Challenge.", challengeReply.GetString("Status"), challengeReply);
        }

        byte[] signature = SupervisionSignature.Sign(supervisorIdentity, challenge);
        PlistDictionary responseReply = await wire.ExchangeDictionaryAsync(new PlistDictionary
        {
            ["RequestType"] = "EscalateResponse",
            ["SignedRequest"] = signature,
        }, cancellationToken).ConfigureAwait(false);

        EnsureAcknowledged(responseReply, "EscalateResponse");
        var migrated = await wire.ExchangeDictionaryAsync(new PlistDictionary { ["RequestType"] = "ProceedWithKeybagMigration" }, cancellationToken).ConfigureAwait(false);
        EnsureAcknowledged(migrated, "ProceedWithKeybagMigration");
    }

    /// <summary>
    /// Sends an arbitrary request dictionary to <c>com.apple.mobile.MCInstall</c> and returns the raw reply dictionary.
    /// </summary>
    public async Task<PlistDictionary> SendRawRequestAsync(PlistDictionary request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        await ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref closed) != 0, this);
            return await wire.ExchangeDictionaryAsync(request, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ioLock.Release();
        }
    }

    private async Task<PlistDictionary> SendAcknowledgedAsync(PlistDictionary request, CancellationToken cancellationToken)
    {
        PlistDictionary reply = await SendRawRequestAsync(request, cancellationToken).ConfigureAwait(false);
        EnsureAcknowledged(reply, request.GetString("RequestType") ?? "Request");
        return reply;
    }

    private static void EnsureAcknowledged(PlistDictionary reply, string requestType)
    {
        string? status = reply.GetString("Status");
        if (string.Equals(status, "Acknowledged", StringComparison.Ordinal))
        {
            return;
        }

        string detail = FormatErrorChain(reply.GetArray("ErrorChain"));
        string message = string.IsNullOrEmpty(detail)
            ? $"MCInstall '{requestType}' failed with status '{status ?? "missing"}'."
            : $"MCInstall '{requestType}' failed with status '{status ?? "missing"}': {detail}";
        throw new MobileConfigException(message, status, reply);
    }

    private static string FormatErrorChain(PlistArray? chain)
    {
        if (chain is null || chain.Count == 0)
        {
            return string.Empty;
        }

        var parts = new List<string>(chain.Count);
        foreach (PlistNode node in chain)
        {
            if (node is not PlistDictionary entry)
            {
                continue;
            }

            string? domain = entry.GetString("ErrorDomain");
            long? code = entry.GetInt64("ErrorCode");
            string? desc = entry.GetString("LocalizedDescription") ?? entry.GetString("USEnglishDescription");
            if (!string.IsNullOrEmpty(desc))
            {
                parts.Add(domain is not null && code.HasValue ? $"{desc} ({domain}:{code.Value})" : desc);
            }
            else if (domain is not null)
            {
                parts.Add(code.HasValue ? $"{domain}:{code.Value}" : domain);
            }
        }

        return string.Join(" -> ", parts);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref closed, 1) == 0)
        {
            await stream.DisposeAsync().ConfigureAwait(false);
        }
    }
}
