namespace iMobileDevice.Tools;

using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.Usbmuxd;

internal static class DeviceSelection
{
    // New commands must opt in to implicit selection. Interactive and writable services
    // require the same physical-device disambiguation as direct mutations.
    internal static bool RequiresUniqueTarget(Arguments args) => args.Command switch
    {
        "lockdown locale" or "lockdown language" or "lockdown device-name" or "lockdown assistive-touch" or
            "lockdown wifi-connections" or "profile cloud-configuration" => args.Optional != null,
        "lockdown remotepairing" => args.Has("--pair"),
        "crash pull" or "crash sysdiagnose" => args.Has("--erase"),
        "afc webdav" or "apps webdav" or "crash webdav" => !args.Has("--readonly"),
        "developer core-device display serve-web" or "developer core-device display serve-vnc" =>
            args.Has("--control") || args.Has("--share-clipboard"),
        "activation state" or "afc ls" or "afc pull" or "amfi developer-mode-status" or
        "apps list" or "apps query" or "apps install-record" or "apps pull" or "companion list" or
        "crash ls" or "crash parse" or "crash parse-latest" or "crash watch" or
        "diagnostics battery monitor" or "diagnostics battery single" or "diagnostics battery wifi" or
        "diagnostics info" or "diagnostics ioregistry" or "diagnostics mg" or
        "lockdown date" or "lockdown info" or "lockdown get" or "lockdown heartbeat" or
        "lockdown save-pair-record" or "mobilesync dump" or "mounter list" or "mounter lookup" or
        "mounter query-developer-mode-status" or "mounter query-nonce" or "mounter query-personalization-identifiers" or
        "mounter query-personalization-manifest" or "notification observe" or "notification observe-all" or
        "notification get-state" or "processes ps" or "processes pgrep" or "profile list" or "profile security-info" or
        "provision list" or "provision dump" or "springboard state get" or "springboard icon" or
        "springboard homescreen-icon-metrics" or "springboard orientation" or "springboard wallpaper-home-screen" or
        "springboard wallpaper-preview-image" or "syslog live" or "syslog live-old" or "syslog collect" or
        "syslog sandbox" or "pcap" or "btlogger" or "webinspector opened-tabs" or "idam configuration-inquiry" or
        "remote rsd-info" or "remote auxiliary-metadata" or "cryptex list" or "cryptex nonce" or
        "cryptex personalization-identifiers" or "developer screenshot" or "developer fetch-symbols list" or
        "developer fetch-symbols download" or "developer debugserver applist" or
        "developer core-device fetch-app-icon" or "developer core-device query-mobilegestalt" or
        "developer core-device read-file" or "developer core-device stat" or "developer core-device stream-processes" or
        "developer core-device watch" or "developer core-device screen-capture screenshot" or
        "developer core-device screen-capture record" or "developer core-device display start-video-stream" or
        "developer core-device display start-audio-stream" or "developer wda status" or "developer wda list-items" or
        "developer wda window-size" or "developer wda screenshot" or "developer dvt screenshot" or
        "developer dvt applist" or "developer dvt device-information" or "developer dvt proclist" or
        "developer dvt netstat" or "developer dvt oslog" or "developer dvt notifications" or "developer dvt ls" => false,
        var c when c.StartsWith("developer core-device get-", StringComparison.Ordinal) ||
                   c.StartsWith("developer core-device display get-", StringComparison.Ordinal) ||
                   c.StartsWith("developer core-device list-", StringComparison.Ordinal) ||
                   c.StartsWith("developer core-device monitor-", StringComparison.Ordinal) ||
                   c.StartsWith("developer dvt sysmon ", StringComparison.Ordinal) ||
                   c.StartsWith("developer dvt core-profile-session ", StringComparison.Ordinal) => false,
        _ => true
    };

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
