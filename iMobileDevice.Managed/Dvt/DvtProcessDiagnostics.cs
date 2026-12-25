namespace iMobileDevice.Managed.Dvt;

using System.Buffers.Binary;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;

public sealed record DeviceConnectionEndpoint(string? Address, ushort Port);
public sealed record DeviceNetworkConnection(DeviceConnectionEndpoint Local, DeviceConnectionEndpoint Remote, long ProcessId, long InterfaceIndex);

public abstract record DeviceNetworkEvent;
public sealed record NetworkInterfaceDetected(long Index, string Name) : DeviceNetworkEvent;
public sealed record NetworkConnectionDetected(DeviceNetworkConnection Connection, long ReceiveBufferSize, long ReceiveBufferUsed,
    long SerialNumber, long Kind) : DeviceNetworkEvent;
[method: System.Text.Json.Serialization.JsonConstructor]
public sealed record NetworkConnectionUpdated(long RxPackets, long RxBytes, long TxPackets, long TxBytes,
    long? DuplicateRx, long? RetransmittedTx, double? MinimumRtt, double? AverageRtt, long SerialNumber, long Time) : DeviceNetworkEvent
{
    /// <summary>Out-of-order receive count, when present in the transport statistics.</summary>
    public long? OutOfOrderRx { get; init; }

    // Preserve the original constructor for consumers using the shorter event layout.
    public NetworkConnectionUpdated(long RxPackets, long RxBytes, long TxPackets, long TxBytes, long DuplicateRx,
        long RetransmittedTx, long MinimumRtt, long AverageRtt, long SerialNumber, long Time)
        : this(RxPackets, RxBytes, TxPackets, TxBytes, (long?)DuplicateRx, RetransmittedTx, MinimumRtt,
            AverageRtt, SerialNumber, Time) { }
}

