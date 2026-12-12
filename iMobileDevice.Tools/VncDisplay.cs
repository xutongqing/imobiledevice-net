namespace iMobileDevice.Tools;

using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using iMobileDevice.Managed.RemoteXpc;

internal static class VncDisplay
{
    private sealed record Frame(int Width, int Height, byte[] Pixels);
    private sealed class PixelFormat
    {
        public byte[] Bytes { get; private set; } = [32, 24, 0, 1, 0, 255, 0, 255, 0, 255, 16, 8, 0, 0, 0, 0];
        private int[] max = [255, 255, 255];
        internal void Set(byte[] bytes)
        {
            if (bytes[0] is not (8 or 16 or 32) || bytes[1] > bytes[0] || bytes[3] != 1) throw new InvalidDataException("Expected VNC true-color pixels.");
            var limits = new int[3];
            uint bits = 0;
            for (int i = 0; i < 3; i++)
            {
                int shift = bytes[10 + i], n = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(4 + i * 2));
                if (n == 0 || (n & (n + 1)) != 0 || shift >= bytes[0] || ((ulong)n << shift) >= (1UL << bytes[0])
                    || (bits & ((uint)n << shift)) != 0) throw new InvalidDataException("Invalid VNC channel mask.");
                limits[i] = n;
                bits |= (uint)n << shift;
            }
            max = limits; Bytes = bytes;
        }

