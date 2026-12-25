# iMobileDevice.Managed

.NET 8 的 iOS 设备协议库。提供 USB 枚举与热插拔、Lockdown 配对和 TLS、AFC 文件读写，以及 iOS 17.4+ USB 用户态隧道、RSD 服务发现和 DVT 截屏。

```csharp
using iMobileDevice.Managed.Usbmuxd;

var usbmuxd = new UsbmuxdClient();
foreach (var device in await usbmuxd.ListDevicesAsync())
    Console.WriteLine($"{device.SerialNumber} ({device.ConnectionType})");
```

`ScreenMirror.StartAsync(udid)` 可以从一台已配对的手机接收屏幕帧。通过 `ReadFramesAsync` 预览、`ScreenshotAsync` 截图、`StartRecordingAsync` 录制静音 MP4。使用 `new MirrorOptions { Transport = MirrorTransport.WiFi }` 选择无线连接。录制 MP4 和图片格式转换依赖 FFmpeg。macOS USB 原生采集依赖 Xcode Command Line Tools。

`MobileBackupClient` 支持全量、增量、加密备份和恢复，使用已有的配对 Lockdown 会话。示例见[完整备份与恢复](https://github.com/xutongqing/imobiledevice-net/blob/main/docs/managed-backup.md)。

Windows 的普通 USB 连接依赖 iTunes 提供的 Apple Mobile Device Service，Linux 需要运行 usbmuxd，macOS 使用系统服务。需要配对的操作还需在设备上确认信任。

离线读取 SQLite 备份可调用 `OfflineBackup.OpenAsync` 并传入 `Microsoft.Data.Sqlite.SqliteFactory.Instance`，支持列举、单文件提取和完整展开。加密备份需要提供密码。

连接重试使用 `LockdownClient.ConnectWithRetryAsync` 或 `ConnectTcpWithRetryAsync`，已有配对记录可通过 `PairRecordStore.Default.FindAsync` 查询。连接指定设备使用 `LockdownClient.ConnectByUdidAsync(udid)`。需要诊断时，`DeviceConnectionDiagnostics.InspectAsync` 可按 UDID 和连接类型筛选，返回每条连接的配对状态、设备摘要和错误码。[选机与连接诊断](https://github.com/xutongqing/imobiledevice-net/blob/main/docs/managed-device-discovery.md)

通过 `BonjourClient.ConnectMobdev2Async(udid)` 连接已配对的 Wi-Fi 设备。使用 `RsdTunnel.OpenPreferredAsync(udid)` 建立并核验远程会话，使用 `await using` 释放隧道。需要 Wi-Fi PIN 或 RemotePairing TCP 时，可另装同版本的 `iMobileDevice.Managed.RemotePairing` 包。

从仓库 GitHub Actions 的 `imobiledevice-managed-nupkg` 制品获取 NuGet 包，解压到本地包源后运行 `dotnet add package iMobileDevice.Managed --version <包版本> --source <本地包源目录>`。

[使用示例](https://github.com/xutongqing/imobiledevice-net#readme) · [功能对照与平台条件](https://github.com/xutongqing/imobiledevice-net/blob/main/docs/managed-parity.md)
