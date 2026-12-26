# P3 完整备份与恢复

`iMobileDevice.Managed.Backup.MobileBackupClient` 使用已配对的 Lockdown 会话启动 `com.apple.mobilebackup2`，协商 DeviceLink 与 MobileBackup2 2.0/2.1。文件内容按块传输。Windows USB 需要 Apple Mobile Device Service。库和独立 NuGet 使用 .NET 8，自身无需 Python、SQLite 或 libimobiledevice 动态库。

## 备份加密选项

`imobiledevice backup2 encryption --udid UDID` 只查询加密状态。`backup2 encryption` 和 `backup2 change-password` 都接受 `--backup-directory DIR` 或 `-b DIR`。写操作在所选目录下使用独立工作区，省略时使用临时目录。改密前先检查 `WillEncrypt`，未开启加密时停止。请避免在共享终端或日志中暴露口令。

`backup2 restore` 支持 `--reboot` / `--no-reboot` 与 `--settings` / `--no-settings`，两项默认开启。重复指定时以最后一个为准。恢复会修改设备数据。

## 创建备份

终端运行 `imobiledevice backup2 backup ./backups --full` 时会提示保持连接和在手机上确认。进度写入标准错误流，重定向后可用 `--progress` 显式开启。设备可能在准备时长时间不报告百分比。传输到达 100% 后仍需等待设备返回成功并完成本地快照发布。只有看到 `Backup snapshot saved.` 才表示新快照已保存。`--check-space` 仅查询空间，输出仍为 JSON。

```csharp
using iMobileDevice.Managed.Backup;
using iMobileDevice.Managed.Lockdown;

await using var device = await LockdownClient.ConnectByUdidAsync(udid, cancellationToken: token);
var backup = new MobileBackupClient(device);
var progress = new Progress<double>(p => Console.WriteLine($"{p:F1}%"));
string snapshot = await backup.BackupAsync(backupRoot, full: true, progress: progress, cancellationToken: token);
```

把同一 `backupRoot` 和 `full: false` 传给下一次调用即可增量更新。首次运行自动做全量。结果目录是 `backupRoot/<设备标识>`，其中包含 `Info.plist`、`Status.plist`、`Manifest.plist`、清单数据库和设备生成的文件。设备可能要求用户在手机上输入锁屏密码确认备份。

`GetWillEncryptAsync` 读取当前设备的备份加密设置。设备开启加密时，全量和增量备份均会原样保存设备生成的加密数据。读取加密清单或恢复时使用备份密码。调用 `ChangePasswordAsync(oldPassword, newPassword)` 可以启用、更改或关闭加密，启用时旧密码传 `null`，关闭时新密码传 `null`。

## 恢复到指定设备

恢复会更改目标设备上的数据，默认完成后重启。调用方通过 Lockdown 选定目标设备，通过 `SourceIdentifier` 指定磁盘上的来源目录。省略来源时使用目标设备标识。

```csharp
await using var target = await LockdownClient.ConnectByUdidAsync(targetUdid, cancellationToken: token);
var client = new MobileBackupClient(target);
await client.RestoreAsync(backupRoot, new BackupRestoreOptions
{
    SourceIdentifier = sourceUdid,
    Password = backupPassword,
    PreserveSettings = true,
    ReinstallApplications = true,
    RemoveItemsNotRestored = false,
    Reboot = true,
}, progress, token);
```

客户端先检查完成状态、清单和加密密码参数，再打开恢复服务。应用重装使用源备份的应用元数据。默认 SDK 工作副本保留原始快照；设备已经应用的变更由 iOS 管理。设备返回的错误码可从 `MobileBackupException.ErrorCode` 读取。

## 列举和提取

| 操作 | 入口 |
| --- | --- |
| 离线读取本机设备摘要 | `MobileBackupClient.ReadInfo(root, sourceUdid)` |
| 获取设备解释的备份信息、列举文件 CSV | `GetInfoAsync`、`ListAsync`。加密的 `Manifest.db` 需要备份密码，解密副本仅在本机工作目录中使用 |
| 离线提取明文备份内的一个文件 | `MobileBackupClient.ExtractFileAsync(root, sourceUdid, domain, relativePath, destination, token)` |
| 借助已连接设备按域与路径提取文件 | `ExtractAsync`，输出到调用方的流，支持传入备份密码 |
| 展开完整备份 | `UnpackAsync`，返回新建的输出目录 |

## 空间与中断

若只想检查空间，运行 `imobiledevice backup2 backup DIRECTORY --check-space`，或调用 `await backup.GetBackupSpaceAsync(backupRoot, token)`。两者都不创建目录、不启动备份，也不需要备份密码。目录尚不存在时，检查最近的现有父目录所在卷。

