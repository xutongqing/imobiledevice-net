namespace iMobileDevice.Managed.Tests;

using System.Buffers.Binary;
using System.Text;
using iMobileDevice.Managed.Dvt;
using iMobileDevice.Tools;
using Xunit;

public class TraceEventDecoderTests
{
    private static KernelTraceEvent Event(uint id, int kind, ulong thread, params ulong[] values)
    {
        var data = new byte[32];
        for (int i = 0; i < values.Length; i++) BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(8 * i), values[i]);
        return new(100, thread, id, kind, data, "demo", 1);
    }

    [Fact]
    public void CatalogDecodesSyscallAndMachFields()
    {
        var decoder = new TraceEventDecoder();
        Assert.Null(decoder.Feed(Event(1, 1, 1, 0, 8192, 3, 2), "BSC_mmap"));
        var result = decoder.Feed(Event(1, 2, 1, 0, 123), "BSC_mmap")!;
        Assert.Equal(8192UL, result.Fields["len"]);
        Assert.Equal(3UL, result.Fields["prot"]);
        Assert.Equal(123L, result.Fields["return"]);
        var sched = decoder.Feed(Event(4, 0, 2, 1, 667, 23, 42), "MACH_SCHED")!;
        Assert.Equal(667UL, sched.Fields["to"]);
        Assert.Equal(42UL, sched.Fields["to_sched_pri"]);
        var calls = KdebugEvents.TraceNames().Values.Distinct().Where(s => s.StartsWith("BSC_") && TraceEventDecoder.Layout(s) != null).ToList();
        Assert.True(calls.Count >= 395);
        foreach (var name in calls) TraceProfileCommands.Describe(name[4..], new byte[32], new byte[32]);
    }

    [Fact]
    public void FileLookupKeepsUtf8AcrossRecordBoundariesAndOnlyJoinsItsThread()
    {
        var decoder = new TraceEventDecoder();
        Assert.Null(decoder.Feed(Event(4, 1, 8), "BSC_open"));
        Assert.Null(decoder.Feed(Event(4, 1, 9), "BSC_open"));
        string expected = "/" + new string('a', 22) + "中文";
        byte[] path = Encoding.UTF8.GetBytes(expected);
        var a = Event(5, 1, 8, 321);
        var b = Event(5, 2, 8);
        path[..24].CopyTo(a.Arguments, 8);
        path[24..].CopyTo(b.Arguments, 0);
        Assert.Null(decoder.Feed(a, "VFS_LOOKUP"));
        Assert.Equal(expected, decoder.Feed(b, "VFS_LOOKUP")!.Fields["path"]);
        Assert.False(decoder.Feed(Event(4, 2, 9), "BSC_open")!.Fields.ContainsKey("paths"));
        var result = decoder.Feed(Event(4, 2, 8), "BSC_open")!;
        Assert.Equal(expected, Assert.Single(Assert.IsType<List<string>>(result.Fields["paths"])));
    }

    [Fact]
    public void DiskCompletionMatchesBufferAcrossThreadsAndNeverAcrossTraceLoss()
    {
        var decoder = new TraceEventDecoder();
        var start = Event(0x3020008, 0, 12, 72, 3, 31, 1024);
        var end = Event(0x302000c, 0, 99, 72, 24, 4, 3);
        Assert.Null(decoder.Feed(start, "P_RdData"));
        var io = decoder.Feed(end, "P_RdDataDone")!;
        Assert.Equal(12UL, io.Start.Thread);
        Assert.Equal(1024UL, io.Fields["size"]);
        Assert.Equal(4UL, io.Fields["residual"]);
        Assert.Equal(3UL, io.Fields["error"]);
        Assert.Null(decoder.Feed(start, "P_RdData"));
        decoder.Clear();
        Assert.False(decoder.Feed(end, "P_RdDataDone")!.Fields.ContainsKey("size"));
    }

    [Fact]
    public void DyldUsesBigEndianImageUuidAndResolvesStringId()
    {
        var decoder = new TraceEventDecoder();
        var global = Event(1, 3, 9, 0, 123);
        "libtest"u8.CopyTo(global.Arguments.AsSpan(16));
        decoder.Feed(global, "TRACE_STRING_GLOBAL");
        var map = Event(2, 0, 3, 0, 0, 0x10400);
        for (byte i = 0; i < 16; i++) map.Arguments[i] = i;
        Assert.Equal(Guid.Parse("00010203-0405-0607-0809-0a0b0c0d0e0f"), decoder.Feed(map, "DYLD_uuid_map_a")!.Fields["uuid"]);
        var image = decoder.Feed(Event(3, 0, 3, 0, 123), "DYLD_uuid_map_b")!;
        Assert.Equal(0x10400UL, image.Fields["loadAddress"]);
        Assert.Equal("libtest", image.Fields["path"]);
    }
}
