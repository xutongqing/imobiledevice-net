namespace iMobileDevice.Managed.Recovery;

using System.Globalization;
using System.IO.Compression;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.Services;

public static class FirmwareSigning
{
    internal static async Task<PlistDictionary> ReadBuildIdentityAsync(ZipArchive ipsw, string hardwareModel,
        string behavior, string? variant, CancellationToken token)
    {
        if (behavior is not ("Update" or "Erase")) throw new ArgumentException("Expected Update or Erase.", nameof(behavior));
        var entry = ipsw.GetEntry("BuildManifest.plist") ?? throw new InvalidDataException("The IPSW has no BuildManifest.plist.");
        if (entry.Length is <= 0 or > 64 * 1024 * 1024) throw new InvalidDataException("Invalid build manifest length.");
        await using var stream = entry.Open();
        var bytes = new byte[(int)entry.Length];
        await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        var identities = PlistSerializer.Parse(bytes).AsDictionary().GetArray("BuildIdentities")?.OfType<PlistDictionary>()
            .Where(d => string.Equals(d.GetDictionary("Info")?.GetString("DeviceClass"), hardwareModel, StringComparison.OrdinalIgnoreCase)).ToArray() ?? [];
        if (variant != null) return identities.FirstOrDefault(d => d.GetDictionary("Info")?.GetString("Variant") == variant)
            ?? throw new InvalidDataException($"Firmware variant '{variant}' was not found for {hardwareModel}.");
        string preferred = behavior == "Update" ? "Upgrade Install (IPSW)" : "Erase Install (IPSW)";
        var matching = identities.Where(d => d.GetDictionary("Info")?.GetString("RestoreBehavior") == behavior).ToArray();
        return matching.FirstOrDefault(d => d.GetDictionary("Info")?.GetString("Variant")?.Contains(preferred, StringComparison.Ordinal) == true)
            ?? (behavior == "Update" ? matching.FirstOrDefault() : null)
            ?? throw new InvalidDataException($"No {behavior} build identity for {hardwareModel}.");
    }

