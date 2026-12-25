namespace iMobileDevice.Managed.Tests;

using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.Plist;
using Xunit;

public partial class DeviceDiscoveryTests
{
    [Fact]
    public async Task PairRecordsPreferDaemonThenSystemThenLocalForOnlyTheRequestedUdid()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var system = root.CreateSubdirectory("system");
            var local = root.CreateSubdirectory("local");
            var store = new PairRecordStore(system.FullName, local.FullName);
            byte[] Data(string host)
            {
                var record = Credentials.ToPlist();
                record["HostID"] = host;
                return PlistSerializer.WriteBinary(record);
            }
            File.WriteAllBytes(Path.Combine(local.FullName, "remote_AB-CD.plist"), Data("ignored"));
            Assert.Null(await store.FindAsync("ABCD", null));
            File.WriteAllBytes(Path.Combine(local.FullName, "abcd.plist"), Data("local"));
            Assert.Equal("local", (await store.FindAsync("AB-CD", null))!.HostId);
            File.WriteAllBytes(Path.Combine(system.FullName, "AB-CD.plist"), Data("system"));
            await WithDaemonAsync(async (listener, ct) =>
            {
                using var first = await listener.AcceptTcpClientAsync(ct);
                var request = await ExchangeAsync(first, true, "ReadPairRecord", new() { ["PairRecordData"] = Data("daemon") }, ct);
                Assert.Equal("abcd", request.GetString("PairRecordID"));
                using var missing = await listener.AcceptTcpClientAsync(ct);
                await ExchangeAsync(missing, true, "ReadPairRecord", Result(2), ct);
            }, async (mux, ct) =>
            {
                Assert.Equal("daemon", (await store.FindAsync("abcd", mux, ct))!.HostId);
                Assert.Equal("system", (await store.FindAsync("abcd", mux, ct))!.HostId);
            });
            File.WriteAllBytes(Path.Combine(system.FullName, "abcd.plist"), Data("ambiguous"));
            await Assert.ThrowsAsync<InvalidDataException>(() => store.FindAsync("abcd", null));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task PairRecordLookupRejectsTraversalMismatchedRecordAndCancellation()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var store = new PairRecordStore(root.FullName, root.FullName);
            var record = Credentials.ToPlist();
            record["UniqueDeviceID"] = "OTHER";
            File.WriteAllBytes(Path.Combine(root.FullName, "ABCD.plist"), PlistSerializer.WriteXml(record));
            await Assert.ThrowsAsync<ArgumentException>(() => store.FindAsync("../ABCD", null));
            await Assert.ThrowsAsync<InvalidDataException>(() => store.FindAsync("ABCD", null));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.FindAsync("ABCD", null, new CancellationToken(true)));
        }
        finally { root.Delete(true); }
    }
}
