namespace iMobileDevice.Tools;

using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using iMobileDevice.Managed.RemoteXpc;

internal static class DisplayMirror
{
    internal static async Task RunAsync(Arguments args, CoreDeviceClient device, CancellationToken token)
    {
        string host = args.Value("--bind") ?? "127.0.0.1";
        var address = host == "localhost" ? IPAddress.Loopback : IPAddress.Parse(host);
        bool web = args.Command.EndsWith(" serve-web");
        int port = args.Number(web ? "--http-port" : "--port", web ? 8080 : 5901);
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException("--port");
        long? display = args.Value("--display-id") is string id ? long.Parse(id, System.Globalization.CultureInfo.InvariantCulture) : null;
        string? password = args.Value("--password");
        bool control = args.Has("--control");
        if (control && !IPAddress.IsLoopback(address))
            throw new ArgumentException("Display control requires a loopback --bind address.");
        if (web) await ServeWebAsync(address, port, password, device, display, control, token);
        else
        {
            var listener = new TcpListener(address, port);
            listener.Start();
            Console.Error.WriteLine($"VNC display at {listener.LocalEndpoint} ({(control ? "control enabled" : "view only")}).");
            try
            {
                while (true)
                {
                    using var client = await listener.AcceptTcpClientAsync(token);
                    client.NoDelay = true;
                    try { await VncDisplay.ServeAsync(client.GetStream(), password, device, display, token, control); }
                    catch (Exception e) when (e is IOException or SocketException or InvalidDataException) { Console.Error.WriteLine(e.Message); }
                }
            }
            finally { listener.Stop(); }
        }
    }

    internal static bool AcceptInput(Uri server, string? origin, string? active, string? viewer) =>
        active is { Length: 32 } && viewer == active && origin == server.GetLeftPart(UriPartial.Authority);

    internal static async Task ServeWebAsync(IPAddress address, int port, string? password, CoreDeviceClient device, long? display, bool control, CancellationToken token)
    {
        using var server = new HttpListener();
        bool wildcard = address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any);
        var url = new UriBuilder("http", address.ToString(), port).Uri;
        server.Prefixes.Add(wildcard ? $"http://*:{port}/" : url.ToString());
        server.Start();
        Console.Error.WriteLine($"Open {url} to view the device display.");
        using var end = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var html = new StreamReader(typeof(DisplayMirror).Assembly.GetManifestResourceStream("Mirror.html")!);
        string page = await html.ReadToEndAsync(token);
        Task? viewer = null;
        MirrorInput? input = null;
        string? active = null, pending = null;
        try
        {
            while (true)
            {
                var context = await server.GetContextAsync().WaitAsync(token);
                var response = context.Response;
                try
                {
                    response.Headers["Cache-Control"] = "no-store";
                    response.Headers["X-Frame-Options"] = "DENY";
                    response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
                    response.Headers["Referrer-Policy"] = "no-referrer";
                    var request = context.Request;
                    if (control && request.Headers["Host"] != url.Authority) response.StatusCode = 403;
                    else if (password != null && !PasswordMatches(context.Request.Headers["Authorization"], password))
                    {
                        response.StatusCode = 401;
                        response.Headers["WWW-Authenticate"] = "Basic realm=\"Device display\", charset=\"UTF-8\"";
                    }
                    else if (control && request.HttpMethod == "POST" && request.Url?.AbsolutePath == "/input")
                    {
                        if (viewer is not { IsCompleted: false } || input == null ||
                            !AcceptInput(url, request.Headers["Origin"], active, request.Headers["X-Viewer"])) response.StatusCode = 403;
                        else if (request.ContentLength64 is < 1 or > 256) response.StatusCode = 413;
                        else
                        {
                            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                            timeout.CancelAfter(TimeSpan.FromSeconds(5));
                            try
                            {
                                await input.WebAsync(request.InputStream, timeout.Token);
                                response.StatusCode = 204;
                            }
                            catch (Exception e) when (e is JsonException or InvalidDataException or ArgumentException) { response.StatusCode = 400; }
                            catch (Exception e) when (e is IOException or InvalidOperationException or OperationCanceledException or SocketException)
                            { response.StatusCode = 503; }
                        }
                    }
                    else if (request.HttpMethod != "GET") response.StatusCode = 405;
                    else if (request.Url?.AbsolutePath == "/")
                    {
                        response.ContentType = "text/html; charset=utf-8";
                        string ticket = control ? Convert.ToHexString(RandomNumberGenerator.GetBytes(16)) : "";
                        pending = ticket;
                        byte[] body = Encoding.UTF8.GetBytes(page.Replace("__TICKET__", ticket));
                        response.ContentLength64 = body.Length;
                        await response.OutputStream.WriteAsync(body, token);
                    }
                    else if (context.Request.Url?.AbsolutePath == "/stream.mjpg")
                    {
                        if (viewer is { IsCompleted: false }) response.StatusCode = 409;
                        else
                        {
                            active = control && pending == request.QueryString["viewer"] ? pending : null;
                            pending = null;
                            input = active is { Length: 32 } ? MirrorInput.Create(device, display) : null;
                            viewer = SendVideoAsync(response, input);
                            continue;
                        }
                    }
                    else response.StatusCode = 404;
                    response.Close();
                }
                catch (Exception e) when (e is HttpListenerException or IOException) { response.Abort(); }
            }
        }
        finally
        {
            end.Cancel(); server.Stop();
            if (viewer != null) await viewer;
        }

