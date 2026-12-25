namespace iMobileDevice.Tools;

using System.Globalization;
using iMobileDevice.Managed.RemoteXpc;
using iMobileDevice.Managed.Tunnel;

internal static class NativeDevices
{
    public static async Task RunAsync(Arguments args, CancellationToken token)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("--native requires macOS.");
        if (args.Has("--rsd") || args.Has("--no-native") || args.Has("--protocol") || args.Has("--quic-peer-sha256") || args.Has("--connection-type"))
            throw new ArgumentException("--native selects the Apple transport and cannot be combined with other transport options.");
        bool tunnel = args.Command == "remote start-tunnel";
        string? udid = args.Value("--udid");
        var window = TimeSpan.FromSeconds(double.Parse(args.Value("--timeout") ?? "3", CultureInfo.InvariantCulture));
        await using var helper = await NativeRemotedTunnel.Helper.StartAsync(window, tunnel, token);
        if (tunnel)
        {
            var (_, host, port) = await helper.OpenEndpointAsync(udid, token);
            Console.WriteLine(args.Has("--script-mode") ? $"{host} {port}" : $"--rsd {host} {port}");
            await helper.WaitForExitAsync(token);
            throw new IOException("Apple tunnel ended.");
        }

        var peers = helper.Peers.Where(p => udid == null || RsdTunnel.Matches(p.udid, udid)).ToArray();
        if (args.Command == "remote browse") { Program.Json(peers.Select(p => new { p.udid, p.model, p.name })); return; }
        if (peers.Length != 1) throw new IOException("Select exactly one connected device with --udid.");
        DeviceCommands.Print(RemoteServiceDiscoveryClient.DecodeAuxiliaryMetadata(peers[0].kvs));
    }
}
