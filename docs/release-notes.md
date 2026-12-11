## ScreenBridge @TAG@

构建提交 · Build commit `@COMMIT@`

## 简体中文

### 本版变更

- Debian 13/Xorg 和 Win64 全屏接收端新增分区播放预览。一块物理屏最多显示两块独立的 Windows 扩展屏。Debian 随包提供支持区域定位的 Moonlight 播放器，Win64 按物理像素限制每路播放器窗口的位置和尺寸。
- Windows 控制端按接收端能力验证所选区域的尺寸、帧率和资源预算。继续支持自定义比例、实时预览、九宫格合并和单独保存草稿。
- Android 延续双区播放和分区触控。Debian 和 Win64 分区模式本版提供视频播放，整屏触控继续走原有路径。

### 下载与升级

- `ScreenBridge-@VERSION@-Setup-x64.exe` 用于 Windows x64 主控端，包含采集组件和虚拟显示驱动。
- `ScreenBridge-Receiver-@VERSION@-Windows-x64-Preview.exe` 是 Win64 便携接收端。
- `ScreenBridge-Receiver-@VERSION@-Android-arm64.apk` 用于 Android 9 及以上的 ARM64 设备。
- `@DEBIAN_ASSET@` 用于 Debian 13 amd64 接收端，包括 Wyse 3040。

这是预发布版，可从本页手动下载安装。请使用本版 Windows 控制端与对应接收端测试桌面双区串流。已经通过双区联测的小米 6 调试包可以继续使用。发行版 Android APK 可覆盖同一应用 ID、同发行证书的早期版本。

### 验证范围

本地回归验证覆盖布局几何、分区路由、资源准入和窗口放置确认。此前小米 6 已验证双区串流、分区触控路由、单区停止和切回整屏。Debian 和 Win64 的实机双区串流、稳定帧率、锁屏恢复与 Windows 自定义虚拟屏模式仍待验收。

## English

### Changes

- Debian 13/Xorg and full-screen Win64 receivers add a split-playback preview. One physical panel can show up to two independent Windows extended displays. The Debian package includes a region-capable Moonlight player. The Win64 receiver bounds each player window in physical pixels.
- The Windows controller checks the selected regions against the receiver's size, frame-rate, and resource limits. Custom ratios, live preview, rectangular merges on a 3 × 3 grid, and separately saved drafts remain available.
- Android retains dual-region playback and per-region touch. Debian and Win64 split mode provides video playback. Full-screen touch continues to use the existing path.

### Downloads and upgrades

- `ScreenBridge-@VERSION@-Setup-x64.exe` installs the Windows x64 host and bundles the capture component and virtual display driver.
- `ScreenBridge-Receiver-@VERSION@-Windows-x64-Preview.exe` is the portable Win64 receiver.
- `ScreenBridge-Receiver-@VERSION@-Android-arm64.apk` supports ARM64 devices running Android 9 or later.
- `@DEBIAN_ASSET@` is the Debian 13 amd64 receiver package, including support for the Wyse 3040.

Download and install this prerelease manually from this page. Use the Windows controller and matching receiver from this release to test desktop split playback. The previously tested Mi 6 debug APK remains usable. The Android release APK can upgrade earlier builds with the same application ID and release certificate.

### Verification scope

Local regression checks cover layout geometry, region routing, resource admission, and window-placement acknowledgement. Previous Mi 6 testing covered dual-region streaming, per-region touch routing, stopping one region, and returning to full-screen playback. Debian and Win64 still need device testing for dual-region playback, sustained frame rates, lock-screen recovery, and custom Windows virtual display modes.

## 校验与上游源码 · Verification and upstream source

- SHA-256 文件清单 · SHA-256 manifest `SHA256SUMS.txt`
- Ed25519 分离签名 · Detached Ed25519 signature `SHA256SUMS.txt.sig`
- 将清单和签名放入源码根目录并执行下方命令，验签后比对下载文件的 SHA-256。 · Place the manifest and signature in the source checkout root, run the command below and compare each download's SHA-256 with the verified manifest. [发行公钥 · Release public key](https://github.com/myucxy/ScreenBridge/blob/@TAG@/receiver/internal/updatesign/release-signing.pub)

```console
go -C receiver run ./cmd/screenbridge-sign verify -in ../SHA256SUMS.txt -sig ../SHA256SUMS.txt.sig
```

- [Moonlight Qt 6.2.0 上游发布 · Upstream release](https://github.com/moonlight-stream/moonlight-qt/releases/tag/v6.2.0) · [对应源码 · Corresponding source](https://github.com/moonlight-stream/moonlight-qt/tree/v6.2.0) · [GPL-3.0](https://github.com/moonlight-stream/moonlight-qt/blob/v6.2.0/LICENSE)
- [Android 对应源码与构建说明 · Android source and build instructions](https://github.com/myucxy/ScreenBridge/tree/@TAG@/receiver/android) · [Moonlight Android 固定源码 · Pinned Moonlight Android source](https://github.com/moonlight-stream/moonlight-android/tree/b48494cb96bff23d8886c4775cc4f39a1075495d) · [GPL-3.0](https://github.com/moonlight-stream/moonlight-android/blob/b48494cb96bff23d8886c4775cc4f39a1075495d/LICENSE.txt) · [Android 发行证书指纹 · Android signer fingerprint](https://github.com/myucxy/ScreenBridge/blob/@TAG@/receiver/android/release-signer.sha256)
