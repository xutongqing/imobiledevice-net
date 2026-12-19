namespace iMobileDevice.Managed.Services;

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using iMobileDevice.Managed.Plist;

public sealed partial class MobileConfigClient
{
    public const string GlobalHttpProxyIdentifier = "86a52338-52f7-4c09-b005-52baf3dc4882";
    public const string GlobalRestrictionsIdentifier = "e22a0a66-08a8-43f5-9bbc-5279af35bb2b";

    public Task<PlistDictionary> InstallWifiProfileAsync(string encryptionType, string ssid, string password,
        bool autoJoin = true, bool captiveBypass = false, bool disableAssociationMacRandomization = false,
        bool hiddenNetwork = false, bool isHotspot = false, X509Certificate2? identity = null, CancellationToken cancellationToken = default)
    {
        var payload = new PlistDictionary
        {
            ["PayloadType"] = "com.apple.wifi.managed", ["PayloadDescription"] = "Configures Wi-Fi settings",
            ["PayloadDisplayName"] = "Wi-Fi", ["EncryptionType"] = encryptionType, ["SSID_STR"] = ssid,
            ["Password"] = password, ["AutoJoin"] = autoJoin, ["CaptiveBypass"] = captiveBypass,
            ["DisableAssociationMACRandomization"] = disableAssociationMacRandomization,
            ["HIDDEN_NETWORK"] = hiddenNetwork, ["IsHotspot"] = isHotspot, ["ProxyType"] = "None"
        };
        return InstallManagedAsync($"WiFi Profile For {ssid}", payload, Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(), identity, cancellationToken);
    }

    public Task<PlistDictionary> InstallHttpProxyAsync(string server, ushort port, X509Certificate2? identity = null,
        CancellationToken cancellationToken = default)
    {
        var payload = new PlistDictionary
        {
            ["PayloadType"] = "com.apple.proxy.http.global", ["PayloadDescription"] = "Global HTTP Proxy",
            ["PayloadDisplayName"] = "Global HTTP Proxy", ["ProxyServer"] = server, ["ProxyServerPort"] = (int)port,
            ["ProxyType"] = "Manual", ["ProxyCaptiveLoginAllowed"] = false,
        };
        return InstallManagedAsync($"HTTP Proxy for {server}:{port}", payload, GlobalHttpProxyIdentifier,
            Guid.NewGuid().ToString(), identity, cancellationToken);
    }

    public async Task RemoveHttpProxyAsync(CancellationToken cancellationToken = default)
    {
        var profiles = await GetProfileListAsync(cancellationToken).ConfigureAwait(false);
        if (profiles.Profiles.TryGetValue(GlobalHttpProxyIdentifier, out var entry))
            await RemoveProfileAsync(GlobalHttpProxyIdentifier, entry.Uuid ?? "", entry.Version ?? 1, cancellationToken).ConfigureAwait(false);
    }

    public Task<PlistDictionary> InstallRestrictionsProfileAsync(int enforcedSoftwareUpdateDelay = 0,
        string identifier = GlobalRestrictionsIdentifier, X509Certificate2? identity = null, CancellationToken cancellationToken = default)
    {
        var payload = ReadTemplate("Restrictions");
        payload["enforcedSoftwareUpdateDelay"] = enforcedSoftwareUpdateDelay;
        return InstallManagedAsync("Restrictions", payload, identifier, identifier, identity, cancellationToken);
    }

    private async Task<PlistDictionary> InstallManagedAsync(string name, PlistDictionary payload, string identifier,
        string payloadUuid, X509Certificate2? identity, CancellationToken cancellationToken)
    {
        payload["PayloadIdentifier"] = $"{payload.GetString("PayloadType")}.{payloadUuid}";
        payload["PayloadUUID"] = payloadUuid;
        payload["PayloadVersion"] = 1;
        var profile = PlistSerializer.WriteXml(new PlistDictionary
        {
            ["PayloadContent"] = new PlistArray { payload }, ["PayloadDisplayName"] = name,
            ["PayloadRemovalDisallowed"] = false, ["PayloadIdentifier"] = identifier,
            ["PayloadUUID"] = identifier, ["PayloadType"] = "Configuration", ["PayloadVersion"] = 1
        });
        if (identity == null) return await InstallProfileAsync(profile, cancellationToken).ConfigureAwait(false);
        return await InstallSupervisedAsync(profile, identity, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PlistDictionary> InstallSupervisedAsync(byte[] profile, X509Certificate2 identity, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(identity);
        if (profile is not { Length: > 0 }) throw new ArgumentException("Expected a configuration profile.");
        await ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EscalateLockedAsync(identity, cancellationToken).ConfigureAwait(false);
            var reply = await wire.ExchangeDictionaryAsync(new PlistDictionary {
                ["RequestType"] = "InstallProfileSilent", ["Payload"] = profile
            }, cancellationToken).ConfigureAwait(false);
            EnsureAcknowledged(reply, "InstallProfileSilent");
            return reply;
        }
        finally { ioLock.Release(); }
    }

    public Task<PlistDictionary> SuperviseAsync(string organization, X509Certificate2? certificate = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(organization);
        var configuration = ReadTemplate("Supervision");
        configuration["OrganizationName"] = organization;
        configuration["OrganizationMagic"] = Guid.NewGuid().ToString();
        if (certificate == null)
        {
            using var temporary = CreateSupervisionIdentity(organization);
            configuration["SupervisorHostCertificates"] = new PlistArray { temporary.RawData };
        }
        else configuration["SupervisorHostCertificates"] = new PlistArray { certificate.RawData };
        return SetCloudConfigurationAsync(configuration, cancellationToken);
    }

    public static X509Certificate2 CreateSupervisionIdentity(string organization)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(organization);
        using var key = RSA.Create(2048);
        var name = new X500DistinguishedNameBuilder();
        name.AddCommonName(organization);
        var request = new CertificateRequest(name.Build(), key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddYears(10));
    }

    private static PlistDictionary ReadTemplate(string name)
    {
        using var stream = typeof(MobileConfigClient).Assembly.GetManifestResourceStream($"iMobileDevice.Managed.Services.{name}.plist")
            ?? throw new InvalidOperationException($"Missing {name} profile template.");
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        return PlistSerializer.Parse(bytes.ToArray()).AsDictionary();
    }
}
