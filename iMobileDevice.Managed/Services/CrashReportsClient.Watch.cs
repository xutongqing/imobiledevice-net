namespace iMobileDevice.Managed.Services;

using System.Runtime.CompilerServices;
using System.Text.Json;
using iMobileDevice.Managed.Afc;
using iMobileDevice.Managed.Lockdown;

public sealed partial class CrashReportsClient
{
    public async IAsyncEnumerable<IpsCrashReport> WatchReportsAsync(LockdownClient lockdown, string? name = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await using var trace = await OsTraceClient.ConnectAsync(lockdown, cancellationToken).ConfigureAwait(false);
        await foreach (var entry in trace.WatchSyslogAsync(cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            if (entry.ProcessName != "osanalyticshelper" || entry.ImageName != "OSAnalytics" ||
                !entry.Message.StartsWith("Saved type ", StringComparison.Ordinal)) continue;
            var filename = Path.GetFileName(entry.Message.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[^1]);
            if (Path.GetExtension(filename) is not (".ips" or ".panic") || filename.Contains('\\')) continue;
            IpsCrashReport? report = null;
            while (report == null)
            {
                try
                {
                    string raw = await ReadReportTextAsync("/" + filename, cancellationToken).ConfigureAwait(false);
                    if (IsCompleteReport(raw)) report = IpsCrashReport.Parse(raw, filename);
                }
                catch (AfcException ex) when (ex.ErrorCode == AfcErrorCode.ObjectNotFound) { }
                if (report == null) await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }
            if (name == null || name == report.AppName) yield return report;
        }
    }

    internal static bool IsCompleteReport(string raw)
    {
        string text = raw.Trim();
        if (text.Length == 0) return false;
        if (text[0] != '{') return true;
        // IPS files may contain a JSON header followed by a second JSON document.
        try
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(text);
            var reader = new Utf8JsonReader(bytes);
            using var first = JsonDocument.ParseValue(ref reader);
            var rest = bytes.AsMemory(checked((int)reader.BytesConsumed));
            if (rest.Length == 0) return true;
            using var body = JsonDocument.Parse(rest);
            return true;
        }
        catch (JsonException) { return false; }
    }

    private const string SysdiagnoseDir = "/DiagnosticLogs/sysdiagnose";
    internal static string? SysdiagnoseArchiveName(string entry)
    {
        if (entry.Contains('/') || entry.Contains('\\') || !entry.Contains("IN_PROGRESS_", StringComparison.Ordinal)) return null;
        string? suffix = entry.EndsWith(".tar.gz", StringComparison.Ordinal) ? ".tar.gz" : entry.EndsWith(".tmp", StringComparison.Ordinal) ? ".tmp" : null;
        return suffix == null ? null : entry[..^suffix.Length].Replace("IN_PROGRESS_", "", StringComparison.Ordinal) + ".tar.gz";
    }

    /// <summary>Waits for a user-triggered sysdiagnose and copies the completed archive to a file or directory.</summary>
    public async Task PullNewSysdiagnoseAsync(LockdownClient lockdown, string destination, bool erase = false, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (timeout.HasValue) deadline.CancelAfter(timeout.Value);
        var token = deadline.Token;
        try
        {
            const string stopped = "com.apple.sysdiagnose.sysdiagnoseStopped";
            await using var notifications = await NotificationProxyClient.ConnectAsync(lockdown, cancellationToken: token).ConfigureAwait(false);
            await notifications.ObserveAsync(stopped, token).ConfigureAwait(false);
            string? path = null;
            while (path == null)
            {
                try
                {
                    foreach (var entry in await afc.ReadDirectoryAsync(SysdiagnoseDir, token).ConfigureAwait(false))
                    {
                        if (SysdiagnoseArchiveName(entry) is not { } archive) continue;
                        var info = await afc.GetFileInfoAsync(SysdiagnoseDir + "/" + entry, token).ConfigureAwait(false);
                        var now = await lockdown.GetDateAsync(token).ConfigureAwait(false);
                        if (info.ModifyTime is { } modified && now - modified < TimeSpan.FromMinutes(10))
                        { path = SysdiagnoseDir + "/" + archive; break; }
                    }
                }
                catch (AfcException ex) when (ex.ErrorCode == AfcErrorCode.ObjectNotFound) { }
                if (path == null) await Task.Delay(100, token).ConfigureAwait(false);
            }
            await foreach (var notification in notifications.WatchAsync(token).ConfigureAwait(false))
            {
                if (notification != stopped) continue;
                await Task.Delay(TimeSpan.FromSeconds(3), token).ConfigureAwait(false);
                await PullAsync(path, destination, cancellationToken: token).ConfigureAwait(false);
                if (erase) await afc.RemovePathAsync(path, token).ConfigureAwait(false);
                return;
            }
            throw new EndOfStreamException("Notification proxy disconnected before sysdiagnose completed.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        { throw new TimeoutException("Timed out waiting for the sysdiagnose archive."); }
    }
}
