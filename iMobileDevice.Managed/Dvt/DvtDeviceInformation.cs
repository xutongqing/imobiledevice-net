namespace iMobileDevice.Managed.Dvt;

using System.Globalization;
using System.Runtime.CompilerServices;

public sealed partial class DvtClient
{
    private const string DeviceInfoService = "com.apple.instruments.server.services.deviceinfo";

    private async Task<T> QueryAsync<T>(string service, string selector, CancellationToken token, params object[] arguments)
    {
        uint channel = await OpenChannelAsync(service, token).ConfigureAwait(false);
        try
        {
            var reply = await dtx.InvokeAsync(channel, selector, arguments.Select(DtxAuxArg.Archived).ToArray(), cancellationToken: token).ConfigureAwait(false);
            return reply.Payload is T result ? result : throw new InvalidDataException($"Unexpected response to {selector}.");
        }
        finally { await CloseChannelAsync(channel).ConfigureAwait(false); }
    }

    /// <summary>Lists device paths depth first, continuing past unreadable children during recursive walks.</summary>
    public async IAsyncEnumerable<string> ListDirectoryAsync(string path, bool recursive = false, [EnumeratorCancellation] CancellationToken token = default)
    {
        uint channel = await OpenChannelAsync(DeviceInfoService, token).ConfigureAwait(false);
        try
        {
            async Task<List<object?>?> ReadDirectory(string directory, bool required)
            {
                try
                {
                    var reply = await dtx.InvokeAsync(channel, "directoryListingForPath:", [DtxAuxArg.Archived(directory)], cancellationToken: token).ConfigureAwait(false);
                    if (reply.Payload is List<object?> entries) return entries;
                }
                catch (InvalidOperationException) when (!required) { return null; }
                if (required) throw new IOException($"Failed to list directory: {directory}");
                return null;
            }

            var pending = new Stack<(string Path, List<object?> Entries, int Index)>();
            pending.Push((path, (await ReadDirectory(path, true).ConfigureAwait(false))!, 0));
            while (pending.TryPop(out var current))
            {
                for (int i = current.Index; i < current.Entries.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    if (current.Entries[i] is not string name || name is "" or "." or ".." || name.Contains('/')) continue;
                    string child = current.Path.TrimEnd('/') + "/" + name;
                    yield return child;
                    if (!recursive || await ReadDirectory(child, false).ConfigureAwait(false) is not { Count: > 0 } nested) continue;
                    pending.Push((current.Path, current.Entries, i + 1));
                    pending.Push((child, nested, 0));
                    break;
                }
            }
        }
        finally { await CloseChannelAsync(channel).ConfigureAwait(false); }
    }

    public Task<bool> IsProcessRunningAsync(int pid, CancellationToken token = default) =>
        QueryAsync<bool>(DeviceInfoService, "isRunningPid:", token, pid);
    public Task<string> GetUserNameAsync(int uid, CancellationToken token = default) =>
        QueryAsync<string>(DeviceInfoService, "nameForUID:", token, uid);
    public Task<string> GetGroupNameAsync(int gid, CancellationToken token = default) =>
        QueryAsync<string>(DeviceInfoService, "nameForGID:", token, gid);
    public Task<List<object?>> ListApplicationsAsync(CancellationToken token = default) =>
        QueryAsync<List<object?>>("com.apple.instruments.server.services.device.applictionListing", "installedApplicationsMatching:registerUpdateToken:",
            token, new Dictionary<string, object?>(), "");
    public async Task<IReadOnlyDictionary<ulong, string>> GetTraceCodesAsync(CancellationToken token = default)
    {
        string content = await QueryAsync<string>(DeviceInfoService, "traceCodesFile", token).ConfigureAwait(false);
        var result = new Dictionary<ulong, string>();
        using var reader = new StringReader(content);
        while (reader.ReadLine() is { } line)
        {
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) continue;
            if (parts.Length != 2) throw new InvalidDataException("Invalid trace-codes entry.");
            string code = parts[0].StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? parts[0][2..] : parts[0];
            result[ulong.Parse(code, NumberStyles.HexNumber, CultureInfo.InvariantCulture)] = parts[1];
        }
        return result;
    }
}
