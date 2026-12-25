namespace iMobileDevice.Managed.RemoteXpc;

using System.Buffers.Binary;
using System.Globalization;
using iMobileDevice.Managed.Backup;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.Services;
using Map = System.Collections.Generic.Dictionary<string, object?>;

public sealed partial class CryptexClient
{
    internal const string DeveloperImageId = "com.apple.MobileAsset.DDI";

    /// <summary>Returns a cached Restore directory for the developer Cryptex, downloading it when needed.</summary>
    public static Task<string> FetchDeveloperImageAsync(CancellationToken token = default) =>
        DeveloperImageRepository.CryptexAsync(token);

    /// <summary>Personalizes and installs a signed developer disk image via cryptexd on iOS 26.4 and later.</summary>
    public Task<InstalledCryptex> InstallDeveloperImageAsync(string? restoreDirectory = null, CancellationToken token = default) =>
        InstallDeveloperImageAsync(restoreDirectory, false, token);

    internal async Task<InstalledCryptex> InstallDeveloperImageAsync(string? restoreDirectory, bool replace, CancellationToken token)
    {
        if (!Version.TryParse(rsd.OsVersion, out var version) || version < new Version(26, 4))
            throw new NotSupportedException("Developer disk image Cryptex installation requires iOS 26.4 or later.");
        rsd.RequireFeature(Service, "CryptexInstall");
        var mounter = new MobileImageMounterClient(rsd);
        bool mounted = await mounter.IsMountedAsync("Personalized", token).ConfigureAwait(false);
        if (mounted && !replace)
            throw new IOException("A personalized developer disk image is already mounted.");
        var existing = (await ListAsync(token).ConfigureAwait(false)).FirstOrDefault(item => item.Identifier == DeveloperImageId);

        var chip = await GetPersonalizationIdentifiersAsync(token).ConfigureAwait(false);
        ulong? productClass = chip.TryGetValue("img4_chip_clas", out var value) && value != null
            ? Convert.ToUInt64(value, CultureInfo.InvariantCulture) : null;
        var directory = restoreDirectory ?? await DeveloperImageRepository.CryptexAsync(token, productClass
            ?? throw new InvalidDataException("Missing developer image product class.")).ConfigureAwait(false);
        var bytes = await File.ReadAllBytesAsync(BackupStorage.Resolve(directory, "BuildManifest.plist"), token).ConfigureAwait(false);
        var identity = PlistSerializer.Parse(bytes).AsDictionary().GetArray("BuildIdentities")?.OfType<PlistDictionary>()
            .FirstOrDefault(id => id.GetDictionary("Info")?.GetString("Variant")?.EndsWith("Developer Disk Image Cryptex", StringComparison.Ordinal) == true)
            ?? throw new InvalidDataException("BuildManifest.plist contains no developer disk image Cryptex identity.");
        if (productClass.HasValue && Number(identity["Cryptex1,ProductClass"]) != productClass.Value)
            throw new InvalidDataException("Developer Cryptex product class does not match the device.");
        var components = identity.GetDictionary("Manifest") ?? throw new InvalidDataException("Missing Cryptex manifest.");
        FileStream OpenComponent(string key)
        {
            var path = components.GetDictionary(key)?.GetDictionary("Info")?.GetString("Path")
                ?? throw new InvalidDataException($"Missing path for {key}.");
            var stream = File.OpenRead(BackupStorage.Resolve(directory, path));
            if (stream.Length != 0) return stream;
            stream.Dispose();
            throw new InvalidDataException($"Empty Cryptex component {key}.");
        }

        await using var image = OpenComponent("Cryptex1,GenericDmg");
        await using var trustCache = OpenComponent("Cryptex1,GenericTrustCache");
        await using var info = OpenComponent("Cryptex1,CryptexInfoPlist");
        await using var volumeHash = OpenComponent("Cryptex1,GenericVolume");
        ulong nonceDomain = Number(identity["Cryptex1,NonceDomain"]);
        var nonce = UnwrapNonce(await GetNonceAsync(handle: nonceDomain, token: token).ConfigureAwait(false));
        var signed = await AppleSigningService.RequestAsync(BuildTicketRequest(identity, components, chip, nonce), token).ConfigureAwait(false);
        var ticketBytes = signed.GetData("Cryptex1,Ticket") ?? signed.GetData("ApImg4Ticket");
        if (ticketBytes is not { Length: > 0 }) throw new InvalidDataException("Apple returned no Cryptex ticket.");
        using var ticket = new MemoryStream(ticketBytes);
        var properties = new Map
        {
            ["MountedCryptex"] = false, ["Cryptex1,UseProductClass"] = identity["Cryptex1,UseProductClass"].AsBoolean(),
            ["Cryptex1,SubType"] = Number(identity["Cryptex1,SubType"]), ["Cryptex1,NonceDomain"] = nonceDomain,
            ["Cryptex1,Version"] = identity["Cryptex1,Version"].AsString(),
            ["Cryptex1,PreauthVersion"] = identity["Cryptex1,PreauthorizationVersion"].AsString()
        };

        // Remove the previous image only after preparing all replacement assets and their Apple ticket.
        if (existing != null) await UninstallAsync(existing.Identifier, existing.Version, token).ConfigureAwait(false);
        if (mounted && await mounter.IsMountedAsync("Personalized", token).ConfigureAwait(false))
            await mounter.UnmountAsync(true, token).ConfigureAwait(false);
        await InstallFilesAsync(properties, [("image", image), ("trustcache", trustCache), ("im4m", ticket),
            ("info", info), ("volumehash", volumeHash)], token).ConfigureAwait(false);
        return (await ListAsync(token).ConfigureAwait(false)).FirstOrDefault(item => item.Identifier == DeveloperImageId)
            ?? throw new IOException("cryptexd acknowledged installation, but did not list the developer image.");
    }

