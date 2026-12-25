namespace iMobileDevice.Tools;

using System.Globalization;
using iMobileDevice.Managed.RemoteXpc;

internal static class CoreDeviceCommands
{
    private static double Number(string s) => double.Parse(s, CultureInfo.InvariantCulture);

    internal static Task GestureAsync(Arguments args, CoreDeviceHid hid, CancellationToken token)
    {
        var target = ulong.Parse(args.Value("--target") ?? "0", CultureInfo.InvariantCulture);
        var start = new DigitizerPoint(Number(args[0]), Number(args[1]));
        if (args.Command.EndsWith(" tap", StringComparison.Ordinal))
            return hid.TapAsync(start, TimeSpan.FromSeconds(Number(args.Value("--hold") ?? "0.05")), target, token);
        var end = new DigitizerPoint(Number(args[2]), Number(args[3]));
        if (!Enum.TryParse<DigitizerEdge>(args.Value("--edge") ?? "none", true, out var edge) || !Enum.IsDefined(edge))
            throw new ArgumentException("Invalid drag edge.");
        (DigitizerPoint, DigitizerPoint)? other = null;
        if (args.Value("--second") is string value)
        {
            var coordinates = value.Split(',').Select(Number).ToArray();
            if (coordinates.Length != 4) throw new ArgumentException("Expected --second X1,Y1,X2,Y2.");
            other = (new(coordinates[0], coordinates[1]), new(coordinates[2], coordinates[3]));
        }
        return hid.DragAsync(start, end, args.Number("--steps", 20), TimeSpan.FromSeconds(Number(args.Value("--duration") ?? "0.3")),
            other, edge, target, token);
    }

    internal static async Task RecordAsync(Arguments args, CoreDeviceClient client, CancellationToken token)
    {
        var duration = args.Value("--duration") is string seconds ? TimeSpan.FromSeconds(Number(seconds)) : Timeout.InfiniteTimeSpan;
        if (args.Has("--duration") && (duration <= TimeSpan.Zero || duration > TimeSpan.FromHours(2)))
            throw new ArgumentOutOfRangeException("--duration");
        string output = Path.GetFullPath(args[0]);
        string temp = Path.Combine(Path.GetDirectoryName(output)!, Path.GetRandomFileName());
        bool created = false;
        try
        {
            await using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            {
                created = true;
                var id = await client.StartScreenRecordingAsync(args.Value("--codec") ?? "hevc", token: token);
                try
                {
                    try { await Task.Delay(duration, token); }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                    // Ctrl+C finishes the recording, so the transfer needs its own token.
                    using var finish = new CancellationTokenSource(TimeSpan.FromMinutes(30));
                    await client.StopScreenRecordingAsync(id, file, finish.Token);
                }
                catch
                {
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    try { await client.CancelScreenRecordingAsync(id, cleanup.Token); }
                    catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
                    throw;
                }
            }
            File.Move(temp, output, true);
        }
        finally { if (created) File.Delete(temp); }
    }
}
