namespace iMobileDevice.Managed.Services;

using iMobileDevice.Managed.Plist;

public static class DeveloperSettings
{
    public const string ServiceName = "com.apple.amfi.lockdown";

    /// <summary>Reveals the Developer Mode switch in Settings for the device's owner.</summary>
    public static async Task RevealDeveloperModeAsync(Stream service, CancellationToken token = default)
    {
        var response = await new PlistServiceWire(service).ExchangeDictionaryAsync(new() { ["action"] = 0 }, token).ConfigureAwait(false);
        if (response.GetBoolean("success") != true && response.GetInt64("success") != 1)
            throw new IOException(response.GetString("Error") ?? "AMFI did not reveal the Developer Mode setting.");
    }
}
