namespace iMobileDevice.Managed.Recovery;

using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.Services;

public sealed record FirmwareTicketBatch(PlistDictionary Response, bool UsedPeripheralRequests);

public static partial class FirmwareSigning
{
    /// <summary>Apply matching build manifest RestoreRequestRules to a detached component.</summary>
    public static PlistDictionary ApplyRestoreRules(PlistDictionary component, PlistDictionary parameters, PlistArray rules)
    {
        bool Matches(KeyValuePair<string, PlistNode> condition)
        {
            string? key = condition.Key switch
            {
                "ApRawProductionMode" or "ApCurrentProductionMode" => "ApProductionMode",
                "ApRawSecurityMode" => "ApSecurityMode",
                "ApRequiresImage4" => "ApSupportsImg4",
                "ApDemotionPolicyOverride" => "DemotionPolicy",
                "ApInRomDFU" => "ApInRomDFU",
                _ => null
            };
            if (key == null || !parameters.TryGetValue(key, out var actual)) return false;
            return (actual, condition.Value) switch
            {
                (PlistBoolean a, PlistBoolean b) => a.Value == b.Value,
                (PlistInteger a, PlistInteger b) => a.UInt64Value == b.UInt64Value,
                (PlistBoolean a, PlistInteger b) => b.UInt64Value == (a.Value ? 1UL : 0UL),
                (PlistInteger a, PlistBoolean b) => a.UInt64Value == (b.Value ? 1UL : 0UL),
                (PlistString a, PlistString b) => a.Value == b.Value,
                _ => false,
            };
        }
        var result = new PlistDictionary();
        foreach (var (name, value) in component) if (name != "Info") result[name] = value;
        foreach (var rule in rules.OfType<PlistDictionary>())
            if (rule.GetDictionary("Conditions") is { } conditions && conditions.All(Matches) &&
                rule.GetDictionary("Actions") is { } actions)
                foreach (var (name, value) in actions)
                    if (value is not PlistInteger { UInt64Value: 255 }) result[name] = value;
        return result;
    }

    private static readonly string[] PeripheralPrefixes =
        ["SE,", "SE2,", "Rap,", "Wireless1,", "Savage,", "Yonkers,", "BMU,", "eUICC,", "Cellular1,"];

    /// <summary>Combine prepared peripheral tags with an AP request. Peripheral tags never replace AP values.</summary>
    public static PlistDictionary CombineRequests(PlistDictionary apRequest, IEnumerable<PlistDictionary> peripheralRequests)
    {
        if (apRequest.GetUInt64("ApECID") is not > 0 || apRequest.GetBoolean("@ApImg4Ticket") != true)
            throw new InvalidDataException("An AP request for a specific ECID is required.");
        var merged = new PlistDictionary();
        foreach (var (key, value) in apRequest) merged.Add(key, value);
        foreach (var request in peripheralRequests)
        {
            if (request.ContainsKey("ApECID") && request.GetUInt64("ApECID") != apRequest.GetUInt64("ApECID"))
                throw new InvalidDataException("Peripheral ECID does not match the AP request.");
            foreach (var (key, value) in request)
            {
                if (apRequest.ContainsKey(key)) continue;
                string field = key.StartsWith('@') ? key[1..] : key;
                if (!PeripheralPrefixes.Any(p => field.StartsWith(p, StringComparison.Ordinal)) ||
                    key.StartsWith('@') && (!key.EndsWith(",Ticket", StringComparison.Ordinal) || value is not PlistBoolean { Value: true }))
                    throw new InvalidDataException($"Unexpected peripheral parameter {key}.");
                if (!merged.TryAdd(key, value)) throw new InvalidDataException($"Duplicate peripheral parameter {key}.");
            }
        }
        return merged;
    }

    /// <summary>Ask Apple's TSS endpoint for a batch. Retry AP alone if the server rejects the combined request.</summary>
    public static Task<FirmwareTicketBatch> RequestBatchAsync(PlistDictionary apRequest, IEnumerable<PlistDictionary> peripheralRequests,
        CancellationToken token = default) => SendBatchAsync(apRequest, peripheralRequests, AppleSigningService.RequestAsync, token);

    internal static async Task<FirmwareTicketBatch> SendBatchAsync(PlistDictionary ap, IEnumerable<PlistDictionary> extras,
        Func<PlistDictionary, CancellationToken, Task<PlistDictionary>> send, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var merged = CombineRequests(ap, extras);
        bool combined = merged.Count != ap.Count;
        PlistDictionary reply;
        try { reply = await send(merged, token).ConfigureAwait(false); }
        catch (SigningRejectedException) when (combined && !token.IsCancellationRequested)
        {
            combined = false;
            reply = await send(ap, token).ConfigureAwait(false);
        }
        if (reply.GetData("ApImg4Ticket") is not { Length: > 0 }) throw new InvalidDataException("Missing signed AP ticket.");
        return new(reply, combined);
    }
}
