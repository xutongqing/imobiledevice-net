namespace iMobileDevice.Managed.Tests;

using iMobileDevice.Managed.RemoteXpc;
using iMobileDevice.Tools;
using Xunit;
using static System.Buffers.Binary.BinaryPrimitives;

public class MirrorMediaTests
{
    [Fact]
    public void AudioSkipsHeaderExtensionPaddingAndControlMessages()
    {
        byte[] packet = [0xb1, 101, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0,
            0x10, 0, 0, 1, 4, 5, 6, 7, 55, 66, 0, 2];
        Assert.Equal(new byte[] { 55, 66 }, MirrorAudio.AccessUnit(packet).ToArray());
        Assert.True(MirrorAudio.AccessUnit(packet[..20]).IsEmpty);
        packet[1] = 201;
        Assert.True(MirrorAudio.AccessUnit(packet).IsEmpty);
    }

    [Fact]
    public void CompoundReceiverReportHasSenderAndSequence()
    {
        var report = CoreDeviceClient.ReceiverReport(123, 456, 65537);
        Assert.Equal(52, report.Length);
        Assert.Equal(201, report[1]);
        Assert.Equal(123u, ReadUInt32BigEndian(report.AsSpan(4)));
        Assert.Equal(456u, ReadUInt32BigEndian(report.AsSpan(8)));
        Assert.Equal(65537u, ReadUInt32BigEndian(report.AsSpan(16)));
        Assert.Equal(202, report[33]);
        Assert.Equal(123u, ReadUInt32BigEndian(report.AsSpan(36)));
    }

    [Fact]
    public void HextileHandlesMixedAndUniformEdgeTiles()
    {
        var bytes = Enumerable.Repeat((byte)7, 17 * 2).ToArray();
        bytes[^1] = 8;
        Assert.Equal(new byte[] { 2, 7, 1, 7, 8 }, VncDisplay.Hextile(bytes, 17, 2, 1));
    }

    [Fact]
    public void ExtendedClipboardRoundTripsUtf8WithoutEchoingUpdates()
    {
        const string text = "镜像\n剪贴板 😀";
        var source = new VncClipboard { Extended = true };
        var sink = new VncClipboard { Extended = true };
        Assert.Equal(-8, ReadInt32BigEndian(source.Capabilities().AsSpan(4)));
        var notify = source.Publish(text)!;
        var request = sink.Accept(true, notify[8..]).Response!;
        var reply = source.Accept(true, request[8..]).Response!;
        Assert.Equal(text, sink.Accept(true, reply[8..]).Value);
        Assert.Null(sink.Publish(text));
        Assert.Null(new VncClipboard().Publish(text));
        Assert.Throws<InvalidDataException>(() => new VncClipboard().Accept(true, reply[8..]));
        Assert.Null(source.Publish(new string('a', VncClipboard.Limit + 1)));
    }

    [MacHostFact]
    public void AppleAudioConverterAcceptsMirrorConfiguration()
    {
        using var decoder = new AudioDecoder();
        // 100 ms of a 440 Hz tone encoded by AudioToolbox. Each AU has a little-endian size.
        using var sample = new BinaryReader(new MemoryStream(Convert.FromBase64String(
            "dAAAAH6gqqCEoDfL95f+g+DOGrVMwKt1VjF4iQD9PbCOf9Av7POUjN/YbBe6/VHi7Zytg8ez1SQq7NZIaNvCMLs2saaNu+PFXbvjCHNqBF5ZgReOYEVhmODDODGC4PTtx0r5ce2tK09Nq0qrSowg+C3VWMXiJAPgRQAAAH6PoaQAgkAj+/8f7+fOrezSHRgt1ch/5+Ph45jnqbFWOLQQb96PSt7Qe2H+/8QD6A+xLZgo9QNAANBXh8FurkP/Px8PEEMAAAB+kKchgW/b/X/2fr1LOEaaLdXtYLnjmiubzvFJFNJQPSykhY5AhY4Ah7M5gIOOKLppAKACDNxLnW6taHwW6vawXPHITQAAAH6ShqIEwEf39/9/jrzaGmkuzAy3WZGPIwB6NwLT+kKqGyBoclCBtbEA01IOwp0gTLoGJ6M9aG2VrM7p5QBsokWvYWKoPgt1mRjyMAeARQAAAH6PhSIFAFf8e/7+3n6vTfGdQ6UBbqN/lYeT+UHxeSElR1mEUElAumFC74wjpP37ev4HguoOCRvAFthvHBWB8Fuo3+VhwEcAAAB+lKGzhEBBGBX+ufj2+vOh0HUUW6uQg8eL/AU0ci8+oBUOLXYSzdVvjZFwMzyx1RnYBLYEKcXT6ahqAzK4Pgt1chB48X+AgFAAAAB+koehxKBH9v0/73+OrOgXdhsW6uQgAfIP8dLzYNtu3TGhhkTp5N5+eEhUcmIeeuYAsZlB9lOyZWzIMFTO2pLg22DQADQVwfBbq5CAB8g/xFMAAAB+kKQyyGJAK/b/X/2fzrXcPKexY3GW6va4HX/NFc3neKSJKSgfArWBZtYqQKpAdlkQZwSTCMrGKtC5tEOfNzp5K5I5BeGmfzqXVofBbq9rgdf8gEsAAAB+koaiBMBH9/f/f4682hppLswbW6zIx5GAPRuBaf0hVQ2QNDkoQNrYgGmpB2FOkCZdAxPRnrQ2ytZndrKANlEgCxVB8FusyMeRgDxFAAAAfo+FIgUAV/x7/v7efq9N8Z1DpQFuo3+Vh5P5QfF5ISVHWYRQSUC6YULvjCOk/ft6/geC6g4JG8AW2G8cFYHwW6jf5WHA")));
        int frames = 0, peak = 0;
        while (sample.BaseStream.Position < sample.BaseStream.Length)
        {
            var pcm = decoder.Decode(sample.ReadBytes(sample.ReadInt32())).Span;
            if (pcm.IsEmpty) continue;
            Assert.Equal(1920, pcm.Length);
            for (int i = 0; i < pcm.Length; i += 2) peak = Math.Max(peak, Math.Abs((int)ReadInt16LittleEndian(pcm[i..])));
            frames++;
        }
        Assert.InRange(frames, 5, 10);
        Assert.InRange(peak, 1000, 20000);
    }
}
