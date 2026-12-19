namespace iMobileDevice.Tools;

using iMobileDevice.Managed.Usbmuxd;

internal static class DeviceSelection
{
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
