namespace iMobileDevice.Managed.Services;

using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.RemoteXpc;

/// <summary>Inspect mounted images, request personalization data, and mount signed developer images.</summary>
public sealed partial class MobileImageMounterClient
{
    public const string ServiceName = "com.apple.mobile.mobile_image_mounter";
    private readonly Func<CancellationToken, Task<Stream>> open;

    private readonly LockdownClient? pairedDevice;
    private readonly RemoteServiceDiscoveryClient? remoteServices;
    private readonly Func<CancellationToken, Task<ulong>>? getEcid;
    private readonly Func<CancellationToken, Task<string?>>? getVersion;

    public MobileImageMounterClient(LockdownClient lockdown) : this(ct => lockdown.ConnectToServiceAsync(ServiceName, cancellationToken: ct))
    {
        pairedDevice = lockdown;
        getEcid = async ct => (await lockdown.GetValueAsync(key: "UniqueChipID", cancellationToken: ct).ConfigureAwait(false))?.AsUInt64()
            ?? throw new InvalidDataException("Device did not supply its ECID.");
        getVersion = async ct => (await lockdown.GetValueAsync(key: "ProductVersion", cancellationToken: ct).ConfigureAwait(false))?.AsString();
    }

    public MobileImageMounterClient(RemoteServiceDiscoveryClient rsd) : this(ct => rsd.OpenCheckedServiceAsync(ServiceName + ".shim.remote", ct))
    {
        remoteServices = rsd;
        getEcid = _ => Task.FromResult(rsd.PeerProperties.TryGetValue("UniqueChipID", out var id) && id != null
            ? Convert.ToUInt64(id, System.Globalization.CultureInfo.InvariantCulture) : throw new InvalidDataException("RSD did not supply its ECID."));
        getVersion = _ => Task.FromResult(rsd.OsVersion);
    }

    internal MobileImageMounterClient(Func<CancellationToken, Task<Stream>> open) => this.open = open;

    private static void EnsureSuccess(PlistDictionary reply, string command)
    {
        if (reply.GetString("Error") is { } error)
            throw new IOException($"{command}: {error}. {reply.GetString("DetailedError")}");
    }

    private async Task<PlistDictionary> ExchangeAsync(PlistDictionary request, CancellationToken token)
    {
        await using var stream = await open(token).ConfigureAwait(false);
        var response = await new PlistServiceWire(stream).ExchangeDictionaryAsync(request, token).ConfigureAwait(false);
        EnsureSuccess(response, request["Command"].AsString());
        return response;
    }

    private async Task<PlistArray?> CopyDevicesAsync(CancellationToken token)
    {
        await using var stream = await open(token).ConfigureAwait(false);
        var response = await new PlistServiceWire(stream).ExchangeDictionaryAsync(new() { ["Command"] = "CopyDevices" }, token).ConfigureAwait(false);
        if (response.GetString("Error") == "UnknownCommand") return null;
        EnsureSuccess(response, "CopyDevices");
        return response.GetArray("EntryList");
    }

    public async Task<PlistArray> ListImagesAsync(CancellationToken cancellationToken = default)
    {
        if (await CopyDevicesAsync(cancellationToken).ConfigureAwait(false) is { } images) return images;
        // Old services hang up after CopyDevices. LookupImage must use a fresh service.
        var signature = await LookupImageAsync("Developer", cancellationToken).ConfigureAwait(false);
        return signature == null ? new() : new() { new PlistDictionary
            { ["DiskImageType"] = "Developer", ["IsMounted"] = true, ["ImageSignature"] = signature } };
    }

    public async Task<byte[]?> LookupImageAsync(string imageType, CancellationToken cancellationToken = default)
    {
        var reply = await ExchangeAsync(new() { ["Command"] = "LookupImage", ["ImageType"] = imageType }, cancellationToken).ConfigureAwait(false);
        if (reply.GetBoolean("ImagePresent") == false) return null;
        var signature = reply.GetData("ImageSignature") ?? (reply.GetArray("ImageSignature")?.FirstOrDefault() as PlistData)?.Value;
        return signature is { Length: > 0 } ? signature : null;
    }

    public async Task<bool> IsMountedAsync(string imageType, CancellationToken cancellationToken = default) =>
        await LookupImageAsync(imageType, cancellationToken).ConfigureAwait(false) != null ||
        (await CopyDevicesAsync(cancellationToken).ConfigureAwait(false))?.OfType<PlistDictionary>()
            .Any(entry => entry.GetString("DiskImageType") == imageType) == true;

    public async Task<bool> GetDeveloperModeStatusAsync(CancellationToken cancellationToken = default) =>
        (await ExchangeAsync(new() { ["Command"] = "QueryDeveloperModeStatus" }, cancellationToken).ConfigureAwait(false)).GetBoolean("DeveloperModeStatus")
            ?? throw new InvalidDataException("Image mounter returned no developer mode status.");

