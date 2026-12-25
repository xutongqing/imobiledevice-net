namespace iMobileDevice.Managed.RemoteXpc;

using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Map = System.Collections.Generic.Dictionary<string, object?>;

public enum CoreDeviceFileDomain : ulong { AppDataContainer = 1, AppGroupDataContainer = 2, Temporary = 3, SystemCrashLogs = 5 }
public sealed record CoreDeviceFileEvent(string EventType, string RelativePath, ulong Domain, string? Identifier);

/// <summary>Access to one CoreDevice file domain. Each operation owns and closes its session, including when cancelled.</summary>
public sealed class CoreDeviceFiles(RemoteServiceDiscoveryClient rsd, CoreDeviceFileDomain domain, string identifier = "")
{
    private const string Service = "com.apple.coredevice.fileservice.control";
    private const string Prefix = "com.apple.coredevice.feature.";
    internal sealed class Session(RemoteXpcConnection connection, string id) : IAsyncDisposable
    {
        public RemoteXpcConnection Connection => connection;
        public async Task<Map> RequestAsync(Map request, CancellationToken token)
        {
            request["SessionID"] = id;
            return await ExchangeAsync(connection, request, token).ConfigureAwait(false);
        }
        public ValueTask DisposeAsync() => connection.DisposeAsync();
    }

    private static async Task<Map> ExchangeAsync(RemoteXpcConnection connection, Map request, CancellationToken token)
    {
        await connection.SendAsync(request, cancellationToken: token).ConfigureAwait(false);
        var reply = await connection.ReadServiceMessageAsync(token).ConfigureAwait(false);
        if (reply.GetValueOrDefault("EncodedError") is { } error)
            throw new IOException($"{request["Cmd"]}: {reply.GetValueOrDefault("LocalizedDescription") ?? (error as Map)?.GetValueOrDefault("NSLocalizedDescription") ?? "device rejected request"}");
        return reply;
    }

    private async Task<Session> OpenAsync(string feature, CancellationToken token)
    {
        rsd.RequireFeature(Service, Prefix + feature);
        var connection = await rsd.OpenMessageServiceAsync(Service, token).ConfigureAwait(false);
        try
        {
            var reply = await ExchangeAsync(connection, new() { ["Cmd"] = "CreateSession", ["Domain"] = (ulong)domain,
                ["Identifier"] = identifier, ["Session"] = "", ["User"] = "mobile" }, token).ConfigureAwait(false);
            return new(connection, reply.GetValueOrDefault("NewSessionID") as string ?? throw new InvalidDataException("Missing file session ID."));
        }
        catch { await connection.DisposeAsync().ConfigureAwait(false); throw; }
    }

    public async Task<object> ListDirectoryAsync(string path, CancellationToken token = default)
    {
        await using var session = await OpenAsync("listFiles", token).ConfigureAwait(false);
        var reply = await session.RequestAsync(new() { ["Cmd"] = "RetrieveDirectoryList", ["MessageUUID"] = Guid.NewGuid().ToString(), ["Path"] = path }, token).ConfigureAwait(false);
        return reply.GetValueOrDefault("FileList") ?? throw new InvalidDataException("Missing file list.");
    }

