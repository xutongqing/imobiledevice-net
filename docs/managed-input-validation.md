# 无线隧道、原生输入与投屏验收

## 使用范围

下面的示例假定已安装 `imobiledevice` 命令行工具。从仓库运行时，将 `imobiledevice` 替换为 `dotnet run -c Release --project iMobileDevice.Tools --`。请将 `DEVICE_ID` 换成已配对测试设备的标识。控制和输入命令会实际操作前台应用。

### 连接已配对设备

```sh
imobiledevice remote browse
imobiledevice remote start-tunnel --connection-type wifi --protocol tcp --udid DEVICE_ID --script-mode
imobiledevice remote tunneld --connection-type wifi --udid DEVICE_ID
```

后两条命令任选其一。单次隧道将 RSD 地址和端口写到标准输出。常驻服务默认在 `http://127.0.0.1:49151/` 列出活动隧道，断线后重新发现指定设备。Wi-Fi 常驻模式要求显式指定设备，重连时会核对配对记录标识。启动系统隧道需要[宿主网络权限及驱动](../README.md)。对不同连接使用相应的 `--connection-type`。

| 选项 | 条件 |
| --- | --- |
| `usb`（默认） | 默认通过 USB 和 Lockdown 打开 CoreDeviceProxy。旧版 USB RSD 可指定 [QUIC 和配对控制通道](managed-command-validation.md) |
| `network` | usbmux 已列出设备的网络连接 |
| `wifi` | 同网 Bonjour、支持 TCP 的 RemotePairing 服务、已保存包含设备公钥的 PIN 配对记录 |

Wi-Fi 先用已保存的配对身份验证对端，再协商 TCP 监听器和 TLS 预共享密钥。缺少设备公钥、签名验证失败或出现多个候选设备时不会降级到未验证的连接。旧记录缺少公钥时需要在设备端确认后重新执行 `remote pair`。对支持 QUIC 的旧版 Wi-Fi 设备，可选用 [libquiche 传输](managed-command-validation.md)。协议参考[固定版本的 RemotePairing 与 TCP 隧道实现](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/remote/tunnel_service.py)。

### 触摸和键盘

设备需支持 CoreDevice 的视频服务和 Universal HID。当前视频入口要求 iOS 27 或更高版本。命令复用同一个活动媒体会话，无需启动 WDA。触摸使用 0 到 65535 的归一化坐标，原点在左上方。`swipe` 只移动指针，连续触摸请用 `drag`。

```sh
imobiledevice developer core-device universal-hid-service tap 32768 32768 --udid DEVICE_ID
imobiledevice developer core-device universal-hid-service drag 32000 52000 32000 9000 --steps 30 --duration 0.6 --udid DEVICE_ID
imobiledevice developer core-device universal-hid-service multi-tap 10000 30000 50000 30000 --udid DEVICE_ID
imobiledevice developer core-device universal-hid-service multi-drag 10000 30000 20000 30000 50000 30000 40000 30000 --udid DEVICE_ID
imobiledevice developer core-device universal-hid-service swipe 0 0 400 200 --udid DEVICE_ID
imobiledevice developer core-device universal-hid-service type "Test" --udid DEVICE_ID
imobiledevice developer core-device universal-hid-service key backspace --count 4 --udid DEVICE_ID
imobiledevice developer core-device universal-hid-service session --script gestures.txt --udid DEVICE_ID
```

多指操作接受 1 到 5 组坐标，拖动时每组依次写起点和终点。`type` 使用美式键盘的可打印 ASCII、回车和制表符。脚本也可从标准输入读取，执行前先检查全部行。示例 `gestures.txt` 如下。

```text
# 时间单位为秒
tap 32768 32768
sleep 0.3
drag 30000 40000 30000 20000 20 0.5
move 100 200
swipe 100 200 350 400
```

### 本机投屏

```sh
imobiledevice developer core-device display serve-web --udid DEVICE_ID
imobiledevice developer core-device display serve-vnc --control --udid DEVICE_ID
```

需要 PATH 中有支持 HEVC 的 FFmpeg。浏览器默认使用 `http://127.0.0.1:8080/`，VNC 默认使用 `127.0.0.1:5901`。两者默认只读，追加 `--control` 后才转发单指触摸和键盘，控制模式只允许绑定回环地址。浏览器输入要求与当前视频会话匹配的令牌和同源请求。共享主机上可另设 `--password`。暂不转发音频和剪贴板。协议参考[上游 HID 报告及键盘注册](https://github.com/doronz88/pymobiledevice3/blob/9d54c30ed2a37c761ec43dbdb9eeaaa613daecb2/pymobiledevice3/remote/core_device/hid_service.py)。

## 2026-12-12 验证范围

| 环境 | 验证结果 |
| --- | --- |
| macOS arm64、.NET SDK 8.0.428 | Release 解决方案构建通过。离线测试覆盖备份裁剪、RSD 选机、固件缓存、模拟配对、TLS 隧道、HID 报告、投屏输入权限和断开释放 |
| 同一台 Mac，已配对的 iOS 18.7.12 USB 设备 | 两组只读常用服务、三组 DVT 进程监测及一组 RSD 截图共 6 项通过。另验证 AFC 读取设备信息和根目录。真机回包确认 Installation Proxy 使用 `LookupResult.CapabilitiesMatch` |
| Windows、Linux | 本轮通过 GitHub 托管运行器执行跨平台构建和离线测试，真机验收仍需对应宿主 |
| Wi-Fi 与 iOS 27+ | 模拟对端已覆盖配对验证、TLS 传输和输入报告。仍需在对应设备确认真实路由、长连接、屏幕映射、输入效果和断线重连 |

使用单台已信任、已解锁且开发者服务可用的测试设备。只读验收时在测试进程中设置 `IMOBILEDEVICE_RUN_DEVICE_E2E=1` 并清除 `IMOBILEDEVICE_SCREENSHOT_OUT`。限定下面的筛选条件，其余两项真机测试会在设备上创建临时文件。含设备标识、日志及截图的输出不得随源码发布。

```sh
dotnet test iMobileDevice.Managed.Tests -c Release --filter "FullyQualifiedName~ReadOnlyE2EWorksOnRealDevice|FullyQualifiedName~DvtProcessMonitorE2ETests|FullyQualifiedName~PureManagedCoreDeviceTunnelRsdAndDvtScreenshotWorks"
```

真机验收未执行备份恢复、刷机、安装或设备输入。不同系统版本请单独记录结果。
