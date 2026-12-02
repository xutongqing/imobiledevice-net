namespace iMobileDevice.Managed.Dvt;

using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using iMobileDevice.Managed.Lockdown;

/// <summary>A location simulation session for a legacy developer service or Instruments.</summary>
public sealed class LocationSimulation : IAsyncDisposable
{
    private const string Service = "com.apple.dt.simulatelocation";
    private readonly LockdownClient? lockdown;
    private readonly DvtClient? dvt;
    private readonly uint channel;
    public LocationSimulation(LockdownClient lockdown) => this.lockdown = lockdown;
    private LocationSimulation(DvtClient dvt, uint channel) { this.dvt = dvt; this.channel = channel; }

    public static async Task<LocationSimulation> OpenAsync(DvtClient dvt, CancellationToken token = default) =>
        new(dvt, await dvt.OpenChannelAsync("com.apple.instruments.server.services.LocationSimulation", token).ConfigureAwait(false));

    public async Task SetAsync(double latitude, double longitude, CancellationToken token = default)
    {
        if (!double.IsFinite(latitude) || !double.IsFinite(longitude)) throw new ArgumentException("Expected finite coordinates.");
        if (dvt != null)
        {
            await dvt.Connection.InvokeAsync(channel, "simulateLocationWithLatitude:longitude:", [DtxAuxArg.Archived(latitude), DtxAuxArg.Archived(longitude)],
                cancellationToken: token).ConfigureAwait(false);
            return;
        }
        using var request = new MemoryStream();
        request.Write(new byte[4]); // action 0
        foreach (var value in new[] { latitude, longitude })
        {
            var bytes = Encoding.ASCII.GetBytes(value.ToString("R", CultureInfo.InvariantCulture));
            byte[] length = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
            request.Write(length); request.Write(bytes);
        }
        await SendLegacyAsync(request.ToArray(), token).ConfigureAwait(false);
    }

    public async Task ClearAsync(CancellationToken token = default)
    {
        if (dvt != null) await dvt.Connection.InvokeAsync(channel, "stopLocationSimulation", expectsReply: false, cancellationToken: token).ConfigureAwait(false);
        else await SendLegacyAsync(new byte[] { 0, 0, 0, 1 }, token).ConfigureAwait(false);
    }

    private async Task SendLegacyAsync(byte[] bytes, CancellationToken token)
    {
        await using var stream = await lockdown!.ConnectToServiceAsync(Service, cancellationToken: token).ConfigureAwait(false);
        await stream.WriteAsync(bytes, token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);
    }

    internal sealed record TrackPoint(double Latitude, double Longitude, DateTimeOffset? Time);
    internal static IReadOnlyList<TrackPoint> ReadTrack(string filename)
    {
        using var reader = XmlReader.Create(filename, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        var gpx = XDocument.Load(reader);
        static IEnumerable<XElement> Children(XElement? parent, string name) => parent?.Elements().Where(e => e.Name.LocalName == name) ?? [];
        var points = new List<TrackPoint>();
        foreach (var point in Children(gpx.Root, "trk").SelectMany(track => Children(track, "trkseg")).SelectMany(segment => Children(segment, "trkpt")))
        {
            double Coordinate(string key) => double.TryParse((string?)point.Attribute(key), NumberStyles.Float, CultureInfo.InvariantCulture, out double number) && double.IsFinite(number)
                ? number : throw new InvalidDataException($"GPX track point has invalid {key}.");
            var time = Children(point, "time").FirstOrDefault()?.Value;
            points.Add(new(Coordinate("lat"), Coordinate("lon"), ParseTime(time)));
        }
        return points;
    }

    private static DateTimeOffset? ParseTime(string? text)
    {
        if (text == null) return null;
        var match = Regex.Match(text, @"^(\d{4}-\d{1,2}-\d{1,2})[T ](\d{1,2}:\d{1,2}:\d{1,2})(?:\.(\d{1,15}))?(Z|[+−-]\d{2}(?::?\d{2})?)?$");
        if (!match.Success) return null;
        string fraction = match.Groups[3].Value;
        string zone = match.Groups[4].Value.Replace('−', '-');
        if (zone.Length == 3) zone += ":00";
        if (zone.Length == 5) zone = zone.Insert(3, ":");
        string normalized = match.Groups[1].Value + " " + match.Groups[2].Value + (fraction.Length == 0 ? "" : "." + fraction[..Math.Min(6, fraction.Length)]) + zone;
        return DateTimeOffset.TryParse(normalized, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var result) ? result : null;
    }

    public async Task PlayAsync(string filename, int jitterMilliseconds = 0, bool disableSleep = false, CancellationToken token = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(jitterMilliseconds);
        var points = ReadTrack(filename); // Validate all coordinates before changing the device.
        DateTimeOffset? previous = null;
        foreach (var point in points)
        {
            token.ThrowIfCancellationRequested();
            if (!disableSleep && previous.HasValue && point.Time is { } next && next >= previous.Value)
            {
                var wait = next - previous.Value + TimeSpan.FromMilliseconds(Random.Shared.NextInt64(-jitterMilliseconds, (long)jitterMilliseconds + 1));
                while (wait > TimeSpan.Zero)
                {
                    var part = wait > TimeSpan.FromDays(1) ? TimeSpan.FromDays(1) : wait;
                    await Task.Delay(part, token).ConfigureAwait(false); wait -= part;
                }
            }
            previous = point.Time;
            await SetAsync(point.Latitude, point.Longitude, token).ConfigureAwait(false);
        }
    }

    public ValueTask DisposeAsync() => dvt == null ? ValueTask.CompletedTask : new(dvt.CloseChannelAsync(channel));
}
