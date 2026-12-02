namespace iMobileDevice.Managed.Collection;

using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using iMobileDevice.Managed.Backup;

public sealed record CollectionRequest(string Udid)
{
    public string[] AfcPaths { get; init; } = [];
    public string[] DocumentBundles { get; init; } = [];
    public bool Apps { get; init; }
    public bool CrashReports { get; init; }
    public bool Backup { get; init; }
    public string? IncrementalFrom { get; init; }
    public int ObserveSeconds { get; init; }
    public string? MonitorBundle { get; init; }
}

public sealed record CollectionManifest(int Version, string ToolVersion, CollectionRequest Request,
    DateTimeOffset StartedUtc, DateTimeOffset? FinishedUtc, string Status, int Entries, string? IndexSha256);

public sealed record CollectionEntry(string Service, string Source, string Kind)
{
    public string? BundleId { get; init; }
    public string? ResolvedSource { get; init; }
    public DateTimeOffset StartedUtc { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset FinishedUtc { get; init; }
    public IReadOnlyDictionary<string, string>? DeviceAttributes { get; init; }
    public string? File { get; init; }
    public long? Bytes { get; init; }
    public string? Sha256 { get; init; }
    public string? Error { get; init; }
}

public sealed record VerificationResult(string CollectionStatus, int CheckedFiles, int IntegrityErrors);

/// <summary>A portable collection with a streaming index of source paths, device attributes and file hashes.</summary>
public static class CollectionBundle
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = false,
    };

    public static CollectionManifest ReadManifest(string root)
    {
        using var stream = File.OpenRead(Resolve(root, "manifest.json"));
        var manifest = JsonSerializer.Deserialize<CollectionManifest>(stream, Json);
        if (manifest is not { Version: 1, Request: not null, Status: "complete" or "partial" or "collecting" } ||
            string.IsNullOrWhiteSpace(manifest.Request.Udid) || manifest.Entries < 0 ||
            (manifest.Status != "collecting" && (manifest.IndexSha256?.Length != 64 || manifest.FinishedUtc is null)))
            throw new InvalidDataException("Invalid or unsupported collection manifest.");
        return manifest;
    }

    public static IEnumerable<CollectionEntry> ReadEntries(string root)
    {
        foreach (string line in File.ReadLines(Resolve(root, "entries.jsonl")))
        {
            var entry = JsonSerializer.Deserialize<CollectionEntry>(line, Json);
            if (entry is null || string.IsNullOrEmpty(entry.Source) || string.IsNullOrEmpty(entry.Service) ||
                entry.Kind is not ("file" or "directory" or "link" or "error") ||
                (entry.Kind == "file" && (entry.File is null || entry.Sha256?.Length != 64 || entry.Bytes is null or < 0)) ||
                (entry.Kind != "file" && entry.File != null) || (entry.Kind == "error" && string.IsNullOrEmpty(entry.Error)))
                throw new InvalidDataException("Malformed collection index entry.");
            yield return entry;
        }
    }

    public static string Resolve(string root, string relative)
    {
        ArgumentException.ThrowIfNullOrEmpty(relative);
        if (relative.Split('/').Any(p => p is "" or "." or ".."))
            throw new InvalidDataException($"Invalid collection path '{relative}'.");
        return BackupStorage.Resolve(root, relative);
    }

    internal static async Task<string> HashAsync(Stream stream, CancellationToken token) =>
        Convert.ToHexString(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false));

    public static async Task<VerificationResult> VerifyAsync(string root, Action<string>? report = null,
        CancellationToken cancellationToken = default)
    {
        var manifest = ReadManifest(root);
        int count = 0, files = 0, errors = 0;
        void Fail(string message) { errors++; report?.Invoke(message); }

        if (manifest.IndexSha256 != null)
        {
            await using var index = File.OpenRead(Resolve(root, "entries.jsonl"));
            if (await HashAsync(index, cancellationToken) != manifest.IndexSha256)
                Fail("entries.jsonl: SHA-256 mismatch.");
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in ReadEntries(root))
        {
            cancellationToken.ThrowIfCancellationRequested();
            count++;
            if (entry.Error != null)
            {
                report?.Invoke($"{entry.Service} {entry.Source}: {entry.Error}");
                if (manifest.Status == "complete") Fail("A complete manifest contains a failed source.");
            }
            if (entry.File is not { } path) continue;
            files++;
            try
            {
                if (!path.StartsWith("files/", StringComparison.Ordinal) && !path.StartsWith("backup/", StringComparison.Ordinal))
                    throw new InvalidDataException("Unexpected artifact location.");
                if (!seen.Add(path)) throw new InvalidDataException("Duplicate artifact location.");
                await using var stream = File.OpenRead(Resolve(root, path));
                if (stream.Length != entry.Bytes || await HashAsync(stream, cancellationToken) != entry.Sha256)
                    Fail($"{entry.Source} ({path}): length or SHA-256 mismatch.");
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                Fail($"{entry.Source} ({path}): {ex.Message}");
            }
        }
        if (manifest.Status != "collecting" && manifest.Entries != count) Fail("Index entry count mismatch.");
        return new(manifest.Status, files, errors);
    }
}

