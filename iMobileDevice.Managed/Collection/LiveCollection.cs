namespace iMobileDevice.Managed.Collection;

using System.Text;
using System.Text.Json;
using iMobileDevice.Managed.Dvt;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.Services;
using iMobileDevice.Managed.Usbmuxd;

internal static class LiveCollection
{
    public static async Task ObserveAsync(CollectionWriter writer, CollectionRequest request, CancellationToken token)
    {
        using var window = CancellationTokenSource.CreateLinkedTokenSource(token);
        window.CancelAfter(TimeSpan.FromSeconds(request.ObserveSeconds));
        long dropped = 0;
        await Task.WhenAll(
            RecordAsync(writer, OsTraceClient.ServiceName, "syslog", request.ObserveSeconds, window.Token, token, async emit =>
            {
                await using var device = await LockdownClient.ConnectByUdidAsync(request.Udid,
                    connectionType: UsbmuxdConnectionType.Usb, cancellationToken: window.Token);
                await using var logs = await OsTraceClient.ConnectAsync(device, window.Token);
                await foreach (var log in logs.WatchSyslogAsync(cancellationToken: window.Token))
                    await emit("log", log);
            }),
            RecordAsync(writer, DvtClient.DtServiceHubName, "sysmontap", request.ObserveSeconds, window.Token, token, async emit =>
            {
                await using var dvt = await DvtClient.ConnectUsbAsync(request.Udid, window.Token);
                await emit("processes", await dvt.ListProcessesAsync(window.Token));
                try
                {
                    if (request.MonitorBundle is string bundle)
                    {
                        await foreach (var sample in dvt.WatchApplicationAsync(bundle, cancellationToken: window.Token))
                            await emit("app", new { bundle, sample, droppedMessages = dvt.DroppedProcessMessages });
                    }
                    else
                    {
                        await foreach (var sample in dvt.WatchProcessesAsync(cancellationToken: window.Token))
                            await emit("processBatch", new { sample, droppedMessages = dvt.DroppedProcessMessages });
                    }
                }
                finally
                {
                    dropped = dvt.DroppedProcessMessages;
                    await emit("queue", new { droppedMessages = dropped });
                }
            }, () => dropped));
    }

    internal static async Task RecordAsync(CollectionWriter writer, string service, string name, int seconds,
        CancellationToken window, CancellationToken user, Func<Func<string, object, Task>, Task> consume,
        Func<long>? countDropped = null)
    {
        var source = new CollectionEntry(service, name, "file");
        string? error = null;
        int observations = 0;
        await writer.CaptureAsync(source, async destination =>
        {
            using var lines = new StreamWriter(destination, new UTF8Encoding(false), leaveOpen: true);
            Task Emit(string kind, object data)
            {
                if (kind is "log" or "app" or "processBatch") observations++;
                return lines.WriteLineAsync(JsonSerializer.Serialize(
                    new { utc = DateTimeOffset.UtcNow, kind, data }, CollectionBundle.Json));
            }
            await Emit("start", new { seconds });
            try
            {
                await consume(Emit);
                if (!window.IsCancellationRequested) error = "Transport ended before the observation window closed.";
            }
            catch (OperationCanceledException) when (window.IsCancellationRequested) { }
            catch (Exception ex) when (ex is not OutOfMemoryException) { error = ex.Message; }
            if (user.IsCancellationRequested) error = "Observation cancelled.";
            if (observations == 0) error ??= "No observations arrived within the requested window.";
            long dropped = countDropped?.Invoke() ?? 0;
            if (dropped > 0) error = $"{error} Local queue dropped {dropped} messages.".TrimStart();
            await Emit("end", new { observations, droppedMessages = dropped, error });
        });
        if (error != null) writer.Record(source with { Kind = "error", Error = error });
    }
}
