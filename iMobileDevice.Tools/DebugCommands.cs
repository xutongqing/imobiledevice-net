namespace iMobileDevice.Tools;

using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using iMobileDevice.Managed.Apps;
using iMobileDevice.Managed.Dvt;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.RemoteXpc;
using iMobileDevice.Managed.Tunnel;
using iMobileDevice.Managed.Usbmuxd;

internal static class DebugCommands
{
    private const string RemoteProxy = "com.apple.internal.dt.remote.debugproxy";
    private const string LegacyProxy = "com.apple.debugserver.DVTSecureSocketProxy";

    internal static IPEndPoint Endpoint(Arguments args)
    {
        var ip = IPAddress.Parse(args.Value("--host") ?? "127.0.0.1");
        if (!IPAddress.IsLoopback(ip)) throw new ArgumentException("Use a loopback debug listener.");
        return new IPEndPoint(ip, args.Number("--local-port", 0));
    }

    internal static async Task RunAsync(Arguments args, LockdownClient device, CancellationToken token)
    {
        string? version = await device.GetStringValueAsync("ProductVersion", cancellationToken: token);
        if (!Version.TryParse(version, out var os)) throw new InvalidDataException("Missing iOS version.");
        if (os.Major < 17)
        {
            if (args.Command.EndsWith(" lldb")) throw new NotSupportedException("Use start-server on iOS < 17.");
            await ForwardAsync(args, ct => device.ConnectToServiceAsync(LegacyProxy, cancellationToken: ct), null, token);
            return;
        }
        await using var tunnel = new UserspaceTcpTunnel(await CoreDeviceProxyClient.ConnectAsync(device, token));
        await using var rsd = await RemoteServiceDiscoveryClient.ConnectAsync(tunnel, token);
        VerifyDevice(device, rsd);
        await RemoteAsync(args, rsd, device, token);
    }

