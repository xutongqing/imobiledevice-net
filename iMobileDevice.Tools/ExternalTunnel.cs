using System.ComponentModel;
using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.Tunnel;

namespace iMobileDevice.Tools;

/// <summary>Route the negotiated peer's IPv6 address through an OS packet interface for external RSD clients.</summary>
internal static class ExternalTunnel
{
    internal static Task RunAsync(LockdownClient lockdown, bool script, CancellationToken token) =>
        RunAsync(lockdown, (name, p) =>
        {
            if (!script) Console.Error.WriteLine($"Tunnel interface {name}. Use --rsd with the address below.");
            Console.WriteLine($"{p.ServerAddress} {p.ServerRsdPort}");
        }, token);

    internal static async Task RunAsync(LockdownClient lockdown, Action<string, CoreDeviceTunnelParameters> ready, CancellationToken token)
    {
        await using var proxy = await CoreDeviceProxyClient.ConnectAsync(lockdown, token);
        await RunAsync(proxy, ready, token);
    }

    internal static async Task RunAsync(CoreDeviceProxyClient proxy, Action<string, CoreDeviceTunnelParameters> ready, CancellationToken token,
        Action? interruptTransport = null)
    {
        var p = proxy.Parameters;
        if (p.ClientAddress.AddressFamily != AddressFamily.InterNetworkV6 || p.ServerAddress.AddressFamily != AddressFamily.InterNetworkV6
            || p.ServerRsdPort == 0 || p.Mtu is < 1280 or > 65535)
            throw new InvalidDataException("Invalid CoreDevice IPv6 tunnel parameters.");
        using PacketInterface adapter = OperatingSystem.IsWindows() ? new WindowsAdapter() : new UnixAdapter();
        await adapter.ConfigureAsync(p, token);
        ready(adapter.Name, p);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var interrupt = interruptTransport == null ? default : lifetime.Token.Register(interruptTransport);
        Task inbound = Task.Run(FromDevice), outbound = FromHost();
        await Task.WhenAny(inbound, outbound);
        lifetime.Cancel();
        try { await Task.WhenAll(inbound, outbound); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }

        async Task FromDevice()
        {
            while (await proxy.ReadPacketAsync(lifetime.Token) is { } packet)
                await adapter.WriteAsync(packet, lifetime.Token);
        }
        async Task FromHost()
        {
            while (true)
            {
                var packet = await adapter.ReadAsync(lifetime.Token);
                if (packet.Length >= 40 && (packet[0] >> 4) == 6) await proxy.WritePacketAsync(packet, lifetime.Token);
            }
        }
    }

    private abstract class PacketInterface : IDisposable
    {
        public string Name { get; protected set; } = "";
        public abstract Task<byte[]> ReadAsync(CancellationToken token);
        public abstract Task WriteAsync(byte[] packet, CancellationToken token);
        public abstract void Dispose();
        public async Task ConfigureAsync(CoreDeviceTunnelParameters p, CancellationToken token)
        {
            string local = p.ClientAddress.ToString(), peer = p.ServerAddress.ToString(), mtu = p.Mtu.ToString();
            if (OperatingSystem.IsWindows())
            {
                string netsh = Path.Combine(Environment.SystemDirectory, "netsh.exe");
                await Run(netsh, ["interface","ipv6","set","subinterface",Name,"mtu="+mtu,"store=active"], token);
                await Run(netsh, ["interface","ipv6","add","address",Name,local+"/128","store=active"], token);
                await Run(netsh, ["interface","ipv6","add","route",peer+"/128",Name,"store=active"], token);
            }
            else if (OperatingSystem.IsMacOS())
            {
                await Run("/sbin/ifconfig", [Name,"inet6",local,"prefixlen","128","mtu",mtu,"up"], token);
                await Run("/sbin/route", ["-n","add","-inet6","-host",peer,"-interface",Name], token);
            }
            else
            {
                await Run("ip", ["link","set","dev",Name,"mtu",mtu,"up"], token);
                await Run("ip", ["-6","address","add",local+"/128","dev",Name,"nodad"], token);
                await Run("ip", ["-6","route","add",peer+"/128","dev",Name,"src",local], token);
            }
        }
        private static async Task Run(string file, string[] arguments, CancellationToken token)
        {
            var start = new ProcessStartInfo(file) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
            foreach (string value in arguments) start.ArgumentList.Add(value);
            using var process = Process.Start(start) ?? throw new IOException($"Cannot run {file}.");
            using var cancel = token.Register(() => { try { process.Kill(); } catch (InvalidOperationException) { } });
            var error = process.StandardError.ReadToEndAsync(token);
            var output = process.StandardOutput.ReadToEndAsync(token);
            await Task.WhenAll(error, output, process.WaitForExitAsync(token));
            if (process.ExitCode != 0) throw new IOException($"{file}: {error.Result} {output.Result}".Trim());
        }
    }

