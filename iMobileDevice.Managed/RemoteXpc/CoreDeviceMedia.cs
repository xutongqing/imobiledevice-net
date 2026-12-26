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
        var display = SelectDisplay(await GetDisplayInfoAsync(token).ConfigureAwait(false));
        return Convert.ToInt64(display?.GetValueOrDefault("displayId") ?? 1);
    }

    internal void RequireVideoStream()
    {
        if (Version.TryParse(rsd.OsVersion, out var version) && version.Major < 27)
            throw new NotSupportedException("CoreDevice display video requires iOS 27 or later.");
        rsd.RequireFeature(Service("displayservice"), Feature("startmediastream"));
    }

    /// <summary>Negotiate a stream for an already bound UDP receiver.</summary>
    public Task<object> StartMediaAsync(bool video, string receiver, ushort port, string sender, long display, Guid session,
        CancellationToken token = default, DisplayStreamOptions? settings = null, ulong timeoutSeconds = 20)
    {
        ArgumentOutOfRangeException.ThrowIfZero(port);
        ArgumentOutOfRangeException.ThrowIfZero(timeoutSeconds);
        if (!IPAddress.TryParse(receiver, out _) || !IPAddress.TryParse(sender, out _)) throw new ArgumentException("Expected sender and receiver IP addresses.");
        if (session == Guid.Empty) throw new ArgumentException("Missing session identifier.", nameof(session));
        if (video) RequireVideoStream();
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
            ["clientSupportedFeatures"] = 140UL, ["direction"] = "output", ["negotiatorOffer"] = MediaStreamOffer.Build(video, settings),
            ["options"] = options, ["receiverIP"] = receiver, ["receiverPort"] = (ulong)port,
            ["senderIP"] = sender, ["timeout"] = timeoutSeconds, ["type"] = video ? "video" : "audio"
        }, token, "mediastreamstart");
    }

    internal static Map StopMediaInput(IEnumerable<uint>? identifiers)
    {
        if (identifiers == null) return new() { ["stopAll"] = true };
        var ids = identifiers.Distinct().Select(n => (object)(ulong)n).ToArray();
        if (ids.Length == 0) throw new ArgumentException("Specify at least one stream identifier.", nameof(identifiers));
        return new() { ["stopAll"] = false, ["identifiers"] = ids };
    }

    /// <summary>Pass stream identifiers for a selective stop. Null explicitly stops all streams.</summary>
    public Task<object> StopMediaAsync(IEnumerable<uint>? identifiers, CancellationToken token = default) =>
        InvokeAsync("displayservice", "stopmediastream", StopMediaInput(identifiers), token, "mediastreamstop");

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
            if (!HasRtpPayload(data.Span)) continue;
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

    internal CoreDevicePasteboard Pasteboard => new(rsd);

    internal IAsyncEnumerable<ReadOnlyMemory<byte>> MirrorPacketsAsync(bool video, long? display, Guid session, CancellationToken token, DisplayViewerOptions? viewer = null) =>
        ReceiveMediaAsync(video, null, display, 0, token, session, viewer);

    internal static bool HasRtpPayload(ReadOnlySpan<byte> packet)
    {
        // Exclude RTCP, malformed CSRC/extension headers and padding-only packets.
        if (packet.Length <= 12 || packet[0] >> 6 != 2 || (packet[1] & 127) is >= 64 and <= 95)
            return false;
        int start = 12 + (packet[0] & 15) * 4;
        if ((packet[0] & 16) != 0)
        {
            if (packet.Length < start + 4) return false;
            start += 4 + BinaryPrimitives.ReadUInt16BigEndian(packet[(start + 2)..]) * 4;
        }
        int padding = (packet[0] & 32) != 0 ? packet[^1] : 0;
        return ((packet[0] & 32) == 0 || padding > 0) && packet.Length > start + padding;
    }

    internal static byte[] ReceiverReport(uint local, uint remote, uint highest)
    {
        var bytes = new byte[52];
        bytes[0] = 0x81; bytes[1] = 201; bytes[3] = 7;
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(4), local);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8), remote);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(16), highest);
        bytes[32] = 0x81; bytes[33] = 202; bytes[35] = 4;
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(36), local);
        bytes[40] = 1; bytes[41] = 7;
        "imobile"u8.CopyTo(bytes.AsSpan(42));
        return bytes;
    }

    private async IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveMediaAsync(bool video, TimeSpan? duration, long? displayId, ushort port,
        [EnumeratorCancellation] CancellationToken token, Guid? sharedSession = null, DisplayViewerOptions? viewer = null)
    {
        var peer = rsd.PeerAddress ?? throw new IOException("RSD did not supply a peer address.");
        var address = IPAddress.TryParse(peer, out var ip) ? ip :
            (await Dns.GetHostAddressesAsync(peer, token).ConfigureAwait(false)).First(a => a.AddressFamily == AddressFamily.InterNetworkV6);
        long id = video ? displayId ?? await ActiveDisplayAsync(token).ConfigureAwait(false) : 0;
        using var receiver = rsd.Tunnel?.BindMediaReceiver(port) ?? new MediaDatagramReceiver(address, port);
        var answer = await StartMediaAsync(video, receiver.Local.Address.ToString(), (ushort)receiver.Local.Port, address.ToString(), id, sharedSession ?? Guid.NewGuid(), token, viewer?.Stream).ConfigureAwait(false);
        var config = ((answer as Map)?.GetValueOrDefault("connection") as Map)?.GetValueOrDefault("streamConfig") as Map;
        uint Field(string key) => uint.TryParse(config?.GetValueOrDefault(key)?.ToString(), out var value) ? value : 0;
        uint portNumber = Field("SourcePort"), local = Field("RemoteSSRC"), remote = Field("LocalSSRC"), highest = 0;
        var feedback = video && viewer != null ? new DisplayFeedback(local, remote, viewer) : null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (duration.HasValue) deadline.CancelAfter(duration.Value);
        Task? periodic = null;
        // A still screen can stop producing RTP. Keep reporting the last sequence even then.
        async Task ReportPeriodicallyAsync()
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            try
            {
                while (await timer.WaitForNextTickAsync(deadline.Token).ConfigureAwait(false))
                    await receiver.ReportAsync((ushort)portNumber, ReceiverReport(local, remote, Volatile.Read(ref highest)),
                        deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
            catch { deadline.Cancel(); throw; }
        }
        try
        {
            while (!deadline.IsCancellationRequested)
            {
                ReadOnlyMemory<byte> data;
                try { data = await receiver.ReceiveAsync(deadline.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested) { break; }
                if (data.Length >= 12 && portNumber is > 0 and <= 65535 && local != 0 && remote != 0 &&
                    data.Span[0] >> 6 == 2 && (data.Span[1] & 127) is not (>= 64 and <= 95))
                {
                    ushort seq = BinaryPrimitives.ReadUInt16BigEndian(data.Span[2..]);
                    if (periodic == null) { highest = seq; periodic = ReportPeriodicallyAsync(); }
                    else
                    {
                        ushort delta = unchecked((ushort)(seq - highest));
                        if (delta < 32768) Volatile.Write(ref highest, highest + delta);
                    }
                    if (feedback?.Observe(data.Span, Environment.TickCount64) is { } reports)
                        foreach (var report in reports)
                            await receiver.ReportAsync((ushort)portNumber, report, token).ConfigureAwait(false);
                }
                yield return data;
            }
            token.ThrowIfCancellationRequested();
        }
        finally
        {
            deadline.Cancel();
            // Only the video owner stops the shared mirror session.
            if (sharedSession == null || video)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try { await StopMediaAsync(null, cleanup.Token).ConfigureAwait(false); }
                catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or NotSupportedException) { }
            }
            if (periodic != null) await periodic.ConfigureAwait(false);
        }
    }
}
