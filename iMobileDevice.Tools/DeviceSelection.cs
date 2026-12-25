namespace iMobileDevice.Tools;

using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.Usbmuxd;

internal static class DeviceSelection
{
    internal static bool RequiresUniqueTarget(Arguments args) => args.Command.StartsWith("backup2 ", StringComparison.Ordinal) || args.Command is
        "amfi trust-app-signer" or "developer debugserver lldb" or "developer debugserver start-server" or
        "profile erase-device" or
        "profile clear-passcode" or "profile clear-restrictions-password" or "profile request-unlock-token" or
        "profile install" or "profile remove" or "profile set-wifi-power" or "profile store" or "profile download-cloud-configuration" or
        "profile set-wallpaper" or "provision clear" or "provision install" or "provision remove" or
        "afc rm" or "afc push" or "apps rm" or "apps push" or "apps uninstall" or "apps install" or "crash clear" or
        "diagnostics restart" or "diagnostics sleep" or "diagnostics shutdown" or "lockdown pair" ||
        (args.Command == "profile cloud-configuration" && args.Optional != null) ||
        (args.Command == "crash pull" && args.Has("--erase"));

    internal static UsbmuxdDeviceInfo ForDataChange(Arguments args, IReadOnlyList<UsbmuxdDeviceInfo> devices)
    {
        var ids = args.Values("--udid");
        if (ids.Length > 1) throw new ArgumentException("Specify exactly one target --udid.");
        string? requested = UsbmuxdClient.NormalizeUdid(ids.SingleOrDefault());
        if (args.Command.EndsWith(" erase-device", StringComparison.Ordinal) && (requested == null || !args.Has("--confirm-erase")))
            throw new ArgumentException("Erasing all device data requires --udid UDID and --confirm-erase.");
        var matches = UsbmuxdClient.MatchingDevices(devices, requested, null)
            .GroupBy(d => UsbmuxdClient.NormalizeUdid(d.SerialNumber), StringComparer.OrdinalIgnoreCase).ToArray();
        if (matches.Length == 0) throw new IOException("No matching target device.");
        if (matches.Length != 1) throw new ArgumentException("Multiple devices connected. Specify the target with --udid.");
        return matches[0].FirstOrDefault(d => d.ConnectionType == UsbmuxdConnectionType.Usb) ?? matches[0].Last();
    }

    internal static async Task<LockdownClient> ConnectBackupTargetAsync(UsbmuxdClient mux, UsbmuxdDeviceInfo target, CancellationToken token)
    {
        var client = await LockdownClient.ConnectWithRetryAsync(target.SerialNumber, mux, target.ConnectionType,
            cancellationToken: token);
        try
        {
            if (string.IsNullOrEmpty(client.SessionId))
                throw new IOException("The backup device did not establish a paired session.");
            string? actual = await client.GetStringValueAsync("UniqueDeviceID", cancellationToken: token);
            if (!string.Equals(UsbmuxdClient.NormalizeUdid(actual), UsbmuxdClient.NormalizeUdid(target.SerialNumber),
                StringComparison.OrdinalIgnoreCase))
                throw new IOException("The backup device did not confirm its UDID.");
            return client;
        }
        catch
        {
            await client.DisposeAsync();
            throw;
        }
    }
}
