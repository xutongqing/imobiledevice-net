namespace iMobileDevice.Managed.Recovery;

using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Text;

public sealed record RecoveryModel(string? ProductType, string? HardwareModel, uint BoardId, uint ChipId);

public sealed record RecoveryIdentity(ulong Ecid, uint ChipId, uint BoardId, uint BootFlags, byte[] ApNonce, byte[] SepNonce);

/// <summary>Recovery-mode controls provided by the host's libirecovery USB backend.</summary>
public sealed class RecoveryDevice : SafeHandleZeroOrMinusOneIsInvalid
{
    private RecoveryDevice(IntPtr client) : base(true) => SetHandle(client);

    private static class Usb
    {
        private static readonly IntPtr Module = Load();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int OpenDevice(out IntPtr device, ulong ecid);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int CloseDevice(IntPtr device);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int Mode(RecoveryDevice device, out int mode);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int LookupModel(RecoveryDevice device, out IntPtr model);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Ansi)] internal delegate int Command(RecoveryDevice device, string command);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int SendFile(RecoveryDevice device, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint options);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int ReturnCode(RecoveryDevice device, out uint code);
        internal static readonly OpenDevice Open = Bind<OpenDevice>("irecv_open_with_ecid");
        internal static readonly CloseDevice Close = Bind<CloseDevice>("irecv_close");
        internal static readonly Mode GetMode = Bind<Mode>("irecv_get_mode");
        internal static readonly LookupModel GetModel = Bind<LookupModel>("irecv_devices_get_device_by_client");
        internal static readonly Command Send = Bind<Command>("irecv_send_command");
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate IntPtr Info(RecoveryDevice device);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int Receive(RecoveryDevice device);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int Event(IntPtr device, IntPtr data);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int Subscribe(RecoveryDevice device, int kind, Event callback, IntPtr data);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int Unsubscribe(RecoveryDevice device, int kind);
        internal static T Bind<T>(string name) where T : Delegate =>
            Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(Module, name));
        private static IntPtr Load()
        {
            string[] names = OperatingSystem.IsWindows() ? ["libirecovery-1.0.dll", "libirecovery-1.0-3.dll", "irecovery.dll"] :
                OperatingSystem.IsMacOS() ? ["libirecovery-1.0.dylib", "/opt/homebrew/lib/libirecovery-1.0.dylib", "/usr/local/lib/libirecovery-1.0.dylib", "libirecovery.dylib"] :
                ["libirecovery-1.0.so.3", "libirecovery-1.0.so.5", "libirecovery-1.0.so", "libirecovery.so"];
            foreach (var name in names) if (NativeLibrary.TryLoad(name, out var module)) return module;
            throw new DllNotFoundException("Recovery USB requires the host libirecovery library.");
        }
    }

    public static async Task<RecoveryDevice> WaitAsync(ulong ecid = 0, CancellationToken token = default)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (TryOpen(ecid) is { } device) return device;
            await Task.Delay(500, token).ConfigureAwait(false);
        }
    }
    public static RecoveryDevice? TryOpen(ulong ecid = 0)
    {
        int result;
        IntPtr client;
        try { result = Usb.Open(out client, ecid); }
        catch (TypeInitializationException e) when (e.InnerException is DllNotFoundException or EntryPointNotFoundException)
        { throw new IOException("Could not load the host libirecovery USB backend.", e.InnerException); }
        if (result == 0 && client != IntPtr.Zero) return new(client);
        if (result is -1 or -3) return null;
        throw new IOException($"Opening Recovery USB failed ({result}).");
    }

    public int UsbMode { get { Check(Usb.GetMode(this, out var mode), "read USB mode"); return mode; } }
    public bool IsRecoveryMode => UsbMode is >= 0x1280 and <= 0x1283;
    public bool IsDfuMode => UsbMode is 0x1222 or 0x1227 or 0x1881 or 0xf014;

    /// <summary>Looks up the USB device in the host libirecovery model database.</summary>
    public RecoveryModel ReadModel()
    {
        Check(Usb.GetModel(this, out var model), "identify device model");
        if (model == IntPtr.Zero) throw new InvalidDataException("Recovery USB returned no model.");
        // The libirecovery device database owns the returned strings and struct.
        return new(Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(model)), Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(model, IntPtr.Size)),
            unchecked((uint)Marshal.ReadInt32(model, 2 * IntPtr.Size)), unchecked((uint)Marshal.ReadInt32(model, 2 * IntPtr.Size + 4)));
    }

    // ABI prefix of struct irecv_device_info. Native pointers are borrowed until irecv_close.
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeIdentity
    {
        public uint Chip, Revision, Mode, Epoch, Board;
        public ulong Ecid;
        public uint BootFlags;
        public IntPtr Serial, Imei, Bootloader, Description, ApNonce;
        public uint ApLength;
        public IntPtr SepNonce;
        public uint SepLength;
    }

    public RecoveryIdentity ReadIdentity()
    {
        bool added = false;
        try
        {
            DangerousAddRef(ref added);
            var ptr = Usb.Bind<Usb.Info>("irecv_get_device_info")(this);
            if (ptr == IntPtr.Zero) throw new InvalidDataException("No recovery identity.");
            var info = Marshal.PtrToStructure<NativeIdentity>(ptr);
            static byte[] Copy(IntPtr address, uint count)
            {
                if (count == 0) return [];
                if (address == IntPtr.Zero || count > 256) throw new InvalidDataException("Invalid recovery nonce.");
                byte[] value = new byte[count];
                Marshal.Copy(address, value, 0, value.Length);
                return value;
            }
            return new(info.Ecid, info.Chip, info.Board, info.BootFlags, Copy(info.ApNonce, info.ApLength), Copy(info.SepNonce, info.SepLength));
        }
        finally { if (added) DangerousRelease(); }
    }

    /// <summary>Transfer a device-compatible firmware file using the host libirecovery implementation.</summary>
    public void SendFirmwareFile(string path, ulong expectedEcid, bool notifyDfuFinish = true)
    {
        ArgumentOutOfRangeException.ThrowIfZero(expectedEcid);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var file = new FileInfo(path);
        if (!file.Exists || file.Length == 0) throw new InvalidDataException("Missing or empty firmware file.");
        if (ReadIdentity().Ecid != expectedEcid) throw new IOException("Firmware transfer target changed.");
        bool dfu = IsDfuMode;
        if (!dfu && !IsRecoveryMode) throw new IOException("Expected a Recovery or DFU device.");
        Check(Usb.Bind<Usb.SendFile>("irecv_send_file")(this, file.FullName, dfu && notifyDfuFinish ? 1u : 0u), "transfer firmware");
    }

    public uint GetReturnCode()
    {
        Check(Usb.Bind<Usb.ReturnCode>("irecv_getret")(this, out uint value), "get return code");
        return value;
    }

    /// <summary>Reacquire a device after a mode change. The original USB handle is released.</summary>
    public async Task<RecoveryDevice> ReconnectAsync(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        ulong ecid = ReadIdentity().Ecid;
        if (ecid == 0) throw new InvalidDataException("Cannot reconnect without a target ECID.");
        Dispose();
        return await WaitAsync(ecid, token).ConfigureAwait(false);
    }

    internal static void ValidateCommand(string command)
    {
        if (string.IsNullOrWhiteSpace(command) || command.Length > 255 || command.Any(c => c < ' ' || c > '~'))
            throw new ArgumentException("Expected one printable iBoot command of at most 255 bytes.");
    }

    /// <summary>Sends a single command to the recovery console and captures its UTF-8 output.</summary>
    public string ExecuteCommand(string command)
    {
        ValidateCommand(command);
        if (!IsRecoveryMode) throw new InvalidOperationException("iBoot only accepts commands in Recovery mode.");
        lock (this)
        {
            var subscribe = Usb.Bind<Usb.Subscribe>("irecv_event_subscribe");
            var unsubscribe = Usb.Bind<Usb.Unsubscribe>("irecv_event_unsubscribe");
            var receive = Usb.Bind<Usb.Receive>("irecv_receive");
            using var output = new MemoryStream();
            bool truncated = false;
            Usb.Event callback = (_, message) =>
            {
                if (message == IntPtr.Zero) return 1;
                int size = Marshal.ReadInt32(message);
                var data = Marshal.ReadIntPtr(message, IntPtr.Size);
                if (size <= 0 || data == IntPtr.Zero) return 0;
                if (size > 4 * 1024 * 1024 - output.Length) { truncated = true; return 1; }
                byte[] bytes = new byte[size];
                Marshal.Copy(data, bytes, 0, size);
                output.Write(bytes);
                return 0;
            };
            Check(subscribe(this, 1, callback, IntPtr.Zero), "subscribe to iBoot");
            try
            {
                Check(Usb.Send(this, command), "send iBoot command");
                Check(receive(this), "read iBoot reply");
            }
            finally { unsubscribe(this, 1); GC.KeepAlive(callback); }
            if (truncated) throw new InvalidDataException("iBoot output exceeded 4 MiB.");
            return Encoding.UTF8.GetString(output.ToArray()).TrimEnd('\0');
        }
    }

    public void Reboot(bool enableAutoBoot = false)
    {
        if (!IsRecoveryMode) throw new IOException("The device is not in Recovery mode.");
        if (enableAutoBoot)
        {
            Check(Usb.Send(this, "setenv auto-boot true"), "set auto-boot");
            Check(Usb.Send(this, "saveenv"), "save auto-boot");
        }
        int result = Usb.Send(this, "reboot");
        // A reboot can disconnect USB before the final acknowledgement.
        if (result is not (-1 or -10)) Check(result, "reboot");
    }
    private static void Check(int result, string operation)
    {
        if (result != 0) throw new IOException($"Recovery USB could not {operation} ({result}).");
    }
    protected override bool ReleaseHandle() => Usb.Close(handle) == 0;
}
