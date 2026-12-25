namespace iMobileDevice.Managed.Services;

using iMobileDevice.Managed.Backup;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.RemoteXpc;

internal static class DeveloperImageRepository
{
    internal const string CurrentBuild = "27C47";
    // Commit of ddi-27C47.1. Retry the tag only for transient CDN failures.
    private const string ImageCommit = "https://raw.githubusercontent.com/doronz88/DeveloperDiskImage/d35005adb77a9912fcacda65873cd7f08fb72f7f/";
    private const string ImageRelease = "https://raw.githubusercontent.com/doronz88/DeveloperDiskImage/ddi-" + CurrentBuild + ".1/";

    internal static string Platform(string? productType) => productType switch
    {
        string p when p.StartsWith("Watch", StringComparison.Ordinal) => "watchOS",
        string p when p.StartsWith("AppleTV", StringComparison.Ordinal) || p.StartsWith("AudioAccessory", StringComparison.Ordinal) => "tvOS",
        string p when p.StartsWith("RealityDevice", StringComparison.Ordinal) => "xrOS",
        _ => "iOS"
    };

    internal static string Platform(ulong productClass) => productClass switch
    {
        0xf2 => "iOS", 0xf3 => "watchOS", 0xf4 => "tvOS", 0xf5 => "xrOS",
        _ => throw new NotSupportedException($"Unknown developer image product class 0x{productClass:x}.")
    };

    private const string Origin = "https://raw.githubusercontent.com/doronz88/DeveloperDiskImage/main/";
    private static readonly HttpClient Client = new();

    internal static Task<string> ClassicAsync(string version, CancellationToken token) =>
        FetchAsync("classic-" + version, "DeveloperDiskImages/" + version + "/",
            [("DeveloperDiskImage.dmg", "DeveloperDiskImage.dmg"), ("DeveloperDiskImage.dmg.signature", "DeveloperDiskImage.dmg.signature")], token);

    internal static async Task<string> PersonalizedAsync(CancellationToken token, string? productType = null)
    {
        var platform = Platform(productType);
        var shared = Path.Combine(RemotePairingRecords.DefaultFolder(), $"Xcode_{platform}_DDI_Personalized");
        if (File.Exists(Path.Combine(shared, "Image.dmg")) && File.Exists(Path.Combine(shared, "Image.trustcache")) &&
            File.Exists(Path.Combine(shared, "BuildManifest.plist")))
        {
            var manifest = PlistSerializer.Parse(await File.ReadAllBytesAsync(Path.Combine(shared, "BuildManifest.plist"), token).ConfigureAwait(false));
            if (manifest.AsDictionary().GetString("ProductBuildVersion") == CurrentBuild) return shared;
        }
        return await FetchAsync($"personalized-{platform}-{CurrentBuild}", $"PersonalizedImages/Xcode_{platform}_DDI_Personalized/",
            [("Image.dmg", "Image.dmg"), ("Image.dmg.trustcache", "Image.trustcache"), ("BuildManifest.plist", "BuildManifest.plist")], token).ConfigureAwait(false);
    }

    internal static async Task<string> CryptexAsync(CancellationToken token, ulong productClass = 0xf2)
    {
        var platform = Platform(productClass);
        var shared = Path.Combine(RemotePairingRecords.DefaultFolder(), $"Xcode_{platform}_DDI_Cryptex");
        var manifestPath = Path.Combine(shared, "BuildManifest.plist");
        if (File.Exists(manifestPath))
        {
            var manifest = PlistSerializer.Parse(await File.ReadAllBytesAsync(manifestPath, token).ConfigureAwait(false)).AsDictionary();
            var identity = manifest.GetArray("BuildIdentities")?.OfType<PlistDictionary>().FirstOrDefault(id =>
                id.GetDictionary("Info")?.GetString("Variant")?.EndsWith("Developer Disk Image Cryptex", StringComparison.Ordinal) == true);
            string[] assets = ["Cryptex1,GenericDmg", "Cryptex1,GenericTrustCache", "Cryptex1,CryptexInfoPlist", "Cryptex1,GenericVolume"];
            if (manifest.GetString("ProductBuildVersion") == CurrentBuild && identity?.GetDictionary("Manifest") is { } components &&
                assets.All(key => components.GetDictionary(key)?.GetDictionary("Info")?.GetString("Path") is { Length: > 0 } path &&
                    new FileInfo(BackupStorage.Resolve(shared, path)) is { Exists: true, Length: > 0 })) return shared;
        }
        return await FetchAsync($"cryptex-{platform}-{CurrentBuild}", $"PersonalizedImages/Xcode_{platform}_DDI_Cryptex/",
            new[] { "BuildManifest.plist", "Image.dmg", "Image.dmg.trustcache", "Image.dmg.cryptex_info", "Image.dmg.root_hash" }
            .Select(name => (name, name)).ToArray(), token).ConfigureAwait(false);
    }