    private static ulong Number(PlistNode value)
    {
        if (value is PlistInteger integer) return integer.UInt64Value;
        var text = value.AsString();
        return text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? ulong.Parse(text.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture)
            : ulong.Parse(text, CultureInfo.InvariantCulture);
    }

    private static byte[] UnwrapNonce(byte[] blob)
    {
        if (blob.Length < 6) throw new InvalidDataException("Truncated Cryptex nonce.");
        uint length = BinaryPrimitives.ReadUInt32LittleEndian(blob.AsSpan(blob.Length - 4));
        if (length == 0 || length > blob.Length - 6) throw new InvalidDataException("Invalid Cryptex nonce length.");
        return blob.AsSpan(2, (int)length).ToArray();
    }

    private static PlistDictionary BuildTicketRequest(PlistDictionary identity, PlistDictionary components, Map chip, byte[] nonce)
    {
        byte[] udid = new byte[16];
        BinaryPrimitives.WriteUInt64BigEndian(udid, Convert.ToUInt64(chip["img4_chip_chip"], CultureInfo.InvariantCulture));
        BinaryPrimitives.WriteUInt64BigEndian(udid.AsSpan(8), Convert.ToUInt64(chip["img4_chip_ecid"], CultureInfo.InvariantCulture));
        var request = new PlistDictionary
        {
            ["@HostPlatformInfo"] = "mac", ["@VersionInfo"] = "libauthinstall-1104.0.9", ["@UUID"] = Guid.NewGuid().ToString().ToUpperInvariant(),
            ["@Cryptex1,Ticket"] = true, ["Cryptex1,ChipID"] = Number(identity["Cryptex1,ChipID"]),
            ["Cryptex1,ProductClass"] = Number(identity["Cryptex1,ProductClass"]), ["Cryptex1,Nonce"] = nonce,
            ["Cryptex1,UDID"] = udid, ["Cryptex1,ProductionMode"] = Convert.ToBoolean(chip["img4_chip_cpro"], CultureInfo.InvariantCulture),
            ["Cryptex1,UniqueTagList"] = Array.Empty<byte>()
        };
        foreach (var key in new[] { "Cryptex1,Type", "Cryptex1,SubType", "Cryptex1,UseProductClass", "Cryptex1,NonceDomain",
            "Cryptex1,Version", "Cryptex1,PreauthorizationVersion" }) request[key] = identity[key];
        foreach (var (key, value) in components)
        {
            if (!key.StartsWith("Cryptex1,", StringComparison.Ordinal) || value is not PlistDictionary entry ||
                entry.GetDictionary("Info")?.GetBoolean("Personalize") != true) continue;
            if (entry.GetData("Digest") is not { Length: > 0 } digest || request.ContainsKey(key))
                throw new InvalidDataException($"Invalid personalized Cryptex component {key}.");
            request[key] = new PlistDictionary { ["Digest"] = digest };
        }
        return request;
    }

