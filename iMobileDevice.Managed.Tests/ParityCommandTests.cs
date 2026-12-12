namespace iMobileDevice.Managed.Tests;

using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Microsoft.Data.Sqlite;
using iMobileDevice.Managed.Backup;
using iMobileDevice.Managed.Dvt;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.RemoteXpc;
using iMobileDevice.Managed.Usbmuxd;
using iMobileDevice.Tools;
using Xunit;

public class ParityCommandTests
{
    [Fact]
    public async Task PortForwardPreservesIncomingDataAfterTheClientHalfCloses()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = timeout.Token;
        using var target = new TcpListener(IPAddress.Loopback, 0);
        target.Start();
        await using var forward = new PortForwarder(new(IPAddress.Loopback, 0), async cancel =>
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(target.LocalEndpoint, cancel);
            return new NetworkStream(socket, true);
        });
        async Task Client(byte value)
        {
            using var local = new TcpClient();
            await local.ConnectAsync(forward.LocalEndpoint.Address, forward.LocalEndpoint.Port, ct);
            var stream = local.GetStream();
            await stream.WriteAsync(new[] { value }, ct);
            local.Client.Shutdown(SocketShutdown.Send);
            using var received = new MemoryStream();
            await stream.CopyToAsync(received, ct);
            Assert.Equal(new[] { value, value }, received.ToArray());
        }
        async Task Echo()
        {
            using var remote = await target.AcceptTcpClientAsync(ct);
            using var received = new MemoryStream();
            var stream = remote.GetStream();
            await stream.CopyToAsync(received, ct);
            byte value = Assert.Single(received.ToArray());
            await stream.WriteAsync(new[] { value, value }, ct);
        }
        await Task.WhenAll(Client(1), Client(2), Echo(), Echo());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SelectiveBackupPatchesCurrentAndSnapshotManifestAndKeepsMatchingFiles(bool encrypted)
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var manifest = encrypted ? MobileBackupTests.EncryptedTestManifest() : new PlistDictionary();
            string good = new('a', 40), bad = new('b', 40);
            foreach (string folder in new[] {root, Path.Combine(root, "Snapshot")})
            {
                Directory.CreateDirectory(folder);
                File.WriteAllBytes(Path.Combine(folder, "Manifest.plist"), PlistSerializer.WriteXml(manifest));
                Directory.CreateDirectory(Path.Combine(folder, "aa"));
                Directory.CreateDirectory(Path.Combine(folder, "bb"));
                File.WriteAllBytes(Path.Combine(folder, "aa", good), [1]);
                File.WriteAllBytes(Path.Combine(folder, "bb", bad), [2]);
                string plain = Path.Combine(folder, "test.sqlite");
                using (var db = new SqliteConnection($"Data Source={plain};Pooling=False"))
                {
                    db.Open();
                    using var cmd = db.CreateCommand();
                    cmd.CommandText = $"CREATE TABLE Files(fileID,domain,relativePath,flags); INSERT INTO Files VALUES ('{good}','HomeDomain','Library/SMS/sms.db',1),('{bad}','Other','a',1)";
                    cmd.ExecuteNonQuery();
                }
                await using (var input = File.OpenRead(plain))
                await using (var output = File.Create(Path.Combine(folder, "Manifest.db")))
                    await MobileBackupClient.WriteManifestDatabaseAsync(input, output, manifest, "test-only");
                File.Delete(plain);
            }
            var filter = new BackupSelection(["sms"], ["custompattern"]);
            Assert.True(filter.KeepUpload("id", "/path/Library/SMS/sms.db"));
            Assert.True(filter.KeepUpload("id", "/custompattern/example"));
            Assert.False(filter.KeepUpload("id", "/other"));
            await BackupCommands.PruneAsync(root, filter, "test-only", default);
            foreach (string folder in new[] {root, Path.Combine(root, "Snapshot")})
            {
                Assert.True(File.Exists(Path.Combine(folder, "aa", good)));
                Assert.False(Directory.Exists(Path.Combine(folder, "bb")));
                string plain = Path.Combine(folder, "verify.db");
                await using (var input = File.OpenRead(Path.Combine(folder, "Manifest.db")))
                await using (var output = File.Create(plain))
                    await MobileBackupClient.CopyManifestDatabaseAsync(input, output, manifest, "test-only");
                using var db = new SqliteConnection($"Data Source={plain};Pooling=False");
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = "SELECT group_concat(fileID) FROM Files";
                Assert.Equal(good, cmd.ExecuteScalar());
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task DirectRsdUsesAdvertisedServicePortAndRetainsTheHandshake()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = deadline.Token;
        using var first = new TcpListener(IPAddress.Loopback, 0);
        using var second = new TcpListener(IPAddress.Loopback, 0);
        first.Start(); second.Start();
        var clientTask = RemoteServiceDiscoveryClient.ConnectAsync("127.0.0.1", (ushort)((IPEndPoint)first.LocalEndpoint).Port, ct);
        using var server = await first.AcceptTcpClientAsync(ct);
        var socket = server.GetStream();
        byte[] preface = new byte[24];
        await socket.ReadExactlyAsync(preface, ct);
        Assert.StartsWith("PRI * HTTP/2.0", System.Text.Encoding.ASCII.GetString(preface));
        var handshake = new Dictionary<string,object?> { ["MessageType"] = "Handshake",
            ["Properties"] = new Dictionary<string,object?> { ["UniqueDeviceID"] = "fixture" },
            ["Services"] = new Dictionary<string,object?> { ["sample"] = new Dictionary<string,object?> {
                ["Port"] = ((IPEndPoint)second.LocalEndpoint).Port.ToString(), ["Properties"] = new Dictionary<string,object?> { ["UsesRemoteXPC"] = true } } } };
        byte[] body = XpcSerializer.SerializeWrapper(XpcWrapperFlags.AlwaysSet | XpcWrapperFlags.DataFlag, 0, handshake);
        byte[] frame = new byte[9 + body.Length];
        frame[0] = (byte)(body.Length >> 16); frame[1] = (byte)(body.Length >> 8); frame[2] = (byte)body.Length;
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(5), 3);
        body.CopyTo(frame, 9);
        await socket.WriteAsync(frame, ct);
        await using var client = await clientTask;
        Assert.Equal("fixture", client.UniqueDeviceId);
        Assert.Equal("Handshake", client.Handshake["MessageType"]);
        Assert.True(client.GetService("sample").UsesRemoteXpc);
        await using var service = await client.ConnectToServiceAsync("sample", ct);
        using var device = await second.AcceptTcpClientAsync(ct);
        await service.WriteAsync(new byte[] {42}, ct);
        byte[] witness = new byte[1];
        await device.GetStream().ReadExactlyAsync(witness, ct);
        Assert.Equal(42, witness[0]);
    }

    [Fact]
    public async Task LocalUnpackReplacesOnlyTheCompletedOutputAndRejectsPathsOutsideTheSnapshot()
    {
        string parent = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string root = Path.Combine(parent, "fixture"), id = new('a', 40);
            MobileBackupTests.MakeSnapshot(root);
            string dbPath = Path.Combine(root, "Manifest.db");
            File.Delete(dbPath);
            File.WriteAllText(Path.Combine(root, id), "contents");
            using (var db = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
            {
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = $"CREATE TABLE Files(fileID,domain,relativePath,flags,file); INSERT INTO Files VALUES ('{id}','TestDomain','data/file',1,NULL)";
                cmd.ExecuteNonQuery();
            }
            string existing = root + ".unback";
            Directory.CreateDirectory(existing);
            File.WriteAllText(Path.Combine(existing, "old"), "old");
            Assert.Equal(existing, await BackupUnpack.RunAsync(root, null, default));
            Assert.False(File.Exists(Path.Combine(existing, "old")));
            Assert.Equal("contents", File.ReadAllText(Path.Combine(existing, "TestDomain/data/file")));
            using (var db = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
            {
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = "UPDATE Files SET relativePath = '../escape'";
                cmd.ExecuteNonQuery();
            }
            await Assert.ThrowsAsync<InvalidDataException>(() => BackupUnpack.RunAsync(root, null, default));
            Assert.True(File.Exists(Path.Combine(existing, "TestDomain/data/file")));
        }
        finally { Directory.Delete(parent, true); }
    }

    [Fact]
    public void DeviceAttributeOrderControlsDynamicSysmonRows()
    {
        var batch = new List<object?> { new Dictionary<string,object?> { ["Processes"] = new Dictionary<string,object?> {
            ["42"] = new List<object?> { 893L, "test" } } } };
        var row = Assert.Single(Assert.Single(DvtClient.DecodeRows(batch, ["threadsUser","name"])));
        Assert.Equal(42L, row["pid"]);
        Assert.Equal(893L, row["threadsUser"]);
        Assert.Equal("test", row["name"]);
        Assert.Throws<InvalidDataException>(() => DvtClient.DecodeRows(batch, ["pid"]).ToArray());
    }
}
