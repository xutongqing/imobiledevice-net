namespace iMobileDevice.Managed.Tests;

using Xunit;

public sealed class MacHostFactAttribute : FactAttribute
{
    public MacHostFactAttribute()
    {
        if (!OperatingSystem.IsMacOS()) Skip = "Uses Apple host frameworks or the I/O Registry.";
    }
}

public sealed class QuicheFactAttribute : FactAttribute
{
    public QuicheFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("IMOBILEDEVICE_TEST_QUIC") != "1")
            Skip = "Requires libquiche on the native library search path and IMOBILEDEVICE_TEST_QUIC=1.";
    }
}