        internal byte[] Encode(Frame frame, int x, int y, int w, int h)
        {
            int size = Bytes[0] / 8;
            var result = new byte[checked(w * h * size)];
            int to = 0;
            for (int row = 0; row < h; row++)
            {
                int from = ((y + row) * frame.Width + x) * 3;
                for (int col = 0; col < w; col++)
                {
                    uint pixel = 0;
                    for (int c = 0; c < 3; c++) pixel |= (uint)((frame.Pixels[from++] * max[c] + 127) / 255) << Bytes[10 + c];
                    for (int n = 0; n < size; n++) result[to++] = (byte)(pixel >> (8 * (Bytes[2] == 0 ? n : size - 1 - n)));
                }
            }
            return result;
        }
    }

    internal static async Task ServeAsync(Stream net, string? password, CoreDeviceClient device, long? display, CancellationToken token, bool control = false,
        bool audio = false, bool clipboard = false, bool lowLatency = false)
    {
        using var handshake = CancellationTokenSource.CreateLinkedTokenSource(token);
        handshake.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            byte[] version = "RFB 003.008\n"u8.ToArray();
            await net.WriteAsync(version, handshake.Token);
            var peer = new byte[12];
            await net.ReadExactlyAsync(peer, handshake.Token);
            if (!peer.SequenceEqual(version)) throw new InvalidDataException("Expected an RFB 3.8 client.");
            byte auth = password == null ? (byte)1 : (byte)2;
            await net.WriteAsync(new byte[] { 1, auth }, handshake.Token);
            var choice = new byte[1];
            await net.ReadExactlyAsync(choice, handshake.Token);
            if (choice[0] != auth) throw new InvalidDataException("Unsupported VNC security type.");
            if (password != null)
            {
                var challenge = RandomNumberGenerator.GetBytes(16);
                await net.WriteAsync(challenge, handshake.Token);
                var actual = new byte[16];
                await net.ReadExactlyAsync(actual, handshake.Token);
                if (!CryptographicOperations.FixedTimeEquals(ChallengeAnswer(challenge, password), actual))
                {
                    byte[] reason = "Authentication failed"u8.ToArray();
                    var denied = new byte[8 + reason.Length];
                    BinaryPrimitives.WriteUInt32BigEndian(denied, 1);
                    BinaryPrimitives.WriteInt32BigEndian(denied.AsSpan(4), reason.Length); reason.CopyTo(denied, 8);
                    await net.WriteAsync(denied, handshake.Token);
                    return;
                }
            }
            await net.WriteAsync(new byte[4], handshake.Token);
            await net.ReadExactlyAsync(choice, handshake.Token); // ClientInit.shared-flag
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return; }

        var sessionId = Guid.NewGuid();
        await DisplayMirror.WithDecoderAsync(device, display, false, async (output, ct) =>
        {
            using var frames = new BufferedStream(output, 128 * 1024);
            using var session = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Frame latest = await ReadFrameAsync(frames, ct);
            await using var input = control ? MirrorInput.Create(device, display) : null;
            Frame? lastSent = null;
            var format = new PixelFormat();
            int width = latest.Width, height = latest.Height;
            byte[] title = Encoding.UTF8.GetBytes("Device display");
            var hello = new byte[24 + title.Length];
            Put16(hello, 0, width); Put16(hello, 2, height); format.Bytes.CopyTo(hello, 4);
            BinaryPrimitives.WriteInt32BigEndian(hello.AsSpan(20), title.Length);
            title.CopyTo(hello, 24);
            await net.WriteAsync(hello, ct);
            bool resize = false, hextile = false;
            string? previousText = null;
            long nextPoll = 0;
            Task play = audio ? MirrorAudio.PlayAsync(device, sessionId, null, session.Token) : Task.CompletedTask;
            Task produce = Pump(), serve = Respond();
            try { await await Task.WhenAny(produce, serve); }
            finally
            {
                session.Cancel();
                try { await Task.WhenAll(produce, serve, play); } catch (Exception) when (session.IsCancellationRequested) { }
            }

            async Task Pump()
            {
                while (true) Volatile.Write(ref latest, await ReadFrameAsync(frames, session.Token));
            }

            async Task Respond()
            {
                var code = new byte[1];
                while (await net.ReadAsync(code, session.Token) != 0)
                {
                    switch (code[0])
                    {
                        case 0: var setting = await Read(19); format.Set(setting[3..]); break;
                        case 2:
                            var header = await Read(3);
                            int count = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(1));
                            var encodings = await Read(count * 4); resize = false;
                            hextile = false;
                            bool chosen = false;
                            for (int i = 0; i < encodings.Length; i += 4)
                            {
                                int encoding = BinaryPrimitives.ReadInt32BigEndian(encodings.AsSpan(i));
                                resize |= encoding == -223;
                                if (!chosen && encoding is 0 or 5) { chosen = true; hextile = encoding == 5; }
                            }
                            break;
                        case 3:
                            var request = await Read(9);
                            if (clipboard && Environment.TickCount64 >= nextPoll)
                            {
                                nextPoll = Environment.TickCount64 + 1000;
                                string? text = await device.Pasteboard.GetTextAsync(token: session.Token);
                                if (text != null && text != previousText && text.Length <= 1048576 && text.All(c => c <= 255))
                                {
                                    previousText = text;
                                    var payload = new byte[text.Length + 8];
                                    payload[0] = 3;
                                    BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(4), text.Length);
                                    Encoding.Latin1.GetBytes(text, payload.AsSpan(8));
                                    await net.WriteAsync(payload, session.Token);
                                }
                            }
                            var frame = Volatile.Read(ref latest);
                            if (request[0] != 0 && ReferenceEquals(frame, lastSent))
                            {
                                await Task.Delay(50, session.Token);
                                frame = Volatile.Read(ref latest);
                                if (ReferenceEquals(frame, lastSent)) { await net.WriteAsync(new byte[4], session.Token); break; }
                            }
                            if (width != frame.Width || height != frame.Height)
                            {
                                if (!resize) throw new IOException("The display changed size. Reconnect the VNC viewer.");
                                width = frame.Width; height = frame.Height;
                                await SendRectangle(0, 0, width, height, -223, []);
                                break;
                            }
                            int x = Math.Min(width, (int)BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(1)));
                            int y = Math.Min(height, (int)BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(3)));
                            int w = Math.Min(width - x, BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(5)));
                            int h = Math.Min(height - y, BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(7)));
                            if (w == 0 || h == 0) await net.WriteAsync(new byte[4], session.Token);
                            else
                            {
                                var pixels = format.Encode(frame, x, y, w, h);
                                if (hextile) pixels = Hextile(pixels, w, h, format.Bytes[0] / 8);
                                await SendRectangle(x, y, w, h, hextile ? 5 : 0, pixels);
                                if (x == 0 && y == 0 && w == width && h == height) lastSent = frame;
                            }
                            break;
                        case 4:
                            var key = await Read(7);
                            if (input != null) await input.VncKeyAsync(key, session.Token);
                            break;
                        case 5:
                            var pointer = await Read(5);
                            if (input != null) await input.VncPointerAsync(pointer, width, height, session.Token);
                            break;
                        case 6:
                            var cut = await Read(7);
                            int length = BinaryPrimitives.ReadInt32BigEndian(cut.AsSpan(3));
                            if (length is < 0 or > 1048576) throw new InvalidDataException("Unsupported clipboard message.");
                            var content = await Read(length);
                            if (clipboard)
                            {
                                previousText = Encoding.Latin1.GetString(content);
                                await device.Pasteboard.SetTextAsync(previousText, token: session.Token);
                            }
                            break;
                        default: throw new InvalidDataException($"Unsupported RFB client message {code[0]}.");
                    }
                }
            }

            async Task<byte[]> Read(int length)
            {
                var data = new byte[length];
                await net.ReadExactlyAsync(data, session.Token);
                return data;
            }
            async Task SendRectangle(int x, int y, int w, int h, int encoding, byte[] pixels)
            {
                var header = new byte[16];
                Put16(header, 2, 1); Put16(header, 4, x); Put16(header, 6, y); Put16(header, 8, w); Put16(header, 10, h);
                BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(12), encoding);
                await net.WriteAsync(header, session.Token);
                if (pixels.Length != 0) await net.WriteAsync(pixels, session.Token);
            }
        }, token, sessionId, lowLatency);
    }

    internal static byte[] Hextile(byte[] pixels, int width, int height, int bpp)
    {
        using var encoded = new MemoryStream();
        for (int y = 0; y < height; y += 16)
        for (int x = 0; x < width; x += 16)
        {
            int w = Math.Min(16, width - x), h = Math.Min(16, height - y);
            var color = pixels.AsSpan((y * width + x) * bpp, bpp);
            bool solid = true;
            for (int row = y; row < y + h && solid; row++)
                for (int col = x; col < x + w; col++)
                    if (!pixels.AsSpan((row * width + col) * bpp, bpp).SequenceEqual(color)) { solid = false; break; }
            if (solid) { encoded.WriteByte(2); encoded.Write(color); }
            else
            {
                encoded.WriteByte(1);
                for (int row = y; row < y + h; row++) encoded.Write(pixels, (row * width + x) * bpp, w * bpp);
            }
        }
        return encoded.ToArray();
    }

    private static void Put16(byte[] bytes, int at, int value) => BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(at), checked((ushort)value));

    private static byte[] ChallengeAnswer(byte[] challenge, string password)
    {
        var bytes = Encoding.Latin1.GetBytes(password);
        var key = new byte[8];
        for (int i = 0; i < Math.Min(key.Length, bytes.Length); i++)
            for (int bit = 0; bit < 8; bit++) key[i] |= (byte)(((bytes[i] >> bit) & 1) << (7 - bit));
        using var des = DES.Create();
        try { des.Key = key; return des.EncryptEcb(challenge, PaddingMode.None); }
        catch (CryptographicException ex) { throw new InvalidDataException("This VNC password produces an unsupported DES key.", ex); }
        finally { CryptographicOperations.ZeroMemory(key); CryptographicOperations.ZeroMemory(bytes); }
    }

    private static async Task<Frame> ReadFrameAsync(Stream frames, CancellationToken token)
    {
        if (await Word() != "P6") throw new InvalidDataException("Expected binary RGB frames from ffmpeg.");
        int w = int.Parse(await Word(), CultureInfo.InvariantCulture), h = int.Parse(await Word(), CultureInfo.InvariantCulture);
        if (w is <= 0 or > 65535 || h is <= 0 or > 65535 || (long)w * h > 32 * 1024 * 1024 || await Word() != "255")
            throw new InvalidDataException("Invalid ffmpeg frame geometry.");
        var bytes = new byte[checked(w * h * 3)];
        await frames.ReadExactlyAsync(bytes, token);
        return new Frame(w, h, bytes);

        async Task<string> Word()
        {
            var one = new byte[1];
            var word = new StringBuilder();
            while (word.Length < 16)
            {
                await frames.ReadExactlyAsync(one, token);
                char c = (char)one[0];
                if (!char.IsWhiteSpace(c)) word.Append(c);
                else if (word.Length != 0) return word.ToString();
            }
            throw new InvalidDataException("Invalid PPM header.");
        }
    }
}