    private sealed class UnixAdapter : PacketInterface
    {
        private readonly bool darwin = OperatingSystem.IsMacOS();
        private readonly int fd;
        private readonly byte[] readBuffer = new byte[65580];
        public UnixAdapter()
        {
            if (!darwin && !OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("A Linux TUN or a macOS utun interface is required.");
            fd = darwin ? socket(32, 2, 2) : open("/dev/net/tun", 2 | 0x800 | 0x80000);
            Check(fd);
            try
            {
                if (darwin)
                {
                    var info = new byte[100];
                    Encoding.ASCII.GetBytes("com.apple.net.utun_control").CopyTo(info, 4);
                    Check(AppleArm64 ? MacIoctl(fd, 0xc0644e03, 0, 0, 0, 0, 0, 0, info) : ioctl(fd, 0xc0644e03, info)); // CTLIOCGINFO
                    byte[] address = new byte[32];
                    address[0] = 32; address[1] = 32; address[2] = 2;
                    Array.Copy(info, 0, address, 4, 4); // sockaddr_ctl.sc_id, unit 0 asks the kernel to allocate utunN.
                    Check(connect(fd, address, address.Length));
                    var name = new byte[64];
                    uint length = (uint)name.Length;
                    Check(getsockopt(fd, 2, 2, name, ref length)); // SYSPROTO_CONTROL / UTUN_OPT_IFNAME
                    Name = Encoding.ASCII.GetString(name, 0, (int)length).TrimEnd('\0');
                    Check(SetFlag(4, 4)); // F_SETFL, O_NONBLOCK
                    Check(SetFlag(2, 1)); // FD_CLOEXEC
                }
                else
                {
                    byte[] ifreq = new byte[40];
                    Encoding.ASCII.GetBytes("imobile%d").CopyTo(ifreq, 0);
                    BitConverter.GetBytes((short)0x1001).CopyTo(ifreq, 16); // IFF_NO_PI | IFF_TUN
                    Check(ioctl(fd, 0x400454ca, ifreq));
                    Name = Encoding.ASCII.GetString(ifreq, 0, 16).TrimEnd('\0');
                }
            }
            catch { Dispose(); throw; }
        }

        public override async Task<byte[]> ReadAsync(CancellationToken token)
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int length = (int)read(fd, readBuffer, (nuint)readBuffer.Length);
                if (length > 0)
                {
                    int prefix = darwin ? 4 : 0;
                    if (length > prefix) return readBuffer.AsSpan(prefix, length - prefix).ToArray();
                    continue;
                }
                if (length == 0) throw new EndOfStreamException("Tunnel interface closed.");
                if (!WouldBlock()) throw new Win32Exception(Marshal.GetLastPInvokeError());
                await Task.Delay(5, token);
            }
        }

