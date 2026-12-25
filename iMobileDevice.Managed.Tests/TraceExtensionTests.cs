namespace iMobileDevice.Managed.Tests;

using iMobileDevice.Managed.Dvt;
using iMobileDevice.Tools;
using Xunit;
using static System.Buffers.Binary.BinaryPrimitives;

public class TraceExtensionTests
{
    [Fact]
    public void LockdownTimezoneCanBeIntegerOrReal()
    {
        Assert.Equal(28800, Program.DeviceOffset(new Plist.PlistReal(28800)));
        Assert.Equal(-18000, Program.DeviceOffset(new Plist.PlistInteger(-18000)));
        Assert.Throws<InvalidDataException>(() => Program.DeviceOffset(new Plist.PlistReal(double.NaN)));
    }

    [Fact]
    public void TypedLogConversionsKeepArgumentsAligned()
    {
        var format = new ActivityFormat("%% %{public, bool}d %hhd %#08x %+.2f %-.3s %p %{private}@ %llu", 8);
        Assert.Equal("true", format.Render("uint64", 1ul));
        Assert.Equal("-1", format.Render("uint64", 255ul));
        Assert.Equal("0x0000ff", format.Render("uint64", 255ul));
        Assert.Equal("+1.25", format.Render("decimal", 1.25));
        Assert.Equal("abc", format.Render("string", "abcdef"));
        Assert.Equal("0x123456789", format.Render("address", 0x123456789ul));
        Assert.Equal("<private>", format.Render("private", null));
        Assert.Equal("18446744073709551615", format.Render("uint64", ulong.MaxValue));
    }

    [Fact]
    public void FormatsNetworkAndBinaryArgumentsWithoutLosingPrecision()
    {
        var format = new ActivityFormat("%{network:tcp_flags}x %{network:tcp_state}d %{public,mdns:rrtype}d %{uuid_t}.16P %.2e", 5);
        Assert.Equal("[S.]", format.Render("uint64", 18ul));
        Assert.Equal("ESTABLISHED", format.Render("uint64", 4ul));
        Assert.Equal("AAAA", format.Render("uint64", 28ul));
        Assert.Equal("01234567-89AB-CDEF-0123-456789ABCDEF", format.Render("data", "0123456789abcdef0123456789abcdef"));
        Assert.Equal("1.25e+01", format.Render("decimal", 12.5));
    }

    [Theory]
    [InlineData(64)]
    [InlineData(72)]
    public void V3ChunksSpanDtxFrames(int eventSize)
    {
        var decoder = new KernelTraceDecoder();
        var bytes = new byte[56 + 48 + 88];
        void Word(int at, uint value) => WriteUInt32LittleEndian(bytes.AsSpan(at), value);
        Word(0, 0x55aa0300); Word(8, 40); Word(16, 125); Word(20, 3); Word(24, 24); Word(32, 2000);
        Word(56, 0x1d00); Word(64, 32); Word(72, 42); Word(80, 123);
        "demo"u8.CopyTo(bytes.AsSpan(84));
        Word(104, 0x1e00); Word(112, (uint)eventSize); Word(128, 48);
        var records = bytes.Chunk(7).SelectMany(decoder.Feed).ToArray();
        Assert.Equal(48ul, ReadUInt64LittleEndian(Assert.Single(records)));
        Assert.Equal("demo", decoder.Names[decoder.Threads[42]]);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(2000).AddTicks(10), decoder.Clock!.ConvertTimestamp(48));
        Assert.Throws<InvalidDataException>(() => decoder.Feed(Enumerable.Repeat((byte)255, 16).ToArray()));
    }

    [Fact]
    public void MachOImageMatchesUuidAndSlideAndBounds()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            Guid uuid = Guid.NewGuid();
            var bytes = new byte[192];
            void Word(int at, uint value) => WriteUInt32LittleEndian(bytes.AsSpan(at), value);
            Word(0, 0xfeedfacf); Word(16, 3); Word(20, 120);
            Word(32, 0x19); Word(36, 72); "__TEXT"u8.CopyTo(bytes.AsSpan(40)); Word(56, 4096); Word(64, 1024);
            Word(104, 0x1b); Word(108, 24); uuid.ToByteArray(true).CopyTo(bytes, 112);
            Word(128, 2); Word(132, 24); Word(136, 152); Word(140, 1); Word(144, 168); Word(148, 24);
            Word(152, 1); Word(156, 0xf); Word(160, 4100); "_demo"u8.CopyTo(bytes.AsSpan(169));
            File.WriteAllBytes(Path.Combine(dir.FullName, "Foo"), bytes);
            var kernel = new TraceSymbols(Path.Combine(dir.FullName, "Foo"));
            Assert.Equal("_demo + 6", kernel.ResolveCrash(uuid, 10, null));
            Assert.Equal("_demo + 6", kernel.ResolveCrash(null, 0, 4106));
            Assert.Null(kernel.ResolveCrash(Guid.NewGuid(), 10, null));
            Assert.Null(kernel.ResolveCrash(uuid, 1024, null));
            var symbols = new TraceSymbols(dir.FullName, 0x1000);
            Assert.Equal(("_demo", 6UL), symbols.ResolveLog(uuid, 10));
            Assert.Null(symbols.ResolveLog(uuid, 4));
            Assert.Null(symbols.ResolveLog(Guid.Empty, 10));
            Assert.EndsWith("_demo + 0x6", symbols.Resolve(new(10, uuid, 10)));
            Assert.EndsWith("_demo + 0x6", symbols.Resolve(new(0x200a, null, null)));
            Assert.Null(symbols.Resolve(new(0x2500, null, null)));
            Assert.False(DeviceSupport.IsCache("dyld_shared_cache_arm64e.01"));
            Assert.True(DeviceSupport.IsCache("dyld_shared_cache_arm64e"));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void MoreSyscallsAreNamedAndKeepErrno()
    {
        var input = new byte[32];
        WriteUInt64LittleEndian(input.AsSpan(8), 9);
        var result = TraceProfileCommands.Describe("kill", input, input);
        Assert.Equal(9ul, result.Fields["signal"]);
        Assert.Equal(0ul, result.Fields["errno"]);
    }
}
