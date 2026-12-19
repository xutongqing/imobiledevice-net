namespace iMobileDevice.Managed.Services;

using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.Plist;

/// <summary>Reads one diagnostic CPIO archive from the legacy file relay. The destination stays open.</summary>
public sealed class FileRelayClient(Stream stream) : IAsyncDisposable
{
    public const string ServiceName = "com.apple.mobile.file_relay";
    private int started;

    public static async Task<FileRelayClient> ConnectAsync(LockdownClient device, CancellationToken token = default) =>
        new(await device.ConnectToServiceAsync(ServiceName, cancellationToken: token).ConfigureAwait(false));

    public async Task RequestSourcesAsync(IEnumerable<string> sources, Stream destination, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (!destination.CanWrite) throw new ArgumentException("Expected a writable archive destination.", nameof(destination));
        var names = new PlistArray();
        foreach (var source in sources.Distinct(StringComparer.Ordinal))
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(source);
            names.Add(source);
        }
        if (names.Count == 0) throw new ArgumentException("Select at least one file relay source.", nameof(sources));
        if (Interlocked.Exchange(ref started, 1) != 0) throw new InvalidOperationException("Open a new file relay for each request.");
        var reply = await new PlistServiceWire(stream).ExchangeDictionaryAsync(new() { ["Sources"] = names }, token).ConfigureAwait(false);
        if (reply.GetString("Status") != "Acknowledged" || reply.ContainsKey("Error"))
            throw new IOException(reply.GetString("Error") ?? "Archive request was not acknowledged.");
        await stream.CopyToAsync(destination, token).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync() => stream.DisposeAsync();
}
