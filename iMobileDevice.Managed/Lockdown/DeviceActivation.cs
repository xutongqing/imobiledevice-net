namespace iMobileDevice.Managed.Lockdown;

using System.Net.Http.Headers;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.Services;

public sealed record ActivationField(string Id, string Label, bool Secure);
public sealed record ActivationPrompt(string Title, string Description, IReadOnlyList<ActivationField> Fields);

/// <summary>Registers an unactivated device with Apple's activation service before applying supervision.</summary>
internal static class DeviceActivation
{
    private const string Daemon = "com.apple.mobileactivationd";
    private const string Apple = "https://albert.apple.com/deviceservices/";

    internal static async Task EnsureActivatedAsync(LockdownClient lockdown, HttpClient http,
        Func<ActivationPrompt, CancellationToken, Task<IReadOnlyDictionary<string,string>>>? prompt, CancellationToken token)
    {
        if (await GetStateAsync(lockdown, token).ConfigureAwait(false) != "Unactivated") return;
        PlistDictionary? session;
        try { session = await GetSessionAsync(lockdown, token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is LockdownException or IOException) { session = null; }
        var fields = new Dictionary<string,string>();
        PlistNode info;
        if (session != null)
        {
            using var request = new ByteArrayContent(PlistSerializer.WriteXml(session));
            request.Headers.ContentType = new MediaTypeHeaderValue("application/x-apple-plist");
            using var response = await Post("drmHandshake", request).ConfigureAwait(false);
            var handshake = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
            info = await lockdown.CreateActivationInfoAsync(handshake, token).ConfigureAwait(false);
        }
        else
        {
            var values = await lockdown.GetAllValuesAsync(cancellationToken: token).ConfigureAwait(false);
            info = await lockdown.GetValueAsync(key: "ActivationInfo", cancellationToken: token).ConfigureAwait(false)
                ?? throw new InvalidDataException("Missing activation information.");
            fields["InStoreActivation"] = "False";
            fields["AppleSerialNumber"] = values.GetString("SerialNumber") ?? throw new InvalidDataException("Missing serial number.");
            if (values.GetBoolean("TelephonyCapability") == true)
                foreach (var (field, key) in new[] { ("IMEI","InternationalMobileEquipmentIdentity"), ("MEID","MobileEquipmentIdentifier"),
                    ("IMSI","InternationalMobileSubscriberIdentity"), ("ICCID","IntegratedCircuitCardIdentity") })
                    if (values.GetString(key) is { } value) fields[field] = value;
        }
        fields["activation-info"] = Encoding.UTF8.GetString(PlistSerializer.WriteXml(info));
        using var form = new FormUrlEncodedContent(fields);
        using var initial = await Post("deviceActivation", form).ConfigureAwait(false);
        using var authorized = initial.Content.Headers.ContentType?.MediaType == "application/x-buddyml"
            ? await AuthorizeAsync(initial).ConfigureAwait(false) : null;
        var activation = authorized ?? initial;
        if (activation.Content.Headers.ContentType?.MediaType is not ("text/xml" or "application/xml"))
            throw new LockdownException("Apple did not return an activation record.");
        var record = await activation.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
        if (session != null)
        {
            var headers = new PlistDictionary();
            foreach (var h in activation.Headers.Concat(activation.Content.Headers)) headers[h.Key] = string.Join(", ", h.Value);
            await lockdown.ActivateWithSessionAsync(record, headers, token).ConfigureAwait(false);
        }
        else
        {
            var plist = PlistSerializer.Parse(record).AsDictionary();
            var entry = plist.GetDictionary("iphone-activation") ?? plist.GetDictionary("device-activation");
            await lockdown.ApplyActivationRecordAsync(entry?.GetDictionary("activation-record") ??
                throw new InvalidDataException("Apple returned no activation record."), token).ConfigureAwait(false);
        }
        await lockdown.SetValueAsync(true, "ActivationStateAcknowledged", cancellationToken: token).ConfigureAwait(false);

        async Task<HttpResponseMessage> AuthorizeAsync(HttpResponseMessage page)
        {
            if (prompt == null) throw new LockdownException("Apple requires owner sign-in to activate this device.");
            using var body = await page.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var reader = XmlReader.Create(body, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = 1024 * 1024 });
            var root = XDocument.Load(reader).Root ?? throw new InvalidDataException("Missing activation form.");
            var view = root.Element("page") ?? throw new InvalidDataException("Missing activation form page.");
            var controls = view.Descendants("editableTextRow").Where(f => f.Attribute("id") != null)
                .Select(f => new ActivationField((string)f.Attribute("id")!, (string?)f.Attribute("label") ?? (string)f.Attribute("id")!,
                    f.Attribute("secure") != null)).ToArray();
            var values = await prompt(new ActivationPrompt((string?)view.Element("navigationBar")?.Attribute("title") ?? "Apple activation",
                view.Descendants("footer").FirstOrDefault()?.Value ?? "", controls), token).ConfigureAwait(false);
            var data = controls.ToDictionary(f => f.Id, f => values[f.Id]);
            var server = root.Element("serverInfo") ?? throw new InvalidDataException("Missing activation server information.");
            foreach (var attribute in server.Attributes()) data[attribute.Name.LocalName] = attribute.Value;
            using var answer = new FormUrlEncodedContent(data);
            return await Post("deviceActivation", answer).ConfigureAwait(false);
        }

        async Task<HttpResponseMessage> Post(string action, HttpContent content)
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, Apple + action) { Content = content };
            message.Headers.TryAddWithoutValidation("User-Agent", "iOS Device Activator (MobileActivation-20 built on Jan 15 2012 at 19:07:28)");
            message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/xml"));
            var response = await http.SendAsync(message, token).ConfigureAwait(false);
            try { return response.EnsureSuccessStatusCode(); } catch { response.Dispose(); throw; }
        }
    }
    internal static async Task<string> GetStateAsync(LockdownClient lockdown, CancellationToken token)
    {
        try
        {
            if ((await DaemonRequestAsync(lockdown, token, "GetActivationStateRequest").ConfigureAwait(false)).GetString("Value") is { } state)
                return state;
        }
        catch (Exception ex) when (ex is LockdownException or IOException) { }
        return await lockdown.GetStringValueAsync("ActivationState", cancellationToken: token).ConfigureAwait(false)
            ?? throw new InvalidDataException("Missing activation state.");
    }

    internal static async Task<PlistDictionary> GetSessionAsync(LockdownClient lockdown, CancellationToken token) =>
        (await DaemonRequestAsync(lockdown, token, "CreateTunnel1SessionInfoRequest").ConfigureAwait(false)).GetDictionary("Value")
            ?? throw new InvalidDataException("Missing activation session.");

    internal static async Task<PlistDictionary> DaemonRequestAsync(LockdownClient lockdown, CancellationToken token, string command, PlistNode? value = null, PlistDictionary? headers = null)
    {
        await using var stream = await lockdown.ConnectToServiceAsync(Daemon, cancellationToken: token).ConfigureAwait(false);
        var req = new PlistDictionary { ["Command"] = command };
        if (value != null) req["Value"] = value;
        if (headers != null) req["ActivationResponseHeaders"] = headers;
        var reply = await new PlistServiceWire(stream).ExchangeDictionaryAsync(req, token).ConfigureAwait(false);
        if (reply.ContainsKey("Error")) throw new LockdownException($"Device refused {command}.");
        return reply;
    }
}

