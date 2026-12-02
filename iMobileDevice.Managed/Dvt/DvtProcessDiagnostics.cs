namespace iMobileDevice.Managed.Dvt;

using System.Buffers.Binary;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;

public sealed record DeviceConnectionEndpoint(string? Address, ushort Port);
public sealed record DeviceNetworkConnection(DeviceConnectionEndpoint Local, DeviceConnectionEndpoint Remote, long ProcessId, long InterfaceIndex);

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
        uint channel = await OpenChannelAsync("com.apple.instruments.server.services.networking", token).ConfigureAwait(false);
        var inbox = dtx.Subscribe(channel, capacity: 1024);
        try
        {
            await dtx.InvokeAsync(channel, "startMonitoring", expectsReply: false, cancellationToken: token).ConfigureAwait(false);
            await foreach (var message in inbox.ReadAllAsync(token).ConfigureAwait(false))
            {
                if (message.Payload is not IReadOnlyList<object?> { Count: >= 2 } data || data[0] is not (1 or 1L or 1UL) ||
                    data[1] is not IReadOnlyList<object?> { Count: >= 8 } fields ||
                    fields[0] is not byte[] local || fields[1] is not byte[] remote) continue;
                yield return new(Address(local), Address(remote), Convert.ToInt64(fields[3]), Convert.ToInt64(fields[2]));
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