    public async Task CopyFileToAsync(string path, Stream output, CancellationToken token = default)
    {
        await using var session = await OpenAsync("transferFiles", token).ConfigureAwait(false);
        var reply = await session.RequestAsync(new() { ["Cmd"] = "RetrieveFile", ["Path"] = path }, token).ConfigureAwait(false);
        await using var data = await rsd.ConnectToServiceAsync("com.apple.coredevice.fileservice.data", token).ConfigureAwait(false);
        byte[] header = new byte[40];
        "rwb!FILE"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt64BigEndian(header.AsSpan(8), Convert.ToUInt64(reply["Response"]));
        BinaryPrimitives.WriteUInt64BigEndian(header.AsSpan(24), Convert.ToUInt64(reply["NewFileID"]));
        await data.WriteAsync(header, token).ConfigureAwait(false);
        await data.FlushAsync(token).ConfigureAwait(false);
        await data.ReadExactlyAsync(header, token).ConfigureAwait(false);
        long remaining = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(36));
        byte[] buffer = new byte[64 * 1024];
        while (remaining > 0)
        {
            int count = (int)Math.Min(remaining, buffer.Length);
            await data.ReadExactlyAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            remaining -= count;
        }
    }

    public async Task ProposeEmptyFileAsync(string path, int permissions = 420, int uid = 501, int gid = 501, long? created = null,
        long? modified = null, CancellationToken token = default)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await using var session = await OpenAsync("transferFiles", token).ConfigureAwait(false);
        await session.RequestAsync(new() { ["Cmd"] = "ProposeEmptyFile", ["Path"] = path, ["FilePermissions"] = permissions,
            ["FileOwnerUserID"] = uid, ["FileOwnerGroupID"] = gid, ["FileCreationTime"] = created ?? now, ["FileLastModificationTime"] = modified ?? now }, token).ConfigureAwait(false);
    }

    private static Map Operation(string type, Map args)
    {
        args["Cmd"] = "FileSystemOperation";
        args["OperationType"] = type;
        return args;
    }

    private async Task<Map> OperateAsync(string type, Map args, CancellationToken token)
    {
        await using var session = await OpenAsync("filesystemoperation", token).ConfigureAwait(false);
        return await session.RequestAsync(Operation(type, args), token).ConfigureAwait(false);
    }

    /// <summary>Send one operation with device-specific argument names. The SDK supplies the command and session ID.</summary>
    public Task<Map> FileSystemOperationAsync(string operationType, IReadOnlyDictionary<string, object?> arguments,
        CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationType);
        return OperateAsync(operationType, new Map(arguments), token);
    }

    /// <summary>Keep a file-service session open for related operations using device-issued handles.</summary>
    public async Task<OperationSession> OpenOperationSessionAsync(CancellationToken token = default) =>
        new(await OpenAsync("filesystemoperation", token).ConfigureAwait(false));

    public sealed class OperationSession : IAsyncDisposable
    {
        private readonly Session session;
        private readonly SemaphoreSlim gate = new(1, 1);
        private int closed;
        internal OperationSession(Session session) => this.session = session;

        public async Task<Map> InvokeAsync(string operationType, IReadOnlyDictionary<string, object?> arguments,
            CancellationToken token = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(operationType);
            var request = Operation(operationType, new Map(arguments));
            await gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(closed != 0, this);
                return await session.RequestAsync(request, token).ConfigureAwait(false);
            }
            catch
            {
                // The stream has ordered replies. Never route a late response to a later request.
                await DisposeAsync().ConfigureAwait(false);
                throw;
            }
            finally { gate.Release(); }
        }

        public ValueTask DisposeAsync() => Interlocked.Exchange(ref closed, 1) == 0
            ? session.DisposeAsync() : ValueTask.CompletedTask;
    }

    public async Task<DirectoryHandle> OpenDirectoryAsync(string path, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var operations = await OpenOperationSessionAsync(token).ConfigureAwait(false);
        try
        {
            var reply = await operations.InvokeAsync("OpenDirectory", new Map { ["Path"] = path }, token).ConfigureAwait(false);
            foreach (string key in new[] { "DirectoryHandle", "DirectoryDescriptor", "FileDescriptor" })
                if (reply.GetValueOrDefault(key) is long or ulong or string or Guid)
                    return new DirectoryHandle(operations, key, reply[key]!);
            throw new InvalidDataException("Device did not return a directory handle.");
        }
        catch { await operations.DisposeAsync().ConfigureAwait(false); throw; }
    }

    public sealed class DirectoryHandle : IAsyncDisposable
    {
        private readonly OperationSession operations;
        private readonly Map arguments;
        private int closed;

        internal DirectoryHandle(OperationSession operations, string field, object handle)
        {
            this.operations = operations;
            arguments = new() { [field] = handle };
        }

        /// <summary>Read one device batch, preserving its entry metadata and end-of-directory fields.</summary>
        public async Task<Map> ReadAsync(CancellationToken token = default)
        {
            ObjectDisposedException.ThrowIf(closed != 0, this);
            try { return await operations.InvokeAsync("ReadDirectory", arguments, token).ConfigureAwait(false); }
            catch
            {
                Interlocked.Exchange(ref closed, 1);
                await operations.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref closed, 1) != 0) return;
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await operations.InvokeAsync("CloseDirectory", arguments, timeout.Token).ConfigureAwait(false);
            }
            finally { await operations.DisposeAsync().ConfigureAwait(false); }
        }
    }

    public Task SetAttributesAsync(string path, JsonObject attributes, CancellationToken token = default) =>
        OperateAsync("SetAttributes", new() { ["Path"] = path,
            ["Attributes"] = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(attributes) }, token);

    public Task<Map> ListExtendedAttributesAsync(string path, CancellationToken token = default) =>
        OperateAsync("ListExtendedAttributes", new() { ["Path"] = path }, token);

    public Task<Map> GetExtendedAttributeAsync(string path, string name, CancellationToken token = default) =>
        OperateAsync("GetExtendedAttribute", new() { ["Path"] = path, ["Name"] = name }, token);

    public Task SetExtendedAttributeAsync(string path, string name, byte[] value, CancellationToken token = default) =>
        OperateAsync("SetExtendedAttribute", new() { ["Path"] = path, ["Name"] = name, ["Value"] = value }, token);

    public Task RemoveExtendedAttributeAsync(string path, string name, CancellationToken token = default) =>
        OperateAsync("RemoveExtendedAttribute", new() { ["Path"] = path, ["Name"] = name }, token);

    public Task CreateDirectoryAsync(string path, CancellationToken token = default) => OperateAsync("CreateDirectory", new() { ["Path"] = path }, token);
    public Task RemoveDirectoryAsync(string path, CancellationToken token = default) => OperateAsync("RemoveDirectory", new() { ["Path"] = path }, token);
    public Task RemoveFileAsync(string path, CancellationToken token = default) => OperateAsync("RemoveFile", new() { ["Path"] = path }, token);
    public Task RenameAsync(string from, string to, CancellationToken token = default) => OperateAsync("Rename", new() { ["OldPath"] = from, ["NewPath"] = to }, token);
    public Task CreateSymlinkAsync(string path, string target, CancellationToken token = default) =>
        OperateAsync("CreateSymbolicLink", new() { ["Path"] = path, ["TargetPath"] = target }, token);

    public async Task<JsonObject> GetAttributesAsync(string path, bool followSymlinks = true, CancellationToken token = default)
    {
        var reply = await OperateAsync("GetAttributes", new() { ["Path"] = path, ["FollowSymlinks"] = followSymlinks }, token).ConfigureAwait(false);
        JsonNode? result = reply.GetValueOrDefault("Attributes") switch { byte[] bytes => JsonNode.Parse(bytes), string s => JsonNode.Parse(s), _ => null };
        return result as JsonObject ?? throw new InvalidDataException("Missing file attributes.");
    }

    public async Task WriteFileAsync(string path, Stream input, CancellationToken token = default)
    {
        await using var session = await OpenAsync("filesystemoperation", token).ConfigureAwait(false);
        // Darwin O_WRONLY | O_CREAT | O_TRUNC, independent of the host OS.
        var reply = await session.RequestAsync(Operation("OpenFile", new() { ["Path"] = path, ["Flags"] = 0x601L, ["Mode"] = 420UL }), token).ConfigureAwait(false);
        long fd = Convert.ToInt64(reply["FileDescriptor"]);
        byte[] buffer = new byte[512 * 1024];
        ulong offset = 0;
        try
        {
            int count;
            while ((count = await input.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
            {
                await session.RequestAsync(Operation("WriteFile", new() { ["FileDescriptor"] = fd, ["Offset"] = offset,
                    ["FileData"] = count == buffer.Length ? buffer : buffer[..count] }), token).ConfigureAwait(false);
                offset += (uint)count;
            }
        }
        finally
        {
            // A cancelled outstanding request can still have an unread reply. Closing its session releases the descriptor.
            if (!token.IsCancellationRequested)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await session.RequestAsync(Operation("CloseFile", new() { ["FileDescriptor"] = fd }), cleanup.Token).ConfigureAwait(false);
            }
        }
    }

    public async IAsyncEnumerable<CoreDeviceFileEvent> WatchAsync(IEnumerable<string>? paths = null, [EnumeratorCancellation] CancellationToken token = default)
    {
        await using var session = await OpenAsync("monitorfilechanges", token).ConfigureAwait(false);
        var selected = paths?.ToArray() ?? [];
        await session.RequestAsync(new() { ["Cmd"] = "MonitorFileEvents", ["MessageUUID"] = Guid.NewGuid().ToString().ToUpperInvariant(),
            ["MonitoringConfig"] = new Map { ["domains"] = new object[] { (ulong)domain }, ["domainIdentifiers"] = new[] { identifier },
                ["relativePaths"] = selected.Length == 0 ? new[] { "." } : selected } }, token).ConfigureAwait(false);
        while (true)
        {
            var msg = await session.Connection.ReadServiceMessageAsync(token).ConfigureAwait(false);
            if (msg.GetValueOrDefault("MonitoringEvents") is not List<object?> events) continue;
            foreach (Map item in events.Cast<Map>())
                yield return new((string)item["eventType"]!, (string)item["relativePath"]!, Convert.ToUInt64(item["domain"]), item.GetValueOrDefault("domainIdentifier") as string);
        }
    }
}
