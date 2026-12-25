namespace iMobileDevice.Managed.Dvt;

using System.Runtime.CompilerServices;
using iMobileDevice.Managed.Plist;

public abstract record ProcessEvent(int ProcessId);
public sealed record ProcessOutput(int ProcessId, string Text, object? Timestamp) : ProcessEvent(ProcessId);
public sealed record ProcessExit(int ProcessId, int? ExitCode, int? Signal) : ProcessEvent(ProcessId);

public sealed partial class DvtClient
{
    public Task KillProcessAsync(int pid, CancellationToken token = default) => SignalProcessAsync(pid, 9, token);

    public Task<bool> IsProcessDebuggableAsync(int pid, CancellationToken token = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pid);
        return QueryAsync<bool>(ProcessControlService, "isPidDebuggable:", token, pid);
    }

    public Task SuspendProcessAsync(int pid, CancellationToken token = default) => SetProcessStateAsync(pid, "suspendPid:", token);
    public Task ResumeProcessAsync(int pid, CancellationToken token = default) => SetProcessStateAsync(pid, "resumePid:", token);

    private async Task SetProcessStateAsync(int pid, string selector, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pid);
        await using var control = await DtxService.OpenAsync(this, ProcessControlService, token: token).ConfigureAwait(false);
        await control.InvokeAsync(selector, [DtxAuxArg.Archived(pid)], token).ConfigureAwait(false);
    }

    public async IAsyncEnumerable<ProcessEvent> WatchProcessEventsAsync(int pid, [EnumeratorCancellation] CancellationToken token = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pid);
        await using var control = await DtxService.OpenAsync(this, ProcessControlService, token: token).ConfigureAwait(false);
        DtxAuxArg[] args = [DtxAuxArg.Archived(pid)];
        await control.InvokeAsync("startObservingPid:", args, token).ConfigureAwait(false);
        try
        {
            await foreach (var message in control.Messages(token).ConfigureAwait(false))
            {
                var values = message.Auxiliary;
                if (values.Count < 3) continue;
                if (message.Payload is "outputReceived:fromProcess:atTime:" && values[0] is string text && Convert.ToInt32(values[1]) == pid)
                    yield return new ProcessOutput(pid, text, values[2]);
                if (message.Payload is "processWithPID:terminatedWithExitCode:orCrashingSignal:" && Convert.ToInt32(values[0]) == pid)
                {
                    yield return new ProcessExit(pid, values[1] == null ? null : Convert.ToInt32(values[1]),
                        values[2] == null ? null : Convert.ToInt32(values[2]));
                    yield break;
                }
            }
        }
        finally
        {
            using var end = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await control.InvokeAsync("stopObservingPid:", args, end.Token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
        }
    }

    public Task<string> GetExecutableNameAsync(int pid, CancellationToken token = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pid);
        return QueryAsync<string>(DeviceInfoService, "execnameForPid:", token, pid);
    }

    private static bool IsUnsupportedSelector(InvalidOperationException ex) =>
        ex.Message.Contains("unrecognized selector", StringComparison.OrdinalIgnoreCase) ||
        ex.Message.Contains("does not respond to the selector", StringComparison.OrdinalIgnoreCase);

    /// <summary>Request the optional Instruments systemInformation selector.</summary>
    public async Task<object> GetSystemInformationAsync(CancellationToken token = default)
    {
        try { return await QueryAsync<object>(DeviceInfoService, "systemInformation", token).ConfigureAwait(false); }
        catch (InvalidOperationException ex) when (IsUnsupportedSelector(ex))
        {
            throw new NotSupportedException("This device does not expose Instruments systemInformation. Use GetDeviceInformationAsync for the available fields.", ex);
        }
    }
    public Task<object> GetHardwareInformationAsync(CancellationToken token = default) => QueryAsync<object>(DeviceInfoService, "hardwareInformation", token);
    public Task<object> GetNetworkInformationAsync(CancellationToken token = default) => QueryAsync<object>(DeviceInfoService, "networkInformation", token);
    public Task<string> GetKernelNameAsync(CancellationToken token = default) => QueryAsync<string>(DeviceInfoService, "machKernelName", token);
    public Task<object> GetMachTimeInfoAsync(CancellationToken token = default) => QueryAsync<object>(DeviceInfoService, "machTimeInfo", token);

    public async Task<PlistDictionary?> GetPerformanceDatabaseAsync(CancellationToken token = default)
    {
        await using var info = await DtxService.OpenAsync(this, DeviceInfoService, token: token).ConfigureAwait(false);
        var response = await info.InvokeAsync("kpepDatabase", token: token).ConfigureAwait(false);
        return response.Payload switch
        {
            null => null,
            byte[] bytes => PlistSerializer.Parse(bytes).AsDictionary(),
            _ => throw new InvalidDataException("Invalid KPEP database."),
        };
    }

    public async Task<IReadOnlyList<string>> GetSysmonAttributesAsync(bool system, CancellationToken token = default)
    {
        var items = await QueryAsync<List<object?>>(DeviceInfoService, system ? "sysmonSystemAttributes" : "sysmonProcessAttributes", token).ConfigureAwait(false);
        return items.Select(v => v as string ?? throw new InvalidDataException("Invalid system monitor attribute.")).ToArray();
    }
}
