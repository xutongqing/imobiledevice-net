# iMobileDevice.Managed.RemotePairing

可选的 .NET 8 扩展包，使用 Bouncy Castle 提供 Wi-Fi PIN 配对和已配对设备的 RemotePairing TCP 隧道。普通 USB 和已有 Lockdown 记录的 Wi-Fi 会话只需要主包。

```csharp
using iMobileDevice.Managed.RemotePairing;
using iMobileDevice.Managed.Tunnel;

await using var tunnel = await RsdTunnel.OpenPreferredAsync(udid,
    new RsdTunnelOptions { RemotePairing = RemotePairingTransport.ConnectAsync }, token);
Console.WriteLine(tunnel.Rsd.ProductType);
```

RemotePairing 需要已有的远程配对记录。可在可信 USB 连接上使用 `imobiledevice lockdown remotepairing --pair --udid UDID` 建立记录。设备需要广播可达的 RemotePairing 服务并支持 TCP 传输。首次 Lockdown PIN 配对可将 `new WirelessPairingOptions(new WirelessPairingCrypto(), readPin)` 传给 `LockdownClient.ConnectPairedTcpAsync`，其中 `readPin` 是接收取消令牌并返回用户输入的 PIN 的异步函数。请勿记录 PIN 和配对密钥。
