namespace iMobileDevice.Tools;

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using iMobileDevice.Managed.Backup;

/// <summary>Opens the same IPSW sources for restore signing and peripheral preflight.</summary>
internal sealed class FirmwareSource(string path, DirectoryInfo? temporary = null) : IDisposable
{
    private sealed record Build(string Version, string Id, Uri Url, string? Sha256, bool Signed);
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(30) };
    internal string Path { get; } = path;
    public void Dispose() => temporary?.Delete(true);

    internal static async Task<FirmwareSource> OpenAsync(Arguments args, string? productType, CancellationToken token)
    {
        string? source = args.Value("--ipsw");
        bool beta = args.Has("--beta");
        if (source != null && !source.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && !source.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            if (!File.Exists(source)) throw new FileNotFoundException("The local IPSW was not found.", source);
            return new(System.IO.Path.GetFullPath(source));
        }
        if (source != null && beta) throw new ArgumentException("--beta applies when selecting a firmware build.");
        string? folder = args.Value("--ipsw-dir") ?? Environment.GetEnvironmentVariable("PYMOBILEDEVICE3_IPSW_DIR");
        if (folder == "~" || folder?.StartsWith("~/", StringComparison.Ordinal) == true)
            folder = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), folder.Length == 1 ? "" : folder[2..]);
        string? expected = null;
        Uri url;
        if (source == null)
        {
            if (string.IsNullOrWhiteSpace(productType)) throw new InvalidDataException("The device did not supply its product type.");
            var builds = beta ? await BetaBuildsAsync(productType, token) : await ReleaseBuildsAsync(productType, token);
            if (builds.Length == 0) throw new IOException($"No matching IPSW builds for {productType}.");
            for (int i = 0; i < builds.Length; i++)
            {
                var item = builds[i];
                bool cached = folder != null && File.Exists(BackupStorage.Resolve(folder, FileName(item.Url)));
                Console.Error.WriteLine($"{i + 1}. {item.Version} ({item.Id}){(cached ? " (local)" : "")}{(item.Signed ? "" : " (unsigned)")}");
            }
            Console.Error.Write("Choose firmware: ");
            if (!int.TryParse(await Console.In.ReadLineAsync(token), out int n) || n < 1 || n > builds.Length)
                throw new ArgumentException("Select a listed firmware number or specify --ipsw.");
            (url, expected) = (builds[n - 1].Url, builds[n - 1].Sha256);
        }
        else url = new Uri(source, UriKind.Absolute);

        string name = FileName(url);
        var temp = folder == null ? Directory.CreateTempSubdirectory("imobiledevice-ipsw-") : null;
        try
        {
            folder = temp?.FullName ?? Directory.CreateDirectory(folder!).FullName;
            string target = BackupStorage.Resolve(folder, name);
            await DownloadAsync(url, folder, name, expected, token);
            return new(target, temp);
        }
        catch { temp?.Delete(true); throw; }
    }

    private static string FileName(Uri url)
    {
        if (!url.IsAbsoluteUri || url.Scheme is not ("https" or "http")) throw new InvalidDataException("Expected an HTTP(S) firmware URL.");
        string name = Uri.UnescapeDataString(url.Segments[^1]);
        if (name.Length == 0 || name is "." or ".." || name.IndexOfAny(['/', '\\', ':']) >= 0)
            throw new InvalidDataException("Invalid firmware filename.");
        return name;
    }

    private static async Task<JsonNode> JsonAsync(string url, CancellationToken token)
    {
        using var stream = await Client.GetStreamAsync(url, token);
        return await JsonNode.ParseAsync(stream, cancellationToken: token) ?? throw new InvalidDataException("Empty firmware catalog.");
    }

    private static async Task<Build[]> ReleaseBuildsAsync(string product, CancellationToken token)
    {
        var device = await JsonAsync("https://api.ipsw.me/v4/device/" + Uri.EscapeDataString(product), token);
        return (device["firmwares"]?.AsArray() ?? []).OfType<JsonObject>().Where(f => (bool?)f["signed"] == true)
            .Select(f => new Build((string)f["version"]!, (string)f["buildid"]!, new Uri((string)f["url"]!), (string?)f["sha256sum"], true)).ToArray();
    }

    private static async Task<Build[]> BetaBuildsAsync(string product, CancellationToken token)
    {
        const string catalog = "https://api.appledb.dev/ios/";
        string os = product.StartsWith("iPad", StringComparison.Ordinal) ? "iPadOS" : "iOS";
        var pattern = new Regex("^" + os + @";(\d+)([A-Z])(\d{4})([a-z])$");
        var index = (await JsonAsync(catalog + "index.json", token)).AsArray();
        var keys = index.Select(n => pattern.Match((string)n!)).Where(m => m.Success)
            .OrderByDescending(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture))
            .ThenByDescending(m => m.Groups[2].Value, StringComparer.Ordinal)
            .ThenByDescending(m => m.Groups[3].Value, StringComparer.Ordinal)
            .ThenByDescending(m => m.Groups[4].Value, StringComparer.Ordinal).Take(8);
        var releases = await Task.WhenAll(keys.Select(m => JsonAsync(catalog + m.Value + ".json", token)));
        var result = new List<Build>();
        foreach (var build in releases)
        {
            static bool Includes(JsonNode? node, string id) => node is JsonArray list && list.Any(x => (string?)x == id);
            var source = (build["sources"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(s => (string?)s["type"] == "ipsw" && Includes(s["deviceMap"], product));
            var link = (source?["links"] as JsonArray)?.OfType<JsonObject>().Where(l => (bool?)l["active"] != false)
                .OrderByDescending(l => (bool?)l["preferred"] == true).FirstOrDefault();
            if (link?["url"] == null) continue;
            bool signed = build["signed"] is JsonValue v && v.TryGetValue<bool>(out var b) && b || Includes(build["signed"], product);
            result.Add(new((string)build["version"]!, (string)build["build"]!, new Uri((string)link["url"]!), (string?)source?["hashes"]?["sha2-256"], signed));
        }
        return result.ToArray();
    }

    private static async Task DownloadAsync(Uri url, string folder, string name, string? digest, CancellationToken token)
    {
        string target = BackupStorage.Resolve(folder, name);
        string part = BackupStorage.Resolve(folder, name + ".part");
        // A competing downloader may use this cache. Hold a separate lock until the verified file is published.
        using var lease = new FileStream(BackupStorage.Resolve(folder, name + ".download.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        string receipt = BackupStorage.Resolve(folder, name + ".cache-sha256");
        // Keep signed query strings and other URL details out of the on-disk receipt.
        string origin = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url.AbsoluteUri)));
        using var head = new HttpRequestMessage(HttpMethod.Head, url);
        try
        {
            using var metadata = await Client.SendAsync(head, HttpCompletionOption.ResponseHeadersRead, token);
            if (string.IsNullOrWhiteSpace(digest) && metadata.IsSuccessStatusCode &&
                metadata.Headers.TryGetValues("x-amz-meta-digest-sha256", out var hashes))
                digest = hashes.FirstOrDefault();
        }
        catch (HttpRequestException) { /* Some origins only serve GET. */ }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        byte[]? expected = ParseDigest(digest);
        if (File.Exists(target))
        {
            if (expected == null)
            {
                if (!File.Exists(receipt) || new FileInfo(receipt).Length != 129 ||
                    (await File.ReadAllTextAsync(receipt, token)).Split(' ') is not [var source, var saved] ||
                    source != origin || (expected = ParseDigest(saved)) == null)
                    throw new InvalidDataException($"Cannot verify the cached source for {name}. Select a fresh cache directory.");
            }
            await using var cached = File.OpenRead(target);
            byte[] cachedHash = await SHA256.HashDataAsync(cached, token);
            if (!CryptographicOperations.FixedTimeEquals(expected, cachedHash))
                throw new InvalidDataException($"SHA-256 mismatch for cached {name}. Select a fresh cache directory.");
            return;
        }

        // Resume only when the complete archive can subsequently be authenticated against a published digest.
        long start = expected != null && File.Exists(part) ? new FileInfo(part).Length : 0;
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (start > 0) request.Headers.Range = new RangeHeaderValue(start, null);
        using var reply = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (expected == null && reply.Headers.TryGetValues("x-amz-meta-digest-sha256", out var responseHashes))
            expected = ParseDigest(responseHashes.FirstOrDefault());
        bool complete = start > 0 && reply.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable &&
            reply.Content.Headers.ContentRange?.Length == start;
        if (!complete)
        {
            reply.EnsureSuccessStatusCode();
            var range = reply.Content.Headers.ContentRange;
            bool append = reply.StatusCode == HttpStatusCode.PartialContent;
            if (append && (range?.From != start || range.To == null || range.Length == null || range.To != range.Length - 1))
                throw new InvalidDataException("Server returned an unexpected IPSW byte range.");
            await using var output = new FileStream(part, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 131072, true);
            long initial = output.Length;
            await reply.Content.CopyToAsync(output, token);
            if (output.Length == 0 || reply.Content.Headers.ContentLength is long length && output.Length - initial != length)
                throw new EndOfStreamException("Incomplete IPSW download.");
        }
        byte[] actual;
        await using (var downloaded = File.OpenRead(part)) actual = await SHA256.HashDataAsync(downloaded, token);
        if (expected != null && !CryptographicOperations.FixedTimeEquals(expected, actual))
        {
            File.Delete(part);
            throw new InvalidDataException($"SHA-256 mismatch for {name}.");
        }
        if (expected == null) Console.Error.WriteLine($"No published SHA-256 was available for {name}.");
        string staging = BackupStorage.Resolve(folder, System.IO.Path.GetRandomFileName());
        try
        {
            await File.WriteAllTextAsync(staging, $"{origin} {Convert.ToHexString(actual)}", token);
            File.Move(staging, receipt, overwrite: true);
        }
        finally { File.Delete(staging); }
        File.Move(part, target);
    }

    private static byte[]? ParseDigest(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        value = value.Trim();
        if (value.Length != 64 || !value.All(Uri.IsHexDigit)) throw new InvalidDataException("Invalid firmware SHA-256.");
        return Convert.FromHexString(value);
    }
}
