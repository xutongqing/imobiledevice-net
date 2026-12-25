namespace iMobileDevice.Managed.Recovery;

using System.Globalization;
using System.IO.Compression;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.Services;

public static partial class FirmwareSigning
{
    public static async Task<PlistDictionary> ReadBuildIdentityAsync(ZipArchive ipsw, string hardwareModel,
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
        if (variant != null) return identities.FirstOrDefault(d => d.GetDictionary("Info")?.GetString("Variant") == variant && d.GetDictionary("Info")?.GetString("RestoreBehavior") == behavior)
            ?? throw new InvalidDataException($"Firmware variant '{variant}' was not found for {hardwareModel}.");
        string preferred = behavior == "Update" ? "Upgrade Install (IPSW)" : "Erase Install (IPSW)";
        var matching = identities.Where(d => d.GetDictionary("Info")?.GetString("RestoreBehavior") == behavior).ToArray();
        return matching.FirstOrDefault(d => d.GetDictionary("Info")?.GetString("Variant")?.Contains(preferred, StringComparison.Ordinal) == true)
            ?? (behavior == "Update" ? matching.FirstOrDefault() : null)
            ?? throw new InvalidDataException($"No {behavior} build identity for {hardwareModel}.");
    }

    /// <summary>Requests Apple's AP IMG4 restore ticket for a local IPSW and a paired device in normal mode.</summary>
    public static async Task<PlistDictionary> RequestApTicketAsync(LockdownClient lockdown, string ipswPath, string behavior = "Update",
        string? variant = null, CancellationToken token = default) =>
        (await RequestApBatchAsync(lockdown, ipswPath, [], behavior, variant, token).ConfigureAwait(false)).Response;

