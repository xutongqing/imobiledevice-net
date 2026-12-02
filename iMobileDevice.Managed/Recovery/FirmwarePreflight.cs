namespace iMobileDevice.Managed.Recovery;

using System.IO.Compression;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.RemoteXpc;
using Map = System.Collections.Generic.Dictionary<string, object?>;

public static class FirmwarePreflight
{
    private static readonly Dictionary<string, string[]> Prefixes = new(StringComparer.Ordinal) {
        ["T200"] = ["BMU,"], ["Rose"] = ["Rap,"], ["SE"] = ["SE,"], ["Vinyl"] = ["eUICC,"],
        ["Savage"] = ["SEP", "JasmineIR1,", "Yonkers,", "Savage,"], ["Centauri"] = ["Wireless1,"], ["Baseband"] = ["Cellular1,"]
    };

    /// <summary>Asks restoreserviced for the peripheral ticket requests of a normal-mode device using the matching IPSW build identity.</summary>
    public static async Task<Map> CollectAsync(RemoteServiceDiscoveryClient rsd, string hardwareModel, string ipswPath,
        IEnumerable<string>? updaters = null, CancellationToken token = default)
    {
        var names = (updaters ?? Prefixes.Keys.Where(n => n != "Baseband")).Distinct(StringComparer.Ordinal).ToArray();
        foreach (var name in names) if (!Prefixes.ContainsKey(name)) throw new ArgumentException($"Unknown firmware updater {name}.");
        using var zip = ZipFile.OpenRead(ipswPath);
        var identity = await FirmwareSigning.ReadBuildIdentityAsync(zip, hardwareModel, "Update", null, token).ConfigureAwait(false);
        var manifest = identity.GetDictionary("Manifest") ?? throw new InvalidDataException("Missing component manifest.");
        var identityData = ToXpc(identity);
        var result = new Map { ["DeviceInfo"] = new Map(), ["DeviceInfoTags"] = new Map(),
            ["DeviceInfoRequests"] = new Map(), ["DeviceInfoFailures"] = new Map() };
        await using var service = await RemoteRestoreService.ConnectAsync(rsd, token).ConfigureAwait(false);
        foreach (var name in names)
        {
            var files = new Map();
            var cache = new Dictionary<string, byte[]>();
            foreach (var (tag, node) in manifest)
            {
                if (!Prefixes[name].Any(prefix => tag.StartsWith(prefix, StringComparison.Ordinal))) continue;
                string? path = (node as PlistDictionary)?.GetDictionary("Info")?.GetString("Path");
                if (path == null) continue;
                if (!cache.TryGetValue(path, out byte[]? data))
                {
                    var entry = zip.GetEntry(path) ?? throw new InvalidDataException($"IPSW has no {path} for {tag}.");
                    if (entry.Length > int.MaxValue) throw new IOException($"Firmware component {path} exceeds the XPC message size limit.");
                    data = new byte[checked((int)entry.Length)];
                    await using var input = entry.Open();
                    await input.ReadExactlyAsync(data, token).ConfigureAwait(false);
                    cache[path] = data;
                }
                files[tag] = data;
            }
            var info = await service.GetDeviceSidePreflightInfoAsync(new Map { ["BuildIdentity"] = identityData, [name] = files }, token).ConfigureAwait(false);
            foreach (var key in new[] { "DeviceInfo", "DeviceInfoTags", "DeviceInfoRequests" })
                if (info.GetValueOrDefault(key) is Map entries && entries.TryGetValue(name, out var value)) ((Map)result[key]!)[name] = value;
            if (info.GetValueOrDefault("DeviceInfoFailures") is Map failures)
                foreach (var (key, value) in failures) ((Map)result["DeviceInfoFailures"]!)[key] = value;
            result["ApParameters"] = info.GetValueOrDefault("ApParameters");
        }
        return result;
    }

    private static object? ToXpc(PlistNode node) => node switch
    {
        PlistDictionary d => d.ToDictionary(p => p.Key, p => ToXpc(p.Value), StringComparer.Ordinal),
        PlistArray a => a.Select(ToXpc).ToArray(), PlistInteger n => n.Int64Value, PlistBoolean b => b.Value,
        PlistData d => d.Value, PlistReal r => r.Value, PlistString s => s.Value,
        _ => throw new InvalidDataException($"Unsupported firmware property {node.Kind}.")
    };
}
