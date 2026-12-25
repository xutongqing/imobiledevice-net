namespace iMobileDevice.Tools;

using iMobileDevice.Managed.RemotePairing;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using iMobileDevice.Managed;
using iMobileDevice.Managed.Bonjour;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.RemoteXpc;
using iMobileDevice.Managed.Tunnel;
using iMobileDevice.Managed.Usbmuxd;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.Tls;
using Org.BouncyCastle.Tls.Crypto.Impl.BC;

internal static class WirelessTunnel
{
    internal static PairedRemoteEndpoint Select(IEnumerable<PairedRemoteEndpoint> devices, string? udid)
    {
        var expected = UsbmuxdClient.NormalizeUdid(udid);
        bool Match(string? value) => !string.IsNullOrWhiteSpace(value) &&
            string.Equals(UsbmuxdClient.NormalizeUdid(value), expected, StringComparison.OrdinalIgnoreCase);
        var matches = devices.Where(d => expected == null || Match(d.Identifier) || Match(d.SavedUdid))
            .GroupBy(d => d.Identifier).ToArray();
        return matches.Length switch
        {
            0 => throw new IOException("No matching paired Wi-Fi device. Check the network and remote pairing record."),
            1 => matches[0].First(),
            _ => throw new ArgumentException("Multiple paired devices found. Select one with --udid."),
        };
    }

    internal static async Task RunAsync(Arguments args, CancellationToken token)
    {
        var pin = QuicPacketStream.ParseProtocol(args, out bool quic);
        var device = Select(await new BonjourClient().FindPairedRemoteDevicesAsync(token: token), args.Value("--udid"));
        await RunAsync(device, (name, p) =>
        {
            if (!args.Has("--script-mode")) Console.Error.WriteLine($"Wi-Fi tunnel interface {name}.");
            Console.WriteLine($"{p.ServerAddress} {p.ServerRsdPort}");
        }, token, quic, pin, QuicPacketStream.IdleMilliseconds(args));
    }

    internal static async Task RunAsync(PairedRemoteEndpoint device, Action<string, CoreDeviceTunnelParameters> ready, CancellationToken token,
        bool quic = false, byte[]? pin = null, int idleMilliseconds = 30000,
        Func<CoreDeviceProxyClient, CancellationToken, Task>? useProxy = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        await using var control = await ConnectControlAsync(device, TcpTransport.ConnectAsync, ct, token);
        using var session = new RemotePinSession(control, false, RemotePinCommands.HostIdentifier(), "", "", []);
        await RunPairedAsync(session, device.Identifier, device.Address, ready, deadline, token, quic, pin, idleMilliseconds, useProxy);
    }

    internal static async Task<Stream> ConnectControlAsync(PairedRemoteEndpoint device,
        Func<string, ushort, CancellationToken, Task<Stream>> connect, CancellationToken deadline, CancellationToken caller)
    {
        try { return await connect(device.Address, device.Port, deadline); }
        catch (OperationCanceledException ex) when (deadline.IsCancellationRequested && !caller.IsCancellationRequested)
        {
            // TunnelDaemon retries timeouts. Only a caller cancellation should stop the monitor.
            throw new TimeoutException("RemotePairing control connection timed out.", ex);
        }
    }

    internal static RsdDevice SelectUsb(IEnumerable<RsdDevice> devices, string? udid)
    {
        string? expected = UsbmuxdClient.NormalizeUdid(udid);
        var matches = devices.Where(d => expected == null || string.Equals(expected, UsbmuxdClient.NormalizeUdid(d.UniqueDeviceID),
            StringComparison.OrdinalIgnoreCase)).DistinctBy(d => UsbmuxdClient.NormalizeUdid(d.UniqueDeviceID), StringComparer.OrdinalIgnoreCase).ToArray();
        return matches.Length switch
        {
            0 => throw new IOException("No matching USB RSD device. Specify --rsd HOST PORT for a reachable RSD service."),
            1 => matches[0],
            _ => throw new ArgumentException("Multiple RSD devices found. Select one with --udid.")
        };
    }