public sealed partial class LockdownClient
{
    public Task ApplyActivationRecordAsync(PlistDictionary record, CancellationToken token = default) =>
        RequestAsync(new PlistDictionary { ["Request"] = "Activate", ["ActivationRecord"] = record }, token);

    public Task<string> GetActivationStateAsync(CancellationToken cancellationToken = default) =>
        DeviceActivation.GetStateAsync(this, cancellationToken);

    public async Task DeactivateAsync(CancellationToken cancellationToken = default)
    {
        try { await DeviceActivation.DaemonRequestAsync(this, cancellationToken, "DeactivateRequest").ConfigureAwait(false); }
        catch (Exception ex) when (ex is LockdownException or IOException)
        { await RequestAsync(new PlistDictionary { ["Request"] = "Deactivate" }, cancellationToken).ConfigureAwait(false); }
    }

    public Task<PlistDictionary> CreateActivationSessionInfoAsync(CancellationToken token = default) =>
        DeviceActivation.GetSessionAsync(this, token);

    public async Task<PlistDictionary> WaitForActivationSessionAsync(PlistDictionary? initial = null, CancellationToken token = default)
    {
        initial ??= await CreateActivationSessionInfoAsync(token).ConfigureAwait(false);
        static byte[] Handshake(PlistDictionary session) => session.TryGetValue("HandshakeRequestMessage", out var request)
            ? PlistSerializer.WriteBinary(request) : throw new InvalidDataException("Activation session has no handshake.");
        var previous = Handshake(initial);
        while (true)
        {
            var next = await CreateActivationSessionInfoAsync(token).ConfigureAwait(false);
            if (!previous.AsSpan().SequenceEqual(Handshake(next))) return next;
            await Task.Delay(150, token).ConfigureAwait(false);
        }
    }

    public async Task<PlistNode> CreateActivationInfoAsync(byte[] handshakeResponse, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(handshakeResponse);
        var reply = await DeviceActivation.DaemonRequestAsync(this, token, "CreateTunnel1ActivationInfoRequest", handshakeResponse).ConfigureAwait(false);
        return reply.TryGetValue("Value", out var info) ? info : throw new InvalidDataException("Activation daemon supplied no information.");
    }

    public Task ActivateWithSessionAsync(byte[] signedRecord, PlistDictionary headers, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(signedRecord);
        ArgumentNullException.ThrowIfNull(headers);
        return DeviceActivation.DaemonRequestAsync(this, token, "HandleActivationInfoWithSessionRequest", signedRecord, headers);
    }

    public async Task ActivateAsync(bool waitForFreshSession = true,
        Func<ActivationPrompt, CancellationToken, Task<IReadOnlyDictionary<string,string>>>? prompt = null,
        CancellationToken cancellationToken = default)
    {
        if (await GetActivationStateAsync(cancellationToken).ConfigureAwait(false) != "Unactivated") return;
        if (waitForFreshSession)
        {
            PlistDictionary? initial = null;
            try { initial = await CreateActivationSessionInfoAsync(cancellationToken).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or LockdownException) { }
            if (initial != null) await WaitForActivationSessionAsync(initial, cancellationToken).ConfigureAwait(false);
        }
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };
        await DeviceActivation.EnsureActivatedAsync(this, http, prompt, cancellationToken).ConfigureAwait(false);
    }

    public async Task SuperviseAsync(string organization, System.Security.Cryptography.X509Certificates.X509Certificate2? identity = null,
        CancellationToken cancellationToken = default,
        Func<ActivationPrompt, CancellationToken, Task<IReadOnlyDictionary<string,string>>>? activationPrompt = null)
    {
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };
        await DeviceActivation.EnsureActivatedAsync(this, http, activationPrompt, cancellationToken).ConfigureAwait(false);
        await using var config = await MobileConfigClient.ConnectAsync(this, cancellationToken).ConfigureAwait(false);
        await config.SuperviseAsync(organization, identity, cancellationToken).ConfigureAwait(false);
    }
}
