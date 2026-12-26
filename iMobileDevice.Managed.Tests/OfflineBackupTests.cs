namespace iMobileDevice.Managed.Tests;

using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using iMobileDevice.Managed.Backup;
using iMobileDevice.Managed.Dvt;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Tools;
using Xunit;

public sealed class OfflineBackupTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory();
    private string Snapshot => Path.Combine(root.FullName, "AB-CD");
    private static readonly string Id = new('b', 40);
    private const string Domain = "HomeDomain";
    private const string Relative = "Library/Owner's report.txt";
    private static readonly byte[] Content = "local only 设备"u8.ToArray();

    private async Task CreateAsync(bool encrypted, bool duplicate = false)
    {
        MobileBackupTests.MakeSnapshot(Snapshot);
        string dbPath = Path.Combine(Snapshot, "Manifest.db");
        File.Delete(dbPath);
        var manifest = MobileBackupTests.EncryptedTestManifest();
        using (var db = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "CREATE TABLE Files(fileID TEXT,domain TEXT,relativePath TEXT,flags INTEGER,file BLOB);" +
                "INSERT INTO Files VALUES (@id,@domain,@path,1,@file); INSERT INTO Files VALUES ('dir','ignored','dir',2,NULL)";
            cmd.Parameters.AddWithValue("@id", Id);
            cmd.Parameters.AddWithValue("@domain", Domain);
            cmd.Parameters.AddWithValue("@path", Relative);
            cmd.Parameters.AddWithValue("@file", NsKeyedArchiver.Archive(new Dictionary<string,object?>
            {
                ["EncryptionKey"] = manifest.GetData("ManifestKey"), ["Size"] = (long)Content.Length
            }));
            cmd.ExecuteNonQuery();
            if (duplicate)
            {
                cmd.CommandText = "INSERT INTO Files SELECT * FROM Files WHERE flags = 1";
                cmd.ExecuteNonQuery();
            }
        }
        var payload = Content;
        if (encrypted)
        {
            var index = new MemoryStream(await File.ReadAllBytesAsync(dbPath));
            await using (var encryptedDb = File.Create(dbPath))
                await MobileBackupClient.WriteManifestDatabaseAsync(index, encryptedDb, manifest, "test-only");
            await File.WriteAllBytesAsync(Path.Combine(Snapshot, "Manifest.plist"), PlistSerializer.WriteBinary(manifest));
            using var aes = Aes.Create();
            aes.Key = Enumerable.Repeat((byte)4, 32).ToArray();
            payload = aes.EncryptCbc(Content, new byte[16]);
        }
        Directory.CreateDirectory(Path.Combine(Snapshot, Id[..2]));
        await File.WriteAllBytesAsync(Path.Combine(Snapshot, Id[..2], Id), payload);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EmptyAndLegacyPlaintextFilesRemainReadable(bool includeSize)
    {
        await CreateAsync(false);
        using (var db = new SqliteConnection($"Data Source={Path.Combine(Snapshot, "Manifest.db")};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "UPDATE Files SET file=@metadata WHERE flags=1";
            cmd.Parameters.AddWithValue("@metadata", includeSize
                ? NsKeyedArchiver.Archive(new NsKeyedArchiver.Instance("MBFile", new() { ["Size"] = 0L }))
                : DBNull.Value);
            cmd.ExecuteNonQuery();
        }
        if (includeSize) await File.WriteAllBytesAsync(Path.Combine(Snapshot, Id[..2], Id), []);
        await using var backup = await OfflineBackup.OpenAsync(Snapshot, SqliteFactory.Instance);
        using var output = new MemoryStream();
        await backup.ExtractAsync(Domain, Relative, output);
        Assert.Equal(includeSize ? Array.Empty<byte>() : Content, output.ToArray());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(100)]
    public async Task ExtractAndUnpackRejectIncorrectPlaintextSizeBeforePublishing(int size)
    {
        await CreateAsync(false);
        await File.WriteAllBytesAsync(Path.Combine(Snapshot, Id[..2], Id), new byte[size]);
        await using var backup = await OfflineBackup.OpenAsync(Snapshot, SqliteFactory.Instance);
        using var output = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() => backup.ExtractAsync(Domain, Relative, output));
        Assert.Empty(output.ToArray());
        await Assert.ThrowsAsync<InvalidDataException>(() => backup.UnpackAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ListExtractAndPublishDoNotModifySnapshot(bool encrypted)
    {
        await CreateAsync(encrypted);
        var db = Path.Combine(Snapshot, "Manifest.db");
        var original = await File.ReadAllBytesAsync(db);
        await using (var backup = await OfflineBackup.OpenAsync(Snapshot, SqliteFactory.Instance, encrypted ? "test-only" : null))
        {
            Assert.Equal(encrypted, backup.IsEncrypted);
            var entries = new List<BackupFileEntry>();
            await foreach (var entry in backup.ListFilesAsync()) entries.Add(entry);
            Assert.Equal(new BackupFileEntry(Id, Domain, Relative), Assert.Single(entries));
            using var data = new MemoryStream();
            await backup.ExtractAsync(Domain, Relative, data);
            Assert.Equal(Content, data.ToArray());
            await Assert.ThrowsAsync<FileNotFoundException>(() => backup.ExtractAsync(Domain, "missing", data));
            string output = await backup.UnpackAsync();
            Assert.Equal(Content, await File.ReadAllBytesAsync(Path.Combine(output, Domain, Relative)));
            await Assert.ThrowsAsync<IOException>(() => backup.UnpackAsync());
        }
        Assert.Equal(original, await File.ReadAllBytesAsync(db));
        Assert.Empty(root.EnumerateFiles("index.db", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task MissingOrWrongPasswordAndCancellationNeverPublish()
    {
        await CreateAsync(true);
        await Assert.ThrowsAsync<ArgumentException>(() => OfflineBackup.OpenAsync(Snapshot, SqliteFactory.Instance));
        await Assert.ThrowsAsync<CryptographicException>(() => OfflineBackup.OpenAsync(Snapshot, SqliteFactory.Instance, "wrong"));
        Assert.Empty(root.EnumerateFiles("index.db", SearchOption.AllDirectories));
        await using var backup = await OfflineBackup.OpenAsync(Snapshot, SqliteFactory.Instance, "test-only");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => backup.UnpackAsync(cancellationToken: new CancellationToken(true)));
        Assert.False(Directory.Exists(Snapshot + ".unback"));
    }

    [Fact]
    public async Task DuplicateRecordsDoNotProduceOutput()
    {
        await CreateAsync(true, duplicate: true);
        await using var backup = await OfflineBackup.OpenAsync(Snapshot, SqliteFactory.Instance, "test-only");
        using var output = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() => backup.ExtractAsync(Domain, Relative, output));
        Assert.Equal(0, output.Length);
        await Assert.ThrowsAsync<IOException>(() => backup.UnpackAsync());
        Assert.False(Directory.Exists(Snapshot + ".unback"));
    }

    [Fact]
    public async Task OfflineCliExtractsWithoutADeviceAndNeverOverwrites()
    {
        await CreateAsync(true);
        string destination = Path.Combine(root.FullName, "output.txt");
        string[] argv = ["backup2", "extract", Domain, Relative, root.FullName, "--source", "AB-CD",
            "--offline", "--password", "test-only", "--output", destination];
        Assert.Equal(0, await Program.Main(argv));
        Assert.Equal(Content, await File.ReadAllBytesAsync(destination));
        await File.WriteAllTextAsync(destination, "keep");
        Assert.Equal(1, await Program.Main(argv));
        Assert.Equal("keep", await File.ReadAllTextAsync(destination));
        Assert.Equal(1, await Program.Main([..argv, "--udid", "ABCD"]));
        Assert.Equal(1, await Program.Main([..argv, "--source", "../elsewhere"]));
    }

    public void Dispose() => root.Delete(true);
}
