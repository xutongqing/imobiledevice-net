namespace iMobileDevice.Managed.Afc;

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

internal sealed partial class AfcWebDavSession
{
    private static readonly XNamespace Dav = "DAV:";
    private static readonly string[] StandardProperties = ["displayname", "resourcetype", "creationdate", "getlastmodified",
        "getetag", "getcontentlength", "getcontenttype", "supportedlock", "lockdiscovery"];
    private sealed record ResourceLock(string Path, string Token, bool Descendants, bool Shared, XElement? Owner, DateTimeOffset Expires);
    // Accessed while the session holds its filesystem state semaphore.
    private readonly List<ResourceLock> locks = [];

    private static async Task<XElement?> ReadXmlAsync(HttpListenerRequest req, CancellationToken token)
    {
        if (!req.HasEntityBody) return null;
        if (req.ContentLength64 > 1024 * 1024) throw new DavError(413);
        var settings = new XmlReaderSettings { Async = true, DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 1024 * 1024 };
        using var reader = XmlReader.Create(req.InputStream, settings);
        return await XElement.LoadAsync(reader, LoadOptions.None, token).ConfigureAwait(false);
    }
    private static async Task XmlAsync(HttpListenerResponse res, int status, XElement content, CancellationToken token)
    {
        content.SetAttributeValue(XNamespace.Xmlns + "D", Dav.NamespaceName);
        byte[] bytes = Encoding.UTF8.GetBytes(content.ToString(SaveOptions.DisableFormatting));
        res.ContentType = "application/xml; charset=utf-8";
        res.StatusCode = status;
        res.ContentLength64 = bytes.Length;
        await res.OutputStream.WriteAsync(bytes, token).ConfigureAwait(false);
    }
    private static string Href(string path, bool directory = false) =>
        "/" + string.Join('/', path.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString)) + (directory && path != "/" ? "/" : "");
    private static bool IsChild(string parent, string path) => path.StartsWith(parent.TrimEnd('/') + "/", StringComparison.Ordinal) && path != parent;
    private static bool Covers(ResourceLock l, string path) => l.Path == path || (l.Descendants && IsChild(l.Path, path));

    private async Task PropertiesAsync(HttpListenerRequest req, HttpListenerResponse res, string relative, CancellationToken token)
    {
        var query = await ReadXmlAsync(req, token).ConfigureAwait(false);
        if (query != null && query.Name != Dav + "propfind") throw new DavError(400);
        bool namesOnly = query?.Element(Dav + "propname") != null;
        var requested = query?.Element(Dav + "prop")?.Elements().Select(e => e.Name).Distinct().ToArray();
        int depth = req.Headers["Depth"]?.ToLowerInvariant() switch { "0" => 0, "1" => 1, null or "infinity" => 100, _ => throw new DavError(400) };
        var result = new XElement(Dav + "multistatus");
        locks.RemoveAll(l => l.Expires <= DateTimeOffset.UtcNow);
        var pending = new Queue<(string Path, AfcFileInfo Stat, int Depth)>();
        var baseStat = await afc.GetFileInfoAsync(DevicePath(relative), token).ConfigureAwait(false);
        pending.Enqueue((relative, baseStat, depth));
        while (pending.TryDequeue(out var entry))
        {
            var response = new XElement(Dav + "response", new XElement(Dav + "href", Href(entry.Path, entry.Stat.IsDirectory)));
            var found = new XElement(Dav + "prop");
            var missing = new XElement(Dav + "prop");
            foreach (var name in requested ?? StandardProperties.Select(n => Dav + n).ToArray())
            {
                var property = Property(name, entry.Path, entry.Stat);
                if (property != null) found.Add(namesOnly ? new XElement(name) : property);
                else if (requested != null) missing.Add(new XElement(name));
            }
            if (found.HasElements || !missing.HasElements) response.Add(PropStat(found, "200 OK"));
            if (missing.HasElements) response.Add(PropStat(missing, "404 Not Found"));
            result.Add(response);
            if (!entry.Stat.IsDirectory || entry.Depth == 0) continue;
            foreach (string name in await afc.ReadDirectoryAsync(DevicePath(entry.Path), token).ConfigureAwait(false))
            {
                if (name.Length == 0 || InvalidName(name) || Metadata(name)) continue;
                string child = entry.Path.TrimEnd('/') + "/" + name;
                try { pending.Enqueue((child, await afc.GetFileInfoAsync(DevicePath(child), token).ConfigureAwait(false), entry.Depth - 1)); }
                catch (AfcException e) when (e.ErrorCode is AfcErrorCode.ObjectNotFound or AfcErrorCode.PermDenied) { }
            }
        }
        await XmlAsync(res, 207, result, token).ConfigureAwait(false);
    }
    private static XElement PropStat(XElement properties, string status) =>
        new(Dav + "propstat", properties, new XElement(Dav + "status", "HTTP/1.1 " + status));

    private XElement? Property(XName name, string path, AfcFileInfo stat)
    {
        if (name.Namespace != Dav) return null;
        object? value = name.LocalName switch
        {
            "displayname" => path == "/" ? "/" : path.Split('/')[^1],
            "resourcetype" => stat.IsDirectory ? new XElement(Dav + "collection") : "",
            "creationdate" => (stat.CreationTime ?? stat.ModifyTime)?.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            "getlastmodified" => stat.ModifyTime?.ToString("R", CultureInfo.InvariantCulture),
            "getetag" => Etag(stat),
            "getcontentlength" when stat.IsRegularFile => stat.Size,
            "getcontenttype" when stat.IsRegularFile => Mime(path),
            "supportedlock" when !readOnly => new[] { LockEntry(false), LockEntry(true) },
            "lockdiscovery" => locks.Where(l => Covers(l, path)).Select(ActiveLock).ToList(),
            _ => null
        };
        return value == null ? null : new XElement(name, value);
    }

    private static XElement LockEntry(bool shared) => new(Dav + "lockentry",
        new XElement(Dav + "lockscope", new XElement(Dav + (shared ? "shared" : "exclusive"))),
        new XElement(Dav + "locktype", new XElement(Dav + "write")));
    private static XElement ActiveLock(ResourceLock l) => new(Dav + "activelock", LockEntry(l.Shared).Elements(),
        new XElement(Dav + "depth", l.Descendants ? "infinity" : "0"), l.Owner,
        new XElement(Dav + "timeout", "Second-" + Math.Max(1, (int)(l.Expires - DateTimeOffset.UtcNow).TotalSeconds)),
        new XElement(Dav + "locktoken", new XElement(Dav + "href", l.Token)),
        new XElement(Dav + "lockroot", new XElement(Dav + "href", Href(l.Path))));

    private void RemoveLocks(string path) => locks.RemoveAll(l => l.Path == path || IsChild(path, l.Path));
    private static HashSet<string> LockTokens(HttpListenerRequest req)
    {
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in Regex.Matches(req.Headers["If"] ?? "", @"(?:(Not)\s+)?<(opaquelocktoken:[^>]+)>", RegexOptions.IgnoreCase))
            if (!m.Groups[1].Success) tokens.Add(m.Groups[2].Value);
        return tokens;
    }

    private void CheckLocks(HttpListenerRequest req, string path, string method)
    {
        locks.RemoveAll(l => l.Expires <= DateTimeOffset.UtcNow);
        if (method is "LOCK" or "UNLOCK") return;
        var tokens = LockTokens(req);
        var required = locks.Where(l => Covers(l, path) || (method is "DELETE" or "MOVE" && IsChild(path, l.Path)));
        foreach (var group in required.GroupBy(l => l.Path))
            if (!group.Any(l => tokens.Contains(l.Token))) throw new DavError(423);
        if (tokens.Any(t => !locks.Any(l => l.Token == t))) throw new DavError(412);
    }

    private async Task LockAsync(HttpListenerRequest req, HttpListenerResponse res, string path, CancellationToken token)
    {
        if (req.HttpMethod == "UNLOCK")
        {
            string? supplied = req.Headers["Lock-Token"]?.Trim('<', '>');
            if (locks.RemoveAll(l => l.Path == path && l.Token == supplied) == 0) throw new DavError(409);
            res.StatusCode = 204; return;
        }
        var info = await ReadXmlAsync(req, token).ConfigureAwait(false);
        int seconds = 3600;
        if (req.Headers["Timeout"]?.Split(',')[0] is { } timeout && timeout.StartsWith("Second-", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(timeout.AsSpan(7), out int n)) seconds = Math.Clamp(n, 1, 604800);
        var expires = DateTimeOffset.UtcNow.AddSeconds(seconds);
        ResourceLock resourceLock;
        int status = 200;
        if (info == null)
        {
            var tokens = LockTokens(req);
            int i = locks.FindIndex(l => Covers(l, path) && tokens.Contains(l.Token));
            if (i < 0) throw new DavError(412);
            locks[i] = resourceLock = locks[i] with { Expires = expires };
        }
        else
        {
            var scope = info.Element(Dav + "lockscope")?.Elements().FirstOrDefault()?.Name;
            bool shared = scope == Dav + "shared";
            if (info.Name != Dav + "lockinfo" || (!shared && scope != Dav + "exclusive") ||
                info.Element(Dav + "locktype")?.Element(Dav + "write") == null) throw new DavError(400);
            bool descendants = req.Headers["Depth"] switch { null or "infinity" => true, "0" => false, _ => throw new DavError(400) };
            if (locks.Any(l => (Covers(l, path) || (descendants && IsChild(path, l.Path))) && !(l.Shared && shared))) throw new DavError(423);
            if (await StatAsync(DevicePath(path), token).ConfigureAwait(false) == null)
            {
                if (!Metadata(path.Split('/')[^1])) await afc.WriteAllBytesAsync(DevicePath(path), Array.Empty<byte>(), token).ConfigureAwait(false);
                status = 201;
            }
            resourceLock = new(path, "opaquelocktoken:" + Guid.NewGuid(), descendants, shared, info.Element(Dav + "owner"), expires);
            locks.Add(resourceLock);
            res.Headers["Lock-Token"] = "<" + resourceLock.Token + ">";
        }
        await XmlAsync(res, status, new XElement(Dav + "prop", new XElement(Dav + "lockdiscovery", ActiveLock(resourceLock))), token).ConfigureAwait(false);
    }
}
