namespace iMobileDevice.Managed.RemoteXpc;

using System.Buffers.Binary;
using Map = System.Collections.Generic.Dictionary<string, object?>;

internal sealed class ServiceExchange(RemoteXpcConnection connection) : IAsyncDisposable
{
    private readonly SemaphoreSlim gate = new(1);
    private bool interrupted;
    public async Task<Map> RequestAsync(Map request, CancellationToken token)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (interrupted) throw new IOException("Reconnect the service after an interrupted exchange.");
            interrupted = true;
            await connection.SendAsync(request, cancellationToken: token).ConfigureAwait(false);
            var reply = await connection.ReadServiceMessageAsync(token).ConfigureAwait(false);
            interrupted = false;
            return reply;
        }
        finally { gate.Release(); }
    }

    public ValueTask DisposeAsync() => connection.DisposeAsync();
}

public sealed class StorageMounterBridgeClient : IAsyncDisposable
{
    public const string ServiceName = "com.apple.mobile.storage_mounter_proxy.bridge";
    private readonly ServiceExchange exchange;
    private StorageMounterBridgeClient(RemoteXpcConnection connection) => exchange = new(connection);

    public static async Task<StorageMounterBridgeClient> ConnectAsync(RemoteServiceDiscoveryClient rsd, CancellationToken token = default) =>
        new(await rsd.OpenMessageServiceAsync(ServiceName, token).ConfigureAwait(false));

    public async Task<Map> InvokeAsync(string command, IReadOnlyDictionary<string, object?>? arguments = null, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        var body = new Map { ["Command"] = command, ["HostProcessName"] = "iMobileDevice.Managed" };
        if (arguments != null) foreach (var pair in arguments) body.Add(pair.Key, pair.Value);
        var reply = await exchange.RequestAsync(new Map { ["XPCRequestDictionary"] = body }, token).ConfigureAwait(false);
        if (reply.TryGetValue("Error", out var error) && error != null)
            throw new IOException($"{command} failed ({error}) {reply.GetValueOrDefault("DetailedError")}");
        return reply;
    }

    private async Task<T> GetAsync<T>(string command, string key, string? image, CancellationToken token)
    {
        Map? args = image == null ? null : new Map { [command == "LookupImage" ? "ImageType" : "PersonalizedImageType"] = image };
        var reply = await InvokeAsync(command, args, token).ConfigureAwait(false);
        return reply.GetValueOrDefault(key) is T value ? value : throw new InvalidDataException($"Missing or malformed {key}.");
    }

    public async Task<IReadOnlyList<Map>> CopyDevicesAsync(CancellationToken token = default) =>
        (await GetAsync<List<object?>>("CopyDevices", "EntryList", null, token).ConfigureAwait(false)).Cast<Map>().ToArray();

    public async Task<IReadOnlyList<byte[]>> LookupImageAsync(string imageType, CancellationToken token = default) =>
        (await GetAsync<List<object?>>("LookupImage", "ImageSignature", imageType, token).ConfigureAwait(false)).Cast<byte[]>().ToArray();

    public Task<bool> QueryDeveloperModeStatusAsync(CancellationToken token = default) =>
        GetAsync<bool>("QueryDeveloperModeStatus", "DeveloperModeStatus", null, token);

    public Task<Map> QueryPersonalizationIdentifiersAsync(string? imageType = null, CancellationToken token = default) =>
        GetAsync<Map>("QueryPersonalizationIdentifiers", "PersonalizationIdentifiers", imageType, token);

    public Task<byte[]> QueryNonceAsync(string? imageType = null, CancellationToken token = default) =>
        GetAsync<byte[]>("QueryNonce", "PersonalizationNonce", imageType, token);

    public ValueTask DisposeAsync() => exchange.DisposeAsync();
}

/// <summary>Device clock minus host clock, measured round trip, and device SNTP metadata.</summary>
public sealed record TimeSyncSample(TimeSpan Offset, TimeSpan Delay, DateTimeOffset DeviceTime,
    TimeSpan RootDispersion, byte Stratum, byte[] ReferenceId);

public sealed class TimeSyncClient : IAsyncDisposable
{
    public const string ServiceName = "com.apple.timed.remote";
    private const long Epoch = 2208988800L;
    private readonly ServiceExchange exchange;
    private TimeSyncClient(RemoteXpcConnection connection) => exchange = new(connection);

    public static async Task<TimeSyncClient> ConnectAsync(RemoteServiceDiscoveryClient rsd, CancellationToken token = default) =>
        new(await rsd.OpenMessageServiceAsync(ServiceName, token).ConfigureAwait(false));

    internal static byte[] Request(DateTimeOffset now)
    {
        var packet = new byte[48];
        packet[0] = 0x23;
        long seconds = now.ToUnixTimeSeconds();
        var remainder = now - DateTimeOffset.FromUnixTimeSeconds(seconds);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(40), unchecked((uint)(Epoch + seconds)));
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(44), (uint)((remainder.Ticks << 32) / TimeSpan.TicksPerSecond));
        return packet;
    }

    internal static TimeSyncSample Decode(byte[] request, byte[] reply, DateTimeOffset sent, DateTimeOffset received)
    {
        if (reply.Length != 48 || (reply[0] & 7) != 4 || !reply.AsSpan(24, 8).SequenceEqual(request.AsSpan(40, 8)))
            throw new InvalidDataException("Unmatched or malformed SNTP reply.");
        DateTimeOffset Read(int index)
        {
            uint seconds = BinaryPrimitives.ReadUInt32BigEndian(reply.AsSpan(index));
            uint fraction = BinaryPrimitives.ReadUInt32BigEndian(reply.AsSpan(index + 4));
            if ((seconds | fraction) == 0) throw new InvalidDataException("Missing SNTP timestamp.");
            // Resolve the 32-bit era relative to the local clock, including the 2036 wrap.
            long local = sent.ToUnixTimeSeconds();
            int delta = unchecked((int)(seconds - (uint)(local + Epoch)));
            return DateTimeOffset.FromUnixTimeSeconds(local + delta).AddTicks(((long)fraction * TimeSpan.TicksPerSecond + (1L << 31)) >> 32);
        }
        var t2 = Read(32);
        var t3 = Read(40);
        return new(((t2 - sent) + (t3 - received)) / 2, (received - sent) - (t3 - t2), t3,
            TimeSpan.FromSeconds(BinaryPrimitives.ReadUInt32BigEndian(reply.AsSpan(8)) / 65536d), reply[1], reply[12..16]);
    }

    public async Task<TimeSyncSample> ExchangeAsync(CancellationToken token = default)
    {
        var sent = DateTimeOffset.UtcNow;
        var packet = Request(sent);
        var reply = await exchange.RequestAsync(new Map { ["MessageType"] = "Timesync", ["TimesyncPayload"] = packet }, token).ConfigureAwait(false);
        var received = DateTimeOffset.UtcNow;
        return Decode(packet, reply.GetValueOrDefault("TimesyncPayload") as byte[] ?? [], sent, received);
    }

    public async Task<TimeSyncSample> MeasureAsync(int samples = 8, CancellationToken token = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(samples);
        var best = await ExchangeAsync(token).ConfigureAwait(false);
        for (int i = 1; i < samples; i++)
        {
            var sample = await ExchangeAsync(token).ConfigureAwait(false);
            if (sample.Delay < best.Delay) best = sample;
        }
        return best;
    }

    public ValueTask DisposeAsync() => exchange.DisposeAsync();
}
