## ScreenBridge @TAG@

构建提交 · Build commit `@COMMIT@`

## 简体中文

### 本版变更与验证范围

- Win64 接收端的中英文等待页现在会显示 `Ctrl+Alt+Shift+M` 最小化和 `Ctrl+Alt+Shift+Q` 退出。等待页获得焦点时可使用这两个快捷键，退出时先确认。串流期间由 Moonlight 处理其自身快捷键。
- 已配对的 Win64 接收端即使暂时无法播放，Windows 发送端也会列出检测到的显示器、当前分辨率和刷新率，并说明连接受限的原因。检测到兼容的显示配置后会自动刷新，无需重新配对。
- 本机通过中英文等待页、最小化和退出确认测试，以及配对、租约独占与续期测试。旧版和新版控制接口的模拟测试覆盖了三屏含 4K 主屏、只读详情，以及切换至单屏 1080p 后恢复可连接状态。
- Win64 播放继续以预览版提供。内置播放器就绪时，H.264 播放联调需要一块活动主屏、640 × 480 至 2560 × 1440 的偶数像素尺寸及 24–75 Hz 刷新率。两台物理 Windows 电脑之间的实际视频尚待验证。

### 下载

- **Windows 发送端安装版** `ScreenBridge-@VERSION@-Setup-x64.exe`，支持自定义安装路径、快捷方式和可选的登录启动。
- **Windows 绿色发送端** `ScreenBridge-@VERSION@-Windows-x64.exe`，内置 .NET 运行时、Sunshine 和虚拟显示驱动。
- **Win64 绿色接收端预览** `ScreenBridge-Receiver-@VERSION@-Windows-x64-Preview.exe`，内置 Moonlight Qt 6.2.0。直接运行即可从可信局域网配对，单活动主屏可联调 H.264 播放。`--loopback` 仅允许本机连接，`--pair-only` 关闭播放。若发送端连不上，请检查接收机可信专用网络的 TCP `47995` 入站权限。
- **Debian 13 amd64 接收端** `@DEBIAN_ASSET@`，包含接收服务、等待页、更新组件和独立逐屏串流所用的修补版 Moonlight。

## English

### Changes and verification scope

- The Win64 receiver's Chinese and English standby pages now show `Ctrl+Alt+Shift+M` to minimize and `Ctrl+Alt+Shift+Q` to exit. The shortcuts work while the standby page is focused, and exit prompts for confirmation. Moonlight handles its own shortcuts during streaming.
- When a paired Win64 receiver cannot play, the Windows sender still lists detected displays, their current resolutions and refresh rates, and the reason playback is unavailable. The list refreshes when a compatible configuration is detected and retains pairing.
- Local tests covered both standby languages, minimization, the exit confirmation, pairing, and exclusive lease acquisition and renewal. Simulated responses from both control protocol versions covered three displays with a 4K primary, read-only details, and recovery after switching to a single 1080p display.
- Win64 playback remains a preview. With the bundled player ready, H.264 playback testing requires one active primary display at 24–75 Hz with even pixel dimensions from 640 × 480 to 2560 × 1440. Video presentation between two physical Windows PCs still needs validation.

### Downloads

- **Windows sender installer** `ScreenBridge-@VERSION@-Setup-x64.exe` supports a custom installation path, shortcuts, and optional launch at sign-in.
- **Portable Windows sender** `ScreenBridge-@VERSION@-Windows-x64.exe` bundles the .NET runtime, Sunshine, and the virtual display driver.
- **Portable Win64 receiver preview** `ScreenBridge-Receiver-@VERSION@-Windows-x64-Preview.exe` bundles Moonlight Qt 6.2.0. Run it to pair on a trusted LAN and test H.264 playback with one active primary monitor. `--loopback` limits connections to the same computer and `--pair-only` disables playback. If the sender cannot connect, check inbound TCP `47995` on the receiver's trusted private network.
- **Debian 13 amd64 receiver** `@DEBIAN_ASSET@` includes the receiver service, standby screen, updater, and the patched Moonlight player for independent per-display streaming.

## 校验与上游源码 · Verification and upstream source

- SHA-256 文件清单 · SHA-256 manifest `SHA256SUMS.txt`
- Ed25519 分离签名 · Detached Ed25519 signature `SHA256SUMS.txt.sig`
- 校验时，把清单和签名放在项目源码根目录，在该目录运行下方命令。工具使用仓库内置的发行公钥，验签后可将下载文件的 SHA-256 与清单比对。 · To verify, place the manifest and signature in the source checkout root and run the command below there. The tool uses the embedded release key. After verifying the signature, compare each download's SHA-256 with the manifest. [发行公钥 · Release public key](https://github.com/myucxy/ScreenBridge/blob/@TAG@/receiver/internal/updatesign/release-signing.pub)

```console
go -C receiver run ./cmd/screenbridge-sign verify -in ../SHA256SUMS.txt -sig ../SHA256SUMS.txt.sig
```

- [Moonlight Qt 6.2.0 上游发布 · Upstream release](https://github.com/moonlight-stream/moonlight-qt/releases/tag/v6.2.0) · [对应源码 · Corresponding source](https://github.com/moonlight-stream/moonlight-qt/tree/v6.2.0) · [GPL-3.0](https://github.com/moonlight-stream/moonlight-qt/blob/v6.2.0/LICENSE)
