## ScreenBridge @TAG@

构建提交 · Build commit `@COMMIT@`

## 简体中文

### 本版变更

- **按需发现接收端。** 打开「添加接收端」默认手输 IPv4。点击「扫描局域网」后才开始查找。结果逐台显示，可停止或重新扫描。同一接收端的多个地址合并在一行。
- **六位码配对页。** 在手输页或扫描结果中点击「匹配」，再在六个圆角方格输入等待页上的配对码。支持整串粘贴和前导零。返回保留已有 IP 或结果，配对成功直接显示该接收端的显示器。
- **已配对设备。** 可从结果列表直接打开。设备换 IP 时，用原有凭据核对后可迁移地址和继续使用原方案。扫描与配对之间若设备身份发生变化，发送端会要求重新选择。
- **安装和使用说明。** README 集中提供各平台下载、首次安装、配对截图和排障入口。

### 兼容性与验证

- 新版 Windows 发送端支持通过现有 HTTPS 接口发现明确支持六位码的 Debian、Win64 和 Android 接收端。跨网段或网络隔离时可手输 IPv4。
- 已验证 Windows 界面与 Go 回归，以及使用隔离接收代理的 TLS 发现、六位码配对、错码和独占租约。实体跨平台发现和混合 DPI 视觉检查仍待实机验收。
- Android 正式 APK 可覆盖同签名旧版。早期调试签名预览升级到正式版时需要卸载旧包、安装并重新配对。Win64 与 Android 触控仍处于预览阶段。

### 下载

- Windows 发送端安装版 `ScreenBridge-@VERSION@-Setup-x64.exe`
- Windows 绿色发送端 `ScreenBridge-@VERSION@-Windows-x64.exe`
- Win64 接收端预览 `ScreenBridge-Receiver-@VERSION@-Windows-x64-Preview.exe`
- Android 9+ ARM64 接收端 `ScreenBridge-Receiver-@VERSION@-Android-arm64.apk`
- Debian 13 amd64 接收端 `@DEBIAN_ASSET@`

## English

### Changes

- **On-demand receiver discovery.** Add receiver opens on manual IPv4 entry. Scan local network starts discovery. Results appear as they arrive, and scanning can be stopped or restarted. Multiple addresses for one receiver share a row.
- **Six-digit pairing page.** Select Match from manual entry or scan results, then enter the standby code in six rounded cells. The editor supports pasting the full code and preserves leading zeros. Back retains the IP or results. Successful pairing opens the selected receiver’s display list.
- **Previously paired receivers.** Open them directly from scan results. If a receiver changes IP addresses, the sender can update its saved address after verifying the existing credentials and retain the previous plan. If the receiver’s identity changes between discovery and pairing, the sender asks you to select it again.
- **Installation and usage guide.** The README brings together downloads, first-time setup, screenshots, and troubleshooting.

### Compatibility and verification

- The Windows sender uses the existing HTTPS interface to discover Debian, Win64, and Android receivers that advertise six-digit pairing. Manual IPv4 entry remains available across subnets or isolated networks.
- Verified Windows UI and Go regressions, plus TLS discovery, six-digit pairing, incorrect codes, and exclusive leases against an isolated receiver agent. Discovery across physical platforms and visual checks across mixed DPI displays remain pending.
- The stable Android APK can update an older release signed with the same key. Moving from an early debug-signed preview requires uninstalling the preview, installing the stable release, and pairing again. Win64 and Android touch return remain in preview.

### Downloads

- Windows sender installer `ScreenBridge-@VERSION@-Setup-x64.exe`
- Portable Windows sender `ScreenBridge-@VERSION@-Windows-x64.exe`
- Win64 receiver preview `ScreenBridge-Receiver-@VERSION@-Windows-x64-Preview.exe`
- Android 9+ ARM64 receiver `ScreenBridge-Receiver-@VERSION@-Android-arm64.apk`
- Debian 13 amd64 receiver `@DEBIAN_ASSET@`

## 校验与上游源码 · Verification and upstream source

- SHA-256 文件清单 · SHA-256 manifest `SHA256SUMS.txt`
- Ed25519 分离签名 · Detached Ed25519 signature `SHA256SUMS.txt.sig`
- 校验时，把清单和签名放在项目源码根目录，在该目录运行下方命令。工具使用仓库内置的发行公钥，验签后可将下载文件的 SHA-256 与清单比对。 · To verify, place the manifest and signature in the source checkout root and run the command below there. The tool uses the embedded release key. After verifying the signature, compare each download's SHA-256 with the manifest. [发行公钥 · Release public key](https://github.com/myucxy/ScreenBridge/blob/@TAG@/receiver/internal/updatesign/release-signing.pub)

```console
go -C receiver run ./cmd/screenbridge-sign verify -in ../SHA256SUMS.txt -sig ../SHA256SUMS.txt.sig
```

- [Moonlight Qt 6.2.0 上游发布 · Upstream release](https://github.com/moonlight-stream/moonlight-qt/releases/tag/v6.2.0) · [对应源码 · Corresponding source](https://github.com/moonlight-stream/moonlight-qt/tree/v6.2.0) · [GPL-3.0](https://github.com/moonlight-stream/moonlight-qt/blob/v6.2.0/LICENSE)
- [Android 对应源码与构建说明 · Android source and build instructions](https://github.com/myucxy/ScreenBridge/tree/@TAG@/receiver/android) · [Moonlight Android 固定源码 · Pinned Moonlight Android source](https://github.com/moonlight-stream/moonlight-android/tree/b48494cb96bff23d8886c4775cc4f39a1075495d) · [GPL-3.0](https://github.com/moonlight-stream/moonlight-android/blob/b48494cb96bff23d8886c4775cc4f39a1075495d/LICENSE.txt) · [Android 发行证书指纹 · Android signer fingerprint](https://github.com/myucxy/ScreenBridge/blob/@TAG@/receiver/android/release-signer.sha256)
