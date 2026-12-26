namespace iMobileDevice.Managed.Tests;

using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.RemoteXpc;
using iMobileDevice.Managed.Services;
using iMobileDevice.Managed.Tunnel;
using iMobileDevice.Tools;
using Xunit;
using Cli = iMobileDevice.Tools.Program;

public class UnifiedServicesTests
{
    [Fact]
    public void SyslogGlobFiltersCombineAlternativesAndRequireTheRequestedLabels()
    {
        var matches = ServiceCommands.LogLabelFilter(new(["syslog", "live", "--subsystem", "Com.Apple.*",
            "--subsystem", "Example", "--category", "[!a-c]iew?", "--category", "frontend"]));
        Assert.True(matches("com.apple.UIKit", "Views"));
        Assert.True(matches("EXAMPLE", "FRONTEND"));
        Assert.False(matches("com.apple.UIKit", "views-extra"));
        Assert.False(matches("org.apple.UIKit", "Views"));
        Assert.False(matches("example", "Biews"));
        Assert.False(ServiceCommands.LogLabelFilter(new(["syslog", "live", "--category", "*"]))("example", ""));
        Assert.True(ServiceCommands.LogLabelFilter(new(["syslog", "live"]))("", ""));
    }

    [Fact]
    public void SourceFlagsSeparateNetworkInterfacesFromUsbmuxAndWirelessDiscovery()
    {
        static (bool,bool,bool,bool,bool) Flags(params string[] flags) =>
            TunnelDaemon.Sources(new(["remote", "tunneld", .. flags]), null);
        Assert.Equal((true,true,true,true,true), Flags());
        Assert.Equal((true,false,false,false,false), Flags("--no-usbmux", "--no-wifi", "--no-mobdev2"));
        Assert.Equal((false,true,true,false,false), Flags("--no-usb", "--no-wifi", "--no-mobdev2"));
        Assert.Equal((false,false,false,true,true), Flags("--no-usb", "--no-usbmux"));
        Assert.Equal((false,false,false,false,false), Flags("--upstream", "localhost:55555"));
    }

    [Fact]
    public void EveryLockdownCommandAcceptsSharedTransportSelectors()
    {
        foreach (var command in Arguments.RemoteLockdown)
        {
            string[] args = [.. command.Split(' '), .. Arguments.Commands[command].Split(' ')
                .Where(p => p.Length > 0 && !p.StartsWith('[') && !p.StartsWith('-')).Select(_ => "sample")];
            foreach (string[] choice in new string[][] { ["--rsd","::1","23"], ["--tunnel","abc"],
                ["--native"], ["--userspace"], ["--remotepairing"], ["--remotepairing-host","[::1]:49152"],
                ["--mobdev2"], ["--mobdev2-host","phone.test"] })
                Assert.Equal(command, new Arguments([.. args, .. choice]).Command);
        }
        Assert.Throws<ArgumentException>(() => new Arguments(["afc","ls","--userspace","--tunnel","id"]));
        Assert.Throws<ArgumentException>(() => new Arguments(["backup2","list","dir","--offline","--rsd","::1","5"]));
        Assert.Throws<ArgumentException>(() => new Arguments(["lockdown","get","--native","--remotepairing"]));
        Assert.Throws<ArgumentException>(() => new Arguments(["lockdown","save-pair-record","file","--tunnel","id"]));
        var services = new Dictionary<string,RsdServiceEntry> { ["service.shim.remote"] = new("service.shim.remote", 1, false, new Dictionary<string,object?>()) };
        Assert.Equal("service.shim.remote", LockdownClient.RemoteServiceName("service", services));
        Assert.Throws<NotSupportedException>(() => LockdownClient.RemoteServiceName("missing", services));
    }

    [Fact]
    public void RoutingHonorsVersionPlatformAndExplicitHost()
    {
        Assert.Equal(("fe80::1%en0", (ushort)55), Cli.ParseHost("[fe80::1%en0]:55", 11));
        Assert.Equal(("phone.local", (ushort)49152), Cli.ParseHost("phone.local", 49152));
        Assert.Throws<ArgumentException>(() => Cli.ParseHost("a:0", 10));
        Assert.Throws<ArgumentException>(() => Cli.ParseHost("a:22/path", 10));
        Assert.Equal(new[] {"remotepairing","native","tunneld"}, Cli.RouteOrder(null, true, new Version(17,3)));
        Assert.Equal(new[] {"userspace","remotepairing","tunneld"}, Cli.RouteOrder(null, false, new Version(17,4)));
        Assert.Equal("native", Cli.RouteOrder("NATIVE", true, new Version(18,2))[0]);
        Assert.Equal("tunneld", Cli.RouteOrder("tunneld", false, null)[0]);
    }

