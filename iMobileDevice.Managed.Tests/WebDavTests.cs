namespace iMobileDevice.Managed.Tests;

using System.Net;
using System.Net.Http.Headers;
using System.Xml.Linq;
using iMobileDevice.Managed.Afc;
using Xunit;
using FakeDevice = AfcTransferTests.SimulatedAfcServer;

public sealed class WebDavTests
{
    private static HttpClient Client(AfcWebDavServer server) =>
        new(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = server.Url, Timeout = TimeSpan.FromSeconds(8) };

    [Fact]
    public async Task RangedReadsAndNamedPropertiesUseTheExportedRoot()
    {
        await using var device = new FakeDevice();
        var bytes = Enumerable.Range(0, 300_000).Select(i => (byte)(i * 131 + 7)).ToArray();
        device.AddFile("/share/a b.bin", bytes);
        device.AddFile("/share/.DS_Store", [9]);
        device.AddFile("/other/private.txt", [10]);
        device.AddSymlink("/share/link", "/other");
        await using var afc = device.CreateClient();
        await using var server = await AfcWebDavServer.StartAsync(afc, "/share");
        using var http = Client(server);
        using var head = await http.SendAsync(new(HttpMethod.Head, "a%20b.bin"));
        Assert.Equal(HttpStatusCode.OK, head.StatusCode);
        Assert.Equal(bytes.Length, head.Content.Headers.ContentLength);
        Assert.Contains("bytes", head.Headers.AcceptRanges);
        using var get = new HttpRequestMessage(HttpMethod.Get, "a%20b.bin");
        get.Headers.Range = new RangeHeaderValue(20_000, 220_000);
        using var part = await http.SendAsync(get);
        Assert.Equal(HttpStatusCode.PartialContent, part.StatusCode);
        Assert.Equal("bytes 20000-220000/300000", part.Content.Headers.ContentRange!.ToString());
        Assert.Equal(bytes[20_000..220_001], await part.Content.ReadAsByteArrayAsync());
        using var outside = new HttpRequestMessage(HttpMethod.Get, "a%20b.bin");
        outside.Headers.Range = new RangeHeaderValue(bytes.Length, null);
        using var full = await http.SendAsync(outside);
        Assert.Equal(HttpStatusCode.OK, full.StatusCode);
        Assert.Equal(bytes, await full.Content.ReadAsByteArrayAsync());
        using var suffix = new HttpRequestMessage(HttpMethod.Get, "a%20b.bin");
        suffix.Headers.Range = new RangeHeaderValue(null, 3);
        Assert.Equal(bytes[^3..], await (await http.SendAsync(suffix)).Content.ReadAsByteArrayAsync());
        using var stale = new HttpRequestMessage(HttpMethod.Get, "a%20b.bin");
        stale.Headers.Range = new RangeHeaderValue(5, 10);
        stale.Headers.IfRange = new RangeConditionHeaderValue(new EntityTagHeaderValue("\"old\""));
        Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, (await http.SendAsync(stale)).StatusCode);
        using var cached = new HttpRequestMessage(HttpMethod.Get, "a%20b.bin");
        cached.Headers.IfNoneMatch.Add(head.Headers.ETag!);
        Assert.Equal(HttpStatusCode.NotModified, (await http.SendAsync(cached)).StatusCode);
        using var properties = new HttpRequestMessage(new("PROPFIND"), "");
        properties.Headers.Add("Depth", "1");
        properties.Content = new StringContent("""<D:propfind xmlns:D="DAV:"><D:prop><D:displayname/><D:unknown/></D:prop></D:propfind>""");
        var listing = await http.SendAsync(properties);
        Assert.Equal(HttpStatusCode.MultiStatus, listing.StatusCode);
        var xml = XDocument.Parse(await listing.Content.ReadAsStringAsync());
        Assert.Contains(xml.Descendants("{DAV:}href"), el => el.Value == "/a%20b.bin");
        Assert.Contains(xml.Descendants("{DAV:}status"), el => el.Value.Contains("404"));
        Assert.DoesNotContain(".DS_Store", xml.ToString());
        Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync("link/private.txt")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(".DS_Store")).StatusCode);
    }

    [Fact]
    public async Task WritesAndMovesSupportLocksAndKeepFinderMetadataOffTheDevice()
    {
        await using var device = new FakeDevice();
        device.AddFile("/share/existing.txt", [42]);
        await using var afc = device.CreateClient();
        await using var server = await AfcWebDavServer.StartAsync(afc, "/share");
        using var http = Client(server);
        Assert.Equal(HttpStatusCode.Created, (await http.SendAsync(new(new("MKCOL"), "sub"))).StatusCode);
        var bytes = Enumerable.Range(0, 250000).Select(i => (byte)i).ToArray();
        Assert.Equal(HttpStatusCode.Created, (await http.PutAsync("sub/book", new ByteArrayContent(bytes))).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await http.PutAsync("._ignored", new ByteArrayContent(bytes))).StatusCode);
        Assert.False(device.FileExists("/share/._ignored"));
        using var locked = new HttpRequestMessage(new("LOCK"), "sub/book") {
            Content = new StringContent("""<D:lockinfo xmlns:D="DAV:"><D:lockscope><D:exclusive/></D:lockscope><D:locktype><D:write/></D:locktype></D:lockinfo>""") };
        var lockResult = await http.SendAsync(locked);
        Assert.Equal(HttpStatusCode.OK, lockResult.StatusCode);
        var lockToken = Assert.Single(lockResult.Headers.GetValues("Lock-Token"));
        Assert.Equal(HttpStatusCode.Locked, (await http.DeleteAsync("sub")).StatusCode);
        using var move = new HttpRequestMessage(new("MOVE"), "sub/book");
        move.Headers.Add("Destination", new Uri(server.Url, "existing.txt").AbsoluteUri);
        move.Headers.Add("Overwrite", "F");
        move.Headers.Add("If", "(" + lockToken + ")");
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await http.SendAsync(move)).StatusCode);
        Assert.Equal(new byte[] { 42 }, device.GetFileBytes("/share/existing.txt"));
        using var unlock = new HttpRequestMessage(new("UNLOCK"), "sub/book");
        unlock.Headers.Add("Lock-Token", lockToken);
        Assert.Equal(HttpStatusCode.NoContent, (await http.SendAsync(unlock)).StatusCode);
        using var replace = new HttpRequestMessage(new("MOVE"), "sub/book");
        replace.Headers.Add("Destination", new Uri(server.Url, "existing.txt").AbsoluteUri);
        Assert.Equal(HttpStatusCode.NoContent, (await http.SendAsync(replace)).StatusCode);
        Assert.Equal(bytes, await http.GetByteArrayAsync("existing.txt"));
        Assert.Equal(HttpStatusCode.NoContent, (await http.DeleteAsync("existing.txt")).StatusCode);
        Assert.False(device.FileExists("/share/existing.txt"));
    }

    [Fact]
    public async Task FailedUploadPreservesDestinationAndCleansUpStagedFile()
    {
        await using var device = new FakeDevice { DiskFullOnWriteChunk = 2 };
        device.AddFile("/original", [1, 2, 3]);
        await using var afc = device.CreateClient();
        await using var server = await AfcWebDavServer.StartAsync(afc);
        using var http = Client(server);
        using var result = await http.PutAsync("original", new ByteArrayContent(new byte[300_000]));
        Assert.Equal(HttpStatusCode.InsufficientStorage, result.StatusCode);
        Assert.Equal(new byte[] { 1, 2, 3 }, await http.GetByteArrayAsync("original"));
        Assert.DoesNotContain(await afc.ReadDirectoryAsync("/"), name => name.StartsWith(".imobiledevice-"));
    }

    [Fact]
    public async Task ReadOnlyBlocksMutationAndAnIdleServerEndsAfterDeviceLoss()
    {
        await using var device = new FakeDevice();
        await using var afc = device.CreateClient();
        var server = await AfcWebDavServer.StartAsync(afc, readOnly: true);
        using var http = Client(server);
        try
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.PutAsync("data", new StringContent("hello"))).StatusCode);
            Assert.False(device.FileExists("/data"));
            await afc.DisposeAsync();
            await Assert.ThrowsAsync<ObjectDisposedException>(() => server.Completion.WaitAsync(TimeSpan.FromSeconds(6)));
        }
        finally { await Assert.ThrowsAsync<ObjectDisposedException>(() => server.DisposeAsync().AsTask()); }
    }
}
