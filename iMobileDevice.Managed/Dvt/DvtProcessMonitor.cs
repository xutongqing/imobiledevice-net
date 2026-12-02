namespace iMobileDevice.Managed.Dvt;

using System.Globalization;
using System.Runtime.CompilerServices;
using iMobileDevice.Managed.Plist;

/// <summary>A process reported by Instruments deviceinfo.</summary>
public sealed record DeviceProcess(int ProcessId, string Name)
{
    /// <summary>Application bundle identifier when supplied by Instruments.</summary>
    public string? BundleIdentifier { get; init; }
    public DateTimeOffset? StartDate { get; init; }
    public IReadOnlyDictionary<string, object?>? Attributes { get; init; }

    internal static DeviceProcess FromFields(Dictionary<string, object?> fields)
    {
        if (fields.GetValueOrDefault("pid") is not long pid || fields.GetValueOrDefault("name") is not string name)
            throw new InvalidDataException("Instruments returned an invalid process entry.");
        DateTimeOffset? start = fields.GetValueOrDefault("startDate") switch
        {
            DateTimeOffset date => date,
            Dictionary<string, object?> archive when archive.GetValueOrDefault("NS.time") is double seconds =>
                PlistDate.AppleEpoch.AddSeconds(seconds),
            double seconds => DateTimeOffset.UnixEpoch.AddSeconds(seconds),
            long seconds => DateTimeOffset.FromUnixTimeSeconds(seconds),
            _ => null,
        };
        return new(checked((int)pid), name)
        {
            BundleIdentifier = fields.GetValueOrDefault("bundleIdentifier") as string,
            StartDate = start,
            Attributes = fields,
        };
    }
}

/// <summary>CPU usage in percent of one core and physical footprint in bytes. Missing measurements are null.</summary>
public sealed record ProcessMeasurement(int ProcessId, string? Name, double? CpuPercent, long? PhysicalFootprintBytes);

public sealed partial class DvtClient
{
    private long droppedProcessMessages;

    /// <summary>Number of sysmontap messages evicted from full local queues on this client.</summary>
    public long DroppedProcessMessages => Interlocked.Read(ref droppedProcessMessages);

    /// <summary>Lists the processes currently reported by the selected device.</summary>
    public async Task<IReadOnlyList<DeviceProcess>> ListProcessesAsync(CancellationToken cancellationToken = default)
    {
        uint channel = await OpenChannelAsync("com.apple.instruments.server.services.deviceinfo", cancellationToken).ConfigureAwait(false);
        try
        {
            var reply = await dtx.InvokeAsync(channel, "runningProcesses", cancellationToken: cancellationToken).ConfigureAwait(false);
            if (reply.Payload is not List<object?> rows)
            {
                throw new InvalidDataException("Instruments returned an invalid runningProcesses list.");
            }

            var processes = new List<DeviceProcess>(rows.Count);
            foreach (var row in rows)
            {
                if (row is not Dictionary<string, object?> fields)
                    throw new InvalidDataException("Instruments returned an invalid process entry.");
                processes.Add(DeviceProcess.FromFields(fields));
            }
            return processes;
        }
        finally
        {
            await CloseChannelAsync(channel).ConfigureAwait(false);
        }
    }

