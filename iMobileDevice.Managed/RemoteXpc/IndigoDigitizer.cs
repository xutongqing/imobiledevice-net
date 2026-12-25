namespace iMobileDevice.Managed.RemoteXpc;

using Map = System.Collections.Generic.Dictionary<string, object?>;

public enum DigitizerEdge { None, Top, Left, Bottom, Right }
public readonly record struct DigitizerPoint(double X, double Y)
{
    internal Map Encode() => X is >= 0 and <= 1 && Y is >= 0 and <= 1
        ? new() { ["x"] = X, ["y"] = Y } : throw new ArgumentOutOfRangeException(nameof(DigitizerPoint), "Expected normalized coordinates.");
    internal DigitizerPoint Towards(DigitizerPoint end, double t) => t == 1 ? end : new(X + t * (end.X - X), Y + t * (end.Y - Y));
}

public sealed partial class CoreDeviceHid
{
    internal static Map DigitizerEvent(DigitizerPoint point, DigitizerPoint? second, ulong phase, DigitizerEdge edge, ulong target)
    {
        if (!Enum.IsDefined(edge)) throw new ArgumentOutOfRangeException(nameof(edge));
        if (phase > 2) throw new ArgumentOutOfRangeException(nameof(phase));
        var payload = new Map { ["pointOne"] = point.Encode(), ["eventType"] = phase, ["edge"] = (ulong)edge, ["target"] = target };
        if (second.HasValue) payload["pointTwo"] = second.Value.Encode();
        return new() { ["messageType"] = "IndigoDigitizerEvent", ["featureIdentifier"] = "com.apple.coredevice.feature.remote.hid.digitizer",
            ["payload"] = payload };
    }

    public Task TapAsync(DigitizerPoint point, TimeSpan? hold = null, ulong target = 0, CancellationToken token = default) =>
        GestureAsync(point, point, 0, hold ?? TimeSpan.FromMilliseconds(50), null, DigitizerEdge.None, target, token);

    public Task DragAsync(DigitizerPoint start, DigitizerPoint end, int steps = 20, TimeSpan? duration = null,
        (DigitizerPoint Start, DigitizerPoint End)? second = null, DigitizerEdge edge = DigitizerEdge.None, ulong target = 0,
        CancellationToken token = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(steps);
        return GestureAsync(start, end, steps, duration ?? TimeSpan.FromMilliseconds(300), second, edge, target, token);
    }

    private async Task GestureAsync(DigitizerPoint start, DigitizerPoint end, int steps, TimeSpan duration,
        (DigitizerPoint Start, DigitizerPoint End)? second, DigitizerEdge edge, ulong target, CancellationToken token)
    {
        if (duration < TimeSpan.Zero || duration.TotalMilliseconds > uint.MaxValue - 1) throw new ArgumentOutOfRangeException(nameof(duration));
        var first = DigitizerEvent(start, second?.Start, 0, edge, target);
        _ = DigitizerEvent(end, second?.End, 2, edge, target);
        await using var session = await rsd.OpenMessageServiceAsync("com.apple.coredevice.hid.indigo", token).ConfigureAwait(false);
        Task Send(Map request, CancellationToken ct) => session.SendAsync(request, expectingReply: false, cancellationToken: ct);
        await PlayAsync(Send, first, start, end, steps, duration, second, edge, target, token).ConfigureAwait(false);
    }

    internal static async Task PlayAsync(Func<Map, CancellationToken, Task> send, Map first, DigitizerPoint start, DigitizerPoint end,
        int steps, TimeSpan duration, (DigitizerPoint Start, DigitizerPoint End)? second, DigitizerEdge edge, ulong target, CancellationToken token)
    {
        var point = start;
        var other = second?.Start;
        await send(first, token).ConfigureAwait(false);
        try
        {
            if (steps == 0) await Task.Delay(duration, token).ConfigureAwait(false);
            for (int i = 0; i < steps; i++)
            {
                await Task.Delay(duration / steps, token).ConfigureAwait(false);
                double t = (i + 1d) / steps;
                point = start.Towards(end, t);
                other = second is { } pair ? pair.Start.Towards(pair.End, t) : null;
                await send(DigitizerEvent(point, other, 1, edge, target), token).ConfigureAwait(false);
            }
        }
        finally
        {
            using var release = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await send(DigitizerEvent(point, other, 2, edge, target), release.Token).ConfigureAwait(false);
            await Task.Delay(100, release.Token).ConfigureAwait(false);
        }
    }
}