    public async Task<byte[]> GetNonceAsync(string? imageType = null, CancellationToken cancellationToken = default)
    {
        var request = new PlistDictionary { ["Command"] = "QueryNonce" };
        if (imageType != null) request["PersonalizedImageType"] = imageType;
        return (await ExchangeAsync(request, cancellationToken).ConfigureAwait(false)).GetData("PersonalizationNonce")
            ?? throw new InvalidDataException("Image mounter returned no personalization nonce.");
    }

    public async Task<PlistDictionary> GetPersonalizationIdentifiersAsync(string? imageType = null, CancellationToken cancellationToken = default)
    {
        var request = new PlistDictionary { ["Command"] = "QueryPersonalizationIdentifiers" };
        if (imageType != null) request["PersonalizedImageType"] = imageType;
        return (await ExchangeAsync(request, cancellationToken).ConfigureAwait(false)).GetDictionary("PersonalizationIdentifiers")
            ?? throw new InvalidDataException("Image mounter returned no personalization identifiers.");
    }

    public async Task<byte[]> GetPersonalizationManifestAsync(string imageType, byte[] signature, CancellationToken cancellationToken = default)
    {
        var reply = await ExchangeAsync(new() { ["Command"] = "QueryPersonalizationManifest", ["PersonalizedImageType"] = imageType,
            ["ImageType"] = imageType, ["ImageSignature"] = signature }, cancellationToken).ConfigureAwait(false);
        return reply.GetData("ImageSignature") ?? throw new InvalidDataException("Image mounter returned no personalization manifest.");
    }

    public async Task<IReadOnlyList<byte[]>> GetMountedManifestsAsync(CancellationToken cancellationToken = default)
    {
        var images = await CopyDevicesAsync(cancellationToken).ConfigureAwait(false) ?? throw new NotSupportedException("CopyDevices is unavailable.");
        var manifests = new List<byte[]>();
        foreach (var image in images.Select(node => node.AsDictionary()))
            manifests.Add(await GetPersonalizationManifestAsync(image["PersonalizedImageType"].AsString(), image["ImageSignature"].AsData(), cancellationToken).ConfigureAwait(false));
        return manifests;
    }

    public async Task RollNonceAsync(bool cryptex = false, CancellationToken cancellationToken = default)
    {
        string command = cryptex ? "RollCryptexNonce" : "RollPersonalizationNonce";
        await using var stream = await open(cancellationToken).ConfigureAwait(false);
        var wire = new PlistServiceWire(stream);
        await wire.SendAsync(new PlistDictionary { ["Command"] = command }, cancellationToken).ConfigureAwait(false);
        try { EnsureSuccess((await wire.ReceiveAsync(cancellationToken).ConfigureAwait(false)).AsDictionary(), command); }
        catch (EndOfStreamException) when (!cancellationToken.IsCancellationRequested) { } // The device may close upon rolling.
    }

    public Task UnmountAsync(bool personalized, CancellationToken cancellationToken = default) =>
        ExchangeAsync(new() { ["Command"] = "UnmountImage", ["MountPath"] = personalized ? "/System/Developer" : "/Developer" }, cancellationToken);

    public async Task MountDeveloperAsync(string imagePath, string signaturePath, CancellationToken cancellationToken = default)
    {
        if (await IsMountedAsync("Developer", cancellationToken).ConfigureAwait(false)) throw new IOException("Developer image is already mounted.");
        await using var image = File.OpenRead(imagePath);
        var signature = await File.ReadAllBytesAsync(signaturePath, cancellationToken).ConfigureAwait(false);
        await UploadAndMountAsync(image, "Developer", signature, new(), cancellationToken).ConfigureAwait(false);
    }

    private async Task UploadAndMountAsync(FileStream image, string type, byte[] signature, PlistDictionary mount, CancellationToken cancellationToken)
    {
        await using var stream = await open(cancellationToken).ConfigureAwait(false);
        var wire = new PlistServiceWire(stream);
        var response = await wire.ExchangeDictionaryAsync(new() { ["Command"] = "ReceiveBytes", ["ImageType"] = type,
            ["ImageSignature"] = signature, ["ImageSize"] = image.Length }, cancellationToken).ConfigureAwait(false);
        RequireStatus(response, "ReceiveBytesAck");
        await image.CopyToAsync(stream, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        RequireStatus((await wire.ReceiveAsync(cancellationToken).ConfigureAwait(false)).AsDictionary(), "Complete");
        mount["Command"] = "MountImage";
        mount["ImageType"] = type;
        mount["ImageSignature"] = signature;
        response = await wire.ExchangeDictionaryAsync(mount, cancellationToken).ConfigureAwait(false);
        RequireStatus(response, "Complete");
    }

    private static void RequireStatus(PlistDictionary response, string expected)
    {
        EnsureSuccess(response, expected);
        if (response.GetString("Status") != expected) throw new InvalidDataException($"Expected {expected} from image mounter, received {response.GetString("Status")}.");
    }
}
