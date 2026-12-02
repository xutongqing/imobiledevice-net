namespace iMobileDevice.Managed.Tests;

using iMobileDevice.Managed.Dvt;
using iMobileDevice.Managed.Plist;
using Xunit;

public class DvtProcessSampleTests
{
    [Fact]
    public void GpxPreservesTrackOrderOffsetsAndUntimedPoints()
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, """
                <gpx xmlns="http://www.topografix.com/GPX/1/1">
                  <wpt lat="1" lon="2"/>
                  <trk><trkseg><trkpt lat="40.5" lon="-75"><time>2025-2-3 4:05:06.123456789+0800</time></trkpt></trkseg>
                  <trkseg><trkpt lat="0" lon="0"/></trkseg></trk>
                  <trk><trkseg><trkpt lat="-30" lon="75"><time>invalid</time></trkpt></trkseg></trk>
                </gpx>
                """);
            var points = LocationSimulation.ReadTrack(file);
            Assert.Equal(new[] { 40.5, 0, -30 }, points.Select(p => p.Latitude));
            Assert.Equal(-75d, points[0].Longitude);
            Assert.Equal(new DateTimeOffset(2025, 2, 2, 20, 5, 6, TimeSpan.Zero).AddTicks(1234560), points[0].Time);
            Assert.Null(points[1].Time);
            Assert.Null(points[2].Time);
            File.WriteAllText(file, """<gpx><trk><trkseg><trkpt lat="1" lon="2"/><trkpt lat="3"/></trkseg></trk></gpx>""");
            Assert.Throws<InvalidDataException>(() => LocationSimulation.ReadTrack(file));
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void DispatchAuxiliaryDecodesSignedIntegersAndArchivedArgumentsAndRejectsTruncation()
    {
        using var body = new MemoryStream();
        using var writer = new BinaryWriter(body);
        writer.Write(10); writer.Write(3); writer.Write(-5);
        writer.Write(10); writer.Write(6); writer.Write(-9L);
        var payload = NsKeyedArchiver.Archive("event");
        writer.Write(10); writer.Write(2); writer.Write(payload.Length); writer.Write(payload);
        using var packet = new MemoryStream();
        using var header = new BinaryWriter(packet);
        header.Write(0x1f0L); header.Write(body.Length); header.Write(body.ToArray());
        var bytes = packet.ToArray();
        Assert.Equal(new object?[] { -5, -9L, "event" }, DtxConnection.DecodeArguments(bytes));
        Assert.Throws<InvalidDataException>(() => DtxConnection.DecodeArguments(bytes[..^1]));
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(8), bytes.Length - 17);
        Assert.Throws<InvalidDataException>(() => DtxConnection.DecodeArguments(bytes[..^1]));
    }

    [Fact]
    public void ApplicationObservationsFollowThePidAcrossExitAndRelaunch()
    {
        var first = new ProcessMeasurement(11, "Example", 12, 300);
        var next = new ProcessMeasurement(22, "Example", 0, 500);
        var other = new ProcessMeasurement(33, "Example", 99, 100);
        var overlapping = new[] { other, first, next };

        Assert.Equal(new ApplicationProcessObservation(11, first), ApplicationProcessObservation.FromBatch(11, 11, overlapping));
        Assert.Equal(new ApplicationProcessObservation(null, null), ApplicationProcessObservation.FromBatch(11, null, overlapping));
        Assert.Equal(new ApplicationProcessObservation(22, null), ApplicationProcessObservation.FromBatch(null, 22, overlapping));
        Assert.Equal(new ApplicationProcessObservation(22, null), ApplicationProcessObservation.FromBatch(11, 22, overlapping));
        Assert.Equal(new ApplicationProcessObservation(22, null), ApplicationProcessObservation.FromBatch(22, 22, new[] { other, first }));
        Assert.Equal(new ApplicationProcessObservation(22, next), ApplicationProcessObservation.FromBatch(22, 22, overlapping));
    }

    [Fact]
    public void DecodesOnlyProcessRowsAndPreservesMissingMeasurements()
    {
        var rows = new object[]
        {
            new Dictionary<string, object?> { ["CPUCount"] = 6L },
            new Dictionary<string, object?> { ["Processes"] = new Dictionary<string, object?>
            {
                ["21"] = new object?[] { "one", 150.5, 123456L, 21L },
                ["42"] = new object?[] { "two", null, null, 42L },
            } },
        };
        var payload = NsKeyedArchiver.Archive(rows);
        var batch = Assert.Single(DvtClient.DecodeProcessSnapshots(payload));
        Assert.Contains(new ProcessMeasurement(21, "one", 150.5, 123456), batch);
        Assert.Contains(new ProcessMeasurement(42, "two", null, null), batch);
    }

    [Fact]
    public void ReportsSysmontapConfigurationErrorsToTheReader()
    {
        var status = new Dictionary<string, object?> { ["status"] = 0x80000000L, ["notice"] = "Unavailable attribute" };
        var envelope = new Dictionary<string, object?> { ["DTTapMessagePlist"] = status };
        var error = Assert.Throws<InvalidDataException>(() => DvtClient.DecodeProcessSnapshots(envelope).ToList());
        Assert.Contains("Unavailable attribute", error.Message);
    }

    [Fact]
    public void ResolvesArchivedNSNullUsedByInstruments()
    {
        var archive = new PlistDictionary
        {
            ["$top"] = new PlistDictionary { ["root"] = new PlistUid(1) },
            ["$objects"] = new PlistArray
            {
                "$null",
                new PlistDictionary { ["$class"] = new PlistUid(2) },
                new PlistDictionary { ["$classname"] = "NSNull" },
            },
        };
        Assert.Null(NsKeyedArchiver.Unarchive(PlistSerializer.WriteBinary(archive)));
    }
}
