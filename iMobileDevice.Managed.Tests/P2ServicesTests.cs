namespace iMobileDevice.Managed.Tests;

using System.Buffers.Binary;
using System.Text;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.Services;
using iMobileDevice.Managed.Usbmuxd;
using Xunit;
using Xunit.Abstractions;

public class P2ServicesTests
{
    private readonly ITestOutputHelper output;

    public P2ServicesTests(ITestOutputHelper output)
    {
        this.output = output;
    }

    [Fact]
    public async Task GoodbyeAllowsAnAbsentPayloadButRejectsPartialFrames()
    {
        using var stream = new ScriptedStream([]);
        await using var relay = new DiagnosticsRelayClient(stream);
        await relay.GoodbyeAsync();
        using var request = new MemoryStream(stream.WrittenBytes);
        Assert.Equal("Goodbye", (await new PlistServiceWire(request).ReceiveAsync(default)).AsDictionary().GetString("Request"));
        await Assert.ThrowsAsync<EndOfStreamException>(() => new PlistServiceWire(Stream.Null).ReceiveAsync(default));
        byte[] header = [0, 0, 0, 233];
        await using var headerOnly = new DiagnosticsRelayClient(new ScriptedStream(header));
        await headerOnly.GoodbyeAsync();
        using var strict = new ScriptedStream(header);
        await Assert.ThrowsAsync<EndOfStreamException>(() => new PlistServiceWire(strict).ReceiveAsync(default));
        foreach (byte[] partial in new byte[][] { [0, 0], [0, 0, 0, 4, 1] })
        {
            await using var truncated = new DiagnosticsRelayClient(new ScriptedStream(partial));
            await Assert.ThrowsAsync<EndOfStreamException>(() => truncated.GoodbyeAsync());
        }
        await using var denied = new DiagnosticsRelayClient(new ScriptedStream(FramePlist(new PlistDictionary { ["Status"] = "Failure" })));
        await Assert.ThrowsAsync<DiagnosticsException>(() => denied.GoodbyeAsync());
    }

