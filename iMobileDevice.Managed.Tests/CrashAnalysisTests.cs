namespace iMobileDevice.Managed.Tests;

using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using iMobileDevice.Managed.Services;
using Xunit;

public class CrashAnalysisTests
{
    [Theory]
    [InlineData("", "")]
    [InlineData("", "\n")]
    [InlineData("", "\r\n")]
    [InlineData("{\"bug_type\":\"309\"}\r\n", "\n")]
    [InlineData("", "  \r\n\n")]
    public void SingleObjectAndHeaderBodyReportsRetainThreads(string header, string ending)
    {
        const string json = """{"procName":"sample","pid":12,"threads":[{"id":21,"frames":[{"imageOffset":101}]}]}""";
        foreach (var body in new[] { json, json.Replace("{", "{\n") })
        {
            var report = IpsCrashReport.Parse(header + body + ending);
            Assert.Equal(12, report.Pid);
            var process = Assert.Single(CrashAnalysis.Parse(report).Processes);
            Assert.Equal("12", process.Pid);
            var thread = Assert.Single(process.Threads);
            Assert.Equal("21", thread.Id);
            Assert.Equal(101UL, Assert.Single(thread.Frames).Offset);
        }
    }

    [Fact]
    public void DamagedCrashBodyIsNotSilentlyReducedToAnEmptyReport()
    {
        var report = IpsCrashReport.Parse("{\"bug_type\":\"309\"}\n{\"threads\":\n");
        Assert.ThrowsAny<JsonException>(() => CrashAnalysis.Parse(report));
    }

    private const string Report = """
        {"bug_type":"288","app_name":"Private"}
        {"product":"iPhone1,2","build":"iOS (23ABC)","binaryImages":[["00345678-0000-0000-0000-000000000abc",4096,"K"]],
         "processByPid":{"21":{"procname":"alpha","threadById":{"25":{"state":["TH_RUN"],"kernelFrames":[[0,17]]},
         "26":{"state":["TH_WAIT"],"kernelFrames":[[0,32]]}}},"1":{"procname":"beta","threadById":{}}}}
        """;

    [Theory]
    [InlineData("21")]
    [InlineData("alpha")]
    public void StackshotThreadsCanBeFilteredByPidOrName(string process)
    {
        var report = IpsCrashReport.Parse(Report);
        var analysis = CrashAnalysis.Parse(report, [process], running: true);
        Assert.Equal("23ABC", analysis.Build);
        var thread = Assert.Single(Assert.Single(analysis.Processes).Threads);
        Assert.True(thread.Running);
        Assert.Equal("25", thread.Id);
        Assert.True(Assert.Single(thread.Frames).Kernel);
        Assert.Equal(2, CrashAnalysis.Parse(report, all: true).Processes.Count);
        Assert.Throws<ArgumentException>(() => CrashAnalysis.Parse(report, ["unknown"]));
    }

    [Fact]
    public async Task UserCrashAndJetsam()
    {
        var user = IpsCrashReport.Parse("""
            {"bug_type":"309"}
            {"procName":"alpha","pid":12,"faultingThread":1,"usedImages":[{"name":"library"}],
             "threads":[{"id":1},{"id":2,"frames":[{"imageIndex":0,"imageOffset":40,"symbol":"main"}]}]}
            """);
        var frame = Assert.Single(Assert.Single(Assert.Single(CrashAnalysis.Parse(user).Processes).Threads).Frames);
        Assert.Equal("main", frame.Symbol);
        Assert.Equal(2, Assert.Single(CrashAnalysis.Parse(user, all: true).Processes).Threads.Count);
        var list = CrashAnalysis.Parse(IpsCrashReport.Parse("""{"processes":[{"pid":17,"name":"alpha"},{"pid":23,"name":"beta"}]}"""), ["23"]);
        Assert.Equal("beta", Assert.Single(list.Processes).Name);
        await Assert.ThrowsAsync<ArgumentException>(() => list.SymbolicateAsync(signatures: "absent"));
    }

    [Fact]
    public async Task BatchLookupOnlySendsBuildAndImageOffsets()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var ct = timeout.Token;
        var server = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/");
        var query = CrashAnalysis.Parse(IpsCrashReport.Parse(Report), running: true).SymbolicateAsync(server: server, token: ct);
        using var client = await listener.AcceptTcpClientAsync(ct);
        var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        Assert.Equal("POST /functions HTTP/1.1", await reader.ReadLineAsync(ct));
        while ((await reader.ReadLineAsync(ct))?.Length > 0) { }
        var size = Convert.ToInt32(await reader.ReadLineAsync(ct), 16);
        var text = new char[size];
        Assert.Equal(size, await reader.ReadBlockAsync(text, ct));
        string request = new(text);
        Assert.DoesNotContain("Private", request);
        Assert.DoesNotContain("alpha", request);
        using var json = JsonDocument.Parse(request);
        Assert.Equal(17, json.RootElement.GetProperty("kernel_images").EnumerateObject().Single().Value[0].GetInt32());
        string response = """
            {"dsc":null,"kernelcache":{"images":{"00345678-0000-0000-0000-000000000ABC":["kernel",4096,8192]},
            "functions":{"00345678-0000-0000-0000-000000000abc":[[4112,4120,"schedule"]]}}}
            """;
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {response.Length}\r\nConnection: close\r\n\r\n{response}"), ct);
        Assert.Equal("schedule + 1", (await query).Processes[0].Threads[0].Frames[0].Symbol);
    }
}
