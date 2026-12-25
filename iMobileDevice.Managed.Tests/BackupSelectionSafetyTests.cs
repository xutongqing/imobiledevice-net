namespace iMobileDevice.Managed.Tests;

using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.Usbmuxd;
using iMobileDevice.Tools;
using Xunit;

public partial class DeviceDiscoveryTests
{
    [Theory]
    [InlineData("backup2 backup directory")]
    [InlineData("backup2 backup directory --check-space")]
    [InlineData("backup2 cloud off")]
    [InlineData("backup2 encryption")]
    [InlineData("backup2 restore directory --source another")]
    [InlineData("backup2 unback directory")]
    [InlineData("backup2 change-password before after")]
    [InlineData("backup2 info directory")]
    [InlineData("backup2 list directory")]
    [InlineData("backup2 extract domain file directory")]
    [InlineData("backup2 erase-device directory --confirm-erase")]
    public void EveryOnlineBackupCommandPinsOnePhysicalDevice(string command)
    {
        var args = new Arguments(command.Split(' '));
        Assert.True(DeviceSelection.RequiresUniqueTarget(args));
        var other = Original with { SerialNumber = "OTHER", DeviceId = 7 };
        var wireless = Original with { SerialNumber = "abcd", DeviceId = 5, ConnectionType = UsbmuxdConnectionType.Network };
        Assert.Throws<ArgumentException>(() => DeviceSelection.ForDataChange(args, [other, Original, wireless]));
        var selected = new Arguments([..command.Split(' '), "--udid", "ABCD"]);
        Assert.Equal(Original, DeviceSelection.ForDataChange(selected, [other, wireless, Original]));
        Assert.Throws<IOException>(() => DeviceSelection.ForDataChange(selected, [other]));
    }

    [Theory]
    [InlineData("other")]
    [InlineData(null)]
    [InlineData("a-bcd")]
    public async Task BackupRequiresDeviceToConfirmItsIdentity(string? actual)
    {
        await WithDaemonAsync(async (listener, ct) =>
        {
            await ListAsync(listener, new() { Route(1, "AB-CD", "USB") }, ct);
            using var peer = await listener.AcceptTcpClientAsync(ct);
            await ExchangeAsync(peer, true, "Connect", Result(0), ct);
            await ExchangeAsync(peer, false, "QueryType", new() { ["Type"] = "com.apple.mobile.lockdown" }, ct);
            using (var db = await listener.AcceptTcpClientAsync(ct))
                await ExchangeAsync(db, true, "ReadPairRecord",
                    new() { ["PairRecordData"] = PlistSerializer.WriteXml(Credentials.ToPlist()) }, ct);
            await ExchangeAsync(peer, false, "StartSession", new() { ["SessionID"] = "session" }, ct);
            var query = await ExchangeAsync(peer, false, "GetValue", actual == null ? new() : new() { ["Value"] = actual }, ct);
            Assert.Equal("UniqueDeviceID", query.GetString("Key"));
            await ExchangeAsync(peer, false, "StopSession", new(), ct);
        }, async (mux, ct) =>
        {
            if (actual == "a-bcd")
            {
                await using var client = await DeviceSelection.ConnectBackupTargetAsync(mux, Original, ct);
                Assert.Equal("AB-CD", client.Device.SerialNumber);
            }
            else await Assert.ThrowsAsync<IOException>(() => DeviceSelection.ConnectBackupTargetAsync(mux, Original, ct));
        });
    }
}
