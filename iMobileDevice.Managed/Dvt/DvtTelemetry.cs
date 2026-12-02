namespace iMobileDevice.Managed.Dvt;

using System.Runtime.CompilerServices;
using iMobileDevice.Managed.Plist;
using Map = System.Collections.Generic.Dictionary<string, object?>;

public sealed partial class DvtClient
{
    private const string Conditions = "com.apple.instruments.server.services.ConditionInducer";
    public Task<List<object?>> ListConditionsAsync(CancellationToken token = default) =>
        QueryAsync<List<object?>>(Conditions, "availableConditionInducers", token);
    public async Task ClearConditionAsync(CancellationToken token = default)
    {
        uint channel = await OpenChannelAsync(Conditions, token).ConfigureAwait(false);
        try { await dtx.InvokeAsync(channel, "disableActiveCondition", expectsReply: false, cancellationToken: token).ConfigureAwait(false); }
        finally { await CloseChannelAsync(channel).ConfigureAwait(false); }
    }
    public async Task HoldConditionAsync(string profile, CancellationToken token = default)
    {
        uint channel = await OpenChannelAsync(Conditions, token).ConfigureAwait(false);
        try
        {
            var result = await dtx.InvokeAsync(channel, "availableConditionInducers", cancellationToken: token).ConfigureAwait(false);
            var groups = result.Payload as List<object?> ?? throw new InvalidDataException("Missing condition groups.");
            var group = groups.OfType<Map>().FirstOrDefault(g => g.GetValueOrDefault("profiles") is List<object?> options &&
                options.OfType<Map>().Any(p => Equals(p.GetValueOrDefault("identifier"), profile)));
            if (group?.GetValueOrDefault("identifier") is not string name) throw new ArgumentException($"Unknown condition profile: {profile}.");
            await dtx.InvokeAsync(channel, "enableConditionWithIdentifier:profileIdentifier:",
                [DtxAuxArg.Archived(name), DtxAuxArg.Archived(profile)], cancellationToken: token).ConfigureAwait(false);
            await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
        }
        finally { await CloseChannelAsync(channel).ConfigureAwait(false); }
    }

