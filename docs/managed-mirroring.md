# iPhone 投屏、截图和录像

使用 .NET 8。手机须已信任主机。以下示例里的 `UDID` 是 `imobiledevice usbmux list --usb` 返回的目标标识。网页默认只在本机开放，不必将电脑端口暴露给局域网。新路径只显示手机内置屏幕，不传声音或触控。

## 1. Windows、Linux 和 macOS USB

```sh
imobiledevice developer core-device display serve-web --udid UDID --http-port 8080
```

在本机打开 http://127.0.0.1:8080/ 。可选 `--password` 启用 HTTP Basic 验证，用户名可填 screen。请使用临时密码，命令行参数可能出现在终端历史和进程列表里。只允许一个观看者。关闭页面结束采集，Ctrl+C 退出服务。

| 主机或连接 | 采集来源 | 运行条件 |
| --- | --- | --- |
| Windows USB | Instruments 连续 PNG | 已安装可让系统识别配对 iPhone 的 Apple 设备服务。通过 TCP 127.0.0.1:27015 访问 usbmuxd |
| Linux USB | Instruments 连续 PNG | 正在运行的 usbmuxd，当前用户有访问权限 |
| macOS USB | AVFoundation 连续 JPEG | Xcode Command Line Tools，只连接目标 iPhone。工具临时编译采集程序。快速重启可能需要约 20 秒 |
| Wi-Fi | Instruments 连续 PNG | 已配对并启用 Wi-Fi 同步，设备和电脑在同一个可互访网络 |

在低于 iOS 27 的设备上按表选择。可以用 `--source instruments` 在 Mac 上验证通用路径，或用 `--source native` 明确要求 macOS USB。Instruments 需要设备允许开发者服务，部分版本需要开发者模式和相应镜像。iOS 17 及以上走托管 CoreDeviceProxy 隧道和 RSD，不需要管理员权限来创建虚拟网卡。显式 `--rsd HOST PORT` 会使用指定的已有隧道，不能和 `--connection-type` 混用。

省略 `--source` 时，支持 CoreDevice 视频的 iOS 27+ 设备仍走原有视频模式。要跨版本使用上述截图流，可显式指定 `--source instruments`。VNC、控制和音频选项仍受原有设备及主机限制。

## 2. .NET SDK

```csharp
using iMobileDevice.Managed.RemoteXpc;

string udid = args[0];
using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(45));
await using var mirror = await ScreenMirror.StartAsync(udid,
    new MirrorOptions { Transport = MirrorTransport.Usb }, startup.Token);
var frame = mirror.LatestFrame!;
Console.WriteLine($"{mirror.Backend} {frame.Width}×{frame.Height} {frame.ContentType}");
await mirror.ScreenshotAsync(frame.ContentType == "image/png" ? "screen.png" : "screen.jpg");
await using var movie = await mirror.StartRecordingAsync("screen.mp4", duration: TimeSpan.FromSeconds(5));
await movie.Completion;
```

`StartAsync` 收到第一帧后返回。可传入已有的 `RemoteServiceDiscoveryClient`，调用者负责其生命周期。使用 `await foreach (var frame in mirror.ReadFramesAsync(token))` 读取最新帧。每个消费者独立取帧，处理较慢时跳过旧帧。帧提供 `Data`、`ContentType`、`Width`、`Height`、`Sequence` 和 `Timestamp`。也可以订阅 `FrameReceived`，回调运行在采集线程，请及时返回。设备断开等异常会通过读取器或 `Completion` 返回。

`MirrorOptions.Backend` 可指定 `MirrorBackend.Instruments` 或 `MirrorBackend.Native`。要在自己的程序中启动本机网页服务，使用 `DisplayMirror.ServeScreenAsync(IPAddress.Loopback, 8080, password, udid, options, token)`。

## 3. 截图与录像

网页 **Screenshot** 保存 PNG。支持 MediaRecorder 和 Canvas 采集的浏览器还可以用 **Record** 和 **Stop** 保存 MP4 或 WebM。浏览器直接生成文件，不依赖 FFmpeg。请保持页面在前台，切换到后台可能降低录制帧率。单次网页录像在约 15 分钟或 256 MiB 时自动停止。请在关闭页面之前停止并保存。

```sh
imobiledevice developer core-device screen-capture screenshot screen.png --source instruments --udid UDID
imobiledevice developer core-device screen-capture record screen.mp4 --source auto --duration 10 --udid UDID
```

