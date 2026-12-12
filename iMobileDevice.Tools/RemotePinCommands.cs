namespace iMobileDevice.Tools;

using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using iMobileDevice.Managed.Backup;
using iMobileDevice.Managed.Bonjour;

internal static class RemotePinCommands
{
    internal static string HostIdentifier()
    {
        // uuid3(NAMESPACE_DNS, hostname), as used by the Python pairing record.
        byte[] ns = new Guid("6ba7b810-9dad-11d1-80b4-00c04fd430c8").ToByteArray(bigEndian: true);
        byte[] hash = MD5.HashData([.. ns, .. Encoding.UTF8.GetBytes(Dns.GetHostName())]);
        hash[6] = (byte)((hash[6] & 0x0f) | 0x30);
        hash[8] = (byte)((hash[8] & 0x3f) | 0x80);
        return new Guid(hash, bigEndian: true).ToString().ToUpperInvariant();
    }

    internal static async Task PairUsbAsync(iMobileDevice.Managed.Lockdown.LockdownClient lockdown, bool remoteUnlock, CancellationToken token)
    {
        if (lockdown.Device.ConnectionType != iMobileDevice.Managed.Usbmuxd.UsbmuxdConnectionType.Usb)
            throw new InvalidOperationException("RemotePairing setup requires a trusted USB connection.");
        await using var stream = await lockdown.ConnectToServiceAsync("com.apple.dt.remotepairingdeviced.lockdown", cancellationToken: token);
        using var session = new RemotePinSession(stream, false, HostIdentifier(), Dns.GetHostName(), "computer-model", RandomNumberGenerator.GetBytes(16));
        await session.PairAsync(lockdown.Device.SerialNumber, token, remoteUnlock, trustedUsb: true);
    }

    internal static async Task PairAsync(Arguments args, CancellationToken token)
    {
        var services = await new BonjourClient().BrowseRemotePairingManualPairingAsync(cancellationToken: token);
        var choices = services.Where(s => s.Endpoints.Count > 0 && s.TxtRecords.GetValueOrDefault("identifier") is { Length: > 0 } &&
            (args.Value("--name") is not string name || s.TxtRecords.GetValueOrDefault("name") == name) &&
            (args.Value("--udid") is not string id || s.TxtRecords.GetValueOrDefault("identifier") == id))
            .GroupBy(s => s.TxtRecords["identifier"]!).ToArray();
        if (choices.Length == 0) throw new IOException("No matching device is advertising manual pairing.");
        int index = 0;
        if (choices.Length > 1)
        {
            for (int i = 0; i < choices.Length; i++)
                Console.Error.WriteLine($"{i + 1}. {choices[i].First().Name} ({choices[i].Key})");
            Console.Error.Write("Choose device: ");
            if (!int.TryParse(await Console.In.ReadLineAsync(token), out int selected) || selected < 1 || selected > choices.Length)
                throw new ArgumentException("Invalid device selection.");
            index = selected - 1;
        }
        var choice = choices[index];
        BackupStorage.ValidateIdentifier(choice.Key);
        Exception? failure = null;
        foreach (var ep in choice.SelectMany(x => x.Endpoints).Select(e => e.ToIPEndPoint()).Distinct().OrderBy(e => e.Address.IsIPv6LinkLocal))
        {
            using var client = new TcpClient(ep.AddressFamily);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            try { await client.ConnectAsync(ep, deadline.Token); }
            catch (Exception e) when (e is SocketException || e is OperationCanceledException && !token.IsCancellationRequested)
            { failure = e; continue; }
            // Once a PIN is requested the attempt belongs to this connection.
            using var session = new RemotePinSession(client.GetStream(), false, HostIdentifier(), Dns.GetHostName(), "computer-model", RandomNumberGenerator.GetBytes(16));
            Console.WriteLine(await session.PairAsync(choice.Key, token, args.Has("--remote-unlock")));
            return;
        }
        throw new IOException("Could not connect to the advertised pairing addresses.", failure);
    }

    internal static async Task AcceptAsync(Arguments args, CancellationToken token)
    {
        var name = args.Value("--name") ?? Dns.GetHostName();
        var model = args.Value("--model") ?? "Mac17,7";
        int port = args.Number("--port", 0);
        if (port is < 0 or > 65535) throw new ArgumentOutOfRangeException("--port");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (args.Value("--timeout") is { } limit)
        {
            double seconds = double.Parse(limit, CultureInfo.InvariantCulture);
            if (!double.IsFinite(seconds) || seconds <= 0) throw new ArgumentOutOfRangeException("--timeout");
            deadline.CancelAfter(TimeSpan.FromSeconds(seconds));
        }
        byte[] irk = RandomNumberGenerator.GetBytes(16);
        string id = HostIdentifier();
        using var listener = TcpListener.Create(port);
        listener.Start();
        var selectedPort = checked((ushort)((IPEndPoint)listener.LocalEndpoint).Port);
        using var advertising = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var publisher = BonjourClient.AdvertisePairableHostAsync(Guid.Parse(id), name, model, irk, selectedPort, advertising.Token);
        try
        {
            Console.Error.WriteLine($"Select {name} in Settings > Developer > Paired Macs on the device.");
            var incoming = listener.AcceptTcpClientAsync(advertising.Token).AsTask();
            if (await Task.WhenAny(incoming, publisher) == publisher) await publisher;
            using var device = await incoming;
            using var session = new RemotePinSession(device.GetStream(), true, id, name, model, irk);
            Console.WriteLine(await session.AcceptAsync(deadline.Token));
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        { throw new TimeoutException("Timed out waiting for the device to complete pairing."); }
        finally
        {
            await advertising.CancelAsync();
            listener.Stop();
            try { await publisher; }
            catch (OperationCanceledException) when (advertising.IsCancellationRequested) { }
        }
    }
}