public sealed partial class DvtClient
{
    /// <summary>Launch an installed app and optionally observe its stdout and stderr until cancellation.</summary>
    public async Task<int> LaunchApplicationAsync(string bundleId, IEnumerable<string> arguments, IReadOnlyDictionary<string, string> environment,
        bool killExisting = true, bool startSuspended = false, Action<int>? launched = null, Action<int, string>? output = null,
        CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bundleId);
        uint channel = await OpenChannelAsync(ProcessControlService, token).ConfigureAwait(false);
        var inbox = output == null ? null : dtx.Subscribe(channel, capacity: 256);
        try
        {
            var options = new Dictionary<string, object?> { ["KillExisting"] = killExisting, ["StartSuspendedKey"] = startSuspended };
            var env = environment.ToDictionary(item => item.Key, item => (object?)item.Value);
            var response = await dtx.InvokeAsync(channel, "launchSuspendedProcessWithDevicePath:bundleIdentifier:environment:arguments:options:",
                [DtxAuxArg.Archived(""), DtxAuxArg.Archived(bundleId), DtxAuxArg.Archived(env),
                 DtxAuxArg.Archived(arguments.Cast<object?>().ToArray()), DtxAuxArg.Archived(options)], cancellationToken: token).ConfigureAwait(false);
            int pid = response.Payload switch { int i => i, long l => checked((int)l), ulong u => checked((int)u), _ => 0 };
            if (pid <= 0) throw new IOException($"Instruments could not launch {bundleId}.");
            launched?.Invoke(pid);
            if (inbox != null)
                await foreach (var message in inbox.ReadAllAsync(token).ConfigureAwait(false))
                    if (message.Payload is "outputReceived:fromProcess:atTime:" && message.Auxiliary.Count >= 2 &&
                        message.Auxiliary[0] is string line && Convert.ToInt64(message.Auxiliary[1]) == pid)
                        output!(pid, line);
            return pid;
        }
        finally
        {
            if (inbox != null) dtx.Unsubscribe(channel);
            await CloseChannelAsync(channel).ConfigureAwait(false);
        }
    }

    /// <summary>Asks Instruments to waive the jetsam memory limit for one process during profiling.</summary>
    public async Task RequestMemoryLimitWaiverAsync(int pid, CancellationToken token = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pid);
        uint channel = await OpenChannelAsync(ProcessControlService, token).ConfigureAwait(false);
        try
        {
            var response = await dtx.InvokeAsync(channel, "requestDisableMemoryLimitsForPid:",
                [DtxAuxArg.Int32(pid)], cancellationToken: token).ConfigureAwait(false);
            if (response.Payload is not (true or 1 or 1L or 1UL)) throw new IOException($"Instruments declined the memory limit waiver for PID {pid}.");
        }
        finally { await CloseChannelAsync(channel).ConfigureAwait(false); }
    }

    public async Task SignalProcessAsync(int pid, int signal, CancellationToken token = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pid);
        if (signal is < 1 or > 31) throw new ArgumentOutOfRangeException(nameof(signal));
        uint channel = await OpenChannelAsync(ProcessControlService, token).ConfigureAwait(false);
        try
        {
            await dtx.InvokeAsync(channel, "sendSignal:toPid:", [DtxAuxArg.Archived(signal), DtxAuxArg.Archived(pid)],
                cancellationToken: token).ConfigureAwait(false);
        }
        finally { await CloseChannelAsync(channel).ConfigureAwait(false); }
    }

    public async Task<JsonElement> ReadLoaderMetricsAsync(int pid, bool atMain = false, CancellationToken token = default, int pollingIntervalMilliseconds = 250)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pid);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pollingIntervalMilliseconds);
        uint channel = await OpenChannelAsync("com.apple.instruments.server.services.dyld.metrics", token).ConfigureAwait(false);
        var inbox = dtx.Subscribe(channel);
        try
        {
            await dtx.SendKeyedDataAsync(channel, new Dictionary<string,object> {
                ["command"] = "captureMetrics", ["pid"] = (long)pid, ["atMain"] = atMain ? 1L : 0L, ["pollingIntervalMs"] = (long)pollingIntervalMilliseconds
            }, token).ConfigureAwait(false);
            await foreach (var msg in inbox.ReadAllAsync(token).ConfigureAwait(false))
            {
                if (msg.Payload is not byte[] bytes) continue;
                using var doc = JsonDocument.Parse(bytes);
                if (doc.RootElement.TryGetProperty("error", out var error)) throw new IOException($"Loader metrics for PID {pid}: {error}");
                return doc.RootElement.Clone();
            }
            throw new EndOfStreamException("Instruments closed before returning loader metrics.");
        }
        finally { dtx.Unsubscribe(channel); await CloseChannelAsync(channel).ConfigureAwait(false); }
    }

    public async IAsyncEnumerable<DeviceNetworkConnection> WatchConnectionsAsync([EnumeratorCancellation] CancellationToken token = default)
    {
        await foreach (var item in WatchNetworkEventsAsync(token).ConfigureAwait(false))
            if (item is NetworkConnectionDetected opened) yield return opened.Connection;
    }

    internal static DeviceNetworkEvent? DecodeNetworkEvent(object? payload)
    {
        if (payload is not IReadOnlyList<object?> { Count: >= 2 } frame ||
            frame[1] is not IReadOnlyList<object?> fields) return null;
        long Number(int i) => fields[i] switch
        {
            long n => n, int n => n, ulong n when n <= long.MaxValue => (long)n, uint n => n,
            _ => throw new InvalidDataException("Invalid Instruments network counter.")
        };
        long? Optional(int i) => fields[i] == null ? null : Number(i);
        double? Rtt(int i) => fields[i] switch
        {
            null => null,
            double value when double.IsFinite(value) => value,
            float value when float.IsFinite(value) => value,
            _ => Number(i),
        };
        return frame[0] switch
        {
            0 or 0L or 0UL when fields.Count >= 2 && fields[1] is string name => new NetworkInterfaceDetected(Number(0), name),
            1 or 1L or 1UL when fields.Count >= 8 && fields[0] is byte[] local && fields[1] is byte[] remote =>
                new NetworkConnectionDetected(new(Address(local), Address(remote), Number(3), Number(2)), Number(4), Number(5), Number(6), Number(7)),
            // iOS 18 sends eleven fields. Flows without TCP metrics carry nulls at positions 4..8.
            2 or 2L or 2UL when fields.Count >= 11 => new NetworkConnectionUpdated(Number(0), Number(1), Number(2), Number(3),
                Optional(4), Optional(6), Rtt(7), Rtt(8), Number(9), Number(10)) { OutOfOrderRx = Optional(5) },
            2 or 2L or 2UL when fields.Count == 10 => new NetworkConnectionUpdated(Number(0), Number(1), Number(2), Number(3),
                Optional(4), Optional(5), Rtt(6), Rtt(7), Number(8), Number(9)),
            _ => null,
        };
    }

    public async IAsyncEnumerable<DeviceNetworkEvent> WatchNetworkEventsAsync([EnumeratorCancellation] CancellationToken token = default)
    {
        uint channel = await OpenChannelAsync("com.apple.instruments.server.services.networking", token).ConfigureAwait(false);
        var inbox = dtx.Subscribe(channel, capacity: 1024);
        try
        {
            await dtx.InvokeAsync(channel, "startMonitoring", expectsReply: false, cancellationToken: token).ConfigureAwait(false);
            await foreach (var message in inbox.ReadAllAsync(token).ConfigureAwait(false))
            {
                if (DecodeNetworkEvent(message.Payload) is { } item) yield return item;
            }
        }
        finally
        {
            dtx.Unsubscribe(channel);
            using var end = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await dtx.InvokeAsync(channel, "stopMonitoring", cancellationToken: end.Token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
            finally { await CloseChannelAsync(channel).ConfigureAwait(false); }
        }
    }

    private static DeviceConnectionEndpoint Address(byte[] bytes)
    {
        if (bytes.Length < 4) throw new InvalidDataException("Truncated Instruments socket address.");
        string? ip = bytes[0] switch
        {
            16 when bytes.Length >= 16 => new IPAddress(bytes.AsSpan(4, 4)).ToString(),
            28 when bytes.Length >= 28 => new IPAddress(bytes.AsSpan(8, 16)).ToString(),
            _ => null
        };
        return new(ip, BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(2)));
    }
}
