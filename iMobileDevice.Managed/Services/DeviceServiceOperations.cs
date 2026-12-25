namespace iMobileDevice.Managed.Services;

using iMobileDevice.Managed.Dvt;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.RemoteXpc;
using iMobileDevice.Managed.Plist;

public static class DeviceServiceOperations
{
    public const string IdamService = "com.apple.idamd";
    public static async Task<PlistDictionary> ConfigureIdamAsync(Stream stream, bool? enabled = null, CancellationToken token = default)
    {
        var request = enabled is bool value ? new PlistDictionary { ["Set IDAM Configuration"] = value } : new() { ["Configuration Inquiry"] = true };
        var response = await new PlistServiceWire(stream).ExchangeDictionaryAsync(request, token).ConfigureAwait(false);
        if (response.GetString("Error") is { } error) throw new IOException(error);
        return response;
    }

    public static Task<PlistArray> ListCompanionsAsync(LockdownClient lockdown, CancellationToken cancellationToken = default) =>
        new CompanionProxyClient(lockdown).ListAsync(cancellationToken);

    public static async Task RunHeartbeatAsync(LockdownClient lockdown, CancellationToken cancellationToken = default)
    {
        await using var stream = await lockdown.ConnectToServiceAsync("com.apple.mobile.heartbeat", cancellationToken: cancellationToken).ConfigureAwait(false);
        var wire = new PlistServiceWire(stream);
        var polo = new PlistDictionary { ["Command"] = "Polo" };
        while (true)
        {
            await wire.ReceiveAsync(cancellationToken).ConfigureAwait(false);
            await wire.SendAsync(polo, cancellationToken).ConfigureAwait(false);
        }
    }

    public static async Task HoldPowerAssertionAsync(LockdownClient lockdown, string type, string name, TimeSpan duration,
        string? details = null, CancellationToken cancellationToken = default)
    {
        if (type is not ("AMDPowerAssertionTypeWirelessSync" or "PreventUserIdleSystemSleep" or "PreventSystemSleep"))
            throw new ArgumentException("Unknown power assertion type.", nameof(type));
        ArgumentOutOfRangeException.ThrowIfLessThan(duration, TimeSpan.Zero);
        await using var stream = await lockdown.ConnectToServiceAsync("com.apple.mobile.assertion_agent", cancellationToken: cancellationToken).ConfigureAwait(false);
        var request = new PlistDictionary { ["CommandKey"] = "CommandCreateAssertion", ["AssertionTypeKey"] = type,
            ["AssertionNameKey"] = name, ["AssertionTimeoutKey"] = duration.TotalSeconds };
        if (details != null) request["AssertionDetailKey"] = details;
        var reply = await new PlistServiceWire(stream).ExchangeDictionaryAsync(request, cancellationToken).ConfigureAwait(false);
        if (reply.GetString("Error") is { } error) throw new IOException(error);
        await Task.Delay(duration, cancellationToken).ConfigureAwait(false);
    }

    private const string ScreenshotService = "com.apple.mobile.screenshotr";

    /// <summary>Use screenshotr when available, or the same device's Instruments hub when the service is absent.</summary>
    public static Task<byte[]> TakeScreenshotAsync(LockdownClient lockdown, CancellationToken cancellationToken = default) =>
        CaptureAsync(ct => lockdown.ConnectToServiceAsync(ScreenshotService, cancellationToken: ct),
            ct => CaptureInstrumentsAsync(DvtClient.ConnectAsync(lockdown, ct), ct), cancellationToken);

