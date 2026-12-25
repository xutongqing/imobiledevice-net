namespace iMobileDevice.Managed.RemoteXpc;

using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

/// <summary>Ephemeral TLS for the display only. Keeps certificate bindings out of the OS trust store.</summary>
internal sealed class MirrorHttps : IAsyncDisposable
{
    private readonly CancellationTokenSource stop;
    private readonly X509Certificate2 certificate;
    private readonly TcpListener listener;
    private readonly Task pump;
    private readonly Uri external;
    internal string Ticket { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    internal Uri Backend { get; }

    internal MirrorHttps(Uri url, IPAddress address, HttpListener server, CancellationToken token)
    {
        external = url;
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(address);
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
        certificate = new X509Certificate2(generated.Export(X509ContentType.Pfx));
        listener = new TcpListener(address, url.Port);
        stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            listener.Start();
            using var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            Backend = new Uri($"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}/");
            probe.Stop();
            server.Prefixes.Add(Backend.AbsoluteUri);
            server.Start();
            pump = AcceptAsync(stop.Token);
        }
        catch { listener.Stop(); certificate.Dispose(); stop.Dispose(); throw; }
    }

    private async Task AcceptAsync(CancellationToken token)
    {
        var pending = new List<Task>();
        try
        {
            while (true)
            {
                var client = await listener.AcceptTcpClientAsync(token);
                pending.RemoveAll(t => t.IsCompleted);
                if (pending.Count >= 32) client.Dispose();
                else pending.Add(ForwardAsync(client, token));
            }
        }
        catch (Exception e) when (token.IsCancellationRequested && e is OperationCanceledException or SocketException or ObjectDisposedException) { }
        finally { await Task.WhenAll(pending); }
    }

    // Only forward the display's GET and small input POST requests, one per
    // connection. Never relay arbitrary HTTP headers, upgrades or pipelined data.
    private async Task ForwardAsync(TcpClient client, CancellationToken token)
    {
        using var peer = client;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            using var tls = new SslStream(client.GetStream());
            var ct = timeout.Token;
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate,
                ApplicationProtocols = [SslApplicationProtocol.Http11] }, ct);
            byte[] input = new byte[16384];
            int end = -1, read = 0;
            while (end < 0)
            {
                int n = await tls.ReadAsync(input.AsMemory(read), ct);
                if (n == 0) return;
                read += n;
                end = input.AsSpan(0, read).IndexOf("\r\n\r\n"u8);
            }
            string[] lines = Encoding.ASCII.GetString(input, 0, end).Split("\r\n");
            var parts = lines[0].Split(' ');
            if (parts.Length != 3 || parts[0] is not ("GET" or "POST") || !parts[1].StartsWith('/') ||
                parts[1].Any(c => c < 33 || c >= 127) || parts[2] != "HTTP/1.1") return;
            var headers = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            foreach (string line in lines.Skip(1))
            {
                int colon = line.IndexOf(':');
                if (colon < 1 || line.Any(char.IsControl) || !headers.TryAdd(line[..colon], line[(colon + 1)..].Trim())) return;
            }
            if (headers.ContainsKey("Transfer-Encoding") || !int.TryParse(headers.GetValueOrDefault("Content-Length","0"), out int length)
                || length is < 0 or > 256 || parts[0] == "GET" && length != 0) return;
            var output = new StringBuilder(lines[0]).Append("\r\nHost: ").Append(Backend.Authority)
                .Append("\r\nConnection: close\r\nX-Mirror-Hop: ").Append(Ticket)
                .Append("\r\nX-Mirror-Host: ").Append(headers.GetValueOrDefault("Host"))
                .Append("\r\nContent-Length: ").Append(length).Append("\r\n");
            foreach (var key in new[] { "Authorization", "Sec-Fetch-Site", "X-Viewer", "Origin", "Content-Type" })
                if (headers.TryGetValue(key, out var value)) output.Append(key).Append(": ").Append(value).Append("\r\n");
            byte[] body = new byte[length];
            int already = Math.Min(length, read - end - 4);
            Array.Copy(input, end + 4, body, 0, already);
            await tls.ReadExactlyAsync(body.AsMemory(already), ct);
            using var proxy = new TcpClient();
            await proxy.ConnectAsync(IPAddress.Loopback, Backend.Port, ct);
            using var stream = proxy.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes(output.Append("\r\n").ToString()), ct);
            if (length != 0) await stream.WriteAsync(body, ct);
            timeout.CancelAfter(Timeout.Infinite);
            await stream.CopyToAsync(tls, ct);
        }
        catch (Exception ex) when (ex is IOException or SocketException or AuthenticationException or OperationCanceledException or ObjectDisposedException) { }
    }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        listener.Stop();
        try { await pump; }
        finally { certificate.Dispose(); stop.Dispose(); }
    }
}
