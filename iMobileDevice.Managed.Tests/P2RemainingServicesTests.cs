namespace iMobileDevice.Managed.Tests;

using System.Buffers.Binary;
using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using iMobileDevice.Managed.Apps;
using iMobileDevice.Managed.Lockdown;
using iMobileDevice.Managed.Plist;
using iMobileDevice.Managed.Services;
using iMobileDevice.Managed.Usbmuxd;
using Xunit;
using Xunit.Abstractions;

public class P2RemainingServicesTests
{
    private readonly ITestOutputHelper output;

    public P2RemainingServicesTests(ITestOutputHelper output)
    {
        this.output = output;
    }

    [Fact]
    public async Task OsTraceGetsPidListAndFiltersByName()
    {
        byte[] reply = FrameOsTracePlist(1, new PlistDictionary
        {
            ["Status"] = "RequestSuccessful",
            ["Payload"] = new PlistDictionary
            {
                ["42"] = new PlistDictionary { ["ProcessName"] = "SpringBoard" },
                ["7"] = new PlistDictionary { ["ProcessName"] = "launchd" },
                ["105"] = new PlistDictionary { ["ProcessName"] = "backboardd" },
            },
        });

        using var stream = new ScriptedStream(reply);
        await using var client = new OsTraceClient(stream);

        IReadOnlyList<OsTraceProcessInfo> procs = await client.GetPidListAsync();
        Assert.Equal([7, 42, 105], procs.Select(p => p.Pid));
        Assert.Equal("SpringBoard", procs[1].ProcessName);

        PlistDictionary sent = ReadSingleBinaryPlistFrame(stream.WrittenBytes);
        Assert.Equal("PidList", sent.GetString("Request"));

        // Verify FindProcessesAsync filters case-insensitively
        using var stream2 = new ScriptedStream(reply);
        await using var client2 = new OsTraceClient(stream2);
        IReadOnlyList<OsTraceProcessInfo> filtered = await client2.FindProcessesAsync("board");
        Assert.Equal(["SpringBoard", "backboardd"], filtered.Select(p => p.ProcessName));
    }