    [Fact]
    public async Task ReconnectNeverRetriesAnUnwritableLocalLog()
    {
        var args = new Arguments(["syslog", "live"]);
        args.EnableReconnect();
        int calls = 0;
        var temp = Directory.CreateTempSubdirectory();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            var output = Path.Combine(temp.FullName, "log");
            using var locked = File.Open(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Cli.SubscribeAsync(args, async (_, _) =>
            {
                calls++;
                await using var file = new ServiceCommands.LogDestination(output, true);
                await file.WriteAsync("entry");
                return 0;
            }, deadline.Token));
            Assert.Equal(1, calls);
        }
        finally { temp.Delete(true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InternalTimeoutRetriesButUserCancellationStops(bool http)
    {
        Exception Deadline() => http ? new TaskCanceledException("http", new TimeoutException()) : new OperationCanceledException();
        var args = new Arguments(["syslog", "live"]);
        args.EnableReconnect();
        int calls = 0;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        Assert.Equal(17, await Cli.SubscribeAsync(args, (_, _) =>
            ++calls == 1 ? Task.FromException<int>(Deadline()) : Task.FromResult(17), stop.Token));
        Assert.Equal(2, calls);
        bool triedNext = false;
        await Assert.ThrowsAsync<IOException>(() => RsdTunnel.TryRoutesAsync([
            _ => Task.FromException<RsdTunnel>(Deadline()),
            _ => { triedNext = true; throw new IOException(); }
        ], TimeSpan.FromSeconds(25), stop.Token));
        Assert.True(triedNext);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Cli.SubscribeAsync(args, (_, _) => { stop.Cancel(); throw new OperationCanceledException(stop.Token); }, stop.Token));
    }

    [Fact]
    public async Task ReconnectPinsIdentityAndDoesNotReplayWrites()
    {
        Assert.Throws<ArgumentException>(() => new Arguments(["diagnostics","restart"]).EnableReconnect());
        Assert.Throws<ArgumentException>(() => new Arguments(["backup2","restore","folder"]).EnableReconnect());
        var args = new Arguments(["syslog","live"]);
        args.EnableReconnect();
        int attempts = 0;
        int result = await Cli.SubscribeAsync(args, (a, _) =>
        {
            if (++attempts == 1) { a.Pin("AB-CD"); throw new EndOfStreamException(); }
            Assert.Equal("AB-CD", a.Value("--udid"));
            Assert.True(a.AppendOutput);
            Assert.Throws<InvalidDataException>(() => a.Pin("other"));
            return Task.FromResult(42);
        }, default);
        Assert.Equal(42, result);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public void BridgeBindsTheServicePortToItsOriginalRsdRoute()
    {
        var devices = TunnelDaemonClient.Parse(Encoding.UTF8.GetBytes("""
            {"id":[{"interface":"a","tunnel-address":"::1","tunnel-port":12,"device-info":{"status":"responding"}},
                   {"interface":"b","tunnel-address":"::1","tunnel-port":13,"origin":"up","via":["first"]}]}
            """));
        Assert.Equal("responding", devices[0].DeviceInfo!.Value.GetProperty("status").GetString());
        Assert.Equal("first", Assert.Single(devices[1].Via));
        var url = new TunnelDaemonClient().BridgeUri(devices[1], 88);
        Assert.Contains("rsd-port=13",url.Query);
        Assert.Contains("interface=b",url.Query);
        var rows = devices.Select(d => new TunnelDaemon.Route(d.Udid,d.Address,d.Port,d.Interface,null,null,
            (_,_) => throw new InvalidOperationException())).ToArray();
        var map = new Dictionary<string,TunnelDaemon.Route[]> { ["id"] = rows };
        Assert.Same(rows[1], TunnelDaemon.Resolve("id","::1","88",map,"13","b")!.Value.Route);
        Assert.Null(TunnelDaemon.Resolve("id","::1","88",map,"13","a"));
        Assert.Null(TunnelDaemon.Resolve("id","::1","88",map,"12","b"));
    }

    [Fact]
    public async Task DaemonCanStartEmptyAndFollowRouteChangesWithoutRestarting()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = deadline.Token;
        static int Port()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        using var fixture = new HttpListener();
        string url = $"http://127.0.0.1:{Port()}";
        fixture.Prefixes.Add(url + "/");
        fixture.Start();
        int port = Port();
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/") };
        var daemon = TunnelDaemon.RunAsync(new(["remote","tunneld","--no-usb","--no-usbmux","--no-wifi","--no-mobdev2",
            "--port",port.ToString()]),new(),ct);
        async Task Publish(params int[] ports)
        {
            var context = await fixture.GetContextAsync().WaitAsync(ct);
            Assert.Equal("3",context.Request.Headers["x-tunneld-hops-remaining"]);
            var routes = ports.Select(p => new Dictionary<string,object>
            {
                ["tunnel-address"]="::1",["tunnel-port"]=p,["interface"]="if"+p,
                ["device-info"]=new { status="responding" }
            });
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new { fixture=routes });
            context.Response.ContentLength64 = bytes.Length;
            await context.Response.OutputStream.WriteAsync(bytes,ct);
            context.Response.Close();
            var client = new TunnelDaemonClient(http.BaseAddress);
            while (true)
            {
                var items = await client.ListAsync(ct);
                if (items.Select(i => (int)i.Port).SequenceEqual(ports))
                {
                    Assert.All(items,i => Assert.Equal("responding",i.DeviceInfo!.Value.GetProperty("status").GetString()));
                    return;
                }
                await Task.Delay(30,ct);
            }
        }
        try
        {
            if (daemon.IsCompleted) await daemon;
            Assert.Contains("Hello",await http.GetStringAsync("hello",ct));
            Assert.Contains("--tunnel",await http.GetStringAsync("status",ct));
            using var add = await http.PostAsJsonAsync("upstream",new {url}, ct);
            add.EnsureSuccessStatusCode();
            await Publish(2101,2102);
            await Publish(2102);
            await Publish(2102,2103);
            Assert.Contains("true",await http.GetStringAsync("upstream/status",ct));
            using var remove = new HttpRequestMessage(HttpMethod.Delete,"upstream") { Content=new StringContent(JsonSerializer.Serialize(new {url}), Encoding.UTF8, "application/json") };
            using var deleted = await http.SendAsync(remove,ct);
            deleted.EnsureSuccessStatusCode();
            Assert.Equal("{}",await http.GetStringAsync("/",ct));
        }
        finally
        {
            deadline.Cancel();
            try { await daemon; } catch (OperationCanceledException) { }
        }
    }

