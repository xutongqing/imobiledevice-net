namespace iMobileDevice.Managed.Services;

using System.Runtime.CompilerServices;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.RemoteXpc;

/// <summary>Each operation opens an independent companion-proxy connection on a paired iPhone.</summary>
public sealed class CompanionProxyClient
{
    public const string ServiceName = "com.apple.companion_proxy";
    private readonly Func<CancellationToken, Task<Stream>> open;
    public CompanionProxyClient(LockdownClient lockdown) : this(ct => lockdown.ConnectToServiceAsync(ServiceName, cancellationToken: ct)) { }
    public CompanionProxyClient(RemoteServiceDiscoveryClient remote) : this(ct => remote.OpenCheckedServiceAsync(ServiceName + ".shim.remote", ct)) { }
    internal CompanionProxyClient(Func<CancellationToken, Task<Stream>> open) => this.open = open;

    private static PlistDictionary Check(PlistDictionary reply)
    {
        if (reply.GetString("Error") is string error) throw new IOException($"Companion proxy reported {error}.");
        return reply;
    }

    private async Task<PlistDictionary> ExchangeAsync(PlistDictionary request, CancellationToken token)
    {
        await using var channel = await open(token).ConfigureAwait(false);
        var reply = await new PlistServiceWire(channel).ExchangeDictionaryAsync(request, token).ConfigureAwait(false);
        // iOS also expresses an empty registry as an error. Other commands still require a paired watch.
        if (request.GetString("Command") == "GetDeviceRegistry" && reply.GetString("Error") == "NoPairedWatches")
            return new() { ["PairedDevicesArray"] = new PlistArray() };
        return Check(reply);
    }

    public async Task<PlistArray> ListAsync(CancellationToken token = default) =>
        (await ExchangeAsync(new() { ["Command"] = "GetDeviceRegistry" }, token).ConfigureAwait(false)).GetArray("PairedDevicesArray")
            ?? throw new InvalidDataException("Missing companion registry.");

    public async IAsyncEnumerable<PlistDictionary> WatchAsync([EnumeratorCancellation] CancellationToken token = default)
    {
        await using var channel = await open(token).ConfigureAwait(false);
        var wire = new PlistServiceWire(channel);
        await wire.SendAsync(new PlistDictionary { ["Command"] = "StartListeningForDevices" }, token).ConfigureAwait(false);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            yield return Check((await wire.ReceiveAsync(token).ConfigureAwait(false)).AsDictionary());
        }
    }

    public async Task<PlistNode> GetValueAsync(string udid, string key, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(udid);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var reply = await ExchangeAsync(new() { ["Command"] = "GetValueFromRegistry", ["GetValueGizmoUDIDKey"] = udid,
            ["GetValueKeyKey"] = key }, token).ConfigureAwait(false);
        return reply.TryGetValue("RetrievedValueDictionary", out var value) ? value : throw new InvalidDataException("Missing companion value.");
    }

    public async Task<ushort> StartForwardingAsync(ushort remotePort, string? service = null, bool preferWifi = false,
        bool lowPriority = false, CancellationToken token = default)
    {
        ArgumentOutOfRangeException.ThrowIfZero(remotePort);
        var request = new PlistDictionary { ["Command"] = "StartForwardingServicePort", ["GizmoRemotePortNumber"] = (int)remotePort,
            ["PreferWifi"] = preferWifi, ["IsServiceLowPriority"] = lowPriority };
        if (service != null) request["ForwardedServiceName"] = service;
        var port = (await ExchangeAsync(request, token).ConfigureAwait(false)).GetInt64("CompanionProxyServicePort");
        return port is > 0 and <= ushort.MaxValue ? (ushort)port.Value : throw new InvalidDataException("Missing or invalid companion proxy port.");
    }

    public Task<PlistDictionary> StopForwardingAsync(ushort remotePort, CancellationToken token = default)
    {
        ArgumentOutOfRangeException.ThrowIfZero(remotePort);
        return ExchangeAsync(new() { ["Command"] = "StopForwardingServicePort", ["GizmoRemotePortNumber"] = (int)remotePort }, token);
    }
}
