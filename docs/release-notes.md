## ScreenBridge @TAG@

构建提交 · Build commit `@COMMIT@`

## 简体中文

### 候选版变更

- 修复 Windows「接收端更新」页直接显示 Debian 包版本的问题。当前版本、可升级版本、暂存状态、安装进度和结果都使用 `v0.4.2-rc.3` 这样的发行版本。Debian 自带等待页的暂存提示也使用相同格式。系统包管理器仍显示 Debian 内部版本。
- Windows 亮屏或解锁后优先恢复正在使用的扩展屏，并取消原有的解锁固定等待。原虚拟屏、显示模式和 Sunshine 采集均验证通过时，只重开需要恢复的串流。采集、屏幕绑定或配对需要恢复时，仍执行完整重连。
- 接收端复用已开始的单屏硬件唤醒，保持各屏独立。新串流就绪后才撤下遮罩，锁定期间继续遮住画面。
- Debian、Win64 和 Android 等待页显示完整候选版本。修复 Windows 更新页把已装的同一 Debian 候选版重复提示为新版，以及 Win64 和 Android 平台后缀干扰版本比较的问题。

### 下载与升级

- `ScreenBridge-@VERSION@-Setup-x64.exe` 用于 Windows x64 主控端，包含采集组件和虚拟显示驱动。
- `ScreenBridge-Receiver-@VERSION@-Windows-x64-Preview.exe` 是 Win64 便携接收端。
- `ScreenBridge-Receiver-@VERSION@-Android-arm64.apk` 用于 Android 9 及以上的 ARM64 设备。
- `@DEBIAN_ASSET@` 用于 Debian 13 amd64 接收端，包括 Wyse 3040。

正式更新渠道继续提供当前正式版。Windows 主控端可在更新设置中启用「包含预发布测试版」。接收端候选包可从本页手动下载；已安装 `rc.1` 的 Android 设备可使用同一发行签名覆盖安装。建议同时更新主控端与接收端，以获得完整的快速唤醒行为。

### 验证范围

Windows、Go、Debian 等待界面回归以及 Android 播放版构建和 Lint 已通过。逐屏唤醒、双主机隔离和 Android 首帧相关用例通过重复竞态检测。Wyse 实机唤醒耗时、背光待机及 Android 真机联动仍待验证。AGY 因服务配额限制暂未返回独立复核结果。

## English

### Release candidate changes

- Fixed Debian package version text in the Windows receiver update panel. The installed version, available update, staged update, installation progress, and result now use release labels such as `v0.4.2-rc.3`. The Debian standby screen uses the same format for staged updates. The system package manager continues to show Debian's internal package version.
- Windows prioritizes displays in use after display-on or unlock and skips the former fixed unlock delay. When the original virtual display, mode, and Sunshine capture pass verification, only the affected stream restarts. Full reconnection remains available when capture, display binding, or pairing needs recovery.
- Each receiver output joins a hardware wake already in progress. The receiver keeps the screen covered until the new stream is ready and while Windows is locked.
- The Debian, Win64 and Android standby screens show the full candidate version. Fixed repeated update prompts for an installed Debian candidate and version comparisons affected by Win64 and Android platform suffixes.

### Downloads and upgrades

- `ScreenBridge-@VERSION@-Setup-x64.exe` installs the Windows x64 host and bundles the capture component and virtual display driver.
- `ScreenBridge-Receiver-@VERSION@-Windows-x64-Preview.exe` is the portable Win64 receiver.
- `ScreenBridge-Receiver-@VERSION@-Android-arm64.apk` supports ARM64 devices running Android 9 or later.
- `@DEBIAN_ASSET@` is the Debian 13 amd64 receiver package, including support for the Wyse 3040.

The stable update channel continues to serve the current stable release. Windows hosts can enable **Include pre-release builds** in update settings. Receiver candidates are available for manual download here. The Android APK can install over `rc.1` with the same signing certificate. Update both the host and receiver for the full fast-wake behavior.

### Verification scope

Windows, Go, and Debian standby UI regressions passed, along with the Android playback build and Lint. Repeated race-detector runs passed for per-output wake, multi-host isolation, and the Android first-frame path. Wyse wake latency, backlight standby, and Android device testing are pending. AGY returned no independent review result due to service quota limits.

## 校验与上游源码 · Verification and upstream source

- SHA-256 文件清单 · SHA-256 manifest `SHA256SUMS.txt`
- Ed25519 分离签名 · Detached Ed25519 signature `SHA256SUMS.txt.sig`
- 将清单和签名放入源码根目录并执行下方命令，验签后比对下载文件的 SHA-256。 · Place the manifest and signature in the source checkout root, run the command below and compare each download's SHA-256 with the verified manifest. [发行公钥 · Release public key](https://github.com/myucxy/ScreenBridge/blob/@TAG@/receiver/internal/updatesign/release-signing.pub)

```console
go -C receiver run ./cmd/screenbridge-sign verify -in ../SHA256SUMS.txt -sig ../SHA256SUMS.txt.sig
```

- [Moonlight Qt 6.2.0 上游发布 · Upstream release](https://github.com/moonlight-stream/moonlight-qt/releases/tag/v6.2.0) · [对应源码 · Corresponding source](https://github.com/moonlight-stream/moonlight-qt/tree/v6.2.0) · [GPL-3.0](https://github.com/moonlight-stream/moonlight-qt/blob/v6.2.0/LICENSE)
- [Android 对应源码与构建说明 · Android source and build instructions](https://github.com/myucxy/ScreenBridge/tree/@TAG@/receiver/android) · [Moonlight Android 固定源码 · Pinned Moonlight Android source](https://github.com/moonlight-stream/moonlight-android/tree/b48494cb96bff23d8886c4775cc4f39a1075495d) · [GPL-3.0](https://github.com/moonlight-stream/moonlight-android/blob/b48494cb96bff23d8886c4775cc4f39a1075495d/LICENSE.txt) · [Android 发行证书指纹 · Android signer fingerprint](https://github.com/myucxy/ScreenBridge/blob/@TAG@/receiver/android/release-signer.sha256)
