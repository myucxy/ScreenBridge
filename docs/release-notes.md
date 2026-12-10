## ScreenBridge @TAG@

构建提交 · Build commit `@COMMIT@`

## 简体中文

### 本版变更

- Windows 控制端新增「显示拆分」。支持左右和上下双区、自定义行列比例、拖动分割线，以及在九宫格里合并矩形区域。预览随修改更新，草稿可单独保存。
- 兼容的 Android 接收端可在同一块物理屏上播放最多两路独立 Windows 扩展屏。可选 30、45、60 fps 的串流上限，两路共享 20 Mbps 码率预算。Debian 和 Win64 接收端支持拆分布局预览，播放使用整屏模式。
- 修复「布局预设」所在设置行底边被裁切的问题。三个下拉框都按控件需要的高度排版。

### 下载与升级

- `ScreenBridge-@VERSION@-Setup-x64.exe` 用于 Windows x64 主控端，包含采集组件和虚拟显示驱动。
- `ScreenBridge-Receiver-@VERSION@-Windows-x64-Preview.exe` 是 Win64 便携接收端。
- `ScreenBridge-Receiver-@VERSION@-Android-arm64.apk` 用于 Android 9 及以上的 ARM64 设备。
- `@DEBIAN_ASSET@` 用于 Debian 13 amd64 接收端，包括 Wyse 3040。

这是预发布版，可从本页手动下载安装。体验实际双区串流需要同时更新 Windows 控制端和 Android 接收端。Android APK 使用现有发行证书签名，可覆盖此前同签名的正式版。

### 验证范围

本机验证了宽、窄窗口的下拉框，以及小米 6 上的双区串流、分区触控路由、单区停止和切回整屏。小米 6 双路离屏解码测试中，30 和 45 fps 接近目标帧率，60 fps 出现明显丢帧。自定义 Windows 虚拟显示模式和更多 Android 机型仍待实测。AGY 因服务配额限制未返回本次下拉框改动的独立复核结果。

## English

### Changes

- The Windows controller adds Display split with side-by-side and stacked presets, custom row and column ratios, draggable dividers, and rectangular merges on a 3 × 3 grid. The preview updates as you edit, and you can save drafts separately.
- Compatible Android receivers can show up to two independent Windows extended displays on one physical panel. You can cap streaming at 30, 45, or 60 fps, and both streams share a 20 Mbps bitrate budget. Debian and Win64 receivers can preview split layouts and use full-screen playback.
- Fixed clipping at the bottom of the layout preset row. All three dropdowns now use their preferred height.

### Downloads and upgrades

- `ScreenBridge-@VERSION@-Setup-x64.exe` installs the Windows x64 host and bundles the capture component and virtual display driver.
- `ScreenBridge-Receiver-@VERSION@-Windows-x64-Preview.exe` is the portable Win64 receiver.
- `ScreenBridge-Receiver-@VERSION@-Android-arm64.apk` supports ARM64 devices running Android 9 or later.
- `@DEBIAN_ASSET@` is the Debian 13 amd64 receiver package, including support for the Wyse 3040.

Download and install this prerelease manually from this page. Update both the Windows controller and Android receiver for split streaming. The Android APK uses the existing release certificate and can install over earlier stable builds signed with that certificate.

### Verification scope

Local checks covered the dropdowns at wide and narrow window widths, along with dual-region streaming on a Xiaomi Mi 6, per-region touch routing, stopping one region, and returning to full-screen playback. In off-screen dual-decoder tests on the Mi 6, 30 and 45 fps were close to target and 60 fps dropped noticeably more frames. Custom Windows virtual display modes and additional Android devices still need device testing. AGY did not return an independent review of the dropdown fix due to service quota limits.

## 校验与上游源码 · Verification and upstream source

- SHA-256 文件清单 · SHA-256 manifest `SHA256SUMS.txt`
- Ed25519 分离签名 · Detached Ed25519 signature `SHA256SUMS.txt.sig`
- 将清单和签名放入源码根目录并执行下方命令，验签后比对下载文件的 SHA-256。 · Place the manifest and signature in the source checkout root, run the command below and compare each download's SHA-256 with the verified manifest. [发行公钥 · Release public key](https://github.com/myucxy/ScreenBridge/blob/@TAG@/receiver/internal/updatesign/release-signing.pub)

```console
go -C receiver run ./cmd/screenbridge-sign verify -in ../SHA256SUMS.txt -sig ../SHA256SUMS.txt.sig
```

- [Moonlight Qt 6.2.0 上游发布 · Upstream release](https://github.com/moonlight-stream/moonlight-qt/releases/tag/v6.2.0) · [对应源码 · Corresponding source](https://github.com/moonlight-stream/moonlight-qt/tree/v6.2.0) · [GPL-3.0](https://github.com/moonlight-stream/moonlight-qt/blob/v6.2.0/LICENSE)
- [Android 对应源码与构建说明 · Android source and build instructions](https://github.com/myucxy/ScreenBridge/tree/@TAG@/receiver/android) · [Moonlight Android 固定源码 · Pinned Moonlight Android source](https://github.com/moonlight-stream/moonlight-android/tree/b48494cb96bff23d8886c4775cc4f39a1075495d) · [GPL-3.0](https://github.com/moonlight-stream/moonlight-android/blob/b48494cb96bff23d8886c4775cc4f39a1075495d/LICENSE.txt) · [Android 发行证书指纹 · Android signer fingerprint](https://github.com/myucxy/ScreenBridge/blob/@TAG@/receiver/android/release-signer.sha256)
