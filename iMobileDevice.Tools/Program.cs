using System.Globalization;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using iMobileDevice.Managed.Afc;
using iMobileDevice.Managed.Apps;
using iMobileDevice.Managed.Backup;
using iMobileDevice.Managed.Bonjour;
using iMobileDevice.Managed.Dvt;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.RemoteXpc;
using iMobileDevice.Managed.Services;
using iMobileDevice.Managed.Tunnel;
using iMobileDevice.Managed.Usbmuxd;

namespace iMobileDevice.Tools;

internal static class Program
{
    internal static void Json(object? value) => Console.WriteLine(JsonSerializer.Serialize(value));

    public static async Task<int> Main(string[] argv)
    {
        if (argv.Length == 0 || argv.Contains("--help") || argv.Contains("-h"))
        {
            Console.WriteLine("imobiledevice COMMAND [--udid UDID]\n  Use --rsd HOST PORT for an existing tunnel. Repeat --only, --only-regex, --filter or --key to combine them.");
            foreach (var (name, spec) in Arguments.Commands) Console.WriteLine($"  {name} {spec}".TrimEnd());
            return 0;
        }
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        try { return await RunAsync(new Arguments(argv), stop.Token); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return 130; }
        catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
    }

    private static async Task<int> RunAsync(Arguments args, CancellationToken token)
    {
        string command = args.Command;
        if (args.Value("--usbmux") is { } address) Environment.SetEnvironmentVariable("USBMUXD_SOCKET_ADDRESS",
            !Path.IsPathRooted(address) && !address.StartsWith("UNIX:", StringComparison.OrdinalIgnoreCase) &&
            !address.StartsWith("TCP:", StringComparison.OrdinalIgnoreCase) && address.Contains(':') ? "TCP:" + address : address);
        var mux = new UsbmuxdClient();
        if (command == "doctor") return await Doctor.RunAsync(args, mux, token);
        if (command.StartsWith("bonjour "))
        {
            var bonjour = new BonjourClient();
            var limit = args.Value("--timeout") is { } s ? TimeSpan.FromSeconds(double.Parse(s, CultureInfo.InvariantCulture)) : BonjourClient.DefaultTimeout;
            if (command != "bonjour mobdev2")
            {
                bool manual = command.EndsWith("-manual-pairing");
                Json((await bonjour.FindRemotePairingAsync(manual, limit, token)).Select(ep => manual
                    ? (object)new { hostname = ep.Hostname, port = ep.Port, name = ep.Name } : new { hostname = ep.Hostname, port = ep.Port }));
            }
            else
            {
                var devices = new List<object>();
                await foreach (var (ip, client) in bonjour.FindMobdev2Async(args.Value("--pair-records"), timeout: limit, cancellationToken: token))
                {
                    await using var close = client;
                    var values = await client.GetAllValuesAsync(cancellationToken: token);
                    var fields = new[] { "DeviceClass", "DeviceName", "BuildVersion", "ProductVersion", "ProductType", "UniqueDeviceID" }
                        .ToDictionary(k => k, values.GetString);
                    fields["ip"] = ip;
                    fields["Identifier"] = ip;
                    devices.Add(fields);
                }
                Json(devices);
            }
            return 0;
        }
        if (args.Value("--rsd") is { } endpoint)
        {
            var parts = endpoint.Split(',');
            if (parts.Length != 2) throw new ArgumentException("Expected --rsd HOST PORT.");
            await using var rsd = await RemoteServiceDiscoveryClient.ConnectAsync(parts[0], ushort.Parse(parts[1]), token);
            await RemoteAsync(args, rsd, token);
            return 0;
        }
        if (command == "usbmux forward") { await ForwardCommand.RunAsync(args, mux, token); return 0; }
        var device = await mux.SelectDeviceAsync(args.Value("--udid"), cancellationToken: token) ?? throw new IOException("No matching device.");
        if (command == "lockdown save-pair-record")
        {
            byte[] bytes = await mux.ReadPairRecordDataAsync(device.SerialNumber, token) ?? throw new IOException("No pair record found.");
            await WritePairRecordAsync(args[0], bytes, token);
            return 0;
        }
        await using var lockdown = await LockdownClient.ConnectAsync(mux, device, handshake: command != "lockdown unpair", cancellationToken: token);
        switch (command)
        {
            case "lockdown unpair": await lockdown.UnpairAsync(args.Optional, token); break;
            case "lockdown date": Console.WriteLine((await lockdown.GetDateAsync(token)).ToString("yyyy-MM-dd HH:mm:ss.FFFFFF")); break;
            case "lockdown locale":
                if (args.Optional != null) await lockdown.SetLocaleAsync(args[0], token);
                Json(await lockdown.GetLocaleAsync(token)); break;
            case "lockdown language":
                if (args.Optional != null) await lockdown.SetLanguageAsync(args[0], token);
                Json(await lockdown.GetLanguageAsync(token)); break;
            case "lockdown device-name":
                if (args.Optional != null) await lockdown.SetDeviceNameAsync(args[0], token);
                else Console.WriteLine(await lockdown.GetDeviceNameAsync(token));
                break;
            case "lockdown assistive-touch": case "lockdown wifi-connections":
                bool wifi = command == "lockdown wifi-connections";
                if (args.Optional != null)
                {
                    bool state = args[0] switch { "on" => true, "off" => false, _ => throw new ArgumentException("Expected on or off.") };
                    if (wifi) await lockdown.SetWifiConnectionsAsync(state, token); else await lockdown.SetAssistiveTouchAsync(state, token);
                }
                else if (wifi) Json(new { EnableWifiConnections = await lockdown.GetWifiConnectionsAsync(token) });
                else Json(new { AssistiveTouchEnabledByiTunes = await lockdown.GetAssistiveTouchAsync(token) });
                break;
            case "lockdown service": case "lockdown developer-service":
                await using (var stream = await lockdown.ConnectToServiceAsync(args[0], cancellationToken: token))
                    await ServiceShell.RunAsync<Stream>(stream, token);
                break;
            case "springboard shell":
                await using (var board = await SpringBoardServicesClient.ConnectAsync(lockdown, token)) await ServiceShell.RunAsync(board, token);
                break;
            case "crash shell":
                await using (var crash = await CrashReportsClient.ConnectAsync(lockdown, cancellationToken: token)) await AfcShell.RunAsync(crash.Afc, "/", crash, token, args.Values("--tool"));
                break;
            case "afc shell": case "apps afc":
                bool docs = args.Has("--documents");
                await using (var afc = command == "afc shell" ? await AfcClient.ConnectAsync(lockdown, token) :
                    await AppContainer.OpenAsync(lockdown, args[0], docs ? AppContainerScope.Documents : AppContainerScope.Container, token))
                    await AfcShell.RunAsync(afc, docs ? "/Documents" : "/", null, token, args.Values("--tool"));
                break;
            case "diagnostics battery monitor":
                await using (var diagnostics = await DiagnosticsRelayClient.ConnectAsync(lockdown, token))
                    await foreach (var sample in diagnostics.MonitorBatteryAsync(token)) Json(sample);
                break;
            case "lockdown start-tunnel":
                await ExternalTunnel.RunAsync(lockdown, args.Has("--script-mode"), token); break;
            case var _ when command.StartsWith("remote "):
                await using (var tunnel = new UserspaceTcpTunnel(await CoreDeviceProxyClient.ConnectAsync(lockdown, token)))
                await using (var rsd = await RemoteServiceDiscoveryClient.ConnectAsync(tunnel, token)) await RemoteAsync(args, rsd, token);
                break;
            case var _ when command.StartsWith("developer "):
                await using (var dvt = await DvtClient.ConnectAsync(lockdown, token)) await DvtAsync(args, dvt, token);
                break;
            case var _ when command.StartsWith("backup2 "):
                await BackupCommands.RunAsync(args, new MobileBackupClient(lockdown), token); break;
            case var _ when command.StartsWith("profile "):
                await ProfileAsync(args, lockdown, token); break;
            default: throw new ArgumentException("Unknown command.");
        }
        return 0;
    }

