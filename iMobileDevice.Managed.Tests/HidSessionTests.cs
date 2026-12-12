namespace iMobileDevice.Managed.Tests;

using iMobileDevice.Managed.RemoteXpc;
using iMobileDevice.Tools;
using Xunit;
using Map = System.Collections.Generic.Dictionary<string, object?>;

public partial class CoreDeviceCommandTests
{
    [Fact]
    public void ValidatesGestureScriptsAndKeyboardBeforeStartingMedia()
    {
        var actions = HidCommands.ParseScript(" # hello\ntap 0 65535\nsleep 0\nmove -10 0\nswipe 1 2 3 4 1 0\ndrag 0 1 2 3 # ok");
        Assert.Equal(5, actions.Length);
        foreach (var invalid in new[] { "tap -1 0", "drag 0 0 1 2 0", "tap 10 70000", "sleep NaN", "move 1", "unknown" })
            Assert.Contains("Line 2", Assert.Throws<ArgumentException>(() => HidCommands.ParseScript("tap 0 0\n" + invalid)).Message);
        Assert.Throws<ArgumentException>(() => HidCommands.ParseGesture("multi-tap", ["0", "1", "2"], null, null));
        Assert.Throws<ArgumentException>(() => HidCommands.Key("文"));
        for (int i = 32; i <= 126; i++) Assert.InRange(HidCommands.Key(((char)i).ToString()).Usage, (byte)4, (byte)56);
        Assert.Equal(((byte)4, true), HidCommands.Key("A"));
        Assert.Equal(((byte)56, true), HidCommands.Key("?"));
        Assert.Equal(((byte)80, false), HidCommands.Key("left"));
        Assert.Equal(new byte[] { 0x13, 255, 255, 255, 255, 1, 0, 0, 0 }, UniversalHidSession.PointerReport(-1, 1)[..9]);
    }

    private static async Task<Map> HidPayload(Stream stream, CancellationToken ct) =>
        Assert.IsType<Map>(Assert.IsType<Map>((await ReadRequest(stream, ct)).Body)["payload"]);

    private static async Task<byte[]> HidReport(Stream stream, ulong id, CancellationToken ct)
    {
        var send = Assert.IsType<Map>((await HidPayload(stream, ct))["send"]);
        Assert.Equal(id, send["_1"]);
        return Assert.IsType<byte[]>(send["_0"]);
    }

    [Fact]
    public Task MultiDragKeepsFingerIdsThroughRelease() =>
        WithPeer("com.apple.coredevice.hid.universalhidservice", [], async (rsd, ct) =>
        {
            await using var session = await new CoreDeviceHid(rsd).OpenSessionAsync(258, token: ct);
            await HidCommands.ParseGesture("multi-drag", ["0", "0", "100", "200", "100", "200", "0", "0"], "2", "0")(session, ct);
        }, async (stream, ct) =>
        {
            var start = await HidReport(stream, 258, ct);
            Assert.Equal(58, start.Length);
            Assert.Equal(new byte[] { 9, 2, 5, 0xc0, 0, 0, 0, 0, 0xc1, 100, 0, 200, 0 }, start[..13]);
            var middle = await HidReport(stream, 258, ct);
            Assert.Equal(new byte[] { 50, 0, 100, 0 }, middle[4..8]);
            var end = await HidReport(stream, 258, ct);
            var release = await HidReport(stream, 258, ct);
            end[3] = 0; end[8] = 1;
            Assert.Equal(end[..44], release[..44]);
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CanceledInputReleasesOnSameSession(bool keyboard)
    {
        using var cancel = new CancellationTokenSource();
        await WithPeer("com.apple.coredevice.hid.universalhidservice", [], async (rsd, ct) =>
        {
            await using var session = await new CoreDeviceHid(rsd).OpenSessionAsync(257, token: ct);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => keyboard
                ? session.PressKeyAsync(4, true, TimeSpan.FromSeconds(5), cancel.Token)
                : HidCommands.ParseGesture("multi-tap", ["1", "2"], null, "5")(session, cancel.Token));
        }, async (stream, ct) =>
        {
            if (keyboard)
            {
                var create = Assert.IsType<Map>((await HidPayload(stream, ct))["createService"]);
                Assert.Equal(6UL, Assert.IsType<Map>(create["_0"])["PrimaryUsage"]);
                await Send(stream, 1, new Map { ["serviceID"] = 99UL }, ct);
                Assert.Equal(2, (await HidReport(stream, 99, ct))[29]);
                var down = await HidReport(stream, 99, ct);
                Assert.Equal(16, down[1]);
                Assert.Equal(2, down[29]);
                cancel.Cancel();
                Assert.Equal(new byte[30], (await HidReport(stream, 99, ct))[1..31]);
            }
            else
            {
                Assert.Equal(0xc2, (await HidReport(stream, 257, ct))[3]);
                cancel.Cancel();
                Assert.Equal(2, (await HidReport(stream, 257, ct))[3]);
            }
        });
    }
}
