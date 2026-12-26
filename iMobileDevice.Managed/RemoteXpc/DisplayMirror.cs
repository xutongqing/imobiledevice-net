namespace iMobileDevice.Managed.RemoteXpc;

using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

public static class DisplayMirror
{
    private static void Validate(IPAddress address, int port, bool control, bool audio)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        if (control && !IPAddress.IsLoopback(address)) throw new ArgumentException("Control requires a loopback address.");
        if (audio && !OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("Audio decoding requires macOS.");
    }

    /// <summary>Serve one VNC viewer at a time. Input and clipboard sharing require loopback.</summary>
    public static async Task ServeVncAsync(IPAddress address, int port, string? password, CoreDeviceClient device, long? display,
        bool control, CancellationToken token, bool audio = false, bool clipboard = false, bool lowLatency = false, Action<string>? log = null, DisplayViewerOptions? settings = null)
    {
        Validate(address, port, control, audio);
        if (clipboard && !control) throw new ArgumentException("Shared clipboard requires control.");
        device.RequireVideoStream();
        using var listener = new TcpListener(address, port);
        listener.Start();
        log?.Invoke($"VNC display at {listener.LocalEndpoint} ({(control ? "control enabled" : "view only")}).");
        try
        {
            while (true)
            {
                using var client = await listener.AcceptTcpClientAsync(token);
                client.NoDelay = true;
                try { await VncDisplay.ServeAsync(client.GetStream(), password, device, display, token, control, audio, clipboard, lowLatency, settings); }
                catch (Exception e) when (e is IOException or SocketException or InvalidDataException) { log?.Invoke(e.Message); }
            }
        }
        finally { listener.Stop(); }
    }

    internal static bool AcceptInput(Uri server, string? origin, string? active, string? viewer) =>
        active is { Length: 32 } && viewer == active && origin == server.GetLeftPart(UriPartial.Authority);

    public static async Task ServeWebAsync(IPAddress address, int port, string? password, CoreDeviceClient device, long? display, bool control, CancellationToken token,
        bool audio = false, bool lowLatency = false, Action<string>? log = null, DisplayViewerOptions? settings = null)
    {
        Validate(address, port, control, audio);
        if (device.UsesFrameDisplay)
        {
            if (control || display.HasValue || audio)
                throw new NotSupportedException("Screen mirroring is view only and uses the built-in display without audio.");
            await ServeFramesAsync(address, port, password, ScreenCaptureSources.Instruments(device.Discovery, 10), token, log, settings: settings);
            return;
        }
        device.RequireVideoStream();
        await ServeWebCoreAsync(address, port, password, device, display, control, token, audio, lowLatency, log, null, settings);
    }

    /// <summary>View one paired USB phone over loopback using macOS capture or Instruments on other platforms.</summary>
    public static Task ServeUsbWebAsync(IPAddress address, int port, string? password, string? udid,
        CancellationToken token, Action<string>? log = null) =>
        ServeScreenAsync(address, port, password, udid, new MirrorOptions(), token, log);

    /// <summary>Serve a paired USB or Wi-Fi phone on loopback. Only an authenticated viewer starts capture when a password is set.</summary>
    public static Task ServeScreenAsync(IPAddress address, int port, string? password, string? udid, MirrorOptions options,
        CancellationToken token, Action<string>? log = null, DisplayViewerOptions? settings = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(udid);
        ArgumentNullException.ThrowIfNull(options);
        var (backend, capture) = ScreenCaptureSources.Select(udid, options);
        return ServeFramesAsync(address, port, password, capture, token, log, backend, settings);
    }

    internal static Task ServeFramesAsync(IPAddress address, int port, string? password,
        ScreenCaptureSource capture, CancellationToken token, Action<string>? log, MirrorBackend backend = MirrorBackend.Instruments, DisplayViewerOptions? settings = null)
    {
        Validate(address, port, false, false);
        if (!IPAddress.IsLoopback(address)) throw new ArgumentException("Screen mirroring requires a loopback address.", nameof(address));
        log?.Invoke($"Using {backend} screen mirroring (view only, no audio).");
        return ServeWebCoreAsync(address, port, password, null, null, false, token, false, false, log,
            async (stream, ct) =>
            {
                await using var mirror = await ScreenMirror.StartAsync(capture, backend, ct);
                await foreach (var frame in mirror.ReadFramesAsync(ct))
                    await ScreenCaptureSources.WriteFrameAsync(stream, frame.Data, frame.ContentType, ct);
            }, settings);
    }