internal sealed class CollectionWriter : IDisposable
{
    private readonly CollectionManifest initial;
    private readonly StreamWriter index;
    private readonly object sync = new();
    private int nextFile;
    private int entries;
    private bool partial;
    public string Root { get; }

    public CollectionWriter(string root, CollectionRequest request)
    {
        Root = Path.GetFullPath(root);
        BackupStorage.CreatePrivateDirectory(Root);
        string manifest = CollectionBundle.Resolve(Root, "manifest.json");
        if (Directory.EnumerateFileSystemEntries(Root).Any()) throw new IOException("Select a new or empty output directory.");
        string tool = typeof(CollectionWriter).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
        initial = new(1, tool, request, DateTimeOffset.UtcNow, null, "collecting", 0, null);
        using (var output = new FileStream(manifest, FileMode.CreateNew))
            JsonSerializer.Serialize(output, initial, CollectionBundle.Json);
        BackupStorage.CreatePrivateDirectory(Path.Combine(Root, "files"));
        index = new(new FileStream(Path.Combine(Root, "entries.jsonl"), FileMode.CreateNew, FileAccess.Write, FileShare.Read),
            new UTF8Encoding(false)) { AutoFlush = true };
    }

    public void Record(CollectionEntry entry)
    {
        lock (sync)
        {
            index.WriteLine(JsonSerializer.Serialize(entry with { FinishedUtc = DateTimeOffset.UtcNow }, CollectionBundle.Json));
            entries++;
            partial |= entry.Error != null;
        }
    }

    public async Task CaptureAsync(CollectionEntry source, Func<Stream, Task> write, long? expected = null)
    {
        string relative = $"files/{Interlocked.Increment(ref nextFile):D8}";
        string path = CollectionBundle.Resolve(Root, relative);
        string staging = path + ".part";
        using var sha = SHA256.Create();
        long size;
        try
        {
            await using (var file = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                await using var hashing = new CryptoStream(file, sha, CryptoStreamMode.Write, leaveOpen: true);
                await write(hashing);
                await hashing.FlushFinalBlockAsync();
                size = file.Length;
                if (expected.HasValue && size != expected)
                    throw new IOException($"Device reported {expected} bytes, received {size}.");
            }
            File.Move(staging, path);
            Record(source with { File = relative, Bytes = size, Sha256 = Convert.ToHexString(sha.Hash!) });
        }
        finally { File.Delete(staging); }
    }

    public async Task<CollectionManifest> FinishAsync()
    {
        index.Dispose();
        await using var stream = File.OpenRead(CollectionBundle.Resolve(Root, "entries.jsonl"));
        var final = initial with { Status = partial ? "partial" : "complete", Entries = entries,
            FinishedUtc = DateTimeOffset.UtcNow, IndexSha256 = await CollectionBundle.HashAsync(stream, CancellationToken.None) };
        string path = CollectionBundle.Resolve(Root, "manifest.json");
        string tmp = path + ".tmp";
        await using (var output = new FileStream(tmp, FileMode.CreateNew))
            await JsonSerializer.SerializeAsync(output, final, CollectionBundle.Json);
        File.Move(tmp, path, overwrite: true);
        return final;
    }

    public void Dispose() => index.Dispose();
}