    /// <summary>Install five signed assets on a supported device. Input streams stay open and must start at offset zero.</summary>
    public Task InstallAsync(Stream image, Stream trustCache, Stream ticket, Stream info, Stream volumeHash, Map properties,
        long imageTypeIndex = 10, ulong persistence = 2, ulong noncePersistence = 1, ulong auth = 0, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(properties);
        ArgumentOutOfRangeException.ThrowIfNegative(imageTypeIndex);
        (string Name, Stream Source)[] files = [("image", image), ("trustcache", trustCache), ("im4m", ticket), ("info", info), ("volumehash", volumeHash)];
        foreach (var (name, source) in files)
            if (source is not { CanRead: true, CanSeek: true } || source.Position != 0 || source.Length == 0)
                throw new ArgumentException("Expected a readable nonempty asset at offset zero.", name);
        rsd.RequireFeature(Service, "CryptexInstall");
        return InstallFilesAsync(properties, files, token, imageTypeIndex, persistence, noncePersistence, auth);
    }

    private async Task InstallFilesAsync(Map properties, (string Name, Stream Source)[] files, CancellationToken token,
        long imageTypeIndex = 10, ulong persistence = 2, ulong noncePersistence = 1, ulong auth = 0)
    {
        var args = new Map {
            ["auth"] = auth, ["client-version"] = 3UL, ["cryptex1-properties"] = properties,
            ["image-type-index"] = imageTypeIndex, ["nonce-persistence"] = noncePersistence, ["persistence"] = persistence
        };
        for (int i = 0; i < files.Length; i++)
            args[files[i].Name] = new XpcFileTransfer((ulong)i + 1, new Map { ["s"] = (ulong)files[i].Source.Length });

        await using var session = await rsd.OpenMessageServiceAsync(Service, token).ConfigureAwait(false);
        await session.SendAsync(new Map { ["routine"] = "install", ["argv"] = args }, expectingReply: true, cancellationToken: token).ConfigureAwait(false);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var response = session.ReadServiceMessageAsync(lifetime.Token);
        async Task UploadAsync()
        {
            for (int i = 0; i < files.Length; i++)
                await session.SendAdvertisedFileAsync((ulong)i + 1, files[i].Source, files[i].Source.Length, lifetime.Token).ConfigureAwait(false);
        }
        var upload = UploadAsync();
        try
        {
            if (await Task.WhenAny(upload, response).ConfigureAwait(false) == response)
                Unwrap("install", await response.ConfigureAwait(false));
            await upload.ConfigureAwait(false);
            Unwrap("install", await response.WaitAsync(TimeSpan.FromSeconds(60), token).ConfigureAwait(false));
        }
        finally
        {
            lifetime.Cancel();
            try { await Task.WhenAll(upload, response).ConfigureAwait(false); } catch { /* The triggering failure is propagated above. */ }
        }
    }
}
