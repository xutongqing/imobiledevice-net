namespace iMobileDevice.Managed.RemoteXpc;

using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using iMobileDevice.Managed.Tunnel;
using Map = System.Collections.Generic.Dictionary<string, object?>;

public sealed partial class CoreDeviceClient
{
    private async Task<long> ActiveDisplayAsync(CancellationToken token)
    {
        var info = await GetDisplayInfoAsync(token).ConfigureAwait(false) as Map;
        var all = (info?.GetValueOrDefault("displays") as IEnumerable<object?>)?.OfType<Map>().ToArray() ?? [];
        var builtIn = all.Where(d => d.GetValueOrDefault("external") is not true);
        var display = builtIn.FirstOrDefault(d => d.GetValueOrDefault("active") is true)
            ?? builtIn.FirstOrDefault(d => d.GetValueOrDefault("backlightState") is string state && state != "off")
            ?? all.FirstOrDefault(d => d.GetValueOrDefault("primary") is true);
        return Convert.ToInt64(display?.GetValueOrDefault("displayId") ?? 1);
    }

    internal Task<object> StartMediaAsync(bool video, string receiver, ushort port, string sender, long display, Guid session, CancellationToken token)
    {
        if (video && Version.TryParse(rsd.OsVersion, out var version) && version.Major < 27)
            throw new NotSupportedException("CoreDevice display video requires iOS 27 or later.");
        var options = new Map {
            ["AVCMediaStreamNegotiatorAccessNetworkType"] = new Map { ["int"] = 1L },
            ["AVCMediaStreamNegotiatorTransportProtocolType"] = new Map { ["int"] = 2L },
            ["avcMediaStreamOptionClientSessionID"] = new Map { ["uuid"] = session }
        };
        if (video)
        {
            options["CoreDeviceVideoDisplayMode"] = new Map { ["string"] = "DisplayByID" };
            options["VideoStreamForDisplayID"] = new Map { ["int"] = display };
        }
        return InvokeAsync("displayservice", "startmediastream", new() {
            ["clientSupportedFeatures"] = 140UL, ["direction"] = "output", ["negotiatorOffer"] = MediaStreamOffer.Build(video),
            ["options"] = options, ["receiverIP"] = receiver, ["receiverPort"] = (ulong)port,
            ["senderIP"] = sender, ["timeout"] = 20UL, ["type"] = video ? "video" : "audio"
        }, token, "mediastreamstart");
    }

    /// <summary>Writes length-prefixed RTP datagrams from the device display or system audio to the destination.</summary>
    public async Task<long> CaptureMediaAsync(Stream destination, bool video, TimeSpan duration, long? displayId = null,
        ushort port = 0, CancellationToken token = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(duration, TimeSpan.Zero);
        if (!destination.CanWrite) throw new ArgumentException("A writable stream is required.", nameof(destination));
        var size = new byte[4];
        long count = 0;
        await foreach (var data in ReceiveMediaAsync(video, duration, displayId, port, token).ConfigureAwait(false))
        {
            BinaryPrimitives.WriteInt32BigEndian(size, data.Length);
            await destination.WriteAsync(size, token).ConfigureAwait(false);
            await destination.WriteAsync(data, token).ConfigureAwait(false);
            count++;
        }
        return count;
    }

    /// <summary>Receives the paired device's display RTP stream until the consumer closes it.</summary>
    public IAsyncEnumerable<ReadOnlyMemory<byte>> WatchDisplayPacketsAsync(long? displayId = null, CancellationToken token = default) =>
        ReceiveMediaAsync(true, null, displayId, 0, token);

    private async IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveMediaAsync(bool video, TimeSpan? duration, long? displayId, ushort port,
        [EnumeratorCancellation] CancellationToken token)
    {
        var peer = rsd.PeerAddress ?? throw new IOException("RSD did not supply a peer address.");
        var address = IPAddress.TryParse(peer, out var ip) ? ip :
            (await Dns.GetHostAddressesAsync(peer, token).ConfigureAwait(false)).First(a => a.AddressFamily == AddressFamily.InterNetworkV6);
        long id = video ? displayId ?? await ActiveDisplayAsync(token).ConfigureAwait(false) : 0;
        using var receiver = rsd.Tunnel?.BindMediaReceiver(port) ?? new MediaDatagramReceiver(address, port);
        await StartMediaAsync(video, receiver.Local.Address.ToString(), (ushort)receiver.Local.Port, address.ToString(), id, Guid.NewGuid(), token).ConfigureAwait(false);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            if (duration.HasValue) deadline.CancelAfter(duration.Value);
            while (!deadline.IsCancellationRequested)
            {
                ReadOnlyMemory<byte> data;
                try { data = await receiver.ReceiveAsync(deadline.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested) { break; }
                yield return data;
            }
            token.ThrowIfCancellationRequested();
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { await InvokeAsync("displayservice", "stopmediastream", new() { ["stopAll"] = true }, cleanup.Token, "mediastreamstop").ConfigureAwait(false); }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or NotSupportedException) { }
        }
    }
}
