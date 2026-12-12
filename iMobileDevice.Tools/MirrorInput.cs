namespace iMobileDevice.Tools;

using System.Buffers.Binary;
using System.Text.Json;
using iMobileDevice.Managed.RemoteXpc;

/// <summary>One input channel per active viewer. Closing the viewer releases any outstanding touch.</summary>
internal sealed class MirrorInput(Func<CancellationToken, Task<UniversalHidSession>> open) : IAsyncDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private UniversalHidSession? session;
    private bool touching, closed;

    internal static MirrorInput Create(CoreDeviceClient device, long? display) =>
        new(ct => device.Hid.OpenSessionAsync(token: ct, displayId: display));

    internal static ushort Normalize(int pixel, int size) =>
        size <= 1 ? (ushort)0 : (ushort)Math.Round(Math.Clamp(pixel, 0, size - 1) * 65535d / (size - 1));

    internal Task VncPointerAsync(byte[] data, int width, int height, CancellationToken ct) =>
        PointerAsync(Normalize(BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(1)), width),
            Normalize(BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(3)), height), (data[0] & 1) != 0, ct);

    internal Task VncKeyAsync(byte[] data, CancellationToken token)
    {
        if (data[0] == 0) return Task.CompletedTask;
        var key = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(3)) switch
        {
            >= 32 and <= 126 and var ascii => ((char)ascii).ToString(),
            0xff08 => "backspace", 0xff09 => "tab", 0xff0d => "enter", 0xff1b => "escape",
            0xff51 => "left", 0xff52 => "up", 0xff53 => "right", 0xff54 => "down", 0xffff => "delete",
            _ => null
        };
        return key == null ? Task.CompletedTask : KeyAsync(key, token);
    }

    internal async Task WebAsync(Stream source, CancellationToken token)
    {
        using var document = await JsonDocument.ParseAsync(source, new JsonDocumentOptions { MaxDepth = 2 }, token);
        var input = document.RootElement;
        if (input.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Expected an input event.");
        if (input.TryGetProperty("key", out var key) && key.ValueKind == JsonValueKind.String)
            await KeyAsync(key.GetString()!, token);
        else if (input.TryGetProperty("x", out var x) && input.TryGetProperty("y", out var y) &&
            x.ValueKind == JsonValueKind.Number && y.ValueKind == JsonValueKind.Number &&
            x.TryGetUInt16(out ushort px) && y.TryGetUInt16(out ushort py) &&
            input.TryGetProperty("down", out var down) && down.ValueKind is JsonValueKind.True or JsonValueKind.False)
            await PointerAsync(px, py, down.GetBoolean(), token);
        else throw new InvalidDataException("Invalid input event.");
    }

    private async Task KeyAsync(string name, CancellationToken token)
    {
        var key = HidCommands.Key(name);
        await gate.WaitAsync(token);
        try
        {
            ObjectDisposedException.ThrowIf(closed, this);
            session ??= await open(token);
            await session.PressKeyAsync(key.Usage, key.Shift, TimeSpan.FromMilliseconds(30), token);
        }
        finally { gate.Release(); }
    }

    private async Task PointerAsync(ushort x, ushort y, bool down, CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            ObjectDisposedException.ThrowIf(closed, this);
            if (!down && !touching) return;
            session ??= await open(token);
            await session.TouchAsync([new(x, y)], down, token);
            touching = down;
        }
        finally { gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync();
        try
        {
            if (!closed && session != null) await session.DisposeAsync();
            closed = true;
        }
        finally { gate.Release(); }
    }
}
