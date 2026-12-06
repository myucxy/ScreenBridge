## ScreenBridge @TAG@

构建提交 · Build commit `@COMMIT@`

## 简体中文

### 功能与验证范围

- Windows 发送端使用 IPv4 和六位配对码添加接收端。一个接收端可保存多台电脑的配对，同一时间由一台电脑使用。
- Debian 接收端为各物理输出显示独立等待页，主屏列出实际分辨率和刷新率。配对码显示在等待页的电脑图标内。
- Win64 接收端采用与 Wyse 相同的等待页布局，全屏和窗口模式都显示右侧配对码、局域网 IPv4 和各屏的实际输出。
- Windows 发送端支持三页签设置、跨屏 DPI 缩放和签名更新。更新功能在安装前验证 `SHA256SUMS.txt.sig`。
- Win64 接收端预览已验证等待页、控制配对、租约交接和 Moonlight 视频配对请求。两台实体 Windows 电脑之间的实际视频上屏尚待验收。自动编解码切换、远程输入、Android APK 和 Linux ARM64 图形接收包尚未交付。

### 下载

- **Windows 发送端安装版** `ScreenBridge-@VERSION@-Setup-x64.exe`，支持自定义安装路径、快捷方式和可选的登录启动。
- **Windows 绿色发送端** `ScreenBridge-@VERSION@-Windows-x64.exe`，内置 .NET 运行时、Sunshine 和虚拟显示驱动。
- **Win64 绿色接收端预览** `ScreenBridge-Receiver-@VERSION@-Windows-x64-Preview.exe`，内置 Moonlight Qt 6.2.0。直接运行即可从可信局域网配对，单活动主屏可联调 H.264 播放。`--loopback` 仅允许本机连接，`--pair-only` 关闭播放。若发送端连不上，请检查接收机可信专用网络的 TCP `47995` 入站权限。
- **Debian 13 amd64 接收端** `@DEBIAN_ASSET@`，包含接收服务、等待页及更新组件。内置定制播放器的构建支持逐屏串流。

## English

### Features and verification scope

- Add a receiver from the Windows sender using its IPv4 address and six-digit pairing code. A receiver can remember multiple computers, with one active computer at a time.
- The Debian receiver places an independent standby page on each physical output. The main display lists current resolutions and refresh rates. The monitor graphic shows the pairing code.
- The Win64 receiver uses the Wyse standby layout in fullscreen and windowed modes, with the code in the monitor graphic, the LAN IPv4 address, and each display's current mode.
- The Windows sender includes a three-tab Settings window, per-monitor DPI scaling, and signed updates. The updater verifies `SHA256SUMS.txt.sig` before installation.
- The Win64 receiver preview has been tested for standby, control pairing, lease handoff, and the Moonlight video pairing request. Video presentation between two physical Windows PCs still needs validation. Automatic codec switching, remote input, the Android APK, and a Linux ARM64 graphical receiver package are pending.

### Downloads

- **Windows sender installer** `ScreenBridge-@VERSION@-Setup-x64.exe` supports a custom installation path, shortcuts, and optional launch at sign-in.
- **Portable Windows sender** `ScreenBridge-@VERSION@-Windows-x64.exe` bundles the .NET runtime, Sunshine, and the virtual display driver.
- **Portable Win64 receiver preview** `ScreenBridge-Receiver-@VERSION@-Windows-x64-Preview.exe` bundles Moonlight Qt 6.2.0. Run it to pair on a trusted LAN and test H.264 playback with one active primary monitor. `--loopback` limits connections to the same computer and `--pair-only` disables playback. If the sender cannot connect, check inbound TCP `47995` on the receiver's trusted private network.
- **Debian 13 amd64 receiver** `@DEBIAN_ASSET@` includes the receiver service, standby screen, and updater. Builds with the bundled patched player support per-display streaming.

## 校验与上游源码 · Verification and upstream source

- SHA-256 文件清单 · SHA-256 manifest `SHA256SUMS.txt`
- Ed25519 分离签名 · Detached Ed25519 signature `SHA256SUMS.txt.sig`
- [Moonlight Qt 6.2.0 上游发布 · Upstream release](https://github.com/moonlight-stream/moonlight-qt/releases/tag/v6.2.0) · [对应源码 · Corresponding source](https://github.com/moonlight-stream/moonlight-qt/tree/v6.2.0) · [GPL-3.0](https://github.com/moonlight-stream/moonlight-qt/blob/v6.2.0/LICENSE)