    private static void VerifyDevice(LockdownClient lockdown, RemoteServiceDiscoveryClient rsd)
    {
        if (!string.Equals(UsbmuxdClient.NormalizeUdid(lockdown.Device.SerialNumber),
            UsbmuxdClient.NormalizeUdid(rsd.UniqueDeviceId), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The debug tunnel and paired device must have the same UDID.");
    }

    internal static async Task RemoteAsync(Arguments args, RemoteServiceDiscoveryClient rsd, LockdownClient? device, CancellationToken token)
    {
        rsd.GetService(RemoteProxy);
        Task<Stream> Connect(CancellationToken ct) => rsd.ConnectToServiceAsync(RemoteProxy, ct);
        if (args.Command.EndsWith(" start-server"))
        {
            if (args.Has("--rsd") && !args.Has("--local-port") && !args.Has("--host"))
            {
                var host = args.Value("--rsd")!.Split(',')[0].Trim('[', ']');
                if (host.Contains(':')) host = $"[{host}]";
                Console.WriteLine($"process connect connect://{host}:{rsd.GetService(RemoteProxy).Port}");
                return;
            }
            await ForwardAsync(args, Connect, null, token);
            return;
        }

        string target = args[0];
        DirectoryInfo? build = null;
        try
        {
            if (target.EndsWith(".xcodeproj", StringComparison.OrdinalIgnoreCase) && Directory.Exists(target))
            {
                build = Directory.CreateTempSubdirectory("imobile-build-");
                var info = new ProcessStartInfo("xcodebuild") { UseShellExecute = false };
                foreach (var arg in new[] { "-project", Path.GetFullPath(target), "-configuration", args.Value("--configuration") ?? "Debug",
                    "-sdk", "iphoneos", $"CONFIGURATION_BUILD_DIR={build.FullName}", "build" }) info.ArgumentList.Add(arg);
                await RunProcessAsync(info, token);
                target = build.GetDirectories("*.app").Single().FullName;
            }
            string bundle = target;
            if (File.Exists(target) || Directory.Exists(target))
            {
                bundle = await PackageBundleAsync(target, token);
                await using var paired = device == null ? await LockdownClient.ConnectByUdidAsync(
                    rsd.UniqueDeviceId ?? throw new IOException("A device UDID is required for installation."), cancellationToken: token) : null;
                VerifyDevice(device ?? paired!, rsd);
                await InstallationProxyClient.InstallAsync(device ?? paired!, target, cancellationToken: token);
            }
            if (string.IsNullOrWhiteSpace(bundle) || bundle.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-')))
                throw new ArgumentException("Expected an installed bundle identifier, .app, .ipa or Xcode project.");
            await using var dvt = await DvtClient.ConnectAsync(rsd, token);
            int pid = await dvt.GetApplicationProcessIdAsync(bundle, token) ?? 0;
            if (pid <= 0)
            {
                if (!args.Has("--launch")) throw new IOException("Application is not running. Use --launch to start it.");
                pid = await dvt.LaunchApplicationAsync(bundle, [], new Dictionary<string, string>(), killExisting: false,
                    startSuspended: true, token: token);
            }
            if (pid <= 0) throw new IOException("Could not determine the target PID.");
            await ForwardAsync(args, Connect, pid, token);
        }
        finally { build?.Delete(true); }
    }

    internal static async Task<string> PackageBundleAsync(string path, CancellationToken token)
    {
        byte[] data;
        if (Directory.Exists(path) && path.TrimEnd(Path.DirectorySeparatorChar).EndsWith(".app", StringComparison.OrdinalIgnoreCase))
            data = await File.ReadAllBytesAsync(Path.Combine(path, "Info.plist"), token);
        else if (File.Exists(path) && path.EndsWith(".ipa", StringComparison.OrdinalIgnoreCase))
        {
            using var zip = ZipFile.OpenRead(path);
            var entry = zip.Entries.Single(e => e.FullName.Split('/') is ["Payload", var name, "Info.plist"] && name.EndsWith(".app"));
            if (entry.Length is < 1 or > 16777216) throw new InvalidDataException("Invalid app metadata size.");
            data = new byte[(int)entry.Length];
            await using var stream = entry.Open();
            await stream.ReadExactlyAsync(data, token);
        }
        else throw new ArgumentException("Expected an .app or .ipa package.");
        return PlistSerializer.Parse(data).AsDictionary().GetString("CFBundleIdentifier") ?? throw new InvalidDataException("Missing bundle identifier.");
    }

    private static async Task ForwardAsync(Arguments args, Func<CancellationToken, Task<Stream>> connect, int? pid, CancellationToken token)
    {
        await using var server = new PortForwarder(Endpoint(args), connect, token, e => Console.Error.WriteLine(e.Message));
        if (pid == null)
        {
            Console.WriteLine($"process connect connect://{server.LocalEndpoint}");
            await server.Completion;
        }
        else await RunProcessAsync(Lldb(args, server.LocalEndpoint, pid.Value), token);
    }

    internal static ProcessStartInfo Lldb(Arguments args, IPEndPoint endpoint, int pid)
    {
        var info = new ProcessStartInfo(args.Value("--lldb-command") ?? "lldb") { UseShellExecute = false };
        void Add(string line)
        {
            if (line.IndexOfAny(['\r','\n','\0']) >= 0) throw new ArgumentException("Expected one LLDB command per option.");
            info.ArgumentList.Add("-o");
            info.ArgumentList.Add(line);
        }
        Add("platform select remote-ios");
        Add($"process connect connect://{endpoint}");
        Add($"process attach --pid {pid}");
        foreach (var name in args.Values("--break"))
        {
            if (name.IndexOfAny(['"', '\\', '`']) >= 0) throw new ArgumentException("Invalid breakpoint name.");
            Add($"breakpoint set --name \"{name}\"");
        }
        if (args.Has("--launch")) Add("process continue");
        foreach (var line in args.Values("--command")) Add(line);
        return info;
    }

    private static async Task RunProcessAsync(ProcessStartInfo info, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var process = Process.Start(info) ?? throw new IOException($"Cannot start {info.FileName}.");
        try { await process.WaitForExitAsync(token); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            throw;
        }
        if (process.ExitCode != 0) throw new IOException($"{info.FileName} exited with status {process.ExitCode}.");
    }
}