    private static async Task RemoteAsync(Arguments args, RemoteServiceDiscoveryClient rsd, CancellationToken token)
    {
        if (args.Command == "remote rsd-info") Json(rsd.Handshake);
        else if (args.Command == "remote service")
        {
            var stream = await rsd.ConnectToServiceAsync(args[0], token);
            await using var xpc = await RemoteXpcConnection.ConnectAsync(stream, token);
            await ServiceShell.RunAsync(xpc, token);
        }
        else { await using var dvt = await DvtClient.ConnectAsync(rsd, token); await DvtAsync(args, dvt, token); }
    }

    private static async Task DvtAsync(Arguments args, DvtClient dvt, CancellationToken token)
    {
        if (args.Command.EndsWith(" shell")) await ServiceShell.RunAsync(dvt, token);
        else if (args.Command.EndsWith(" screenshot")) await File.WriteAllBytesAsync(args[0], await dvt.TakeScreenshotAsync(token), token);
        else await Sysmon.RunAsync(args, dvt, token);
    }

    private static async Task ProfileAsync(Arguments args, LockdownClient lockdown, CancellationToken token)
    {
        using var identity = args.Value("--keybag") is { } pem
            ? args.Command == "profile supervise" ? X509Certificate2.CreateFromPem(await File.ReadAllTextAsync(pem, token))
            : X509Certificate2.CreateFromPemFile(pem) : null;
        if (args.Command == "profile supervise") { await lockdown.SuperviseAsync(args[0], identity, token, PromptForActivationAsync); return; }
        await using var mc = await MobileConfigClient.ConnectAsync(lockdown, token);
        switch (args.Command)
        {
            case "profile install-wifi-profile": await mc.InstallWifiProfileAsync(args[0], args[1], args[2], identity: identity, cancellationToken: token); break;
            case "profile install-http-proxy": await mc.InstallHttpProxyAsync(args[0], ushort.Parse(args[1]), identity, token); break;
            case "profile remove-http-proxy": await mc.RemoveHttpProxyAsync(token); break;
            case "profile install-restrictions-profile":
                int delay = args.Number("--enforced-software-update-delay", 0);
                if (delay is < 0 or > 90) throw new ArgumentOutOfRangeException("delay", "Expected 0–90 days.");
                await mc.InstallRestrictionsProfileAsync(delay, identity: identity, cancellationToken: token); break;
        }
    }

