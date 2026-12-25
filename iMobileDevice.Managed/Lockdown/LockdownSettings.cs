namespace iMobileDevice.Managed.Lockdown;

using iMobileDevice.Managed.Plist;

public sealed partial class LockdownClient
{
    private const string International = "com.apple.international";
    private const string Wireless = "com.apple.mobile.wireless_lockdown";
    private const string Accessibility = "com.apple.Accessibility";

    public Task SetValueAsync(PlistNode value, string key, string? domain = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return SetPropertyAsync(value, domain, key, cancellationToken);
    }

    public Task<PlistDictionary> SetPropertyAsync(PlistNode value, string? domain = null, string? key = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(value);
        var request = new PlistDictionary { ["Request"] = "SetValue", ["Value"] = value };
        if (!string.IsNullOrEmpty(key)) request["Key"] = key;
        if (!string.IsNullOrEmpty(domain)) request["Domain"] = domain;
        return RequestAsync(request, cancellationToken);
    }

    public Task<PlistDictionary> RemovePropertyAsync(string domain, string key, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var request = new PlistDictionary { ["Request"] = "RemoveValue", ["Key"] = key };
        if (!string.IsNullOrEmpty(domain)) request["Domain"] = domain;
        return RequestAsync(request, cancellationToken);
    }

    public Task<PlistDictionary> EnterRecoveryAsync(CancellationToken cancellationToken = default) =>
        RequestAsync(new PlistDictionary { ["Request"] = "EnterRecovery" }, cancellationToken);

    public Task SetAutoAnswerAsync(bool enabled, CancellationToken cancellationToken = default) =>
        SetValueAsync(enabled ? 1 : 0, "CallAudioRoutingAutoAnswerEnabledPreference", Accessibility, cancellationToken);

    public async Task<bool> GetDeveloperModeStatusAsync(CancellationToken cancellationToken = default) =>
        Enabled(await GetValueAsync("com.apple.security.mac.amfi", "DeveloperModeStatus", cancellationToken).ConfigureAwait(false));

    public async Task<IReadOnlyDictionary<string, PlistNode?>> GetRestorePreflightAsync(CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<string, PlistNode?>();
        foreach (string key in new[] { "PreflightInfo", "FirmwarePreflightInfo", "ApParameters" })
        {
            try { result[key] = await GetValueAsync(key: key, cancellationToken: cancellationToken).ConfigureAwait(false); }
            catch (LockdownException ex) when (ex.ErrorCode == "MissingValue") { result[key] = null; }
        }
        return result;
    }

    public async Task<DateTimeOffset> GetDateAsync(CancellationToken cancellationToken = default)
    {
        var value = await GetValueAsync(key: "TimeIntervalSince1970", cancellationToken: cancellationToken).ConfigureAwait(false);
        double seconds = value switch
        {
            PlistInteger n => n.Int64Value,
            PlistReal r => r.Value,
            null => 0,
            _ => throw new InvalidDataException("Invalid device timestamp.")
        };
        return DateTimeOffset.UnixEpoch.AddSeconds(seconds).ToLocalTime();
    }

    public async Task<string> GetLanguageAsync(CancellationToken cancellationToken = default) =>
        (await GetValueAsync(International, "Language", cancellationToken).ConfigureAwait(false) as PlistString)?.Value ?? "";

    public Task SetLanguageAsync(string language, CancellationToken cancellationToken = default) =>
        SetValueAsync(language, "Language", International, cancellationToken);

    public async Task<string> GetLocaleAsync(CancellationToken cancellationToken = default) =>
        (await GetValueAsync(International, "Locale", cancellationToken).ConfigureAwait(false) as PlistString)?.Value ?? "";

    public Task SetLocaleAsync(string locale, CancellationToken cancellationToken = default) =>
        SetValueAsync(locale, "Locale", International, cancellationToken);

    public Task<string?> GetProductVersionAsync(CancellationToken cancellationToken = default) =>
        GetStringValueAsync("ProductVersion", cancellationToken: cancellationToken);

    public Task<string?> GetBuildVersionAsync(CancellationToken cancellationToken = default) =>
        GetStringValueAsync("BuildVersion", cancellationToken: cancellationToken);

    public Task<string?> GetDeviceClassAsync(CancellationToken cancellationToken = default) =>
        GetStringValueAsync("DeviceClass", cancellationToken: cancellationToken);

    public Task<string?> GetDeviceNameAsync(CancellationToken cancellationToken = default) =>
        GetStringValueAsync("DeviceName", cancellationToken: cancellationToken);

    public Task SetDeviceNameAsync(string name, CancellationToken cancellationToken = default) =>
        SetValueAsync(name, "DeviceName", cancellationToken: cancellationToken);

    public async Task<bool> GetWifiConnectionsAsync(CancellationToken cancellationToken = default)
    {
        try { return Enabled(await GetValueAsync(Wireless, "EnableWifiConnections", cancellationToken).ConfigureAwait(false)); }
        catch (LockdownException ex) when (ex.ErrorCode == "MissingValue") { return false; }
    }

    public Task SetWifiConnectionsAsync(bool enabled, CancellationToken cancellationToken = default) =>
        SetValueAsync(enabled, "EnableWifiConnections", Wireless, cancellationToken);

    public async Task<bool> GetAssistiveTouchAsync(CancellationToken cancellationToken = default) =>
        Enabled(await GetValueAsync(Accessibility, "AssistiveTouchEnabledByiTunes", cancellationToken).ConfigureAwait(false));

    public Task SetAssistiveTouchAsync(bool enabled, CancellationToken cancellationToken = default) =>
        SetValueAsync(enabled ? 1 : 0, "AssistiveTouchEnabledByiTunes", Accessibility, cancellationToken);

    private static bool Enabled(PlistNode? node) => node is PlistBoolean { Value: true } or PlistInteger { Int64Value: not 0 };

    public async Task UnpairAsync(string? hostId = null, CancellationToken cancellationToken = default)
    {
        var record = PairRecord ?? await usbmuxd.ReadPairRecordAsync(device.SerialNumber, cancellationToken).ConfigureAwait(false);
        var identity = hostId != null ? new PlistDictionary { ["HostID"] = hostId }
            : record?.ToPlist(includePrivateKeys: false) ?? throw new LockdownException("No current pair record.", "InvalidHostID");
        await RequestAsync(new PlistDictionary
        {
            ["Request"] = "Unpair", ["PairRecord"] = identity, ["ProtocolVersion"] = "2",
        }, cancellationToken).ConfigureAwait(false);
        if (record == null || (hostId != null && hostId != record.HostId)) return;

        PairRecord = null;
        SessionId = null;
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var stored = await usbmuxd.ReadPairRecordAsync(device.SerialNumber, cleanup.Token).ConfigureAwait(false);
        if (stored?.HostId == record.HostId)
            await usbmuxd.DeletePairRecordAsync(device.SerialNumber, cleanup.Token).ConfigureAwait(false);
    }
}