    [Fact]
    public async Task OsTraceWatchesStructuredUnifiedSyslogPackets()
    {
        Guid procUuid = Guid.Parse("11223344-5566-7788-99aa-bbccddeeff00");
        Guid imgUuid = Guid.Parse("aabbccdd-eeff-0011-2233-445566778899");
        DateTimeOffset expectedTime = DateTimeOffset.UnixEpoch.AddSeconds(1_700_000_123).AddTicks(456_789 * 10L);

        byte[] status = PlistSerializer.WriteBinary(new PlistDictionary { ["Status"] = "RequestSuccessful", ["Padding"] = new byte[512] });
        byte[] ack = [2, 0, 0, 0, (byte)status.Length, (byte)(status.Length >> 8), .. status];
        byte[] packet1 = BuildOsTracePacket(
            pid: 512,
            procUuid: procUuid,
            imageUuid: imgUuid,
            timeSec: 1_700_000_123,
            timeUsec: 456_789,
            level: OsTraceLogLevel.Error,
            threadId: 99,
            procPath: "/System/Library/CoreServices/SpringBoard.app/SpringBoard",
            imagePath: "/System/Library/Frameworks/UIKit.framework/UIKit",
            message: "Layout failed cleanly",
            subsystem: "com.apple.UIKit",
            category: "Layout");
        byte[] frame1 = FrameOsTraceRaw(2, packet1);

        using var stream = new ScriptedStream([.. ack, .. frame1]);
        await using var client = new OsTraceClient(stream);

        var entries = new List<OsTraceLogEntry>();
        await foreach (OsTraceLogEntry entry in client.WatchSyslogAsync(new OsTraceStreamOptions { Pid = 512 }))
        {
            entries.Add(entry);
        }

        OsTraceLogEntry log = Assert.Single(entries);
        Assert.Equal(512u, log.Pid);
        Assert.Equal(procUuid, log.ProcessUuid);
        Assert.Equal(imgUuid, log.ImageUuid);
        Assert.Equal("SpringBoard", log.ProcessName);
        Assert.Equal("UIKit", log.ImageName);
        Assert.Equal("Layout failed cleanly", log.Message);
        Assert.Equal("com.apple.UIKit", log.Subsystem);
        Assert.Equal("Layout", log.Category);
        Assert.Equal(OsTraceLogLevel.Error, log.Level);
        Assert.Equal(99u, log.ThreadId);
        Assert.Equal(expectedTime, log.Timestamp);

        // Once streaming mode started, further request methods must reject reuse
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetPidListAsync());
    }

    [Fact]
    public void DecodesTheIos27RecordUsedByPymobiledevice3()
    {
        // Device record from tests/services/test_os_trace_syslog_entry.py at 9d54c30.
        byte[] record = Convert.FromHexString(
            "020200000081000000f5000000f5000000000000001479ae4d23f432da85f682c2a31afb7f1700aa070100000000807308010000000080" +
            "fe73cc6a00000000cef5030002011302fc06ed01c4af6d1b0a00000084500000000000001479ae4d23f432da85f682c2a31afb7f170015" +
            "000000000000000000685c08000000000000002f7573722f6c6962657865632f6c6f636174696f6e64002f7573722f6c6962657865632f" +
            "6c6f636174696f6e6400434c3a20496e636f6d696e67206d65737361676500");
        var entry = OsTraceClient.ParseLogPacket(record);
        Assert.Equal(245u, entry.Pid);
        Assert.True(entry.IsActivity);
        Assert.Equal(0x85c68u, entry.ImageOffset);
        Assert.Equal(0x5084UL, entry.ThreadId64);
        Assert.Equal(0xa1b6dafc4UL, entry.MachTimestamp);
        Assert.Equal("/usr/libexec/locationd", entry.ImagePath);
        Assert.Equal("CL: Incoming message", entry.Message);
        BinaryPrimitives.WriteUInt64LittleEndian(record.AsSpan(83), 0x100005084UL);
        Assert.Equal(0x100005084UL, OsTraceClient.ParseLogPacket(record).ThreadId64);
    }

    [Fact]
    public async Task OsTraceCreatesArchiveFromChunkedType3Frames()
    {
        byte[] ack = FrameOsTracePlist(1, new PlistDictionary { ["Status"] = "RequestSuccessful" });
        byte[] chunk1 = Encoding.UTF8.GetBytes("PAX-HEADER-");
        byte[] chunk2 = Encoding.UTF8.GetBytes("LOGARCHIVE-PAYLOAD");

        using var stream = new ScriptedStream([.. ack, .. FrameOsTraceRaw(3, chunk1), .. FrameOsTraceRaw(3, chunk2)]);
        await using var client = new OsTraceClient(stream);

        var reported = new List<long>();
        var progress = new SyncProgress<long>(reported.Add);
        using var dest = new MemoryStream();
        long total = await client.CreateArchiveAsync(
            dest,
            new OsTraceArchiveOptions { StartTime = 1000, SizeLimit = 20, AgeLimit = 7 },
            progress);

        Assert.Equal(chunk1.Length + chunk2.Length, total);
        Assert.Equal("PAX-HEADER-LOGARCHIVE-PAYLOAD", Encoding.UTF8.GetString(dest.ToArray()));
        Assert.Equal([chunk1.Length, chunk1.Length + chunk2.Length], reported);

        PlistDictionary req = ReadSingleBinaryPlistFrame(stream.WrittenBytes);
        Assert.Equal("CreateArchive", req.GetString("Request"));
        Assert.Equal(1000UL, req.GetUInt64("StartTime"));
        Assert.Equal(20UL, req.GetUInt64("SizeLimit"));
        Assert.Equal(7UL, req.GetUInt64("AgeLimit"));
    }

    [Fact]
    public async Task MisagentParsesCmsProvisioningProfileAndSupportsInstallRemoveClear()
    {
        var profilePlist = new PlistDictionary
        {
            ["UUID"] = "11111111-2222-3333-4444-555555555555",
            ["Name"] = "iOS Team Provisioning Profile",
            ["AppIDName"] = "Wildcard",
            ["TeamName"] = "Acme Corp",
            ["TeamIdentifier"] = new PlistArray { "TEAM12345" },
            ["ProvisionedDevices"] = new PlistArray { "UDID-1", "UDID-2" },
            ["ProvisionsAllDevices"] = false,
            ["CreationDate"] = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            ["ExpirationDate"] = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero),
        };
        byte[] cmsBlob = BuildCmsSignedDataEnvelope(PlistSerializer.WriteXml(profilePlist));

        byte[] copyReply = FrameXmlPlist(new PlistDictionary
        {
            ["Status"] = 0L,
            ["Payload"] = new PlistArray { cmsBlob },
        });
        byte[] installReply = FrameXmlPlist(new PlistDictionary { ["Status"] = 0L });
        byte[] removeReply = FrameXmlPlist(new PlistDictionary { ["Status"] = 0L });
        byte[] failReply = FrameXmlPlist(new PlistDictionary { ["Status"] = -402620395L });

        using var stream = new ScriptedStream([.. copyReply, .. installReply, .. removeReply, .. failReply]);
        await using var client = new MisagentClient(stream);

        IReadOnlyList<ProvisioningProfile> list = await client.ListAsync();
        ProvisioningProfile profile = Assert.Single(list);
        Assert.Equal("11111111-2222-3333-4444-555555555555", profile.Uuid);
        Assert.Equal("iOS Team Provisioning Profile", profile.Name);
        Assert.Equal("Acme Corp", profile.TeamName);
        Assert.Equal(["TEAM12345"], profile.TeamIdentifiers);
        Assert.Equal(["UDID-1", "UDID-2"], profile.ProvisionedDevices);
        Assert.Equal(2027, profile.ExpirationDate!.Value.Year);

        await client.InstallAsync(cmsBlob);
        await client.RemoveAsync(profile.Uuid!);

        var ex = await Assert.ThrowsAsync<MisagentException>(() => client.RemoveAsync("bad-uuid"));
        Assert.Equal(-402620395, ex.StatusCode);

        List<PlistDictionary> requests = ReadAllPlistFrames(stream.WrittenBytes);
        Assert.Equal("CopyAll", requests[0].GetString("MessageType"));
        Assert.Equal("Install", requests[1].GetString("MessageType"));
        Assert.Equal("Remove", requests[2].GetString("MessageType"));
        Assert.Equal("11111111-2222-3333-4444-555555555555", requests[2].GetString("ProfileID"));
    }

    [Fact]
    public async Task MobileConfigListsRemovesSetsWallpaperAndEscalatesWithRsaCertificate()
    {
        using RSA rsa = RSA.Create(2048);
        var certReq = new CertificateRequest("CN=TestSupervisor", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using X509Certificate2 cert = certReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        byte[] challenge = Encoding.UTF8.GetBytes("supervision-challenge-nonce");

        byte[] listReply = FrameXmlPlist(new PlistDictionary
        {
            ["Status"] = "Acknowledged",
            ["OrderedIdentifiers"] = new PlistArray { "com.acme.wifi" },
            ["ProfileMetadata"] = new PlistDictionary
            {
                ["com.acme.wifi"] = new PlistDictionary
                {
                    ["PayloadDisplayName"] = "Corp Wi-Fi",
                    ["PayloadOrganization"] = "Acme",
                    ["PayloadUUID"] = "AAAA-BBBB",
                    ["PayloadVersion"] = 2L,
                },
            },
        });
        byte[] removeReply = FrameXmlPlist(new PlistDictionary { ["Status"] = "Acknowledged" });
        byte[] wallpaperReply = FrameXmlPlist(new PlistDictionary { ["Status"] = "Acknowledged" });
        byte[] escalateChallengeReply = FrameXmlPlist(new PlistDictionary
        {
            ["Status"] = "Acknowledged",
            ["Challenge"] = challenge,
        });
        byte[] escalateOkReply = FrameXmlPlist(new PlistDictionary { ["Status"] = "Acknowledged" });
        byte[] errorReply = FrameXmlPlist(new PlistDictionary
        {
            ["Status"] = "Error",
            ["ErrorChain"] = new PlistArray
            {
                new PlistDictionary
                {
                    ["ErrorDomain"] = "MCProfileErrorDomain",
                    ["ErrorCode"] = 1009L,
                    ["LocalizedDescription"] = "Profile installation prohibited",
                },
            },
        });

        using var stream = new ScriptedStream([
            .. listReply,
            .. removeReply,
            .. wallpaperReply,
            .. escalateChallengeReply,
            .. escalateOkReply,
            .. escalateOkReply,
            .. errorReply,
        ]);
        await using var client = new MobileConfigClient(stream);

        await client.RemoveProfileAsync("com.acme.wifi");
        await client.SetWallpaperAsync(new byte[] { 1, 2, 3, 4 }, MobileConfigWallpaperTarget.HomeScreen);
        await client.EscalateAsync(cert);

        var ex = await Assert.ThrowsAsync<MobileConfigException>(() => client.FlushAsync());
        Assert.Equal("Error", ex.Status);
        Assert.Contains("MCProfileErrorDomain:1009", ex.Message);

        List<PlistDictionary> requests = ReadAllPlistFrames(stream.WrittenBytes);
        Assert.Equal("GetProfileList", requests[0].GetString("RequestType"));
        Assert.Equal("RemoveProfile", requests[1].GetString("RequestType"));
        PlistDictionary removedId = PlistSerializer.Parse(requests[1].GetData("ProfileIdentifier")!).AsDictionary();
        Assert.Equal("com.acme.wifi", removedId.GetString("PayloadIdentifier"));
        Assert.Equal("AAAA-BBBB", removedId.GetString("PayloadUUID"));
        Assert.Equal(2L, removedId.GetInt64("PayloadVersion"));

        Assert.Equal("ChangeSettings", requests[2].GetString("RequestType"));
        PlistDictionary wpSetting = requests[2].GetArray("Settings")![0].AsDictionary();
        Assert.Equal("Wallpaper", wpSetting.GetString("Item"));
        Assert.Equal(2L, wpSetting.GetInt64("Where"));

        Assert.Equal("Escalate", requests[3].GetString("RequestType"));
        Assert.Equal("EscalateResponse", requests[4].GetString("RequestType"));
        byte[] signedRequest = requests[4].GetData("SignedRequest")!;
        var cms = new System.Security.Cryptography.Pkcs.SignedCms();
        cms.Decode(signedRequest);
        cms.CheckSignature(verifySignatureOnly: true);
        Assert.Equal(challenge, cms.ContentInfo.Content);
        Assert.Equal(cert.RawData, Assert.Single(cms.Certificates.Cast<X509Certificate2>()).RawData);
        Assert.Equal("ProceedWithKeybagMigration", requests[5].GetString("RequestType"));
    }

    [Fact]
    public async Task InstallationProxyReadsNestedCapabilityResults()
    {
        static byte[] Reply(PlistDictionary result) => FrameBinaryPlist(new PlistDictionary
        {
            ["Status"] = "Complete", ["LookupResult"] = result,
        });
        using var stream = new ScriptedStream([
            .. Reply(new PlistDictionary { ["CapabilitiesMatch"] = true }),
            .. Reply(new PlistDictionary { ["CapabilitiesMatch"] = false,
                ["MismatchedCapabilities"] = new PlistDictionary { ["unsupported"] = false } }),
            .. Reply(new PlistDictionary()),
        ]);
        await using var client = new InstallationProxyClient(stream);
        Assert.True(await client.CheckCapabilitiesMatchAsync(["arm64"]));
        Assert.False(await client.CheckCapabilitiesMatchAsync(["unsupported"]));
        await Assert.ThrowsAsync<AppsException>(() => client.CheckCapabilitiesMatchAsync(["arm64"]));
    }

    [Fact]
    public async Task InstallationProxySupportsInstallUpgradeUninstallBrowseAndCapabilities()
    {
        byte[] replies = [
            .. FrameBinaryPlist(new PlistDictionary
            {
                ["Status"] = "BrowsingApplications",
                ["CurrentList"] = new PlistArray
                {
                    new PlistDictionary { ["CFBundleIdentifier"] = "com.example.two", ["ApplicationType"] = "User" },
                },
            }),
            .. FrameBinaryPlist(new PlistDictionary
            {
                ["Status"] = "Complete",
                ["CurrentList"] = new PlistArray
                {
                    new PlistDictionary { ["CFBundleIdentifier"] = "com.example.one", ["ApplicationType"] = "User" },
                },
            }),
            .. FrameBinaryPlist(new PlistDictionary { ["Status"] = "ExtractingPackage", ["PercentComplete"] = 45L }),
            .. FrameBinaryPlist(new PlistDictionary { ["Status"] = "Complete", ["PercentComplete"] = 100L }),
            .. FrameBinaryPlist(new PlistDictionary { ["Status"] = "RemovingApplication", ["PercentComplete"] = 50L }),
            .. FrameBinaryPlist(new PlistDictionary { ["Status"] = "Complete", ["PercentComplete"] = 100L }),
            .. FrameBinaryPlist(new PlistDictionary { ["LookupResult"] = true }),
        ];

        using var stream = new ScriptedStream(replies);
        await using var client = new InstallationProxyClient(stream);

        IReadOnlyList<AppInfo> browsed = await client.BrowseAsync(AppListType.User, ["CFBundleIdentifier"]);
        Assert.Equal(["com.example.one", "com.example.two"], browsed.Select(a => a.BundleIdentifier));

        var installUpdates = new List<AppOperationProgress>();
        await client.InstallStagedAsync(
            "/PublicStaging/demo.app",
            new AppInstallOptions { PackageType = "Developer" },
            new SyncProgress<AppOperationProgress>(installUpdates.Add));
        Assert.Equal(["ExtractingPackage", "Complete"], installUpdates.Select(u => u.Status));
        Assert.Equal([45, 100], installUpdates.Select(u => u.PercentComplete));

        var uninstallUpdates = new List<AppOperationProgress>();
        await client.UninstallAsync("com.example.one", progress: new SyncProgress<AppOperationProgress>(uninstallUpdates.Add));
        Assert.Equal(["RemovingApplication", "Complete"], uninstallUpdates.Select(u => u.Status));

        Assert.True(await client.CheckCapabilitiesMatchAsync(["arm64", "metal"]));

        List<PlistDictionary> requests = ReadAllPlistFrames(stream.WrittenBytes);
        Assert.Equal("Browse", requests[0].GetString("Command"));
        Assert.Equal("Install", requests[1].GetString("Command"));
        Assert.Equal("/PublicStaging/demo.app", requests[1].GetString("PackagePath"));
        Assert.Equal("Developer", requests[1].GetDictionary("ClientOptions")!.GetString("PackageType"));
        Assert.Equal("Uninstall", requests[2].GetString("Command"));
        Assert.Equal("com.example.one", requests[2].GetString("ApplicationIdentifier"));
        Assert.Equal("CheckCapabilitiesMatch", requests[3].GetString("Command"));
    }

    [Fact]
    public async Task SpringBoardSupportsWallpaperPreviewIconMetricsAndSetIconState()
    {
        byte[] fakePng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        byte[] previewReply = FrameXmlPlist(new PlistDictionary { ["pngData"] = fakePng });
        byte[] metricsReply = FrameXmlPlist(new PlistDictionary
        {
            ["homeScreenIconWidth"] = 60L,
            ["homeScreenIconHeight"] = 60L,
            ["homeScreenIconColumns"] = 4L,
            ["homeScreenIconRows"] = 6L,
        });

        using var stream = new ScriptedStream([.. previewReply, .. metricsReply]);
        await using var sb = new SpringBoardServicesClient(stream);

        Assert.Equal(fakePng, await sb.GetWallpaperPreviewImageAsync("lockscreen"));
        PlistDictionary metrics = await sb.GetHomeScreenIconMetricsAsync();
        Assert.Equal(4L, metrics.GetInt64("homeScreenIconColumns"));

        await sb.SetIconStateAsync(new PlistArray { new PlistArray { "com.apple.Preferences" } });

        List<PlistDictionary> requests = ReadAllPlistFrames(stream.WrittenBytes);
        Assert.Equal("getWallpaperPreviewImage", requests[0].GetString("command"));
        Assert.Equal("lockscreen", requests[0].GetString("wallpaperName"));
        Assert.Equal("getHomeScreenIconMetrics", requests[1].GetString("command"));
        Assert.Equal("setIconState", requests[2].GetString("command"));
        Assert.Single(requests[2].GetArray("iconState")!);
    }

    [Fact]
    public void IpsCrashReportParsesJsonV2AndLegacyCrashLogs()
    {
        const string jsonIps =
            """{"app_name":"DemoApp","app_version":"2.1","bundleID":"com.example.demo","bug_type":"309","timestamp":"2026-11-28 10:00:00 +0800","os_version":"iPhone OS 18.7"}""" + "\n" +
            """{"procName":"DemoApp","pid":1234,"faultingThread":0,"exception":{"type":"EXC_BAD_ACCESS","signal":"SIGSEGV","subtype":"KERN_INVALID_ADDRESS"},"termination":{"namespace":"SIGNAL","indicator":"Segmentation fault: 11"}}""";

        IpsCrashReport ips = IpsCrashReport.Parse(jsonIps, "DemoApp-2026.ips");
        Assert.True(ips.IsJsonIps);
        Assert.Equal("DemoApp", ips.AppName);
        Assert.Equal("2.1", ips.AppVersion);
        Assert.Equal("com.example.demo", ips.BundleIdentifier);
        Assert.Equal("309", ips.BugType);
        Assert.Equal(1234, ips.Pid);
        Assert.Equal("EXC_BAD_ACCESS", ips.ExceptionType);
        Assert.Equal("SIGSEGV", ips.ExceptionSignal);
        Assert.Equal("Segmentation fault: 11", ips.TerminationReason);
        Assert.Equal(0, ips.FaultingThread);

        const string legacy = """
            Incident Identifier: 0000-1111
            Process:             OldApp [777]
            Identifier:          com.example.old
            Version:             1.0 (10)
            Date/Time:           2025-05-01 12:00:00 +0000
            OS Version:          iPhone OS 15.1
            Exception Type:      EXC_CRASH (SIGABRT)
            Triggered by Thread: 2
            """;

        IpsCrashReport parsedLegacy = IpsCrashReport.Parse(legacy, "OldApp.crash");
        Assert.False(parsedLegacy.IsJsonIps);
        Assert.Equal("OldApp", parsedLegacy.AppName);
        Assert.Equal(777, parsedLegacy.Pid);
        Assert.Equal("com.example.old", parsedLegacy.BundleIdentifier);
        Assert.Equal("EXC_CRASH (SIGABRT)", parsedLegacy.ExceptionType);
        Assert.Equal(2, parsedLegacy.FaultingThread);
    }

    [UsbDeviceFact]
    public async Task P2RemainingServicesReadOnlyE2EWorksOnRealDevice()
    {
        var usbmuxd = new UsbmuxdClient();
        await using LockdownClient lockdown = await LockdownClient.ConnectFirstDeviceAsync(usbmuxd, handshake: true);

        // 1. OsTrace: PidList + live structured unified log
        await using (var ostrace = await OsTraceClient.ConnectAsync(lockdown))
        {
            IReadOnlyList<OsTraceProcessInfo> pids = await ostrace.GetPidListAsync();
            output.WriteLine($"[OsTrace] PidList count={pids.Count}.");
            Assert.NotEmpty(pids);
        }

        await using (var ostraceStream = await OsTraceClient.ConnectAsync(lockdown))
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var logs = new List<OsTraceLogEntry>();
            await foreach (OsTraceLogEntry log in ostraceStream.WatchSyslogAsync(cancellationToken: cts.Token))
            {
                logs.Add(log);
                if (logs.Count >= 3)
                {
                    break;
                }
            }

            output.WriteLine($"[OsTrace] Received {logs.Count} structured logs.");
            Assert.NotEmpty(logs);
        }

        // 2. Misagent: list installed provisioning profiles
        await using (var misagent = await MisagentClient.ConnectAsync(lockdown))
        {
            IReadOnlyList<ProvisioningProfile> profiles = await misagent.ListAsync();
            output.WriteLine($"[Misagent] Provisioning profiles count={profiles.Count}");
            Assert.NotNull(profiles);
        }

        // 3. MobileConfig: list configuration profiles + cloud config
        await using (var mc = await MobileConfigClient.ConnectAsync(lockdown))
        {
            MobileConfigProfileList profiles = await mc.GetProfileListAsync();
            PlistDictionary cloud = await mc.GetCloudConfigurationAsync();
            output.WriteLine($"[MobileConfig] Profiles={profiles.OrderedIdentifiers.Count}, CloudKeys={cloud.Count}");
            Assert.NotNull(profiles.OrderedIdentifiers);
        }

        // 4. InstallationProxy Browse + Capabilities check
        await using (var inst = await InstallationProxyClient.ConnectAsync(lockdown))
        {
            IReadOnlyList<AppInfo> apps = await inst.BrowseAsync(AppListType.System, ["CFBundleIdentifier", "CFBundleDisplayName"]);
            bool arm64 = await inst.CheckCapabilitiesMatchAsync(["arm64"]);
            output.WriteLine($"[InstallationProxy] Browse System apps={apps.Count}, arm64={arm64}");
            Assert.NotEmpty(apps);
            Assert.True(arm64);
        }

        // 5. SpringBoard Icon Metrics
        await using (var sb = await SpringBoardServicesClient.ConnectAsync(lockdown))
        {
            PlistDictionary metrics = await sb.GetHomeScreenIconMetricsAsync();
            output.WriteLine($"[SpringBoard] HomeScreenIconMetrics keys={string.Join(", ", metrics.Keys)}");
            Assert.NotEmpty(metrics);
        }
    }

    private static byte[] BuildOsTracePacket(
        uint pid,
        Guid procUuid,
        Guid imageUuid,
        long timeSec,
        uint timeUsec,
        OsTraceLogLevel level,
        uint threadId,
        string procPath,
        string imagePath,
        string message,
        string subsystem,
        string category)
    {
        byte[] procBytes = [.. Encoding.UTF8.GetBytes(procPath), 0];
        byte[] imgBytes = [.. Encoding.UTF8.GetBytes(imagePath), 0];
        byte[] msgBytes = [.. Encoding.UTF8.GetBytes(message), 0];
        byte[] subBytes = [.. Encoding.UTF8.GetBytes(subsystem), 0];
        byte[] catBytes = [.. Encoding.UTF8.GetBytes(category), 0];

        const int headerSize = 0x81;
        byte[] packet = new byte[headerSize + procBytes.Length + imgBytes.Length + msgBytes.Length + subBytes.Length + catBytes.Length];
        packet[0] = 2; // marker
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(1, 4), 8); // type
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(5, 4), headerSize);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(9, 4), pid);
        BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(13, 8), pid);
        procUuid.TryWriteBytes(packet.AsSpan(21, 16), bigEndian: true, out _);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(37, 2), (ushort)procBytes.Length);
        BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(55, 8), timeSec);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(63, 4), timeUsec);
        packet[68] = (byte)level;
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(83, 4), threadId);
        imageUuid.TryWriteBytes(packet.AsSpan(91, 16), bigEndian: true, out _);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(107, 2), (ushort)imgBytes.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(109, 4), (uint)msgBytes.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(117, 2), (ushort)subBytes.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(121, 2), (ushort)catBytes.Length);

        int offset = headerSize;
        procBytes.CopyTo(packet, offset);
        offset += procBytes.Length;
        imgBytes.CopyTo(packet, offset);
        offset += imgBytes.Length;
        msgBytes.CopyTo(packet, offset);
        offset += msgBytes.Length;
        subBytes.CopyTo(packet, offset);
        offset += subBytes.Length;
        catBytes.CopyTo(packet, offset);

        return packet;
    }

    private static byte[] BuildCmsSignedDataEnvelope(byte[] content)
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        {
            writer.WriteObjectIdentifier("1.2.840.113549.1.7.2"); // signedData
            using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true)))
            using (writer.PushSequence())
            {
                writer.WriteInteger(1); // version
                using (writer.PushSetOf()) { } // digestAlgorithms
                using (writer.PushSequence()) // encapContentInfo
                {
                    writer.WriteObjectIdentifier("1.2.840.113549.1.7.1"); // id-data
                    using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true)))
                    {
                        writer.WriteOctetString(content);
                    }
                }
            }
        }

        return writer.Encode();
    }

    [Fact]
    public async Task BuiltInProfilesUseStableRemovalIdentifiersAndRegisterOnlyPublicCertificate()
    {
        byte[] ack = FrameXmlPlist(new PlistDictionary { ["Status"] = "Acknowledged" });
        using var stream = new ScriptedStream([..ack, ..ack, ..ack, ..ack]);
        await using var client = new MobileConfigClient(stream);
        await client.InstallWifiProfileAsync("WPA", "test network", "test password", hiddenNetwork: true);
        await client.InstallHttpProxyAsync("example.test", 8080);
        await client.InstallRestrictionsProfileAsync(11);
        await client.SuperviseAsync("Test Organization");
        var sent = ReadAllPlistFrames(stream.WrittenBytes);
        var profiles = sent.Take(3).Select(x => PlistSerializer.Parse(x.GetData("Payload")!).AsDictionary()).ToArray();
        var payloads = profiles.Select(p => p.GetArray("PayloadContent")![0].AsDictionary()).ToArray();
        Assert.Equal("test network", payloads[0].GetString("SSID_STR"));
        Assert.True(payloads[0].GetBoolean("HIDDEN_NETWORK"));
        Assert.True(payloads[0].GetBoolean("AutoJoin"));
        Assert.Equal(MobileConfigClient.GlobalHttpProxyIdentifier, profiles[1].GetString("PayloadIdentifier"));
        Assert.Equal(8080, payloads[1].GetInt64("ProxyServerPort"));
        Assert.Equal(MobileConfigClient.GlobalRestrictionsIdentifier, profiles[2].GetString("PayloadUUID"));
        Assert.Equal(11, payloads[2].GetInt64("enforcedSoftwareUpdateDelay"));
        Assert.True(payloads[2].GetBoolean("forceDelayedSoftwareUpdates"));
        var cloud = sent[3].GetDictionary("CloudConfiguration")!;
        Assert.Equal("Test Organization", cloud.GetString("OrganizationName"));
        Assert.Contains(cloud.GetArray("SkipSetup")!, x => x.ToString() == "AppleID");
        using var cert = new X509Certificate2(cloud.GetArray("SupervisorHostCertificates")![0].AsData());
        Assert.False(cert.HasPrivateKey);
    }

    [Fact]
    public async Task DoctorRecognizesMountedPersonalizedImageWithEmptyLookupSignature()
    {
        using var lookup = new ScriptedStream(FrameXmlPlist(new PlistDictionary { ["ImageSignature"] = new PlistArray() }));
        using var list = new ScriptedStream(FrameXmlPlist(new PlistDictionary { ["EntryList"] = new PlistArray { new PlistDictionary { ["DiskImageType"] = "Personalized" } } }));
        var streams = new Queue<Stream>([lookup, list]);
        Assert.True(await new MobileImageMounterClient(_ => Task.FromResult(streams.Dequeue())).IsMountedAsync("Personalized"));
        Assert.Equal("LookupImage", ReadAllPlistFrames(lookup.WrittenBytes).Single().GetString("Command"));
        Assert.Equal("CopyDevices", ReadAllPlistFrames(list.WrittenBytes).Single().GetString("Command"));
    }

    [Fact]
    public async Task OldMounterReopensAfterUnknownCopyDevicesAndUnwrapsSignature()
    {
        using var unsupported = new ScriptedStream(FrameXmlPlist(new PlistDictionary { ["Error"] = "UnknownCommand" }));
        using var lookup = new ScriptedStream(FrameXmlPlist(new PlistDictionary { ["ImageSignature"] = new PlistArray { new byte[] { 12 } } }));
        var sockets = new Queue<Stream>([unsupported, lookup]);
        var image = (await new MobileImageMounterClient(_ => Task.FromResult(sockets.Dequeue())).ListImagesAsync()).Single().AsDictionary();
        Assert.True(image.GetBoolean("IsMounted"));
        Assert.Equal(new byte[] { 12 }, image.GetData("ImageSignature"));
        Assert.Equal("Developer", ReadAllPlistFrames(lookup.WrittenBytes).Single().GetString("ImageType"));
        Assert.Empty(sockets);
    }

    [Fact]
    public async Task ClassicImageUploadWaitsForAckThenWritesBytesBeforeMount()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            byte[] image = [42, 43, 44], signature = [3, 4];
            string dmg = Path.Combine(temp.FullName, "Developer.dmg");
            await File.WriteAllBytesAsync(dmg, image);
            await File.WriteAllBytesAsync(dmg + ".signature", signature);
            using var lookup = new ScriptedStream(FrameXmlPlist(new PlistDictionary { ["ImagePresent"] = false }));
            using var list = new ScriptedStream(FrameXmlPlist(new PlistDictionary { ["EntryList"] = new PlistArray() }));
            var complete = FrameXmlPlist(new PlistDictionary { ["Status"] = "Complete" });
            using var upload = new ScriptedStream([.. FrameXmlPlist(new PlistDictionary { ["Status"] = "ReceiveBytesAck" }), .. complete, .. complete]);
            var sockets = new Queue<Stream>([lookup, list, upload]);
            await new MobileImageMounterClient(_ => Task.FromResult(sockets.Dequeue())).MountDeveloperAsync(dmg, dmg + ".signature");
            var content = upload.WrittenBytes;
            int endFrame = 4 + BinaryPrimitives.ReadInt32BigEndian(content);
            var first = Assert.Single(ReadAllPlistFrames(content[..endFrame]));
            Assert.Equal("ReceiveBytes", first.GetString("Command"));
            Assert.Equal(image.Length, first.GetInt64("ImageSize"));
            Assert.Equal(image, content[endFrame..(endFrame + image.Length)]);
            var last = Assert.Single(ReadAllPlistFrames(content[(endFrame + image.Length)..]));
            Assert.Equal("MountImage", last.GetString("Command"));
            Assert.Equal(signature, last.GetData("ImageSignature"));
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public async Task ScreenshotFallbackOnlyRunsWhenScreenshotrIsMissing()
    {
        int calls = 0;
        Task<byte[]> Instruments(CancellationToken _) { calls++; return Task.FromResult(new byte[] { 137, 80 }); }
        Task<Stream> Missing(CancellationToken _) => throw new LockdownException("missing", "InvalidService");
        Assert.Equal(new byte[] { 137, 80 }, await DeviceServiceOperations.CaptureAsync(Missing, Instruments, default));
        var denied = new LockdownException("locked", "PasswordProtected");
        Assert.Same(denied, await Assert.ThrowsAsync<LockdownException>(() =>
            DeviceServiceOperations.CaptureAsync(_ => throw denied, Instruments, default)));
        await Assert.ThrowsAsync<EndOfStreamException>(() => DeviceServiceOperations.CaptureAsync(
            _ => Task.FromResult<Stream>(new ScriptedStream([])), Instruments, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            DeviceServiceOperations.CaptureAsync(Missing, Instruments, new CancellationToken(true)));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ScreenshotrNegotiatesDeviceVersionBeforeRequestAndPreservesImageBytes()
    {
        byte[] photo = [0x49, 0x49, 0x2a, 0];
        using var stream = new ScriptedStream([..FrameXmlPlist(new PlistArray { "DLMessageVersionExchange", 400, 0 }),
            ..FrameXmlPlist(new PlistArray { "DLMessageDeviceReady" }),
            ..FrameXmlPlist(new PlistArray { "DLMessageProcessMessage", new PlistDictionary { ["MessageType"] = "ScreenShotReply", ["ScreenShotData"] = photo } })]);
        Assert.Equal(photo, await DeviceServiceOperations.ReadScreenshotAsync(stream, default));
        using var written = new MemoryStream(stream.WrittenBytes);
        var wire = new PlistServiceWire(written);
        Assert.Equal(400, (await wire.ReceiveAsync(default)).AsArray()[2].AsInt64());
        Assert.Equal("ScreenShotRequest", (await wire.ReceiveAsync(default)).AsArray()[1].AsDictionary().GetString("MessageType"));
    }

    private static byte[] FrameOsTracePlist(byte msgType, PlistNode node) =>
        FrameOsTraceRaw(msgType, PlistSerializer.WriteBinary(node));

    private static byte[] FrameOsTraceRaw(byte msgType, byte[] payload)
    {
        byte[] frame = new byte[1 + 4 + payload.Length];
        frame[0] = msgType;
        if (msgType == 1)
        {
            BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(1, 4), (uint)payload.Length);
        }
        else
        {
            BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(1, 4), (uint)payload.Length);
        }

        payload.CopyTo(frame.AsSpan(5));
        return frame;
    }

    private static byte[] FrameXmlPlist(PlistNode node)
    {
        byte[] body = PlistSerializer.WriteXml(node);
        byte[] frame = new byte[4 + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(0, 4), (uint)body.Length);
        body.CopyTo(frame.AsSpan(4));
        return frame;
    }

    private static byte[] FrameBinaryPlist(PlistNode node)
    {
        byte[] body = PlistSerializer.WriteBinary(node);
        byte[] frame = new byte[4 + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(0, 4), (uint)body.Length);
        body.CopyTo(frame.AsSpan(4));
        return frame;
    }

    private static PlistDictionary ReadSingleBinaryPlistFrame(byte[] written) =>
        ReadAllPlistFrames(written).Single();

    private static List<PlistDictionary> ReadAllPlistFrames(byte[] written)
    {
        var result = new List<PlistDictionary>();
        int offset = 0;
        while (offset < written.Length)
        {
            uint len = BinaryPrimitives.ReadUInt32BigEndian(written.AsSpan(offset, 4));
            result.Add(PlistSerializer.Parse(written.AsSpan(offset + 4, (int)len).ToArray()).AsDictionary());
            offset += 4 + (int)len;
        }

        return result;
    }

    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    private sealed class ScriptedStream(byte[] inbound) : Stream
    {
        private readonly MemoryStream reader = new(inbound, writable: false);
        private readonly MemoryStream writer = new();

        public byte[] WrittenBytes => writer.ToArray();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => reader.Length;
        public override long Position { get => reader.Position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => reader.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => reader.ReadAsync(buffer, cancellationToken);
        public override void Write(byte[] buffer, int offset, int count) => writer.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            writer.Write(buffer.Span);
            return ValueTask.CompletedTask;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