    private static async Task<IReadOnlyDictionary<string,string>> PromptForActivationAsync(ActivationPrompt prompt, CancellationToken token)
    {
        if (Console.IsInputRedirected) throw new IOException("Activation requires owner sign-in at an interactive terminal.");
        Console.Error.WriteLine(prompt.Title);
        Console.Error.WriteLine(prompt.Description);
        var result = new Dictionary<string,string>();
        foreach (var field in prompt.Fields)
        {
            Console.Error.Write(field.Label + " ");
            if (!field.Secure) result[field.Id] = await Console.In.ReadLineAsync(token) ?? throw new EndOfStreamException();
            else
            {
                var value = new System.Text.StringBuilder();
                while (true)
                {
                    while (!Console.KeyAvailable) await Task.Delay(40, token);
                    var key = Console.ReadKey(intercept: true);
                    if (key.Key == ConsoleKey.Enter) break;
                    if (key.Key == ConsoleKey.Backspace) { if (value.Length > 0) value.Length--; }
                    else if (!char.IsControl(key.KeyChar)) value.Append(key.KeyChar);
                }
                Console.Error.WriteLine();
                result[field.Id] = value.ToString();
                value.Clear();
            }
        }
        return result;
    }

    private static async Task WritePairRecordAsync(string path, byte[] data, CancellationToken token)
    {
        string temporary = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, Path.GetRandomFileName());
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        await using (var stream = new FileStream(temporary, options))
        {
            try { await stream.WriteAsync(data, token); }
            catch { stream.Close(); File.Delete(temporary); throw; }
        }
        try { File.Move(temporary, path, true); }
        finally { File.Delete(temporary); }
    }
}
