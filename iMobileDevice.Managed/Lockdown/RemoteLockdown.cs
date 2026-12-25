namespace iMobileDevice.Managed.Lockdown;

using iMobileDevice.Managed.RemoteXpc;
using iMobileDevice.Managed.Usbmuxd;

public sealed partial class LockdownClient
{
    private RemoteServiceDiscoveryClient? remote;
    private byte[]? remoteEscrow;
    public bool IsRemote => remote != null;

    /// <summary>Use an already connected RSD transport. The caller retains ownership of RSD.
    /// An optional remote escrow bag is only sent to services requesting it.</summary>
    public static async Task<LockdownClient> ConnectRemoteAsync(RemoteServiceDiscoveryClient rsd,
        CancellationToken cancellationToken = default, byte[]? escrowBag = null)
    {
        ArgumentNullException.ThrowIfNull(rsd);
        string id = rsd.UniqueDeviceId ?? throw new InvalidDataException("Missing RSD device identity.");
        if (string.IsNullOrWhiteSpace(UsbmuxdClient.NormalizeUdid(id))) throw new InvalidDataException("Empty RSD identity.");
        const string trusted = "com.apple.mobile.lockdown.remote.trusted";
        const string untrusted = "com.apple.mobile.lockdown.remote.untrusted";
        string name = rsd.Services.ContainsKey(trusted) ? trusted : untrusted;
        if (name == untrusted && escrowBag != null) throw new InvalidOperationException("Escrow requires trusted remote Lockdown.");
        var stream = await rsd.OpenCheckedServiceAsync(name, cancellationToken).ConfigureAwait(false);
        return new LockdownClient(new UsbmuxdClient(), new(-1, id, 0, UsbmuxdConnectionType.Network),
            stream, "iMobileDevice.Managed") { remote = rsd, remoteEscrow = escrowBag };
    }

    internal static string RemoteServiceName(string service, IReadOnlyDictionary<string, RsdServiceEntry> services)
    {
        foreach (string candidate in new[] { service + ".shim.remote", service + ".remote", service })
            if (services.TryGetValue(candidate, out var entry) && !entry.UsesRemoteXpc) return candidate;
        throw new NotSupportedException($"This tunnel does not advertise a Lockdown service for {service}.");
    }
}
