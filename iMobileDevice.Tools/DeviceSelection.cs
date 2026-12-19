namespace iMobileDevice.Tools;

using iMobileDevice.Managed.Usbmuxd;

internal static class DeviceSelection
{
    internal static bool RequiresUniqueTarget(Arguments args) => args.Command is
        "amfi trust-app-signer" or "developer debugserver lldb" or "developer debugserver start-server" or
        "backup2 erase-device" or "backup2 restore" or "backup2 change-password" or "profile erase-device" or
        "profile clear-passcode" or "profile clear-restrictions-password" or "profile request-unlock-token" or
        "profile install" or "profile remove" or "profile set-wifi-power" or "profile store" or "profile download-cloud-configuration" or
        "profile set-wallpaper" or "provision clear" or "provision install" or "provision remove" or
        "afc rm" or "afc push" or "apps rm" or "apps push" or "apps uninstall" or "apps install" or "crash clear" or
        "diagnostics restart" or "diagnostics sleep" or "diagnostics shutdown" or "lockdown pair" ||
        (args.Command is "backup2 encryption" or "profile cloud-configuration" && args.Optional != null) ||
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
}
