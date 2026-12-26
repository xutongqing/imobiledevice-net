using System.Globalization;
using System.Net;
using System.Reflection;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using iMobileDevice.Managed.Afc;
using iMobileDevice.Managed.Apps;
using iMobileDevice.Managed.Backup;
using iMobileDevice.Managed.Bonjour;
using iMobileDevice.Managed.Dvt;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.RemoteXpc;
using iMobileDevice.Managed.Recovery;
using iMobileDevice.Managed.Services;
using iMobileDevice.Managed.Tunnel;
using iMobileDevice.Managed.Usbmuxd;

namespace iMobileDevice.Tools;

internal static partial class Program
{
    internal static void CheckIdentity(string? expected, string? actual)
    {
        if (string.IsNullOrWhiteSpace(actual) || expected != null &&
            !string.Equals(UsbmuxdClient.NormalizeUdid(expected), UsbmuxdClient.NormalizeUdid(actual), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The connection did not confirm the device UDID.");
    }

    internal static void Json(object? value) => Console.WriteLine(JsonSerializer.Serialize(value));

    public static async Task<int> Main(string[] argv)
    {
        if (argv.Length == 0 || argv.Contains("--help") || argv.Contains("-h"))
        {
            Console.WriteLine("imobiledevice [--reconnect] COMMAND [--udid UDID]\n  Device transports: --userspace, --native, --remotepairing, --remotepairing-host HOST[:PORT], --mobdev2, --mobdev2-host HOST\n  Use --rsd HOST PORT or --tunnel UDID[:PORT] / UDID@HOST[:PORT] for an existing tunnel. Repeat --only, --only-regex, --filter or --key to combine them.");
            foreach (var (name, spec) in Arguments.Commands) Console.WriteLine($"  {name} {spec}".TrimEnd());
            return 0;
        }
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        try
        {
            if (argv[0] != "--reconnect") return await RunAsync(new Arguments(argv), stop.Token);
            var args = new Arguments(argv[1..]);
            args.EnableReconnect();
            return await SubscribeAsync(args, RunAsync, stop.Token);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return 130; }
        catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
    }

    private static async Task<int> RunAsync(Arguments args, CancellationToken token)
    {
        string command = args.Command;
        if ((args.Value("--usbmux-address") ?? args.Value("--usbmux")) is { } address) Environment.SetEnvironmentVariable("USBMUXD_SOCKET_ADDRESS",
            !Path.IsPathRooted(address) && !address.StartsWith("UNIX:", StringComparison.OrdinalIgnoreCase) &&
            !address.StartsWith("TCP:", StringComparison.OrdinalIgnoreCase) && address.Contains(':') ? "TCP:" + address : address);
        if (args.CommonTransport && Arguments.Transports.Any(args.Has))
            return await SelectedTransportAsync(args, token);
        if (args.Value("--tunnel") is { } selector)
        {
            var (daemon, id) = TunnelDaemonClient.FromSelector(selector);
            var expected = UsbmuxdClient.NormalizeUdid(args.Value("--udid"));
            await using var remote = await daemon.GetDeviceAsync(id ?? expected, token);
            // GetDeviceAsync already resolved the directory key through local pairing data.
            if (expected != null && id != null && !string.Equals(expected, id, StringComparison.OrdinalIgnoreCase))
                CheckIdentity(expected, remote.UniqueDeviceId);
            args.PinVerifiedDevice(remote.UniqueDeviceId!);
            await RemoteAsync(args, remote, token);
            return 0;
        }
        if (command.StartsWith("backup2 ", StringComparison.Ordinal) && args.Has("--offline"))
        {
            await BackupCommands.RunOfflineAsync(args, token);
            return 0;
        }
        if (command == "profile create-keybag")
        {
            await DeviceCommands.CreateKeybagAsync(args[0], args[1], token);
            return 0;
        }
        if (command == "developer dvt core-profile-session events") { KdebugEvents.List(args); return 0; }
        if (command == "remote pair") { await RemotePinCommands.PairAsync(args, token); return 0; }
        if (command == "remote pair-host") { await RemotePinCommands.AcceptAsync(args, token); return 0; }
        if (command == "remote delete-pair") { RemotePairingRecords.Delete(args[0]); return 0; }
        if (command is "remote start-tunnel" or "remote auxiliary-metadata" or "remote browse" &&
            args.Toggle("--native", command == "remote auxiliary-metadata" && !args.Has("--rsd") && OperatingSystem.IsMacOS()))
        {
            await NativeDevices.RunAsync(args, token);
            return 0;
        }
        var mux = new UsbmuxdClient();
        if (command == "version")
        {
            var assembly = typeof(Program).Assembly;
            Console.WriteLine(assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
                ?? assembly.GetName().Version?.ToString());
            return 0;
        }
        if (command == "usbmux list")
        {
            var devices = UsbmuxdClient.MatchingDevices(await mux.ListDevicesAsync(token),
                UsbmuxdClient.NormalizeUdid(args.Value("--udid")), args.Has("--usb") == args.Has("--network")
                    ? null : args.Has("--usb") ? UsbmuxdConnectionType.Usb : UsbmuxdConnectionType.Network);
            Json(devices.Select(d => new { d.SerialNumber, d.DeviceId, d.ProductId, ConnectionType = d.ConnectionType.ToString(), d.LocationId }));
            return 0;
        }
        if (command == "lockdown pair-wireless") { await WirelessPairCommand.RunAsync(args, token); return 0; }
        if (command == "remote tunneld") { await TunnelDaemon.RunAsync(args, mux, token); return 0; }
        if (command is "restore tss" or "restore enter" or "restore exit" or "restore enter-dfu" or "restore shell" or "restore ramdisk" or "restore update" || command == "restore restart" && !args.Has("--rsd"))
        {
            await RecoveryCommands.RunAsync(args, mux, token);
            return 0;
        }
        if (command == "doctor") return await Doctor.RunAsync(args, mux, token);
        if (command.StartsWith("bonjour ") || command == "remote browse")
        {
            var bonjour = new BonjourClient();
            var limit = args.Value("--timeout") is { } s ? TimeSpan.FromSeconds(double.Parse(s, CultureInfo.InvariantCulture)) : BonjourClient.DefaultTimeout;
            if (command == "remote browse")
            {
                var wifi = bonjour.FindPairedRemoteDevicesAsync(limit, token);
                var usb = bonjour.FindRsdDevicesAsync(limit, token);
                await Task.WhenAll(usb, wifi);
                Json(new { usb = await usb, wifi = await wifi });
            }
            else if (command == "bonjour rsd")
            {
                var native = new List<iMobileDevice.Managed.Bonjour.RsdDevice>();
                if (args.Toggle("--native", OperatingSystem.IsMacOS()))
                {
                    try { native = await iMobileDevice.Managed.Tunnel.NativeRemotedTunnel.DiscoverUsbAsync(limit, token); }
                    catch (Exception ex) when (!args.Has("--native") && ex is IOException or System.ComponentModel.Win32Exception)
                    { Console.Error.WriteLine(ex.Message); }
                }
                if (!args.Has("--native")) native.AddRange(await bonjour.FindRsdDevicesAsync(limit, token));
                Json(native.DistinctBy(d => (d.UniqueDeviceID, d.Address, d.Port)));
            }
            else if (command != "bonjour mobdev2")
            {
                bool manual = command.EndsWith("-manual-pairing");
                Json((await bonjour.FindRemotePairingAsync(manual, limit, token)).Select(ep => manual
                    ? (object)new { hostname = ep.Hostname, port = ep.Port, name = ep.Name } : new { hostname = ep.Hostname, port = ep.Port }));
            }
            else
            {
                var devices = new List<object>();
                var matches = args.Value("--udid") is { } requested
                    ? bonjour.FindMobdev2ByUdidAsync(requested, args.Value("--pair-records"), onlyPaired: false, timeout: limit, cancellationToken: token)
                    : bonjour.FindMobdev2Async(args.Value("--pair-records"), timeout: limit, cancellationToken: token);
                await foreach (var (ip, client) in matches)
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
        if (command.EndsWith(" webdav", StringComparison.Ordinal) && args.Has("--mount") && !WebDavCommand.MountSupported)
        {
            Console.Error.WriteLine("--mount requires mount_webdav on macOS, net on Windows, or gio on Linux.");
            return 2;
        }
        if (args.Value("--rsd") is { } endpoint)
        {
            if ((command == "developer core-device display serve-web" || DisplayCommands.IsHostCapture(args)) &&
                args.Has("--connection-type")) throw new ArgumentException("Use either --rsd or --connection-type.");
            var parts = endpoint.Split(',');
            if (parts.Length != 2) throw new ArgumentException("Expected --rsd HOST PORT.");
            await using var rsd = await RemoteServiceDiscoveryClient.ConnectAsync(parts[0], ushort.Parse(parts[1]), token);
            CheckIdentity(args.Value("--udid"), rsd.UniqueDeviceId);
            await RemoteAsync(args, rsd, token);
            return 0;
        }
        if (command == "remote start-tunnel")
        {
            string connection = (args.Value("--connection-type") ?? "usb").ToLowerInvariant();
            if (connection is "wifi" or "wi-fi")
            {
                await WirelessTunnel.RunAsync(args, token);
                return 0;
            }
            QuicPacketStream.ParseProtocol(args, out bool quic);
            if (connection == "usb" && quic)
            {
                var selected = WirelessTunnel.SelectUsb(await new BonjourClient().FindRsdDevicesAsync(token: token), args.Value("--udid"));
                await using var rsd = await RemoteServiceDiscoveryClient.ConnectAsync(selected.Address, selected.Port, token);
                if (!string.Equals(selected.UniqueDeviceID, rsd.UniqueDeviceId, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("RSD device changed during discovery.");
                await WirelessTunnel.RunUsbAsync(args, rsd, token);
                return 0;
            }
            if (connection is not ("usb" or "network") || quic)
                throw new NotSupportedException("Select usb, network (usbmux) or wifi (RemotePairing). The Lockdown proxy requires TCP.");
            var source = connection == "usb" ? UsbmuxdConnectionType.Usb : UsbmuxdConnectionType.Network;
            var usb = DeviceSelection.ForDataChange(args, (await mux.ListDevicesAsync(token))
                .Where(d => d.ConnectionType == source).ToArray());
            await using var transport = await LockdownClient.ConnectAsync(mux, usb, cancellationToken: token);
            await ExternalTunnel.RunAsync(transport, args.Has("--script-mode"), token);
            return 0;
        }
        if (command == "usbmux forward") { await ForwardCommand.RunAsync(args, mux, token); return 0; }
        if (command == "developer core-device display serve-web" || DisplayCommands.IsHostCapture(args))
        {
            await ServeDisplayAsync(args, mux, token);
            return 0;
        }
        UsbmuxdDeviceInfo device;
        try
        {
            device = args.Reconnecting || DeviceSelection.RequiresUniqueTarget(args)
                ? DeviceSelection.ForDataChange(args, await mux.ListDevicesAsync(token))
                : await mux.SelectDeviceAsync(args.Value("--udid"), cancellationToken: token) ?? throw new IOException("No matching device.");
        }
        catch (Exception e) when (e is IOException or System.Net.Sockets.SocketException or UsbmuxdException &&
            CanDiscoverRemote(args))
        {
            // No command has been issued. Keep the requested UDID on all fallback routes.
            await RunWithoutMuxAsync(args, token);
            return 0;
        }
        args.Pin(device.SerialNumber);
        if (command.StartsWith("developer wda ") || command == "developer dvt xcuitest") { await WdaCommands.RunAsync(args, mux, device, token); return 0; }
        if (command == "lockdown save-pair-record")
        {
            byte[] bytes = await mux.ReadPairRecordDataAsync(device.SerialNumber, token) ?? throw new IOException("No pair record found.");
            await PairRecord.WriteFileAsync(args[0], bytes, token);
            return 0;
        }
        if (command == "diagnostics restart" && (args.Has("--reconnect") || args.Has("--timeout")))
        {
            int timeout = args.Number("--timeout", 180);
            if (!args.Has("--reconnect") || timeout is < 1 or > 3600)
                throw new ArgumentException("Use --reconnect with a timeout of 1 to 3600 seconds.");
            await using (var restart = await LockdownClient.ConnectAsync(mux, device, cancellationToken: token))
            {
                CheckIdentity(device.SerialNumber, await restart.GetStringValueAsync("UniqueDeviceID", cancellationToken: token));
                await ServiceCommands.DiagnosticsAsync(args, restart, token);
            }
            // The phone defers reboot until the requesting connections are closed.
            var online = await mux.WaitForReconnectAsync(device, TimeSpan.FromSeconds(timeout), token);
            Json(new { reconnected = true, online.DeviceId, online.ConnectionType });
            return 0;
        }
        await using var lockdown = command.StartsWith("backup2 ", StringComparison.Ordinal)
            ? await DeviceSelection.ConnectBackupTargetAsync(mux, device, token)
            : await LockdownClient.ConnectAsync(mux, device, handshake: command is not ("lockdown pair" or "lockdown unpair" or "lockdown pair-supervised"), cancellationToken: token);
        if (DeviceSelection.RequiresUniqueTarget(args) && lockdown.SessionId != null &&
            !command.StartsWith("backup2 ", StringComparison.Ordinal))
            CheckIdentity(device.SerialNumber, await lockdown.GetStringValueAsync("UniqueDeviceID", cancellationToken: token));
        return await DispatchLockdownAsync(args, lockdown, mux, token);
    }

    private static async Task<int> DispatchLockdownAsync(Arguments args, LockdownClient lockdown, UsbmuxdClient mux, CancellationToken token)
    {
        string command = args.Command;
        var device = lockdown.Device;
        switch (command)
        {
            case "lockdown pair":
                int seconds = args.Number("--timeout", 120);
                if (seconds <= 0) throw new ArgumentOutOfRangeException("--timeout");
                await lockdown.PairAsync(TimeSpan.FromSeconds(seconds), cancellationToken: token);
                break;
            case "lockdown info": DeviceCommands.Print(await lockdown.GetAllValuesAsync(cancellationToken: token)); break;
            case "lockdown get":
                DeviceCommands.Print(await lockdown.GetValueAsync(args.Value("--domain") ?? args.Optional,
                    args.Value("--key") ?? args.Positionals.ElementAtOrDefault(1), token));
                break;
            case "afc pull" or "afc push" or "afc rm" or "afc ls" or "apps pull" or "apps push" or "apps rm":
                await FileCommands.TransferAsync(args, lockdown, token); break;
            case "apps list" or "apps query" or "apps install" or "apps uninstall":
                await FileCommands.AppsAsync(args, lockdown, token); break;
            case "crash clear" or "crash parse" or "crash parse-latest" or "crash pull" or "crash ls" or "crash flush":
                await FileCommands.CrashAsync(args, lockdown, token); break;
            case "notification post" or "notification observe" or "notification observe-all" when !args.Has("--remotexpc"):
                await ServiceCommands.NotifyAsync(args, lockdown, token); break;
            case var _ when command.StartsWith("syslog ") || command.StartsWith("processes "):
                await ServiceCommands.TraceAsync(args, lockdown, token); break;
            case var _ when command.StartsWith("provision "):
                await ServiceCommands.ProvisionAsync(args, lockdown, token); break;
            case var _ when command.StartsWith("diagnostics ") && command != "diagnostics battery monitor":
                await ServiceCommands.DiagnosticsAsync(args, lockdown, token); break;
            case var _ when command.StartsWith("springboard ") && command != "springboard shell":
                await ServiceCommands.SpringBoardAsync(args, lockdown, token); break;
            case var _ when command.StartsWith("mobilesync "):
                await MobileSyncCommands.RunAsync(args, new MobileSyncClient(lockdown), token); break;
            case "activation state": Console.WriteLine(await lockdown.GetActivationStateAsync(token)); break;
            case "activation activate": await lockdown.ActivateAsync(!args.Has("--now"), PromptForActivationAsync, token); break;
            case "activation deactivate": await lockdown.DeactivateAsync(token); break;
            case "activation itunes": await lockdown.SetValueAsync(true, "iTunesHasConnected", cancellationToken: token); break;
            case "amfi trust-app-signer":
                await using (var service = await lockdown.ConnectToServiceAsync(DeveloperSettings.ServiceName, cancellationToken: token))
                    Json(await DeveloperSettings.TrustAppSignerAsync(service, args[0], token));
                break;
            case "amfi developer-mode-status": Json(await lockdown.GetDeveloperModeStatusAsync(token)); break;
            case "amfi enable-developer-mode":
                int reconnect = args.Number("--reconnect-timeout", 180);
                if (reconnect is <= 0 or > 86400) throw new ArgumentOutOfRangeException("--reconnect-timeout");
                if (await lockdown.GetDeveloperModeStatusAsync(token)) { Console.Error.WriteLine("Developer Mode is already enabled."); break; }
                await using (var stream = await lockdown.ConnectToServiceAsync(DeveloperSettings.ServiceName, cancellationToken: token))
                    await DeveloperSettings.RequestDeveloperModeAsync(stream, token);
                Console.Error.WriteLine("When the device restarts, unlock it and confirm Developer Mode on its screen.");
                if (args.Toggle("--enable-post-restart", false))
                    await DeveloperSettings.CompleteAfterRestartAsync(mux, device, TimeSpan.FromSeconds(reconnect), token);
                break;
            case var _ when command.StartsWith("idam "):
                await using (var stream = await lockdown.ConnectToServiceAsync(DeviceServiceOperations.IdamService, cancellationToken: token))
                    await DeviceCommands.IdamAsync(args, stream, token);
                break;
            case "companion list": DeviceCommands.Print(await DeviceServiceOperations.ListCompanionsAsync(lockdown, token)); break;
            case "power-assertion":
                await DeviceServiceOperations.HoldPowerAssertionAsync(lockdown, args[0], args[1], TimeSpan.FromSeconds(int.Parse(args[2])),
                    args.Positionals.ElementAtOrDefault(3), token); break;
            case "lockdown set":
                DeviceCommands.Print(await lockdown.SetPropertyAsync(PlistLiteral.Parse(args[0]), args.Positionals.ElementAtOrDefault(1), args.Positionals.ElementAtOrDefault(2), token));
                break;
            case "lockdown pair-supervised":
                using (var identity = X509Certificate2.CreateFromPemFile(args[0]))
                    await lockdown.PairSupervisedAsync(identity, token);
                break;
            case "lockdown remotepairing":
                if (args.Has("--remote-unlock") && !args.Has("--pair")) throw new ArgumentException("--remote-unlock requires --pair.");
                if (args.Has("--pair")) await RemotePinCommands.PairUsbAsync(lockdown, args.Has("--remote-unlock"), token);
                var handshake = await RemotePairingHandshake.ReadAsync(lockdown, token);
                if (!args.Has("--raw") && handshake["peerDeviceInfo"] is System.Text.Json.Nodes.JsonObject peer &&
                    peer["deviceKVSData"] is System.Text.Json.Nodes.JsonValue field && field.TryGetValue<string>(out var encoded))
                {
                    try
                    {
                        var kvs = iMobileDevice.Managed.Plist.PlistSerializer.Parse(Convert.FromBase64String(encoded));
                        peer["deviceKVSData"] = DeviceCommands.ToJson(kvs);
                    }
                    catch (Exception e) when (e is FormatException or IOException or System.Xml.XmlException or InvalidCastException or
                        ArgumentException or NotSupportedException or OverflowException) { Console.Error.WriteLine("Could not decode deviceKVSData."); }
                }
                Json(handshake);
                break;
            case "lockdown heartbeat": await DeviceServiceOperations.RunHeartbeatAsync(lockdown, token); break;
            case "lockdown auto-answer": await lockdown.SetAutoAnswerAsync(DeviceCommands.OnOff(args[0]), token); break;
            case "lockdown recovery": DeviceCommands.Print(await lockdown.EnterRecoveryAsync(token)); break;
            case "lockdown remove": DeviceCommands.Print(await lockdown.RemovePropertyAsync(args[0], args[1], token)); break;
            case "restore preflight-requests":
                var hardware = await lockdown.GetStringValueAsync("HardwareModel", cancellationToken: token) ?? throw new IOException("Missing device hardware model.");
                await using (var tunnel = new UserspaceTcpTunnel(await CoreDeviceProxyClient.ConnectAsync(lockdown, token)))
                await using (var rsd = await RemoteServiceDiscoveryClient.ConnectAsync(tunnel, token))
                    await FirmwarePreflightAsync(args, rsd, hardware, token);
                break;
            case "restore preflight": DeviceCommands.Print((await lockdown.GetRestorePreflightAsync(token)).ToDictionary(k => k.Key, k => DeviceCommands.Value(k.Value))); break;
            case "backup2 cloud": await new MobileBackupClient(lockdown).SetCloudBackupAsync(DeviceCommands.OnOff(args[0]), token); break;
            case "backup2 erase-device": await new MobileBackupClient(lockdown).EraseDeviceAsync(args[0], token); break;
            case var _ when command.StartsWith("developer simulate-location "):
                await using (var location = new LocationSimulation(lockdown)) await DeviceCommands.LocationAsync(args, location, false, token);
                break;
            case var _ when command.StartsWith("developer accessibility "):
                await using (var audit = await AccessibilityAuditClient.ConnectAsync(lockdown, token)) await AccessibilityCommands.RunAsync(args, audit, token);
                break;
            case "developer screenshot": await File.WriteAllBytesAsync(args[0], await DeviceServiceOperations.TakeScreenshotAsync(lockdown, token), token); break;
            case var _ when command.StartsWith("developer arbitration "):
                await DeviceCommands.ArbitrationAsync(args, await lockdown.ConnectToServiceAsync(DeviceArbitrationClient.ServiceName, cancellationToken: token), token); break;
            case var _ when command.StartsWith("mounter "):
                await DeviceCommands.MounterAsync(args, new MobileImageMounterClient(lockdown), token); break;
            case "crash sysdiagnose":
                Console.Error.WriteLine("Briefly press Power, Volume Up and Volume Down together on the device.");
                await using (var reports = await CrashReportsClient.ConnectAsync(lockdown, cancellationToken: token))
                    await reports.PullNewSysdiagnoseAsync(lockdown, args[0], args.Has("--erase"),
                        args.Value("--timeout") is { } timeout ? TimeSpan.FromSeconds(double.Parse(timeout, CultureInfo.InvariantCulture)) : null, token);
                break;
            case "crash watch":
                string format = args.Value("--format") ?? "text";
                if (format is not ("json" or "text")) throw new ArgumentException("Expected json or text.");
                await using (var reports = await CrashReportsClient.ConnectAsync(lockdown, cancellationToken: token))
                    await foreach (var report in reports.WatchReportsAsync(lockdown, args.Optional, token))
                    {
                        if (format == "json" && args.Has("--raw")) Json(new { content = report.RawText });
                        else if (format == "json") Json(new { name = report.AppName, bug_type = int.TryParse(report.BugType, out var bug) ? (int?)bug : null, timestamp = report.Timestamp, incident_id = report.IncidentId, bug_type_str = report.BugType });
                        else Console.WriteLine(args.Has("--raw") ? report.RawText : $"{report.Timestamp} {report.AppName} ({report.BugType}): {report.TerminationReason ?? report.ExceptionType}");
                    }
                break;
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
            case "pcap": case "btlogger":
                await using (var capture = await lockdown.ConnectToServiceAsync(command == "btlogger" ? DeviceTrafficCapture.BluetoothService :
                    DeviceTrafficCapture.NetworkService, cancellationToken: token))
                    await TrafficCommands.RunAsync(args, capture, await lockdown.GetStringValueAsync("ProductVersion", cancellationToken: token),
                        command == "btlogger" && args.Value("--format") == "pcapng"
                        ? DeviceOffset(await lockdown.GetValueAsync(key: "TimeZoneOffsetFromUTC", cancellationToken: token)) : 0, token);
                break;
            case "webinspector cdp": case "webinspector launch": case "webinspector opened-tabs":
            case "webinspector shell": case "webinspector js-shell":
                await RunWebInspectorAsync(args, (name, ct) => lockdown.ConnectToServiceAsync(name, cancellationToken: ct), token);
                break;
            case var _ when command.StartsWith("developer fetch-symbols "):
                var symbolOs = await lockdown.GetStringValueAsync("ProductVersion", cancellationToken: token);
                if (Version.Parse(symbolOs ?? "1.0").Major >= 17)
                {
                    await RunViaProxyAsync(args, lockdown, token);
                }
                else
                {
                    await using var symbols = await DeviceSymbolFiles.OpenAsync(lockdown, token);
                    await SymbolFilesAsync(args, symbols, await lockdown.GetStringValueAsync("ProductType", cancellationToken: token),
                        symbolOs, await lockdown.GetStringValueAsync("BuildVersion", cancellationToken: token), token);
                }
                break;
            case "developer debugserver start-server" or "developer debugserver lldb":
                await DebugCommands.RunAsync(args, lockdown, token); break;
            case "developer debugserver applist":
                await using (var stream = await lockdown.ConnectToServiceAsync(DeveloperAppList.ServiceName, cancellationToken: token))
                    DeviceCommands.Print(await DeveloperAppList.ReadAsync(stream, token));
                break;
            case "amfi reveal-developer-mode":
                await using (var stream = await lockdown.ConnectToServiceAsync(DeveloperSettings.ServiceName, cancellationToken: token))
                    await DeveloperSettings.RevealDeveloperModeAsync(stream, token);
                break;
            case "springboard shell":
                await using (var board = await SpringBoardServicesClient.ConnectAsync(lockdown, token)) await ServiceShell.RunAsync(board, token);
                break;
            case "afc webdav": case "apps webdav": case "crash webdav":
                await WebDavCommand.RunAsync(args, name => lockdown.ConnectToServiceAsync(name, cancellationToken: token), device.SerialNumber, token); break;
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
            case var _ when command.StartsWith("remote ") || command.StartsWith("developer core-device ") || command.StartsWith("notification ") || command.StartsWith("cryptex ") || command == "apps install-record":
                await RunViaProxyAsync(args, lockdown, token);
                break;
            case "developer shell":
                await using (var instruments = await DvtClient.ConnectInstrumentsAsync(lockdown, args[0], token))
                    await ServiceShell.RunAsync(instruments, token);
                break;
            case var _ when command.StartsWith("developer "):
                if (args.CommonTransport && Version.TryParse(await lockdown.GetStringValueAsync("ProductVersion", cancellationToken: token), out var ios)
                    && ios.Major >= 17)
                {
                    await RunViaProxyAsync(args, lockdown, token);
                    break;
                }
                await using (var dvt = await DvtClient.ConnectAsync(lockdown, token)) await DvtAsync(args, dvt, token, lockdown);
                break;
            case var _ when command.StartsWith("backup2 "):
                await BackupCommands.RunAsync(args, new MobileBackupClient(lockdown), token); break;
            case var _ when command.StartsWith("profile "):
                await ProfileAsync(args, lockdown, token); break;
            default: throw new ArgumentException("Unknown command.");
        }
        return 0;
    }

    private static async Task ServeDisplayAsync(Arguments args, UsbmuxdClient mux, CancellationToken token)
    {
        // The previous screen capture may still be releasing its USB interface.
        // Pin the requested identity across discovery and handshake retries.
        var options = DisplayCommands.Options(args);
        string? requested = args.Value("--udid");
        if (options.Transport == MirrorTransport.WiFi && string.IsNullOrWhiteSpace(requested))
            throw new ArgumentException("Select a paired Wi-Fi phone with --udid.");
        if (requested == null)
        {
            var usb = (await mux.ListDevicesAsync(token)).Where(d => d.ConnectionType == UsbmuxdConnectionType.Usb).ToArray();
            if (usb.Length != 1) throw new IOException("Connect one USB phone or specify --udid.");
            requested = usb[0].SerialNumber;
        }
        string udid = requested;
        if (DisplayCommands.IsHostCapture(args))
        {
            await DisplayCommands.CaptureAsync(args, udid, null, token);
            return;
        }
        if (options.Transport == MirrorTransport.Usb && !args.Has("--source"))
        {
            await using var client = await ScreenCaptureSources.ConnectUsbAsync(udid, token);
            if (Version.TryParse(
                await client.GetStringValueAsync("ProductVersion", cancellationToken: token), out var os) && os.Major >= 27)
            {
                await RunViaProxyAsync(args, client, token);
                return;
            }
        }
        // AVFoundation does not need a long-lived Lockdown connection or a proxy.
        await DisplayCommands.RunAsync(args, null, token, udid);
    }

    private static async Task RunViaProxyAsync(Arguments args, LockdownClient lockdown, CancellationToken token)
    {
        await using var tunnel = await PreferredAsync(lockdown, token);
        await RemoteAsync(args, tunnel.Rsd, token, lockdown);
    }

    private static async Task RemoteAsync(Arguments args, RemoteServiceDiscoveryClient rsd, CancellationToken token,
        LockdownClient? local = null)
    {
        args.Pin(rsd.UniqueDeviceId);
        if (Arguments.RemoteLockdown.Contains(args.Command))
        {
            if (args.Has("--enable-post-restart") || args.Has("--reconnect"))
                throw new ArgumentException("Post-restart waiting requires the original usbmux transport.");
            await using var device = await LockdownClient.ConnectRemoteAsync(rsd, token);
            if (DeviceSelection.RequiresUniqueTarget(args))
            {
                DeviceSelection.ForDataChange(args, [device.Device]);
                string? id = await device.GetStringValueAsync("UniqueDeviceID", cancellationToken: token);
                if (!rsd.Services.ContainsKey("com.apple.mobile.lockdown.remote.trusted") ||
                    !string.Equals(UsbmuxdClient.NormalizeUdid(id), UsbmuxdClient.NormalizeUdid(rsd.UniqueDeviceId), StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Trusted remote Lockdown did not confirm the target.");
            }
            await DispatchLockdownAsync(args, device, new UsbmuxdClient(), token);
        }
        else if (args.Command is "lockdown get" or "lockdown info")
        {
            const string trusted = "com.apple.mobile.lockdown.remote.trusted";
            string service = rsd.Services.ContainsKey(trusted) ? trusted : "com.apple.mobile.lockdown.remote.untrusted";
            await using var stream = await rsd.OpenCheckedServiceAsync(service, token);
            var request = new PlistDictionary { ["Request"] = "GetValue", ["Label"] = "iMobileDevice.Managed" };
            if ((args.Value("--domain") ?? args.Optional) is { } domain) request["Domain"] = domain;
            if ((args.Value("--key") ?? args.Positionals.ElementAtOrDefault(1)) is { } key) request["Key"] = key;
            var response = await new PlistServiceWire(stream).ExchangeDictionaryAsync(request, token);
            if (response.GetString("Error") is { } error) throw new IOException(error);
            DeviceCommands.Print(response.TryGetValue("Value", out var value) ? value : null);
        }
        else if (args.Command == "remote start-tunnel")
        {
            await WirelessTunnel.RunUsbAsync(args, rsd, token);
        }
        else if (args.Command.StartsWith("developer wda ") || args.Command == "developer dvt xcuitest")
        {
            var mux = new UsbmuxdClient();
            var id = rsd.UniqueDeviceId ?? throw new InvalidDataException("RSD did not identify the device.");
            var device = await mux.SelectDeviceAsync(id, cancellationToken: token) ?? throw new IOException("No matching WDA device on usbmux.");
            await WdaCommands.RunAsync(args, mux, device, token, rsd);
        }
        else if (args.Command == "restore restart")
        {
            if (args.Has("--ecid") || args.Has("--vdm") || args.Values("--rsd").Length + args.Values("--tunnel").Length != 1 || args.Values("--udid").Length != 1)
                throw new ArgumentException("Remote restart requires one --rsd and a matching --udid, without --vdm or --ecid.");
            await using var service = await RemoteRestoreService.ConnectAsync(rsd, token);
            await service.RebootAsync(token);
        }
        else if (args.Command == "restore preflight-requests")
        {
            string? model = rsd.PeerProperties.GetValueOrDefault("HardwareModel") as string;
            if (model == null)
            {
                string id = rsd.UniqueDeviceId ?? throw new IOException("RSD did not identify the device.");
                await using var lockdown = await LockdownClient.ConnectByUdidAsync(id, cancellationToken: token);
                model = await lockdown.GetStringValueAsync("HardwareModel", cancellationToken: token);
            }
            await FirmwarePreflightAsync(args, rsd, model ?? throw new IOException("Missing device hardware model."), token);
        }
        else if (args.Command == "amfi reveal-developer-mode")
        {
            await using var stream = await rsd.OpenCheckedServiceAsync(DeveloperSettings.ServiceName, token);
            await DeveloperSettings.RevealDeveloperModeAsync(stream, token);
        }
        else if (args.Command.StartsWith("developer fetch-symbols "))
        {
            await using var symbols = await DeviceSymbolFiles.OpenAsync(rsd, token);
            await SymbolFilesAsync(args, symbols, rsd.ProductType, rsd.OsVersion, rsd.PeerProperties.GetValueOrDefault("BuildVersion") as string, token);
        }
        else if (args.Command is "pcap" or "btlogger")
        {
            var name = args.Command == "pcap" ? DeviceTrafficCapture.NetworkService + ".shim.remote" : DeviceTrafficCapture.BluetoothService;
            await using var capture = await rsd.OpenCheckedServiceAsync(name, token);
            await TrafficCommands.RunAsync(args, capture, rsd.OsVersion,
                Convert.ToInt64(rsd.PeerProperties.GetValueOrDefault("TimeZoneOffsetFromUTC"), CultureInfo.InvariantCulture), token);
        }
        else if (args.Command == "remote auxiliary-metadata") DeviceCommands.Print(rsd.AuxiliaryMetadata);
        else if (args.Command is "webinspector cdp" or "webinspector opened-tabs" or "webinspector launch" or "webinspector shell" or "webinspector js-shell")
            await RunWebInspectorAsync(args, (name, ct) => rsd.OpenCheckedServiceAsync(name + ".shim.remote", ct), token);
        else if (args.Command is "developer debugserver start-server" or "developer debugserver lldb")
            await DebugCommands.RemoteAsync(args, rsd, null, token);
        else if (args.Command == "developer debugserver applist")
        {
            await using var stream = await rsd.OpenCheckedServiceAsync(DeveloperAppList.ServiceName, token);
            DeviceCommands.Print(await DeveloperAppList.ReadAsync(stream, token));
        }
        else if (args.Command == "remote rsd-info") Json(rsd.Handshake);
        else if (args.Command.EndsWith(" webdav", StringComparison.Ordinal))
            await WebDavCommand.RunAsync(args, name => rsd.OpenCheckedServiceAsync(name + ".shim.remote", token), rsd.UniqueDeviceId, token);
        else if (args.Command.StartsWith("mobilesync ")) await MobileSyncCommands.RunAsync(args, new MobileSyncClient(rsd), token);
        else if (args.Command.StartsWith("developer core-device ")) await DeviceCommands.CoreAsync(args, rsd, token);
        else if (args.Command.StartsWith("cryptex ")) await DeviceCommands.CryptexAsync(args, new CryptexClient(rsd), token);
        else if (args.Command.StartsWith("idam "))
        {
            await using var stream = await rsd.OpenCheckedServiceAsync(DeviceServiceOperations.IdamService + ".shim.remote", token);
            await DeviceCommands.IdamAsync(args, stream, token);
        }
        else if (args.Command.StartsWith("mounter ")) await DeviceCommands.MounterAsync(args, new MobileImageMounterClient(rsd), token);
        else if (args.Command.StartsWith("developer arbitration "))
            await DeviceCommands.ArbitrationAsync(args, await rsd.ConnectToServiceAsync(DeviceArbitrationClient.ServiceName, token), token);
        else if (args.Command.StartsWith("developer accessibility "))
        {
            await using var audit = await AccessibilityAuditClient.ConnectAsync(rsd, token);
            await AccessibilityCommands.RunAsync(args, audit, token);
        }
        else if (args.Command == "developer screenshot")
            await File.WriteAllBytesAsync(args[0], await DeviceServiceOperations.TakeScreenshotAsync(rsd, token), token);
        else if (args.Command == "apps install-record")
        {
            var record = await RemoteDeviceServices.GetInstallRecordAsync(rsd, args[0], token);
            DeviceCommands.Print(new { db_uuid = record.DatabaseUuid, db_sequence = record.DatabaseSequence, install_path = record.InstallPath, persistent_identifier = record.PersistentIdentifier });
        }
        else if (args.Command is "notification post" or "notification observe" or "notification observe-all")
        {
            var names = await ServiceCommands.NotificationNamesAsync(args, token);
            if (args.Command == "notification post") await RemoteDeviceServices.PostNotificationsAsync(rsd, names, args.Has("--insecure"), token);
            else await foreach (var item in RemoteDeviceServices.ObserveNotificationsAsync(rsd, names, args.Has("--insecure"), token)) Json(item.Message);
        }
        else if (args.Command == "notification get-state") DeviceCommands.Print(await RemoteDeviceServices.GetNotificationStatesAsync(rsd, args.Positionals, token));
        else if (args.Command == "notification set-state")
            await RemoteDeviceServices.HoldNotificationStateAsync(rsd, args[0], decimal.Parse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture), !args.Has("--no-post"), token);
        else if (args.Command == "remote service")
        {
            var stream = await rsd.ConnectToServiceAsync(args[0], token);
            await using var xpc = await RemoteXpcConnection.ConnectAsync(stream, token);
            await ServiceShell.RunAsync(xpc, token);
        }
        else
        {
            await using var dvt = args.Command == "developer shell"
                ? await DvtClient.ConnectServiceAsync(rsd, args[0], token)
                : await DvtClient.ConnectAsync(rsd, token);
            await DvtAsync(args, dvt, token, local);
        }
    }

    private static async Task FirmwarePreflightAsync(Arguments args, RemoteServiceDiscoveryClient rsd, string hardware, CancellationToken token)
    {
        var updaters = args.Values("--updater");
        using var firmware = await FirmwareSource.OpenAsync(args, rsd.ProductType, token);
        DeviceCommands.Print(await FirmwarePreflight.CollectAsync(rsd, hardware, firmware.Path, updaters.Length == 0 ? null : updaters, token));
    }

    private static Task RunWebInspectorAsync(Arguments args, Func<string, CancellationToken, Task<Stream>> open, CancellationToken token)
    {
        Task<Stream> Connect(CancellationToken ct) => open(WebInspectorPages.ServiceName, ct);
        return WebInspectorPages.RunWithDiagnosticsAsync(ct => open(NotificationProxyClient.ServiceName, ct), async () =>
        {
            if (args.Command == "webinspector cdp")
            {
                await SafariCdpDiscovery.RunAsync(Connect, args.Value("--host") ?? "127.0.0.1", args.Number("--port", 9222), token, Console.Error.WriteLine);
                return;
            }
            await using var stream = await Connect(token);
            await WebInspectorAsync(args, stream, Connect, token);
        }, token);
    }

    private static async Task WebInspectorAsync(Arguments args, Stream stream, Func<CancellationToken,Task<Stream>> connect, CancellationToken token)
    {
        var window = TimeSpan.FromSeconds(double.Parse(args.Value("--timeout") ?? (args.Command == "webinspector js-shell" ? "10" : "3"), CultureInfo.InvariantCulture));
        if (args.Command == "webinspector js-shell")
        {
            if (!args.Has("--automation"))
            {
                var pages = await WebInspectorPages.ReadAsync(stream, window, token);
                var page = InspectorCommands.Select(pages, args.Optional, args.Value("--bundle-id"), args.Value("--page"));
                await using var transport = await connect(token);
                await using var inspector = await WebInspectorSession.AttachAsync(transport, page, window, token);
                await InspectorCommands.RunAsync(inspector, token);
                return;
            }
            await WebInspectorPages.RunSafariSessionAsync(stream, window, async (browser, ct) =>
            {
                if (args.Positionals.Count != 0) await browser.NavigateAsync(new Uri(args[0], UriKind.Absolute), ct);
                while (true)
                {
                    if (!Console.IsInputRedirected) Console.Error.Write("js> ");
                    var expression = await Console.In.ReadLineAsync(ct);
                    if (expression is null or ".exit") return;
                    if (string.IsNullOrWhiteSpace(expression)) continue;
                    try { Console.WriteLine((await browser.EvaluateExpressionAsync(expression, ct))?.ToJsonString() ?? "null"); }
                    catch (SafariCommandException ex) { Console.Error.WriteLine(ex.Message); }
                }
            }, token);
            return;
        }
        if (args.Command == "webinspector shell")
        {
            Console.Error.WriteLine("Safari automation supports NavigateAsync, WindowsAsync, FindElementAsync, FindElementsAsync, PerformActionsAsync, SendKeysAsync, ExecuteAsync, ScreenshotAsync and CommandAsync.");
            await WebInspectorPages.RunSafariSessionAsync(stream, window, ServiceShell.RunAsync, token);
            return;
        }
        if (args.Command == "webinspector launch")
        {
            await WebInspectorPages.OpenSafariUrlAsync(stream, new Uri(args[0], UriKind.Absolute), window, async ct =>
            {
                Console.Error.WriteLine($"Safari is showing {args[0]}. Press {(OperatingSystem.IsWindows() ? "Enter" : "Ctrl+C")} to close.");
                if (OperatingSystem.IsWindows()) await Console.In.ReadLineAsync().WaitAsync(ct);
                else await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }, token);
            return;
        }
        foreach (var page in await WebInspectorPages.ReadAsync(stream, window, token))
            Console.WriteLine($"<{page.Application}({page.ApplicationId.Split(':').Last()}) TYPE:{page.Type} URL:{page.Url}>");
    }

    private static async Task SymbolFilesAsync(Arguments args, DeviceSymbolFiles symbols, string? type, string? version,
        string? build, CancellationToken token)
    {
        if (args.Command.EndsWith(" list")) { Json(symbols.Files.Select(f => f.Path)); return; }
        string? folder = args.Optional, marker = null;
        if (args.Has("--extract") && args.Has("--cache-only")) throw new ArgumentException("Choose --extract or --cache-only.");
        bool extract = args.Has("--extract") || folder == null && OperatingSystem.IsMacOS() && !args.Has("--cache-only");
        if (folder == null)
        {
            var support = DeviceSupport.DefaultPath(type, version, build);
            folder = Path.Combine(support, "Symbols");
            if (!args.Has("--force") && File.Exists(Path.Combine(support, ".finalized")) &&
                Directory.Exists(Path.Combine(folder, "System", "Library", "Frameworks"))) return;
            marker = Path.Combine(support, ".finalized");
            Console.Error.WriteLine($"Saving shared caches to {folder}.");
        }
        folder = Path.GetFullPath(folder);
        if (marker != null && extract) File.Delete(marker);
        await symbols.DownloadAsync(folder, args.Has("--force"), token);
        if (!extract) return;
        var paths = symbols.Files.Select(f => iMobileDevice.Managed.Backup.BackupStorage.Resolve(folder, f.Path.TrimStart('/')));
        await DeviceSupport.ExtractAsync(folder, paths, token);
        if (marker != null) await File.WriteAllTextAsync(marker, "", token);
    }

    internal static long DeviceOffset(PlistNode? value)
    {
        double seconds = value switch
        {
            PlistInteger integer => integer.Int64Value, PlistReal real => real.Value, null => 0,
            _ => throw new InvalidDataException("Unexpected time zone offset.")
        };
        if (seconds is < -50400 or > 50400 || seconds % 60 != 0) throw new InvalidDataException("Invalid time zone offset.");
        return (long)seconds;
    }

    internal static int TraceFilter(string value)
    {
        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) return Convert.ToInt32(value[2..], 16);
        if (value.StartsWith("0o", StringComparison.OrdinalIgnoreCase)) return Convert.ToInt32(value[2..], 8);
        if (value.StartsWith("0b", StringComparison.OrdinalIgnoreCase)) return Convert.ToInt32(value[2..], 2);
        return int.Parse(value, CultureInfo.InvariantCulture);
    }

    private static async Task DvtAsync(Arguments args, DvtClient dvt, CancellationToken token, LockdownClient? lockdown = null)
    {
        async Task<KernelTraceClock?> TraceClock()
        {
            if (lockdown == null)
            {
                var before = DateTimeOffset.Now;
                var measured = await dvt.ReadTraceClockAsync(before, token);
                return measured with { WallTime = before + (DateTimeOffset.Now - before) / 2 };
            }
            long offset = DeviceOffset(await lockdown.GetValueAsync(key: "TimeZoneOffsetFromUTC", cancellationToken: token));
            var date = await lockdown.GetDateAsync(token);
            return date.ToUnixTimeSeconds() == 0 ? null : await dvt.ReadTraceClockAsync(date.ToOffset(TimeSpan.FromSeconds(offset)), token);
        }
        if (args.Command.EndsWith(" shell")) await ServiceShell.RunAsync(dvt, token);
        else if (args.Command.EndsWith(" screenshot")) await File.WriteAllBytesAsync(args[0], await dvt.TakeScreenshotAsync(token), token);
        else switch (args.Command)
        {
            case var _ when args.Command.StartsWith("developer dvt simulate-location "):
                await using (var location = await LocationSimulation.OpenAsync(dvt, token)) await DeviceCommands.LocationAsync(args, location, true, token);
                break;
            case "developer dvt core-profile-session live": case "developer dvt core-profile-session save":
                var classes = args.Values("--class-filters").Select(TraceFilter).ToArray();
                var subclasses = args.Values("--subclass-filters").Select(TraceFilter).ToList();
                if (args.Has("--bsc")) subclasses.Add(0x40c);
                if (args.Command.EndsWith(" live"))
                {
                    int count = args.Number("--count", -1);
                    if (count < 0 && args.Has("--count")) throw new ArgumentOutOfRangeException("--count");
                    if (count == 0) break;
                    var clock = args.Toggle("--timestamp", true) ? await TraceClock() : null;
                    var traceNames = KdebugEvents.TraceNames();
                    foreach (var (code, label) in await dvt.GetTraceCodesAsync(token)) traceNames[code] = label;
                    ulong? tid = args.Value("--tid") is string id ? ulong.Parse(id, CultureInfo.InvariantCulture) : null;
                    await foreach (var e in dvt.WatchKernelEventsAsync(classes, subclasses, tid, token))
                    {
                        if (args.Toggle("--timestamp", true)) Console.Write($"{TraceProfileCommands.TimeText(e.Timestamp, clock, e.WallTime)} ");
                        if (args.Toggle("--event-name", true)) Console.Write($"{(traceNames.TryGetValue(e.EventId, out var label) ? $"{label} (0x{e.EventId:x})" : $"0x{e.EventId:x}"),-58}");
                        if (args.Toggle("--func-qual", true)) Console.Write($"{(e.Qualifier switch { 1 => "DBG_FUNC_START", 2 => "DBG_FUNC_END", 3 => "DBG_FUNC_ALL", _ => "DBG_FUNC_NONE" }),-15}");
                        if (args.Toggle("--show-tid", true)) Console.Write($"0x{e.Thread:x} ");
                        if (args.Toggle("--process-name", true)) Console.Write($"{(e.Pid.HasValue ? $"{e.Process}({e.Pid})" : $"Error: tid {e.Thread}"),-27}");
                        if (args.Toggle("--args", true)) Console.Write(Convert.ToHexString(e.Arguments).ToLowerInvariant());
                        Console.WriteLine();
                        if (count > 0 && --count == 0) break;
                    }
                    break;
                }
                await using (var trace = File.Create(args[0]))
                    await dvt.SaveKernelTraceAsync(trace, classes, subclasses, token);
                break;
            case "developer dvt core-profile-session callstacks-live": case "developer dvt core-profile-session parse-live":
                await TraceProfileCommands.RunAsync(args, dvt, await TraceClock(), token); break;
            case "developer dvt core-profile-session stackshot":
                await TraceProfileCommands.StackshotAsync(args, dvt, token); break;
            case "developer dvt har":
                Console.WriteLine("> Press Ctrl-C to abort");
                await dvt.EnableHttpArchiveLoggingAsync(token);
                break;
            case "developer dvt oslog":
                string outputFormat = (args.Value("--format") ?? "text").ToLowerInvariant();
                if (outputFormat is not ("text" or "json")) throw new ArgumentException("Expected text or json.");
                await foreach (var log in dvt.WatchActivityLogAsync(args.Value("--pid") is string pidValue ? int.Parse(pidValue, CultureInfo.InvariantCulture) : null, token))
                {
                    if (outputFormat == "json") Json(new { timestamp = log.Timestamp, pid = log.ProcessId, message_type = log.MessageType,
                        subsystem = log.Subsystem, category = log.Category, image_name = log.ImageName, message = log.Message,
                        format_string = log.FormatString, arguments = log.Arguments.Select(x => new { type = x.Type, value = x.Value }) });
                    else Console.WriteLine($"[{log.Timestamp:yyyy-MM-dd HH:mm:ss.ffffff}][{log.Subsystem}][{log.Category}][{log.ProcessId}][{log.ImageName}] <{log.MessageType}>: {log.Message}");
                }
                break;
            case "developer dvt launch":
                var words = LaunchArguments.Split(args[0]);
                var launchEnv = new Dictionary<string, string>();
                foreach (string assignment in args.Values("--env"))
                {
                    int separator = assignment.IndexOf('=');
                    if (separator < 1) throw new ArgumentException("Expected --env KEY=VALUE.");
                    launchEnv[assignment[..separator]] = assignment[(separator + 1)..];
                }
                await dvt.LaunchApplicationAsync(words[0], words.Skip(1), launchEnv, args.Toggle("--kill-existing", true),
                    args.Toggle("--suspended", false), pid => Console.WriteLine($"Process launched with pid {pid}"),
                    args.Toggle("--stream", false) ? (pid, line) => Console.Error.WriteLine($"PID:{pid} {line.Trim()}") : null, token);
                break;
            case "developer dvt signal":
                var name = args.Value("--signal-name");
                if ((args.Positionals.Count == 2) == (name != null)) throw new ArgumentException("Specify one signal number or --signal-name.");
                string[] signals = "HUP INT QUIT ILL TRAP ABRT EMT FPE KILL BUS SEGV SYS PIPE ALRM TERM URG STOP TSTP CONT CHLD TTIN TTOU IO XCPU XFSZ VTALRM PROF WINCH INFO USR1 USR2".Split(' ');
                name = name?.ToUpperInvariant();
                int sig = name == null ? int.Parse(args[1]) : Array.IndexOf(signals, name.StartsWith("SIG") ? name[3..] : name) + 1;
                await dvt.SignalProcessAsync(int.Parse(args[0]), sig, token); break;
            case "developer dvt memlimitoff": await dvt.RequestMemoryLimitWaiverAsync(int.Parse(args[0], CultureInfo.InvariantCulture), token); break;
            case "developer dvt kill": await dvt.SignalProcessAsync(int.Parse(args[0]), 9, token); break;
            case "developer dvt pkill":
                foreach (var expr in args.Positionals)
                    foreach (var proc in await dvt.ListProcessesAsync(token))
                        if ((args.Has("--bundle") ? proc.BundleIdentifier : proc.Name)?.Contains(expr, StringComparison.Ordinal) == true)
                        {
                            Console.Error.WriteLine($"Killing {proc.Name}({proc.ProcessId})");
                            await dvt.SignalProcessAsync(proc.ProcessId, 9, token);
                        }
                break;
            case "developer dvt dyld-metrics": Json(await dvt.ReadLoaderMetricsAsync(int.Parse(args[0]), args.Has("--at-main"), token)); break;
            case "developer dvt vm-regions": case "developer dvt memgraph": case "developer dvt allocations":
                await MemoryDiagnosticsCommands.RunAsync(args, dvt, token); break;
            case "developer dvt netstat":
                var format = (args.Value("--format") ?? "text").ToLowerInvariant();
                if (format is not ("text" or "json")) throw new ArgumentException("Expected text or json.");
                await foreach (var evt in dvt.WatchConnectionsAsync(token))
                    if (format == "json") Json(new { @event = "connection_detected",
                        local = new { address = evt.Local.Address, port = evt.Local.Port }, remote = new { address = evt.Remote.Address, port = evt.Remote.Port },
                        pid = evt.ProcessId, interface_index = evt.InterfaceIndex });
                    else Console.WriteLine($"Connection detected: {evt.Local.Address}:{evt.Local.Port} -> {evt.Remote.Address}:{evt.Remote.Port}");
                break;
            case "developer dvt ls":
                await foreach (string path in dvt.ListDirectoryAsync(args[0], args.Has("--recursive"), token)) Console.WriteLine(path);
                break;
            case "developer dvt condition list": DeviceCommands.Print(await dvt.ListConditionsAsync(token)); break;
            case "developer dvt condition set": await dvt.HoldConditionAsync(args[0], token); break;
            case "developer dvt condition clear": await dvt.ClearConditionAsync(token); break;
            case "developer dvt device-information": DeviceCommands.Print(await dvt.GetDeviceInformationAsync(token)); break;
            case "developer dvt graphics": await foreach (var sample in dvt.WatchGraphicsAsync(token)) DeviceCommands.Print(sample); break;
            case "developer dvt fps": await foreach (var fps in dvt.WatchFramesPerSecondAsync(token)) Json(new { fps, timestamp = DateTimeOffset.UtcNow }); break;
            case "developer dvt notifications": await foreach (var change in dvt.WatchNotificationsAsync(token)) DeviceCommands.Print(change); break;
            case "developer dvt energy": await foreach (var sample in dvt.WatchEnergyAsync(args.Positionals.Select(int.Parse), token)) DeviceCommands.Print(sample); break;
            case "developer dvt network-statistics":
                await foreach (var sample in dvt.WatchNetworkStatisticsAsync(args.Positionals.Select(int.Parse), args.Number("--interval", 1000), token)) DeviceCommands.Print(sample);
                break;
            case "developer dvt proclist": DeviceCommands.Print(await dvt.ListProcessesAsync(token)); break;
            case "developer dvt applist": DeviceCommands.Print(await dvt.ListApplicationsAsync(token)); break;
            case "developer dvt is-running-pid": Json(await dvt.IsProcessRunningAsync(int.Parse(args[0]), token)); break;
            case "developer dvt name-for-uid": Console.WriteLine(await dvt.GetUserNameAsync(int.Parse(args[0]), token)); break;
            case "developer dvt name-for-gid": Console.WriteLine(await dvt.GetGroupNameAsync(int.Parse(args[0]), token)); break;
            case "developer dvt process-id-for-bundle-id": Json(await dvt.GetApplicationProcessIdAsync(args[0], token) ?? 0); break;
            case "developer dvt trace-codes": Json((await dvt.GetTraceCodesAsync(token)).ToDictionary(k => $"0x{k.Key:x}", k => k.Value)); break;
            default: await Sysmon.RunAsync(args, dvt, token); break;
        }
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
            default: await ServiceCommands.ProfileAsync(args, mc, identity, token); break;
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
}