    /// <summary>Requests Apple's AP IMG4 restore ticket for a local IPSW and a paired device in normal mode.</summary>
    public static async Task<PlistDictionary> RequestApTicketAsync(LockdownClient lockdown, string ipswPath, string behavior = "Update",
        string? variant = null, CancellationToken token = default)
    {
        var values = await lockdown.GetValueAsync(cancellationToken: token).ConfigureAwait(false) as PlistDictionary
            ?? throw new IOException("Lockdown returned no device properties.");
        async Task<PlistNode?> Optional(string key)
        {
            if (values.TryGetValue(key, out var value)) return value;
            try { return await lockdown.GetValueAsync(key: key, cancellationToken: token).ConfigureAwait(false); }
            catch (LockdownException e) when (e.ErrorCode == "MissingValue") { return null; }
        }
        if (await Optional("Image4Supported").ConfigureAwait(false) is not PlistBoolean { Value: true }) throw new NotSupportedException("An IMG4-capable device is required.");
        var model = values.GetString("HardwareModel") ?? throw new InvalidDataException("The device did not identify its hardware model.");
        using var archive = ZipFile.OpenRead(ipswPath);
        var identity = await ReadBuildIdentityAsync(archive, model, behavior, variant, token).ConfigureAwait(false);
        var manifest = identity.GetDictionary("Manifest") ?? throw new InvalidDataException("The identity has no firmware manifest.");
        var info = identity.GetDictionary("Info")!;
        var request = new PlistDictionary {
            ["@HostPlatformInfo"] = "mac", ["@VersionInfo"] = "libauthinstall-1104.0.9", ["@UUID"] = Guid.NewGuid().ToString().ToUpperInvariant(),
            ["@ApImg4Ticket"] = true, ["@BBTicket"] = true, ["ApECID"] = values["UniqueChipID"], ["ApProductionMode"] = true, ["ApSecurityMode"] = true
        };
        foreach (string key in new[] { "UniqueBuildID", "ApChipID", "ApBoardID", "ApSecurityDomain", "Ap,OSEnvironment", "Ap,OSLongVersion",
            "Ap,SDKPlatform", "PearlCertificationRootPub", "NeRDEpoch", "AllowNeRDBoot", "Ap,OSReleaseType", "Ap,ProductType", "Ap,Target", "Ap,TargetType",
            "Ap,ProductMarketingVersion", "Ap,Timestamp", "Ap,CurrentOSSecurityVersion", "Ap,EnableGroundhog", "Ap,EngineeringUseOnlyUnit",
            "Ap,EphemeralDataMode", "Ap,InternalUseOnlySW", "Ap,InternalUseOnlyUnit", "Ap,MinimumOSSecurityVersion", "Ap,RestoreSecurityOverrides0",
            "Ap,RestoreSecurityOverrides1", "Ap,RestoreSecurityOverrides2", "Ap,RestoreSecurityOverrides3", "Ap,SoftwareUpdateDeviceID",
            "Ap,UniqueTagList", "x86,OSLongVersion" })
            if (identity.TryGetValue(key, out var node)) request[key] = NumericValue(node);
        if (request.ContainsKey("NeRDEpoch")) request["PermitNeRDPivot"] = Array.Empty<byte>();
        if (info.GetBoolean("RequiresUIDMode") == true || info.GetUInt64("RequiresUIDMode") == 1) { request["UID_MODE"] = false; request["Ap,SikaFuse"] = 0; }
        var ap = await Optional("ApParameters").ConfigureAwait(false) as PlistDictionary;
        foreach (var (name, fallback) in new[] { ("ApNonce", "ApNonce"), ("SepNonce", "SEPNonce") })
        {
            var nonce = ap?.GetData(name);
            if (nonce is not { Length: > 0 }) nonce = (await Optional(fallback).ConfigureAwait(false) as PlistData)?.Value;
            if (nonce is { Length: > 0 }) request[name] = nonce;
        }
        if (info.GetArray("RequestManifestProperties") is { } properties)
            foreach (var prop in properties.OfType<PlistString>())
                if (!prop.Value.StartsWith('@') && !request.ContainsKey(prop.Value) && (identity.TryGetValue(prop.Value, out var v) || info.TryGetValue(prop.Value, out v)))
                    request[prop.Value] = v;
        foreach (var (key, node) in manifest)
        {
            if (key is "BasebandFirmware" or "SE,UpdatePayload" or "BaseSystem" or "Diags" or "Ap,ExclaveOS" || key.StartsWith("Cryptex1,", StringComparison.Ordinal)) continue;
            if (node is not PlistDictionary component || component.GetDictionary("Info") is not { } details ||
                details.GetBoolean("IsFTAB") == true || details.GetArray("RestoreRequestRules") is not { } rules) continue;
            var signed = new PlistDictionary();
            foreach (var (field, value) in component) if (field != "Info") signed[field] = value;
            foreach (var rule in rules.OfType<PlistDictionary>())
                if (rule.GetDictionary("Conditions") is { } conditions && conditions.All(MobileImageMounterClient.MatchesProductionRule)
                    && rule.GetDictionary("Actions") is { } actions)
                    foreach (var (field, value) in actions) if (value is not PlistInteger { UInt64Value: 255 }) signed[field] = value;
            if (component.GetBoolean("Trusted") == true && !signed.ContainsKey("Digest")) signed["Digest"] = Array.Empty<byte>();
            if (request.ContainsKey(key) || key.StartsWith('@')) throw new InvalidDataException($"Invalid component name: {key}.");
            request[key] = signed;
        }
        var reply = await AppleSigningService.RequestAsync(request, token).ConfigureAwait(false);
        if (reply.GetData("ApImg4Ticket") is not { Length: > 0 }) throw new IOException("Apple returned no AP IMG4 ticket.");
        return reply;
    }

    private static PlistNode NumericValue(PlistNode node) => node is PlistString text && text.Value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
        ? new PlistInteger(ulong.Parse(text.Value.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture)) : node;
}
