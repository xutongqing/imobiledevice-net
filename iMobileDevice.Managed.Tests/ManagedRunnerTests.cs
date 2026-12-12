namespace iMobileDevice.Managed.Tests;

using System.Net;
using System.Net.Sockets;
using iMobileDevice.Managed.Dvt;
using iMobileDevice.Managed.Services;
using iMobileDevice.Tools;
using Xunit;
using Map = System.Collections.Generic.Dictionary<string,object?>;

public class ManagedRunnerTests
{
    [Fact]
    public void RunnerUrlUsesDevicePathsIndependentlyOfHost()
    {
        Assert.Equal("file:///A%20B.app/PlugIns/T%23%25.xctest", ManagedXCTest.DeviceFileUrl("/A B.app/PlugIns/T#%.xctest"));
        Assert.Throws<InvalidDataException>(() => ManagedXCTest.DeviceFileUrl("relative.xctest"));
    }

    [Theory]
    [InlineData(16)]
    [InlineData(18)]
    public async Task ControlAndTestChannelsNegotiateRunnerAndReturnConfiguration(int major)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        var id = Guid.NewGuid();
        var config = ManagedXCTest.Configuration(id, "UiTests", "/Example.app/PlugIns/UiTests.xctest", major, "org.test", "/Target.app");
        var run = new ManagedXCTest(config, null);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        async Task<Stream> Connect()
        {
            var socket = new TcpClient();
            await socket.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
            return socket.GetStream();
        }
        var methods = new System.Collections.Concurrent.ConcurrentQueue<string>();
        object? Handle(DtxMessage message)
        {
            string selector = (string)message.Payload!;
            methods.Enqueue(selector);
            return selector.StartsWith("_IDE_authorize", StringComparison.Ordinal) ? true : null;
        }
        await using var ctrl = await DvtClient.OpenAsync(await Connect(), ct, run.Dispatch);
        using var first = await listener.AcceptTcpClientAsync(ct);
        await using var control = new DtxConnection(first.GetStream(), false, Handle);
        await using var test = await DvtClient.OpenAsync(await Connect(), ct, run.Dispatch);
        using var second = await listener.AcceptTcpClientAsync(ct);
        var started = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var device = new DtxConnection(second.GetStream(), false, msg => {
            if (msg.Payload is "_IDE_startExecutingTestPlanWithProtocolVersion:") started.TrySetResult(msg.ChannelCode);
            return Handle(msg);
        });
        var launched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var task = run.RunAsync(ctrl, test, id, major, _ => { launched.SetResult(); return Task.FromResult(88); }, ct);
        await launched.Task.WaitAsync(ct);
        await device.InvokeAsync(0, "_requestChannelWithCode:identifier:", [DtxAuxArg.Int32(7),
            DtxAuxArg.Archived("dtxproxy:XCTestDriverInterface:XCTestManager_IDEInterface")], cancellationToken: ct);
        var reply = await device.InvokeAsync(7, "_XCT_testRunnerReadyWithCapabilities:", cancellationToken: ct);
        var map = Assert.IsType<Map>(reply.Payload);
        Assert.Equal("XCTestConfiguration", map["$classname"]);
        Assert.Equal("org.test", map["targetApplicationBundleID"]);
        Assert.Equal(id.ToByteArray(true), Assert.IsType<byte[]>(Assert.IsType<Map>(map["sessionIdentifier"])["NS.uuidbytes"]));
        Assert.Equal(unchecked((uint)-7), await started.Task.WaitAsync(ct));
        await device.InvokeAsync(7, "_XCT_didFinishExecutingTestPlan", expectsReply:false, cancellationToken:ct);
        await task;
        Assert.Contains("_IDE_authorizeTestSessionWithProcessID:", methods);
        Assert.Contains(major >= 17 ? "_IDE_initiateControlSessionWithCapabilities:" : "_IDE_initiateControlSessionWithProtocolVersion:", methods);
    }

    [Fact]
    public void AllRunnerCommandsExposeManagedMode()
    {
        var commands = Arguments.Commands.Where(x => x.Key.StartsWith("developer wda ") || x.Key == "developer dvt xcuitest").ToArray();
        Assert.Equal(11, commands.Length);
        Assert.All(commands, c => Assert.Contains("--runner=MODE", c.Value));
    }
}