    [Theory]
    [InlineData("MobileGestaltDeprecated")]
    [InlineData("Failure")]
    [InlineData("Success")]
    public async Task MobileGestaltRejectsStatusOnlyResponses(string status)
    {
        var reply = new PlistDictionary
        {
            ["Status"] = "Success",
            ["Diagnostics"] = new PlistDictionary { ["MobileGestalt"] = new PlistDictionary { ["Status"] = status } },
        };
        using var stream = new ScriptedStream(FramePlist(reply));
        await using var client = new DiagnosticsRelayClient(stream);
        var error = await Assert.ThrowsAsync<DiagnosticsException>(() => client.QueryMobileGestaltAsync(["ProductType"]));
        if (status != "Success") Assert.Equal(status, error.Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MobileGestaltReturnsDataWithoutProtocolStatus(bool nested)
    {
        var values = new PlistDictionary { ["ProductType"] = "iPhone11,6" };
        if (nested) values["Status"] = "Success";
        var reply = new PlistDictionary
        {
            ["Status"] = "Success",
            ["Diagnostics"] = nested ? new PlistDictionary { ["MobileGestalt"] = values } : values,
        };
        using var stream = new ScriptedStream(FramePlist(reply));
        await using var client = new DiagnosticsRelayClient(stream);
        var result = await client.QueryMobileGestaltAsync(["ProductType", "Missing"]);
        Assert.Single(result);
        Assert.Equal("iPhone11,6", result.GetString("ProductType"));
    }

    [Fact]
    public async Task DiagnosticsRelayParsesBatteryAndMobileGestaltAndRejectsFailureStatus()
    {
        byte[] okBattery = FramePlist(new PlistDictionary
        {
            ["Status"] = "Success",
            ["Diagnostics"] = new PlistDictionary
            {
                ["IORegistry"] = new PlistDictionary
                {
                    ["CurrentCapacity"] = 85L,
                    ["IsCharging"] = true,
                    ["ExternalConnected"] = true,
                    ["FullyCharged"] = false,
                    ["CycleCount"] = 312L,
                    ["DesignCapacity"] = 3110L,
                    ["NominalChargeCapacity"] = 2850L,
                    ["Temperature"] = 2940L,
                    ["Voltage"] = 4180L,
                    ["InstantAmperage"] = 950L,
                },
            },
        });

        byte[] failReply = FramePlist(new PlistDictionary
        {
            ["Status"] = "UnknownRequest",
        });

        using var stream = new ScriptedStream([.. okBattery, .. failReply]);
        await using var client = new DiagnosticsRelayClient(stream);

        BatteryInfo battery = await client.GetBatteryInfoAsync();
        Assert.Equal(85L, battery.CurrentCapacity);
        Assert.True(battery.IsCharging);
        Assert.Equal(312L, battery.CycleCount);
        Assert.Equal(29.4, battery.TemperatureCelsius!.Value, precision: 2);
        Assert.Equal(4180L, battery.VoltageMillivolts);

        var ex = await Assert.ThrowsAsync<DiagnosticsException>(() => client.QueryDiagnosticsAsync("Invalid"));
        Assert.Equal("UnknownRequest", ex.Status);
    }

    [Fact]
    public async Task SyslogRelayDecodesNullAndNewlineDelimitedLines()
    {
        byte[] raw = Encoding.UTF8.GetBytes("line-1\0line-2\r\nline-3\n\0tail-line");
        using var stream = new MemoryStream(raw, writable: false);
        await using var syslog = new SyslogRelayClient(stream);

        var lines = new List<string>();
        await foreach (string line in syslog.WatchLinesAsync())
        {
            lines.Add(line);
        }

        Assert.Equal(["line-1", "line-2", "line-3", "tail-line"], lines);
    }

    [Theory]
    [InlineData("com.apple.webinspectord.disabled", true)]
    [InlineData("com.apple.other", false)]
    [InlineData(null, false)]
    public async Task InspectorOnlyDiagnosesDisabledWhenNotified(string? notification, bool disabled)
    {
        using var stream = new ScriptedStream(notification == null ? [] : FramePlist(new PlistDictionary
            { ["Command"] = "RelayNotification", ["Name"] = notification }));
        var failure = new IOException("Broken pipe");
        var error = await Record.ExceptionAsync(() => WebInspectorPages.RunWithDiagnosticsAsync(
            _ => Task.FromResult<Stream>(stream), async () =>
            {
                using var written = new MemoryStream(stream.WrittenBytes);
                var request = (await new PlistServiceWire(written).ReceiveAsync(default)).AsDictionary();
                Assert.Equal("ObserveNotification", request.GetString("Command"));
                Assert.Equal("com.apple.webinspectord.disabled", request.GetString("Name"));
                throw failure;
            }, default));
        if (disabled) Assert.Same(failure, Assert.IsType<NotSupportedException>(error).InnerException);
        else Assert.Same(failure, error);
    }

    [Fact]
    public async Task InspectorHonorsCallerCancellationOnTransportFailure()
    {
        using var stop = new CancellationTokenSource();
        using var stream = new ScriptedStream(FramePlist(new PlistDictionary
            { ["Command"] = "RelayNotification", ["Name"] = "com.apple.webinspectord.disabled" }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WebInspectorPages.RunWithDiagnosticsAsync(
            _ => Task.FromResult<Stream>(stream), () =>
            {
                stop.Cancel();
                throw new IOException("Socket closed");
            }, stop.Token));
    }

    [Fact]
    public async Task InspectorDoesNotRequireNotificationProxy()
    {
        int calls = 0;
        await WebInspectorPages.RunWithDiagnosticsAsync(_ => throw new KeyNotFoundException(),
            () => { calls++; return Task.CompletedTask; }, default);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task NotificationProxySendsObserveAndStopsOnProxyDeath()
    {
        byte[] relay1 = FramePlist(new PlistDictionary
        {
            ["Command"] = "RelayNotification",
            ["Name"] = NotificationProxyNames.AppInstalled,
        });
        byte[] death = FramePlist(new PlistDictionary
        {
            ["Command"] = "ProxyDeath",
        });

        using var stream = new ScriptedStream([.. relay1, .. death]);
        await using var np = new NotificationProxyClient(stream);
        await np.ObserveAsync([NotificationProxyNames.AppInstalled, NotificationProxyNames.AppUninstalled]);

        var received = new List<string>();
        await foreach (string name in np.WatchAsync())
        {
            received.Add(name);
        }

        Assert.Equal([NotificationProxyNames.AppInstalled], received);
        Assert.True(stream.WrittenBytes.Length > 0);
    }

    [Fact]
    public async Task SpringBoardServicesParsesIconPngAndOrientation()
    {
        byte[] fakePng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        byte[] iconReply = FramePlist(new PlistDictionary { ["pngData"] = fakePng });
        byte[] orientReply = FramePlist(new PlistDictionary { ["interfaceOrientation"] = 1L });

        using var stream = new ScriptedStream([.. iconReply, .. orientReply]);
        await using var sb = new SpringBoardServicesClient(stream);

        Assert.Equal(fakePng, await sb.GetIconPngDataAsync("com.apple.Preferences"));
        Assert.Equal(SpringBoardInterfaceOrientation.Portrait, await sb.GetInterfaceOrientationAsync());
    }

    [UsbDeviceFact]
    public async Task P2ServicesReadOnlyE2EWorksOnRealDevice()
    {
        var usbmuxd = new UsbmuxdClient();
        await using LockdownClient lockdown = await LockdownClient.ConnectFirstDeviceAsync(usbmuxd, handshake: true);

        // 1. DiagnosticsRelay: Battery + MobileGestalt + Goodbye
        await using (var diag = await DiagnosticsRelayClient.ConnectAsync(lockdown))
        {
            BatteryInfo battery = await diag.GetBatteryInfoAsync();
            output.WriteLine($"[Diagnostics] Battery: {battery.CurrentCapacity}%, Charging={battery.IsCharging}, Temp={battery.TemperatureCelsius:F1}C, Voltage={battery.VoltageMillivolts}mV, Cycles={battery.CycleCount}");
            Assert.NotNull(battery.CurrentCapacity);

            var productType = await lockdown.GetStringValueAsync("ProductType");
            Assert.False(string.IsNullOrWhiteSpace(productType));
            try
            {
                var gestalt = await diag.QueryMobileGestaltAsync(["ProductType"]);
                Assert.Equal(productType, gestalt.GetString("ProductType"));
                Assert.False(gestalt.ContainsKey("Status"));
            }
            catch (DiagnosticsException error) when (error.Status == "MobileGestaltDeprecated")
            {
                output.WriteLine("[Diagnostics] MobileGestalt deprecated on this device. ProductType verified via Lockdown.");
            }

            await diag.GoodbyeAsync();
        }

        // 2. SyslogRelay: receive real live syslog lines
        await using (var syslog = await SyslogRelayClient.ConnectAsync(lockdown))
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var lines = new List<string>();
            await foreach (string line in syslog.WatchLinesAsync(cts.Token))
            {
                lines.Add(line);
                if (lines.Count >= 3)
                {
                    break;
                }
            }

            output.WriteLine($"[Syslog] Received {lines.Count} live lines.");
            Assert.NotEmpty(lines);
        }

        // 3. NotificationProxy: observe standard notifications cleanly
        await using (var np = await NotificationProxyClient.ConnectAsync(lockdown))
        {
            await np.ObserveAsync([NotificationProxyNames.AppInstalled, NotificationProxyNames.TimezoneChanged]);
            await np.ShutdownAsync();
            output.WriteLine("[NotificationProxy] Observe + Shutdown succeeded.");
        }

        // 4. SpringBoardServices: fetch Settings app icon PNG & interface orientation & icon layout
        await using (var sb = await SpringBoardServicesClient.ConnectAsync(lockdown))
        {
            byte[] iconPng = await sb.GetIconPngDataAsync("com.apple.Preferences");
            Assert.True(iconPng.Length > 8);
            Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, iconPng.AsSpan(0, 8).ToArray());

            SpringBoardInterfaceOrientation orient = await sb.GetInterfaceOrientationAsync();
            PlistArray iconState = await sb.GetIconStateAsync();
            output.WriteLine($"[SpringBoard] Settings icon PNG={iconPng.Length:N0} B, Orientation={orient}, IconState pages={iconState.Count}");
            Assert.NotEmpty(iconState);
        }

        // 5. CrashReports: list crash report directory (read-only)
        await using (var crashes = await CrashReportsClient.ConnectAsync(lockdown, flushPendingLogs: false))
        {
            var entries = await crashes.ListAsync("/", recursive: false);
            output.WriteLine($"[CrashReports] Root entries: {entries.Count}");
            Assert.NotNull(entries);
        }
    }

    [Fact]
    public async Task BatteryMonitorReturnsTheFirstSampleImmediatelyAndCancelsDuringTheInterval()
    {
        using var stream = new ScriptedStream(FramePlist(new PlistDictionary { ["Status"] = "Success",
            ["Diagnostics"] = new PlistDictionary { ["IORegistry"] = new PlistDictionary { ["Voltage"] = 4200 } } }));
        await using var client = new DiagnosticsRelayClient(stream);
        using var stop = new CancellationTokenSource();
        await using var samples = client.MonitorBatteryAsync(stop.Token).GetAsyncEnumerator();
        Assert.True(await samples.MoveNextAsync());
        Assert.Equal(4200, samples.Current.Voltage);
        Assert.Null(samples.Current.InstantAmperage);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await samples.MoveNextAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MobileSyncAcknowledgesEachBatchAndFinishesBeforeReturning(bool push)
    {
        const string dataClass = "com.apple.Contacts";
        const string empty = "___EmptyParameterString___";
        var responses = new List<PlistArray>
        {
            new() { "DLMessageVersionExchange", 400, 100 }, new() { "DLMessageDeviceReady" },
            new() { "SDMessageSyncDataClassWithComputer", dataClass },
            new() { "SDMessageProcessChanges", dataClass, new PlistDictionary { ["original"] = new PlistDictionary() }, true },
            new() { "SDMessageProcessChanges", dataClass, empty, false }, new() { "SDMessageDeviceReadyToReceiveChanges", dataClass }
        };
        if (push) responses.Add(new() { "SDMessageRemapRecordIdentifiers", dataClass, new PlistDictionary { ["new"] = "device-id" } });
        responses.Add(new() { "SDMessageDeviceFinishedSession", dataClass });
        using var stream = new ScriptedStream(responses.SelectMany(FramePlist).ToArray());
        var sync = new MobileSyncClient(_ => Task.FromResult<Stream>(stream));
        if (push)
        {
            var changes = new Dictionary<string, PlistDictionary?> { ["new"] = new() { [MobileSyncClient.EntityName] = "person" }, ["delete"] = null };
            var maps = await sync.PushChangesAsync(dataClass, changes);
            Assert.Equal("device-id", maps.GetString("new"));
        }
        else Assert.True((await sync.GetAllRecordsAsync(dataClass)).ContainsKey("original"));
        using var captured = new MemoryStream(stream.WrittenBytes);
        var wire = new PlistServiceWire(captured);
        var frames = new List<PlistArray>();
        while (captured.Position < captured.Length) frames.Add((await wire.ReceiveAsync(default)).AsArray());
        Assert.Equal(106L, frames[1][4].AsInt64());
        Assert.Equal(push ? "SDMessageGetChangesFromDevice" : "SDMessageGetAllRecordsFromDevice", frames[2][0].AsString());
        Assert.Equal(2, frames.Count(f => f[0].AsString() == "SDMessageAcknowledgeChangesFromDevice"));
        if (push)
        {
            var change = frames[5];
            Assert.Equal(empty, change[2].AsDictionary().GetString("delete"));
            Assert.False(change[3].AsBoolean());
            Assert.Equal("person", Assert.Single(change[4].AsDictionary().GetArray("SyncDeviceLinkEntityNamesKey")!).AsString());
        }
        Assert.Equal("SDMessageFinishSessionOnDevice", frames[^2][0].AsString());
        Assert.Equal("DLMessageDisconnect", frames[^1][0].AsString());
    }

    [Theory]
    [InlineData("SDMessageCancelSession", false)]
    [InlineData("unexpected", true)]
    public async Task MobileSyncCancelsOnlyWhenTheDeviceSessionIsStillActive(string reply, bool hostCancels)
    {
        var responses = new PlistArray[] { new() { "DLMessageVersionExchange", 400 }, new() { "DLMessageDeviceReady" },
            new() { "SDMessageSyncDataClassWithComputer" }, new() { reply, "com.apple.Contacts", "error" } };
        using var stream = new ScriptedStream(responses.SelectMany(FramePlist).ToArray());
        var client = new MobileSyncClient(_ => Task.FromResult<Stream>(stream));
        var error = await Record.ExceptionAsync(() => client.GetAllRecordsAsync("com.apple.Contacts"));
        Assert.NotNull(error);
        using var captured = new MemoryStream(stream.WrittenBytes);
        var wire = new PlistServiceWire(captured);
        var commands = new List<string>();
        while (captured.Position < captured.Length) commands.Add((await wire.ReceiveAsync(default)).AsArray()[0].AsString());
        Assert.Equal(hostCancels, commands.Contains("SDMessageCancelSession"));
        Assert.DoesNotContain("SDMessageFinishSessionOnDevice", commands);
        Assert.Equal("DLMessageDisconnect", commands[^1]);
    }

    private static byte[] FramePlist(PlistNode node)
    {
        byte[] body = PlistSerializer.WriteXml(node);
        byte[] frame = new byte[4 + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(0, 4), (uint)body.Length);
        body.CopyTo(frame.AsSpan(4));
        return frame;
    }

    private sealed class ScriptedStream(byte[] inbound) : Stream
    {
        private readonly MemoryStream reader = new(inbound, writable: false);
        private readonly MemoryStream writer = new();

        public byte[] WrittenBytes => writer.ToArray();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => reader.Length;
        public override long Position { get => reader.Position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => reader.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => reader.ReadAsync(buffer, cancellationToken);
        public override void Write(byte[] buffer, int offset, int count) => writer.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            writer.Write(buffer.Span);
            return ValueTask.CompletedTask;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