        async Task SendVideoAsync(HttpListenerResponse response, MirrorInput? controls)
        {
            try
            {
                response.ContentType = "multipart/x-mixed-replace; boundary=frame";
                response.SendChunked = true;
                await WithDecoderAsync(device, display, true, async (frames, ct) =>
                {
                    await using var inputSession = controls;
                    await frames.CopyToAsync(response.OutputStream, ct);
                }, end.Token);
            }
            catch (Exception e) when (!end.IsCancellationRequested) { Console.Error.WriteLine($"Display stream ended: {e.Message}"); }
            catch (OperationCanceledException) when (end.IsCancellationRequested) { }
            finally { response.Abort(); }
        }
    }

    private static bool PasswordMatches(string? authorization, string password)
    {
        if (authorization == null || !authorization.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase)) return false;
        byte[] credentials;
        try { credentials = Convert.FromBase64String(authorization[6..]); } catch (FormatException) { return false; }
        int colon = Array.IndexOf(credentials, (byte)':');
        return colon >= 0 && CryptographicOperations.FixedTimeEquals(credentials.AsSpan(colon + 1), Encoding.UTF8.GetBytes(password));
    }

    internal static async Task WithDecoderAsync(CoreDeviceClient device, long? display, bool jpeg, Func<Stream, CancellationToken, Task> consume, CancellationToken token)
    {
        var start = new ProcessStartInfo("ffmpeg") { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true };
        foreach (var option in new[] { "-nostdin", "-hide_banner", "-loglevel", "error", "-probesize", "32", "-analyzeduration", "0",
            "-threads", "1", "-f", "hevc", "-i", "pipe:0", "-an", "-vcodec", jpeg ? "mjpeg" : "ppm", "-f", jpeg ? "mpjpeg" : "image2pipe" })
            start.ArgumentList.Add(option);
        if (jpeg) { start.ArgumentList.Add("-boundary_tag"); start.ArgumentList.Add("frame"); }
        start.ArgumentList.Add("-flush_packets"); start.ArgumentList.Add("1"); start.ArgumentList.Add("pipe:1");
        using var process = new Process { StartInfo = start };
        try { process.Start(); } catch (Win32Exception e) { throw new IOException("Device display viewing requires ffmpeg with an HEVC decoder on PATH.", e); }
        using var end = CancellationTokenSource.CreateLinkedTokenSource(token);
        var feeder = Feed();
        var reader = consume(process.StandardOutput.BaseStream, end.Token);
        try
        {
            var first = await Task.WhenAny(feeder, reader);
            await first;
            if (first == feeder) await reader;
            if (process.HasExited && process.ExitCode != 0) throw new IOException($"ffmpeg exited with status {process.ExitCode}.");
        }
        finally
        {
            end.Cancel();
            if (!process.HasExited) { try { process.Kill(); } catch (InvalidOperationException) { } }
            try { await Task.WhenAll(feeder, reader); } catch (Exception) when (end.IsCancellationRequested) { }
            await process.WaitForExitAsync();
        }

        async Task Feed()
        {
            try { await DisplayVideo.WriteHevcAsync(device, process.StandardInput.BaseStream, display, end.Token); }
            finally { process.StandardInput.Close(); }
        }
    }
}
