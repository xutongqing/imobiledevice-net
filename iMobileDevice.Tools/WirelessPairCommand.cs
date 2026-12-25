namespace iMobileDevice.Tools;

using iMobileDevice.Managed.RemotePairing;
using System.Net.Sockets;
using iMobileDevice.Managed.Bonjour;
using iMobileDevice.Managed.Lockdown;

internal static class WirelessPairCommand
{
    internal static async Task RunAsync(Arguments args, CancellationToken token)
    {
        var devices = new List<(string Name, LockdownClient Client)>();
        try
        {
            if (args.Positionals.Count > 0)
                devices.Add((args[0], await LockdownClient.ConnectTcpAsync(args[0], cancellationToken: token)));
            else
            {
                var services = await new BonjourClient().BrowseAsync(BonjourServiceTypes.Pairable, cancellationToken: token);
                foreach (var record in services)
                {
                    foreach (var ip in record.Endpoints.Select(e => e.FormattedAddress).Distinct())
                    {
                        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                        deadline.CancelAfter(TimeSpan.FromSeconds(4));
                        try
                        {
                            // The Apple TV advertisement has the port bytes swapped. Lockdown uses its standard port.
                            var client = await LockdownClient.ConnectTcpAsync(ip, cancellationToken: deadline.Token);
                            devices.Add(($"{record.Name ?? record.HostName} ({ip})", client));
                            break;
                        }
                        catch (Exception e) when (e is SocketException or IOException or LockdownException ||
                            e is OperationCanceledException && !token.IsCancellationRequested) { }
                    }
                }
            }
            if (devices.Count == 0) throw new IOException("Open Remote App and Devices on the Apple TV, or specify its hostname.");
            int selected = 0;
            if (devices.Count > 1)
            {
                for (int i = 0; i < devices.Count; i++) Console.Error.WriteLine($"{i + 1}. {devices[i].Name}");
                Console.Error.Write("Select a device: ");
                if (!int.TryParse(await Console.In.ReadLineAsync(token), out int number) || number < 1 || number > devices.Count)
                    throw new ArgumentException("Invalid selection.");
                selected = number - 1;
            }
            var device = devices[selected];
            await device.Client.PairWirelessAsync(new WirelessPairingCrypto(), async ct =>
            {
                Console.Error.Write($"Enter the PIN displayed by {device.Name}: ");
                return (await Console.In.ReadLineAsync(ct))?.Trim() ?? throw new EndOfStreamException("No PIN entered.");
            }, args.Value("--pair-records"), token);
            Console.WriteLine(device.Client.Device.SerialNumber);
        }
        finally { foreach (var (_, client) in devices) await client.DisposeAsync(); }
    }
}
