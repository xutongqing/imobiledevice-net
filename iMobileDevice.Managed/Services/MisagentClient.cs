namespace iMobileDevice.Managed.Services;

using System.Formats.Asn1;
using System.Text;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.Plist;

/// <summary>
/// Represents a parsed Apple provisioning profile (<c>.mobileprovision</c>) returned by <c>com.apple.misagent</c>.
/// </summary>
public sealed record ProvisioningProfile(byte[] RawData, PlistDictionary Plist)
{
    public string? Uuid => Plist.GetString("UUID");
    public string? Name => Plist.GetString("Name");
    public string? AppIdName => Plist.GetString("AppIDName");
    public string? TeamName => Plist.GetString("TeamName");
    public bool ProvisionsAllDevices => Plist.GetBoolean("ProvisionsAllDevices") ?? false;
    public PlistDictionary? Entitlements => Plist.GetDictionary("Entitlements");

    public DateTimeOffset? CreationDate =>
        Plist.TryGetValue("CreationDate", out PlistNode? node) && node is PlistDate d ? d.Value : null;

    public DateTimeOffset? ExpirationDate =>
        Plist.TryGetValue("ExpirationDate", out PlistNode? node) && node is PlistDate d ? d.Value : null;

    public IReadOnlyList<string> TeamIdentifiers => ReadStringArray(Plist.GetArray("TeamIdentifier"));
    public IReadOnlyList<string> ProvisionedDevices => ReadStringArray(Plist.GetArray("ProvisionedDevices"));

    /// <summary>
    /// Extracts the embedded plist from a CMS/PKCS#7 signed <c>.mobileprovision</c> blob (or raw XML/binary plist).
    /// </summary>
    public static ProvisioningProfile Parse(byte[] rawData)
    {
        ArgumentNullException.ThrowIfNull(rawData);
        if (rawData.Length == 0)
        {
            throw new InvalidDataException("Provisioning profile data is empty.");
        }

        byte[] plistBytes = ExtractEmbeddedPlistBytes(rawData);
        PlistNode parsed = PlistSerializer.Parse(plistBytes);
        if (parsed is not PlistDictionary dict)
        {
            throw new InvalidDataException($"Expected dictionary inside provisioning profile, found {parsed.Kind}.");
        }

        return new ProvisioningProfile(rawData, dict);
    }

    internal static byte[] ExtractEmbeddedPlistBytes(ReadOnlyMemory<byte> rawData)
    {
        // Primary path: CMS/PKCS#7 ContentInfo -> SignedData -> encapContentInfo -> eContent OCTET STRING.
        if (TryExtractCmsContent(rawData, out byte[]? cmsContent) && cmsContent is { Length: > 0 })
        {
            return cmsContent;
        }

        // Fallback: unwrapped binary or XML plist, or XML plist embedded inside an arbitrary envelope.
        ReadOnlySpan<byte> span = rawData.Span;
        if (span.StartsWith("bplist00"u8))
        {
            return span.ToArray();
        }

        int xmlStart = span.IndexOf("<?xml"u8);
        if (xmlStart < 0)
        {
            xmlStart = span.IndexOf("<plist"u8);
        }

        if (xmlStart >= 0)
        {
            ReadOnlySpan<byte> tail = span[xmlStart..];
            ReadOnlySpan<byte> endTag = "</plist>"u8;
            int endIdx = tail.IndexOf(endTag);
            if (endIdx >= 0)
            {
                return tail[..(endIdx + endTag.Length)].ToArray();
            }
        }

        throw new InvalidDataException("Unable to extract embedded plist from provisioning profile data.");
    }

    private static bool TryExtractCmsContent(ReadOnlyMemory<byte> derOrBer, out byte[]? content)
    {
        content = null;
        try
        {
            var reader = new AsnReader(derOrBer, AsnEncodingRules.BER);
            AsnReader contentInfo = reader.ReadSequence();
            string outerOid = contentInfo.ReadObjectIdentifier();
            if (!string.Equals(outerOid, "1.2.840.113549.1.7.2", StringComparison.Ordinal))
            {
                return false;
            }

            AsnReader signedDataWrapper = contentInfo.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true));
            AsnReader signedData = signedDataWrapper.ReadSequence();

