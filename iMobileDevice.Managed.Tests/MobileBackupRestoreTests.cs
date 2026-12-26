namespace iMobileDevice.Managed.Tests;

using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using iMobileDevice.Managed.Afc;
using iMobileDevice.Managed.Backup;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.Usbmuxd;
using Xunit;

public class MobileBackupRestoreTests
{
    [Theory]
    [InlineData(0, false, false)]
    [InlineData(205, false, false)]
    [InlineData(0, true, false)]
    [InlineData(0, false, true)]
    public async Task RestoreServesOnlyTheSelectedSnapshotAndHonorsTheCopyOptions(int error, bool copy, bool useSource)
    {
        var root = Directory.CreateTempSubdirectory("managed-restore-test-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var token = deadline.Token;
        var mux = new UsbmuxdClient(listener.LocalEndpoint);
        var source = Directory.CreateDirectory(Path.Combine(root.FullName, "source"));
        MobileBackupTests.MakeSnapshot(source.FullName);
        byte[] expected = "original backup payload"u8.ToArray();
        File.WriteAllBytes(Path.Combine(source.FullName, "file"), expected);
        var record = new PairRecord { HostId = "host", SystemBuid = "buid", HostPrivateKey = [], HostCertificate = [],
            RootPrivateKey = [], RootCertificate = [], DeviceCertificate = [], EscrowBag = [8, 3] };
        async Task Client()
        {
            await using var lockdown = await LockdownClient.ConnectAsync(mux, new(1, "target", 1, UsbmuxdConnectionType.Usb),
                pairRecord: record, cancellationToken: token);
            var client = new MobileBackupClient(lockdown);
            Task restore = client.RestoreAsync(root.FullName, new() { SourceIdentifier = "source", Reboot = false, Copy = copy, UseSourceInPlace = useSource }, cancellationToken: token);
            if (error == 0) await restore;
            else Assert.Equal(error, (await Assert.ThrowsAsync<MobileBackupException>(() => restore)).ErrorCode);
        }
        async Task Device()
        {
            using var control = await AcceptMuxAsync(listener, token);
            var lockdown = new BackupWire(control.GetStream());
            await LockdownReply("QueryType", new() { ["Type"] = "com.apple.mobile.lockdown" });
            await LockdownReply("StartSession", new() { ["SessionID"] = "session" });
            var service = await LockdownReply("StartService", new() { ["Port"] = 1001 });
            Assert.Equal(MobileBackupClient.ServiceName, service.GetString("Service"));
            Assert.Equal(record.EscrowBag, service.GetData("EscrowBag"));
            using var backup = await AcceptMuxAsync(listener, token);
            var link = new BackupWire(backup.GetStream());
            await link.SendAsync(new PlistArray { "DLMessageVersionExchange", 400, 0 }, token);
            Assert.Equal("DLVersionsOk", (await link.ReceiveAsync(token)).AsArray()[1].AsString());
            await link.SendAsync(new PlistArray { "DLMessageDeviceReady" }, token);
            Assert.Equal("Hello", (await link.ReceiveAsync(token)).AsArray()[1].AsDictionary().GetString("MessageName"));
            await link.SendAsync(MobileBackupTests.Result(new() { ["ProtocolVersion"] = 2.1 }), token);

            Assert.Equal(AfcClient.ServiceName, (await LockdownReply("StartService", new() { ["Port"] = 1002 })).GetString("Service"));
            using var afc = await AcceptMuxAsync(listener, token);
            Assert.Equal("com.apple.mobile.notification_proxy", (await LockdownReply("StartService", new() { ["Port"] = 1003 })).GetString("Service"));
            using var notifications = await AcceptMuxAsync(listener, token);
            var proxy = new BackupWire(notifications.GetStream());
            await Notification("syncWillStart");
            await AfcReplyAsync(afc.GetStream(), AfcOperation.FileRefOpen, AfcOperation.FileRefOpenResult, 1, token);
            await Notification("syncLockRequest");
            await AfcReplyAsync(afc.GetStream(), AfcOperation.FileRefLock, AfcOperation.Status, 0, token);
            await Notification("syncDidStart");
            var restore = (await link.ReceiveAsync(token)).AsArray()[1].AsDictionary();
            Assert.Equal("Restore", restore.GetString("MessageName"));
            Assert.Equal("source", restore.GetString("SourceIdentifier"));
            Assert.Equal("target", restore.GetString("TargetIdentifier"));
            Assert.False(restore.GetDictionary("Options")!.GetBoolean("RestoreShouldReboot"));
            Assert.Equal(!copy, restore.GetDictionary("Options")!.GetBoolean("RestoreDontCopyBackup"));
            await AfcReplyAsync(afc.GetStream(), AfcOperation.RemovePath, AfcOperation.Status, (ulong)AfcErrorCode.ObjectNotFound, token);
            if (useSource)
            {
                string unrelated = Path.Combine(root.FullName, "unrelated");
                File.WriteAllText(unrelated, "keep");
                await link.SendAsync(new PlistArray { "DLMessageRemoveItems", new PlistArray { "unrelated" } }, token);
                Assert.NotEqual(0, (await link.ReceiveAsync(token)).AsArray()[1].AsInt64());
                Assert.True(File.Exists(unrelated));
            }

            await link.SendAsync(new PlistArray { "DLMessageDownloadFiles", new PlistArray { "source/file" } }, token);
            Assert.Equal("source/file"u8.ToArray(), await MobileBackupTests.ReadBlock(link));
            Assert.Equal(new byte[] { 12 }.Concat(expected), await MobileBackupTests.ReadBlock(link));
            Assert.Equal(new byte[] { 0 }, await MobileBackupTests.ReadBlock(link));
            Assert.Empty(await MobileBackupTests.ReadBlock(link));
            Assert.Equal(0, (await link.ReceiveAsync(token)).AsArray()[1].AsInt64());
            await link.SendAsync(new PlistArray { "DLMessageRemoveItems", new PlistArray { "source/file" } }, token);
            Assert.Equal(0, (await link.ReceiveAsync(token)).AsArray()[1].AsInt64());
            await link.SendAsync(MobileBackupTests.Result(new(), error), token);
            if (error == 0) Assert.Equal("DLMessageDisconnect", (await link.ReceiveAsync(token)).AsArray()[0].AsString());

            await AfcReplyAsync(afc.GetStream(), AfcOperation.FileRefLock, AfcOperation.Status, 0, token);
            await AfcReplyAsync(afc.GetStream(), AfcOperation.FileRefClose, AfcOperation.Status, 0, token);
            await Notification("syncDidFinish");
            await LockdownReply("StopSession", new());

            async Task<PlistDictionary> LockdownReply(string type, PlistDictionary reply)
            {
                var request = (await lockdown.ReceiveAsync(token)).AsDictionary();
                Assert.Equal(type, request.GetString("Request"));
                await lockdown.SendAsync(reply, token);
                return request;
            }
            async Task Notification(string suffix)
            {
                var msg = (await proxy.ReceiveAsync(token)).AsDictionary();
                Assert.Equal("PostNotification", msg.GetString("Command"));
                Assert.Equal("com.apple.itunes-mobdev." + suffix, msg.GetString("Name"));
            }
        }

        try
        {
            await Task.WhenAll(Device(), Client()).WaitAsync(token);
            if (useSource) Assert.False(File.Exists(Path.Combine(source.FullName, "file")));
            else Assert.Equal(expected, File.ReadAllBytes(Path.Combine(source.FullName, "file")));
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CloudBackupAndEraseUseDeviceLinkAndPropagateDeviceErrors(bool erase, bool fail)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var token = deadline.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var mux = new UsbmuxdClient(listener.LocalEndpoint);
        var root = Directory.CreateTempSubdirectory();
        var record = new PairRecord { HostId = "host", SystemBuid = "buid", HostPrivateKey = [], HostCertificate = [],
            RootPrivateKey = [], RootCertificate = [], DeviceCertificate = [], EscrowBag = [12] };

        async Task Client()
        {
            await using var ld = await LockdownClient.ConnectAsync(mux, new(1, "target", 1, UsbmuxdConnectionType.Usb), pairRecord: record, cancellationToken: token);
            var backup = new MobileBackupClient(ld);
            var operation = erase ? backup.EraseDeviceAsync(root.FullName, token) : backup.SetCloudBackupAsync(true, token);
            if (fail) Assert.Equal(205, (await Assert.ThrowsAsync<MobileBackupException>(() => operation)).ErrorCode);
            else await operation;
        }
        async Task Device()
        {
            using var control = await AcceptMuxAsync(listener, token);
            var ld = new BackupWire(control.GetStream());
            async Task<PlistDictionary> Reply(string command, PlistDictionary response)
            {
                var request = (await ld.ReceiveAsync(token)).AsDictionary();
                Assert.Equal(command, request.GetString("Request"));
                await ld.SendAsync(response, token);
                return request;
            }
            await Reply("QueryType", new() { ["Type"] = "com.apple.mobile.lockdown" });
            await Reply("StartSession", new() { ["SessionID"] = "session" });
            var service = await Reply("StartService", new() { ["Port"] = 1001 });
            Assert.Equal(MobileBackupClient.ServiceName, service.GetString("Service"));
            using (var socket = await AcceptMuxAsync(listener, token))
            {
                var link = new BackupWire(socket.GetStream());
                await link.SendAsync(new PlistArray { "DLMessageVersionExchange", 400, 0 }, token);
                Assert.Equal("DLVersionsOk", (await link.ReceiveAsync(token)).AsArray()[1].AsString());
                await link.SendAsync(new PlistArray { "DLMessageDeviceReady" }, token);
                Assert.Equal("Hello", (await link.ReceiveAsync(token)).AsArray()[1].AsDictionary().GetString("MessageName"));
                await link.SendAsync(MobileBackupTests.Result(new() { ["ProtocolVersion"] = 2.1 }), token);
                var request = (await link.ReceiveAsync(token)).AsArray()[1].AsDictionary();
                Assert.Equal(erase ? "EraseDevice" : "EnableCloudBackup", request.GetString("MessageName"));
                Assert.Equal("target", request.GetString("TargetIdentifier"));
                Assert.Equal(erase ? null : true, request.GetBoolean("CloudBackupState"));
                if (fail || !erase) await link.SendAsync(MobileBackupTests.Result(new(), fail ? 205 : 0), token);
                if (!erase && !fail) Assert.Equal("DLMessageDisconnect", (await link.ReceiveAsync(token)).AsArray()[0].AsString());
            }
            await Reply("StopSession", new());
        }
        try { await Task.WhenAll(Device(), Client()).WaitAsync(token); }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PasswordChangeRequiresEncryptionAndUsesPrivateWorkDirectory(bool enabled)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var token = deadline.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var mux = new UsbmuxdClient(listener.LocalEndpoint);
        var root = Directory.CreateTempSubdirectory();
        var record = new PairRecord { HostId = "host", SystemBuid = "buid", HostPrivateKey = [], HostCertificate = [],
            RootPrivateKey = [], RootCertificate = [], DeviceCertificate = [], EscrowBag = [12] };

        async Task Client()
        {
            await using var ld = await LockdownClient.ConnectAsync(mux, new(1, "target", 1, UsbmuxdConnectionType.Usb), pairRecord: record, cancellationToken: token);
            var backup = new MobileBackupClient(ld);
            var operation = backup.ChangePasswordAsync("old", "new", root.FullName, token);
            if (enabled) await operation;
            else await Assert.ThrowsAsync<InvalidOperationException>(() => operation);
        }
        async Task Device()
        {
            using var control = await AcceptMuxAsync(listener, token);
            var ld = new BackupWire(control.GetStream());
            async Task<PlistDictionary> Reply(string command, PlistDictionary response)
            {
                var request = (await ld.ReceiveAsync(token)).AsDictionary();
                Assert.Equal(command, request.GetString("Request"));
                await ld.SendAsync(response, token);
                return request;
            }
            await Reply("QueryType", new() { ["Type"] = "com.apple.mobile.lockdown" });
            await Reply("StartSession", new() { ["SessionID"] = "session" });
            var get = await Reply("GetValue", new() { ["Value"] = enabled });
            Assert.Equal("WillEncrypt",get.GetString("Key"));
            if (!enabled)
            {
                await Reply("StopSession",new());
                Assert.Empty(root.GetFileSystemInfos());
                return;
            }
            var service = await Reply("StartService", new() { ["Port"] = 1001 });
            Assert.Equal(MobileBackupClient.ServiceName, service.GetString("Service"));
            using (var socket = await AcceptMuxAsync(listener, token))
            {
                var link = new BackupWire(socket.GetStream());
                await link.SendAsync(new PlistArray { "DLMessageVersionExchange", 400, 0 }, token);
                Assert.Equal("DLVersionsOk", (await link.ReceiveAsync(token)).AsArray()[1].AsString());
                await link.SendAsync(new PlistArray { "DLMessageDeviceReady" }, token);
                Assert.Equal("Hello", (await link.ReceiveAsync(token)).AsArray()[1].AsDictionary().GetString("MessageName"));
                await link.SendAsync(MobileBackupTests.Result(new() { ["ProtocolVersion"] = 2.1 }), token);
                var request = (await link.ReceiveAsync(token)).AsArray()[1].AsDictionary();
                Assert.Equal("ChangePassword", request.GetString("MessageName"));
                Assert.Equal("old", request.GetString("OldPassword"));
                Assert.Equal("new", request.GetString("NewPassword"));
                Assert.True(Directory.Exists(Path.Combine(root.FullName, ".imobiledevice-managed", "target", "work")));
                await link.SendAsync(MobileBackupTests.Result(new()), token);
                Assert.Equal("DLMessageDisconnect", (await link.ReceiveAsync(token)).AsArray()[0].AsString());
            }
            await Reply("StopSession", new());
        }
        try { await Task.WhenAll(Device(), Client()).WaitAsync(token); }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task BackupPreflightFullAndIncrementalRetryPreserveTheLastGoodSnapshot()
    {
        var root = Directory.CreateTempSubdirectory("managed-backup-session-");
        string destination = Path.Combine(root.FullName, "backups");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var mux = new UsbmuxdClient(listener.LocalEndpoint);
        var record = new PairRecord { HostId = "host", SystemBuid = "buid", HostPrivateKey = [], HostCertificate = [],
            RootPrivateKey = [], RootCertificate = [], DeviceCertificate = [], EscrowBag = [8, 3] };

        async Task Client()
        {
            await using var lockdown = await LockdownClient.ConnectAsync(mux, new(1, "phone", 1, UsbmuxdConnectionType.Usb),
                pairRecord: record, cancellationToken: token);
            var client = new MobileBackupClient(lockdown);
            var space = await client.GetBackupSpaceAsync(destination, token);
            Assert.Equal(160L << 30, space.DeviceDataUsedBytes);
            Assert.True(space.DestinationFreeBytes > 0);
            var unknown = await client.GetBackupSpaceAsync(destination, token);
            Assert.Null(unknown.DeviceDataFreeBytes);
            Assert.Null(unknown.DestinationSmallerThanDeviceUsage);
            Assert.False(Directory.Exists(destination));

            string snapshot = await client.BackupAsync(destination, full: true, cancellationToken: token);
            string db = Path.Combine(snapshot, "Manifest.db");
            Assert.Equal("full", File.ReadAllText(db));
            Assert.True(BackupStorage.ValidateSnapshot(snapshot).GetBoolean("IsEncrypted"));
            // A selection in the same directory must have its own transaction and force a full
            // device request, even when the caller asks for an incremental backup.
            string partial = await client.BackupSelectedAsync(destination, new BackupSelection(["sms"]),
                full: false, cancellationToken: token);
            Assert.NotEqual(snapshot, partial);
            Assert.True(BackupStorage.IsSelected(partial));
            Assert.Equal("filtered", File.ReadAllText(Path.Combine(partial, "Manifest.db")));
            Assert.False(File.Exists(Path.Combine(partial, "aa", "data")));
            Assert.Equal("unchanged", File.ReadAllText(Path.Combine(snapshot, "aa", "data")));
            Assert.Equal("full", File.ReadAllText(db));
            await Assert.ThrowsAsync<InvalidDataException>(() => client.RestoreAsync(
                Path.GetDirectoryName(partial)!, cancellationToken: token));
            var failure = await Assert.ThrowsAsync<MobileBackupException>(() =>
                client.BackupAsync(destination, full: false, cancellationToken: token));
            Assert.Equal(105, failure.ErrorCode);
            Assert.True(failure.DestinationFreeBytes > 0);
            Assert.Null(failure.RequestedPurgeBytes);
            Assert.Equal("full", File.ReadAllText(db));
            Assert.False(Directory.Exists(Path.Combine(destination, ".imobiledevice-managed", "phone", "work")));

            Assert.Equal(snapshot, await client.BackupAsync(destination, full: false, cancellationToken: token));
            Assert.Equal("incremental", File.ReadAllText(db));
            Assert.Equal("unchanged", File.ReadAllText(Path.Combine(snapshot, "aa", "data")));
            Assert.False(BackupStorage.ReadMetadata(snapshot, "Status.plist").GetBoolean("IsFullBackup"));
        }

        async Task Device()
        {
            using var control = await AcceptMuxAsync(listener, token);
            var lockdown = new BackupWire(control.GetStream());
            async Task<PlistDictionary> Reply(string command, PlistDictionary response)
            {
                var request = (await lockdown.ReceiveAsync(token)).AsDictionary();
                Assert.Equal(command, request.GetString("Request"));
                await lockdown.SendAsync(response, token);
                return request;
            }
            async Task<TcpClient> Service(string name, int port)
            {
                var req = await Reply("StartService", new() { ["Port"] = port });
                Assert.Equal(name, req.GetString("Service"));
                if (name == MobileBackupClient.ServiceName) Assert.Equal(record.EscrowBag, req.GetData("EscrowBag"));
                return await AcceptMuxAsync(listener, token);
            }
            await Reply("QueryType", new() { ["Type"] = "com.apple.mobile.lockdown" });
            await Reply("StartSession", new() { ["SessionID"] = "session" });
            var usage = new PlistDictionary { ["TotalDataCapacity"] = 230L << 30, ["TotalDataAvailable"] = 220L << 30,
                ["AmountDataAvailable"] = 70L << 30 };
            Assert.Equal("com.apple.disk_usage", (await Reply("GetValue", new() { ["Value"] = usage })).GetString("Domain"));
            usage.Remove("AmountDataAvailable");
            await Reply("GetValue", new() { ["Value"] = usage });

            foreach (string version in new[] { "full", "filtered", "interrupted", "incremental" })
            {
                bool full = version is "full" or "filtered", fail = version == "interrupted";
                using var backup = await Service(MobileBackupClient.ServiceName, 1001);
                var link = new BackupWire(backup.GetStream());
                await link.SendAsync(new PlistArray { "DLMessageVersionExchange", 400, 0 }, token);
                Assert.Equal("DLVersionsOk", (await link.ReceiveAsync(token)).AsArray()[1].AsString());
                await link.SendAsync(new PlistArray { "DLMessageDeviceReady" }, token);
                Assert.Equal("Hello", (await link.ReceiveAsync(token)).AsArray()[1].AsDictionary().GetString("MessageName"));
                await link.SendAsync(MobileBackupTests.Result(new() { ["ProtocolVersion"] = 2.1 }), token);
                using var afc = await Service(AfcClient.ServiceName, 1002);
                using var notifications = await Service("com.apple.mobile.notification_proxy", 1003);
                var proxy = new BackupWire(notifications.GetStream());
                async Task Notification(string suffix) =>
                    Assert.Equal("com.apple.itunes-mobdev." + suffix, (await proxy.ReceiveAsync(token)).AsDictionary().GetString("Name"));
                await Notification("syncWillStart");
                await AfcReplyAsync(afc.GetStream(), AfcOperation.FileRefOpen, AfcOperation.FileRefOpenResult, 1, token);
                await Notification("syncLockRequest");
                await AfcReplyAsync(afc.GetStream(), AfcOperation.FileRefLock, AfcOperation.Status, 0, token);
                await Notification("syncDidStart");
                await Reply("GetValue", new() { ["Value"] = new PlistDictionary { ["ProductType"] = "TestPhone" } });
                await Reply("GetValue", new());
                await Reply("GetValue", new());
                // Optional iTunes and iBooks metadata are absent on this simulated device.
                for (int i = 0; i < 12; i++)
                    await AfcReplyAsync(afc.GetStream(), AfcOperation.FileRefOpen, AfcOperation.Status, (ulong)AfcErrorCode.ObjectNotFound, token);
                using var apps = await Service("com.apple.mobile.installation_proxy", 1004);
                var browse = new BackupWire(apps.GetStream());
                Assert.Equal("Browse", (await browse.ReceiveAsync(token)).AsDictionary().GetString("Command"));
                await browse.SendAsync(new PlistDictionary { ["Status"] = "Complete" }, token);

                var request = (await link.ReceiveAsync(token)).AsArray()[1].AsDictionary();
                Assert.Equal("Backup", request.GetString("MessageName"));
                Assert.Equal("phone", request.GetString("TargetIdentifier"));
                Assert.Equal("phone", request.GetString("SourceIdentifier"));
                if (full) Assert.True(request.GetDictionary("Options")!.GetBoolean("ForceFullBackup"));
                else Assert.False(request.ContainsKey("Options"));
                await link.SendAsync(new PlistArray { "DLMessageGetFreeDiskSpace" }, token);
                Assert.True((await link.ReceiveAsync(token)).AsArray()[3].AsInt64() > 0);
                await link.SendAsync(new PlistArray { "DLMessageUploadFiles" }, token);
                async Task Upload(string name, byte[] bytes)
                {
                    await link.WriteBlockAsync(System.Text.Encoding.UTF8.GetBytes(name), null, token);
                    await link.WriteBlockAsync(System.Text.Encoding.UTF8.GetBytes("phone/" + name), null, token);
                    await link.WriteBlockAsync(bytes, 12, token);
                    await link.WriteBlockAsync(default, 0, token);
                }
                if (full)
                {
                    await Upload("aa/data", "unchanged"u8.ToArray());
                    await Upload("Manifest.plist", PlistSerializer.WriteBinary(new PlistDictionary { ["IsEncrypted"] = true }));
                }
                await Upload("Manifest.db", System.Text.Encoding.UTF8.GetBytes(version));
                await Upload("Status.plist", PlistSerializer.WriteBinary(new PlistDictionary
                {
                    ["SnapshotState"] = fail ? "in-progress" : "finished", ["IsFullBackup"] = full,
                }));
                await link.WriteBlockAsync(default, null, token);
                Assert.Equal(0, (await link.ReceiveAsync(token)).AsArray()[1].AsInt64());
                await link.SendAsync(MobileBackupTests.Result(new(), fail ? 105 : 0), token);
                if (!fail) Assert.Equal("DLMessageDisconnect", (await link.ReceiveAsync(token)).AsArray()[0].AsString());
                await AfcReplyAsync(afc.GetStream(), AfcOperation.FileRefLock, AfcOperation.Status, 0, token);
                await AfcReplyAsync(afc.GetStream(), AfcOperation.FileRefClose, AfcOperation.Status, 0, token);
                await Notification("syncDidFinish");
            }
            await Reply("StopSession", new());
        }

        try { await Task.WhenAll(Device(), Client()).WaitAsync(token); }
        finally { root.Delete(true); }
    }

    private static async Task<TcpClient> AcceptMuxAsync(TcpListener listener, CancellationToken token)
    {
        var client = await listener.AcceptTcpClientAsync(token);
        var stream = client.GetStream();
        var header = new byte[16];
        await stream.ReadExactlyAsync(header, token);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        Assert.InRange(length, 17, 65536);
        var payload = new byte[length - 16];
        await stream.ReadExactlyAsync(payload, token);
        Assert.Equal("Connect", PlistSerializer.Parse(payload).AsDictionary().GetString("MessageType"));
        payload = PlistSerializer.WriteXml(new PlistDictionary { ["MessageType"] = "Result", ["Number"] = 0 });
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length + 16);
        await stream.WriteAsync(header, token);
        await stream.WriteAsync(payload, token);
        return client;
    }

    private static async Task AfcReplyAsync(Stream stream, AfcOperation expected, AfcOperation reply, ulong value, CancellationToken token)
    {
        var header = new byte[40];
        await stream.ReadExactlyAsync(header, token);
        int length = checked((int)BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(8)));
        Assert.InRange(length, 40, 65536);
        Assert.Equal(expected, (AfcOperation)BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(32)));
        await stream.ReadExactlyAsync(new byte[length - 40], token);
        BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(8), 48);
        BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(16), 48);
        BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(32), (ulong)reply);
        await stream.WriteAsync(header, token);
        var result = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(result, value);
        await stream.WriteAsync(result, token);
    }
}
