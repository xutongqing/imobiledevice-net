namespace iMobileDevice.Managed.Apps;

using System.IO.Compression;
using System.Text;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.RemoteXpc;
using iMobileDevice.Managed.Services;

/// <summary>Streams local ZIP records directly to the paired device's installer, without an AFC staging copy.</summary>
public sealed class StreamingZipConduitClient(Stream stream) : IAsyncDisposable
{
    public const string ServiceName = "com.apple.streaming_zip_conduit";
    private const int DirectoryMode = 0x41ED, FileMode = 0x81A4;
    private const string Metadata = "META-INF/com.apple.ZipMetadata.plist";
    private sealed record Record(string Name, int Mode, long Length, uint Crc, Func<Stream>? Open);
    private int started;

    public static async Task<StreamingZipConduitClient> ConnectAsync(LockdownClient device, CancellationToken token = default) =>
        new(await device.ConnectToServiceAsync(ServiceName, cancellationToken: token).ConfigureAwait(false));

    public static async Task<StreamingZipConduitClient> ConnectAsync(RemoteServiceDiscoveryClient rsd, CancellationToken token = default) =>
        new(await rsd.OpenCheckedServiceAsync(ServiceName + ".shim.remote", token).ConfigureAwait(false));

    public async Task InstallAsync(string package, bool developer = false, PlistDictionary? options = null,
        IProgress<int>? progress = null, CancellationToken token = default)
    {
        bool app = Directory.Exists(package);
        if (app && !Path.TrimEndingDirectorySeparator(package).EndsWith(".app", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Expected an .app directory.", nameof(package));
        using var zip = app ? null : ZipFile.OpenRead(package);
        if (zip != null) IpaPreflight.CheckArchive(zip);
        var entries = zip != null ? ArchiveRecords(zip) : await DirectoryRecordsAsync(new(package), token).ConfigureAwait(false);
        var unique = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in entries)
        {
            var key = item.Name.TrimEnd('/');
            if (key.Split('/').Any(x => x is "" or "." or "..") || key.IndexOfAny(['\\', '\0', ':']) >= 0 ||
                !unique.Add(key) || Encoding.UTF8.GetByteCount(item.Name) > ushort.MaxValue || item.Length > uint.MaxValue)
                throw new InvalidDataException("Unsafe, duplicate or oversized ZIP record.");
        }
        var links = entries.Where(item => (item.Mode & 0xf000) == 0xa000).Select(x => x.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var name in unique)
        {
            for (int slash = name.IndexOf('/'); slash >= 0; slash = name.IndexOf('/', slash + 1))
                if (links.Contains(name[..slash])) throw new InvalidDataException("A package entry descends through a symbolic link.");
        }
        if (entries.Count(e => e.Name.Split('/') is ["Payload", var folder, "Info.plist"] && folder.EndsWith(".app")) != 1)
            throw new InvalidDataException("Expected exactly one app under Payload/.");
        var metadata = PlistSerializer.WriteXml(new PlistDictionary
        {
            ["RecordCount"] = entries.Count + 2, ["StandardDirectoryPerms"] = DirectoryMode, ["StandardFilePerms"] = FileMode,
            ["TotalUncompressedBytes"] = entries.Sum(e => e.Length), ["Version"] = 2
        });
        entries.Insert(0, new Record(Metadata, FileMode, metadata.Length, ~UpdateCrc(uint.MaxValue, metadata), () => new MemoryStream(metadata)));
        entries.Insert(0, new Record("META-INF/", DirectoryMode, 0, 0, null));
        var install = new PlistDictionary { ["PackageType"] = developer || app ? "Developer" : "Customer" };
        if (options != null) foreach (var pair in options) install[pair.Key] = pair.Value;
        var wire = new PlistServiceWire(stream);
        if (Interlocked.Exchange(ref started, 1) != 0) throw new InvalidOperationException("Open a new conduit for each installation.");
        await wire.SendAsync(new PlistDictionary
        {
            ["InstallOptionsDictionary"] = install, ["InstallTransferredDirectory"] = true,
            ["MediaSubdir"] = $"PublicStaging/{Guid.NewGuid():N}.ipa", ["UserInitiatedTransfer"] = false
        }, token).ConfigureAwait(false);

        var buffer = new byte[128 * 1024];
        foreach (var entry in entries)
        {
            await stream.WriteAsync(Header(entry), token).ConfigureAwait(false);
            if (entry.Open == null) continue;
            await using var input = entry.Open();
            long remaining = entry.Length;
            uint crc = uint.MaxValue;
            while (remaining > 0)
            {
                int count = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), token).ConfigureAwait(false);
                if (count == 0) throw new EndOfStreamException(entry.Name);
                crc = UpdateCrc(crc, buffer.AsSpan(0, count));
                await stream.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                remaining -= count;
            }
            if (~crc != entry.Crc || await input.ReadAsync(buffer.AsMemory(0, 1), token).ConfigureAwait(false) != 0)
                throw new InvalidDataException($"ZIP entry changed while transferring {entry.Name}.");
        }
        await stream.WriteAsync(new byte[] { 0x50, 0x4b, 1, 2 }, token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);
        while (true)
        {
            var reply = (await wire.ReceiveAsync(token).ConfigureAwait(false)).AsDictionary();
            var stage = reply.GetDictionary("InstallProgressDict");
            if (reply.ContainsKey("Error") || stage?.ContainsKey("Error") == true)
                throw new IOException(reply.GetString("Error") ?? stage?.GetString("ErrorDescription") ?? stage?.GetString("Error") ?? "Install failed.");
            if (stage?.GetInt64("PercentComplete") is long value) progress?.Report(checked((int)value));
            if (reply.GetString("Status") == "DataComplete") return;
        }
    }

    private static List<Record> ArchiveRecords(ZipArchive archive)
    {
        var records = new List<Record>();
        foreach (var file in archive.Entries)
        {
            if (file.FullName is "META-INF/" or Metadata) continue;
            int mode = (file.ExternalAttributes >> 16) & 0xffff;
            if (file.FullName.EndsWith('/')) records.Add(new(file.FullName, (mode & 0xf000) == 0x4000 ? mode : DirectoryMode, 0, 0, null));
            else
            {
                if ((mode & 0xf000) == 0xa000)
                {
                    if (file.Length is <= 0 or > 4096) throw new InvalidDataException("Invalid link length.");
                    using var input = file.Open();
                    var data = new byte[(int)file.Length];
                    input.ReadExactly(data);
                    records.Add(Link(file.FullName, new UTF8Encoding(false, true).GetString(data)));
                    continue;
                }
                records.Add(new(file.FullName, (mode & 0xf000) == 0x8000 ? mode : FileMode, file.Length, file.Crc32, file.Open));
            }
        }
        return records;
    }

    private static Record Link(string name, string target)
    {
        if (target.Split('/').Any(x => x is "" or "..") || target.IndexOfAny(['\\', ':', '\0']) >= 0 ||
            !name.StartsWith("Payload/", StringComparison.Ordinal) || name.EndsWith("/Info.plist", StringComparison.Ordinal))
            throw new InvalidDataException("Only relative symbolic links within the app are supported.");
        var bytes = Encoding.UTF8.GetBytes(target);
        return new(name, 0xa1ff, bytes.Length, ~UpdateCrc(uint.MaxValue, bytes), () => new MemoryStream(bytes));
    }

    private static async Task<List<Record>> DirectoryRecordsAsync(DirectoryInfo app, CancellationToken token)
    {
        var entries = new List<Record> { new("Payload/", DirectoryMode, 0, 0, null) };
        var buffer = new byte[128 * 1024];
        async Task AddAsync(FileSystemInfo item, string prefix)
        {
            token.ThrowIfCancellationRequested();
            string name = prefix + item.Name;
            if (item.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                if (item == app || item.LinkTarget == null) throw new InvalidDataException("Unsupported link in the application package.");
                entries.Add(Link(name, item.LinkTarget));
                return;
            }
            int mode = OperatingSystem.IsWindows() ? 0x1ed : (int)File.GetUnixFileMode(item.FullName) & 0x1ff;
            if (item is DirectoryInfo folder)
            {
                entries.Add(new(name + "/", mode | 0x4000, 0, 0, null));
                foreach (var child in folder.EnumerateFileSystemInfos().OrderBy(i => i.Name, StringComparer.Ordinal))
                    await AddAsync(child, name + "/").ConfigureAwait(false);
            }
            else
            {
                await using var input = File.OpenRead(item.FullName);
                if (input.Length > uint.MaxValue) throw new InvalidDataException("The ZIP stream cannot carry entries of 4 GiB or more.");
                uint crc = uint.MaxValue;
                int count;
                while ((count = await input.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
                    crc = UpdateCrc(crc, buffer.AsSpan(0, count));
                entries.Add(new(name, mode | 0x8000, input.Length, ~crc, () => File.OpenRead(item.FullName)));
            }
        }
        await AddAsync(app, "Payload/").ConfigureAwait(false);
        return entries;
    }

    private static byte[] Header(Record entry)
    {
        var name = Encoding.UTF8.GetBytes(entry.Name);
        using var bytes = new MemoryStream();
        using var writer = new BinaryWriter(bytes);
        bool extra = entry.Mode is not (DirectoryMode or FileMode);
        writer.Write(0x04034b50u);
        writer.Write((ushort)20);
        writer.Write(0u);
        writer.Write(0x00210000u);
        writer.Write(entry.Crc);
        writer.Write((uint)entry.Length);
        writer.Write((uint)entry.Length);
        writer.Write((ushort)name.Length);
        writer.Write((ushort)(extra ? 6 : 0));
        writer.Write(name);
        if (extra) { writer.Write(0x00025a53u); writer.Write((ushort)entry.Mode); }
        return bytes.ToArray();
    }

    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(i =>
    {
        uint value = (uint)i;
        for (int bit = 0; bit < 8; bit++) value = (value >> 1) ^ ((value & 1) == 0 ? 0u : 0xedb88320u);
        return value;
    }).ToArray();

    private static uint UpdateCrc(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (byte value in data) crc = CrcTable[(byte)(crc ^ value)] ^ (crc >> 8);
        return crc;
    }

    public ValueTask DisposeAsync() => stream.DisposeAsync();
}
