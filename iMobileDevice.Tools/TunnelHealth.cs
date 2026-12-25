namespace iMobileDevice.Tools;

using System.Text.Json;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.RemoteXpc;
using iMobileDevice.Managed.Services;

internal static partial class TunnelDaemon
{
    internal sealed class Probe
    {
        private readonly object gate = new();
        private string status = "unchecked";
        private long next, last;
        private int failures;
        private Dictionary<string, object?> fields = new();
        internal JsonElement Info
        {
            get
            {
                lock (gate)
                    return JsonSerializer.SerializeToElement(new Dictionary<string, object?>(fields)
                    {
                        ["status"] = status,
                        ["checked-seconds-ago"] = last == 0 ? null : (Environment.TickCount64 - last) / 1000
                    });
            }
        }

        internal void Request(Route route, CancellationToken token)
        {
            lock (gate)
            {
                if (status == "checking" || Environment.TickCount64 < next) return;
                status = "checking";
            }
            _ = InspectAsync(route, token);
        }

        private async Task InspectAsync(Route route, CancellationToken token)
        {
            bool success = false;
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(10));
                var ct = deadline.Token;
                await using var rsd = await RemoteServiceDiscoveryClient.ConnectTunnelAsync(
                    new(route.Id, route.Host, route.Port, route.Name, new()), route.Origin != null, route.Open, ct);
                Program.CheckIdentity(route.Id, rsd.UniqueDeviceId);
                success = true;
                string? name = null;
                bool? developer = null, mounted = null;
                try
                {
                    await using var client = await LockdownClient.ConnectRemoteAsync(rsd, ct);
                    name = await client.GetStringValueAsync("DeviceName", cancellationToken: ct);
                }
                catch (Exception) { /* Optional service. RSD already answered. */ }
                var mounter = new MobileImageMounterClient(rsd);
                try { developer = await mounter.GetDeveloperModeStatusAsync(ct); } catch (Exception) { }
                try { mounted = await mounter.IsMountedAsync("Personalized", ct); } catch (Exception) { }
                lock (gate) fields = new()
                {
                    ["udid"] = rsd.UniqueDeviceId, ["display-name"] = name,
                    ["product-type"] = rsd.ProductType, ["product-version"] = rsd.OsVersion,
                    ["build-version"] = rsd.PeerProperties.GetValueOrDefault("BuildVersion"),
                    ["developer-mode"] = developer, ["ddi-mounted"] = mounted
                };
            }
            catch (Exception) { /* Retain the last known details and never evict the route. */ }
            finally
            {
                lock (gate)
                {
                    last = Environment.TickCount64;
                    status = success ? "responding" : "not-responding";
                    failures = success ? 0 : Math.Min(7, failures + 1);
                    next = last + (success ? 60000 : Math.Min(300000, 2500 << failures));
                }
            }
        }
    }
}
