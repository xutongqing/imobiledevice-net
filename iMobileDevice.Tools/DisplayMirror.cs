namespace iMobileDevice.Tools;

using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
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
        if (web) await ServeWebAsync(address, port, password, device, display, token);
        else
        {
            var listener = new TcpListener(address, port);
            listener.Start();
            Console.Error.WriteLine($"VNC display at {listener.LocalEndpoint} (view only).");
            try
            {
                while (true)
                {
                    using var client = await listener.AcceptTcpClientAsync(token);
                    client.NoDelay = true;
                    try { await VncDisplay.ServeAsync(client.GetStream(), password, device, display, token); }
                    catch (Exception e) when (e is IOException or SocketException or InvalidDataException) { Console.Error.WriteLine(e.Message); }
                }
            }
            finally { listener.Stop(); }
        }
    }

    private static async Task ServeWebAsync(IPAddress address, int port, string? password, CoreDeviceClient device, long? display, CancellationToken token)
    {
        using var server = new HttpListener();
        bool wildcard = address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any);
        var url = new UriBuilder("http", address.ToString(), port).Uri;
        server.Prefixes.Add(wildcard ? $"http://*:{port}/" : url.ToString());
        server.Start();
        Console.Error.WriteLine($"Open {url} to view the device display.");
        using var end = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task? viewer = null;
        try
        {
            while (true)
            {
                var context = await server.GetContextAsync().WaitAsync(token);
                var response = context.Response;
                try
                {
                    response.Headers["Cache-Control"] = "no-store";
                    if (context.Request.HttpMethod != "GET") response.StatusCode = 405;
                    else if (password != null && !PasswordMatches(context.Request.Headers["Authorization"], password))
                    {
                        response.StatusCode = 401;
                        response.Headers["WWW-Authenticate"] = "Basic realm=\"Device display\", charset=\"UTF-8\"";
                    }
                    else if (context.Request.Url?.AbsolutePath == "/")
                    {
                        response.ContentType = "text/html; charset=utf-8";
                        byte[] body = Encoding.UTF8.GetBytes("""
                            <!doctype html><html lang="en"><meta name="viewport" content="width=device-width, initial-scale=1">
                            <title>Device display</title><style>html,body{margin:0;height:100%;background:#111}img{width:100%;height:100%;object-fit:contain}</style>
                            <img src="/stream.mjpg" alt="Live device display"></html>
                            """);
                        response.ContentLength64 = body.Length;
                        await response.OutputStream.WriteAsync(body, token);
                    }
                    else if (context.Request.Url?.AbsolutePath == "/stream.mjpg")
                    {
                        if (viewer is { IsCompleted: false }) response.StatusCode = 409;
                        else
                        {
                            viewer = SendVideoAsync(response);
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

        async Task SendVideoAsync(HttpListenerResponse response)
        {
            try
            {
                response.ContentType = "multipart/x-mixed-replace; boundary=frame";
                response.SendChunked = true;
                await WithDecoderAsync(device, display, true, (frames, ct) => frames.CopyToAsync(response.OutputStream, ct), end.Token);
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