    public static async Task<FirmwareTicketBatch> RequestApBatchAsync(LockdownClient lockdown, string ipswPath,
        IEnumerable<PlistDictionary> peripheralRequests, string behavior = "Update", string? variant = null, CancellationToken token = default)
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
        foreach (var key in new[] { "ApParameters", "ApNonce", "SEPNonce", "FirmwarePreflightInfo" })
            if (!values.ContainsKey(key) && await Optional(key).ConfigureAwait(false) is { } value) values[key] = value;
        return await RequestAsync(values, ipswPath, peripheralRequests, behavior, variant, token).ConfigureAwait(false);
    }

    public static async Task<PlistDictionary> RequestApTicketAsync(RecoveryModel model, RecoveryIdentity identity, string ipswPath,
        string behavior = "Update", string? variant = null, CancellationToken token = default) =>
        (await RequestApBatchAsync(model, identity, ipswPath, [], behavior, variant, token).ConfigureAwait(false)).Response;

    public static Task<FirmwareTicketBatch> RequestApBatchAsync(RecoveryModel model, RecoveryIdentity identity, string ipswPath,
        IEnumerable<PlistDictionary> peripheralRequests, string behavior = "Update", string? variant = null, CancellationToken token = default)
    {
        if (model.HardwareModel == null || identity.Ecid == 0 || identity.ApNonce.Length == 0 ||
            identity.ChipId != model.ChipId || identity.BoardId != model.BoardId || (identity.BootFlags & 4) == 0)
            throw new InvalidDataException("Expected a matching IMG4 Recovery identity with ECID and AP nonce.");
        return RequestAsync(new PlistDictionary { ["HardwareModel"] = model.HardwareModel, ["UniqueChipID"] = identity.Ecid,
            ["ApNonce"] = identity.ApNonce, ["SEPNonce"] = identity.SepNonce }, ipswPath, peripheralRequests, behavior, variant, token);
    }

    private static async Task<FirmwareTicketBatch> RequestAsync(PlistDictionary values, string ipswPath,
        IEnumerable<PlistDictionary> peripheralRequests, string behavior, string? variant, CancellationToken token)
    {
        var model = values.GetString("HardwareModel") ?? throw new InvalidDataException("The device did not identify its hardware model.");
        using var archive = ZipFile.OpenRead(ipswPath);
        var identity = await ReadBuildIdentityAsync(archive, model, behavior, variant, token).ConfigureAwait(false);
        var request = BuildRequest(values, identity);
        return await RequestBatchAsync(request, peripheralRequests, token).ConfigureAwait(false);
    }

    public static PlistDictionary BuildRequest(PlistDictionary values, PlistDictionary identity)
    {
        var manifest = identity.GetDictionary("Manifest") ?? throw new InvalidDataException("The identity has no firmware manifest.");
        var info = identity.GetDictionary("Info") ?? throw new InvalidDataException("Missing build info.");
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
        var ap = values.GetDictionary("ApParameters");
        foreach (var (name, fallback) in new[] { ("ApNonce", "ApNonce"), ("SepNonce", "SEPNonce") })
        {
            var nonce = ap?.GetData(name);
            if (nonce is not { Length: > 0 }) nonce = values.GetData(fallback);
            if (nonce is { Length: > 0 }) request[name] = nonce;
        }
        if (info.GetArray("RequestManifestProperties") is { } properties)
            foreach (var prop in properties.OfType<PlistString>())
                if (!prop.Value.StartsWith('@') && !request.ContainsKey(prop.Value) && (identity.TryGetValue(prop.Value, out var v) || info.TryGetValue(prop.Value, out v)))
                    request[prop.Value] = v;
        var ruleParameters = new PlistDictionary
        {
            ["ApProductionMode"] = request["ApProductionMode"], ["ApSecurityMode"] = request["ApSecurityMode"], ["ApSupportsImg4"] = true,
        };
        foreach (var parameter in new[] { "DemotionPolicy", "ApInRomDFU" })
            if (values.TryGetValue(parameter, out var condition)) ruleParameters[parameter] = condition;
        foreach (var (key, node) in manifest)
        {
            if (key is "BasebandFirmware" or "SE,UpdatePayload" or "BaseSystem" or "Diags" or "Ap,ExclaveOS" || key.StartsWith("Cryptex1,", StringComparison.Ordinal)) continue;
            if (node is not PlistDictionary component || component.GetDictionary("Info") is not { } details ||
                details.GetBoolean("IsFTAB") == true || details.GetArray("RestoreRequestRules") is not { } rules) continue;
            var signed = ApplyRestoreRules(component, ruleParameters, rules);
            if (component.GetBoolean("Trusted") == true && !signed.ContainsKey("Digest")) signed["Digest"] = Array.Empty<byte>();
            if (request.ContainsKey(key) || key.StartsWith('@')) throw new InvalidDataException($"Invalid component name: {key}.");
            request[key] = signed;
        }
        if (values.GetDictionary("FirmwarePreflightInfo") is { } cellular && cellular.GetData("ChipSerialNo") is { Length: > 0 } serial &&
            cellular.ContainsKey("ChipID") && cellular.ContainsKey("CertID") && manifest.GetDictionary("BasebandFirmware") is { } firmware)
        {
            request["BbSNUM"] = serial;
            request["BbChipID"] = NumericValue(cellular["ChipID"]);
            request["BbGoldCertId"] = NumericValue(cellular["CertID"]);
            if (cellular.GetData("Nonce") is { } nonce) request["BbNonce"] = nonce;
            foreach (var key in new[] { "BbProvisioningManifestKeyHash", "BbActivationManifestKeyHash", "BbCalibrationManifestKeyHash",
                "BbFactoryActivationManifestKeyHash", "BbFDRSecurityKeyHash", "BbSkeyId" })
                if (identity.TryGetValue(key, out var field)) request[key] = NumericValue(field);
            var baseband = new PlistDictionary();
            foreach (var (key, field) in firmware) if (key != "Info") baseband[key] = field;
            if (request.GetUInt64("BbChipID") == 0x68)
            {
                string prefix = request.GetUInt64("BbGoldCertId") is 0x26F3FACC or 0x5CF2EC4E or 0x8399785A ? "PSI2" : "PSI";
                baseband.Remove(prefix + "-PartialDigest");
                baseband.Remove("Restore" + prefix + "-PartialDigest");
            }
            request["BasebandFirmware"] = baseband;
            if (cellular.GetUInt64("EUICCChipID") is >= 5)
            {
                request["@eUICC,Ticket"] = true;
                request["eUICC,ChipID"] = cellular["EUICCChipID"];
                request["eUICC,ApProductionMode"] = true;
                if (cellular.TryGetValue("EUICCCSN", out var eid)) request["eUICC,EID"] = eid;
                if (cellular.TryGetValue("EUICCCertIdentifier", out var root)) request["eUICC,RootKeyIdentifier"] = root;
                foreach (string kind in new[] { "Gold", "Main" })
                {
                    var key = "eUICC," + kind;
                    if (manifest.GetDictionary(key)?.GetData("Digest") is not { } digest) continue;
                    var entry = request.GetDictionary(key) ?? new PlistDictionary { ["Digest"] = digest };
                    if (cellular.GetData("EUICC" + kind + "Nonce") is { } value) entry["Nonce"] = value;
                    request[key] = entry;
                }
            }
        }
        return request;
    }

    private static PlistNode NumericValue(PlistNode node) => node is PlistString text && text.Value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
        ? new PlistInteger(ulong.Parse(text.Value.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture)) : node;
}
