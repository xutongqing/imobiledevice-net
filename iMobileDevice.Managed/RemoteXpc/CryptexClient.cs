namespace iMobileDevice.Managed.RemoteXpc;

using Map = System.Collections.Generic.Dictionary<string, object?>;

public sealed record InstalledCryptex(string Identifier, string Version);

public sealed partial class CryptexClient(RemoteServiceDiscoveryClient rsd)
{
    internal const string Service = "com.apple.security.cryptexd.remote";

    internal static bool SupportsInstall(RemoteServiceDiscoveryClient services)
    {
        if (!services.Services.ContainsKey(Service)) return false;
        var features = services.GetFeatures(Service);
        return features.Count == 0 || features.Contains("CryptexInstall");
    }

    private async Task<Map?> InvokeAsync(string routine, Map args, CancellationToken token, string? feature = null)
    {
        if (feature != null) rsd.RequireFeature(Service, feature);
        await using var session = await rsd.OpenMessageServiceAsync(Service, token).ConfigureAwait(false);
        await session.SendAsync(new Map { ["routine"] = routine, ["argv"] = args }, cancellationToken: token).ConfigureAwait(false);
        var response = await session.ReadServiceMessageAsync(token).ConfigureAwait(false);
        return Unwrap(routine, response);
    }

    private static Map? Unwrap(string routine, Map response)
    {
        if (response.GetValueOrDefault("cferr") is Map error)
            throw new IOException($"{routine}: {(error.GetValueOrDefault("cferr_userinfo") as Map)?.GetValueOrDefault("NSLocalizedDescription")} ({error.GetValueOrDefault("cferr_domain")} {error.GetValueOrDefault("cferr_code")})");
        if (Convert.ToInt64(response.GetValueOrDefault("error")) is long code && code != 0) throw new IOException($"{routine}: device error {code}.");
        return response.GetValueOrDefault("argv") as Map;
    }

    public async Task<IReadOnlyList<InstalledCryptex>> ListAsync(CancellationToken token = default)
    {
        var reply = await InvokeAsync("copy-installed", new(), token).ConfigureAwait(false);
        var items = reply?.GetValueOrDefault("remote-cryptex-array") as List<object?> ?? [];
        return items.Cast<Map>().Select(item => new InstalledCryptex((string)item["remote-cryptex-identifier"]!, (string)item["remote-cryptex-version"]!)).ToArray();
    }
    public async Task<Map> GetPersonalizationIdentifiersAsync(CancellationToken token = default) =>
        await InvokeAsync("read-personalization-id", new(), token, "ReadIdentifiers").ConfigureAwait(false) ?? throw new InvalidDataException("Missing personalization identifiers.");

    internal static Map NonceSelector(ulong? domain, ulong? handle)
    {
        if (domain.HasValue && handle.HasValue) throw new ArgumentException("Specify either nonce domain or nonce domain handle.");
        return handle.HasValue ? new() { ["nonce-domain-handle"] = handle.Value } : new() { ["nonce-domain"] = domain ?? 2UL };
    }
    public async Task<byte[]> GetNonceAsync(ulong? domain = null, ulong? handle = null, CancellationToken token = default) =>
        (await InvokeAsync("get-nonce", NonceSelector(domain, handle), token).ConfigureAwait(false))?.GetValueOrDefault("nonce") as byte[]
            ?? throw new InvalidDataException("Missing cryptex nonce.");
    public Task RollNonceAsync(ulong? domain = null, ulong? handle = null, CancellationToken token = default) =>
        InvokeAsync("roll-nonce", NonceSelector(domain, handle), token);
    public Task UninstallAsync(string identifier, string? version = null, CancellationToken token = default)
    {
        var args = new Map { ["remote-cryptex-identifier"] = identifier };
        if (version != null) args["remote-cryptex-version"] = version;
        return InvokeAsync("uninstall", args, token, "CryptexInstall");
    }
}
