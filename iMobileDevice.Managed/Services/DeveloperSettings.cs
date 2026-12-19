namespace iMobileDevice.Managed.Services;

using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.Usbmuxd;
using iMobileDevice.Managed.Lockdown;

public static class DeveloperSettings
{
    public const string ServiceName = "com.apple.amfi.lockdown";

    /// <summary>Asks AMFI to approve the signer of an installed provisioning profile on a paired device.</summary>
    public static async Task<bool?> TrustAppSignerAsync(Stream service, string profileUuid, CancellationToken token = default)
    {
        if (!Guid.TryParseExact(profileUuid, "D", out var uuid) || uuid == Guid.Empty)
            throw new ArgumentException("Expected an installed provisioning profile UUID.", nameof(profileUuid));
        var response = await new PlistServiceWire(service).ExchangeDictionaryAsync(new()
        {
            ["action"] = 4, ["input_profile_uuid"] = profileUuid
        }, token).ConfigureAwait(false);
        if (response.GetString("Error") is { } error) throw new IOException(error);
        if (response.GetBoolean("success") != true && response.GetInt64("success") != 1)
            throw new IOException("AMFI did not approve the requested app signer.");
        return response.GetBoolean("status");
    }

    /// <summary>Reveals the Developer Mode switch in Settings for the device's owner.</summary>
    public static async Task RevealDeveloperModeAsync(Stream service, CancellationToken token = default)
    {
        var response = await new PlistServiceWire(service).ExchangeDictionaryAsync(new() { ["action"] = 0 }, token).ConfigureAwait(false);
        if (response.GetBoolean("success") != true && response.GetInt64("success") != 1)
            throw new IOException(response.GetString("Error") ?? "AMFI did not reveal the Developer Mode setting.");
    }

    /// <summary>Requests the device restart into Developer Mode setup. The owner confirms the change on the device.</summary>
    public static async Task RequestDeveloperModeAsync(Stream service, CancellationToken token = default)
    {
        var response = await new PlistServiceWire(service).ExchangeDictionaryAsync(new() { ["action"] = 1 }, token).ConfigureAwait(false);
        if (response.GetString("Error") is { } error)
            throw new IOException(error == "Device has a passcode set"
                ? "This device has a passcode. Enable Developer Mode in Settings > Privacy & Security > Developer Mode."
                : $"AMFI declined the Developer Mode request: {error}");
        if (response.GetBoolean("success") != true && response.GetInt64("success") != 1)
            throw new IOException("AMFI did not accept the Developer Mode request.");
    }

    /// <summary>Wait for the paired device to restart before completing a requested Developer Mode change.</summary>
    public static async Task CompleteAfterRestartAsync(UsbmuxdClient mux, UsbmuxdDeviceInfo original, TimeSpan timeout, CancellationToken token = default)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
        wait.CancelAfter(timeout);
        bool detached = false;
        try
        {
            while (true)
            {
                await Task.Delay(500, wait.Token).ConfigureAwait(false);
                var route = await mux.SelectDeviceAsync(original.SerialNumber, original.ConnectionType, wait.Token).ConfigureAwait(false);
                if (route == null) { detached = true; continue; }
                if (!detached && route.DeviceId == original.DeviceId) continue;
                LockdownClient client;
                try { client = await LockdownClient.ConnectAsync(mux, route, autoPair: false, cancellationToken: wait.Token).ConfigureAwait(false); }
                catch (Exception e) when (e is IOException or UsbmuxdException or LockdownException) { continue; }
                await using var connected = client;
                if (await client.GetDeveloperModeStatusAsync(wait.Token).ConfigureAwait(false)) return;
                await using var service = await client.ConnectToServiceAsync(ServiceName, cancellationToken: wait.Token).ConfigureAwait(false);
                await CompleteAsync(service, wait.Token).ConfigureAwait(false);
                return;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new TimeoutException("The selected device did not complete Developer Mode setup. Unlock and confirm on the device."); }
    }

    internal static async Task CompleteAsync(Stream service, CancellationToken token)
    {
        var reply = await new PlistServiceWire(service).ExchangeDictionaryAsync(new() { ["action"] = 2 }, token).ConfigureAwait(false);
        if (reply.GetBoolean("success") != true && reply.GetInt64("success") != 1)
            throw new IOException(reply.GetString("Error") ?? "Developer Mode confirmation was declined.");
    }
}
