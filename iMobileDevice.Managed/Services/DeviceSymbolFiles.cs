namespace iMobileDevice.Managed.Services;

using System.Buffers.Binary;
using iMobileDevice.Managed.Backup;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.RemoteXpc;
using Map = System.Collections.Generic.Dictionary<string, object?>;

public sealed record DeviceSymbolFile(string Path, long? Length);

/// <summary>Lists the dyld files offered for crash symbolication. Legacy indexed chunks with the same name form one file.</summary>
public sealed class DeviceSymbolFiles : IAsyncDisposable
{
    private const string RemoteService = "com.apple.dt.remoteFetchSymbols";
    private readonly LockdownClient? lockdown;
    private readonly RemoteXpcConnection? connection;
    private readonly List<DeviceSymbolFile> files = [];
    public IReadOnlyList<DeviceSymbolFile> Files => files.AsReadOnly();
    private DeviceSymbolFiles(LockdownClient lockdown) => this.lockdown = lockdown;
    private DeviceSymbolFiles(RemoteXpcConnection connection) => this.connection = connection;

    public static async Task<DeviceSymbolFiles> OpenAsync(RemoteServiceDiscoveryClient rsd, CancellationToken token = default)
    {
        rsd.RequireFeature(RemoteService, RemoteService + ".dyldSharedCacheFiles");
        var session = await rsd.OpenMessageServiceAsync(RemoteService, token).ConfigureAwait(false);
        try
        {
            await session.SendAsync(new Map { ["XPCDictionary_sideChannel"] = Guid.NewGuid(), ["DSCFilePaths"] = Array.Empty<object>() },
                expectingReply: true, cancellationToken: token).ConfigureAwait(false);
            var response = await session.ReadServiceMessageAsync(token).ConfigureAwait(false);
            int count = response.GetValueOrDefault("DSCFilePaths") switch { long n => checked((int)n), ulong n => checked((int)n),
                _ => throw new InvalidDataException("Missing symbol file count.") };
            if (count is < 0 or > 100000) throw new InvalidDataException("Invalid symbol file count.");
            var result = new DeviceSymbolFiles(session);
            for (int i = 0; i < count; i++)
            {
                var message = await session.ReadServiceMessageAsync(token).ConfigureAwait(false);
                if (message.GetValueOrDefault("DSCFilePaths") is not Map file || file.GetValueOrDefault("filePath") is not string path
                    || file.GetValueOrDefault("fileTransfer") is not Map transfer) throw new InvalidDataException("Invalid symbol file description.");
                long length = transfer.GetValueOrDefault("expectedLength") switch { long l when l >= 0 => l, ulong u => checked((long)u),
                    _ => throw new InvalidDataException("Missing symbol file length.") };
                result.files.Add(new(path, length));
            }
            return result;
        }
        catch { await session.DisposeAsync().ConfigureAwait(false); throw; }
    }

    public static async Task<DeviceSymbolFiles> OpenAsync(LockdownClient lockdown, CancellationToken token = default)
    {
        var result = new DeviceSymbolFiles(lockdown);
        await using var stream = await result.StartLegacyAsync(0x30303030, token).ConfigureAwait(false);
        var reply = (await new PlistServiceWire(stream).ReceiveAsync(token).ConfigureAwait(false)).AsDictionary();
        foreach (var name in reply.GetArray("files") ?? throw new InvalidDataException("Missing symbol file list."))
            result.files.Add(new(name.AsString(), null));
        return result;
    }

    private async Task<Stream> StartLegacyAsync(uint command, CancellationToken token)
    {
        var stream = await lockdown!.ConnectToServiceAsync("com.apple.dt.fetchsymbols", cancellationToken: token).ConfigureAwait(false);
        try
        {
            var buffer = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(buffer, command);
            await stream.WriteAsync(buffer, token).ConfigureAwait(false);
            await stream.FlushAsync(token).ConfigureAwait(false);
            await stream.ReadExactlyAsync(buffer, token).ConfigureAwait(false);
            if (BinaryPrimitives.ReadUInt32BigEndian(buffer) != command) throw new InvalidDataException("Invalid fetchsymbols acknowledgement.");
            return stream;
        }
        catch { await stream.DisposeAsync().ConfigureAwait(false); throw; }
    }

    public async Task DownloadAsync(string directory, bool force = false, CancellationToken token = default)
    {
        directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(directory);
        var targets = files.Select((file, index) => (file, index, path: BackupStorage.Resolve(directory, file.Path.TrimStart('/'))))
            .GroupBy(item => item.path, OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var target in targets)
        {
            token.ThrowIfCancellationRequested();
            if (connection != null && !force && File.Exists(target.Key) && new FileInfo(target.Key).Length == target.Sum(x => x.file.Length!.Value)) continue;
            var folder = Path.GetDirectoryName(target.Key)!;
            Directory.CreateDirectory(folder);
            string temp = Path.Combine(folder, Path.GetRandomFileName());
            var stage = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
            try
            {
                await using (stage.ConfigureAwait(false))
                    foreach (var item in target)
                    {
                        if (connection != null) await connection.CopyAdvertisedFileAsync(item.index, item.file.Length!.Value, stage, token).ConfigureAwait(false);
                        else await CopyLegacyFileAsync(item.index, stage, token).ConfigureAwait(false);
                    }
                File.Move(temp, target.Key, true);
            }
            finally { File.Delete(temp); }
        }
    }

    private async Task CopyLegacyFileAsync(int index, Stream destination, CancellationToken token)
    {
        await using var stream = await StartLegacyAsync(1, token).ConfigureAwait(false);
        var header = new byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(header, checked((uint)index));
        await stream.WriteAsync(header.AsMemory(0, 4), token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);
        await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
        ulong remaining = BinaryPrimitives.ReadUInt64BigEndian(header);
        var buffer = new byte[64 * 1024];
        while (remaining > 0)
        {
            int take = (int)Math.Min(remaining, (ulong)buffer.Length);
            await stream.ReadExactlyAsync(buffer.AsMemory(0, take), token).ConfigureAwait(false);
            await destination.WriteAsync(buffer.AsMemory(0, take), token).ConfigureAwait(false);
            remaining -= (uint)take;
        }
    }

    public ValueTask DisposeAsync() => connection?.DisposeAsync() ?? ValueTask.CompletedTask;
}
