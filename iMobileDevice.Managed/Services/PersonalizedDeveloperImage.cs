namespace iMobileDevice.Managed.Services;

using System.Globalization;
using System.Security.Cryptography;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.RemoteXpc;
using iMobileDevice.Managed.Tunnel;

public sealed partial class MobileImageMounterClient
{
    public Task MountPersonalizedAsync(string imagePath, string trustCachePath, string manifestPath, CancellationToken token = default) =>
        MountPersonalizedAsync(imagePath, trustCachePath, manifestPath, false, token);

    private async Task MountPersonalizedAsync(string imagePath, string trustCachePath, string manifestPath, bool replace, CancellationToken token)
    {
        bool mounted = await IsMountedAsync("Personalized", token).ConfigureAwait(false);
        if (mounted && !replace) throw new IOException("Personalized image is already mounted.");
        if (!await GetDeveloperModeStatusAsync(token).ConfigureAwait(false)) throw new IOException("Enable Developer Mode before mounting the image.");

        await using var image = File.OpenRead(imagePath);
        var cache = await File.ReadAllBytesAsync(trustCachePath, token).ConfigureAwait(false);
        if (image.Length == 0 || cache.Length == 0) throw new InvalidDataException("Empty developer image or trust cache.");
        var manifest = PlistSerializer.Parse(await File.ReadAllBytesAsync(manifestPath, token).ConfigureAwait(false)).AsDictionary();
        var digest = await SHA384.HashDataAsync(image, token).ConfigureAwait(false);
        image.Position = 0;
        var request = new PlistDictionary { ["Command"] = "QueryPersonalizationManifest", ["PersonalizedImageType"] = "DeveloperDiskImage",
            ["ImageType"] = "DeveloperDiskImage", ["ImageSignature"] = digest };
        byte[]? ticket;
        await using (var stream = await open(token).ConfigureAwait(false))
        {
            var reply = await new PlistServiceWire(stream).ExchangeDictionaryAsync(request, token).ConfigureAwait(false);
            ticket = reply.GetData("ImageSignature");
        }

        if (ticket is not { Length: > 0 }) ticket = await GetDeveloperImageTicketAsync(manifest, token).ConfigureAwait(false);
        if (replace)
        {
            if (remoteServices?.Services.ContainsKey(CryptexClient.Service) == true &&
                Version.TryParse(remoteServices.OsVersion, out var os) && os >= new Version(26, 4))
            {
                var cryptex = new CryptexClient(remoteServices);
                var old = (await cryptex.ListAsync(token).ConfigureAwait(false)).FirstOrDefault(c => c.Identifier == CryptexClient.DeveloperImageId);
                if (old != null)
                {
                    await cryptex.UninstallAsync(old.Identifier, old.Version, token).ConfigureAwait(false);
                    mounted = await IsMountedAsync("Personalized", token).ConfigureAwait(false);
                }
            }
            if (mounted) await UnmountAsync(true, token).ConfigureAwait(false);
        }
        await UploadAndMountAsync(image, "Personalized", ticket, new() { ["ImageTrustCache"] = cache }, token).ConfigureAwait(false);
    }

    public async Task<byte[]> GetDeveloperImageTicketAsync(PlistDictionary buildManifest, CancellationToken token = default)
    {
        var ids = await GetPersonalizationIdentifiersAsync(cancellationToken: token).ConfigureAwait(false);
        var board = ids["BoardId"].AsUInt64();
        var chip = ids["ChipID"].AsUInt64();
        var identity = buildManifest.GetArray("BuildIdentities")?.OfType<PlistDictionary>().FirstOrDefault(
            entry => NumericId(entry, "ApBoardID") == board && NumericId(entry, "ApChipID") == chip);
        var components = identity?.GetDictionary("Manifest") ?? throw new InvalidDataException($"No developer image for board {board} and chip {chip}.");
        var rules = components.GetDictionary("LoadableTrustCache")?.GetDictionary("Info")?.GetArray("RestoreRequestRules");
        var request = new PlistDictionary
        {
            ["@HostPlatformInfo"] = "mac", ["@VersionInfo"] = "libauthinstall-1104.0.9", ["@UUID"] = Guid.NewGuid().ToString().ToUpperInvariant(),
            ["@ApImg4Ticket"] = true, ["@BBTicket"] = true, ["ApBoardID"] = board, ["ApChipID"] = chip,
            ["ApECID"] = await (getEcid ?? throw new InvalidOperationException("No device identity provider."))(token).ConfigureAwait(false),
            ["ApNonce"] = await GetNonceAsync("DeveloperDiskImage", token).ConfigureAwait(false), ["SepNonce"] = new byte[20],
            ["ApProductionMode"] = true, ["ApSecurityMode"] = true, ["ApSecurityDomain"] = 1, ["UID_MODE"] = false,
        };
        foreach (var (key, value) in ids)
            if (key.StartsWith("Ap,", StringComparison.Ordinal)) request[key] = value;
        foreach (var (name, node) in components)
        {
            if (node is not PlistDictionary entry || entry.GetDictionary("Info") == null || entry.GetBoolean("Trusted") != true) continue;
            var component = new PlistDictionary();
            foreach (var (key, value) in entry)
                if (key != "Info") component[key] = value;
            if (rules != null)
                foreach (var rule in rules.OfType<PlistDictionary>())
                {
                    if (rule.GetDictionary("Conditions") is not { } conditions || !conditions.All(MatchesProductionRule)) continue;
                    foreach (var (key, value) in rule["Actions"].AsDictionary())
                        if (value is not PlistInteger { UInt64Value: 255 }) component[key] = value;
                }
            if (!component.ContainsKey("Digest")) component["Digest"] = Array.Empty<byte>();
            if (request.ContainsKey(name)) throw new InvalidDataException($"Developer image component collides with a signing parameter: {name}.");
            request[name] = component;
        }
        var response = await AppleSigningService.RequestAsync(request, token).ConfigureAwait(false);
        return response.GetData("ApImg4Ticket") is { Length: > 0 } ticket
            ? ticket : throw new InvalidDataException("Apple returned no IMG4 ticket.");
    }

