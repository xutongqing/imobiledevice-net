namespace iMobileDevice.Managed.Services;

using iMobileDevice.Managed.Backup;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.RemoteXpc;

internal static class DeveloperImageRepository
{
    private const string CurrentBuild = "27B52";
    private const string Origin = "https://raw.githubusercontent.com/doronz88/DeveloperDiskImage/main/";
    private static readonly HttpClient Client = new();

    internal static Task<string> ClassicAsync(string version, CancellationToken token) =>
        FetchAsync("classic-" + version, "DeveloperDiskImages/" + version + "/",
            [("DeveloperDiskImage.dmg", "DeveloperDiskImage.dmg"), ("DeveloperDiskImage.dmg.signature", "DeveloperDiskImage.dmg.signature")], token);

    internal static async Task<string> PersonalizedAsync(CancellationToken token)
    {
        var shared = Path.Combine(RemotePairingRecords.DefaultFolder(), "Xcode_iOS_DDI_Personalized");
        if (File.Exists(Path.Combine(shared, "Image.dmg")) && File.Exists(Path.Combine(shared, "Image.trustcache")) &&
            File.Exists(Path.Combine(shared, "BuildManifest.plist")))
        {
            var manifest = PlistSerializer.Parse(await File.ReadAllBytesAsync(Path.Combine(shared, "BuildManifest.plist"), token).ConfigureAwait(false));
            if (manifest.AsDictionary().GetString("ProductBuildVersion") == CurrentBuild) return shared;
        }
        return await FetchAsync("personalized-" + CurrentBuild, "PersonalizedImages/Xcode_iOS_DDI_Personalized/",
            [("Image.dmg", "Image.dmg"), ("Image.dmg.trustcache", "Image.trustcache"), ("BuildManifest.plist", "BuildManifest.plist")], token).ConfigureAwait(false);
    }

    internal static async Task<string> CryptexAsync(CancellationToken token)
    {
        var shared = Path.Combine(RemotePairingRecords.DefaultFolder(), "Xcode_iOS_DDI_Cryptex");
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
        return await FetchAsync("cryptex-" + CurrentBuild, "PersonalizedImages/Xcode_iOS_DDI_Cryptex/",
            new[] { "BuildManifest.plist", "Image.dmg", "Image.dmg.trustcache", "Image.dmg.cryptex_info", "Image.dmg.root_hash" }
            .Select(name => (name, name)).ToArray(), token).ConfigureAwait(false);
    }

    private static async Task<string> FetchAsync(string key, string remote, (string Source, string Local)[] files, CancellationToken token)
    {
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
                using var response = await Client.GetAsync(Origin + remote + source, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                await using var output = new FileStream(Path.Combine(stagingDir.FullName, local), FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
                await response.Content.CopyToAsync(output, token).ConfigureAwait(false);
                if (output.Length == 0 || (response.Content.Headers.ContentLength is long size && size != output.Length))
                    throw new InvalidDataException($"Incomplete developer image component: {source}.");
            }
            if (key.StartsWith("personalized-", StringComparison.Ordinal) || key.StartsWith("cryptex-", StringComparison.Ordinal))
            {
                var build = PlistSerializer.Parse(await File.ReadAllBytesAsync(Path.Combine(stagingDir.FullName, "BuildManifest.plist"), token).ConfigureAwait(false));
                if (build.AsDictionary().GetArray("BuildIdentities") is not { Count: > 0 }) throw new InvalidDataException("Invalid developer image build manifest.");
            }
            try { Directory.Move(stagingDir.FullName, target); }
            catch (IOException) when (files.All(file => File.Exists(Path.Combine(target, file.Local)))) { }
            return target;
        }
        finally { if (Directory.Exists(stagingDir.FullName)) Directory.Delete(stagingDir.FullName, true); }
    }
}
