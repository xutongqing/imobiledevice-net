namespace iMobileDevice.Managed.Tests;

using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using iMobileDevice.Managed.RemoteXpc;
using iMobileDevice.Managed.Services;
using iMobileDevice.Tools;
using Xunit;

public class DeviceReliabilityTests
{
    [Fact]
    public void LogTailIsSelectedByRecordTypeAndBoundsChecked()
    {
        byte[] record = new byte[129 + 2 + 65537 + 4];
        record[0] = 2;
        record[1] = 8;
        record[5] = 129;
        record[37] = 1;
        record[107] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(109), 65537);
        record[117] = record[121] = 2;
        record.AsSpan(131, 65536).Fill(65);
        record[^4] = 66;
        record[^2] = 67;
        var log = OsTraceClient.ParseLogPacket(record);
        Assert.Equal(65536, log.Message.Length);
        Assert.Equal("B", log.Subsystem);
        Assert.Equal("C", log.Category);
        Assert.Throws<InvalidDataException>(() => OsTraceClient.ParseLogPacket(record[..^6]));
        record[1] = 64;
        Assert.Empty(OsTraceClient.ParseLogPacket(record).Message);
        record[1] = 16;
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(109), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(111), 4711);
        Assert.Equal(4711u, OsTraceClient.ParseLogPacket(record).ImageOffset);
        record[1] = 4;
        record.AsSpan(109, 20).Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(117), 2);
        Assert.Equal(2u, OsTraceClient.ParseLogPacket(record).ImageOffset);
        record[1] = 32;
        Assert.True(OsTraceClient.ParseLogPacket(record).IsActivity);
        Assert.Empty(OsTraceClient.ParseLogPacket(record).Message);
    }

    [Fact]
    public void TunnelSelectorsAndQuicTimeoutAreUnambiguous()
    {
        Assert.Equal("abcd", TunnelDaemonClient.FromSelector("ab-cd@[::1]:5000").Udid);
        Assert.Null(TunnelDaemonClient.FromSelector(":5000").Udid);
        Assert.Throws<ArgumentException>(() => TunnelDaemonClient.FromSelector("id@localhost:0"));
        Assert.Throws<ArgumentException>(() => TunnelDaemonClient.FromSelector("id:bogus"));
        Assert.Equal(49151, TunnelDaemon.Upstream("localhost").Port);
        Assert.Throws<ArgumentException>(() => TunnelDaemon.Upstream("http://localhost/path"));
        Assert.Throws<ArgumentException>(() => new Arguments(["lockdown", "info", "--tunnel", "a", "--rsd", "localhost", "40"]));
        Assert.Throws<ArgumentException>(() => new Arguments(["remote", "start-tunnel", "--max-idle-timeout", "2"]));
        var idle = new Arguments(["remote", "start-tunnel", "--protocol", "quic", "--max-idle-timeout", "1.5"]);
        Assert.Equal(1500, QuicPacketStream.IdleMilliseconds(idle));
        var invalid = new Arguments(["remote", "start-tunnel", "--protocol", "quic", "--max-idle-timeout", "NaN"]);
        Assert.Throws<ArgumentException>(() => QuicPacketStream.IdleMilliseconds(invalid));
        var sources = new Arguments(["remote", "tunneld", "--no-usb", "--usbmux", "--usbmux-address", "localhost:27015"]);
        Assert.True(sources.Toggle("--usbmux", false));
        Assert.False(sources.Toggle("--usb", true));
        Assert.Equal("localhost:27015", sources.Value("--usbmux-address"));
        Assert.Equal("localhost:27015", new Arguments(["remote", "tunneld", "--usbmux", "localhost:27015"]).Value("--usbmux"));
        var checkout = new Arguments(["diagnostics", "ioregistry", "--plane", "IOService", "--ioclass", "Power", "--name", "Battery"]);
        Assert.Equal("Power", checkout.Value("--entry-class"));
        Assert.Equal("Battery", checkout.Value("--entry-name"));
        Assert.True(new Arguments(["diagnostics", "restart", "-r"]).Has("--reconnect"));
    }

    [Fact]
    public void FrameReceiptsOnlyOnMarkerAndMotionUsesPli()
    {
        var state = new DisplayFeedback(10, 11, new() { ReceiverControl = true });
        byte[] packet = new byte[32000];
        packet[0] = 128;
        Assert.Null(state.Observe(packet, 0));
        packet[1] = 128;
        packet[3] = 1;
        var reports = state.Observe(packet, 260)!;
        Assert.Equal(2, reports.Count);
        Assert.Equal(5u, BinaryPrimitives.ReadUInt32BigEndian(reports[0].AsSpan(8)));
        Assert.Equal("RCTL", Encoding.ASCII.GetString(reports[1], 8, 4));
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32BigEndian(reports[1].AsSpan(20)));
        Assert.Null(state.Observe(packet, 280));
        packet[3]++;
        packet[7]++;
        var pli = state.Observe(packet, 1260)!.Last();
        Assert.Equal(206, pli[1]);
        Assert.Equal(11u, BinaryPrimitives.ReadUInt32BigEndian(pli.AsSpan(8)));
    }

    [Theory]
    [InlineData("iPhone17,1", 242, "iOS")]
    [InlineData("iPad14,1", 242, "iOS")]
    [InlineData("Watch6,1", 243, "watchOS")]
    [InlineData("AppleTV14,1", 244, "tvOS")]
    [InlineData("RealityDevice14,1", 245, "xrOS")]
    public void ImageChoiceAgreesForPersonalizedAndCryptex(string product, int code, string expected)
    {
        Assert.Equal(expected, DeveloperImageRepository.Platform(product));
        Assert.Equal(expected, DeveloperImageRepository.Platform((ulong)code));
        Assert.Throws<NotSupportedException>(() => DeveloperImageRepository.Platform(0));
    }
}