    internal static async Task ServeWebCoreAsync(IPAddress address, int port, string? password, CoreDeviceClient? device,
        long? display, bool control, CancellationToken token, bool audio, bool lowLatency, Action<string>? log, Func<Stream, CancellationToken, Task>? writeFrames, DisplayViewerOptions? settings)
    {
        using var server = new HttpListener();
        bool wildcard = address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any);
        bool secure = settings?.Https == true;
        var url = new UriBuilder(secure ? "https" : "http", address.ToString(), port).Uri;
        await using var tls = secure ? new MirrorHttps(url, address, server, token) : null;
        if (tls == null)
        {
            server.Prefixes.Add(wildcard ? $"http://*:{port}/" : url.ToString());
            server.Start();
        }
        log?.Invoke($"Open {url} to view the device display.");
        using var end = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var html = new StreamReader(typeof(DisplayMirror).Assembly.GetManifestResourceStream("Mirror.html")!);
        bool offerHevc = device != null && settings?.BrowserHevc != false;
        string page = (await html.ReadToEndAsync(token)).Replace("__HEVC__", offerHevc ? "true" : "false");
        Task? viewer = null, sound = null;
        Guid session = default;
        CancellationTokenSource? viewerLifetime = null;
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
                    if (tls != null && request.Headers["X-Mirror-Hop"] != tls.Ticket) response.StatusCode = 403;
                    else if ((writeFrames != null || control) && (request.Headers[tls == null ? "Host" : "X-Mirror-Host"] != url.Authority ||
                        request.Headers["Sec-Fetch-Site"] == "cross-site")) response.StatusCode = 403;
                    else if (password != null && !PasswordMatches(context.Request.Headers["Authorization"], password))
                    {
                        response.StatusCode = 401;
                        response.Headers["WWW-Authenticate"] = "Basic realm=\"Device display\", charset=\"UTF-8\"";
                    }
                    else if (offerHevc && request.HttpMethod == "POST" && request.Url?.AbsolutePath == "/release")
                    {
                        if (viewer == null || !AcceptInput(url, request.Headers["Origin"], active, request.Headers["X-Viewer"]))
                            response.StatusCode = 403;
                        else
                        {
                            viewerLifetime!.Cancel();
                            await viewer.WaitAsync(token);
                            active = null;
                            response.StatusCode = 204;
                        }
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
                    else if (audio && request.HttpMethod == "GET" && request.Url?.AbsolutePath == "/audio.pcm")
                    {
                        if (viewer is not { IsCompleted: false } || active == null || request.Headers["X-Viewer"] != active)
                            response.StatusCode = 403;
                        else if (sound is { IsCompleted: false }) response.StatusCode = 409;
                        else
                        {
                            response.ContentType = "application/octet-stream";
                            response.SendChunked = true;
                            sound = SendAudioAsync(response, session, viewerLifetime!.Token);
                            continue;
                        }
                    }
                    else if (request.HttpMethod != "GET") response.StatusCode = 405;
                    else if (request.Url?.AbsolutePath == "/")
                    {
                        response.ContentType = "text/html; charset=utf-8";
                        string ticket = control || audio || offerHevc ? Convert.ToHexString(RandomNumberGenerator.GetBytes(16)) : "";
                        pending = ticket;
                        byte[] body = Encoding.UTF8.GetBytes(page.Replace("__COMPENSATE__", writeFrames == null && settings?.Compensate != false ? "true" : "false").Replace("__TICKET__", ticket).Replace("__CONTROL__", control ? "true" : "false").Replace("__AUDIO__", audio ? "true" : "false"));
                        response.ContentLength64 = body.Length;
                        await response.OutputStream.WriteAsync(body, token);
                    }
                    else if (request.Url?.AbsolutePath == "/stream.mjpg" || offerHevc && request.Url?.AbsolutePath == "/stream.hevc")
                    {
                        if (viewer is { IsCompleted: false }) response.StatusCode = 409;
                        else
                        {
                            active = pending == request.QueryString["viewer"] ? pending : null;
                            pending = null;
                            input = control && active is { Length: 32 } ? MirrorInput.Create(device!, display) : null;
                            viewerLifetime?.Dispose();
                            viewerLifetime = CancellationTokenSource.CreateLinkedTokenSource(end.Token);
                            session = Guid.NewGuid();
                            viewer = SendVideoAsync(response, input, session, viewerLifetime, request.Url!.AbsolutePath == "/stream.hevc");
                            continue;
                        }
                    }
                    else response.StatusCode = 404;
                    response.Close();
                }
                catch (Exception e) when (e is HttpListenerException or IOException) { AbortResponse(response); }
            }
        }
        finally
        {
            end.Cancel(); server.Stop();
            if (viewer != null) await viewer;
            if (sound != null) await sound;
            viewerLifetime?.Dispose();
        }

        void AbortResponse(HttpListenerResponse response)
        {
            // Stop() closes the Windows HTTP.sys queue to unblock pending writes. The
            // viewer can reach its finally block after the queue has already closed.
            try { response.Abort(); }
            catch (ObjectDisposedException) when (end.IsCancellationRequested) { }
            catch (HttpListenerException) when (end.IsCancellationRequested) { }
        }

        async Task SendAudioAsync(HttpListenerResponse response, Guid id, CancellationToken ct)
        {
            try { await MirrorAudio.PlayAsync(device!, id, response.OutputStream, ct); }
            finally { AbortResponse(response); }
        }

        async Task SendVideoAsync(HttpListenerResponse response, MirrorInput? controls, Guid id, CancellationTokenSource lifetime, bool hevc)
        {
            try
            {
                await using var inputSession = controls;
                response.ContentType = hevc ? "application/octet-stream" : "multipart/x-mixed-replace; boundary=frame";
                response.SendChunked = true;
                if (!hevc && writeFrames != null)
                {
                    await writeFrames(response.OutputStream, lifetime.Token);
                    return;
                }
                if (hevc)
                {
                    await DisplayVideo.WriteBrowserAsync(device!, response.OutputStream, display, id, lifetime.Token, settings);
                    return;
                }
                await WithDecoderAsync(device!, display, true, async (frames, ct) =>
                {
                    await frames.CopyToAsync(response.OutputStream, ct);
                }, lifetime.Token, id, lowLatency, settings);
            }
            catch (IOException e) when (e.InnerException is SocketException { NativeErrorCode: 32 } or SocketException
                { SocketErrorCode: SocketError.ConnectionReset or SocketError.ConnectionAborted or SocketError.Shutdown })
            { log?.Invoke("Display viewer disconnected."); }
            catch (Exception e) when (!end.IsCancellationRequested) { log?.Invoke($"Display stream ended: {e.Message}"); }
            catch (Exception e) when (end.IsCancellationRequested &&
                e is OperationCanceledException or IOException or SocketException or HttpListenerException or ObjectDisposedException) { }
            finally { lifetime.Cancel(); AbortResponse(response); }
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

    internal static async Task WithDecoderAsync(CoreDeviceClient device, long? display, bool jpeg, Func<Stream, CancellationToken, Task> consume, CancellationToken token, Guid id, bool lowLatency, DisplayViewerOptions? settings = null)
    {
        var start = new ProcessStartInfo("ffmpeg") { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true };
        var decoder = settings?.Decoder ?? MirrorDecoder.Auto;
        if (decoder == MirrorDecoder.VideoToolbox && !OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException("VideoToolbox requires macOS.");
        if (decoder == MirrorDecoder.VideoToolbox || decoder == MirrorDecoder.Auto && OperatingSystem.IsMacOS())
        {
            start.ArgumentList.Add("-hwaccel");
            start.ArgumentList.Add("videotoolbox");
        }
        if (lowLatency) { start.ArgumentList.Add("-flags"); start.ArgumentList.Add("+low_delay"); }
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
            try { await DisplayVideo.WriteHevcAsync(device, process.StandardInput.BaseStream, display, id, end.Token, settings); }
            finally { process.StandardInput.Close(); }
        }
    }
}
