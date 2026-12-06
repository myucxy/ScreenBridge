## ScreenBridge @TAG@

构建提交 · Build commit `@COMMIT@`

## 简体中文

### 本版变更与验证范围

- **Android 接收端首次随正式版发布。** 支持 Android 9 及以上的 ARM64 设备、局域网六位码配对、单屏 H.264 播放预览和中英文等待页。
- **横竖屏可锁定。** 在等待页「当前显示器」下方选择横屏或竖屏，重启后会保留选择。部分大屏、电视或多窗口环境由系统决定实际方向，接收端会报告真实尺寸。
- **播放验证。** 此前已在 Android 手机验证 `1920 × 1080 @ 60 Hz` 横屏首帧和串流状态。方向选择、锁定和重新打开后恢复已通过模拟器验证。竖屏实机播放和触控回传待验收。
- **首次从调试预览切换到正式包。** `preview1` 至 `preview6` 需要先卸载旧包，再安装本版并重新配对。后续正式版使用相同发行签名，可覆盖升级。

### 下载

- **Windows 发送端安装版（推荐）** `ScreenBridge-@VERSION@-Setup-x64.exe`：内置 `{app}\deps\`（Sunshine + 签名版 MttVDD 虚拟显示驱动），首次安装自动部署驱动、采集服务与局域网防火墙，支持自定义路径、快捷方式与开机自启。
- **Windows 绿色发送端** `ScreenBridge-@VERSION@-Windows-x64.exe`：单文件离线一体包，内置 .NET 运行时、Sunshine 与虚拟显示驱动（亦用于应用内一键自更新）。
- **Win64 绿色接收端预览** `ScreenBridge-Receiver-@VERSION@-Windows-x64-Preview.exe`：内置 Moonlight Qt 6.2.0，默认支持最高 3840 × 2160 偶数分辨率与 24–75 Hz（含 Windows 59 Hz）单活动主屏预览播放。
- **Android ARM64 接收端** `ScreenBridge-Receiver-@VERSION@-Android-arm64.apk`，需要 Android 9 或以上版本，内置 Moonlight Android v12.2。
- **Debian 13 amd64 接收端** `@DEBIAN_ASSET@`：包含接收服务、等待页、更新组件、独立逐屏串流所用的修补版 Moonlight，以及 AirPlay / 安卓 DLNA 多屏空闲优先投屏支持。

## English

### Changes and verification scope

- **First Android receiver in the stable release.** Supports ARM64 devices on Android 9 or later, six-digit LAN pairing, a single-display H.264 playback preview, and a Chinese and English standby screen.
- **Lock landscape or portrait.** Choose the orientation under Current display. The selection is restored on launch. Some large displays, TVs, and multi-window environments keep the system orientation. The receiver reports the actual dimensions.
- **Playback verification.** A physical Android phone previously confirmed the first frame and streaming status at the `1920 × 1080 @ 60 Hz` landscape profile. An emulator verified selecting and locking the orientation and restoring it on launch. Physical portrait playback and remote touch input are pending.
- **Moving from a debug preview to the stable APK.** Uninstall `preview1` through `preview6`, install this release, and pair again. Subsequent stable APKs use the same release signer and can be installed as updates.

### Downloads

- **Windows sender installer (recommended)** `ScreenBridge-@VERSION@-Setup-x64.exe`: Bundles `{app}\deps\` (Sunshine + signed MttVDD virtual display driver), automatically prepares the driver, capture service, and LAN firewall on first install, and supports custom install directory, shortcuts, and sign-in autostart.
- **Portable Windows sender** `ScreenBridge-@VERSION@-Windows-x64.exe`: Self-contained all-in-one executable bundling .NET runtime, Sunshine, and virtual display driver (also used by in-app self-update).
- **Portable Win64 receiver preview** `ScreenBridge-Receiver-@VERSION@-Windows-x64-Preview.exe`: Bundles Moonlight Qt 6.2.0 and supports single active primary monitor preview playback up to 3840 × 2160 (even dimensions, 24–75 Hz including Windows 59 Hz).
- **Android ARM64 receiver** `ScreenBridge-Receiver-@VERSION@-Android-arm64.apk` requires Android 9 or later and includes Moonlight Android v12.2.
- **Debian 13 amd64 receiver** `@DEBIAN_ASSET@`: Includes the receiver service, standby screen, updater, patched Moonlight player for independent per-display streaming, and AirPlay / Android DLNA idle-first casting support.

## 校验与上游源码 · Verification and upstream source

- SHA-256 文件清单 · SHA-256 manifest `SHA256SUMS.txt`
- Ed25519 分离签名 · Detached Ed25519 signature `SHA256SUMS.txt.sig`
- 校验时，把清单和签名放在项目源码根目录，在该目录运行下方命令。工具使用仓库内置的发行公钥，验签后可将下载文件的 SHA-256 与清单比对。 · To verify, place the manifest and signature in the source checkout root and run the command below there. The tool uses the embedded release key. After verifying the signature, compare each download's SHA-256 with the manifest. [发行公钥 · Release public key](https://github.com/myucxy/ScreenBridge/blob/@TAG@/receiver/internal/updatesign/release-signing.pub)

```console
go -C receiver run ./cmd/screenbridge-sign verify -in ../SHA256SUMS.txt -sig ../SHA256SUMS.txt.sig
```

- [Moonlight Qt 6.2.0 上游发布 · Upstream release](https://github.com/moonlight-stream/moonlight-qt/releases/tag/v6.2.0) · [对应源码 · Corresponding source](https://github.com/moonlight-stream/moonlight-qt/tree/v6.2.0) · [GPL-3.0](https://github.com/moonlight-stream/moonlight-qt/blob/v6.2.0/LICENSE)
- [Android 对应源码与构建说明 · Android source and build instructions](https://github.com/myucxy/ScreenBridge/tree/@TAG@/receiver/android) · [Moonlight Android 固定源码 · Pinned Moonlight Android source](https://github.com/moonlight-stream/moonlight-android/tree/b48494cb96bff23d8886c4775cc4f39a1075495d) · [GPL-3.0](https://github.com/moonlight-stream/moonlight-android/blob/b48494cb96bff23d8886c4775cc4f39a1075495d/LICENSE.txt) · [Android 发行证书指纹 · Android signer fingerprint](https://github.com/myucxy/ScreenBridge/blob/@TAG@/receiver/android/release-signer.sha256)
