namespace iMobileDevice.Tools;

using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using iMobileDevice.Managed.RemoteXpc;

internal static class MirrorAudio
{
    public static ReadOnlyMemory<byte> AccessUnit(ReadOnlyMemory<byte> packet)
    {
        var data = packet.Span;
        if (data.Length < 12 || data[0] >> 6 != 2 || (data[1] & 127) is >= 64 and <= 95) return default;
        int start = 12 + (data[0] & 15) * 4;
        if ((data[0] & 16) != 0)
        {
            if (start + 4 > data.Length) return default;
            start += 4 + 4 * BinaryPrimitives.ReadUInt16BigEndian(data[(start + 2)..]);
        }
        int padding = (data[0] & 32) == 0 ? 0 : data[^1];
        return start < data.Length - padding ? packet[start..(data.Length - padding)] : default;
    }

    internal static async Task PlayAsync(CoreDeviceClient device, Guid session, Stream? output, CancellationToken token)
    {
        Process? player = null;
        try
        {
            using var decoder = new AudioDecoder();
            if (output == null)
            {
                player = Process.Start(new ProcessStartInfo("ffplay", "-nodisp -autoexit -loglevel error -f s16le -ar 48000 -ch_layout stereo -i pipe:0")
                    { UseShellExecute = false, RedirectStandardInput = true }) ?? throw new IOException("Cannot start ffplay.");
                output = player.StandardInput.BaseStream;
            }
            await foreach (var packet in device.MirrorPacketsAsync(false, null, session, token))
            {
                var unit = AccessUnit(packet);
                if (unit.IsEmpty) continue;
                var pcm = decoder.Decode(unit);
                if (!pcm.IsEmpty) await output.WriteAsync(pcm, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e) { Console.Error.WriteLine($"Audio ended: {e.Message}"); }
        finally
        {
            if (player != null)
            {
                if (!player.HasExited) player.Kill();
                player.Dispose();
            }
        }
    }
}

// AudioToolbox must receive the negotiated 480 frames per packet for AAC-ELD.
internal sealed class AudioDecoder : IDisposable
{
    private const string Library = "/System/Library/Frameworks/AudioToolbox.framework/AudioToolbox";
    [StructLayout(LayoutKind.Sequential)]
    private struct Format
    {
        public double Rate;
        public uint Codec, Flags, PacketSize, Frames, FrameSize, Channels, Bits, Reserved;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct BufferList
    {
        public uint Count, Alignment, Channels, Length;
        public IntPtr Data;
    }
    private delegate int Input(IntPtr converter, ref uint count, ref BufferList buffers, IntPtr description, IntPtr context);
    [DllImport(Library)] private static extern int AudioConverterNew(ref Format input, ref Format output, out IntPtr converter);
    [DllImport(Library)] private static extern int AudioConverterSetProperty(IntPtr converter, uint property, uint length, byte[] value);
    [DllImport(Library)] private static extern int AudioConverterFillComplexBuffer(IntPtr converter, Input callback, IntPtr context,
        ref uint frames, ref BufferList buffers, IntPtr descriptions);
    [DllImport(Library)] private static extern int AudioConverterDispose(IntPtr converter);
    private IntPtr converter, description, input, output;
    private int length;
    private readonly byte[] pcm = new byte[1920];
    private readonly Input callback;

    public AudioDecoder()
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("AAC-ELD playback requires macOS.");
        callback = Supply;
        var aac = new Format { Rate = 48000, Codec = 0x61616365, Frames = 480, Channels = 2 };
        var raw = new Format { Rate = 48000, Codec = 0x6c70636d, Flags = 12, PacketSize = 4, Frames = 1, FrameSize = 4, Channels = 2, Bits = 16 };
        if (AudioConverterNew(ref aac, ref raw, out converter) != 0) throw new IOException("AAC-ELD converter unavailable.");
        try
        {
            // AudioToolbox expects an MPEG-4 ES descriptor containing the AAC-ELD
            // AudioSpecificConfig (48 kHz stereo, short 480-sample frames).
            byte[] cookie = Convert.FromHexString("0380808024000000048080801640140018000001F4000001F4000580808004F8E65000068080800102");
            if (AudioConverterSetProperty(converter, 0x646d6763, (uint)cookie.Length, cookie) != 0)
                throw new IOException("Invalid AAC-ELD configuration.");
            description = Marshal.AllocHGlobal(16);
            Marshal.WriteInt64(description, 0);
            Marshal.WriteInt32(description, 8, 0);
            input = Marshal.AllocHGlobal(65536);
            output = Marshal.AllocHGlobal(pcm.Length);
        }
        catch { Dispose(); throw; }
    }

    private int Supply(IntPtr handle, ref uint count, ref BufferList buffers, IntPtr desc, IntPtr context)
    {
        if (length == 0) { count = 0; return 0; }
        count = 1;
        buffers = new BufferList { Count = 1, Channels = 2, Data = input, Length = (uint)length };
        Marshal.WriteInt32(description, 12, length);
        if (desc != IntPtr.Zero) Marshal.WriteIntPtr(desc, description);
        length = 0;
        return 0;
    }

    public ReadOnlyMemory<byte> Decode(ReadOnlyMemory<byte> unit)
    {
        ObjectDisposedException.ThrowIf(converter == IntPtr.Zero, this);
        if (unit.Length is 0 or > 65535) return default;
        length = unit.Length;
        Marshal.Copy(unit.ToArray(), 0, input, length);
        var buffers = new BufferList { Count = 1, Channels = 2, Length = (uint)pcm.Length, Data = output };
        uint frames = 480;
        int status = AudioConverterFillComplexBuffer(converter, callback, IntPtr.Zero, ref frames, ref buffers, IntPtr.Zero);
        if (status != 0) throw new IOException($"AudioToolbox {status:x} input {length} frames {frames} out {buffers.Length}");
        if (frames == 0 || buffers.Length > pcm.Length) return default;
        Marshal.Copy(output, pcm, 0, (int)buffers.Length);
        return pcm.AsMemory(0, (int)buffers.Length);
    }

    public void Dispose()
    {
        if (converter == IntPtr.Zero) return;
        AudioConverterDispose(converter);
        converter = IntPtr.Zero;
        Marshal.FreeHGlobal(input);
        Marshal.FreeHGlobal(output);
        Marshal.FreeHGlobal(description);
    }
}
