namespace iMobileDevice.Managed.RemoteXpc;

using System.Buffers.Binary;
using System.Diagnostics;
using Map = System.Collections.Generic.Dictionary<string, object?>;

public readonly record struct TouchPoint(ushort X, ushort Y);

/// <summary>Single-writer HID channel. Keep the associated display stream active until disposal.</summary>
public sealed class UniversalHidSession : IAsyncDisposable
{
    private readonly RemoteXpcConnection channel;
    private readonly ulong touchId, gestureId;
    private ulong? keyboard;
    private TouchPoint[]? pressed;
    private const ulong KeyboardId = 0x100002001;

    internal UniversalHidSession(RemoteXpcConnection channel, ulong touchId, ulong gestureId)
    {
        this.channel = channel;
        this.touchId = touchId;
        this.gestureId = gestureId;
    }

    private Task SendAsync(ulong id, byte[] report, CancellationToken token) =>
        channel.SendAsync(CoreDeviceHid.UniversalRequest(new Map { ["send"] = new Map { ["_0"] = report, ["_1"] = id } }),
            expectingReply: false, cancellationToken: token);

    // The device consumes the low 48 bits of monotonic nanoseconds.
    private static void Stamp(byte[] report, int offset)
    {
        long stamp = Stopwatch.GetElapsedTime(0).Ticks * 100;
        for (int i = 0; i < 6; i++) report[offset + i] = (byte)(stamp >> (8 * i));
    }

    internal static byte[] TouchReport(ReadOnlySpan<TouchPoint> points, bool down)
    {
        if (points.Length is < 1 or > 5) throw new ArgumentOutOfRangeException(nameof(points));
        var data = new byte[58];
        data[0] = 9;
        data[1] = (byte)points.Length;
        data[2] = 5;
        for (int i = 0; i < points.Length; i++)
        {
            var slot = data.AsSpan(3 + i * 5, 5);
            slot[0] = (byte)((down ? 0xc0 : 0) | (points.Length == 1 ? 2 : i));
            BinaryPrimitives.WriteUInt16LittleEndian(slot[1..], points[i].X);
            BinaryPrimitives.WriteUInt16LittleEndian(slot[3..], points[i].Y);
        }
        data[40] = 2;
        Stamp(data, 44);
        return data;
    }

    public async Task TouchAsync(TouchPoint[] points, bool down, CancellationToken token = default)
    {
        var report = TouchReport(points, down);
        if (pressed != null && pressed.Length != points.Length) throw new InvalidOperationException("Release the previous contacts first.");
        if (down) pressed = points.ToArray();
        await SendAsync(touchId, report, token).ConfigureAwait(false);
        if (!down) pressed = null;
    }

    internal static byte[] PointerReport(int x, int y)
    {
        var data = new byte[19];
        data[0] = 0x13;
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(1), x);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(5), y);
        Stamp(data, 11);
        return data;
    }

    public Task MoveAsync(int x, int y, CancellationToken token = default) =>
        SendAsync(gestureId, PointerReport(x, y), token);

    internal static byte[] KeyReport(byte usage, bool shift)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(usage, (byte)239);
        var data = new byte[39];
        data[0] = 1;
        if (usage != 0) data[1 + usage / 8] |= (byte)(1 << (usage % 8));
        if (shift) data[29] |= 2; // left Shift, usage 225
        Stamp(data, 31);
        return data;
    }

    private static Map KeyboardRequest()
    {
        const string product = "iMobileDevice virtual keyboard";
        const long vendor = 0x05ac, model = 0x0250;
        static Map Box(string type, object value) => new() { [type] = value };
        var pair = new Map { ["DeviceUsage"] = 6L, ["DeviceUsagePage"] = 1L };
        var storage = new Map {
            ["Manufacturer"] = Box("string", "iMobileDevice"), ["Product"] = Box("string", product),
            ["VendorID"] = Box("int", vendor), ["ProductID"] = Box("int", model), ["Transport"] = Box("string", "USB"),
            ["PrimaryUsage"] = Box("int", 6L), ["PrimaryUsagePage"] = Box("int", 1L),
            ["DeviceUsagePairs"] = Box("array", new object[] { Box("dictionary", pair.ToDictionary(kv => kv.Key, kv => (object?)Box("int", kv.Value!))) }),
            ["UniversalControlVirtualService"] = Box("bool", true), ["_ServiceID"] = Box("uint", KeyboardId),
            ["ReportDescriptor"] = Box("data", Convert.FromHexString(
                "05010906A101050719E029E7150025019508750181029501750881010507190029FF150026FF0095067508810005081901290515002501950575019102950175039101C0"))
        };
        var properties = new Map {
            ["_ServiceID"] = KeyboardId, ["DeviceUsagePairs"] = new object[] { pair }, ["Product"] = product,
            ["PrimaryUsage"] = 6UL, ["PrimaryUsagePage"] = 1UL, ["ProductID"] = model, ["VendorID"] = vendor,
            ["_CoreDevice_codablePropertyStorage"] = storage
        };
        return CoreDeviceHid.UniversalRequest(new Map { ["createService"] = new Map { ["_0"] = properties } });
    }

    public async Task PressKeyAsync(byte usage, bool shift, TimeSpan hold, CancellationToken token = default)
    {
        if (usage is 0 or >= 240) throw new ArgumentOutOfRangeException(nameof(usage));
        ArgumentOutOfRangeException.ThrowIfLessThan(hold, TimeSpan.Zero);
        if (keyboard == null)
        {
            await channel.SendAsync(KeyboardRequest(), cancellationToken: token).ConfigureAwait(false);
            var reply = await channel.ReadServiceMessageAsync(token).ConfigureAwait(false);
            if (reply.ContainsKey("error")) throw new IOException("Keyboard registration failed.");
            keyboard = Convert.ToUInt64(reply.GetValueOrDefault("serviceID") ?? KeyboardId);
            await Task.Delay(300, token).ConfigureAwait(false);
        }
        try
        {
            if (shift) await SendAsync(keyboard.Value, KeyReport(0, true), token).ConfigureAwait(false);
            await SendAsync(keyboard.Value, KeyReport(usage, shift), token).ConfigureAwait(false);
            await Task.Delay(hold, token).ConfigureAwait(false);
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await SendAsync(keyboard.Value, KeyReport(0, false), cleanup.Token).ConfigureAwait(false);
        }
    }

    public async Task ReleaseAsync()
    {
        if (pressed == null) return;
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await TouchAsync(pressed, false, cleanup.Token).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        try { await ReleaseAsync().ConfigureAwait(false); }
        finally { await channel.DisposeAsync().ConfigureAwait(false); }
    }
}
