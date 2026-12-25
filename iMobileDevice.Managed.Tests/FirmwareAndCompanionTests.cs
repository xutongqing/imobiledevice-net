namespace iMobileDevice.Managed.Tests;

using System.IO.Compression;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.Recovery;
using iMobileDevice.Managed.Services;
using iMobileDevice.Managed.RemoteXpc;
using Xunit;

public sealed class FirmwareAndCompanionTests
{
    private sealed class ReplyStream(byte[] frames) : MemoryStream(frames)
    {
        public MemoryStream Sent { get; } = new();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            Sent.WriteAsync(buffer, cancellationToken);
        public async Task<PlistDictionary> FirstRequest()
        {
            Sent.Position = 0;
            return (await new PlistServiceWire(Sent).ReceiveAsync(default)).AsDictionary();
        }
    }

    private static async Task<ReplyStream> Replies(params PlistDictionary[] messages)
    {
        using var data = new MemoryStream();
        var wire = new PlistServiceWire(data);
        foreach (var item in messages) await wire.SendAsync(item, default);
        return new(data.ToArray());
    }

    [Fact]
    public async Task NoPairedWatchesIsAnEmptyRegistryOnlyForList()
    {
        static Task<ReplyStream> NoWatch() => Replies(new PlistDictionary { ["Error"] = "NoPairedWatches" });
        var client = new CompanionProxyClient(async _ => await NoWatch());
        Assert.Empty(await client.ListAsync());
        await Assert.ThrowsAsync<IOException>(() => client.GetValueAsync("watch", "key"));
        var denied = new CompanionProxyClient(async _ => await Replies(new PlistDictionary { ["Error"] = "PermissionDenied" }));
        await Assert.ThrowsAsync<IOException>(() => denied.ListAsync());
        var invalid = new CompanionProxyClient(async _ => await Replies(new PlistDictionary()));
        await Assert.ThrowsAsync<InvalidDataException>(() => invalid.ListAsync());
    }

