namespace iMobileDevice.Tools;

using System.Net;
using System.Runtime.InteropServices;

internal static class QuicNative
{
    private const string Module = "quiche";

    static QuicNative()
    {
        NativeLibrary.SetDllImportResolver(typeof(QuicNative).Assembly, (name, assembly, paths) =>
        {
            if (name == Module && OperatingSystem.IsMacOS())
                foreach (string prefix in new[] { "/opt/homebrew", "/usr/local" })
                    if (NativeLibrary.TryLoad(prefix + "/opt/cloudflare-quiche/lib/libquiche.dylib", out var library)) return library;
            return 0;
        });
    }

    internal sealed class Address : IDisposable
    {
        internal nint Value { get; }
        internal int Length { get; }
        internal Address(EndPoint endPoint)
        {
            var socket = endPoint.Serialize();
            Length = socket.Size;
            Value = Marshal.AllocHGlobal(Length);
            for (int i = 0; i < Length; i++) Marshal.WriteByte(Value, i, socket[i]);
        }
        public void Dispose() => Marshal.FreeHGlobal(Value);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ReceiveInfo
    {
        internal nint From;
        internal int FromSize;
        internal nint To;
        internal int ToSize;
    }

    [DllImport(Module, CallingConvention = CallingConvention.Cdecl)]
    internal static extern nint quiche_config_new(uint version);
    [DllImport(Module, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void quiche_config_free(nint config);
    [DllImport(Module, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int quiche_config_load_cert_chain_from_pem_file(nint config, [MarshalAs(UnmanagedType.LPUTF8Str)] string path);
    [DllImport(Module, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int quiche_config_load_priv_key_from_pem_file(nint config, [MarshalAs(UnmanagedType.LPUTF8Str)] string path);
    [DllImport(Module, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int quiche_config_set_application_protos(nint config, byte[] value, nuint length);
    [DllImport(Module, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void quiche_config_verify_peer(nint config, byte enabled);
    [DllImport(Module, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void quiche_config_set_max_idle_timeout(nint config, ulong value);
    [DllImport(Module, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void quiche_config_set_max_recv_udp_payload_size(nint config, nuint value);
    [DllImport(Module, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void quiche_config_set_max_send_udp_payload_size(nint config, nuint value);
    [DllImport(Module, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void quiche_config_set_initial_max_data(nint config, ulong value);
    [DllImport(Module, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void quiche_config_set_initial_max_stream_data_bidi_local(nint config, ulong value);
    [DllImport(Module, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void quiche_config_set_initial_max_stream_data_bidi_remote(nint config, ulong value);
    [DllImport(Module, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void quiche_config_set_initial_max_streams_bidi(nint config, ulong value);
    [DllImport(Module, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void quiche_config_enable_dgram(nint config, byte enabled, nuint receive, nuint send);
    [DllImport(Module, CallingConvention = CallingConvention.Cdecl)]
    internal static extern nint quiche_connect(nint name, byte[] id, nuint length, nint local, int localSize, nint peer, int peerSize, nint config);
    [DllImport(Module, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void quiche_conn_free(nint connection);
    [DllImport(Module, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void quiche_conn_peer_cert(nint connection, out nint data, out nuint length);
    [DllImport(Module, CallingConvention = CallingConvention.Cdecl)]
    internal static extern byte quiche_conn_is_closed(nint connection);
    [DllImport(Module, CallingConvention = CallingConvention.Cdecl)]
    internal static extern byte quiche_conn_is_established(nint connection);
    [DllImport(Module, CallingConvention = CallingConvention.Cdecl)]
    internal static extern byte quiche_conn_stream_readable(nint connection, ulong id);
    [DllImport(Module, CallingConvention = CallingConvention.Cdecl)]
    internal static extern nint quiche_conn_stream_recv(nint connection, ulong id, [Out] byte[] data, nuint length, out byte fin, out ulong error);
    [DllImport(Module, CallingConvention = CallingConvention.Cdecl)]
    internal static extern nint quiche_conn_stream_send(nint connection, ulong id, byte[] data, nuint length, byte fin, out ulong error);
    [DllImport(Module, CallingConvention = CallingConvention.Cdecl)]
    internal static extern nint quiche_conn_recv(nint connection, byte[] data, nuint length, ref ReceiveInfo source);
    [DllImport(Module, CallingConvention = CallingConvention.Cdecl)]
    internal static extern nint quiche_conn_send(nint connection, [Out] byte[] data, nuint length, nint info);
    [DllImport(Module, CallingConvention = CallingConvention.Cdecl)]
    internal static extern nint quiche_conn_dgram_recv(nint connection, [Out] byte[] data, nuint length);
    [DllImport(Module, CallingConvention = CallingConvention.Cdecl)]
    internal static extern nint quiche_conn_dgram_send(nint connection, byte[] data, nuint length);
    [DllImport(Module, CallingConvention = CallingConvention.Cdecl)]
    internal static extern nint quiche_conn_send_ack_eliciting(nint connection);
    [DllImport(Module, CallingConvention = CallingConvention.Cdecl)]
    internal static extern ulong quiche_conn_timeout_as_millis(nint connection);
    [DllImport(Module, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void quiche_conn_on_timeout(nint connection);
}
