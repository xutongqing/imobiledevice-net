using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using iMobileDevice.Managed.Usbmuxd;

namespace iMobileDevice.Tools;

internal static class ForwardCommand
{
    private const string ReadyVariable = "IMOBILEDEVICE_FORWARD_READY_PIPE";

    internal static Func<IReadOnlyList<UsbmuxdDeviceInfo>, UsbmuxdDeviceInfo> PinTarget(
        Arguments args, IReadOnlyList<UsbmuxdDeviceInfo> initial)
    {
        var selected = DeviceSelection.ForDataChange(args, initial);
        string id = UsbmuxdClient.NormalizeUdid(selected.SerialNumber)
            ?? throw new IOException("Missing device identity.");
        return devices => UsbmuxdClient.MatchingDevices(devices, id, null)
            .OrderByDescending(d => d.ConnectionType == UsbmuxdConnectionType.Usb).FirstOrDefault()
            ?? throw new IOException("The selected forwarding device is disconnected.");
    }

    internal static async Task RunAsync(Arguments args, UsbmuxdClient mux, CancellationToken token)
    {
        if (args.Has("--daemonize"))
        {
            if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Background forwarding requires Unix.");
            await StartBackgroundAsync(token);
            return;
        }
        var ready = DetachIfRequested();
        string host = args.Value("--host") ?? "127.0.0.1";
        var ip = IPAddress.TryParse(host, out var literal) ? literal : (await Dns.GetHostAddressesAsync(host, token)).First();
        ushort src = ushort.Parse(args[0]), dst = ushort.Parse(args[1]);
        if (src == 0 || dst == 0) throw new ArgumentException("Ports must be between 1 and 65535.");
        var resolve = PinTarget(args, await mux.ListDevicesAsync(token));
        await using var forward = new PortForwarder(new IPEndPoint(ip, src), async ct =>
        {
            var device = resolve(await mux.ListDevicesAsync(ct));
            return await mux.ConnectAsync(device.DeviceId, dst, ct);
        }, token, ex => Console.Error.WriteLine(ex.Message));
        await SignalReadyAsync(ready, token);
        await forward.Completion;
    }

    internal static string? DetachIfRequested()
    {
        string? ready = Environment.GetEnvironmentVariable(ReadyVariable);
        if (ready != null && !OperatingSystem.IsWindows()) Detach();
        Environment.SetEnvironmentVariable(ReadyVariable, null);
        return ready;
    }

    internal static async Task SignalReadyAsync(string? ready, CancellationToken token)
    {
        if (ready != null)
        {
            using var pipe = new NamedPipeClientStream(".", ready, PipeDirection.Out, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(5000, token);
            await pipe.WriteAsync(new byte[] { 1 }, token);
        }
    }

    internal static async Task StartBackgroundAsync(CancellationToken token)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Background mode requires Unix.");
        // Darwin limits Unix socket paths to 104 bytes, and TMPDIR can already exceed half of that.
        string name = Path.Combine("/tmp", "imobile-forward-" + Guid.NewGuid().ToString("N"));
        using var pipe = new NamedPipeServerStream(name, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        string executable = Environment.ProcessPath ?? throw new IOException("Cannot locate the running executable.");
        var start = new ProcessStartInfo(executable) {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true
        };
        if (Path.GetFileNameWithoutExtension(executable) == "dotnet") start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        foreach (var value in Environment.GetCommandLineArgs().Skip(1).Where(v => v is not ("--daemonize" or "-d")))
            start.ArgumentList.Add(value);
        start.Environment[ReadyVariable] = name;
        using var child = Process.Start(start) ?? throw new IOException("Cannot launch forwarder.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            Task ready = pipe.WaitForConnectionAsync(deadline.Token);
            if (await Task.WhenAny(ready, child.WaitForExitAsync(deadline.Token)) != ready)
                throw new IOException("The background process exited before it could bind the port.");
            await ready;
            byte[] ack = new byte[1];
            await pipe.ReadExactlyAsync(ack, deadline.Token);
            Console.WriteLine(child.Id);
        }
        catch { if (!child.HasExited) child.Kill(); throw; }
    }

    private static void Detach()
    {
        if (setsid() < 0) throw new IOException("Cannot detach forwarder from its terminal.");
        int fd = open("/dev/null", 2);
        if (fd < 0) throw new IOException("Cannot open /dev/null.");
        try { for (int n = 0; n < 3; n++) if (dup2(fd, n) < 0) throw new IOException("Cannot redirect detached process streams."); }
        finally { if (fd > 2) close(fd); }
    }
    [DllImport("libc")] private static extern int setsid();
    [DllImport("libc")] private static extern int open(string path, int flags);
    [DllImport("libc")] private static extern int dup2(int oldFd, int newFd);
    [DllImport("libc")] private static extern int close(int fd);
}
