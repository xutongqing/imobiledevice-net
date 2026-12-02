namespace iMobileDevice.Collect;

using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using iMobileDevice.Managed.Backup;
using iMobileDevice.Managed.Collection;
using iMobileDevice.Managed.Dvt;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.Services;
using MetadataExtractor;
using MetadataExtractor.Formats.Exif;
using Microsoft.Data.Sqlite;
using Directory = System.IO.Directory;

/// <summary>Derives events from verified artifacts. SQLite databases are opened only in a private working directory.</summary>
internal static class Timeline
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string ParserVersion = typeof(Timeline).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    internal static async Task<int> WriteAsync(string root, TextWriter output, TextWriter errors, string? password, CancellationToken token)
    {
        var verification = await CollectionBundle.VerifyAsync(root, errors.WriteLine, token);
        if (verification.IntegrityErrors != 0) return 1;
        bool partial = verification.CollectionStatus != "complete";
        var entries = CollectionBundle.ReadEntries(root).Where(e => e.File != null).ToList();
        string working = Directory.CreateTempSubdirectory("imobile-timeline-").FullName;
        try
        {
            using var events = new SqliteConnection(new SqliteConnectionStringBuilder {
                DataSource = Path.Combine(working, "events.sqlite"), Pooling = false }.ToString());
            events.Open();
            using var insert = events.CreateCommand();
            insert.CommandText = "CREATE TABLE Events (utc TEXT, event TEXT NOT NULL)";
            insert.ExecuteNonQuery();
            using var transaction = events.BeginTransaction();
            insert.Transaction = transaction;
            insert.CommandText = "INSERT INTO Events VALUES ($utc, $event)";
            var timeParam = insert.Parameters.Add("$utc", SqliteType.Text);
            var eventParam = insert.Parameters.Add("$event", SqliteType.Text);
            void Emit(CollectionEntry entry, string record, string field, string? rawTime, DateTimeOffset? timeUtc, object? details)
            {
                string? utc = timeUtc?.UtcDateTime.ToString("O", Invariant);
                timeParam.Value = (object?)utc ?? DBNull.Value;
                eventParam.Value = JsonSerializer.Serialize(new { parserVersion = ParserVersion, utc, rawTime, field, record, entry.Service, entry.Source,
                    entry.BundleId, entry.File, entry.Sha256, details }, Json);
                insert.ExecuteNonQuery();
            }

            foreach (var entry in entries)
            {
                token.ThrowIfCancellationRequested();
                string path = CollectionBundle.Resolve(root, entry.File!);
                try
                {
                    foreach (string field in new[] { "st_birthtime", "st_mtime" })
                        if (entry.DeviceAttributes?.TryGetValue(field, out string? value) == true && long.TryParse(value, Invariant, out long nanos))
                            Emit(entry, entry.Source, field, value, DateTimeOffset.UnixEpoch.AddTicks(nanos / 100), null);

                    string ext = Path.GetExtension(entry.Source).ToLowerInvariant();
                    if (entry.Service == MobileBackupClient.ServiceName && entry.Source == "Manifest.db")
                        await ReadBackupAsync(root, working, entries, entry, password, Emit, token);
                    else if (entry.Service == MobileBackupClient.ServiceName && entry.Source == "Manifest.mbdb")
                    {
                        var payloads = entries.Where(e => e.Service == MobileBackupClient.ServiceName).ToDictionary(e => e.Source);
                        foreach (var row in LegacyBackupIndex.Read(path))
                        {
                            token.ThrowIfCancellationRequested();
                            string record = $"offset {row.Offset}";
                            var details = new { row.Id, row.Domain, row.Path, row.Size, payloadSha256 = payloads.GetValueOrDefault(row.Id)?.Sha256 };
                            Emit(entry, record, "mtime", row.Modified.ToString(Invariant), DateTimeOffset.FromUnixTimeSeconds(row.Modified), details);
                            Emit(entry, record, "atime", row.Accessed.ToString(Invariant), DateTimeOffset.FromUnixTimeSeconds(row.Accessed), details);
                            Emit(entry, record, "ctime", row.Changed.ToString(Invariant), DateTimeOffset.FromUnixTimeSeconds(row.Changed), details);
                        }
                    }
                    else if (ext is ".ips" or ".crash" || entry.Source.EndsWith(".ips.synced", StringComparison.OrdinalIgnoreCase))
                    {
                        var crash = IpsCrashReport.Parse(await File.ReadAllTextAsync(path, token), entry.Source);
                        if (crash.Timestamp == null) throw new InvalidDataException("Crash report has no recognized timestamp.");
                        Emit(entry, crash.IsJsonIps ? "header.timestamp" : "Date/Time", "crash", crash.Timestamp,
                            ParseZoned(crash.Timestamp), new { crash.AppName, crash.BundleIdentifier, crash.ExceptionType, crash.Pid });
                    }
                    else if (ext is ".jpg" or ".jpeg" or ".tif" or ".tiff" or ".heic" or ".heif")
                    {
                        using var image = File.OpenRead(path);
                        var dirs = ImageMetadataReader.ReadMetadata(image);
                        var exif = dirs.OfType<ExifSubIfdDirectory>().FirstOrDefault();
                        string? raw = exif?.GetString(ExifDirectoryBase.TagDateTimeOriginal);
                        if (raw != null)
                        {
                            string? zone = exif!.GetString(0x9011); // EXIF OffsetTimeOriginal
                            string? fraction = exif!.GetString(0x9291); // SubSecTimeOriginal
                            string date = Regex.Replace(raw, @"^(\d{4}):(\d{2}):(\d{2})", "$1-$2-$3");
                            if (!string.IsNullOrEmpty(fraction) && fraction.All(char.IsAsciiDigit))
                                date += "." + fraction[..Math.Min(fraction.Length, 7)];
                            Emit(entry, "Exif.Photo.DateTimeOriginal", "photo", raw, ParseZoned(date + zone), new { zone, fraction });
                        }
                        else if (dirs.Any(d => d.HasError)) throw new InvalidDataException("Photo metadata could not be decoded.");
                    }
                    else if ((entry.Service == OsTraceClient.ServiceName && entry.Source == "syslog") ||
                             (entry.Service == DvtClient.DtServiceHubName && entry.Source == "sysmontap"))
                    {
                        int line = 0;
                        foreach (string json in File.ReadLines(path))
                        {
                            token.ThrowIfCancellationRequested();
                            using var doc = JsonDocument.Parse(json);
                            var data = doc.RootElement;
                            var kind = data.GetProperty("kind").GetString()!;
                            var payload = data.GetProperty("data");
                            string hostTime = data.GetProperty("utc").GetString()!;
                            string raw = kind == "log" ? payload.GetProperty("timestamp").GetString()! : hostTime;
                            Emit(entry, $"line {++line}", kind, raw, ParseZoned(raw), new { hostTime });
                        }
                    }
                }
                catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
                {
                    partial = true;
                    errors.WriteLine($"{entry.Source} ({entry.File}): {ex.Message}");
                }
            }
            transaction.Commit();
            using var select = events.CreateCommand();
            select.CommandText = "SELECT event FROM Events ORDER BY utc IS NULL, utc, rowid";
            using var rows = select.ExecuteReader();
            while (rows.Read())
            {
                token.ThrowIfCancellationRequested();
                await output.WriteLineAsync(rows.GetString(0));
            }
            return partial ? 2 : 0;
        }
        finally { Directory.Delete(working, recursive: true); }
    }

    // Never assign the examining host's timezone to a source timestamp without an offset.
    internal static DateTimeOffset? ParseZoned(string raw) =>
        Regex.IsMatch(raw.TrimEnd(), @"(?:Z|[+-]\d{2}:?\d{2})$", RegexOptions.IgnoreCase) &&
        DateTimeOffset.TryParse(raw, Invariant, DateTimeStyles.AllowWhiteSpaces, out var time) ? time.ToUniversalTime() : null;

    private delegate void AddEvent(CollectionEntry entry, string record, string field, string? raw, DateTimeOffset? utc, object? details);

    private static async Task ReadBackupAsync(string root, string working, List<CollectionEntry> entries, CollectionEntry db,
        string? password, AddEvent emit, CancellationToken token)
    {
        var backup = entries.Where(e => e.Service == MobileBackupClient.ServiceName).ToDictionary(e => e.Source, StringComparer.Ordinal);
        var plist = backup["Manifest.plist"];
        var manifest = PlistSerializer.Parse(await File.ReadAllBytesAsync(CollectionBundle.Resolve(root, plist.File!), token)).AsDictionary();
        string path = Path.Combine(working, "Manifest.db");
        await using (var source = File.OpenRead(CollectionBundle.Resolve(root, db.File!)))
        await using (var copy = File.Create(path))
            await MobileBackupClient.CopyManifestDatabaseAsync(source, copy, manifest, password, token);
        var companions = new Dictionary<string, string>();
        foreach (string suffix in new[] { "-wal", "-shm", "-journal" })
        {
            if (!backup.TryGetValue("Manifest.db" + suffix, out var sidecar)) continue;
            if (manifest.GetBoolean("IsEncrypted") == true)
                throw new NotSupportedException("Encrypted Manifest.db with journal sidecars requires separate decoding.");
            File.Copy(CollectionBundle.Resolve(root, sidecar.File!), path + suffix);
            companions.Add(sidecar.Source, sidecar.Sha256!);
        }
        // The private copy may need SQLite journal recovery before read-only queries.
        using var readerDb = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = path, Pooling = false, Mode = SqliteOpenMode.ReadWrite }.ToString());
        readerDb.Open();
        using var query = readerDb.CreateCommand();
        query.CommandText = "PRAGMA trusted_schema=OFF; PRAGMA query_only=ON";
        query.ExecuteNonQuery();
        query.CommandText = "SELECT fileID, domain, relativePath, flags, file FROM Files";
        using var rows = query.ExecuteReader();
        while (rows.Read())
        {
            token.ThrowIfCancellationRequested();
            string id = rows.GetString(0);
            string domain = rows.GetString(1), relativePath = rows.GetString(2);
            var payload = (id.Length >= 2 ? backup.GetValueOrDefault(id[..2] + "/" + id) : null) ?? backup.GetValueOrDefault(id);
            var details = new { domain, relativePath, flags = rows.GetInt64(3), payloadSha256 = payload?.Sha256, companions };
            bool hasDate = false;
            if (!rows.IsDBNull(4) && NsKeyedArchiver.Unarchive((byte[])rows[4]) is Dictionary<string, object?> attrs)
            {
                foreach (string field in new[] { "Birth", "LastModified", "LastStatusChange" })
                {
                    if (attrs.GetValueOrDefault(field) is not long seconds) continue;
                    emit(db, id, field, seconds.ToString(Invariant), DateTimeOffset.FromUnixTimeSeconds(seconds), details);
                    hasDate = true;
                }
            }
            if (!hasDate) emit(db, id, "backup.file", null, null, details);
        }
    }
}
