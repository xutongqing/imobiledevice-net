namespace iMobileDevice.Managed.Recovery;

using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

public sealed record RecoveryModel(string? ProductType, string? HardwareModel, uint BoardId, uint ChipId);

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
        internal static readonly OpenDevice Open = Bind<OpenDevice>("irecv_open_with_ecid");
        internal static readonly CloseDevice Close = Bind<CloseDevice>("irecv_close");
        internal static readonly Mode GetMode = Bind<Mode>("irecv_get_mode");
        internal static readonly LookupModel GetModel = Bind<LookupModel>("irecv_devices_get_device_by_client");
        internal static readonly Command Send = Bind<Command>("irecv_send_command");
        private static T Bind<T>(string name) where T : Delegate =>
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