    [Fact]
    public async Task RegistryNotificationsAndForwardingUseIndependentConnections()
    {
        var list = await Replies(new PlistDictionary { ["PairedDevicesArray"] = new PlistArray { "watch" } });
        var value = await Replies(new PlistDictionary { ["RetrievedValueDictionary"] = "demo" });
        var watch = await Replies(new PlistDictionary { ["Event"] = "attached" }, new PlistDictionary { ["Event"] = "detached" });
        var start = await Replies(new PlistDictionary { ["CompanionProxyServicePort"] = 2345 });
        var stop = await Replies(new PlistDictionary { ["Status"] = "OK" });
        var rejected = await Replies(new PlistDictionary { ["Error"] = "NotPaired" });
        var bad = await Replies(new PlistDictionary { ["CompanionProxyServicePort"] = 65536 });
        var replies = new Queue<ReplyStream>([list, value, watch, start, stop, rejected, bad]);
        var client = new CompanionProxyClient(_ => Task.FromResult<Stream>(replies.Dequeue()));
        Assert.Equal("watch", Assert.Single(await client.ListAsync()).AsString());
        Assert.Equal("demo", (await client.GetValueAsync("watch", "name")).AsString());
        Assert.Equal("watch", (await value.FirstRequest()).GetString("GetValueGizmoUDIDKey"));
        var events = new List<string?>();
        await foreach (var item in client.WatchAsync())
        {
            events.Add(item.GetString("Event"));
            if (events.Count == 2) break;
        }
        Assert.Equal(new[] { "attached", "detached" }, events);
        Assert.False(watch.CanRead);
        Assert.Equal("StartListeningForDevices", (await watch.FirstRequest()).GetString("Command"));
        Assert.Equal(2345, await client.StartForwardingAsync(1234, "example", preferWifi: true));
        var request = await start.FirstRequest();
        Assert.Equal(1234, request.GetInt64("GizmoRemotePortNumber"));
        Assert.True(request.GetBoolean("PreferWifi"));
        Assert.False(request.GetBoolean("IsServiceLowPriority"));
        Assert.Equal("example", request.GetString("ForwardedServiceName"));
        await client.StopForwardingAsync(1234);
        Assert.Equal("StopForwardingServicePort", (await stop.FirstRequest()).GetString("Command"));
        await Assert.ThrowsAsync<IOException>(() => client.GetValueAsync("watch", "name"));
        await Assert.ThrowsAsync<InvalidDataException>(() => client.StartForwardingAsync(1234));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.StartForwardingAsync(0));
        Assert.Empty(replies);
    }

    [Fact]
    public async Task SignedImageUploadHonorsTheCallerOffsetAndMountPreservesCallerOptions()
    {
        var upload = await Replies(new PlistDictionary { ["Status"] = "ReceiveBytesAck" }, new PlistDictionary { ["Status"] = "Complete" });
        var mount = await Replies(new PlistDictionary { ["Status"] = "Complete" });
        var q = new Queue<ReplyStream>([upload, mount]);
        var client = new MobileImageMounterClient(_ => Task.FromResult<Stream>(q.Dequeue()));
        using var source = new MemoryStream([9, 8, 7, 6]) { Position = 1 };
        await client.UploadImageAsync(source, "Developer", [1, 2]);
        Assert.True(source.CanRead);
        Assert.Equal(3, (await upload.FirstRequest()).GetInt64("ImageSize"));
        Assert.Equal(new byte[] { 8, 7, 6 }, upload.Sent.ToArray()[(int)upload.Sent.Position..]);
        var options = new PlistDictionary { ["Command"] = "other", ["ImageTrustCache"] = new byte[] { 1 } };
        await client.MountImageAsync("Developer", [1, 2], options);
        var request = await mount.FirstRequest();
        Assert.Equal("MountImage", request.GetString("Command"));
        Assert.Equal("other", options.GetString("Command"));
        Assert.Equal(new byte[] { 1 }, request.GetData("ImageTrustCache"));
    }

    [Fact]
    public void CryptexRequiresCompleteAssetsBeforeOpeningAService()
    {
        using var asset = new MemoryStream([1]);
        var client = new CryptexClient(null!);
        Assert.Throws<ArgumentException>(() => { _ = client.InstallAsync(asset, asset, Stream.Null, asset, asset, new()); });
        asset.Position = 1;
        Assert.Throws<ArgumentException>(() => { _ = client.InstallAsync(asset, asset, asset, asset, asset, new()); });
    }

    [Fact]
    public void ManifestRulesCheckEveryConditionAndDoNotModifyTheOriginal()
    {
        var original = new PlistDictionary { ["Info"] = new PlistDictionary(), ["Digest"] = new byte[] { 1 } };
        var rules = new PlistArray
        {
            new PlistDictionary { ["Conditions"] = new PlistDictionary { ["ApRequiresImage4"] = 1, ["ApRawProductionMode"] = true },
                ["Actions"] = new PlistDictionary { ["Trusted"] = true, ["Digest"] = 255 } },
            new PlistDictionary { ["Conditions"] = new PlistDictionary { ["Unknown"] = false },
                ["Actions"] = new PlistDictionary { ["Other"] = true } }
        };
        var tags = FirmwareSigning.ApplyRestoreRules(original, new() { ["ApSupportsImg4"] = true, ["ApProductionMode"] = true }, rules);
        Assert.True(tags.GetBoolean("Trusted"));
        Assert.False(tags.ContainsKey("Other"));
        Assert.False(tags.ContainsKey("Info"));
        Assert.Equal(new byte[] { 1 }, tags.GetData("Digest"));
        Assert.False(original.ContainsKey("Trusted"));
        Assert.False(FirmwareSigning.ApplyRestoreRules(original, new() { ["ApSupportsImg4"] = true }, rules).ContainsKey("Trusted"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BatchKeepsApValuesAndOnlyRetriesServerRejection(bool rejectBatch)
    {
        var ap = new PlistDictionary { ["ApECID"] = 5, ["@ApImg4Ticket"] = true, ["ApNonce"] = new byte[] { 1 } };
        var tags = new PlistDictionary { ["ApECID"] = 5, ["@Rap,Ticket"] = true, ["Rap,Nonce"] = new byte[] { 8 }, ["ApNonce"] = new byte[] { 9 } };
        var calls = new List<PlistDictionary>();
        Task<PlistDictionary> Post(PlistDictionary request, CancellationToken ct)
        {
            calls.Add(request);
            if (rejectBatch && calls.Count == 1) throw new SigningRejectedException("rejected");
            return Task.FromResult(new PlistDictionary { ["ApImg4Ticket"] = new byte[] { 1 } });
        }
        var result = await FirmwareSigning.SendBatchAsync(ap, [tags], Post, default);
        Assert.Equal(!rejectBatch, result.UsedPeripheralRequests);
        Assert.Equal(rejectBatch ? 2 : 1, calls.Count);
        Assert.Equal(new byte[] { 1 }, calls[0].GetData("ApNonce"));
        Assert.True(calls[0].GetBoolean("@Rap,Ticket"));
        Assert.False(ap.ContainsKey("@Rap,Ticket"));
        if (rejectBatch) Assert.Same(ap, calls[1]);
        Assert.Throws<InvalidDataException>(() => FirmwareSigning.CombineRequests(ap, [new() { ["ApECID"] = 7 }]));
        Assert.Throws<InvalidDataException>(() => FirmwareSigning.CombineRequests(ap, [new() { ["Untrusted"] = 1 }]));
        int failures = 0;
        await Assert.ThrowsAsync<IOException>(() => FirmwareSigning.SendBatchAsync(ap, [tags], (_, _) =>
        {
            failures++;
            throw new IOException("link lost");
        }, default));
        Assert.Equal(1, failures);
    }

    [Theory]
    [InlineData("SourceBootObjectV4")]
    [InlineData("SourceBootObjectV5")]
    [InlineData("PersonalizedBootObjectV3")]
    public async Task RestoreOnlyServesSelectedBuildComponents(string kind)
    {
        var path = Path.GetTempFileName();
        byte[] asset = new byte[8193];
        asset[^1] = 42;
        try
        {
            var identity = new PlistDictionary
            {
                ["Info"] = new PlistDictionary { ["DeviceClass"] = "demo", ["RestoreBehavior"] = "Update", ["Variant"] = "test" },
                ["Manifest"] = new PlistDictionary { ["RestoreRamDisk"] = new PlistDictionary { ["Info"] = new PlistDictionary { ["Path"] = "ram" } } }
            };
            using (var zip = ZipFile.Open(path, ZipArchiveMode.Update))
            {
                using (var manifest = zip.CreateEntry("BuildManifest.plist").Open())
                    manifest.Write(PlistSerializer.WriteXml(new PlistDictionary { ["BuildIdentities"] = new PlistArray { identity } }));
                using var payload = zip.CreateEntry("ram").Open();
                payload.Write(asset);
            }
            using var plan = await FirmwareRestore.OpenAsync(path, 1, "demo", RestoreOperation.BootRamdisk, "test");
            var args = new PlistDictionary { ["ImageName"] = "RestoreRamDisk" };
            var request = new PlistDictionary { ["DataType"] = kind, ["Arguments"] = args };
            var ticket = new PlistDictionary { ["ApImg4Ticket"] = new byte[] { 2 } };
            using var channel = new MemoryStream();
            int opens = 0;
            Task<Stream> Open(string name, CancellationToken _)
            {
                opens++;
                Assert.Equal("RestoreRamDisk", name);
                return Task.FromResult<Stream>(new MemoryStream(asset));
            }
            await plan.HandleSignedDataRequestAsync(request, channel, ticket, Open);
            channel.Position = 0;
            var wire = new PlistServiceWire(channel);
            Assert.Equal(8192, (await wire.ReceiveAsync(default)).AsDictionary().GetData("FileData")!.Length);
            Assert.Equal(new byte[] { 42 }, (await wire.ReceiveAsync(default)).AsDictionary().GetData("FileData"));
            Assert.True((await wire.ReceiveAsync(default)).AsDictionary().GetBoolean("FileDataDone"));
            args["ImageName"] = "../ram";
            await Assert.ThrowsAsync<InvalidDataException>(() => plan.HandleSignedDataRequestAsync(request, channel, ticket, Open));
            Assert.Equal(kind == "PersonalizedBootObjectV3" ? 1 : 0, opens);
            channel.SetLength(0);
            await plan.HandleSignedDataRequestAsync(new() { ["DataType"] = "RootTicket" }, channel, ticket, Open);
            channel.Position = 0;
            Assert.Equal(new byte[] { 2 }, (await wire.ReceiveAsync(default)).AsDictionary().GetData("RootTicketData"));
            channel.SetLength(0);
            await plan.HandleDataRequestAsync(new() { ["DataType"] = "FirmwareUpdaterPreflight" }, channel);
            channel.Position = 0;
            Assert.Empty((await wire.ReceiveAsync(default)).AsDictionary());
        }
        finally { File.Delete(path); }
    }
}
