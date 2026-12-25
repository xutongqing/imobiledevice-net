namespace iMobileDevice.Managed.Apps;

using iMobileDevice.Managed.Afc;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.Plist;

/// <summary>
/// Pure managed client for the Installation Proxy (<c>com.apple.mobile.installation_proxy</c>).
/// </summary>
/// <remarks>
/// Every request/response pair is serialized on one service connection. When a request fails, either
/// because the device reports an error or because the stream breaks mid-reply, the client disposes
/// itself before the exception escapes; open a new connection to retry.
/// </remarks>
public sealed class InstallationProxyClient : IAsyncDisposable
{
    public const string ServiceName = "com.apple.mobile.installation_proxy";
    private static readonly string[] SizeAttributes = ["CFBundleIdentifier", "StaticDiskUsage", "DynamicDiskUsage"];

    private readonly Stream stream;
    private readonly AppsWire wire;
    private readonly SemaphoreSlim ioLock = new(1, 1);
    private int closed;

    public InstallationProxyClient(Stream stream)
    {
        this.stream = stream ?? throw new ArgumentNullException(nameof(stream));
        wire = new AppsWire(stream);
    }

    public static async Task<InstallationProxyClient> ConnectAsync(LockdownClient lockdown, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lockdown);
        Stream serviceStream = await lockdown.ConnectToServiceAsync(ServiceName, cancellationToken: cancellationToken).ConfigureAwait(false);
        return new InstallationProxyClient(serviceStream);
    }

    /// <summary>
    /// Lists installed applications, sorted by bundle identifier. Equivalent to <c>apps list</c>.
    /// </summary>
    /// <remarks>
    /// Uses the same <c>Lookup</c> command as <see cref="QueryAsync"/>, because the device decides
    /// whether offloaded applications appear from the <c>ShowPlaceholders</c> option. Disk usage is not
    /// part of the first reply, so sizes are merged from a second <c>Lookup</c> pass.
    /// </remarks>
    /// <param name="type">Application type filter, sent as the <c>ApplicationType</c> option.</param>
    /// <param name="calculateSizes">Run the second lookup that adds <c>StaticDiskUsage</c> and <c>DynamicDiskUsage</c>.</param>
    /// <param name="showPlaceholders">Include placeholder applications that are not installed yet.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>Applications in ordinal bundle identifier order; empty when nothing matches.</returns>
    public Task<IReadOnlyList<AppInfo>> ListAsync(
        AppListType type = AppListType.Any,
        bool calculateSizes = false,
        bool showPlaceholders = false,
        CancellationToken cancellationToken = default)
    {
        var options = new PlistDictionary { ["ApplicationType"] = OptionName(type) };
        if (showPlaceholders)
        {
            options["ShowPlaceholders"] = true;
        }

        return ExchangeAsync(async token =>
        {
            Dictionary<string, PlistDictionary> apps = await LookupAsync(options, token).ConfigureAwait(false);
            if (calculateSizes && apps.Count != 0)
            {
                await MergeSizesAsync(apps, options, token).ConfigureAwait(false);
            }

            return ToResult(apps);
        }, cancellationToken);
    }

    /// <summary>
    /// Looks up one or more installed applications by bundle identifier. Equivalent to <c>apps query</c>.
    /// </summary>
    /// <param name="bundleIdentifiers">Bundle identifiers sent as the <c>BundleIDs</c> option.</param>
    /// <param name="calculateSizes">Run the second lookup that adds <c>StaticDiskUsage</c> and <c>DynamicDiskUsage</c>.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>
    /// Applications that exist on the device, sorted by bundle identifier. An unknown bundle
    /// identifier is simply absent from the result; it is not an error.
    /// </returns>
    public Task<IReadOnlyList<AppInfo>> QueryAsync(
        IEnumerable<string> bundleIdentifiers,
        bool calculateSizes = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bundleIdentifiers);
        var requested = new PlistArray();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string bundleIdentifier in bundleIdentifiers)
        {
            ArgumentException.ThrowIfNullOrEmpty(bundleIdentifier);
            if (seen.Add(bundleIdentifier))
            {
                requested.Add(bundleIdentifier);
            }
        }

        if (requested.Count == 0)
        {
            throw new ArgumentException("At least one bundle identifier is required.", nameof(bundleIdentifiers));
        }

        var options = new PlistDictionary
        {
            ["BundleIDs"] = requested,
            ["ApplicationType"] = OptionName(AppListType.Any),
        };

        return ExchangeAsync(async token =>
        {
            Dictionary<string, PlistDictionary> apps = await LookupAsync(options, token).ConfigureAwait(false);
            if (calculateSizes && apps.Count != 0)
            {
                await MergeSizesAsync(apps, options, token).ConfigureAwait(false);
            }

            return ToResult(apps);
        }, cancellationToken);
    }

    /// <summary>
    /// Browses installed applications via the paged <c>Browse</c> command.
    /// </summary>
    public Task<IReadOnlyList<AppInfo>> BrowseAsync(
        AppListType type = AppListType.Any,
        IEnumerable<string>? returnAttributes = null,
        CancellationToken cancellationToken = default)
    {
        var options = new PlistDictionary { ["ApplicationType"] = OptionName(type) };
        if (returnAttributes is not null)
        {
            var attrs = new PlistArray();
            foreach (string attr in returnAttributes)
            {
                if (!string.IsNullOrWhiteSpace(attr))
                {
                    attrs.Add(attr);
                }
            }

            if (attrs.Count > 0)
            {
                options["ReturnAttributes"] = attrs;
            }
        }

        return ExchangeAsync(async token =>
        {
            await SendAsync(new PlistDictionary
            {
                ["Command"] = "Browse",
                ["ClientOptions"] = options,
            }, token).ConfigureAwait(false);

            var apps = new Dictionary<string, PlistDictionary>(StringComparer.Ordinal);
            while (true)
            {
                PlistDictionary reply = await ReceiveReplyAsync("Browse", token).ConfigureAwait(false);
                if (reply.GetArray("CurrentList") is { } page)
                {
                    foreach (PlistNode node in page)
                    {
                        if (node is PlistDictionary app &&
                            app.GetString("CFBundleIdentifier") is { Length: > 0 } bundleId)
                        {
                            apps[bundleId] = app;
                        }
                    }
                }

                string? status = reply.GetString("Status");
                if (string.Equals(status, "Complete", StringComparison.Ordinal))
                {
                    break;
                }
            }

            return ToResult(apps);
        }, cancellationToken);
    }

    /// <summary>
    /// Installs an application package that has already been staged inside the AFC jail (for example under <c>/PublicStaging</c>).
    /// </summary>
    public Task InstallStagedAsync(
        string remotePackagePath,
        AppInstallOptions? options = null,
        IProgress<AppOperationProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        RunPackageCommandAsync("Install", remotePackagePath, options, progress, cancellationToken);

    /// <summary>
    /// Upgrades an already-installed application using a package staged inside the AFC jail.
    /// </summary>
    public Task UpgradeStagedAsync(
        string remotePackagePath,
        AppInstallOptions? options = null,
        IProgress<AppOperationProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        RunPackageCommandAsync("Upgrade", remotePackagePath, options, progress, cancellationToken);

    /// <summary>
    /// Stages a local <c>.ipa</c> file or unpacked <c>.app</c> directory over AFC into <c>/PublicStaging</c> and installs or upgrades it.
    /// </summary>
    public static async Task InstallAsync(
        LockdownClient lockdown,
        string localPackagePath,
        bool upgrade = false,
        AppInstallOptions? options = null,
        IProgress<AppOperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lockdown);
        ArgumentException.ThrowIfNullOrWhiteSpace(localPackagePath);

        bool isDirectory = Directory.Exists(localPackagePath);
        if (!isDirectory && !File.Exists(localPackagePath))
        {
            throw new FileNotFoundException($"Application package '{localPackagePath}' was not found.", localPackagePath);
        }

        if (!isDirectory) IpaPreflight.CheckFile(localPackagePath);
        string fileName = Path.GetFileName(localPackagePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(fileName))
        {
            fileName = isDirectory ? "app.app" : "app.ipa";
        }

        string stagedName = $"{Guid.NewGuid():N}_{fileName}";
        string stagedPath = $"/PublicStaging/{stagedName}";

        AppInstallOptions? effectiveOptions = options;
        if (isDirectory && string.IsNullOrEmpty(effectiveOptions?.PackageType))
        {
            effectiveOptions = new AppInstallOptions
            {
                PackageType = "Developer",
                ITunesMetadata = options?.ITunesMetadata,
                ApplicationSinf = options?.ApplicationSinf,
                AdditionalOptions = options?.AdditionalOptions,
            };
        }

        await using AfcClient afc = await AfcClient.ConnectAsync(lockdown, cancellationToken).ConfigureAwait(false);
        if (!await afc.ExistsAsync("/PublicStaging", cancellationToken).ConfigureAwait(false))
        {
            await afc.MakeDirectoryAsync("/PublicStaging", cancellationToken).ConfigureAwait(false);
        }

        try
        {
            await afc.PushAsync(localPackagePath, stagedPath, cancellationToken: cancellationToken).ConfigureAwait(false);

            await using InstallationProxyClient instProxy = await ConnectAsync(lockdown, cancellationToken).ConfigureAwait(false);
            if (upgrade)
            {
                await instProxy.UpgradeStagedAsync(stagedPath, effectiveOptions, progress, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await instProxy.InstallStagedAsync(stagedPath, effectiveOptions, progress, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            try
            {
                if (await afc.ExistsAsync(stagedPath, CancellationToken.None).ConfigureAwait(false))
                {
                    await afc.RemovePathAndContentsAsync(stagedPath, CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch
            {
                // Best-effort cleanup of /PublicStaging; installd often moves/removes the staged package itself.
            }
        }
    }

    /// <summary>
    /// Uninstalls an application by bundle identifier. Equivalent to <c>apps uninstall</c>.
    /// </summary>
    public Task UninstallAsync(
        string bundleIdentifier,
        PlistDictionary? clientOptions = null,
        IProgress<AppOperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bundleIdentifier);
        var command = new PlistDictionary
        {
            ["Command"] = "Uninstall",
            ["ApplicationIdentifier"] = bundleIdentifier,
        };
        if (clientOptions is { Count: > 0 })
        {
            command["ClientOptions"] = clientOptions;
        }

        return RunStatusCommandAsync("Uninstall", command, progress, cancellationToken);
    }

    /// <summary>
    /// Archives an application on the device (<c>Archive</c>).
    /// </summary>
    public Task ArchiveAsync(
        string bundleIdentifier,
        bool skipUninstall = false,
        string? archiveType = null,
        IProgress<AppOperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bundleIdentifier);
        var command = new PlistDictionary
        {
            ["Command"] = "Archive",
            ["ApplicationIdentifier"] = bundleIdentifier,
        };

        var opts = new PlistDictionary();
        if (skipUninstall)
        {
            opts["SkipUninstall"] = true;
        }

        if (!string.IsNullOrEmpty(archiveType))
        {
            opts["ArchiveType"] = archiveType;
        }

        if (opts.Count > 0)
        {
            command["ClientOptions"] = opts;
        }

        return RunStatusCommandAsync("Archive", command, progress, cancellationToken);
    }

    /// <summary>
    /// Restores a previously archived application (<c>Restore</c>).
    /// </summary>
    public Task RestoreArchiveAsync(
        string bundleIdentifier,
        string? archiveType = null,
        IProgress<AppOperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bundleIdentifier);
        var command = new PlistDictionary
        {
            ["Command"] = "Restore",
            ["ApplicationIdentifier"] = bundleIdentifier,
        };

        if (!string.IsNullOrEmpty(archiveType))
        {
            command["ClientOptions"] = new PlistDictionary { ["ArchiveType"] = archiveType };
        }

        return RunStatusCommandAsync("Restore", command, progress, cancellationToken);
    }

    /// <summary>
    /// Removes a previously archived application from <c>ApplicationArchives</c> (<c>RemoveArchive</c>).
    /// </summary>
    public Task RemoveArchiveAsync(
        string bundleIdentifier,
        IProgress<AppOperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bundleIdentifier);
        var command = new PlistDictionary
        {
            ["Command"] = "RemoveArchive",
            ["ApplicationIdentifier"] = bundleIdentifier,
        };

        return RunStatusCommandAsync("RemoveArchive", command, progress, cancellationToken);
    }

    /// <summary>
    /// Lists archived applications on the device (<c>LookupArchives</c>).
    /// </summary>
    public Task<IReadOnlyDictionary<string, PlistDictionary>> LookupArchivesAsync(CancellationToken cancellationToken = default) =>
        ExchangeAsync<IReadOnlyDictionary<string, PlistDictionary>>(async token =>
        {
            await SendAsync(new PlistDictionary { ["Command"] = "LookupArchives" }, token).ConfigureAwait(false);
            PlistDictionary reply = await ReceiveReplyAsync("LookupArchives", token).ConfigureAwait(false);
            var archives = new Dictionary<string, PlistDictionary>(StringComparer.Ordinal);
            if (reply.GetDictionary("LookupResult") is { } result)
            {
                foreach ((string bundle, PlistNode info) in result)
                {
                    if (info is PlistDictionary dict)
                    {
                        archives[bundle] = dict;
                    }
                }
            }

            return archives;
        }, cancellationToken);

    /// <summary>
    /// Checks whether the device satisfies the given required device capabilities (<c>CheckCapabilitiesMatch</c>).
    /// </summary>
    public Task<bool> CheckCapabilitiesMatchAsync(IEnumerable<string> capabilities, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(capabilities);
        var capArray = new PlistArray();
        foreach (string cap in capabilities)
        {
            if (!string.IsNullOrWhiteSpace(cap))
            {
                capArray.Add(cap);
            }
        }

        if (capArray.Count == 0)
        {
            throw new ArgumentException("At least one capability name is required.", nameof(capabilities));
        }

        return ExchangeAsync(async token =>
        {
            await SendAsync(new PlistDictionary
            {
                ["Command"] = "CheckCapabilitiesMatch",
                ["Capabilities"] = capArray,
            }, token).ConfigureAwait(false);

            PlistDictionary reply = await ReceiveReplyAsync("CheckCapabilitiesMatch", token).ConfigureAwait(false);
            return reply.GetDictionary("LookupResult")?.GetBoolean("CapabilitiesMatch")
                ?? reply.GetBoolean("LookupResult")
                ?? throw new AppsException("CheckCapabilitiesMatch returned no capability result.");
        }, cancellationToken);
    }

    private Task RunPackageCommandAsync(
        string commandName,
        string remotePackagePath,
        AppInstallOptions? options,
        IProgress<AppOperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(remotePackagePath);
        var command = new PlistDictionary
        {
            ["Command"] = commandName,
            ["PackagePath"] = remotePackagePath,
        };

        if (options?.ToPlistDictionary() is { } opts)
        {
            command["ClientOptions"] = opts;
        }

        return RunStatusCommandAsync(commandName, command, progress, cancellationToken);
    }

    private Task RunStatusCommandAsync(
        string commandName,
        PlistDictionary command,
        IProgress<AppOperationProgress>? progress,
        CancellationToken cancellationToken) =>
        ExchangeAsync<bool>(async token =>
        {
            await SendAsync(command, token).ConfigureAwait(false);
            while (true)
            {
                PlistDictionary reply = await ReceiveReplyAsync(commandName, token).ConfigureAwait(false);
                string status = reply.GetString("Status") ?? string.Empty;
                int? percent = reply.GetInt64("PercentComplete") is long p ? (int)p : null;
                progress?.Report(new AppOperationProgress(status, percent, reply));

                if (string.Equals(status, "Complete", StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }, cancellationToken);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref closed, 1) == 0)
        {
            await stream.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task<Dictionary<string, PlistDictionary>> LookupAsync(PlistDictionary options, CancellationToken token)
    {
        await SendAsync(new PlistDictionary { ["Command"] = "Lookup", ["ClientOptions"] = options }, token).ConfigureAwait(false);
        var apps = new Dictionary<string, PlistDictionary>(StringComparer.Ordinal);
        PlistDictionary? last = null;
        bool sawResult = false;
        while (true)
        {
            PlistDictionary reply = await ReceiveReplyAsync("Lookup", token).ConfigureAwait(false);
            last = reply;
            if (reply.GetDictionary("LookupResult") is { } result)
            {
                sawResult = true;
                foreach ((string bundle, PlistNode info) in result)
                {
                    if (info is PlistDictionary app)
                    {
                        apps[bundle] = app;
                    }
                }
            }

            // A device that streams the result in batches keeps going until it reports Complete;
            // a single reply has either Complete or no Status at all.
            string? status = reply.GetString("Status");
            if (status is null || status == "Complete")
            {
                break;
            }
        }

        if (!sawResult)
        {
            if (last is { Count: 0 })
            {
                throw new IOException("The device ended the Lookup replies before sending a LookupResult.");
            }

            throw new AppsException("The Lookup reply is missing LookupResult.");
        }

        return apps;
    }

    private async Task MergeSizesAsync(Dictionary<string, PlistDictionary> apps, PlistDictionary options, CancellationToken token)
    {
        var sizeOptions = new PlistDictionary();
        foreach ((string key, PlistNode value) in options)
        {
            sizeOptions[key] = value;
        }

        sizeOptions["ReturnAttributes"] = new PlistArray(SizeAttributes.Select(static attribute => (PlistNode)attribute));
        Dictionary<string, PlistDictionary> sizes = await LookupAsync(sizeOptions, token).ConfigureAwait(false);
        foreach ((string bundle, PlistDictionary usage) in sizes)
        {
            // The second lookup can only narrow the first one; an unknown bundle means the
            // application disappeared between the two requests, so it adds nothing.
            if (apps.TryGetValue(bundle, out PlistDictionary? app))
            {
                foreach ((string key, PlistNode value) in usage)
                {
                    app[key] = value;
                }
            }
        }
    }

    private async Task SendAsync(PlistNode value, CancellationToken token) =>
        await wire.SendAsync(value, token).ConfigureAwait(false);

    private async Task<PlistDictionary> ReceiveReplyAsync(string command, CancellationToken token)
    {
        PlistNode node = await wire.ReceiveAsync(token).ConfigureAwait(false);
        if (node is not PlistDictionary reply)
        {
            throw new AppsException($"The device sent a {node.Kind} reply to {command} instead of a dictionary.");
        }

        if (reply.GetString("Error") is { } error)
        {
            var hint = error == "ApplicationVerificationFailed"
                ? " Check the app signature and provisioning profile for this device." : "";
            throw new AppsException($"Installation Proxy {command} failed: {error}.{hint}", error, reply.GetString("ErrorDescription"));
        }

        return reply;
    }

    private async Task<T> ExchangeAsync<T>(Func<CancellationToken, Task<T>> exchange, CancellationToken token)
    {
        await ioLock.WaitAsync(token).ConfigureAwait(false);
        bool started = false;
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref closed) != 0, this);
            token.ThrowIfCancellationRequested();
            started = true;
            return await exchange(token).ConfigureAwait(false);
        }
        catch when (started)
        {
            // A partial frame or a device error makes the next exchange unsafe on this connection.
            await DisposeAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            ioLock.Release();
        }
    }

    private static IReadOnlyList<AppInfo> ToResult(Dictionary<string, PlistDictionary> apps) =>
        apps.OrderBy(static entry => entry.Key, StringComparer.Ordinal)
            .Select(static entry => new AppInfo(entry.Key, entry.Value))
            .ToList();

    private static string OptionName(AppListType type) => type switch
    {
        AppListType.Any => "Any",
        AppListType.User => "User",
        AppListType.System => "System",
        AppListType.Hidden => "Hidden",
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Unknown application type."),
    };
}