    /// <summary>Streams batches of process measurements after the initial CPU warmup.</summary>
    /// <remarks>Each batch includes the PIDs reported for that interval. Slow readers can miss batches.
    /// Cancel or dispose the enumerator to stop sampling. Transport failures end the stream with an exception.</remarks>
    public async IAsyncEnumerable<IReadOnlyList<ProcessMeasurement>> WatchProcessesAsync(
        int intervalMilliseconds = 1000, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var rows in WatchRowsAsync(DefaultProcessAttributes, ["vmUsedCount"], intervalMilliseconds, true, cancellationToken).ConfigureAwait(false))
            yield return ToMeasurements(rows);
    }

    private static readonly string[] DefaultProcessAttributes = ["name", "cpuUsage", "physFootprint", "pid"];

    /// <summary>Uses the attribute names and ordering supplied by this Instruments version.</summary>
    public async IAsyncEnumerable<IReadOnlyList<Dictionary<string, object?>>> WatchProcessAttributesAsync(
        int intervalMilliseconds = 1000, bool skipFirst = true, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var (process, system) = await GetAttributeNamesAsync(cancellationToken).ConfigureAwait(false);
        await foreach (var rows in WatchRowsAsync(process, system, intervalMilliseconds, skipFirst, cancellationToken).ConfigureAwait(false))
            yield return rows;
    }

    private async Task<(string[] Process, string[] System)> GetAttributeNamesAsync(CancellationToken token)
    {
        uint info = await OpenChannelAsync(DeviceInfoService, token).ConfigureAwait(false);
        try { return (await GetNames("sysmonProcessAttributes").ConfigureAwait(false), await GetNames("sysmonSystemAttributes").ConfigureAwait(false)); }
        finally { await CloseChannelAsync(info).ConfigureAwait(false); }

        async Task<string[]> GetNames(string selector)
        {
            var message = await dtx.InvokeAsync(info, selector, cancellationToken: token).ConfigureAwait(false);
            if (message.Payload is not List<object?> names || names.Any(v => v is not string))
                throw new InvalidDataException($"Unexpected Instruments response to {selector}.");
            return names.Cast<string>().ToArray();
        }
    }

    public async Task<IReadOnlyDictionary<string, object?>> GetSystemMetricsAsync(CancellationToken token = default)
    {
        var (process, system) = await GetAttributeNamesAsync(token).ConfigureAwait(false);
        Dictionary<string, object?>? counters = null, cpu = null;
        bool warmup = true;
        await foreach (var payload in WatchPayloadsAsync(process, system, 1000, token).ConfigureAwait(false))
        {
            foreach (var row in SampleRows(payload))
            {
                if (counters == null && row.GetValueOrDefault("System") is List<object?> values)
                {
                    if (values.Count != system.Length) throw new InvalidDataException("Mismatched system attribute count.");
                    counters = system.Zip(values).ToDictionary(kv => kv.First, kv => kv.Second);
                }
                if (row.GetValueOrDefault("SystemCPUUsage") is Dictionary<string, object?> metrics)
                {
                    if (warmup) warmup = false;
                    else cpu = new(metrics) { ["CPUCount"] = row["CPUCount"], ["EnabledCPUs"] = row["EnabledCPUs"] };
                }
                if (counters != null && cpu != null)
                {
                    foreach (var (key, value) in cpu) counters[key] = value;
                    return counters;
                }
            }
        }
        throw new EndOfStreamException("No complete system metrics sample.");
    }

    private async IAsyncEnumerable<IReadOnlyList<Dictionary<string, object?>>> WatchRowsAsync(string[] process, string[] system,
        int intervalMilliseconds, bool skipFirst, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        bool warmup = skipFirst;
        await foreach (var payload in WatchPayloadsAsync(process, system, intervalMilliseconds, cancellationToken).ConfigureAwait(false))
            foreach (var snapshot in DecodeRows(payload, process))
            {
                if (warmup) { warmup = false; continue; }
                cancellationToken.ThrowIfCancellationRequested();
                yield return snapshot;
            }
    }

    private async IAsyncEnumerable<object?> WatchPayloadsAsync(string[] process, string[] system, int intervalMilliseconds,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(intervalMilliseconds, 1);
        uint channel = await OpenChannelAsync("com.apple.instruments.server.services.sysmontap", cancellationToken).ConfigureAwait(false);
        var inbox = dtx.Subscribe(channel, _ => Interlocked.Increment(ref droppedProcessMessages));
        try
        {
            var config = new Dictionary<string, object?>
            {
                ["ur"] = intervalMilliseconds,
                ["sampleInterval"] = (long)intervalMilliseconds * 1_000_000,
                ["bm"] = 0,
                ["cpuUsage"] = true,
                ["physFootprint"] = true,
                ["procAttrs"] = process,
                ["sysAttrs"] = system,
            };
            await dtx.InvokeAsync(channel, "setConfig:", new[] { DtxAuxArg.Archived(config) }, false, cancellationToken).ConfigureAwait(false);
            await dtx.InvokeAsync(channel, "start", expectsReply: false, cancellationToken: cancellationToken).ConfigureAwait(false);
            await foreach (var message in inbox.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return message.Payload;
            }
        }
        finally
        {
            dtx.Unsubscribe(channel);
            await CloseChannelAsync(channel, stopSampling: true).ConfigureAwait(false);
        }
    }

    internal async Task CloseChannelAsync(uint channel, bool stopSampling = false)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            if (stopSampling)
            {
                await dtx.InvokeAsync(channel, "stop", expectsReply: false, cancellationToken: timeout.Token).ConfigureAwait(false);
            }
            await dtx.InvokeAsync(0, "_channelCanceled:", new[] { DtxAuxArg.Int32((int)channel) }, false, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // A disconnected device cannot acknowledge further channel cleanup.
        }
    }

    internal static IEnumerable<IReadOnlyList<ProcessMeasurement>> DecodeProcessSnapshots(object? payload)
        => DecodeRows(payload, DefaultProcessAttributes).Select(ToMeasurements);

    private static IReadOnlyList<ProcessMeasurement> ToMeasurements(IReadOnlyList<Dictionary<string, object?>> rows) =>
        rows.Select(row => new ProcessMeasurement(Convert.ToInt32(row["pid"]), row["name"] as string,
            row["cpuUsage"] is null ? null : Convert.ToDouble(row["cpuUsage"], CultureInfo.InvariantCulture),
            row["physFootprint"] is null ? null : Convert.ToInt64(row["physFootprint"], CultureInfo.InvariantCulture))).ToArray();

    internal static IEnumerable<IReadOnlyList<Dictionary<string, object?>>> DecodeRows(object? payload, string[] attributes)
    {
        foreach (var fields in SampleRows(payload))
        {
            if (fields.GetValueOrDefault("Processes") is not Dictionary<string, object?> processes) continue;
            var sample = new List<Dictionary<string, object?>>(processes.Count);
            foreach (var (key, value) in processes)
            {
                if (!int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out int pid) || value is not List<object?> attrs || attrs.Count != attributes.Length)
                {
                    throw new InvalidDataException("Instruments returned an unexpected sysmontap process record.");
                }
                var process = new Dictionary<string, object?>(StringComparer.Ordinal);
                for (int i = 0; i < attributes.Length; i++) process.Add(attributes[i], attrs[i]);
                process["pid"] = (long)pid;
                sample.Add(process);
            }
            yield return sample;
        }
    }
    private static IEnumerable<Dictionary<string, object?>> SampleRows(object? payload)
    {
        if (payload is byte[] bytes) payload = NsKeyedArchiver.Unarchive(bytes);
        if (payload is Dictionary<string, object?> envelope && envelope.TryGetValue("DTTapMessagePlist", out var plist)) payload = plist;
        if (payload is Dictionary<string, object?> status && status.GetValueOrDefault("status") is long code && (code & 0x80000000) != 0)
            throw new InvalidDataException($"Instruments sysmontap error 0x{code:X8}: {status.GetValueOrDefault("notice")}");
        return (payload as List<object?>)?.OfType<Dictionary<string, object?>>() ?? [];
    }

}
