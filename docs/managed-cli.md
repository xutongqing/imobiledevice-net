# Managed 命令行

在仓库根目录执行 `dotnet run --project iMobileDevice.Tools -- --help` 查看命令、位置参数和选项。下文用 `imobiledevice` 代指安装后的命令。全局选项 `--udid UDID` 放在命令后。跨平台测试逐行检查[上游基线](managed-parity.md)的命令路径和参数解析。选项、输出格式和平台依赖可能与 Python 工具不同。

## 设备和文件

```sh
imobiledevice version
imobiledevice usbmux list --usb
imobiledevice lockdown get --key ProductVersion --udid UDID
imobiledevice diagnostics mg ProductType ProductVersion
imobiledevice afc ls /DCIM --depth 2
imobiledevice apps list --type User --calculate-sizes
imobiledevice apps pull com.example.demo report.txt ./report.txt --documents
imobiledevice backup2 info ./backups
imobiledevice backup2 extract HomeDomain Library/Preferences/example.plist ./backups --output ./example.plist
imobiledevice crash parse-latest --match Demo --count 2
imobiledevice syslog live --process-name Demo --no-debug --format json
imobiledevice processes pgrep Demo
imobiledevice developer dvt proclist --rsd HOST PORT
imobiledevice notification observe com.apple.mobile.application_installed
imobiledevice springboard state get
imobiledevice provision list
imobiledevice profile list
```

- `afc rm` 和 `apps rm` 递归删除目标。`--documents` 将相对路径限定到应用的 Documents。`crash pull OUT [REMOTE] --erase` 仅在整批下载成功后删除已下载文件。`crash clear` 不带过滤条件时清理全部报告。
- `backup2 encryption` 不带参数只读状态。修改加密及更改密码时注意命令行历史和进程参数的可见性。`backup2 extract` 拒绝覆盖现有输出。
- `profile erase-device` 和 `backup2 erase-device` 都会抹除设备，必须同时提供 `--udid UDID` 和 `--confirm-erase`。配置管理中的受监督操作要求 `--keybag PEM`，设备会验证监管身份。妥善保管监管凭据与授权令牌。
- `notification observe-all` 订阅 SDK 的已知通知名。可用 `--names FILE` 追加固件相关的通知列表，每行一个。`syslog live` 支持文本和逐行 JSON，按 Ctrl+C 停止。
- 连接设备的操作可能弹出配对请求。设备控制、安装、修改配置和删除数据的命令请仅用于已授权的目标。自动化回归使用本地模拟数据。
