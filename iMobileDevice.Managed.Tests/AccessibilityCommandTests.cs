namespace iMobileDevice.Managed.Tests;

using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using iMobileDevice.Managed.Dvt;
using iMobileDevice.Tools;
using Xunit;
using Map = System.Collections.Generic.Dictionary<string, object?>;

public class AccessibilityCommandTests
{
    [Fact]
    public void ParsesPropertyListLiteralsWithoutEvaluatingCode()
    {
        var map = PlistLiteral.Parse("""{'controls': (True, -.5, 0x_FF, 0o70, 0b1_010), 'title': '\u8bbe' '置', 'packet': b'\xff\0'}""").AsDictionary();
        Assert.Equal("设置", map.GetString("title"));
        Assert.Equal(new byte[] { 255, 0 }, map.GetData("packet"));
        var fields = map["controls"].AsArray();
        Assert.True(fields[0].AsBoolean());
        Assert.Equal(-.5, fields[1].AsReal());
        Assert.Equal(new long[] { 255, 56, 10 }, fields.Skip(2).Select(n => n.AsInt64()));
        Assert.Equal("☃\n一가", PlistLiteral.Parse("""'\N{snowman}\N{LF}\N{CJK UNIFIED IDEOGRAPH-4E00}\N{HANGUL SYLLABLE GA}'""").AsString());
        Assert.Throws<FormatException>(() => PlistLiteral.Parse("""'\N{INVALID CHARACTER NAME}'"""));
        Assert.Null(PlistLiteral.ParseArchived("None"));
        var nested = Assert.IsType<Map>(PlistLiteral.ParseArchived("{'values': [1, None]}"));
        Assert.Null(Assert.IsType<object?[]>(nested["values"])[1]);
        Assert.Equal(ulong.MaxValue, PlistLiteral.Parse("0xffff_ffff_ffff_ffff").AsUInt64());
        Assert.Equal("newline\nhere", PlistLiteral.Parse("'''newline\nhere'''").AsString());
        Assert.Equal(2, PlistLiteral.Parse("'a', 'b',").AsArray().Count);
        foreach (string invalid in new[] { "open('file')", "__import__('os')", "[1] + [2]", "{'a':x}", "0x", "1abc", "2**64", "None", "0_3", "'missing", "b'图片'" })
            Assert.Throws<FormatException>(() => PlistLiteral.Parse(invalid));
    }

    [Theory]
    [InlineData("14.8", "deviceBeginAuditCaseIDs:", false)]
    [InlineData("18.7", "deviceBeginAuditTypes:", true)]
    public async Task AuditConsumesOnlyCompletionEventsAndHandlesCleanAndContrastResults(string version, string selector, bool issue)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        async Task Device()
        {
            using var remote = await listener.AcceptTcpClientAsync(token);
            var wire = remote.GetStream();
            byte[] header = new byte[32];
            await wire.ReadExactlyAsync(header, token);
            int length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(12));
            byte[] body = new byte[length];
            await wire.ReadExactlyAsync(body, token);
            int auxLength = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(4));
            Assert.Equal(selector, NsKeyedArchiver.Unarchive(body.AsSpan(16 + auxLength)));
            Assert.Equal("testTypeContrast", Assert.Single(Assert.IsType<List<object?>>(Assert.Single(DtxConnection.DecodeArguments(body.AsMemory(16, auxLength))))));
            await SendEvent(wire, "hostAppStateChanged:", Array.Empty<object>(), token);
            var fields = new Map { ["IssueClassificationValue_v1"] = 12L, ["ForegroundColorValue_v1"] = "gray" };
            await SendEvent(wire, "hostDeviceDidCompleteAuditCategoriesWithAuditIssues:",
                issue ? new object[] { new Map { ["ObjectType"] = "AXAuditIssue_v1", ["Value"] = fields } } : Array.Empty<object>(), token);
            remote.Client.Shutdown(SocketShutdown.Send);
            await wire.CopyToAsync(Stream.Null, token);
        }
        async Task Host()
        {
            using var socket = new TcpClient();
            await socket.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, token);
            await using var audit = await AccessibilityAuditClient.OpenAsync(socket.GetStream(), version, token);
            var results = await audit.RunAuditAsync(["testTypeContrast"], token);
            if (!issue) Assert.Empty(results);
            else
            {
                var row = Assert.Single(results);
                Assert.Equal("testTypeContrast", row["issue_classification"]);
                Assert.Equal("gray", row["foreground_color"]);
            }
        }
        await Task.WhenAll(Device(), Host()).WaitAsync(token);
    }

    private static async Task SendEvent(Stream stream, string selector, object payload, CancellationToken token)
    {
        byte[] name = NsKeyedArchiver.Archive(selector), value = NsKeyedArchiver.Archive(payload);
        using var packet = new MemoryStream();
        using var w = new BinaryWriter(packet);
        int auxLength = 16 + 12 + value.Length, total = auxLength + name.Length;
        w.Write(0x1F3D5B79); w.Write(32); w.Write((short)0); w.Write((short)1); w.Write(16 + total);
        w.Write(1); w.Write(0); w.Write(0); w.Write(0);
        w.Write(2); w.Write(auxLength); w.Write((long)total);
        w.Write(0x1F0L); w.Write(12L + value.Length); w.Write(10); w.Write(2); w.Write(value.Length);
        w.Write(value); w.Write(name);
        await stream.WriteAsync(packet.ToArray(), token);
    }

    [Fact]
    public void FocusAndHierarchyNodesExposeStableIdentifiersAndAttributes()
    {
        var bytes = Convert.FromHexString("27000000006441A27C0000020600000000000000");
        var element = new Map { ["ObjectType"] = "AXAuditElement_v1", ["Value"] = new Map {
            ["PlatformElementValue_v1"] = new Map { ["ObjectType"] = "passthrough", ["Value"] = bytes } } };
        var raw = new Map { ["ObjectType"] = "AXAuditInspectorFocus_v1", ["Value"] = new Map { ["ElementValue_v1"] = element, ["CaptionTextValue_v1"] = "Button" } };
        var focus = AccessibilityAuditClient.FormatFocus(Assert.IsType<Map>(AccessibilityAuditClient.Unwrap(raw)));
        Assert.Equal(Convert.ToHexString(bytes), focus["platform_identifier"]);
        Assert.Equal("06000000-0000-0000-2700-000000000000", focus["estimated_uid"]);
        Assert.Equal("Button", focus["caption"]);
        var node = new Map { ["ObjectType"] = "AXAuditNode_v1", ["Value"] = new Map { ["AuditElementValue_v1"] = element,
            ["HumanReadableRoleDescriptionValue_v1"] = "Switch", ["IsIgnoredValue_v1"] = false } };
        var attributes = Assert.IsType<Map>(AccessibilityAuditClient.Unwrap(node));
        Assert.Equal("Switch", attributes["role_description"]);
        Assert.Equal(false, attributes["is_ignored"]);
    }
}