            // Skip version (INTEGER) and digestAlgorithms (SET)
            _ = signedData.ReadEncodedValue();
            _ = signedData.ReadEncodedValue();

            // encapContentInfo (SEQUENCE)
            AsnReader encapContentInfo = signedData.ReadSequence();
            _ = encapContentInfo.ReadObjectIdentifier(); // 1.2.840.113549.1.7.1 (id-data)

            if (!encapContentInfo.HasData)
            {
                return false;
            }

            AsnReader eContentWrapper = encapContentInfo.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true));
            content = eContentWrapper.ReadOctetString();
            return content.Length > 0;
        }
        catch (AsnContentException)
        {
            return false;
        }
    }

    private static IReadOnlyList<string> ReadStringArray(PlistArray? array)
    {
        if (array is null || array.Count == 0)
        {
            return Array.Empty<string>();
        }

        var result = new List<string>(array.Count);
        foreach (PlistNode item in array)
        {
            if (item is PlistString s)
            {
                result.Add(s.Value);
            }
        }

        return result;
    }
}

public sealed class MisagentException : Exception
{
    public MisagentException(string message, int statusCode)
        : base(message)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }
}

/// <summary>
/// Pure managed client for <c>com.apple.misagent</c> (install, list, dump, and remove provisioning profiles).
/// </summary>
public sealed class MisagentClient : IAsyncDisposable
{
    public const string ServiceName = "com.apple.misagent";

    private readonly Stream stream;
    private readonly PlistServiceWire wire;
    private readonly SemaphoreSlim ioLock = new(1, 1);
    private int closed;

    public MisagentClient(Stream stream)
    {
        this.stream = stream ?? throw new ArgumentNullException(nameof(stream));
        wire = new PlistServiceWire(stream, PlistFormat.Xml);
    }

