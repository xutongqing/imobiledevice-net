namespace iMobileDevice.Managed.RemoteXpc;

using System.Text;
using Map = System.Collections.Generic.Dictionary<string, object?>;

/// <summary>Reads and replaces the contents of a named device pasteboard.</summary>
public sealed class CoreDevicePasteboard(RemoteServiceDiscoveryClient rsd)
{
    private static readonly string[] TextTypes = ["public.utf8-plain-text", "public.plain-text", "public.text"];
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private async Task<Map> ExchangeAsync(Map request, CancellationToken token)
    {
        await using var session = await rsd.OpenMessageServiceAsync("com.apple.coredevice.pasteboardservice", token).ConfigureAwait(false);
        await session.SendAsync(request, cancellationToken: token).ConfigureAwait(false);
        var reply = await session.ReadServiceMessageAsync(token).ConfigureAwait(false);
        if (!Equals(reply.GetValueOrDefault("command"), request["command"] + "_REPLY"))
            throw new InvalidDataException($"Unexpected pasteboard reply to {request["command"]}.");
        return reply;
    }

    public Task<Map> GetAsync(string name = "general", Map? dataPolicy = null, CancellationToken token = default) =>
        ExchangeAsync(new Map { ["command"] = "PULL", ["pasteboardName"] = name,
            ["dataPolicy"] = dataPolicy ?? new Map { ["allResolved"] = new Map() } }, token);

    public Task<Map> SetAsync(IEnumerable<Map> items, string name = "general", Map? sourceMetadata = null, CancellationToken token = default) =>
        ExchangeAsync(new Map { ["command"] = "SET", ["pasteboardName"] = name, ["items"] = items.ToArray(),
            ["sourceMetadata"] = sourceMetadata }, token);

    public Task<Map> SetTextAsync(string text, string name = "general", CancellationToken token = default)
    {
        byte[] data = Encoding.UTF8.GetBytes(text);
        var item = new Map { ["types"] = TextTypes, ["data"] = TextTypes.ToDictionary(t => t, t => (object?)new Map { ["data"] = data }) };
        return SetAsync([item], name, token: token);
    }

    public async Task<string?> GetTextAsync(string name = "general", CancellationToken token = default) =>
        ReadText(await GetAsync(name, token: token).ConfigureAwait(false));

    internal static string? ReadText(Map snapshot)
    {
        var board = snapshot.GetValueOrDefault("pasteboard") as Map ?? snapshot;
        if (board.GetValueOrDefault("items") is not List<object?> items) return null;
        foreach (var item in items.OfType<Map>())
        {
            if (item.GetValueOrDefault("data") is not Map representations) continue;
            foreach (string type in TextTypes)
            {
                if (representations.GetValueOrDefault(type) is not Map datum) continue;
                var value = datum.GetValueOrDefault("data");
                if (value is string { Length: > 0 } text) return text;
                if (value is byte[] { Length: > 0 } bytes)
                {
                    try { return StrictUtf8.GetString(bytes); }
                    catch (DecoderFallbackException) { continue; }
                }
            }
        }
        return null;
    }
}