    internal static async Task RunUsbAsync(Arguments args, RemoteServiceDiscoveryClient rsd, CancellationToken token,
        Func<CoreDeviceProxyClient, CancellationToken, Task>? useProxy = null, Action<string, CoreDeviceTunnelParameters>? publish = null)
    {
        var pin = QuicPacketStream.ParseProtocol(args, out bool quic);
        if (!string.Equals(args.Value("--connection-type") ?? "usb", "usb", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("--rsd requires a USB connection for remote start-tunnel.");
        string id = rsd.UniqueDeviceId ?? throw new InvalidDataException("RSD did not identify the device.");
        string address = rsd.PeerAddress ?? throw new InvalidDataException("Expected a directly accessible RSD address.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        await using var control = await rsd.OpenMessageServiceAsync(PairingChannel.Xpc.ServiceName, deadline.Token);
        var hello = await control.ReadServiceMessageAsync(deadline.Token);
        if (hello.GetValueOrDefault("ServiceVersion") is not (long or ulong))
            throw new InvalidDataException("Missing RemotePairing XPC service version.");
        using var session = new RemotePinSession(new PairingChannel.Xpc(control), false, RemotePinCommands.HostIdentifier(), "", "", []);
        await RunPairedAsync(session, id, address, publish ?? ((name, p) =>
        {
            if (!args.Has("--script-mode")) Console.Error.WriteLine($"USB RSD tunnel interface {name}.");
            Console.WriteLine($"{p.ServerAddress} {p.ServerRsdPort}");
        }), deadline, token, quic, pin, QuicPacketStream.IdleMilliseconds(args), useProxy);
    }

    private static async Task RunPairedAsync(RemotePinSession session, string identifier, string address,
        Action<string, CoreDeviceTunnelParameters> ready, CancellationTokenSource deadline, CancellationToken token, bool quic, byte[]? pin, int idleMilliseconds,
        Func<CoreDeviceProxyClient, CancellationToken, Task>? useProxy)
    {
        var ct = deadline.Token;
        var key = new byte[32];
        try
        {
            using var identity = quic ? RSA.Create(2048) : null;
            ushort port = await session.OpenListenerAsync(identifier, key, ct, identity?.ExportSubjectPublicKeyInfo());
            if (identity != null)
            {
                CryptographicOperations.ZeroMemory(key);
                var ip = IPAddress.TryParse(address, out var parsed) ? parsed : (await Dns.GetHostAddressesAsync(address, ct)).First();
                var remote = new IPEndPoint(ip, port);
                await using var quicStream = new QuicPacketStream(remote, identity, pin, idleMilliseconds);
                await using var quicTunnel = await CoreDeviceProxyClient.OpenAsync(quicStream, ct, 1420);
                deadline.CancelAfter(Timeout.InfiniteTimeSpan);
                if (useProxy != null) await useProxy(quicTunnel, token);
                else await ExternalTunnel.RunAsync(quicTunnel, ready, token);
                return;
            }
            await using var socket = await TcpTransport.ConnectAsync(address, port, ct);
            // The TLS engine uses blocking socket I/O. Closing the socket also interrupts a pending read.
            using var stop = ct.Register(socket.Dispose);
            var tls = new TlsClientProtocol(socket);
            await Task.Run(() => tls.Connect(new RemotePairingTransport.TunnelClient(key)), ct);
            CryptographicOperations.ZeroMemory(key);
            await using var proxy = await RemotePairingTransport.OpenTlsProxyAsync(tls, ct);
            deadline.CancelAfter(Timeout.InfiniteTimeSpan);
            if (useProxy != null) await useProxy(proxy, token);
            else await ExternalTunnel.RunAsync(proxy, ready, token, socket.Dispose);
        }
        catch (Exception) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
        catch (Exception ex) when (ct.IsCancellationRequested) { throw new TimeoutException("RemotePairing tunnel setup timed out.", ex); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

}
