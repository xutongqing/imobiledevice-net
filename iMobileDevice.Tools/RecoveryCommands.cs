namespace iMobileDevice.Tools;

using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.Recovery;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.Services;
using iMobileDevice.Managed.Usbmuxd;

internal static class RecoveryCommands
{
    internal static async Task RunAsync(Arguments a, UsbmuxdClient mux, CancellationToken token)
    {
        if (a.Values("--ecid").Length > 1 || a.Values("--udid").Length > 1)
            throw new ArgumentException("Specify only one device.");
        ulong ecid = a.Value("--ecid") is { } id ? id.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? ulong.Parse(id.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture)
            : ulong.Parse(id, CultureInfo.InvariantCulture) : 0;
        if (a.Has("--ecid") && ecid == 0) throw new ArgumentException("ECID must be nonzero.");
        if (a.Has("--vdm"))
        {
            if (a.Has("--udid")) throw new ArgumentException("Use only --ecid for --vdm.");
            await MacRecovery.RestartAsync(ecid, token);
            return;
        }
        bool ticket = a.Command == "restore tss";
        var peripherals = new List<PlistDictionary>();
        foreach (var path in a.Values("--peripheral-request"))
        {
            if (new FileInfo(path).Length is <= 0 or > 16 * 1024 * 1024)
                throw new InvalidDataException("Expected a peripheral request plist of at most 16 MiB.");
            peripherals.Add(PlistSerializer.Parse(await File.ReadAllBytesAsync(path, token)) as PlistDictionary
                ?? throw new InvalidDataException("Expected a peripheral request dictionary."));
        }
        bool firmware = a.Command is "restore ramdisk" or "restore update";
        string? backend = null;
        if (a.Has("--erase") && !a.Has("--dry-run") && ecid == 0 && !a.Has("--udid"))
            throw new ArgumentException("An erase restore requires an explicit --ecid or --udid.");
        if (a.Value("--hardware-model") is { } modelOverride)
        {
            if (!a.Has("--dry-run") || ecid == 0 || a.Has("--udid") || a.Has("--beta") ||
                a.Value("--ipsw") is not string path || !File.Exists(path))
                throw new ArgumentException("Offline preflight requires --dry-run, --ecid and a local --ipsw without --udid or --beta.");
            await RunFirmwareAsync(a, null, ecid, modelOverride, null, token);
            return;
        }
        if (firmware && !a.Has("--dry-run"))
        {
            string filename = OperatingSystem.IsWindows() ? "idevicerestore.exe" : "idevicerestore";
            backend = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
                .Where(Path.IsPathFullyQualified).Select(dir => Path.Combine(dir, filename)).FirstOrDefault(File.Exists)
                ?? throw new FileNotFoundException("The host needs idevicerestore on PATH to boot or restore Apple-signed firmware.");
        }
        string? udid = a.Value("--udid");
        if (a.Command is not ("restore exit" or "restore shell"))
        {
            IReadOnlyList<UsbmuxdDeviceInfo> devices;
            try { devices = await mux.ListDevicesByConnectionTypeAsync(UsbmuxdConnectionType.Usb, token); }
            catch (SocketException) { devices = []; }
            var matches = new List<UsbmuxdDeviceInfo>();
            foreach (var device in devices)
            {
                if (udid != null && !string.Equals(device.SerialNumber, udid, StringComparison.OrdinalIgnoreCase)) continue;
                string[] parts = device.SerialNumber.Split('-');
                if (ecid != 0 && parts.Length == 2 && parts[1].Length == 16 &&
                    ulong.TryParse(parts[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong serialEcid) && serialEcid != ecid) continue;
                try
                {
                    await using var probe = await LockdownClient.ConnectAsync(mux, device, handshake: false, cancellationToken: token);
                    if (await probe.QueryTypeAsync(token) != "com.apple.mobile.lockdown") continue;
                    if (ecid != 0 && (await probe.GetValueAsync(key: "UniqueChipID", cancellationToken: token))?.AsUInt64() != ecid) continue;
                    matches.Add(device);
                }
                catch (Exception ex) when (ex is IOException or SocketException or UsbmuxdException) { }
            }
            if (matches.Count > 1)
            {
                if (Console.IsInputRedirected) throw new ArgumentException("More than one device matched. Select one with --udid or --ecid.");
                for (int i = 0; i < matches.Count; i++) Console.Error.WriteLine($"{i + 1}. {matches[i].SerialNumber}");
                Console.Error.Write("Select a device: ");
                if (!int.TryParse(await Console.In.ReadLineAsync().WaitAsync(token), out int selected) || selected < 1 || selected > matches.Count)
                    throw new ArgumentException("Invalid device selection.");
                matches = [matches[selected - 1]];
            }
            if (matches.Count == 1)
            {
                await using var lockdown = await LockdownClient.ConnectAsync(mux, matches[0], cancellationToken: token);
                if (ticket)
                {
                    using var ipsw = await FirmwareSource.OpenAsync(a, a.Has("--ipsw") ? null :
                        await lockdown.GetStringValueAsync("ProductType", cancellationToken: token), token);
                    await TicketAsync(a, await FirmwareSigning.RequestApBatchAsync(lockdown, ipsw.Path, peripherals,
                        a.Value("--behavior") ?? "Update", a.Value("--variant"), token), token);
                }
                else if (firmware)
                {
                    var values = await lockdown.GetAllValuesAsync(cancellationToken: token);
                    var chip = values.GetUInt64("UniqueChipID") ?? throw new InvalidDataException("Lockdown did not return an ECID.");
                    if (ecid != 0 && ecid != chip) throw new InvalidDataException("The selected device changed.");
                    await lockdown.DisposeAsync();
                    await RunFirmwareAsync(a, backend, chip, values.GetString("HardwareModel"), values.GetString("ProductType"), token);
                }
                else if (a.Command == "restore enter-dfu")
                    await DfuGuide.RunAsync(mux, lockdown, matches[0].SerialNumber, ecid, a.Has("--manual"), token);
                else if (a.Command == "restore enter") await lockdown.EnterRecoveryAsync(token);
                else
                {
                    await using var service = await DiagnosticsRelayClient.ConnectAsync(lockdown, token);
                    await service.RestartAsync(cancellationToken: token);
                }
                return;
            }
        }
        if (udid != null) throw new IOException("No matching normal-mode device. Select a Recovery device by ECID.");
        if (OperatingSystem.IsMacOS())
        {
            var devices = await MacRecovery.ListAsync(token);
            if (ecid == 0 && devices.Length > 1) throw new IOException("More than one Recovery device. Select one by --ecid.");
            if (ecid == 0 && devices.Length == 1) ecid = devices[0].Ecid;
            if (a.Command == "restore enter-dfu" && devices.Any(d => d.Ecid == ecid && d.Product is 0x1881 or 0x1222 or 0x1227 or 0xf014)) return;
        }
        if (firmware || ticket)
        {
            if (ecid == 0 && !ticket) throw new IOException("Select the Recovery/DFU device with --ecid.");
            RecoveryModel model;
            RecoveryIdentity identity;
            using (var target = ecid == 0 ? RecoveryDevice.TryOpen() ?? throw new IOException("No connected device.") : await RecoveryDevice.WaitAsync(ecid, token))
            {
                model = target.ReadModel();
                identity = target.ReadIdentity();
                if (identity.Ecid == 0 || ecid != 0 && identity.Ecid != ecid) throw new InvalidDataException("Recovery ECID mismatch.");
            }
            if (ticket)
            {
                using var ipsw = await FirmwareSource.OpenAsync(a, model.ProductType, token);
                await TicketAsync(a, await FirmwareSigning.RequestApBatchAsync(model, identity, ipsw.Path, peripherals,
                    a.Value("--behavior") ?? "Update", a.Value("--variant"), token), token);
            }
            else await RunFirmwareAsync(a, backend, identity.Ecid, model.HardwareModel, model.ProductType, token);
            return;
        }
        if (a.Command == "restore enter-dfu")
        {
            using var initial = await RecoveryDevice.WaitAsync(ecid, token);
            if (initial.IsDfuMode) return;
            initial.Dispose();
            await DfuGuide.RunAsync(mux, null, null, ecid, true, token);
            return;
        }
        using var recovery = await RecoveryDevice.WaitAsync(ecid, token);
        if (a.Command == "restore shell")
        {
            if (a.Has("--iboot"))
            {
                if (!recovery.IsRecoveryMode) throw new IOException("The iBoot console requires Recovery mode.");
                while (true)
                {
                    if (!Console.IsInputRedirected) Console.Error.Write("iBoot> ");
                    var line = await Console.In.ReadLineAsync(token);
                    if (line is null or "exit" or "quit") return;
                    if (!string.IsNullOrWhiteSpace(line)) Console.WriteLine(recovery.ExecuteCommand(line));
                }
            }
            Console.Error.WriteLine("Recovery session: Service.ReadModel(), Service.ReadIdentity(), Service.ExecuteCommand(command), Service.Reboot().");
            await ServiceShell.RunAsync(recovery, token);
        }
        if (a.Command is "restore exit" or "restore restart") recovery.Reboot(enableAutoBoot: a.Command == "restore exit");
    }
    private static async Task TicketAsync(Arguments args, FirmwareTicketBatch batch, CancellationToken token)
    {
        if (args.Has("--peripheral-request") && !batch.UsedPeripheralRequests)
            Console.Error.WriteLine("The submitted request used only AP parameters. No peripheral request was included in the final attempt.");
        var ticket = batch.Response;
        if (args.Value("--out") is string path) await File.WriteAllBytesAsync(path, PlistSerializer.WriteXml(ticket), token);
        DeviceCommands.Print(ticket);
    }

    private static RestoreOperation Operation(Arguments args) => args.Command switch
    {
        "restore ramdisk" => RestoreOperation.BootRamdisk,
        "restore update" => args.Has("--erase") ? RestoreOperation.Erase : RestoreOperation.Update,
        _ => throw new ArgumentException(args.Command)
    };

    internal static ProcessStartInfo FirmwareCommand(Arguments args, string backend, ulong ecid, PlistDictionary identity, string firmware) =>
        FirmwareRestore.Command(backend, ecid, Operation(args), identity, args.Value("--variant"), firmware);

    private static async Task RunFirmwareAsync(Arguments args, string? backend, ulong ecid, string? model, string? product, CancellationToken token)
    {
        if (ecid == 0 || string.IsNullOrWhiteSpace(model)) throw new InvalidDataException("The device did not identify its ECID and hardware model.");
        using var firmware = await FirmwareSource.OpenAsync(args, product, token);
        using var restore = await FirmwareRestore.OpenAsync(firmware.Path, ecid, model, Operation(args), args.Value("--variant"), token);
        if (args.Has("--dry-run"))
        {
            Program.Json(new { restore.Ecid, restore.HardwareModel, Operation = restore.Operation.ToString(), restore.Variant, restore.ComponentSizes });
            return;
        }
        await restore.ExecuteAsync(backend!, token);
    }
}