- `--source auto` 明确使用主机采集。旧版不带采集选项的命令保留设备端语义。主机端拒绝覆盖同名文件。只有成功完成后才会把临时文件移动至指定路径。
- SDK 和命令行的原格式截图不需要转码。PNG 和 JPEG 互转以及 H.264 MP4 录制需要带 libx264 的 FFmpeg。支持 PATH、`--ffmpeg PATH` 或 SDK 的 `ffmpeg` 参数。录像采用首帧尺寸，画面比例变化时等比缩放并留黑边。
- 省略时长可用 Ctrl+C 正常结束。SDK 可调用 `StopRecordingAsync()`。限时录像最长两小时。主机端 `--fps` 可设为 1 至 30，控制采集上限和录像时间基准。默认原生录像 30 帧/秒，Instruments 录像 10 帧/秒。源画面较慢时重复最近一帧以保持时长。

## 4. 无线投屏

```sh
imobiledevice lockdown wifi-connections --udid UDID
imobiledevice developer core-device display serve-web --connection-type wifi --udid UDID
imobiledevice developer core-device screen-capture record wifi.mp4 --connection-type wifi --duration 10 --udid UDID
```

第一条命令只查询开关。如需开启，可在连接 USB 时运行 `imobiledevice lockdown wifi-connections on --udid UDID`。结束后可用 `off` 恢复。投屏自身不会改变同步设置。使用 `--connection-type wifi` 时必须提供设备标识，只允许网络连接，核对 TLS 和设备身份，无法连接时不会改走 USB。SDK 设置 `Transport = MirrorTransport.WiFi`。

## HTTPS 与 CoreDevice 视频

网页 HEVC 播放在 8 秒内未收到可输出的首个关键帧，或之后连续 45 秒没有输出帧，服务端会结束等待。浏览器切换 MJPEG 前会按本次观看凭据请求释放会话。收到首个 RTP 包后，即使画面静止，接收端仍定时发送 RTCP 接收报告。

`display start-video-stream` 和 `display start-audio-stream` 仅把带有效负载的 RTP 包写入临时文件。若规定时间内没有收到有效包，命令失败并保留已有文件。收到 RTP 数据并不保证包含可解码的完整视频关键帧。

在 `developer core-device display serve-web` 后加 `--https` 可使用当前进程临时生成的自签名证书。浏览器会提示证书未受信任。工具不修改系统信任设置。截图流仍仅允许回环地址，输入控制同样限回环地址。服务端关闭后临时证书失效。

支持 CoreDevice HEVC 视频的设备可由浏览器 WebCodecs 直接解码，不需要主机 FFmpeg。网页在安全上下文中检查浏览器的 HEVC 支持，按关键帧开始解码。浏览器不支持或解码失败时改用 MJPEG。可加 `--mjpeg` 或设置 `DisplayViewerOptions.BrowserHevc = false` 直接选择 MJPEG，该视频转换路径需要 FFmpeg。iOS 18 的截图流保持原有方式。原生 HEVC 播放已在 macOS Chrome 上用 VideoToolbox 生成的合成样本验证，尚未用支持新版视频流的手机验证。

CoreDevice 视频模式可用 `--ltrp` 和 `--rtcp-fb` 请求长期参考帧和 RTCP 反馈，实际由设备协商。Web 端的 `--rctl` 开启逐帧回执及接收反馈，默认关闭。`--motion-idr` 会在持续运动时请求关键帧，`--compensate` 会检测右侧和底部的灰色填充并放大有效画面。两者默认开启，可用 `--no-motion-idr` 和 `--no-compensate` 分别关闭。

VNC 支持 `--decoder auto`、`--decoder av` 和仅限 macOS 的 `--decoder vt`。均通过 FFmpeg 解码，自动模式在 macOS 使用 VideoToolbox，其他平台使用软件解码。SDK 可通过 `DisplayViewerOptions` 配置。以上视频选项不适用于普通截图流。

## 性能与验证范围

在 iOS 18.7.12 上实测 1242 × 2688。macOS 原生路径 5 秒收到约 150 帧。通过 Mac 上的 TCP 转接验证了 Windows 共用的 USB 通信协议。此路径处理较大的 PNG 时实测约 1.7 帧/秒。拔线后在设置页滑动，两次无线采集约 9.5 和 9.0 帧/秒。画面内容、屏幕状态、主机性能和网络会影响实际速率，不宜据此比较两种连接的带宽。仍需在真实 Windows 电脑上验证 Apple 驱动和相同手机的端到端表现。

测试文件见 `ScreenMirrorTests.cs`。可在已配对的 USB 测试机上设置 `IMOBILEDEVICE_RUN_DEVICE_E2E=1` 和 `IMOBILEDEVICE_UDID` 后运行 `dotnet test iMobileDevice.Managed.Tests --filter FullyQualifiedName~InstrumentsMirrorsThreeFramesWithoutWritingToDisk`。此测试只在内存中核对三帧。
