namespace iMobileDevice.Managed.Recovery;

using iMobileDevice.Managed.RemoteXpc;
using Map = System.Collections.Generic.Dictionary<string, object?>;

/// <summary>Paired RSD client for the device's restoreserviced service.</summary>
public sealed class RemoteRestoreService : IAsyncDisposable
{
    private readonly RemoteXpcConnection connection;
    private readonly SemaphoreSlim requests = new(1);
    private RemoteRestoreService(RemoteXpcConnection connection) => this.connection = connection;

    public static async Task<RemoteRestoreService> ConnectAsync(RemoteServiceDiscoveryClient rsd, CancellationToken token = default) =>
        new(await rsd.OpenMessageServiceAsync("com.apple.RestoreRemoteServices.restoreserviced", token).ConfigureAwait(false));

    public async Task<Map> GetDeviceSidePreflightInfoAsync(Map? payload = null, CancellationToken token = default)
    {
        var command = new Map { ["command"] = "getdevicesidepreflightinfo" };
        if (payload != null) command["payload"] = payload;
        var reply = await ExchangeAsync(command, "preflightinfo", token).ConfigureAwait(false);
        return reply.GetValueOrDefault("preflightinfo") as Map ?? throw new InvalidDataException("The device returned no preflight information.");
    }

    public Task<Map> GetPreflightInfoAsync(CancellationToken token = default) => ExchangeAsync(new() { ["command"] = "getpreflightinfo" }, null, token);
    public Task<Map> GetNoncesAsync(CancellationToken token = default) => ExchangeAsync(new() { ["command"] = "getnonces" }, null, token);
    public Task<Map> GetAppParametersAsync(CancellationToken token = default) => ExchangeAsync(new() { ["command"] = "getappparameters" }, "success", token);
    public Task EnterRecoveryAsync(CancellationToken token = default) => ExchangeAsync(new() { ["command"] = "recovery" }, "success", token);
    public Task RebootAsync(CancellationToken token = default) => ExchangeAsync(new() { ["command"] = "reboot" }, "success", token);
    public Task DelayRecoveryImageAsync(CancellationToken token = default) => ExchangeAsync(new() { ["command"] = "delayrecoveryimage" }, "success", token);
    public Task<Map> SetRestoreLanguageAsync(string language, CancellationToken token = default) =>
        ExchangeAsync(new() { ["command"] = "restorelang", ["argument"] = language }, null, token);

    private bool interrupted;
    private async Task<Map> ExchangeAsync(Map request, string? expected, CancellationToken token)
    {
        await requests.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (interrupted) throw new IOException("Reconnect to restoreserviced after an interrupted request.");
            interrupted = true;
            await connection.SendAsync(request, cancellationToken: token).ConfigureAwait(false);
            var reply = await connection.ReadServiceMessageAsync(token).ConfigureAwait(false);
            interrupted = false;
            if (expected != null && reply.GetValueOrDefault("result") as string != expected)
                throw new IOException($"The device declined {request["command"]}: {reply.GetValueOrDefault("result")}.");
            return reply;
        }
        finally { requests.Release(); }
    }

    public ValueTask DisposeAsync() => connection.DisposeAsync();
}
