# iPhone 连接、文件、备份与远程服务

下面示例使用 .NET 8。`udid` 是调用方明确选择的设备标识，`token` 是调用方的取消令牌。主库独立运行。需要 Wi-Fi PIN 配对或 RemotePairing TCP 时请增加同版本的[可选扩展包](../iMobileDevice.Managed.RemotePairing/README.md)。

## 第 1 至 5 项 · 发现与建立会话

```csharp
using iMobileDevice.Managed.Bonjour;
using iMobileDevice.Managed.Lockdown;

var discovery = new BonjourClient();
await using var phone = await discovery.ConnectMobdev2Async(udid, cancellationToken: token);
Console.WriteLine(await phone.GetProductVersionAsync(token));
Console.WriteLine(await phone.GetBuildVersionAsync(token));
Console.WriteLine(await phone.GetDeviceClassAsync(token));
```

- `FindMobdev2Async` 遍历设备并按规范化 UDID 去重，`FindMobdev2ByUdidAsync` 限定一台，默认只返回已配对设备。迭代者负责逐个释放返回的客户端。命令行也支持 `imobiledevice bonjour mobdev2 --udid UDID`。
- `ConnectMobdev2Async` 发现并打开已配对的会话。指定目标时先读取并核对 UDID，再发送登录请求。不能确认身份时不会给该地址发起配对。
- 已知地址可用 `LockdownClient.ConnectPairedTcpAsync(host, udid, cancellationToken: token)`。默认查找系统目录与本地目录中的记录。仅在缺少记录且显式传入 `WirelessPairingOptions` 时请求设备显示 PIN。配对只发起一次。设备拒绝已有记录时保留错误。
- 对断开的会话检查 `IsTransportFaulted`、`SessionId` 和 `LockdownException.ErrorCode`。原连接失效时不再显示旧会话。若在重连握手时收到信任撤销错误，同样清除旧凭据。自动重连只重放一次只读查询。锁屏错误保留信任记录，明确撤销信任时清除当前连接上的凭据。已打开的服务需要重新建立。
- `await using var service = await LockdownService.ConnectAsync(phone, serviceName, cancellationToken: token)` 返回独立的服务流。读到 EOF、I/O 错误或本地关闭时 `Disconnected` 完成，`DisconnectError` 保留异常。通用服务流在读写期间观察断开，不预读协议字节。

## 第 6 至 8 项 · 文件与备份

```csharp
using iMobileDevice.Managed.Afc;
using iMobileDevice.Managed.Apps;

await using var files = await AppContainer.OpenAsync(phone, bundleId, cancellationToken: token);
await files.WaitExistsAsync("/Documents/report.txt", cancellationToken: token);
var shell = new AfcFileShell(files, "/Documents");
await shell.RunAsync(Console.In, Console.OpenStandardOutput(), Console.Error, token);
```

`AppContainer.OpenAsync` 同样接受 `tunnel.Rsd`。能否打开整个容器取决于 App 和系统权限。Shell 支持带引号的文件路径、目录浏览、上传下载等命令，仅接受可信输入。宿主命令和重定向由 CLI 处理。`WaitTerminatedAsync` 空闲时也能等待 EOF，取消单个等待者不会中断其他 AFC 请求。

日常备份与还原继续使用 [MobileBackupClient](managed-backup.md)。自定义协议调用可用 `DeviceLink.Open(stream, stagingDirectory, snapshot)`，依次调用 `HandshakeAsync`、`ProcessAsync`、`RunAsync` 和 `DisconnectAsync`。`HandshakeAsync` 已含版本协商。自定义消息循环可用 `DownloadFilesAsync` 处理设备请求的下载列表。底层协议允许设备在指定快照内修改和删除文件，只可传入隔离暂存目录。调用方负责服务流、暂存目录和最终发布。

## 第 9 至 13 项 · RSD 连接与释放

```csharp
using iMobileDevice.Managed.RemoteXpc;
using iMobileDevice.Managed.Tunnel;

await using var tunnel = await RsdTunnel.OpenPreferredAsync(udid, token: token);
var core = new CoreDeviceClient(tunnel.Rsd);
Console.WriteLine(tunnel.Transport);
```

