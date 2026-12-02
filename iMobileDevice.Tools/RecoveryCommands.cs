namespace iMobileDevice.Tools;

using System.Globalization;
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
                if (a.Command == "restore enter-dfu")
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
}