    public async Task<Map> GetDeviceInformationAsync(CancellationToken token = default)
    {
        uint channel = await OpenChannelAsync(DeviceInfoService, token).ConfigureAwait(false);
        try
        {
            async Task<object?> Get(string selector) => (await dtx.InvokeAsync(channel, selector, cancellationToken: token).ConfigureAwait(false)).Payload;
            var info = new Map { ["hardware"] = await Get("hardwareInformation"), ["network"] = await Get("networkInformation"),
                ["kernel-name"] = await Get("machKernelName"), ["kpep-database"] = await Get("kpepDatabase") is byte[] bytes ? NsKeyedArchiver.Unarchive(bytes) : null };
            try { info["system"] = await Get("systemInformation"); }
            catch (InvalidOperationException ex) when (ex.Message.Contains("unrecognized selector", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("does not respond to the selector", StringComparison.OrdinalIgnoreCase)) { }
            return info;
        }
        finally { await CloseChannelAsync(channel).ConfigureAwait(false); }
    }

    public IAsyncEnumerable<object?> WatchGraphicsAsync(CancellationToken token = default) => WatchEventsAsync(true, token);
    public IAsyncEnumerable<object?> WatchNotificationsAsync(CancellationToken token = default) => WatchEventsAsync(false, token);

    private async IAsyncEnumerable<object?> WatchEventsAsync(bool graphics, [EnumeratorCancellation] CancellationToken token)
    {
        uint channel = await OpenChannelAsync("com.apple.instruments.server.services." + (graphics ? "graphics.opengl" : "mobilenotifications"), token).ConfigureAwait(false);
        var inbox = dtx.Subscribe(channel);
        async Task SetNotifications(bool state, CancellationToken ct)
        {
            foreach (string method in new[] { "setApplicationStateNotificationsEnabled:", "setMemoryNotificationsEnabled:" })
                await dtx.InvokeAsync(channel, method, [DtxAuxArg.Archived(state)], expectsReply: false, ct).ConfigureAwait(false);
        }
        try
        {
            if (graphics) await dtx.InvokeAsync(channel, "startSamplingAtTimeInterval:", [DtxAuxArg.Archived(0.0)], cancellationToken: token).ConfigureAwait(false);
            else await SetNotifications(true, token).ConfigureAwait(false);
            await foreach (var message in inbox.ReadAllAsync(token).ConfigureAwait(false))
                yield return (message.Flags & 0xff) == 2 ? new object?[] { message.Payload, message.Auxiliary } : message.Payload;
        }
        finally
        {
            dtx.Unsubscribe(channel);
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                if (graphics) await dtx.InvokeAsync(channel, "stopSampling", expectsReply: false, cancellationToken: cleanup.Token).ConfigureAwait(false);
                else await SetNotifications(false, cleanup.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
            finally { await CloseChannelAsync(channel).ConfigureAwait(false); }
        }
    }

    public async IAsyncEnumerable<object?> WatchFramesPerSecondAsync([EnumeratorCancellation] CancellationToken token = default)
    {
        bool first = true;
        await foreach (var item in WatchGraphicsAsync(token).ConfigureAwait(false))
        {
            if (item is not Map sample) continue;
            if (first) { first = false; continue; }
            yield return sample["CoreAnimationFramesPerSecond"];
        }
    }

    public IAsyncEnumerable<object?> WatchEnergyAsync(IEnumerable<int> pids, CancellationToken token = default) =>
        WatchGaugeAsync(pids, false, 0, token);
    public IAsyncEnumerable<object?> WatchNetworkStatisticsAsync(IEnumerable<int> pids, int intervalMilliseconds = 1000, CancellationToken token = default) =>
        WatchGaugeAsync(pids, true, intervalMilliseconds, token);

    private async IAsyncEnumerable<object?> WatchGaugeAsync(IEnumerable<int> pids, bool network, int interval,
        [EnumeratorCancellation] CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(interval);
        var ids = pids.Cast<object?>().ToArray();
        if (ids.Length == 0) throw new ArgumentException("Provide at least one PID.", nameof(pids));
        uint channel = await OpenChannelAsync("com.apple.xcode.debug-gauge-data-providers." + (network ? "NetworkStatistics" : "Energy"), token).ConfigureAwait(false);
        var pidArgument = DtxAuxArg.Archived(ids);
        Task<DtxMessage> Sample() => dtx.InvokeAsync(channel, "sampleAttributes:forPIDs:", [DtxAuxArg.Archived(new Map()), pidArgument], cancellationToken: token);
        try
        {
            if (!network) await dtx.InvokeAsync(channel, "stopSamplingForPIDs:", [pidArgument], false, token).ConfigureAwait(false);
            await dtx.InvokeAsync(channel, "startSamplingForPIDs:", [pidArgument], network, token).ConfigureAwait(false);
            if (network) await Sample().ConfigureAwait(false);
            while (true)
            {
                if (network) await Task.Delay(interval, token).ConfigureAwait(false);
                var payload = (await Sample().ConfigureAwait(false)).Payload;
                if (!network) { yield return payload; continue; }
                if (payload == null) continue;
                if (payload is not Map processes) throw new InvalidDataException("Invalid network statistics sample.");
                foreach (var record in processes.Values.OfType<Map>())
                {
                    if (record.GetValueOrDefault("time") is Map date && date.GetValueOrDefault("NS.time") is double t)
                        record["time"] = PlistDate.AppleEpoch.AddSeconds(t);
                    yield return record;
                }
            }
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await dtx.InvokeAsync(channel, "stopSamplingForPIDs:", [pidArgument], network, cleanup.Token).ConfigureAwait(false); }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
            finally { await CloseChannelAsync(channel).ConfigureAwait(false); }
        }
    }
}