- 已持有 Lockdown 时可直接调用 `RsdTunnel.OpenUserspaceAsync(phone, token)`。也可使用 `CoreDeviceProxyClient.ConnectAsync`，查询 `RemoteIdentifier` 并调用 `StartTcpTunnel()`，由返回的隧道接管代理。一个代理只应启动一次收包循环。
- 默认先尝试 USB CoreDeviceProxy。iOS 17.0 至 17.3 等没有该服务的系统可使用可选 RemotePairing TCP、macOS 原生连接，或通过 `RsdTunnelOptions.Daemon` 指定已有的 tunneld。各路径要求设备端实际提供对应服务。支持已认证的 CDTunnel 流，调用 `OpenPairedTransportAsync` 后将代理传给 `OpenUserspaceAsync(udid, proxy, token)`。
- macOS 的 `NativeRemotedTunnel.DiscoverAsync`、`DiscoverUsbAsync` 和 `OpenAsync` 分别用于配对设备发现、USB 发现和建立原生会话。原生配对服务使用系统 XPC 辅助程序，需要 Xcode 命令行工具。可用 `PreferNative` 调整顺序或用 `AllowNative = false` 禁用。
- 按路径独立限时。取消或核验身份不符时立即结束，连接失败时先释放已取得资源。先关闭业务客户端再释放 `RsdTunnel`，释放时关闭 RSD 和底层隧道。

## 第 14 至 18 项 · RemoteXPC、诊断、应用与文件

```csharp
await foreach (var app in core.StreamApplicationsAsync(
    new ApplicationListOptions(IncludeHiddenApps: false), token))
    Console.WriteLine(app);

var icon = await core.GetAppIconByPathAsync("/Applications/Example.app", token: token);
var report = await core.MonitorProcessTerminationAsync(pid, token);
var archive = await core.CaptureSysdiagnoseToAsync(destination, token: token);
```

- `RemoteXpcConnection.ReadFileChunksAsync(length, index, token)` 按块读取，`ReceiveFileAsync(destination, length, index, token)` 写入调用方的流。文件编号从 0 开始。目标流由调用方释放，失败时可能含有部分字节，建议写入暂存文件并在成功后发布。
- `CoreDeviceFiles` 提供 `FileSystemOperationAsync` 和同一会话下的 `OpenOperationSessionAsync`。调用 `OpenDirectoryAsync` 后使用 `await using` 管理句柄，`ReadAsync` 返回一批原始字段。扩展属性可调用 `ListExtendedAttributesAsync`、`GetExtendedAttributeAsync`、`SetExtendedAttributeAsync` 及 `RemoveExtendedAttributeAsync`。上游只提供通用操作入口，专用句柄和扩展属性字段基于模拟报文，仍需按 iOS 版本实测。设备有不同字段时可用通用会话的 `InvokeAsync` 传递。
- 诊断归档默认保留 CLI 的 AFC 下载路径，指定 `imobiledevice developer core-device sysdiagnose OUTPUT --xpc` 使用同一 XPC 连接生成与接收。图标路径模式使用 `imobiledevice developer core-device fetch-app-icon /Applications/Example.app icon.png --app-path`。
- 应用流和进程退出监听要求设备声明对应能力。只需完整应用清单时，`ListApplicationsAsync` 可按设备能力选择流式或传统接口。

## 验证范围

[会话测试](../iMobileDevice.Managed.Tests/DeviceSessionTests.cs)、[AFC 测试](../iMobileDevice.Managed.Tests/AfcProtocolTests.cs)、[备份测试](../iMobileDevice.Managed.Tests/MobileBackupTests.cs)、[隧道测试](../iMobileDevice.Managed.Tests/RsdTunnelTests.cs)和[文件与应用测试](../iMobileDevice.Managed.Tests/CoreDeviceTransferTests.cs)使用模拟设备或本地回环连接。真机验收需另外覆盖以下情形。

1. 两台已配对手机同时广播，切换网络、锁屏、撤销信任并拔插 USB，确认不会连接另一台设备。
2. 用专用测试设备分别做完整、增量和加密备份。传输中断后确认旧快照可读，重新备份，再在可覆盖的测试机上还原并比对文件。
3. 分别在旧版和新版 iOS 上验证可用隧道、文件域、诊断归档长度及应用权限，检查关闭后资源释放。