    public static async Task<byte[]> TakeScreenshotAsync(RemoteServiceDiscoveryClient rsd, CancellationToken cancellationToken = default)
    {
        const string shim = ScreenshotService + ".shim.remote";
        if (!rsd.Services.ContainsKey(ScreenshotService) && !rsd.Services.ContainsKey(shim))
            return await CaptureInstrumentsAsync(DvtClient.ConnectAsync(rsd, cancellationToken), cancellationToken).ConfigureAwait(false);

        await using var stream = rsd.Services.ContainsKey(shim)
            ? await rsd.OpenCheckedServiceAsync(shim, cancellationToken).ConfigureAwait(false)
            : await rsd.ConnectToServiceAsync(ScreenshotService, cancellationToken).ConfigureAwait(false);
        return await ReadScreenshotAsync(stream, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<byte[]> CaptureAsync(Func<CancellationToken, Task<Stream>> open,
        Func<CancellationToken, Task<byte[]>> instruments, CancellationToken token)
    {
        Stream stream;
        try { stream = await open(token).ConfigureAwait(false); }
        catch (LockdownException ex) when (ex.ErrorCode == "InvalidService")
        {
            token.ThrowIfCancellationRequested();
            return await instruments(token).ConfigureAwait(false);
        }
        await using var service = stream;
        return await ReadScreenshotAsync(service, token).ConfigureAwait(false);
    }

    private static async Task<byte[]> CaptureInstrumentsAsync(Task<DvtClient> connect, CancellationToken token)
    {
        await using var dvt = await connect.ConfigureAwait(false);
        return await dvt.TakeScreenshotAsync(token).ConfigureAwait(false);
    }

    internal static async Task<byte[]> ReadScreenshotAsync(Stream stream, CancellationToken token)
    {
        var wire = new PlistServiceWire(stream);
        async Task<PlistArray> Expect(string type)
        {
            if (await wire.ReceiveAsync(token).ConfigureAwait(false) is PlistArray { Count: > 0 } msg && msg[0] is PlistString s && s.Value == type) return msg;
            throw new InvalidDataException($"Expected {type} from screenshotr.");
        }

        var version = await Expect("DLMessageVersionExchange").ConfigureAwait(false);
        if (version.Count < 2) throw new InvalidDataException("Missing screenshotr version.");
        await wire.SendAsync(new PlistArray { "DLMessageVersionExchange", "DLVersionsOk", version[1] }, token).ConfigureAwait(false);
        await Expect("DLMessageDeviceReady").ConfigureAwait(false);
        await wire.SendAsync(new PlistArray { "DLMessageProcessMessage", new PlistDictionary { ["MessageType"] = "ScreenShotRequest" } }, token).ConfigureAwait(false);
        var response = await Expect("DLMessageProcessMessage").ConfigureAwait(false);
        if (response.Count == 2 && response[1] is PlistDictionary reply && reply.GetString("MessageType") == "ScreenShotReply"
            && reply.GetData("ScreenShotData") is { Length: > 0 } image) return image;
        throw new InvalidDataException("Invalid screenshotr reply.");
    }
}

public sealed class DeviceArbitrationClient(Stream stream) : IAsyncDisposable
{
    public const string ServiceName = "com.apple.dt.devicearbitration";
    private readonly PlistServiceWire wire = new(stream);
    public Task<PlistDictionary> GetVersionAsync(CancellationToken cancellationToken = default) =>
        wire.ExchangeDictionaryAsync(new() { ["command"] = "version" }, cancellationToken);
    public Task CheckInAsync(string hostname, bool force = false, CancellationToken cancellationToken = default) =>
        ChangeAsync(new() { ["command"] = force ? "force-check-in" : "check-in", ["hostname"] = hostname }, cancellationToken);
    public Task CheckOutAsync(CancellationToken cancellationToken = default) =>
        ChangeAsync(new() { ["command"] = "check-out" }, cancellationToken);
    private async Task ChangeAsync(PlistDictionary request, CancellationToken token)
    {
        var response = await wire.ExchangeDictionaryAsync(request, token).ConfigureAwait(false);
        if (response.GetString("result") != "success") throw new IOException($"Arbitration refused {request["command"]}: {response.GetString("message") ?? response.GetString("result")}");
    }
    public ValueTask DisposeAsync() => stream.DisposeAsync();
}
