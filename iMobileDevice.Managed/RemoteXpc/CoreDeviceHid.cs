namespace iMobileDevice.Managed.RemoteXpc;

using Map = System.Collections.Generic.Dictionary<string, object?>;

public enum HidButtonState { Press, Down, Up, Canceled }

/// <summary>Hardware button and report operations on a paired device's advertised HID services.</summary>
public sealed partial class CoreDeviceHid(RemoteServiceDiscoveryClient rsd)
{
    private const string UniversalService = "com.apple.coredevice.hid.universalhidservice";
    internal static Map UniversalRequest(Map operation) => new() { ["messageType"] = "Request",
        ["featureIdentifier"] = "com.apple.coredevice.feature.remote.universalhidservice", ["payload"] = operation };

    /// <summary>Open a reusable HID channel while the device has an active display stream.</summary>
    public async Task<UniversalHidSession> OpenSessionAsync(ulong? touchServiceId = null, ulong gestureServiceId = 1281,
        CancellationToken token = default, long? displayId = null)
    {
        if (touchServiceId == null)
        {
            var displays = await new CoreDeviceClient(rsd).GetDisplayInfoAsync(token).ConfigureAwait(false);
            var display = CoreDeviceClient.SelectDisplay(displays, displayId);
            if (displayId != null && display == null) throw new InvalidDataException("Unknown display ID.");
            if (display?.GetValueOrDefault("uniqueId") is string id)
            {
                var services = await ListConnectedAsync(token).ConfigureAwait(false);
                var connected = services.GetValueOrDefault("connectedServices") as IEnumerable<object?>;
                var service = connected?.OfType<Map>().FirstOrDefault(s => Equals(s.GetValueOrDefault("displayUUID"), id));
                if (service?.GetValueOrDefault("_ServiceID") is { } value) touchServiceId = Convert.ToUInt64(value);
            }
            if (displayId != null && touchServiceId == null)
                throw new InvalidDataException("Could not match this display to a touch service.");
        }
        var channel = await rsd.OpenMessageServiceAsync(UniversalService, token).ConfigureAwait(false);
        return new UniversalHidSession(channel, touchServiceId ?? 257, gestureServiceId);
    }

    public async Task<Map> ListConnectedAsync(CancellationToken token = default)
    {
        await using var session = await rsd.OpenMessageServiceAsync(UniversalService, token).ConfigureAwait(false);
        await session.SendAsync(UniversalRequest(new Map { ["connectedServices"] = new Map() }), cancellationToken: token).ConfigureAwait(false);
        return await session.ReadServiceMessageAsync(token).ConfigureAwait(false);
    }

    public async Task SendReportAsync(ulong serviceId, byte[] report, CancellationToken token = default)
    {
        await using var session = await rsd.OpenMessageServiceAsync(UniversalService, token).ConfigureAwait(false);
        var payload = new Map { ["send"] = new Map { ["_0"] = report, ["_1"] = serviceId } };
        await session.SendAsync(UniversalRequest(payload), expectingReply: false, cancellationToken: token).ConfigureAwait(false);
    }

    public Task SendButtonAsync(string name, HidButtonState state = HidButtonState.Press, CancellationToken token = default)
    {
        ushort code = name switch
        {
            "home" => 0x40, "lock" => 0x30, "volume-up" => 0xe9, "volume-down" => 0xea, "mute" => 0xe2, "siri" => 0xcf,
            _ => throw new ArgumentException($"Unknown button '{name}'.", nameof(name)),
        };
        return SendButtonAsync(0x0c, code, state, name == "siri" ? 1000 : 50, token);
    }

    public async Task SendButtonAsync(ushort page, ushort code, HidButtonState state = HidButtonState.Press,
        int holdMilliseconds = 50, CancellationToken token = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(holdMilliseconds);
        if (!Enum.IsDefined(state)) throw new ArgumentOutOfRangeException(nameof(state));
        await using var session = await rsd.OpenMessageServiceAsync("com.apple.coredevice.hid.indigo", token).ConfigureAwait(false);
        Task Send(HidButtonState change, CancellationToken ct) => session.SendAsync(new Map {
            ["messageType"] = "IndigoButtonEvent", ["featureIdentifier"] = "com.apple.coredevice.feature.remote.hid.button",
            ["payload"] = new Map { ["usagePage"] = (ulong)page, ["usageCode"] = (ulong)code, ["state"] = (ulong)change } },
            expectingReply: false, cancellationToken: ct);
        if (state == HidButtonState.Press)
        {
            await Send(HidButtonState.Down, token).ConfigureAwait(false);
            try { await Task.Delay(holdMilliseconds, token).ConfigureAwait(false); }
            finally
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await Send(HidButtonState.Up, cleanup.Token).ConfigureAwait(false);
                await Task.Delay(100, cleanup.Token).ConfigureAwait(false);
            }
        }
        else
        {
            await Send(state, token).ConfigureAwait(false);
            await Task.Delay(100, token).ConfigureAwait(false);
        }
    }
}