    internal static bool MatchesProductionRule(KeyValuePair<string, PlistNode> condition) =>
        condition.Key is ("ApRawProductionMode" or "ApCurrentProductionMode" or "ApRawSecurityMode" or "ApRequiresImage4")
            && condition.Value is (PlistBoolean { Value: true } or PlistInteger { UInt64Value: 1 });

    private static ulong? NumericId(PlistDictionary entry, string key)
    {
        if (entry.GetUInt64(key) is ulong number) return number;
        if (entry.GetString(key) is not string value) return null;
        bool hex = value.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
        return ulong.TryParse(hex ? value.AsSpan(2) : value.AsSpan(), hex ? NumberStyles.HexNumber : NumberStyles.None,
            CultureInfo.InvariantCulture, out number) ? number : null;
    }

    /// <summary>Selects a matching Xcode or personalized developer image and downloads missing components before unmounting.</summary>
    public async Task AutoMountAsync(string? xcode = null, string? version = null, string? imageType = null, bool replace = false, CancellationToken token = default)
    {
        var os = Version.Parse(await (getVersion ?? throw new InvalidOperationException("No device version provider."))(token).ConfigureAwait(false)
            ?? throw new InvalidDataException("Missing device OS version."));
        if (imageType != null && (os.Major < 17 || imageType is not ("personalized-dmg" or "cryptex")))
            throw new ArgumentException("On iOS 17 or later, --image accepts personalized-dmg or cryptex.");
        bool personalized = os.Major >= 17;
        bool mounted = await IsMountedAsync(personalized ? "Personalized" : "Developer", token).ConfigureAwait(false);
        if (mounted && !replace) return;
        if (personalized)
        {
            if (imageType == "cryptex" && os < new Version(26, 4))
                throw new NotSupportedException("Developer disk image Cryptex installation requires iOS 26.4 or later.");
            if (remoteServices == null && (imageType == "cryptex" || imageType == null && os.Major >= 27 || replace && os >= new Version(26, 4)))
            {
                if (pairedDevice == null) throw new InvalidOperationException("An RSD connection is required for Cryptex management.");
                await using var tunnel = new UserspaceTcpTunnel(await CoreDeviceProxyClient.ConnectAsync(pairedDevice, token).ConfigureAwait(false));
                await using var rsd = await RemoteServiceDiscoveryClient.ConnectAsync(tunnel, token).ConfigureAwait(false);
                await new MobileImageMounterClient(rsd).AutoMountAsync(xcode, version, imageType, replace, token).ConfigureAwait(false);
                return;
            }
            if (imageType == "cryptex" || (imageType == null && os.Major >= 27 && CryptexClient.SupportsInstall(remoteServices!)))
            {
                if (!await GetDeveloperModeStatusAsync(token).ConfigureAwait(false)) throw new IOException("Enable Developer Mode before mounting the image.");
                await new CryptexClient(remoteServices!).InstallDeveloperImageAsync(null, replace, token).ConfigureAwait(false);
                return;
            }
            var product = remoteServices?.ProductType;
            if (product == null && pairedDevice != null)
                product = await pairedDevice.GetStringValueAsync("ProductType", cancellationToken: token).ConfigureAwait(false);
            var directory = await DeveloperImageRepository.PersonalizedAsync(token, product).ConfigureAwait(false);
            await MountPersonalizedAsync(Path.Combine(directory, "Image.dmg"), Path.Combine(directory, "Image.trustcache"),
                Path.Combine(directory, "BuildManifest.plist"), replace, token).ConfigureAwait(false);
            return;
        }
        if (mounted && os.Major < 14) throw new NotSupportedException("Restart this device to remove its mounted developer image.");
        if (os.Major >= 16 && !await GetDeveloperModeStatusAsync(token).ConfigureAwait(false)) throw new IOException("Enable Developer Mode before mounting the image.");
        version ??= os.ToString(2);
        if (!Version.TryParse(version, out _)) throw new ArgumentException("Invalid developer image version.");
        var relative = Path.Combine("Contents", "Developer", "Platforms", "iPhoneOS.platform", "DeviceSupport", version, "DeveloperDiskImage.dmg");
        var path = Path.Combine(xcode ?? "/Applications/Xcode.app", relative);
        if (!File.Exists(path) && xcode == null) path = Path.Combine(RemotePairingRecords.DefaultFolder(), "Xcode.app", relative);
        if (!File.Exists(path) || !File.Exists(path + ".signature"))
            path = Path.Combine(await DeveloperImageRepository.ClassicAsync(version, token).ConfigureAwait(false), "DeveloperDiskImage.dmg");
        await using var image = File.OpenRead(path);
        var signature = await File.ReadAllBytesAsync(path + ".signature", token).ConfigureAwait(false);
        if (image.Length == 0 || signature.Length == 0) throw new InvalidDataException("Empty developer image or signature.");
        if (mounted) await UnmountAsync(false, token).ConfigureAwait(false);
        await UploadAndMountAsync(image, "Developer", signature, new(), token).ConfigureAwait(false);
    }
}
