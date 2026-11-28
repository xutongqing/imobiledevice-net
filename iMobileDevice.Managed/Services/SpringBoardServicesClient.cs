namespace iMobileDevice.Managed.Services;

using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.Plist;

public enum SpringBoardInterfaceOrientation
{
    Unknown = 0,
    Portrait = 1,
    PortraitUpsideDown = 2,
    LandscapeRight = 3,
    LandscapeLeft = 4,
}

/// <summary>
/// Pure managed client for <c>com.apple.springboardservices</c> (app icon PNG, wallpaper, orientation, icon layout).
/// </summary>
public sealed class SpringBoardServicesClient : IAsyncDisposable
{
    public const string ServiceName = "com.apple.springboardservices";

    private readonly Stream stream;
    private readonly PlistServiceWire wire;
    private readonly SemaphoreSlim ioLock = new(1, 1);
    private int closed;

    public SpringBoardServicesClient(Stream stream)
    {
        this.stream = stream ?? throw new ArgumentNullException(nameof(stream));
        wire = new PlistServiceWire(stream, PlistFormat.Xml);
    }

    public static async Task<SpringBoardServicesClient> ConnectAsync(LockdownClient lockdown, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lockdown);
        Stream serviceStream = await lockdown.ConnectToServiceAsync(ServiceName, cancellationToken: cancellationToken).ConfigureAwait(false);
        return new SpringBoardServicesClient(serviceStream);
    }

    public async Task<byte[]> GetIconPngDataAsync(string bundleIdentifier, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bundleIdentifier);
        PlistDictionary reply = await ExchangeAsync(new PlistDictionary
        {
            ["command"] = "getIconPNGData",
            ["bundleId"] = bundleIdentifier,
        }, cancellationToken).ConfigureAwait(false);

        byte[]? data = reply.GetData("pngData");
        if (data == null || data.Length == 0)
        {
            throw new InvalidDataException($"SpringBoard did not return icon PNG data for '{bundleIdentifier}'.");
        }

        return data;
    }

    public async Task<byte[]> GetHomeScreenWallpaperPngDataAsync(CancellationToken cancellationToken = default)
    {
        PlistDictionary reply = await ExchangeAsync(new PlistDictionary
        {
            ["command"] = "getHomeScreenWallpaperPNGData",
        }, cancellationToken).ConfigureAwait(false);

        byte[]? data = reply.GetData("pngData");
        if (data == null || data.Length == 0)
        {
            throw new InvalidDataException("SpringBoard did not return home screen wallpaper PNG data.");
        }

        return data;
    }

    /// <summary>
    /// Retrieves a wallpaper preview image PNG (<c>getWallpaperPreviewImage</c>) for <c>"homescreen"</c> or <c>"lockscreen"</c>.
    /// </summary>
    public async Task<byte[]> GetWallpaperPreviewImageAsync(string wallpaperName = "homescreen", CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(wallpaperName);
        PlistDictionary reply = await ExchangeAsync(new PlistDictionary
        {
            ["command"] = "getWallpaperPreviewImage",
            ["wallpaperName"] = wallpaperName,
        }, cancellationToken).ConfigureAwait(false);

        byte[]? data = reply.GetData("pngData");
        if (data == null || data.Length == 0)
        {
            throw new InvalidDataException($"SpringBoard did not return wallpaper preview PNG data for '{wallpaperName}'.");
        }

        return data;
    }

    /// <summary>
    /// Queries home screen icon grid metrics (<c>getHomeScreenIconMetrics</c>).
    /// </summary>
    public Task<PlistDictionary> GetHomeScreenIconMetricsAsync(CancellationToken cancellationToken = default) =>
        ExchangeAsync(new PlistDictionary
        {
            ["command"] = "getHomeScreenIconMetrics",
        }, cancellationToken);

    public async Task<SpringBoardInterfaceOrientation> GetInterfaceOrientationAsync(CancellationToken cancellationToken = default)
    {
        PlistDictionary reply = await ExchangeAsync(new PlistDictionary
        {
            ["command"] = "getInterfaceOrientation",
        }, cancellationToken).ConfigureAwait(false);

        long? raw = reply.GetInt64("interfaceOrientation");
        return raw.HasValue && Enum.IsDefined(typeof(SpringBoardInterfaceOrientation), (int)raw.Value)
            ? (SpringBoardInterfaceOrientation)(int)raw.Value
            : SpringBoardInterfaceOrientation.Unknown;
    }

    public async Task<PlistArray> GetIconStateAsync(string? formatVersion = "2", CancellationToken cancellationToken = default)
    {
        var req = new PlistDictionary { ["command"] = "getIconState" };
        if (!string.IsNullOrEmpty(formatVersion))
        {
            req["formatVersion"] = formatVersion;
        }

        await ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref closed) != 0, this);
            await wire.SendAsync(req, cancellationToken).ConfigureAwait(false);
            PlistNode reply = await wire.ReceiveAsync(cancellationToken).ConfigureAwait(false);
            if (reply is not PlistArray arr)
            {
                throw new InvalidDataException($"Expected PlistArray from SpringBoard getIconState, received {reply.Kind}.");
            }

            return arr;
        }
        finally
        {
            ioLock.Release();
        }
    }

    /// <summary>
    /// Applies a new SpringBoard icon layout (<c>setIconState</c>).
    /// </summary>
    public async Task SetIconStateAsync(PlistArray newIconState, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(newIconState);
        var req = new PlistDictionary
        {
            ["command"] = "setIconState",
            ["iconState"] = newIconState,
        };

        await ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref closed) != 0, this);
            await wire.SendAsync(req, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ioLock.Release();
        }
    }

    private async Task<PlistDictionary> ExchangeAsync(PlistDictionary request, CancellationToken cancellationToken)
    {
        await ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref closed) != 0, this);
            return await wire.ExchangeDictionaryAsync(request, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ioLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref closed, 1) == 0)
        {
            await stream.DisposeAsync().ConfigureAwait(false);
        }
    }
}
