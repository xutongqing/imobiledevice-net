namespace iMobileDevice.Managed.RemoteXpc;

using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.Usbmuxd;

public sealed record TunnelEndpoint(string Udid, string Address, ushort Port, string? Interface, PlistDictionary Metadata)
{
    public JsonElement? DeviceInfo { get; init; }
    internal string[] Via { get; init; } = [];
    internal bool IsFederated { get; init; }
    public bool RequiresBridge { get; init; }
}

/// <summary>Lists tunnels and opens each RSD connection either directly or over tunneld's binary WebSocket bridge.</summary>
public sealed class TunnelDaemonClient
{
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(5), MaxResponseContentBufferSize = 4 * 1024 * 1024 };
    private readonly Uri endpoint;
    private readonly bool bridge;
    internal string? PairingFolder { get; init; }

    public TunnelDaemonClient(Uri? endpoint = null, bool? bridge = null)
    {
        this.endpoint = endpoint ?? new Uri("http://127.0.0.1:49151/");
        if (!this.endpoint.IsAbsoluteUri || this.endpoint.Scheme is not ("http" or "https") ||
            this.endpoint.UserInfo.Length > 0 || this.endpoint.PathAndQuery != "/" || this.endpoint.Fragment.Length > 0)
            throw new ArgumentException("Expected the HTTP(S) root address of tunneld.", nameof(endpoint));
        this.bridge = bridge ?? !this.endpoint.IsLoopback;
    }

    public static (TunnelDaemonClient Client, string? Udid) FromSelector(string selector)
    {
        ArgumentNullException.ThrowIfNull(selector);
        var parts = selector.Trim().Split('@');
        if (parts.Length > 2) throw new ArgumentException("Expected UDID[:PORT] or UDID@HOST[:PORT].");
        bool remote = parts.Length == 2;
        var local = parts[0].Split(':');
        string host = remote ? parts[1] : "127.0.0.1:" + (local.Length == 2 ? local[1] : "49151");
        if (local.Length > (remote ? 1 : 2) || local[0].Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-') ||
            host.Length == 0 || host.EndsWith(':') || host.Any(c => "/?#@".Contains(c) || char.IsWhiteSpace(c)) ||
            !Uri.TryCreate("http://" + host, UriKind.Absolute, out var uri) || uri.Port == 0)
            throw new ArgumentException("Invalid tunnel selector.");
        if (remote && host.LastIndexOf(':') <= host.LastIndexOf(']'))
            uri = new UriBuilder(uri) { Port = 49151 }.Uri;
        return (new TunnelDaemonClient(uri, remote), local[0].Length == 0 ? null : UsbmuxdClient.NormalizeUdid(local[0]));
    }

    public async Task<RemoteServiceDiscoveryClient> GetDeviceAsync(string? udid = null, CancellationToken token = default)
    {
        List<Exception> failures = [];
        var devices = await OpenDevicesAsync(udid, true, token, failures).ConfigureAwait(false);
        if (devices.Count == 0) throw new IOException("No matching responsive device in tunneld.",
            failures.Count == 0 ? null : new AggregateException(failures));
        bool ambiguous = devices.Select(d => UsbmuxdClient.NormalizeUdid(d.UniqueDeviceId))
            .Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any();
        foreach (var device in devices.Skip(ambiguous ? 0 : 1)) await device.DisposeAsync().ConfigureAwait(false);
        if (ambiguous) throw new ArgumentException("Multiple devices in tunneld. Specify a UDID.");
        return devices[0];
    }

    public async Task<IReadOnlyList<TunnelEndpoint>> ListAsync(CancellationToken token = default) =>
        Parse(await Http.GetByteArrayAsync(endpoint, token).ConfigureAwait(false));

    internal async Task<IReadOnlyList<TunnelEndpoint>> ForwardListAsync(int refresh, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, refresh > 0 ? new Uri(endpoint, "?refresh=true") : endpoint);
        request.Headers.Add("x-tunneld-hops-remaining", (refresh > 0 ? refresh - 1 : 3).ToString());
        using var response = await Http.SendAsync(request, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return Parse(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false));
    }

    internal static IReadOnlyList<TunnelEndpoint> Parse(byte[] json)
    {
        using var data = JsonDocument.Parse(json);
        if (data.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Expected a tunneld device map.");
        var results = new List<TunnelEndpoint>();
        foreach (var device in data.RootElement.EnumerateObject())
        {
            if (device.Value.ValueKind != JsonValueKind.Array || string.IsNullOrWhiteSpace(device.Name.Replace("-", ""))) continue;
            foreach (var item in device.Value.EnumerateArray())
            {
                string? Field(string name) => item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                if (item.ValueKind != JsonValueKind.Object || Field("tunnel-address") is not string address || !IPAddress.TryParse(address, out _) ||
                    !item.TryGetProperty("tunnel-port", out var number) || !ushort.TryParse(number.ToString(), out ushort port) || port == 0) continue;
                results.Add(new(device.Name, address, port, Field("interface"),
                    RemoteServiceDiscoveryClient.DecodeAuxiliaryMetadata(Field("auxiliary-metadata")))
                {
                    DeviceInfo = item.TryGetProperty("device-info", out var info) && info.ValueKind == JsonValueKind.Object ? info.Clone() : null,
                    Via = item.TryGetProperty("via", out var hops) && hops.ValueKind == JsonValueKind.Array
                        ? hops.EnumerateArray().Take(5).Select(h => h.ToString()).ToArray() : [],
                    IsFederated = Field("origin") is not (null or "userspace"),
                    RequiresBridge = Field("origin") != null || item.TryGetProperty("bridge", out var flag) && flag.ValueKind == JsonValueKind.True
                });
            }
        }
        return results;
    }

    /// <summary>The caller owns each returned connection. A failure on one unreachable tunnel does not hide the others.</summary>
    public Task<IReadOnlyList<RemoteServiceDiscoveryClient>> GetDevicesAsync(string? udid = null, CancellationToken token = default) =>
        OpenDevicesAsync(udid, false, token);

    private async Task<IReadOnlyList<RemoteServiceDiscoveryClient>> OpenDevicesAsync(string? udid, bool onePerDevice, CancellationToken token, List<Exception>? failures = null)
    {
        var devices = new List<RemoteServiceDiscoveryClient>();
        string? wanted = RemotePairingRecords.ResolveSelector(udid, PairingFolder);
        string? firstIdentity = null;
        try
        {
            foreach (var item in await ListAsync(token).ConfigureAwait(false))
            {
                string key = UsbmuxdClient.NormalizeUdid(item.Udid)!;
                string physical;
                try { physical = RemotePairingRecords.SavedUdid(item.Udid, PairingFolder) ?? key; }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
                    FormatException or ArgumentException or InvalidOperationException or System.Xml.XmlException)
                {
                    if (onePerDevice && wanted == null) throw new IOException("Cannot confirm tunnel identity.", ex);
                    failures?.Add(ex);
                    continue;
                }
                if (wanted != null && !string.Equals(wanted, key, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(wanted, physical, StringComparison.OrdinalIgnoreCase)) continue;
                // A failed handshake must not implicitly select another phone.
                if (onePerDevice && !string.Equals(firstIdentity ??= physical, physical, StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Multiple devices in tunneld. Specify a UDID.");
                // Opening a second RSD session can evict the first on the same phone.
                if (onePerDevice && devices.Any(d => string.Equals(UsbmuxdClient.NormalizeUdid(d.UniqueDeviceId),
                    physical, StringComparison.OrdinalIgnoreCase))) continue;
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(5));
                try
                {
                    bool relay = bridge || item.RequiresBridge;
                    var device = await RemoteServiceDiscoveryClient.ConnectTunnelAsync(item, relay,
                        (port, ct) => relay ? OpenSocketAsync(item, port, ct) : TcpTransport.ConnectAsync(item.Address, port, ct),
                        deadline.Token).ConfigureAwait(false);
                    if (string.Equals(physical, device.UniqueDeviceId?.Replace("-", ""), StringComparison.OrdinalIgnoreCase))
                        devices.Add(device);
                    else await device.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (!token.IsCancellationRequested && ex is IOException or InvalidDataException or
                    ChannelClosedException or SocketException or WebSocketException or OperationCanceledException or TimeoutException or HttpRequestException) { failures?.Add(ex); }
            }
            token.ThrowIfCancellationRequested();
            return devices;
        }
        catch
        {
            foreach (var device in devices) await device.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal Uri BridgeUri(TunnelEndpoint item, ushort port) => new UriBuilder(endpoint)
    {
        Scheme = endpoint.Scheme == "https" ? "wss" : "ws",
        Path = "/connect",
        Query = $"udid={Uri.EscapeDataString(item.Udid)}&address={Uri.EscapeDataString(item.Address)}&port={port}&rsd-port={item.Port}" +
            (item.Interface == null ? "" : "&interface=" + Uri.EscapeDataString(item.Interface))
    }.Uri;

    internal async Task<Stream> OpenSocketAsync(TunnelEndpoint item, ushort port, CancellationToken token, int? remaining = null)
    {
        var socket = new ClientWebSocket();
        try
        {
            if (remaining.HasValue) socket.Options.SetRequestHeader("x-tunneld-hops-remaining", remaining.Value.ToString());
            await socket.ConnectAsync(BridgeUri(item, port), token).ConfigureAwait(false);
            return new BinaryStream(socket);
        }
        catch { socket.Dispose(); throw; }
    }

    internal sealed class BinaryStream(WebSocket socket) : Stream
    {
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Flush() { }
        protected override void Dispose(bool disposing)
        {
            if (disposing) socket.Dispose();
            base.Dispose(disposing);
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (buffer.Length != 0 && socket.State == WebSocketState.Open)
            {
                var part = await socket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (part.MessageType == WebSocketMessageType.Close) break;
                if (part.MessageType != WebSocketMessageType.Binary) throw new InvalidDataException("Expected binary tunnel data.");
                if (part.Count != 0) return part.Count;
            }
            return 0;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            socket.SendAsync(buffer, WebSocketMessageType.Binary, true, cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    }
}