| 返回字段 | 含义 |
| --- | --- |
| `DestinationFreeBytes` | 电脑上目标卷的可用字节数。 |
| `DeviceDataFreeBytes` | 手机通过 `com.apple.disk_usage` 返回的 `AmountDataAvailable`。缺少该字段时返回 `null`，不使用 `TotalDataAvailable` 替代。 |
| `DeviceDataUsedBytes` | 数据区容量减去实际可用空间。缺少有效数据时返回 `null`。 |
| `DestinationSmallerThanDeviceUsage` | 目标卷可用空间小于手机数据区已用空间时为 `true`，无法比较时为 `null`。 |

设备数据用量只供估算。iOS 决定实际备份范围和空间要求。遇到错误 105 时，`MobileBackupException` 保留原始错误描述，并在协议提供相应信息时给出目标卷可用字节数 `DestinationFreeBytes` 和设备请求额外释放的字节数 `RequestedPurgeBytes`。客户端不会为满足请求自动删除文件。

备份、恢复和导出使用同卷的私有工作目录 `.imobiledevice-managed/<来源标识>`。同一个备份目录同时只允许一个操作。增量、恢复和设备端导出需要为已有快照的工作副本预留空间。完整备份在设备报告成功且快照检查通过后才替换原备份。发布过程中若进程终止，下次访问会恢复发布状态并清理上一次的临时文件。调用方应选择仅授权用户可访问的本地磁盘目录。

Windows 如有文件正在被读取，目录重命名可能被拒绝。客户端会先重试，再尝试逐文件发布，在所有文件就位后写入完成状态。发布遇到其他错误时会保留已验证的工作快照，下次用同一根目录和来源标识打开操作时可继续发布。这条备用路径需要额外一份快照的磁盘空间。

## 验证范围

协议回归覆盖分帧传输、空文件、批量下载中的缺失文件、空间不足、传输中断后重试，以及已知密码和错误密码。恢复测试从公开 API 连接本地模拟设备，验证携带 EscrowBag、目标与来源选择、同步锁、恢复文件字节、设备成功或拒绝，以及源快照保持完整。[传输与存储测试](../iMobileDevice.Managed.Tests/MobileBackupTests.cs) · [恢复会话测试](../iMobileDevice.Managed.Tests/MobileBackupRestoreTests.cs)

### Windows USB 真机验收（2026-11-27）

