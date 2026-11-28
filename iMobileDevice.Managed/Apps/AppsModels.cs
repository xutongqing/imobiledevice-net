namespace iMobileDevice.Managed.Apps;

using iMobileDevice.Managed.Plist;

/// <summary>
/// Value of the Installation Proxy <c>ApplicationType</c> option, matching <c>apps list --type</c>.
/// </summary>
public enum AppListType
{
    Any,
    User,
    System,
    Hidden,
}

/// <summary>
/// Which directory tree House Arrest vends for an application.
/// </summary>
public enum AppContainerScope
{
    /// <summary>Only the application's <c>Documents</c> directory (<c>VendDocuments</c>).</summary>
    Documents,

    /// <summary>The whole application container (<c>VendContainer</c>).</summary>
    Container,
}

/// <summary>
/// One application as reported by the Installation Proxy.
/// </summary>
/// <param name="BundleIdentifier">Value of <c>CFBundleIdentifier</c>.</param>
/// <param name="Properties">Raw per-application metadata returned by the device.</param>
public sealed record AppInfo(string BundleIdentifier, PlistDictionary Properties)
{
    public string? ApplicationType => Properties.GetString("ApplicationType");
    public string? DisplayName => Properties.GetString("CFBundleDisplayName");
    public string? Version => Properties.GetString("CFBundleShortVersionString");

    /// <summary>Static disk usage in bytes, present only when sizes were requested.</summary>
    public long? StaticDiskUsage => Properties.GetInt64("StaticDiskUsage");

    /// <summary>Dynamic disk usage in bytes, present only when sizes were requested.</summary>
    public long? DynamicDiskUsage => Properties.GetInt64("DynamicDiskUsage");

    public bool IsPlaceholder => Properties.GetBoolean("IsPlaceholder") ?? false;
}

/// <summary>
/// Progress update emitted during Installation Proxy <c>Install</c>, <c>Upgrade</c>, <c>Uninstall</c>,
/// <c>Archive</c>, <c>Restore</c>, and <c>RemoveArchive</c> operations.
/// </summary>
public sealed record AppOperationProgress(
    string Status,
    int? PercentComplete,
    PlistDictionary RawReply);

/// <summary>
/// Options sent in <c>ClientOptions</c> for <c>Install</c> and <c>Upgrade</c> commands.
/// </summary>
public sealed class AppInstallOptions
{
    /// <summary>
    /// Optional <c>PackageType</c> value (for example <c>"Developer"</c> when installing an unpacked <c>.app</c> bundle directory).
    /// </summary>
    public string? PackageType { get; set; }

    /// <summary>Optional <c>iTunesMetadata</c> blob.</summary>
    public byte[]? ITunesMetadata { get; set; }

    /// <summary>Optional <c>ApplicationSINF</c> blob.</summary>
    public byte[]? ApplicationSinf { get; set; }

    /// <summary>Optional additional key/value pairs merged into <c>ClientOptions</c>.</summary>
    public PlistDictionary? AdditionalOptions { get; set; }

    internal PlistDictionary? ToPlistDictionary()
    {
        bool hasAny = !string.IsNullOrEmpty(PackageType)
            || ITunesMetadata is { Length: > 0 }
            || ApplicationSinf is { Length: > 0 }
            || AdditionalOptions is { Count: > 0 };

        if (!hasAny)
        {
            return null;
        }

        var dict = new PlistDictionary();
        if (AdditionalOptions is not null)
        {
            foreach ((string key, PlistNode value) in AdditionalOptions)
            {
                dict[key] = value;
            }
        }

        if (!string.IsNullOrEmpty(PackageType))
        {
            dict["PackageType"] = PackageType;
        }

        if (ITunesMetadata is { Length: > 0 })
        {
            dict["iTunesMetadata"] = ITunesMetadata;
        }

        if (ApplicationSinf is { Length: > 0 })
        {
            dict["ApplicationSINF"] = ApplicationSinf;
        }

        return dict;
    }
}

/// <summary>
/// The device answered an application request with <c>Error</c>. The service stream is left unusable,
/// so the client that produced this exception is disposed.
/// </summary>
public class AppsException : Exception
{
    public AppsException(string message, string? deviceError = null, string? deviceErrorDescription = null)
        : base(message)
    {
        DeviceError = deviceError;
        DeviceErrorDescription = deviceErrorDescription;
    }

    public string? DeviceError { get; }
    public string? DeviceErrorDescription { get; }
}

/// <summary>
/// The device refused to open an application container because no application with that bundle
/// identifier is installed (<c>ApplicationLookupFailed</c>).
/// </summary>
public sealed class AppNotInstalledException : AppsException
{
    public AppNotInstalledException(string message, string? deviceError = null)
        : base(message, deviceError)
    {
    }
}
