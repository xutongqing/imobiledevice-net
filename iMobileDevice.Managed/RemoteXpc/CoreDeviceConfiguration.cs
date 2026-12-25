namespace iMobileDevice.Managed.RemoteXpc;

using Map = System.Collections.Generic.Dictionary<string, object?>;

public sealed partial class CoreDeviceClient
{
    public IAsyncEnumerable<object?> WatchStandbyAsync(CancellationToken token = default) =>
        StreamAsync("deviceinfo", "streamstandbystate", null, token);
    public Task<object> GetAuthListingIdentifiersAsync(CancellationToken token = default) =>
        InvokeAsync("deviceinfo", "getauthlistingidentifiers", null, token);
    public Task<object> GetMotionCapabilitiesAsync(CancellationToken token = default) =>
        InvokeAsync("deviceinfo", "monitormotion", null, token);
    public IAsyncEnumerable<object?> WatchMotionStateAsync(CancellationToken token = default) =>
        StreamAsync("deviceinfo", "monitormotion", null, token, "streamdevicemotionstate");

    internal static Map MotionOptions(double degrees, TimeSpan interval)
    {
        if (!double.IsFinite(degrees) || degrees < 0) throw new ArgumentOutOfRangeException(nameof(degrees));
        if (interval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(interval));
        // Swift Duration splits its signed attosecond count into a signed high and unsigned low word.
        Int128 span = (Int128)interval.Ticks * 100_000_000_000L;
        return new()
        {
            ["changeThreshold"] = new Map { ["value"] = degrees, ["unit"] = new Map { ["symbol"] = "°",
                ["converter"] = new Map { ["coefficient"] = Math.PI / 180, ["constant"] = 0.0 } } },
            ["updateInterval"] = new object[] { (long)(span >> 64), unchecked((ulong)span) },
        };
    }

    public IAsyncEnumerable<object?> WatchHingeAngleAsync(double degrees = 1, TimeSpan? interval = null, CancellationToken token = default) =>
        StreamAsync("deviceinfo", "monitormotion", MotionOptions(degrees, interval ?? TimeSpan.FromMilliseconds(100)), token, "streamhingeangle");
    public IAsyncEnumerable<object?> WatchSpatialOrientationAsync(double degrees = 1, TimeSpan? interval = null, CancellationToken token = default) =>
        StreamAsync("deviceinfo", "monitormotion", MotionOptions(degrees, interval ?? TimeSpan.FromMilliseconds(100)), token, "streamspatialorientation");

    private static double UnitFloat(double value)
    {
        if (!(value is >= 0 and <= 1)) throw new ArgumentOutOfRangeException(nameof(value));
        return (double)(float)value;
    }

    private async Task<Map> ReadSettingAsync(string action, string key, CancellationToken token)
    {
        var result = await InvokeAsync("configuration", null, null, token, action).ConfigureAwait(false);
        return (result as Map)?.GetValueOrDefault(key) as Map ?? throw new InvalidDataException($"Missing {key}.");
    }

    private async Task<bool> ReadToggleAsync(string action, string key, CancellationToken token) =>
        (await ReadSettingAsync(action, key, token).ConfigureAwait(false)).GetValueOrDefault("enabled") as bool?
            ?? throw new InvalidDataException($"Missing {key} state.");

    private Task WriteToggleAsync(string action, string key, bool value, CancellationToken token) =>
        InvokeAsync("configuration", null, new() { [key] = new Map { ["enabled"] = value } }, token, action);

    public Task SetLiquidGlassOpacityAsync(double opacity, CancellationToken token = default) =>
        InvokeAsync("configuration", null, new() { ["configuration"] = new Map { ["opacity"] = UnitFloat(opacity) } }, token, "setliquidglassconfiguration");

    public Task<Map> GetColorFilterAsync(CancellationToken token = default) => ReadSettingAsync("getcolorfilter", "colorFilter", token);
    internal static Map ColorFilter(bool enabled, string? filterType, double? intensity)
    {
        var value = new Map { ["enabled"] = enabled };
        if (enabled)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(filterType);
            value["filterType"] = new Map { ["name"] = filterType };
            if (intensity.HasValue) value["intensity"] = UnitFloat(intensity.Value);
        }
        return value;
    }
    public Task SetColorFilterAsync(bool enabled, string? filterType = null, double? intensity = null, CancellationToken token = default) =>
        InvokeAsync("configuration", null, new() { ["colorFilter"] = ColorFilter(enabled, filterType, intensity) }, token, "setcolorfilter");

    public async Task<string> GetTextSizeAsync(CancellationToken token = default)
    {
        var text = await ReadSettingAsync("getdevicetextsize", "textSize", token).ConfigureAwait(false);
        return text.GetValueOrDefault("size") is Map { Count: 1 } size ? size.Keys.Single() : throw new InvalidDataException("Malformed text size.");
    }

    public Task SetTextSizeAsync(string size, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(size);
        return InvokeAsync("configuration", null, new() { ["textSize"] = new Map { ["size"] = new Map { [size] = new Map() } } },
            token, "setdevicetextsize");
    }

    public Task<bool> GetReduceMotionAsync(CancellationToken token = default) => ReadToggleAsync("getreducemotion", "reduceMotion", token);
    public Task SetReduceMotionAsync(bool value, CancellationToken token = default) => WriteToggleAsync("setreducemotion", "reduceMotion", value, token);
    public Task SetIncreaseContrastAsync(bool value, CancellationToken token = default) => WriteToggleAsync("setdeviceincreasecontrast", "increaseContrast", value, token);
    public Task<bool> GetShowBordersAsync(CancellationToken token = default) => ReadToggleAsync("getshowborders", "showBorders", token);
    public Task SetShowBordersAsync(bool value, CancellationToken token = default) => WriteToggleAsync("setshowborders", "showBorders", value, token);
    public Task<bool> GetReduceTransparencyAsync(CancellationToken token = default) => ReadToggleAsync("getreducetransparency", "reduceTransparency", token);
    public Task SetReduceTransparencyAsync(bool value, CancellationToken token = default) => WriteToggleAsync("setreducetransparency", "reduceTransparency", value, token);
}
