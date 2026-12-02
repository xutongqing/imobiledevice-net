namespace iMobileDevice.Managed.Afc;

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;

internal sealed partial class AfcWebDavSession(AfcClient afc, string root, bool readOnly)
{
    private const string ReadMethods = "OPTIONS, PROPFIND, GET, HEAD";
    private const string WriteMethods = ", PUT, DELETE, MKCOL, MOVE, LOCK, UNLOCK";
    private const int BlockSize = 128 * 1024;
    private readonly SemaphoreSlim state = new(1, 1);
    private sealed class DavError(int status) : Exception { public int Status => status; }

    internal static string NormalizeRoot(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Any(InvalidName)) throw new ArgumentException("Invalid AFC root path.", nameof(path));
        return "/" + string.Join('/', parts);
    }
    private static bool InvalidName(string name) => name is "." or ".." || name.Contains('/') || name.Contains('\\') || name.Any(char.IsControl);
    private static bool Metadata(string name) => name.StartsWith("._", StringComparison.Ordinal) ||
        name is ".DS_Store" or ".localized" or ".hidden" or ".Trashes" or ".apdisk" or ".metadata_never_index" or ".VolumeIcon.icns";
    private static string RelativePath(string raw)
    {
        var parts = raw.Split('?', 2)[0].Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).ToArray();
        if (!raw.StartsWith('/') || parts.Any(InvalidName)) throw new DavError(400);
        return "/" + string.Join('/', parts);
    }
    private static string Parent(string path)
    {
        int slash = path.LastIndexOf('/');
        return slash > 0 ? path[..slash] : "/";
    }
    private string DevicePath(string relative) => relative == "/" ? root : root.TrimEnd('/') + relative;
    internal static async Task RequireDirectoryAsync(AfcClient afc, string path, CancellationToken token)
    {
        string current = "/";
        foreach (string part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            current = current.TrimEnd('/') + "/" + part;
            if (!(await afc.GetFileInfoAsync(current, token).ConfigureAwait(false)).IsDirectory)
                throw new AfcException("Path does not name an AFC directory.", AfcErrorCode.PermDenied);
        }
        if (path == "/" && !(await afc.GetFileInfoAsync("/", token).ConfigureAwait(false)).IsDirectory)
            throw new AfcException("Invalid AFC root directory.", AfcErrorCode.PermDenied);
    }

    internal async Task HandleAsync(HttpListenerContext context, CancellationToken token)
    {
        var req = context.Request;
        var res = context.Response;
        bool locked = false;
        void Release()
        {
            if (!locked) return;
            locked = false;
            state.Release();
        }
        try
        {
            var method = req.HttpMethod.ToUpperInvariant();
            string relative = RelativePath(req.RawUrl ?? "/");
            string path = DevicePath(relative);
            if (method == "OPTIONS")
            {
                res.Headers["Allow"] = readOnly ? ReadMethods : ReadMethods + WriteMethods;
                res.Headers["DAV"] = readOnly ? "1" : "1, 2";
                res.Headers["MS-Author-Via"] = "DAV";
                return;
            }
            await state.WaitAsync(token).ConfigureAwait(false);
            locked = true;
            if (method is not ("GET" or "HEAD" or "PROPFIND"))
            {
                if (readOnly) throw new DavError(401);
                if (relative == "/" && method is "PUT" or "DELETE" or "MOVE" or "MKCOL") throw new DavError(403);
                CheckLocks(req, relative, method);
                if (method is "PUT" or "DELETE" or "MOVE" && (req.Headers["If-Match"] != null || req.Headers["If-None-Match"] != null))
                    CheckEntityTags(req, await StatAsync(path, token).ConfigureAwait(false));
            }
            if (relative != "/")
            {
                try { await RequireDirectoryAsync(afc, Parent(path), token).ConfigureAwait(false); }
                catch (AfcException e) when (e.ErrorCode == AfcErrorCode.ObjectNotFound && method is "MKCOL" or "PUT" or "LOCK") { throw new DavError(409); }
            }
            switch (method)
            {
                case "PROPFIND": await PropertiesAsync(req, res, relative, token).ConfigureAwait(false); break;
                case "GET": case "HEAD": await GetAsync(req, res, path, Release, token).ConfigureAwait(false); break;
                case "PUT": await PutAsync(req, res, path, token).ConfigureAwait(false); break;
                case "MKCOL":
                    if (req.HasEntityBody) throw new DavError(415);
                    if (await StatAsync(path, token).ConfigureAwait(false) != null) throw new DavError(405);
                    await afc.MakeDirectoryAsync(path, token).ConfigureAwait(false);
                    res.StatusCode = 201; break;
                case "DELETE":
                    if (!Metadata(path.Split('/')[^1]))
                    {
                        var stat = await afc.GetFileInfoAsync(path, token).ConfigureAwait(false);
                        if (stat.IsDirectory) await afc.RemovePathAndContentsAsync(path, token).ConfigureAwait(false);
                        else await afc.RemovePathAsync(path, token).ConfigureAwait(false);
                    }
                    RemoveLocks(relative);
                    res.StatusCode = 204; break;
                case "MOVE": await MoveAsync(req, res, relative, token).ConfigureAwait(false); break;
                case "LOCK": case "UNLOCK": await LockAsync(req, res, relative, token).ConfigureAwait(false); break;
                default: res.Headers["Allow"] = ReadMethods + WriteMethods; throw new DavError(405);
            }
        }
        catch (DavError e) { Fail(res, e.Status); }
        catch (System.Xml.XmlException) { Fail(res, 400); }
        catch (AfcException e)
        {
            Fail(res, e.ErrorCode switch { AfcErrorCode.ObjectNotFound => 404, AfcErrorCode.NoSpaceLeft => 507,
                AfcErrorCode.ObjectExists => 409, AfcErrorCode.ServiceNotConnected => 503, _ => 403 });
        }
        catch (Exception e) when (e is IOException or HttpListenerException or ObjectDisposedException)
        {
            // A dropped HTTP client must not stop the listener or complete a truncated download.
            res.Abort(); return;
        }
        finally
        {
            Release();
            try { res.Close(); } catch (Exception e) when (e is HttpListenerException or IOException or ObjectDisposedException) { }
        }
    }

    private static void Fail(HttpListenerResponse res, int status)
    {
        try { res.StatusCode = status; res.ContentLength64 = 0; }
        catch (InvalidOperationException) { res.Abort(); } // The download already sent its headers.
    }

    private static void CheckEntityTags(HttpListenerRequest req, AfcFileInfo? stat)
    {
        bool Matches(string values) => stat != null && values.Split(',', StringSplitOptions.TrimEntries).Any(t => t == "*" || t == Etag(stat));
        if (req.Headers["If-Match"] is { } match && !Matches(match)) throw new DavError(412);
        if (req.Headers["If-None-Match"] is { } none && Matches(none)) throw new DavError(req.HttpMethod is "GET" or "HEAD" ? 304 : 412);
    }

    private async Task<AfcFileInfo?> StatAsync(string path, CancellationToken token)
    {
        try { return await afc.GetFileInfoAsync(path, token).ConfigureAwait(false); }
        catch (AfcException ex) when (ex.ErrorCode == AfcErrorCode.ObjectNotFound) { return null; }
    }
    private static string Etag(AfcFileInfo stat) => $"\"{stat.Size:x}-{stat.ModifyTime?.UtcTicks:x}\"";
    private static string Mime(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".txt" or ".log" => "text/plain", ".xml" or ".plist" => "application/xml", ".json" => "application/json",
        ".jpg" or ".jpeg" => "image/jpeg", ".png" => "image/png", ".heic" => "image/heic", ".mp4" => "video/mp4",
        ".mov" => "video/quicktime", ".pdf" => "application/pdf", _ => "application/octet-stream"
    };

    private async Task GetAsync(HttpListenerRequest req, HttpListenerResponse res, string path, Action release, CancellationToken token)
    {
        if (Metadata(path.Split('/')[^1])) throw new DavError(404);
        var stat = await afc.GetFileInfoAsync(path, token).ConfigureAwait(false);
        if (!stat.IsDirectory && !stat.IsRegularFile) throw new DavError(403);
        res.Headers["ETag"] = Etag(stat);
        CheckEntityTags(req, stat);
        if (stat.ModifyTime is { } modified) res.Headers["Last-Modified"] = modified.ToString("R", CultureInfo.InvariantCulture);
        if (stat.IsDirectory) { res.ContentLength64 = 0; return; }
        res.ContentType = Mime(path);
        res.Headers["Accept-Ranges"] = "bytes";
        long first = 0, length = stat.Size;
        if (req.HttpMethod != "HEAD" && req.Headers["Range"] is { } header)
        {
            if (!RangeHeaderValue.TryParse(header, out var range) || range.Unit != "bytes")
                throw new DavError(400);
            // The upstream provider takes the first range and serves the entire file when it falls outside these bounds.
            var part = range.Ranges.First();
            long end = stat.Size - 1;
            bool valid = part.From is { } from ? from < end && (part.To ?? end) <= end : part.To <= stat.Size;
            if (stat.Size > 1 && valid)
            {
                if (req.Headers["If-Range"] is { } condition && condition != Etag(stat) && condition != res.Headers["Last-Modified"])
                {
                    res.Headers["Content-Range"] = $"bytes */{stat.Size}";
                    throw new DavError(416);
                }
                first = part.From ?? stat.Size - part.To!.Value;
                long last = part.From.HasValue ? part.To ?? end : end;
                length = last - first + 1;
                res.StatusCode = 206;
                res.Headers["Content-Range"] = $"bytes {first}-{last}/{stat.Size}";
            }
        }
        res.ContentLength64 = length;
        if (req.HttpMethod == "HEAD" || length == 0) return;
        ulong handle = await afc.OpenFileHandleAsync(path, AfcFileOpenMode.ReadOnly, token).ConfigureAwait(false);
        try
        {
            release(); // The open handle stays valid across renames. Other clients can read while this one streams.
            if (first > 0) await afc.SeekFileAsync(handle, first, SeekOrigin.Begin, token).ConfigureAwait(false);
            while (length > 0)
            {
                var bytes = await afc.ReadFileChunkAsync(handle, (int)Math.Min(BlockSize, length), token).ConfigureAwait(false);
                if (bytes.Length == 0 || bytes.Length > length) throw new EndOfStreamException("Unexpected AFC read length.");
                await res.OutputStream.WriteAsync(bytes, token).ConfigureAwait(false);
                length -= bytes.Length;
            }
        }
        finally { await afc.CloseFileHandleAsync(handle, token).ConfigureAwait(false); }
    }

    private async Task PutAsync(HttpListenerRequest req, HttpListenerResponse res, string path, CancellationToken token)
    {
        if (Metadata(path.Split('/')[^1]))
        {
            await req.InputStream.CopyToAsync(Stream.Null, token).ConfigureAwait(false);
            res.StatusCode = 201; return;
        }
        if (await StatAsync(path, token).ConfigureAwait(false) is { IsRegularFile: false }) throw new DavError(405);
        string staged = Parent(path).TrimEnd('/') + "/.imobiledevice-" + Guid.NewGuid().ToString("N");
        ulong handle = await afc.OpenFileHandleAsync(staged, AfcFileOpenMode.WriteOnly, token).ConfigureAwait(false);
        try
        {
            try
            {
                byte[] buffer = new byte[BlockSize];
                long written = 0;
                int count;
                while ((count = await req.InputStream.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
                {
                    await afc.WriteFileChunkAsync(handle, buffer.AsMemory(0, count), token).ConfigureAwait(false);
                    written += count;
                }
                if (req.ContentLength64 >= 0 && written != req.ContentLength64) throw new DavError(400);
            }
            finally { await afc.CloseFileHandleAsync(handle, token).ConfigureAwait(false); }
            await afc.RenamePathAsync(staged, path, token).ConfigureAwait(false);
        }
        catch
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await afc.RemovePathAsync(staged, cleanup.Token).ConfigureAwait(false); }
            catch (Exception e) when (e is AfcException or IOException or OperationCanceledException or ObjectDisposedException) { }
            throw;
        }
        res.StatusCode = 201;
    }

    private async Task MoveAsync(HttpListenerRequest req, HttpListenerResponse res, string relative, CancellationToken token)
    {
        if (!Uri.TryCreate(req.Url, req.Headers["Destination"], out var uri) || req.Headers["Destination"] is not { Length: > 0 } ||
            uri.Authority != req.Url!.Authority || uri.Scheme != req.Url.Scheme) throw new DavError(400);
        string target = RelativePath(uri.AbsolutePath);
        if (target == "/" || relative == target || IsChild(relative, target) || IsChild(target, relative)) throw new DavError(403);
        CheckLocks(req, target, "MOVE");
        string src = DevicePath(relative), dest = DevicePath(target);
        var source = await StatAsync(src, token).ConfigureAwait(false) ?? throw new DavError(403);
        try { await RequireDirectoryAsync(afc, Parent(dest), token).ConfigureAwait(false); }
        catch (AfcException e) when (e.ErrorCode == AfcErrorCode.ObjectNotFound) { throw new DavError(409); }
        var existing = await StatAsync(dest, token).ConfigureAwait(false);
        bool overwrite = req.Headers["Overwrite"] != "F";
        if (existing != null && !overwrite) throw new DavError(412);
        if (existing == null || (existing.IsRegularFile && source.IsRegularFile))
            await afc.RenamePathAsync(src, dest, token).ConfigureAwait(false);
        else
        {
            // Keep the original destination recoverable until the source rename succeeds.
            string previous = Parent(dest).TrimEnd('/') + "/.imobiledevice-" + Guid.NewGuid().ToString("N");
            await afc.RenamePathAsync(dest, previous, token).ConfigureAwait(false);
            try { await afc.RenamePathAsync(src, dest, token).ConfigureAwait(false); }
            catch { await afc.RenamePathAsync(previous, dest, CancellationToken.None).ConfigureAwait(false); throw; }
            if (existing.IsDirectory) await afc.RemovePathAndContentsAsync(previous, token).ConfigureAwait(false);
            else await afc.RemovePathAsync(previous, token).ConfigureAwait(false);
        }
        RemoveLocks(relative);
        res.StatusCode = overwrite ? 204 : 201;
    }
}
