namespace iMobileDevice.Managed.Tests;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using iMobileDevice.Managed.Backup;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.RemoteXpc;
using iMobileDevice.Tools;
using Xunit;

// The tests use only local temporary files and loopback peers. No USB device is needed.
public class SelectionAndCacheTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("review-").FullName;
    public void Dispose() => Directory.Delete(root, true);

    [Theory]
    [InlineData("DEVICE-B", 1)]
    [InlineData(null, 1)]
    [InlineData("deviceA", 0)]
    public async Task RsdMustConfirmRequestedDevice(string? actual, int exitCode)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var ct = deadline.Token;
        using var first = new TcpListener(IPAddress.Loopback, 0);
        first.Start();
        var cli = iMobileDevice.Tools.Program.Main(["remote", "rsd-info", "--rsd", "127.0.0.1", ((IPEndPoint)first.LocalEndpoint).Port.ToString(), "--udid", "DEVICE-A"]);
        using var server = await first.AcceptTcpClientAsync(ct);
        var socket = server.GetStream();
        byte[] preface = new byte[24];
        await socket.ReadExactlyAsync(preface, ct);
        var handshake = new Dictionary<string, object?>
        {
            ["MessageType"] = "Handshake",
            ["Properties"] = actual == null ? new Dictionary<string, object?>() : new Dictionary<string, object?> { ["UniqueDeviceID"] = actual },
            ["Services"] = new Dictionary<string, object?>()
        };
        byte[] body = XpcSerializer.SerializeWrapper(XpcWrapperFlags.AlwaysSet | XpcWrapperFlags.DataFlag, 0, handshake);
        byte[] frame = new byte[9 + body.Length];
        frame[0] = (byte)(body.Length >> 16); frame[1] = (byte)(body.Length >> 8); frame[2] = (byte)body.Length;
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(5), 3);
        body.CopyTo(frame, 9);
        await socket.WriteAsync(frame, ct);
        Assert.Equal(exitCode, await cli.WaitAsync(ct));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task VerifyCachedFileOnEveryOpen(bool publishedHash)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = deadline.Token;
        using var reserving = new TcpListener(IPAddress.Loopback, 0);
        reserving.Start();
        string origin = $"http://127.0.0.1:{((IPEndPoint)reserving.LocalEndpoint).Port}/";
        reserving.Stop();
        using var listener = new HttpListener();
        listener.Prefixes.Add(origin);
        listener.Start();
        var payload = "valid-example"u8.ToArray();
        async Task Serve()
        {
            while (true)
            {
                var ctx = await listener.GetContextAsync().WaitAsync(ct);
                var r = ctx.Response;
                if (publishedHash) r.Headers.Add("x-amz-meta-digest-sha256", Convert.ToHexString(SHA256.HashData(payload)));
                r.ContentLength64 = payload.Length;
                if (ctx.Request.HttpMethod == "GET") await r.OutputStream.WriteAsync(payload, ct);
                r.Close();
            }
        }
        var server = Serve();
        try
        {
            var a = new Arguments(["restore", "tss", "--ipsw", origin + "fixture.ipsw", "--ipsw-dir", root]);
            using (var first = await FirmwareSource.OpenAsync(a, null, ct))
            {
                Assert.Equal(payload, File.ReadAllBytes(first.Path));
            }
            using (var second = await FirmwareSource.OpenAsync(a, null, ct))
            {
                Assert.Equal("valid-example", File.ReadAllText(second.Path));
                if (!publishedHash)
                {
                    var other = new Arguments(["restore", "tss", "--ipsw", origin + "other/fixture.ipsw", "--ipsw-dir", root]);
                    await Assert.ThrowsAsync<InvalidDataException>(() => FirmwareSource.OpenAsync(other, null, ct));
                }
                File.WriteAllText(second.Path, "corrupt-cache");
            }
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => FirmwareSource.OpenAsync(a, null, ct));
            Assert.Contains("mismatch", error.Message);
        }
        finally
        {
            listener.Close();
            try { await server; }
            catch (ObjectDisposedException) { }
            catch (HttpListenerException) when (!listener.IsListening) { }
        }
    }

    sealed class Replay(byte[] input) : MemoryStream(input)
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => ValueTask.CompletedTask;
    }

    [Theory]
    [InlineData("HomeDomain/Library/SMS/sms.db", false)]
    [InlineData("HomeDomain-Library/SMS/sms.db", false)]
    [InlineData("HomeDomain/Library/SMS/sms.db", true)]
    public async Task SelectedBackupCannotPublishDanglingFile(string name, bool missing)
    {
        using var store = new BackupStorage(root, "phone");
        MobileBackupTests.MakeSnapshot(store.WorkingSnapshot);
        string id = new('a', 40);
        string dbname = Path.Combine(store.WorkingSnapshot, "Manifest.db");
        File.Delete(dbname);
        using (var db = new SqliteConnection($"Data Source={dbname};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = $"CREATE TABLE Files(fileID,domain,relativePath,flags,file); INSERT INTO Files VALUES ('{id}','HomeDomain','Library/SMS/sms.db',1,NULL)";
            cmd.ExecuteNonQuery();
        }
        var filter = new BackupSelection(onlyRegex: [@"^Library/SMS/"]);
        using var input = new MemoryStream();
        var wire = new BackupWire(input);
        await wire.SendAsync(new PlistArray { "DLMessageUploadFiles", new PlistArray() }, default);
        await wire.WriteBlockAsync(Encoding.UTF8.GetBytes(name), null, default);
        await wire.WriteBlockAsync(Encoding.UTF8.GetBytes("phone/aa/" + id), null, default);
        await wire.WriteBlockAsync(new byte[] { 1, 2, 3 }, 12, default);
        await wire.WriteBlockAsync(default, 0, default);
        await wire.WriteBlockAsync(default, null, default);
        await wire.SendAsync(MobileBackupTests.Result(new()), default);
        using var stream = new Replay(input.ToArray());
        var link = new DeviceLink(stream, store.WorkRoot, filter);
        await link.RunAsync(null, default);
        link.CleanDiscardedFiles();
        if (missing)
        {
            MobileBackupTests.MakeSnapshot(store.Snapshot);
            File.Delete(Path.Combine(store.WorkingSnapshot, "aa", id));
            var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
                BackupCommands.PruneAsync(store.WorkingSnapshot, filter, null, default));
            Assert.Contains(id, error.Message);
            Assert.Equal("good", File.ReadAllText(Path.Combine(store.Snapshot, "Manifest.db")));
            return;
        }
        await BackupCommands.PruneAsync(store.WorkingSnapshot, filter, null, default);
        store.Publish();
        using var check = new SqliteConnection($"Data Source={Path.Combine(store.Snapshot, "Manifest.db")};Pooling=False");
        check.Open();
        using var select = check.CreateCommand();
        select.CommandText = "SELECT fileID FROM Files WHERE flags=1";
        Assert.Equal(id, select.ExecuteScalar());
        Assert.True(File.Exists(Path.Combine(store.Snapshot, "aa", id)), "Snapshot was published with sms.db in Files but no data file");
    }
}
