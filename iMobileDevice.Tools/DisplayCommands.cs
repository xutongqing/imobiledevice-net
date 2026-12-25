namespace iMobileDevice.Tools;

using System.Net;
using iMobileDevice.Managed.RemoteXpc;

internal static class DisplayCommands
{
    internal static async Task RunAsync(Arguments args, CoreDeviceClient device, CancellationToken token)
    {
        string host = args.Value("--bind") ?? "127.0.0.1";
        var address = host == "localhost" ? IPAddress.Loopback : IPAddress.Parse(host);
        bool web = args.Command.EndsWith(" serve-web");
        int port = args.Number(web ? "--http-port" : "--port", web ? 8080 : 5901);
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException("--port");
        long? display = args.Value("--display-id") is string id ? long.Parse(id, System.Globalization.CultureInfo.InvariantCulture) : null;
        string? password = args.Value("--password");
        bool control = args.Has("--control");
        if (control && !IPAddress.IsLoopback(address))
            throw new ArgumentException("Display control requires a loopback --bind address.");
        bool lowLatency = args.Has("--low-latency"), clipboard = args.Has("--share-clipboard");
        if (clipboard && !control) throw new ArgumentException("--share-clipboard requires --control on loopback.");
        if (args.Has("--audio") && !OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("VNC audio requires macOS and ffplay.");
        if (web) await DisplayMirror.ServeWebAsync(address, port, password, device, display, control, token,
            OperatingSystem.IsMacOS() && !args.Has("--no-audio"), lowLatency, Console.Error.WriteLine);
        else await DisplayMirror.ServeVncAsync(address, port, password, device, display, control, token,
            args.Has("--audio"), clipboard, lowLatency, Console.Error.WriteLine);
    }
}
