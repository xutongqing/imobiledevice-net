namespace iMobileDevice.Managed.Services;

using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.RemoteXpc;

/// <summary>Exchanges restore manifests with the device's Preboard service. The device handles user authorization.</summary>
public sealed class PreboardClient(Stream stream) : IAsyncDisposable
{
    public const string ServiceName = "com.apple.preboardservice_v2";
    private readonly PlistServiceWire wire = new(stream);
    private readonly SemaphoreSlim gate = new(1);
    private bool interrupted;

    public static async Task<PreboardClient> ConnectAsync(LockdownClient device, CancellationToken token = default) =>
        new(await device.ConnectToServiceAsync(ServiceName, cancellationToken: token).ConfigureAwait(false));

    public static async Task<PreboardClient> ConnectAsync(RemoteServiceDiscoveryClient rsd, CancellationToken token = default) =>
        new(await rsd.OpenCheckedServiceAsync(ServiceName + ".shim.remote", token).ConfigureAwait(false));

    public Task<PlistDictionary> CreateStashbagAsync(ReadOnlyMemory<byte> manifest, CancellationToken token = default) =>
        CommandAsync("CreateStashbag", manifest, token);

    public Task<PlistDictionary> CommitAsync(ReadOnlyMemory<byte> manifest, CancellationToken token = default) =>
        CommandAsync("CommitStashbag", manifest, token);

    private async Task<PlistDictionary> CommandAsync(string operation, ReadOnlyMemory<byte> manifest, CancellationToken token)
    {
        if (manifest.IsEmpty) throw new ArgumentException("Expected a restore manifest.", nameof(manifest));
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (interrupted) throw new IOException("Reconnect after an interrupted Preboard exchange.");
            interrupted = true;
            var result = await wire.ExchangeDictionaryAsync(new() { ["Command"] = operation, ["Manifest"] = manifest.ToArray() }, token).ConfigureAwait(false);
            interrupted = false;
            if (result.ContainsKey("Error")) throw new IOException(result.GetString("Error") ?? "Preboard request failed.");
            return result;
        }
        finally { gate.Release(); }
    }

    public ValueTask DisposeAsync() => stream.DisposeAsync();
}
