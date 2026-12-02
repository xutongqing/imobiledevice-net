namespace iMobileDevice.Tools;

using System.Globalization;
using System.Runtime.CompilerServices;
using iMobileDevice.Managed.Services;

internal static class TrafficCommands
{
    internal static async Task RunAsync(Arguments args, Stream capture, string? version, long utcOffset, CancellationToken token)
    {
        if (args.Command == "btlogger")
        {
            var format = args.Value("--format") ?? "packetlogger";
            if (format is not ("packetlogger" or "pcapng")) throw new ArgumentException("Expected packetlogger or pcapng.");
            await using var outStream = args[0] == "-" ? Console.OpenStandardOutput() : File.Create(args[0]);
            await DeviceTrafficCapture.WriteBluetoothAsync(outStream, DeviceTrafficCapture.WatchBluetoothAsync(capture, token: token),
                format == "pcapng", version ?? "", utcOffset, token);
            return;
        }
        var packets = DeviceTrafficCapture.WatchNetworkAsync(capture, args.Number("--count", -1), args.Value("--process"), args.Value("--interface"), token);
        if (args.Value("--out") is { } file)
        {
            await using var output = File.Create(file);
            await DeviceTrafficCapture.WriteNetworkAsync(output, version ?? "", Display(packets, token), token);
        }
        else await foreach (var _ in Display(packets, token)) { }
    }

    private static async IAsyncEnumerable<DeviceNetworkPacket> Display(IAsyncEnumerable<DeviceNetworkPacket> packets,
        [EnumeratorCancellation] CancellationToken token)
    {
        var interfaces = new Dictionary<byte, string>();
        using var types = typeof(TrafficCommands).Assembly.GetManifestResourceStream("IosInterfaceTypes.txt")!;
        using var reader = new StreamReader(types);
        while (reader.ReadLine() is string line)
        {
            var fields = line.Split(' ', 2);
            interfaces[byte.Parse(fields[0], CultureInfo.InvariantCulture)] = fields[1];
        }
        await foreach (var p in packets.WithCancellation(token))
        {
            var date = DateTimeOffset.FromUnixTimeSeconds(p.Seconds).AddTicks(10L * p.Microseconds).LocalDateTime;
            string family = p.ProtocolFamily switch { 0 => "AF_UNSPEC", 2 => "AF_INET", 30 => "AF_INET6", _ => p.ProtocolFamily.ToString(CultureInfo.InvariantCulture) };
            Console.WriteLine($"{date:yyyy-MM-dd HH:mm:ss.ffffff}: Process {p.Process} ({p.ProcessId}), Interface: {p.Interface}{p.Unit} ({interfaces.GetValueOrDefault(p.InterfaceType) ?? p.InterfaceType.ToString()}), Family: {family}");
            for (int offset = 0; offset < p.Frame.Length; offset += 16)
            {
                int length = Math.Min(16, p.Frame.Length - offset);
                var hex = BitConverter.ToString(p.Frame, offset, length).Replace('-', ' ');
                var printable = string.Concat(p.Frame.Skip(offset).Take(length).Select(b => b is >= 32 and < 127 ? (char)b : '.'));
                Console.WriteLine($"{offset:X8}: {hex,-47}  {printable}");
            }
            Console.WriteLine();
            yield return p;
        }
    }
}