        public override async Task WriteAsync(byte[] packet, CancellationToken token)
        {
            // utun requires an AF_INET6 network-order prefix on every packet.
            byte[] frame = darwin ? [0, 0, 0, 30, ..packet] : packet;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int count = (int)write(fd, frame, (nuint)frame.Length);
                if (count == frame.Length) return;
                if (count >= 0) throw new IOException("Short tunnel packet write.");
                if (!WouldBlock()) throw new Win32Exception(Marshal.GetLastPInvokeError());
                await Task.Delay(5, token);
            }
        }
        // Darwin arm64 passes variadic arguments on the stack. The six unused registers
        // place the third C argument in the first stack slot for ioctl and fcntl.
        private static bool AppleArm64 => RuntimeInformation.ProcessArchitecture == Architecture.Arm64 && OperatingSystem.IsMacOS();
        private int SetFlag(int command, int value) => AppleArm64
            ? MacFcntl(fd, command, 0, 0, 0, 0, 0, 0, value) : fcntl(fd, command, value);
        [DllImport("libc", EntryPoint = "ioctl", SetLastError = true)]
        private static extern int MacIoctl(int fd, nuint request, nint x2, nint x3, nint x4, nint x5, nint x6, nint x7, [In, Out] byte[] data);
        [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
        private static extern int MacFcntl(int fd, int cmd, nint x2, nint x3, nint x4, nint x5, nint x6, nint x7, nint value);
        private static bool WouldBlock() => Marshal.GetLastPInvokeError() is 4 or 11 or 35;
        private static void Check(int result) { if (result < 0) throw new Win32Exception(Marshal.GetLastPInvokeError()); }
        public override void Dispose() => close(fd);
        [DllImport("libc", SetLastError = true)] private static extern int socket(int domain, int type, int protocol);
        [DllImport("libc", SetLastError = true)] private static extern int open(string path, int flags);
        [DllImport("libc", SetLastError = true)] private static extern int ioctl(int fd, nuint request, [In, Out] byte[] data);
        [DllImport("libc", SetLastError = true)] private static extern int connect(int fd, byte[] addr, int length);
        [DllImport("libc", SetLastError = true)] private static extern int getsockopt(int fd, int level, int option, [Out] byte[] data, ref uint length);
        [DllImport("libc", SetLastError = true)] private static extern int fcntl(int fd, int command, int value);
        [DllImport("libc", SetLastError = true)] private static extern nint read(int fd, [Out] byte[] data, nuint length);
        [DllImport("libc", SetLastError = true)] private static extern nint write(int fd, byte[] data, nuint length);
        [DllImport("libc")] private static extern int close(int fd);
    }

    private sealed class WindowsAdapter : PacketInterface
    {
        private readonly IntPtr adapter, session;
        public WindowsAdapter()
        {
            Name = "imobile-" + Guid.NewGuid().ToString("N")[..8];
            adapter = WintunCreateAdapter(Name, "iMobileDevice", IntPtr.Zero);
            if (adapter == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastPInvokeError());
            session = WintunStartSession(adapter, 4 * 1024 * 1024);
            if (session == IntPtr.Zero)
            {
                int error = Marshal.GetLastPInvokeError();
                WintunCloseAdapter(adapter);
                throw new Win32Exception(error);
            }
        }

        public override async Task<byte[]> ReadAsync(CancellationToken token)
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                IntPtr buffer = WintunReceivePacket(session, out uint size);
                if (buffer != IntPtr.Zero)
                {
                    try { byte[] packet = new byte[size]; Marshal.Copy(buffer, packet, 0, packet.Length); return packet; }
                    finally { WintunReleaseReceivePacket(session, buffer); }
                }
                int error = Marshal.GetLastPInvokeError();
                if (error != 259) throw new Win32Exception(error); // ERROR_NO_MORE_ITEMS
                await Task.Delay(5, token);
            }
        }

        public override async Task WriteAsync(byte[] packet, CancellationToken token)
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                IntPtr buffer = WintunAllocateSendPacket(session, (uint)packet.Length);
                if (buffer != IntPtr.Zero)
                {
                    Marshal.Copy(packet, 0, buffer, packet.Length);
                    WintunSendPacket(session, buffer);
                    return;
                }
                int error = Marshal.GetLastPInvokeError();
                if (error != 111) throw new Win32Exception(error); // ERROR_BUFFER_OVERFLOW
                await Task.Delay(5, token);
            }
        }
        public override void Dispose() { WintunEndSession(session); WintunCloseAdapter(adapter); }
        [DllImport("wintun", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern IntPtr WintunCreateAdapter(string name, string type, IntPtr guid);
        [DllImport("wintun")] private static extern void WintunCloseAdapter(IntPtr adapter);
        [DllImport("wintun", SetLastError = true)] private static extern IntPtr WintunStartSession(IntPtr adapter, uint capacity);
        [DllImport("wintun")] private static extern void WintunEndSession(IntPtr session);
        [DllImport("wintun", SetLastError = true)] private static extern IntPtr WintunReceivePacket(IntPtr session, out uint size);
        [DllImport("wintun")] private static extern void WintunReleaseReceivePacket(IntPtr session, IntPtr packet);
        [DllImport("wintun", SetLastError = true)] private static extern IntPtr WintunAllocateSendPacket(IntPtr session, uint size);
        [DllImport("wintun")] private static extern void WintunSendPacket(IntPtr session, IntPtr packet);
    }
}
