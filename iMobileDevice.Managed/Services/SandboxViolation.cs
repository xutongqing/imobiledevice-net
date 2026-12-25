namespace iMobileDevice.Managed.Services;

using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

/// <summary>A denial attributed to the process named by the kernel, not the log writer.</summary>
public sealed record SandboxViolation(DateTimeOffset Timestamp, int Pid, string Process, int Code, string Operation, string Argument)
{
    public string Policy { get; init; } = "Sandbox";
    public int Duplicates { get; init; }
    public string? ArgumentName { get; init; }

    private static readonly Regex Denial = new(
        @"^\s*(?:(?<count>\d+) duplicate reports? for\s+)?(?:(?<policy>[^:()\r\n]+):\s*)?(?<process>[^()\r\n]+)\((?<pid>[0-9]+)\)\s+deny\((?<code>[0-9]+)\)\s+(?<operation>\S+)(?:\s+(?<argument>.*))?",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public static SandboxViolation? Parse(string message, DateTimeOffset timestamp)
    {
        var hit = Denial.Match(message);
        if (!hit.Success || !int.TryParse(hit.Groups["pid"].Value, out int pid) || !int.TryParse(hit.Groups["code"].Value, out int code)) return null;
        return new(timestamp, pid, hit.Groups["process"].Value.Trim(), code, hit.Groups["operation"].Value, hit.Groups["argument"].Value)
        {
            Policy = hit.Groups["policy"].Success ? hit.Groups["policy"].Value.Trim() : "Sandbox",
            Duplicates = int.TryParse(hit.Groups["count"].Value, out int count) ? count : 0,
        };
    }

    public static async IAsyncEnumerable<SandboxViolation> WatchAsync(OsTraceClient trace, int? pid = null, string? process = null,
        [EnumeratorCancellation] CancellationToken token = default)
    {
        await foreach (var log in trace.WatchSyslogAsync(cancellationToken: token).ConfigureAwait(false))
        {
            if (log.Subsystem != "com.apple.sandbox.reporting" || log.Category != "violation") continue;
            if (Parse(log.Message, log.Timestamp) is { } item && (pid == null || pid == -1 || item.Pid == pid) &&
                (process == null || process == item.Process)) yield return item;
        }
    }
}