    public static async Task<MisagentClient> ConnectAsync(LockdownClient lockdown, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lockdown);
        Stream serviceStream = await lockdown.ConnectToServiceAsync(ServiceName, cancellationToken: cancellationToken).ConfigureAwait(false);
        return new MisagentClient(serviceStream);
    }

    /// <summary>
    /// Retrieves raw CMS provisioning profile blobs from the device (<c>CopyAll</c> for iOS 9.3+, or <c>Copy</c> when <paramref name="legacyCopy"/> is true).
    /// </summary>
    public async Task<IReadOnlyList<byte[]>> CopyAllRawAsync(bool legacyCopy = false, CancellationToken cancellationToken = default)
    {
        string messageType = legacyCopy ? "Copy" : "CopyAll";
        PlistDictionary reply = await ExchangeAsync(new PlistDictionary
        {
            ["MessageType"] = messageType,
            ["ProfileType"] = "Provisioning",
        }, messageType, cancellationToken).ConfigureAwait(false);

        PlistArray? payload = reply.GetArray("Payload");
        if (payload is null || payload.Count == 0)
        {
            return Array.Empty<byte[]>();
        }

        var result = new List<byte[]>(payload.Count);
        foreach (PlistNode item in payload)
        {
            if (item is PlistData data)
            {
                result.Add(data.Value);
            }
        }

        return result;
    }

    /// <summary>
    /// Lists and parses all installed provisioning profiles on the device.
    /// </summary>
    public async Task<IReadOnlyList<ProvisioningProfile>> ListAsync(bool legacyCopy = false, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<byte[]> rawProfiles = await CopyAllRawAsync(legacyCopy, cancellationToken).ConfigureAwait(false);
        var profiles = new List<ProvisioningProfile>(rawProfiles.Count);
        foreach (byte[] raw in rawProfiles)
        {
            profiles.Add(ProvisioningProfile.Parse(raw));
        }

        return profiles;
    }

    /// <summary>
    /// Installs a provisioning profile (<c>.mobileprovision</c> raw bytes) onto the device.
    /// </summary>
    public async Task InstallAsync(ReadOnlyMemory<byte> profileData, CancellationToken cancellationToken = default)
    {
        if (profileData.IsEmpty)
        {
            throw new ArgumentException("Provisioning profile data cannot be empty.", nameof(profileData));
        }

        await ExchangeAsync(new PlistDictionary
        {
            ["MessageType"] = "Install",
            ["Profile"] = profileData.ToArray(),
            ["ProfileType"] = "Provisioning",
        }, "Install", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads a <c>.mobileprovision</c> file from disk and installs it onto the device.
    /// </summary>
    public async Task InstallFileAsync(string profilePath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profilePath);
        byte[] data = await File.ReadAllBytesAsync(profilePath, cancellationToken).ConfigureAwait(false);
        await InstallAsync(data, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Removes the installed provisioning profile with the given UUID.
    /// </summary>
    public async Task RemoveAsync(string profileUuid, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileUuid);
        await ExchangeAsync(new PlistDictionary
        {
            ["MessageType"] = "Remove",
            ["ProfileID"] = profileUuid,
            ["ProfileType"] = "Provisioning",
        }, "Remove", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Removes all installed provisioning profiles from the device and returns the number removed.
    /// </summary>
    public async Task<int> ClearAsync(bool legacyCopy = false, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<ProvisioningProfile> profiles = await ListAsync(legacyCopy, cancellationToken).ConfigureAwait(false);
        int removed = 0;
        foreach (ProvisioningProfile profile in profiles)
        {
            if (!string.IsNullOrWhiteSpace(profile.Uuid))
            {
                await RemoveAsync(profile.Uuid, cancellationToken).ConfigureAwait(false);
                removed++;
            }
        }

        return removed;
    }

    /// <summary>
    /// Dumps installed provisioning profiles (or a single matching UUID) to <paramref name="destinationDirectory"/> as <c>&lt;UUID&gt;.mobileprovision</c>.
    /// </summary>
    public async Task<IReadOnlyList<string>> DumpAsync(
        string destinationDirectory,
        string? profileUuid = null,
        bool legacyCopy = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);
        Directory.CreateDirectory(destinationDirectory);

        IReadOnlyList<ProvisioningProfile> profiles = await ListAsync(legacyCopy, cancellationToken).ConfigureAwait(false);
        var writtenFiles = new List<string>();
        int fallbackIndex = 0;

        foreach (ProvisioningProfile profile in profiles)
        {
            if (!string.IsNullOrEmpty(profileUuid) &&
                !string.Equals(profile.Uuid, profileUuid, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string fileName = !string.IsNullOrWhiteSpace(profile.Uuid)
                ? $"{profile.Uuid}.mobileprovision"
                : $"profile-{++fallbackIndex}.mobileprovision";
            string targetPath = Path.Combine(destinationDirectory, fileName);
            await File.WriteAllBytesAsync(targetPath, profile.RawData, cancellationToken).ConfigureAwait(false);
            writtenFiles.Add(targetPath);
        }

        return writtenFiles;
    }

    private async Task<PlistDictionary> ExchangeAsync(PlistDictionary request, string operation, CancellationToken cancellationToken)
    {
        await ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref closed) != 0, this);
            PlistDictionary reply = await wire.ExchangeDictionaryAsync(request, cancellationToken).ConfigureAwait(false);
            long? statusRaw = reply.GetInt64("Status");
            if (!statusRaw.HasValue)
            {
                throw new InvalidDataException($"misagent '{operation}' reply is missing integer Status.");
            }

            int statusCode = unchecked((int)(statusRaw.Value & 0xFFFFFFFFL));
            if (statusCode != 0)
            {
                throw new MisagentException($"misagent '{operation}' failed with status code {statusCode} (0x{statusCode:X8}).", statusCode);
            }

            return reply;
        }
        finally
        {
            ioLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref closed, 1) == 0)
        {
            await stream.DisposeAsync().ConfigureAwait(false);
        }
    }
}