    private static async Task<HttpResponseMessage> DownloadAsync(string path, bool pinned, CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            var origin = pinned ? (attempt % 2 == 0 ? ImageCommit : ImageRelease) : Origin;
            try
            {
                // The contents endpoint is independent of the raw-file CDN.
                bool api = pinned && attempt == 2;
                string url = api ? $"https://api.github.com/repos/doronz88/DeveloperDiskImage/contents/{path}?ref=ddi-{CurrentBuild}.1" : origin + path;
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.UserAgent.ParseAdd("iMobileDevice.Managed/1.0");
                if (api) request.Headers.Accept.ParseAdd("application/vnd.github.raw+json");
                var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                if (response.StatusCode == System.Net.HttpStatusCode.OK) return response;
                var status = response.StatusCode;
                response.Dispose();
                throw new HttpRequestException($"Download of {path} returned HTTP {(int)status}.", null, status);
            }
            catch (HttpRequestException ex) when (attempt < 3 && (ex.StatusCode is null or System.Net.HttpStatusCode.TooManyRequests ||
                (int)ex.StatusCode.Value >= 500))
            {
                await Task.Delay(500 << attempt, token).ConfigureAwait(false);
            }
        }
    }

    private static async Task<string> FetchAsync(string key, string remote, (string Source, string Local)[] files, CancellationToken token)
    {
        bool pinned = key.StartsWith("personalized-", StringComparison.Ordinal) || key.StartsWith("cryptex-", StringComparison.Ordinal);
        var cache = Path.Combine(RemotePairingRecords.DefaultFolder(), "managed-developer-images");
        Directory.CreateDirectory(cache);
        string target = Path.Combine(cache, key);
        if (files.All(file => File.Exists(Path.Combine(target, file.Local)))) return target;
        // Stage on the cache volume for an atomic directory rename, even when the system temp is a separate mount.
        var stagingDir = Directory.CreateDirectory(Path.Combine(cache, "." + Guid.NewGuid().ToString("N")));
        try
        {
            foreach (var (source, local) in files)
            {
                using var response = await DownloadAsync(remote + source, pinned, token).ConfigureAwait(false);
                await using var output = new FileStream(Path.Combine(stagingDir.FullName, local), FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
                await response.Content.CopyToAsync(output, token).ConfigureAwait(false);
                if (output.Length == 0 || (response.Content.Headers.ContentLength is long size && size != output.Length))
                    throw new InvalidDataException($"Incomplete developer image component: {source}.");
            }
            if (pinned)
            {
                var build = PlistSerializer.Parse(await File.ReadAllBytesAsync(Path.Combine(stagingDir.FullName, "BuildManifest.plist"), token).ConfigureAwait(false));
                if (build.AsDictionary().GetString("ProductBuildVersion") != CurrentBuild ||
                    build.AsDictionary().GetArray("BuildIdentities") is not { Count: > 0 }) throw new InvalidDataException("Invalid developer image build manifest.");
            }
            try { Directory.Move(stagingDir.FullName, target); }
            catch (IOException) when (files.All(file => File.Exists(Path.Combine(target, file.Local)))) { }
            return target;
        }
        finally { if (Directory.Exists(stagingDir.FullName)) Directory.Delete(stagingDir.FullName, true); }
    }
}
