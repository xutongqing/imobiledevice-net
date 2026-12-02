namespace iMobileDevice.Tools;

using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net.Sockets;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.Recovery;
using iMobileDevice.Managed.Services;
using iMobileDevice.Managed.Usbmuxd;

internal static class RecoveryCommands
{
    internal static async Task RunAsync(Arguments a, UsbmuxdClient mux, CancellationToken token)
    {
        ulong ecid = a.Value("--ecid") is { } id ? id.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? ulong.Parse(id.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture)
            : ulong.Parse(id, CultureInfo.InvariantCulture) : 0;
        bool firmware = a.Command is "restore ramdisk" or "restore update";
        string? backend = null;
        if (firmware)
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
                if (firmware)
                {
                    var values = await lockdown.GetAllValuesAsync(cancellationToken: token);
                    var chip = values.GetUInt64("UniqueChipID") ?? throw new InvalidDataException("Lockdown did not return an ECID.");
                    await lockdown.DisposeAsync();
                    await RunFirmwareAsync(a, backend!, chip, values.GetString("HardwareModel"), values.GetString("ProductType"), token);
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
        if (firmware)
        {
            if (udid != null || ecid == 0) throw new IOException("For a device already in Recovery/DFU, select it with --ecid.");
            RecoveryModel model;
            using (var target = await RecoveryDevice.WaitAsync(ecid, token)) model = target.ReadModel();
            await RunFirmwareAsync(a, backend!, ecid, model.HardwareModel, model.ProductType, token);
            return;
        }
        if (udid != null && ecid == 0) throw new IOException("No matching normal-mode device. Select a Recovery device by ECID.");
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
            Console.Error.WriteLine("Recovery session: Service.ReadModel(), Service.UsbMode, Service.IsDfuMode, Service.Reboot().");
            await ServiceShell.RunAsync(recovery, token);
        }
        if (a.Command is "restore exit" or "restore restart") recovery.Reboot(enableAutoBoot: a.Command == "restore exit");
    }
    private static async Task RunFirmwareAsync(Arguments args, string backend, ulong ecid, string? model, string? product, CancellationToken token)
    {
        if (ecid == 0 || string.IsNullOrWhiteSpace(model)) throw new InvalidDataException("The device did not identify its ECID and hardware model.");
        bool erase = args.Command == "restore update" && args.Has("--erase");
        using var firmware = await FirmwareSource.OpenAsync(args, product, token);
        using (var zip = ZipFile.OpenRead(firmware.Path))
            await FirmwareSigning.ReadBuildIdentityAsync(zip, model, erase ? "Erase" : "Update", null, token);

        // Pin the operation to the same hardware across USB re-enumeration. The stock backend verifies Apple signatures.
        var start = new ProcessStartInfo(backend) { UseShellExecute = false };
        start.ArgumentList.Add("--ecid");
        start.ArgumentList.Add($"0x{ecid:X}");
        if (args.Command == "restore ramdisk") start.ArgumentList.Add("--no-restore");
        else if (erase) start.ArgumentList.Add("--erase");
        start.ArgumentList.Add(firmware.Path);
        token.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new IOException("Could not start idevicerestore.");
        // The foreground backend owns progress, confirmations and Ctrl+C. Keep its IPSW until it exits.
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) throw new IOException($"idevicerestore exited with status {process.ExitCode}.");
    }

}
