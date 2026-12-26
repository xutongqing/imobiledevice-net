namespace iMobileDevice.Managed.Tests;

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using iMobileDevice.Managed.Backup;
using iMobileDevice.Managed.Plist;
using Xunit;

public sealed class MobileBackupTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("managed-backup-test-").FullName;

    [Fact]
    public async Task IncrementalBackupUsesPreviousInfoUntilCompletion()
    {
        var path = Path.Combine(root, "Info.plist");
        byte[] prior = PlistSerializer.WriteXml(new PlistDictionary { ["GUID"] = "previous" });
        await File.WriteAllBytesAsync(path, prior);
        var current = new PlistDictionary { ["GUID"] = "current", ["Last Backup Date"] = DateTimeOffset.UnixEpoch };
        await BackupInfo.WriteAsync(root, current, false, false, default);
        Assert.Equal(prior, await File.ReadAllBytesAsync(path));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            BackupInfo.WriteAsync(root, current, false, true, new CancellationToken(true)));
        Assert.Equal(prior, await File.ReadAllBytesAsync(path));
        await BackupInfo.WriteAsync(root, current, false, true, default);
        var result = PlistSerializer.Parse(await File.ReadAllBytesAsync(path)).AsDictionary();
        Assert.Equal("current", result.GetString("GUID"));
        Assert.True(result["Last Backup Date"].AsDate() > DateTimeOffset.UnixEpoch);
    }

    [Fact]
    public async Task DirectoryEnumerationFiltersSiblingSnapshots()
    {
        Directory.CreateDirectory(Path.Combine(root, "phone"));
        Directory.CreateDirectory(Path.Combine(root, "another"));
        using var input = new MemoryStream();
        var send = new BackupWire(input);
        await send.SendAsync(new PlistArray { "DLContentsOfDirectory", "." }, default);
        await send.SendAsync(Result(new()), default);
        using var stream = new ReplayStream(input.ToArray());
        await DeviceLink.Open(stream, root, "phone").RunAsync();
        stream.Written.Position = 0;
        var reply = await new BackupWire(stream.Written).ReceiveAsync(default);
        var entry = Assert.Single(reply.AsArray()[3].AsDictionary());
        Assert.Equal("phone", entry.Key);
        Assert.Equal("DLFileTypeDirectory", entry.Value.AsDictionary().GetString("DLFileType"));
    }

    [Fact]
    public async Task PublicDeviceLinkCannotModifyAnotherSnapshot()
    {
        using var input = new MemoryStream();
        var send = new BackupWire(input);
        await send.SendAsync(new PlistArray { "DLMessageCreateDirectory", "other/doc" }, default);
        await send.SendAsync(new PlistArray { "DLMessageCreateDirectory", "selected/doc" }, default);
        await send.SendAsync(Result(new()), default);
        using var stream = new ReplayStream(input.ToArray());
        await DeviceLink.Open(stream, root, "selected").RunAsync();
        Assert.False(Directory.Exists(Path.Combine(root, "other")));
        Assert.True(Directory.Exists(Path.Combine(root, "selected", "doc")));
        Assert.Throws<ArgumentException>(() => DeviceLink.Open(stream, root, "../other"));
    }

    [Fact]
    public async Task NegotiatesTwoVersionsAndRejectsAnUnsupportedVersion()
    {
        using var input = new MemoryStream();
        var send = new BackupWire(input);
        await send.SendAsync(new PlistArray { "DLMessageVersionExchange", 400, 0 }, default);
        await send.SendAsync(new PlistArray { "DLMessageDeviceReady" }, default);
        await send.SendAsync(Result(new() { ["ProtocolVersion"] = 2.1 }), default);
        using var stream = new ReplayStream(input.ToArray());
        await DeviceLink.Open(stream, root, "phone").HandshakeAsync();
        stream.Written.Position = 0;
        var output = new BackupWire(stream.Written);
        var versions = (await output.ReceiveAsync(default)).AsArray();
        Assert.Equal("DLVersionsOk", versions[1].AsString());
        Assert.Equal(400, versions[2].AsInt64());
        var hello = (await output.ReceiveAsync(default)).AsArray()[1].AsDictionary();
        Assert.Equal("Hello", hello.GetString("MessageName"));
        Assert.Equal(new[] { 2.0, 2.1 }, hello.GetArray("SupportedProtocolVersions")!.Select(v => v.AsReal()));
        input.SetLength(0);
        await send.SendAsync(new PlistArray { "DLMessageVersionExchange", 400, 0 }, default);
        await send.SendAsync(new PlistArray { "DLMessageDeviceReady" }, default);
        await send.SendAsync(Result(new() { ["ProtocolVersion"] = 9.0 }), default);
        using var unsupported = new ReplayStream(input.ToArray());
        await Assert.ThrowsAsync<InvalidDataException>(() => new DeviceLink(unsupported, root).HandshakeAsync(default));
    }

    [Fact]
    public async Task UploadMoveListCopyAndDownloadPreserveFileContentsAndReportIndividualErrors()
    {
        var token = CancellationToken.None;
        using var input = new MemoryStream();
        var send = new BackupWire(input);
        byte[] data = RandomNumberGenerator.GetBytes(97000);
        await send.SendAsync(new PlistArray { "DLMessageCreateDirectory", "phone/Snapshot" }, token);
        await send.SendAsync(new PlistArray { "DLMessageUploadFiles", new PlistArray(), 15.5 }, token);
        await send.WriteBlockAsync("device-file"u8.ToArray(), null, token);
        await send.WriteBlockAsync("phone/Snapshot/file"u8.ToArray(), null, token);
        await send.WriteBlockAsync(data, 12, token);
        await send.WriteBlockAsync(default, 0, token);
        await send.WriteBlockAsync("empty"u8.ToArray(), null, token);
        await send.WriteBlockAsync("phone/Snapshot/empty"u8.ToArray(), null, token);
        await send.WriteBlockAsync(default, 0, token);
        await send.WriteBlockAsync(default, null, token);
        await send.SendAsync(new PlistArray { "DLMessageMoveItems", new PlistDictionary { ["phone/Snapshot/file"] = "phone/ab/id" } }, token);
        await send.SendAsync(new PlistArray { "DLMessageCopyItem", "phone/ab", "phone/copy" }, token);
        await send.SendAsync(new PlistArray { "DLContentsOfDirectory", "phone/copy" }, token);
        await send.SendAsync(new PlistArray { "DLMessageDownloadFiles", new PlistArray { "phone/copy/id", "phone/missing" } }, token);
        await send.SendAsync(new PlistArray { "DLMessageRemoveItems", new PlistArray { "phone/copy" } }, token);
        await send.SendAsync(Result(new() { ["Content"] = "complete" }), token);
        using var duplex = new ReplayStream(input.ToArray());
        Assert.Equal("complete", (await new DeviceLink(duplex, root).RunAsync(null, token))!.AsString());
        Assert.Equal(data, File.ReadAllBytes(Path.Combine(root, "phone/ab/id")));
        Assert.Equal(0, new FileInfo(Path.Combine(root, "phone/Snapshot/empty")).Length);
        Assert.False(Directory.Exists(Path.Combine(root, "phone/copy")));

        duplex.Written.Position = 0;
        var receive = new BackupWire(duplex.Written);
        for (int i = 0; i < 4; i++)
            Assert.Equal(0, (await receive.ReceiveAsync(token)).AsArray()[1].AsInt64());
        var listing = (await receive.ReceiveAsync(token)).AsArray()[3].AsDictionary();
        Assert.Equal(data.Length, listing["id"].AsDictionary().GetInt64("DLFileSize"));
        Assert.Equal("phone/copy/id", Encoding.UTF8.GetString(await ReadBlock(receive)));
        using var downloaded = new MemoryStream();
        while (true)
        {
            var frame = await ReadBlock(receive);
            if (frame[0] == 0) break;
            Assert.Equal(12, frame[0]);
            Assert.InRange(frame.Length, 2, 32769);
            downloaded.Write(frame.AsSpan(1));
        }
        Assert.Equal(data, downloaded.ToArray());
        Assert.Equal("phone/missing", Encoding.UTF8.GetString(await ReadBlock(receive)));
        Assert.Equal(6, (await ReadBlock(receive))[0]);
        Assert.Empty(await ReadBlock(receive));
        var multi = (await receive.ReceiveAsync(token)).AsArray();
        Assert.Equal(-13, multi[1].AsInt64());
        Assert.Equal(-6, multi[3].AsDictionary()["phone/missing"].AsDictionary().GetInt64("DLFileErrorCode"));
    }

    [Fact]
    public async Task OutOfSpaceAndInterruptedTransfersCannotReplaceFinishedBackup()
    {
        using (var store = new BackupStorage(root, "phone"))
        {
            MakeSnapshot(store.WorkingSnapshot);
            store.Publish();
        }
        using (var store = new BackupStorage(root, "phone"))
        {
            using var input = new MemoryStream();
            var send = new BackupWire(input);
            await send.SendAsync(new PlistArray { "DLMessageGetFreeDiskSpace" }, default);
            await send.SendAsync(new PlistArray { "DLMessagePurgeDiskSpace", 9L << 30 }, default);
            await send.SendAsync(Result(new() { ["ErrorDescription"] = "Insufficient free disk space" }, 105), default);
            using var stream = new ReplayStream(input.ToArray());
            var ex = await Assert.ThrowsAsync<MobileBackupException>(() => new DeviceLink(stream, store.WorkRoot).RunAsync(null, default));
            Assert.Equal(105, ex.ErrorCode);
            Assert.Equal(9L << 30, ex.RequestedPurgeBytes);
            Assert.Contains("Insufficient free disk space", ex.Message);
            Assert.Contains("9.00 GiB (9663676416 bytes)", ex.Message);
            stream.Written.Position = 0;
            var reply = new BackupWire(stream.Written);
            long reported = (await reply.ReceiveAsync(default)).AsArray()[3].AsInt64();
            Assert.True(reported > 0);
            Assert.Equal(reported, ex.DestinationFreeBytes);
            Assert.Equal(-1, (await reply.ReceiveAsync(default)).AsArray()[1].AsInt64());

            input.SetLength(0);
            await send.SendAsync(new PlistArray { "DLMessageUploadFiles" }, default);
            await send.WriteBlockAsync("name"u8.ToArray(), null, default);
            await send.WriteBlockAsync("phone/Manifest.db"u8.ToArray(), null, default);
            input.Write(new byte[] { 0, 0, 1, 0, 12, 1 });
            using var broken = new ReplayStream(input.ToArray());
            await Assert.ThrowsAsync<EndOfStreamException>(() => new DeviceLink(broken, store.WorkRoot).RunAsync(null, default));
            Assert.ThrowsAny<IOException>(() => store.Publish());
            Assert.ThrowsAny<IOException>(() => new BackupStorage(root, "phone"));
        }
        using var retry = new BackupStorage(root, "phone");
        Assert.False(Directory.Exists(retry.WorkingSnapshot));
        Assert.Equal("good", File.ReadAllText(Path.Combine(retry.Snapshot, "Manifest.db")));
        await BackupStorage.CopyAsync(retry.Snapshot, retry.WorkingSnapshot, default);
        File.WriteAllText(Path.Combine(retry.WorkingSnapshot, "Manifest.db"), "new");
        retry.Publish();
        Assert.Equal("new", File.ReadAllText(Path.Combine(retry.Snapshot, "Manifest.db")));
    }

    [Theory]
    [InlineData(null, 10L, null, null)]
    [InlineData(100L, null, null, null)]
    [InlineData(100L, 110L, null, null)]
    [InlineData(100L, -1L, null, null)]
    [InlineData(100L, 0L, 100L, true)]
    [InlineData(100L, 20L, 80L, false)]
    public void SpaceComparisonDoesNotTreatUnknownValuesAsFreeSpace(long? capacity, long? free, long? used, bool? smaller)
    {
        var info = new BackupSpaceInfo(80, capacity, free);
        Assert.Equal(used, info.DeviceDataUsedBytes);
        Assert.Equal(smaller, info.DestinationSmallerThanDeviceUsage);
    }

    [Fact]
    public void SpaceCheckDoesNotCreateFoldersOrTreatFilesAsVolumes()
    {
        string child = Path.Combine(root, "child");
        string destination = Path.Combine(child, "snapshot");
        Assert.True(BackupStorage.AvailableBytes(destination) > 0);
        Assert.False(Directory.Exists(child));
        File.WriteAllText(child, "preserve");
        Assert.Throws<IOException>(() => BackupStorage.AvailableBytes(destination));
        Assert.Equal("preserve", File.ReadAllText(child));
    }

    [Fact]
    public void EncryptedRestoreRequiresItsPasswordAndSelectsExplicitDevice()
    {
        var manifest = new PlistDictionary { ["IsEncrypted"] = true };
        Assert.Throws<ArgumentException>(() => MobileBackupClient.RestoreRequest("target", "source", manifest, new()));
        var request = MobileBackupClient.RestoreRequest("target", "source", manifest,
            new() { Password = "test-only", Reboot = false, RestoreSystemFiles = true });
        Assert.Equal("Restore", request.GetString("MessageName"));
        Assert.Equal("source", request.GetString("SourceIdentifier"));
        Assert.Equal("target", request.GetString("TargetIdentifier"));
        var options = request.GetDictionary("Options")!;
        Assert.Equal("test-only", options.GetString("Password"));
        Assert.False(options.GetBoolean("RestoreShouldReboot"));
        Assert.False(options.GetBoolean("RemoveItemsNotRestored"));
        Assert.True(options.GetBoolean("RestoreSystemFiles"));
    }

    [Theory]
    [InlineData("sms")]
    [InlineData(null)]
    public void FilteredPublicationCannotReplaceOrSeedAFullSnapshot(string? preset)
    {
        var selection = preset == null ? new BackupSelection(onlyRegex: ["SMS"]) : new BackupSelection([preset]);
        using var full = BackupStorage.ForBackup(root, "phone", new BackupSelection());
        MakeSnapshot(full.WorkingSnapshot);
        full.Publish();
        string path;
        using (var partial = BackupStorage.ForBackup(root, "phone", selection))
        {
            MakeSnapshot(partial.WorkingSnapshot);
            File.WriteAllText(Path.Combine(partial.WorkingSnapshot, "Manifest.db"), "partial");
            partial.PublishBackup(selection);
            path = partial.Snapshot;
        }
        Assert.Equal("good", File.ReadAllText(Path.Combine(full.Snapshot, "Manifest.db")));
        BackupStorage.ValidateRestoreSource(full.Snapshot);
        Assert.Equal("partial", File.ReadAllText(Path.Combine(path, "Manifest.db")));
        Assert.Throws<InvalidDataException>(() => BackupStorage.ValidateRestoreSource(path));
        Assert.Throws<InvalidDataException>(() => BackupStorage.ForBackup(Path.GetDirectoryName(path)!, "phone", null));
        using (var interrupted = BackupStorage.ForBackup(root, "phone", selection))
            MakeSnapshot(interrupted.WorkingSnapshot);
        Assert.Equal("partial", File.ReadAllText(Path.Combine(path, "Manifest.db")));
    }

    [Fact]
    public void FailedPublicationKeepsCompletedSnapshotAndRetriesOnNextOpen()
    {
        using (var first = new BackupStorage(root, "phone"))
        {
            MakeSnapshot(first.WorkingSnapshot);
            // An occupied destination makes the rename fail without modifying that entry.
            File.WriteAllText(first.Snapshot, "occupied");
            Assert.ThrowsAny<IOException>(first.Publish);
        }
        Assert.Equal("occupied", File.ReadAllText(Path.Combine(root, "phone")));
        File.Delete(Path.Combine(root, "phone"));
        using var recovered = new BackupStorage(root, "phone");
        Assert.Equal("good", File.ReadAllText(Path.Combine(recovered.Snapshot, "Manifest.db")));
        Assert.False(Directory.Exists(recovered.WorkingSnapshot));
    }

    [Fact]
    public void PublishesWhileAnotherProcessHasAStagedFileOpenForReading()
    {
        using var store = new BackupStorage(root, "phone");
        MakeSnapshot(store.WorkingSnapshot);
        using var reader = new FileStream(Path.Combine(store.WorkingSnapshot, "Manifest.db"), FileMode.Open, FileAccess.Read, FileShare.Read);
        store.Publish();
        Assert.Equal("good", File.ReadAllText(Path.Combine(store.Snapshot, "Manifest.db")));
        BackupStorage.ValidateSnapshot(store.Snapshot);
    }

    [Fact]
    public void ResumesInterruptedFileByFilePublicationBeforeExposingFinishedStatus()
    {
        string state = Path.Combine(root, ".imobiledevice-managed", "phone");
        MakeSnapshot(Path.Combine(state, "work", "phone"));
        Directory.CreateDirectory(Path.Combine(root, "phone"));
        File.WriteAllText(Path.Combine(root, "phone", "Manifest.db"), "part");
        File.WriteAllText(Path.Combine(state, "copying"), "");
        File.WriteAllText(Path.Combine(state, "ready"), "");
        using var recovered = new BackupStorage(root, "phone");
        BackupStorage.ValidateSnapshot(recovered.Snapshot);
        Assert.Equal("good", File.ReadAllText(Path.Combine(recovered.Snapshot, "Manifest.db")));
        Assert.False(File.Exists(Path.Combine(state, "ready")));
    }

    [Fact]
    public async Task UnlocksManifestKeyAndListsAgainstAPrivateMetadataOnlyCopy()
    {
        var manifest = EncryptedTestManifest();
        Assert.Equal(Enumerable.Repeat((byte)4, 32), BackupManifest.UnlockManifestKey(manifest, "test-only"));
        Assert.Throws<CryptographicException>(() => BackupManifest.UnlockManifestKey(manifest, "incorrect"));
        using var store = new BackupStorage(root, "phone");
        MakeSnapshot(store.Snapshot);
        File.WriteAllBytes(Path.Combine(store.Snapshot, "Manifest.plist"), PlistSerializer.WriteBinary(manifest));
        File.WriteAllText(Path.Combine(store.Snapshot, "payload"), "omit from manifest listing");
        using var aes = Aes.Create();
        aes.Key = Enumerable.Repeat((byte)4, 32).ToArray();
        byte[] plain = RandomNumberGenerator.GetBytes(512);
        byte[] encrypted = aes.EncryptCbc(plain, new byte[16], PaddingMode.None);
        File.WriteAllBytes(Path.Combine(store.Snapshot, "Manifest.db"), encrypted);
        await BackupManifest.PrepareListAsync(store, "test-only", default);
        Assert.Equal(plain, File.ReadAllBytes(Path.Combine(store.WorkingSnapshot, "Manifest.db")));
        Assert.False(BackupStorage.ReadMetadata(store.WorkingSnapshot, "Manifest.plist").GetBoolean("IsEncrypted"));
        Assert.False(File.Exists(Path.Combine(store.WorkingSnapshot, "payload")));
        Assert.Equal(encrypted, File.ReadAllBytes(Path.Combine(store.Snapshot, "Manifest.db")));
    }

    [Fact]
    public async Task LegacyListVerifiesPasswordAndPreservesIndexAndOriginalMetadata()
    {
        using var store = new BackupStorage(root, "old");
        MakeSnapshot(store.Snapshot);
        var manifest = EncryptedTestManifest();
        manifest.Remove("ManifestKey");
        File.WriteAllBytes(Path.Combine(store.Snapshot, "Manifest.plist"), PlistSerializer.WriteBinary(manifest));
        File.Delete(Path.Combine(store.Snapshot, "Manifest.db"));
        File.WriteAllBytes(Path.Combine(store.Snapshot, "Manifest.mbdb"), [109,98,100,98,5,0]);
        File.WriteAllBytes(Path.Combine(store.Snapshot, "Manifest.mbdx"), [1,2,3]);
        await Assert.ThrowsAsync<CryptographicException>(() => BackupManifest.PrepareListAsync(store, "wrong", default));
        Directory.Delete(store.WorkingSnapshot, true);
        await BackupManifest.PrepareListAsync(store, "test-only", default);
        Assert.True(BackupStorage.ReadMetadata(store.Snapshot, "Manifest.plist").GetBoolean("IsEncrypted"));
        Assert.False(BackupStorage.ReadMetadata(store.WorkingSnapshot, "Manifest.plist").GetBoolean("IsEncrypted"));
        Assert.Equal(new byte[] {1,2,3}, File.ReadAllBytes(Path.Combine(store.WorkingSnapshot, "Manifest.mbdx")));
    }

    [Fact]
    public async Task FilteredPlaceholdersFollowDeviceMovesAndCopiesBeforeCleanup()
    {
        using var input = new MemoryStream();
        var wire = new BackupWire(input);
        await wire.SendAsync(new PlistArray { "DLMessageUploadFiles", new PlistArray() }, default);
        foreach (string name in new[] { "keep", "discard" })
        {
            await wire.WriteBlockAsync(Encoding.UTF8.GetBytes(name), null, default);
            await wire.WriteBlockAsync(Encoding.UTF8.GetBytes("phone/temp/" + name), null, default);
            await wire.WriteBlockAsync(new byte[] {1,2}, 12, default);
            await wire.WriteBlockAsync(default, 0, default);
        }
        await wire.WriteBlockAsync(default, null, default);
        await wire.SendAsync(new PlistArray { "DLMessageMoveItems", new PlistDictionary { ["phone/temp"] = "phone/first" } }, default);
        await wire.SendAsync(new PlistArray { "DLMessageCopyItem", "phone/first", "phone/second" }, default);
        await wire.SendAsync(Result(new()), default);
        using var stream = new ReplayStream(input.ToArray());
        var link = new DeviceLink(stream, root, new BackupSelection(onlyRegex: ["^keep$"]));
        await link.RunAsync(null, default);
        link.CleanDiscardedFiles();
        foreach (string folder in new[] {"first","second"})
        {
            Assert.False(File.Exists(Path.Combine(root,"phone",folder,"discard")));
            Assert.Equal(new byte[] {1,2}, File.ReadAllBytes(Path.Combine(root,"phone",folder,"keep")));
        }
    }

    internal static PlistDictionary EncryptedTestManifest()
    {
        using var bag = new MemoryStream();
        void Tag(string name, byte[] value)
        {
            bag.Write(Encoding.ASCII.GetBytes(name));
            byte[] size = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(size, value.Length);
            bag.Write(size);
            bag.Write(value);
        }
        Tag("DPSL", Enumerable.Repeat((byte)1, 20).ToArray());
        Tag("DPIC", [0, 0, 0, 40]);
        Tag("SALT", Enumerable.Repeat((byte)2, 20).ToArray());
        Tag("ITER", [0, 0, 0, 30]);
        Tag("CLAS", [0, 0, 0, 4]);
        Tag("WRAP", [0, 0, 0, 2]);
        Tag("WPKY", Convert.FromHexString("08bedabe8a44b15b4339b31ba2af0b9e90ab1c2bd0077a89ab2fee1306834213ac8ca54def8f2e1f"));
        return new PlistDictionary { ["IsEncrypted"] = true, ["BackupKeyBag"] = bag.ToArray(),
            ["ManifestKey"] = Convert.FromHexString("040000007110096028c88fef02a272bb688962295f2d4579069d7cbcb9e8bc5143bbe330ba69c0f968eaccb4") };
    }

    [Fact]
    public async Task ExtractsHashedPayloadFromAnUnencryptedSnapshotWithoutADevice()
    {
        string folder = Path.Combine(root, "phone");
        MakeSnapshot(folder);
        byte[] data = RandomNumberGenerator.GetBytes(98305);
        string id = Convert.ToHexString(SHA1.HashData("HomeDomain-Library/file"u8)).ToLowerInvariant();
        Directory.CreateDirectory(Path.Combine(folder, id[..2]));
        File.WriteAllBytes(Path.Combine(folder, id[..2], id), data);
        using var output = new MemoryStream();
        await MobileBackupClient.ExtractFileAsync(root, "phone", "HomeDomain", "Library/file", output);
        Assert.Equal(data, output.ToArray());
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData("dir/file:stream")]
    [InlineData("/absolute")]
    [InlineData("dir/CON.txt")]
    public void DevicePathsStayInsideWorkingDirectory(string path) =>
        Assert.Throws<InvalidDataException>(() => BackupStorage.Resolve(root, path));

    internal static void MakeSnapshot(string folder)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "Info.plist"), PlistSerializer.WriteXml(new PlistDictionary()));
        File.WriteAllBytes(Path.Combine(folder, "Status.plist"), PlistSerializer.WriteBinary(new PlistDictionary { ["SnapshotState"] = "finished" }));
        File.WriteAllBytes(Path.Combine(folder, "Manifest.plist"), PlistSerializer.WriteBinary(new PlistDictionary { ["IsEncrypted"] = false }));
        File.WriteAllText(Path.Combine(folder, "Manifest.db"), "good");
    }

    internal static PlistArray Result(PlistDictionary reply, int code = 0)
    {
        reply["ErrorCode"] = code;
        return new PlistArray { "DLMessageProcessMessage", reply };
    }
    internal static async Task<byte[]> ReadBlock(BackupWire wire) =>
        await wire.ReadBytesAsync(await wire.ReadLengthAsync(default), 100000, default);

    private sealed class ReplayStream(byte[] input) : MemoryStream(input)
    {
        public MemoryStream Written { get; } = new();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => Written.WriteAsync(buffer, ct);
    }
    public void Dispose() => Directory.Delete(root, true);
}
