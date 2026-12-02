namespace iMobileDevice.Managed.Tests;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using iMobileDevice.Collect;
using iMobileDevice.Managed.Afc;
using iMobileDevice.Managed.Backup;
using iMobileDevice.Managed.Collection;
using iMobileDevice.Managed.Dvt;
using iMobileDevice.Managed.Services;
using Microsoft.Data.Sqlite;
using Xunit;

public sealed class CollectionTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("managed-collection-test-").FullName;
    public void Dispose() => Directory.Delete(root, true);

    [Fact]
    public async Task CollectTreeThenDetectChangedAndMissingFilesOffline()
    {
        var data = new byte[1024 * 1024 + 19];
        Random.Shared.NextBytes(data);
        using var writer = new CollectionWriter(root, new("test") { AfcPaths = ["/fixtures"] });
        await using (var device = new AfcTransferTests.SimulatedAfcServer())
        {
            device.AddDirectory("/fixtures/empty-dir");
            device.AddFile("/fixtures/empty-file", []);
            device.AddFile("/fixtures/image", data);
            device.AddFile("/another", "target"u8.ToArray());
            device.AddSymlink("/fixtures/link", "/another");
            await using var client = device.CreateClient();
            await DeviceCollection.ReadTreeAsync(writer, client, AfcClient.ServiceName, "/fixtures", null, default);
        }
        Assert.Equal("complete", (await writer.FinishAsync()).Status);
        Assert.Equal(new VerificationResult("complete", 3, 0), await CollectionBundle.VerifyAsync(root));
        Assert.Contains(CollectionBundle.ReadEntries(root), e => e is { Source: "/fixtures/link", Kind: "link" });
        var entries = CollectionBundle.ReadEntries(root).Where(e => e.Kind != "link").ToDictionary(e => e.Source);
        Assert.Equal("/another", entries["/fixtures/link"].ResolvedSource);
        Assert.Equal("directory", entries["/fixtures/empty-dir"].Kind);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(data)), entries["/fixtures/image"].Sha256);
        Assert.NotNull(entries["/fixtures/image"].DeviceAttributes!["st_mtime"]);
        data[0] ^= 1;
        await File.WriteAllBytesAsync(CollectionBundle.Resolve(root, entries["/fixtures/image"].File!), data);
        File.Delete(CollectionBundle.Resolve(root, entries["/fixtures/empty-file"].File!));
        var failures = new List<string>();
        Assert.Equal(2, (await CollectionBundle.VerifyAsync(root, failures.Add)).IntegrityErrors);
        Assert.Contains(failures, f => f.Contains("/fixtures/image"));
        Assert.Contains(failures, f => f.Contains("/fixtures/empty-file"));
        Assert.Throws<IOException>(() => new CollectionWriter(root, new("test")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InterruptedTransferRetainsOnlyFinishedArtifacts(bool cancel)
    {
        using var writer = new CollectionWriter(root, new("test"));
        await using var device = new AfcTransferTests.SimulatedAfcServer();
        device.AddFile("/a", "done"u8.ToArray());
        device.AddFile("/b", new byte[1024 * 1024 + 1]);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        if (cancel) device.PauseReadOnChunk("/b", 2, reached, release);
        else device.FailReadOnChunk("/b", 2, AfcErrorCode.ServiceNotConnected);
        await using var afc = device.CreateClient();
        var transfer = DeviceCollection.ReadTreeAsync(writer, afc, AfcClient.ServiceName, "/", null, cts.Token);
        if (cancel)
        {
            try { await reached.Task.WaitAsync(cts.Token); cts.Cancel(); }
            finally { release.TrySetResult(); }
        }
        await transfer.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("partial", (await writer.FinishAsync()).Status);
        Assert.Equal(new VerificationResult("partial", 1, 0), await CollectionBundle.VerifyAsync(root));
        Assert.Contains(CollectionBundle.ReadEntries(root), e => e is { Source: "/b", Kind: "error", Error: not null });
        Assert.Single(Directory.GetFiles(Path.Combine(root, "files")));
    }

    [Fact]
    public async Task TimelineUsesVerifiedOriginalsAndKnownOffsets()
    {
        using var writer = new CollectionWriter(root, new("test"));
        var source = new CollectionEntry(CrashReportsClient.CopyServiceName, "/Test.ips", "file");
        const string crash = "{\"app_name\":\"Test\",\"timestamp\":\"2026-01-02 12:34:56.000 +0800\"}\n{}";
        await writer.CaptureAsync(source, s => s.WriteAsync(Encoding.UTF8.GetBytes(crash)).AsTask());
        await writer.FinishAsync();
        using var output = new StringWriter();
        using var errors = new StringWriter();
        Assert.Equal(0, await Timeline.WriteAsync(root, output, errors, null, default));
        using var ev = JsonDocument.Parse(output.ToString());
        var row = ev.RootElement;
        Assert.Equal("2026-01-02T04:34:56.0000000Z", row.GetProperty("utc").GetString());
        Assert.Equal(CollectionBundle.ReadEntries(root).Single().Sha256, row.GetProperty("sha256").GetString());
        Assert.Null(Timeline.ParseZoned("2026-01-02 12:34:56"));
        File.WriteAllText(CollectionBundle.Resolve(root, CollectionBundle.ReadEntries(root).Single().File!), "changed");
        output.GetStringBuilder().Clear();
        Assert.Equal(1, await Timeline.WriteAsync(root, output, errors, null, default));
        Assert.Empty(output.ToString());
    }

    [Fact]
    public async Task ReadsBackupIndexWithWalInPrivateCopyAndSeedsOnlyVerifiedSnapshot()
    {
        string previous = Path.Combine(root, "previous");
        using var writer = new CollectionWriter(previous, new("AB-CD") { Backup = true });
        string snapshot = Directory.CreateDirectory(Path.Combine(previous, "backup", "AB-CD")).FullName;
        MobileBackupTests.MakeSnapshot(snapshot);
        string database = Path.Combine(snapshot, "Manifest.db");
        string live = Path.Combine(root, "live.sqlite");
        // Keep the WAL open while copying the database and sidecars, just like a captured snapshot.
        using var db = new SqliteConnection($"Data Source={live};Pooling=False");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "PRAGMA journal_mode=WAL; CREATE TABLE Files(fileID TEXT, domain TEXT, relativePath TEXT, flags INTEGER, file BLOB)";
        command.ExecuteNonQuery();
        command.CommandText = "INSERT INTO Files VALUES ('1234', 'HomeDomain', 'Documents/test', 1, $metadata)";
        command.Parameters.AddWithValue("$metadata", NsKeyedArchiver.Archive(new Dictionary<string, object?> { ["LastModified"] = 1735689600L }));
        command.ExecuteNonQuery();
        foreach (string suffix in new[] { "", "-wal", "-shm" })
        {
            using var input = new FileStream(live + suffix, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var destination = File.Create(database + suffix);
            input.CopyTo(destination);
        }
        db.Close();
        Directory.CreateDirectory(Path.Combine(snapshot, "12"));
        File.WriteAllText(Path.Combine(snapshot, "12", "1234"), "test");
        await DeviceCollection.IndexBackupAsync(writer, snapshot, default);
        await writer.FinishAsync();
        using var output = new StringWriter();
        using var errors = new StringWriter();
        Assert.Equal(0, await Timeline.WriteAsync(previous, output, errors, null, default));
        using var ev = JsonDocument.Parse(output.ToString());
        Assert.Equal("2025-01-01T00:00:00.0000000Z", ev.RootElement.GetProperty("utc").GetString());
        var detail = ev.RootElement.GetProperty("details");
        Assert.Equal("HomeDomain", detail.GetProperty("domain").GetString());
        Assert.True(detail.GetProperty("companions").TryGetProperty("Manifest.db-wal", out _));
        Assert.Equal(Convert.ToHexString(SHA256.HashData("test"u8)), detail.GetProperty("payloadSha256").GetString());
        Assert.Equal(0, (await CollectionBundle.VerifyAsync(previous)).IntegrityErrors);
        using var next = new CollectionWriter(Path.Combine(root, "next"), new("abcd"));
        string seed = Path.Combine(root, "seed");
        await DeviceCollection.SeedBackupAsync(previous, seed, "abcd", next, default);
        Assert.Equal("test", File.ReadAllText(Path.Combine(seed, "12", "1234")));
        await Assert.ThrowsAsync<InvalidDataException>(() => DeviceCollection.SeedBackupAsync(previous, seed, "another", next, default));
    }

    [Fact]
    public async Task EncryptedIndexRequiresTheKnownPasswordAndPreservesCiphertext()
    {
        using var writer = new CollectionWriter(root, new("test") { Backup = true });
        string snapshot = Directory.CreateDirectory(Path.Combine(root, "backup", "test")).FullName;
        MobileBackupTests.MakeSnapshot(snapshot);
        string database = Path.Combine(snapshot, "Manifest.db");
        File.Delete(database);
        using (var db = new SqliteConnection($"Data Source={database};Pooling=False"))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "CREATE TABLE Files(fileID TEXT, domain TEXT, relativePath TEXT, flags INTEGER, file BLOB);" +
                "INSERT INTO Files VALUES ('ab', 'HomeDomain', 'sample', 1, NULL)";
            command.ExecuteNonQuery();
        }
        var manifest = MobileBackupTests.EncryptedTestManifest();
        File.WriteAllBytes(Path.Combine(snapshot, "Manifest.plist"), iMobileDevice.Managed.Plist.PlistSerializer.WriteBinary(manifest));
        using var aes = Aes.Create();
        aes.Key = Enumerable.Repeat((byte)4, 32).ToArray();
        byte[] ciphertext = aes.EncryptCbc(File.ReadAllBytes(database), new byte[16], PaddingMode.None);
        File.WriteAllBytes(database, ciphertext);
        await DeviceCollection.IndexBackupAsync(writer, snapshot, default);
        await writer.FinishAsync();
        using var output = new StringWriter();
        using var errors = new StringWriter();
        Assert.Equal(2, await Timeline.WriteAsync(root, output, errors, null, default));
        Assert.Equal(2, await Timeline.WriteAsync(root, output, errors, "incorrect", default));
        Assert.Empty(output.ToString());
        Assert.Equal(0, await Timeline.WriteAsync(root, output, errors, "test-only", default));
        Assert.Contains("HomeDomain", output.ToString());
        Assert.Equal(ciphertext, File.ReadAllBytes(database));
    }

    [Fact]
    public async Task InterruptedLiveWindowPreservesReceivedRecordsAndDropCount()
    {
        using var writer = new CollectionWriter(root, new("test") { ObserveSeconds = 5 });
        await LiveCollection.RecordAsync(writer, DvtClient.DtServiceHubName, "sysmontap", 5, default, default, async emit =>
        {
            await emit("processBatch", new { droppedMessages = 2 });
            throw new EndOfStreamException("disconnected");
        }, () => 2);
        Assert.Equal("partial", (await writer.FinishAsync()).Status);
        var entries = CollectionBundle.ReadEntries(root).ToList();
        Assert.Contains("dropped 2", entries.Single(e => e.Error != null).Error);
        string path = CollectionBundle.Resolve(root, entries.Single(e => e.File != null).File!);
        var lines = File.ReadAllLines(path);
        Assert.Equal(3, lines.Length);
        using var end = JsonDocument.Parse(lines[^1]);
        Assert.Equal(2, end.RootElement.GetProperty("data").GetProperty("droppedMessages").GetInt64());
        Assert.Contains("disconnected", end.RootElement.GetProperty("data").GetProperty("error").GetString());
        Assert.Equal(0, (await CollectionBundle.VerifyAsync(root)).IntegrityErrors);
    }

    [Fact]
    public void ProcessStartUsesTheDateRepresentationReturnedByTheDevice()
    {
        var fields = new Dictionary<string, object?> { ["pid"] = 2L, ["name"] = "demo", ["startDate"] = 5.5 };
        Assert.Equal(DateTimeOffset.UnixEpoch.AddSeconds(5.5), DeviceProcess.FromFields(fields).StartDate);
        fields["startDate"] = new Dictionary<string, object?> { ["$classname"] = "NSDate", ["NS.time"] = 5.5 };
        Assert.Equal(iMobileDevice.Managed.Plist.PlistDate.AppleEpoch.AddSeconds(5.5), DeviceProcess.FromFields(fields).StartDate);
    }

    [Fact]
    public void ReadsLegacyBackupIndexAndRejectsTruncation()
    {
        string path = Path.Combine(root, "Manifest.mbdb");
        // One record at byte 6, empty optional fields, a 4-byte file and one extended attribute.
        byte[] record = Convert.FromHexString("6D6264620500" +
            "0004486F6D65000161FFFFFFFFFFFF" +
            "81A40000000000000001000001F5000001F5" +
            "00000001000000020000000300000000000000040101" + "000178000179");
        File.WriteAllBytes(path, record);
        var row = Assert.Single(LegacyBackupIndex.Read(path));
        Assert.Equal((6L, "Home", "a", 1u, 2u, 3u, 4UL), (row.Offset, row.Domain, row.Path, row.Modified, row.Accessed, row.Changed, row.Size));
        File.WriteAllBytes(path, record[..^1]);
        Assert.Throws<EndOfStreamException>(() => LegacyBackupIndex.Read(path).ToArray());
    }

    [Fact]
    public async Task RejectsEditedIndexAndArtifactLinks()
    {
        using var writer = new CollectionWriter(root, new("test"));
        await writer.CaptureAsync(new("com.apple.afc", "/a", "file"), s => s.WriteAsync("test"u8.ToArray()).AsTask());
        await writer.FinishAsync();
        string index = Path.Combine(root, "entries.jsonl");
        string original = File.ReadAllText(index);
        string relative = CollectionBundle.ReadEntries(root).Single().File!;
        File.WriteAllText(index, original.Replace(relative, "files/../manifest.json"));
        var result = await CollectionBundle.VerifyAsync(root);
        Assert.Equal(2, result.IntegrityErrors);
        if (OperatingSystem.IsWindows()) return; // Unprivileged Windows runners may not create symlinks.
        File.WriteAllText(index, original);
        string path = CollectionBundle.Resolve(root, relative);
        File.Delete(path);
        File.CreateSymbolicLink(path, index);
        Assert.Equal(1, (await CollectionBundle.VerifyAsync(root)).IntegrityErrors);
    }
}