    [Fact]
    public async Task ProbeIsLazyCoalescesFailuresAndRetainsTheRoute()
    {
        int attempts = 0;
        var row = new TunnelDaemon.Route("id","::1",22,"usb",null,null,(_,_) =>
        {
            attempts++;
            return Task.FromException<Stream>(new IOException());
        });
        Assert.Contains("unchecked", JsonSerializer.Serialize(row.Listing));
        Assert.Equal(0, attempts);
        row.Health.Request(row, default);
        for (int i=0; i<50 && row.Health.Info.GetProperty("status").GetString() == "checking"; i++) await Task.Delay(10);
        row.Health.Request(row, default);
        Assert.Equal(1,attempts);
        Assert.Contains("not-responding",JsonSerializer.Serialize(row.Listing));
        Assert.Equal((ushort)22,row.Port);
    }

    [Fact]
    public void BackupDirectoryAndRestoreFlagsPreserveDefaultsAndLastChoice()
    {
        var enc = new Arguments(["backup2","encryption","-b","here"]);
        Assert.Equal("here",enc.Value("--backup-directory"));
        var change = new Arguments(["backup2","change-password","old","new","--backup-directory","dir"]);
        Assert.Equal("dir",change.Value("--backup-directory"));
        var restore = new Arguments(["backup2","restore","dir","--reboot","--no-reboot","--no-settings","--settings"]);
        Assert.False(restore.Toggle("--reboot",true));
        Assert.True(restore.Toggle("--settings",true));
    }

    [Fact]
    public async Task ShellAndCommandUseTheSameStructuredCrashReport()
    {
        var (query,path) = CrashReportQuery.FromShell(["--process=app", "-r","--count","2","--match-insensitive","sample","/logs"], true);
        Assert.Equal("/logs", path);
        Assert.Equal(2,query.Count);
        Assert.Matches(Assert.Single(query.Patterns), "Sample.ips");
        var report = IpsCrashReport.Parse("""
            {"panicString":"panic(cpu 0)","stackshot":{"processByPid":{"1":{"procname":"app","threadById":{"2":{"running":true}}}}}}
            """);
        string json = await query.FormatAsync(report,default);
        Assert.Contains("panic(cpu 0)",json);
        Assert.Contains("app",json);
        Assert.DoesNotContain("RawText",json);
        Assert.Contains("RawText",await new CrashReportQuery { Raw=true }.FormatAsync(report,default));
        Assert.Contains("sampleFrame", await new CrashReportQuery().FormatAsync(IpsCrashReport.Parse(
            "Process: Sample [32]\nThread 2 running\n  1 sampleFrame 0x1020"),default));
    }
}
