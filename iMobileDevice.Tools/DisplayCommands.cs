namespace iMobileDevice.Tools;

using System.Net;
using iMobileDevice.Managed.RemoteXpc;

internal static class DisplayCommands
{
    internal static async Task RunAsync(Arguments args, CoreDeviceClient? device, CancellationToken token, string? targetUdid = null,
        Func<CancellationToken, Task<iMobileDevice.Managed.Tunnel.RsdTunnel>>? reopen = null)
    {
        string host = args.Value("--bind") ?? "127.0.0.1";
        var address = host == "localhost" ? IPAddress.Loopback : IPAddress.Parse(host);
        bool web = args.Command.EndsWith(" serve-web");
        var settings = new DisplayViewerOptions
        {
            Https = args.Has("--https"),
            BrowserHevc = !args.Has("--mjpeg"),
            Stream = new DisplayStreamOptions(args.Has("--rtcp-fb"), args.Has("--ltrp")),
            ReceiverControl = args.Toggle("--rctl", false),
            MotionKeyFrames = web && args.Toggle("--motion-idr", true),
            Compensate = args.Toggle("--compensate", true),
            Decoder = args.Value("--decoder") switch
            {
                null or "auto" => MirrorDecoder.Auto,
                "av" => MirrorDecoder.Av,
                "vt" when OperatingSystem.IsMacOS() => MirrorDecoder.VideoToolbox,
                "vt" => throw new PlatformNotSupportedException("VideoToolbox requires macOS."),
                _ => throw new ArgumentException("Choose --decoder auto, av or vt.")
            }
        };
        int port = args.Number(web ? "--http-port" : "--port", web ? 8080 : 5901);
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException("--port");
        long? display = args.Value("--display-id") is string id ? long.Parse(id, System.Globalization.CultureInfo.InvariantCulture) : null;
        string? password = args.Value("--password");
        bool control = args.Has("--control");
        if (control && !IPAddress.IsLoopback(address))
            throw new ArgumentException("Display control requires a loopback --bind address.");
        bool lowLatency = args.Has("--low-latency"), clipboard = args.Has("--share-clipboard");
        if (clipboard && !control) throw new ArgumentException("--share-clipboard requires --control on loopback.");
        if (args.Has("--audio") && !OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("VNC audio requires macOS and ffplay.");
        if (web && (targetUdid != null || args.Has("--source") || device!.UsesFrameDisplay))
        {
            if (args.Has("--ltrp") || args.Has("--rtcp-fb") || settings.ReceiverControl || args.Has("--motion-idr") || args.Has("--compensate"))
                throw new NotSupportedException("Video feedback, keyframes and compensation require a CoreDevice video stream.");
            if (control || display.HasValue) throw new NotSupportedException("Screen mirroring is view only and uses the built-in display.");
            var options = Options(args);
            if (targetUdid != null)
            {
                await DisplayMirror.ServeScreenAsync(address, port, password, targetUdid, options, token, Console.Error.WriteLine, settings);
            }
            else
            {
                if (options.Backend == MirrorBackend.Native) throw new ArgumentException("Native capture requires direct USB.");
                var capture = ScreenCaptureSources.Instruments(device!.Discovery, options.MaxFramesPerSecond, reopen);
                await DisplayMirror.ServeFramesAsync(address, port, password, capture, token, Console.Error.WriteLine, settings: settings);
            }
            return;
        }
        ArgumentNullException.ThrowIfNull(device);
        if (web) await DisplayMirror.ServeWebAsync(address, port, password, device, display, control, token,
            OperatingSystem.IsMacOS() && !args.Has("--no-audio"), lowLatency, Console.Error.WriteLine, settings);
        else await DisplayMirror.ServeVncAsync(address, port, password, device, display, control, token,
            args.Has("--audio"), clipboard, lowLatency, Console.Error.WriteLine, settings);
    }

    internal static bool IsHostCapture(Arguments args) =>
        args.Command.StartsWith("developer core-device screen-capture ", StringComparison.Ordinal) &&
        (args.Has("--source") || args.Has("--fps") || args.Has("--ffmpeg") || args.Has("--connection-type"));

    internal static async Task CaptureAsync(Arguments args, string? udid, RemoteServiceDiscoveryClient? rsd, CancellationToken token)
    {
        if (args.Has("--display-unique-id")) throw new ArgumentException("Host capture uses the built-in display.");
        if (args.Value("--codec") is not (null or "h264")) throw new ArgumentException("Host capture supports H.264.");
        var options = Options(args);
        if (rsd != null && options.Backend == MirrorBackend.Native) throw new ArgumentException("Native capture requires direct USB.");
        bool video = args.Command.EndsWith(" record", StringComparison.Ordinal);
        string ffmpeg = args.Value("--ffmpeg") ?? "ffmpeg";
        string path = args[0];
        if (File.Exists(path)) throw new IOException("The output file already exists.");
        if (video && !Path.GetExtension(path).Equals(".mp4", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Host recording requires an .mp4 output file.");
        TimeSpan? duration = null;
        if (args.Value("--duration") is { } seconds)
        {
            duration = TimeSpan.FromSeconds(double.Parse(seconds, System.Globalization.CultureInfo.InvariantCulture));
            if (duration <= TimeSpan.Zero || duration > TimeSpan.FromHours(2)) throw new ArgumentOutOfRangeException("--duration");
        }

        await using var mirror = rsd != null
            ? await ScreenMirror.StartAsync(rsd, options.MaxFramesPerSecond, token)
            : await ScreenMirror.StartAsync(udid!, options, token);
        if (!video)
        {
            await mirror.ScreenshotAsync(path, token, ffmpeg);
            return;
        }
        await using var recorder = await mirror.StartRecordingAsync(path,
            args.Has("--fps") ? options.MaxFramesPerSecond : null, ffmpeg, token, duration);
        Console.Error.WriteLine("Recording. Press Ctrl+C to finish.");
        try { await recorder.Completion.WaitAsync(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        await recorder.StopAsync();
    }

    internal static MirrorOptions Options(Arguments args) => new()
    {
        Transport = args.Value("--connection-type") switch
        {
            null or "usb" => MirrorTransport.Usb,
            "wifi" => MirrorTransport.WiFi,
            _ => throw new ArgumentException("Use --connection-type usb or wifi.")
        },
        Backend = args.Value("--source") switch
        {
            null or "auto" => MirrorBackend.Auto,
            "instruments" => MirrorBackend.Instruments,
            "native" => MirrorBackend.Native,
            _ => throw new ArgumentException("Use --source auto, instruments or native.")
        },
        MaxFramesPerSecond = args.Number("--fps", 30)
    };
}