Windows 11 x64（26H2，内部版本 26300）通过 USB 连接已配对的 `iPhone17,1`，系统为 iOS 27.3。设备已启用本地备份加密。Windows 本地通过 43 项无硬件回归测试。实现提交 `a7cb8a0` 的 Windows、Linux、macOS 构建、独立 Managed 包和原生包作业均通过。[GitHub Actions #19](https://github.com/xutongqing/imobiledevice-net/actions/runs/45953531802)

| 操作 | 实测结果 |
| --- | --- |
| Managed 全量加密备份 | 在新目录完成并发布。`SnapshotState=finished`、`IsEncrypted=true`。72,547 个数据文件共 9.13 GiB，另有 4 个元数据文件，其中 `Manifest.db` 为 139,309,072 字节。 |
| Managed 增量加密备份 | 使用仅引用独立 NuGet 的 .NET 8 程序，对全量快照调用 `BackupAsync(..., full: false)`。新快照完成，数据文件 72,547 个，`Manifest.db` 为 138,154,000 字节。使用的包为 [`iMobileDevice.Managed.0.1.0-ci.19.1`](https://github.com/xutongqing/imobiledevice-net/actions/runs/45953531802/artifacts/15177737386)。 |
| pymobiledevice3 续做增量 | 将同一份 Managed 全量快照复制到独立目录，随后在同一台手机上用 pymobiledevice3 11.57.0 执行 `backup2 backup --no-full`。退出码为 0，结果为已完成的加密快照，`Manifest.db` 为 138,162,192 字节。 |

两次增量结果的 72,547 个数据文件标识全部相同。按标识均匀抽取 128 个文件，再加入体积最大的 4 个，逐一计算磁盘密文的 SHA-256。132 个样本中有 131 个相同、1 个不同。两次增量按先后顺序运行，本次未解密真机清单，无法据此确定差异涉及的逻辑文件或原因。

### macOS USB 真机测试

在 macOS arm64 和 .NET 8 上，通过 USB 连接 iOS 18 设备。使用本地独立 NuGet 包验证了设备识别、TLS 重连、AFC 文件读写、重命名、SHA-256 比对和临时目录清理。只读空间检查与 macOS 的可用空间读数一致。另用测试文件验证了采集包导出和离线校验。

两次加密全量请求均在设备检查目标盘空间时收到 105。修订包 `0.1.0-top18.4` 读到了设备请求额外释放的字节数。失败后工作目录已清理，未发布快照，配对有效，加密仍开启。此次未完成真机全量和增量。模拟设备测试另行覆盖全量成功、增量写入中途收到 105、保留旧快照和增量重试成功。

恢复已通过模拟设备端到端测试。真机恢复需单独指定可覆盖的测试设备。选择性备份和旧加密 MBDB 已有离线夹具覆盖，iCloud 设置和抹除设备的进展见[功能对照表](managed-parity.md)。


## 按文件选择和恢复副本

`imobiledevice backup2 backup DIRECTORY` 支持重复传入 `--only` 和 `--only-regex`。预设包括 `sms`、`messages`、`contacts`、`bookmarks`、`call_history` 和 `whatsapp`。任一规则匹配即保留文件。未选中的负载会从传输流读完，设备仍可移动或复制其临时占位文件。`--patch-manifest` 强制全量备份，在发布快照前裁剪 SQLite 清单。加密清单需要备份密码。`--unback` 在本机按域和路径展开 SQLite 格式备份到 `<UDID>.unback`，使用筛选规则时还需开启清单裁剪。

**筛选快照的路径已改变。** 使用筛选条件时，工具每次请求全量传输，只保留选中的内容。结果发布到 `DIRECTORY/.imobiledevice-selected/<UDID>`，CLI 会打印路径，SDK 返回该路径。同一目录中的下次筛选会更新这份筛选结果。如需同时保存不同筛选范围，请分别指定根目录。原有完整快照和正常增量备份继续使用 `DIRECTORY/<UDID>`。

筛选结果带有 `.imobiledevice-selection.json`，工具拒绝将其用于整机恢复或常规增量备份。请保留该标记。未裁剪的清单仍可能列出未下载的文件。旧版本生成的筛选备份没有标记，无法自动识别。若曾在同一目录混用完整和筛选备份，请保留原文件，在新目录建立并验证完整备份。

离线提取与展开明文文件时，如果 MBFile 提供了 `Size`，工具会核对实际长度。长度不符会中止发布。旧清单缺少该字段时仍允许读取，不能据此确认内容完整。

CLI 的 `backup2 restore` 默认直接从来源目录服务设备请求，设备可以修改来源与目标目录。使用 `--copy` 可在私有工作目录执行并请求设备复制备份。SDK 的 `RestoreAsync` 默认保留本机快照，需要原地恢复时显式设置 `UseSourceInPlace = true`。旧版 MBDB 列举验证备份密码后使用只含元数据的工作副本，并保留可选的 MBDX 索引。

### 命令行如何选择目标设备

`backup2 restore` 在检测到多台设备时要求用 `--udid` 选择目标。`--source` 只选择备份来源。同一台设备同时通过 USB 和网络连接时优先使用 USB。保护来源快照请加 `--copy`。

`backup2 erase-device` 会抹除目标设备的全部数据，必须同时提供唯一匹配设备的 `--udid` 和 `--confirm-erase`。这两个选项不会由工具自动补上。

## 在线备份选机

所有在线 `backup2` 操作在连接多台设备时都要求指定一个 `--udid`。同一设备同时有网络和 USB 连接时优先使用 USB。连接时按原设备和连接类型重试，打开备份服务前再次核对配对会话与设备报告的 UDID。传输中断后由调用者决定何时重新发起备份。

## 离线读取本机备份

不接手机即可读取已完成的备份。直接传含 `Manifest.db` 的设备目录，或传父目录并加 `--source UDID`。离线模式不接受 `--udid`。加密备份需要已有密码，建议用标准输入传入一行，避免写入命令历史。

```sh
imobiledevice backup2 info ./backups/UDID --offline
imobiledevice backup2 list ./backups --source UDID --offline
imobiledevice backup2 extract HomeDomain Library/example.txt ./backups/UDID --output ./example.txt --offline
imobiledevice backup2 unback ./backups/UDID --offline
```

`info` 读取 `Info.plist`。`list` 按行输出普通文件的 JSON 记录。`extract` 和 `unback` 默认拒绝覆盖已有文件和展开目录。`--password-stdin` 可用于接受 `--password` 的命令，要求重定向输入，不能同时指定两种密码来源。

主库不依赖 SQLite 包。使用下列离线接口的项目需引用 `Microsoft.Data.Sqlite` 并传入 `SqliteFactory.Instance`。命令行工具已经包含该驱动。

```csharp
using iMobileDevice.Managed.Backup;
using Microsoft.Data.Sqlite;

await using var backup = await OfflineBackup.OpenAsync(snapshotDirectory,
    SqliteFactory.Instance, backupPassword, ct);
await foreach (var entry in backup.ListFilesAsync(ct))
    Console.WriteLine($"{entry.Domain}/{entry.RelativePath}");
await using (var output = File.Open("example.txt", FileMode.CreateNew))
    await backup.ExtractAsync("HomeDomain", "Library/example.txt", output, ct);
string folder = await backup.UnpackAsync(cancellationToken: ct);
```

`OfflineBackup` 一次执行一个操作。打开时锁定备份，在同卷私有工作目录准备可读的临时索引，释放时清理索引和缓存的密钥。父目录需要可写。提取到调用方提供的流时，出错应丢弃部分输出。完整展开写入同级 `<设备标识>.unback` 目录，全部文件成功后才发布。输出含明文，请选用受控目录。旧版 MBDB 仍使用原有在线接口。
