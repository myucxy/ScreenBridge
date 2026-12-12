## ScreenBridge @TAG@

构建提交 · Build commit `@COMMIT@`

## 简体中文

### 本版变更

- Windows 控制端改用 Avalonia 界面。在一个窗口管理多台接收端、勾选显示器、保存默认方案和排列扩展屏。添加接收端时可手动输入 IP 或按需扫描，已匹配的设备会显示状态。
- 「接收端设置」整合显示方向、熄屏和分屏。支持自定义行列比例、拖动分隔线、合并矩形区域和预览分辨率。
- 已配对的电脑可以分别连接同一物理屏的空闲分区。接收端同步共享配置，影响现有连接的改动需要使用方确认。
- 接收端根据实际显示模式和解码能力检查分区负载，分别提示可用通道、像素负载或码率限制。Debian 播放器增加首帧报告。Windows 在启用虚拟屏和切换显示模式后复查实体主屏及采集目标。

### 下载与升级

| 文件 | 用途 |
| --- | --- |
| `ScreenBridge-@VERSION@-Setup-x64.exe` | Windows 10 22H2 / 11 x64 控制端一体安装包，含界面、后台、采集组件和虚拟显示驱动。 |
| `ScreenBridge-Receiver-@VERSION@-Windows-x64-Preview.exe` | Windows 10/11 x64 便携接收端，仍为预览版。 |
| `ScreenBridge-Receiver-@VERSION@-Android-arm64.apk` | Android 9 及以上 ARM64 接收端，同应用 ID 和发行签名的旧版可覆盖安装。 |
| `@DEBIAN_ASSET@` | Debian 13 amd64 / Xorg 接收端，适用于 Wyse 3040 等设备。 |

建议控制端与接收端一起升级。先断开串流并退出旧控制端，使用原目录安装，保留配对和方案。首次使用扩展或重新启用已禁用的驱动时，请按 Windows 提示授权。参见[使用说明与界面截图](https://github.com/myucxy/ScreenBridge/blob/@TAG@/README.md)。

### 验证范围和已知限制

开发阶段实测一台 Windows 同时连接两台 Android 和一台 Debian，共四路。双主机已验证分区申请、释放和布局请求。两台 Windows 在同一手机上长时间同时播放，以及部分双显卡设备上的主屏恢复，仍待更多实机验证。Android 当前最多两路，合计 20 Mbps。配置帧率不代表实际持续帧率。

## English

### Changes

- The Avalonia Windows controller brings receivers, display selection, saved plans and screen arrangement into one window. Enter an IP address or scan on demand. Previously paired devices are marked in the results.
- Receiver settings now combine orientation, sleep and screen splitting. Set custom row and column weights, drag dividers, merge rectangles and preview the resulting resolutions.
- Paired PCs can connect to free regions of the same panel independently. The receiver synchronizes shared settings and asks affected users to approve disruptive changes.
- Receivers check actual display modes and decoder capacity, with separate messages for stream slots, pixel load and bitrate. The Debian player reports the first frame. Windows rechecks the physical primary and capture target after virtual display activation and mode changes.

### Downloads and upgrades

| File | Purpose |
| --- | --- |
| `ScreenBridge-@VERSION@-Setup-x64.exe` | All-in-one controller for Windows 10 22H2 / 11 x64 with the UI, Windows backend, capture component and virtual display driver. |
| `ScreenBridge-Receiver-@VERSION@-Windows-x64-Preview.exe` | Portable Windows 10/11 x64 receiver, still in preview. |
| `ScreenBridge-Receiver-@VERSION@-Android-arm64.apk` | Android 9 or later on ARM64. Updates older builds with the same application ID and release signature. |
| `@DEBIAN_ASSET@` | Debian 13 amd64 / Xorg receiver for devices including Wyse 3040. |

Upgrade the controller and receivers together. Disconnect streams and exit the old controller before installing in the same directory to keep pairings and plans. Windows may ask for permission the first time you extend the desktop or enable a disabled adapter. See the [guide and screenshots](https://github.com/myucxy/ScreenBridge/blob/@TAG@/README.md).

### Verification and limitations

Development testing included four simultaneous streams from one Windows PC to two Android devices and one Debian receiver. Two PCs exercised region claims, releases and layout requests. Sustained playback from two Windows PCs on one phone and primary display recovery on some dual-GPU laptops still need more device testing. Android currently supports up to two streams sharing 20 Mbps. Configured frame rates are targets.

## 校验与上游源码 · Verification and upstream source

- SHA-256 文件清单 · SHA-256 manifest `SHA256SUMS.txt`
- Ed25519 分离签名 · Detached Ed25519 signature `SHA256SUMS.txt.sig`
- 将清单和签名放入源码根目录并执行下方命令，验签后比对下载文件的 SHA-256。 · Place the manifest and signature in the source checkout root, run the command below and compare each download's SHA-256 with the verified manifest. [发行公钥 · Release public key](https://github.com/myucxy/ScreenBridge/blob/@TAG@/receiver/internal/updatesign/release-signing.pub)

```console
go -C receiver run ./cmd/screenbridge-sign verify -in ../SHA256SUMS.txt -sig ../SHA256SUMS.txt.sig
```

- [Moonlight Qt 6.2.0 上游发布 · Upstream release](https://github.com/moonlight-stream/moonlight-qt/releases/tag/v6.2.0) · [对应源码 · Corresponding source](https://github.com/moonlight-stream/moonlight-qt/tree/v6.2.0) · [GPL-3.0](https://github.com/moonlight-stream/moonlight-qt/blob/v6.2.0/LICENSE)
- [Android 对应源码与构建说明 · Android source and build instructions](https://github.com/myucxy/ScreenBridge/tree/@TAG@/receiver/android) · [Moonlight Android 固定源码 · Pinned Moonlight Android source](https://github.com/moonlight-stream/moonlight-android/tree/b48494cb96bff23d8886c4775cc4f39a1075495d) · [GPL-3.0](https://github.com/moonlight-stream/moonlight-android/blob/b48494cb96bff23d8886c4775cc4f39a1075495d/LICENSE.txt) · [Android 发行证书指纹 · Android signer fingerprint](https://github.com/myucxy/ScreenBridge/blob/@TAG@/receiver/android/release-signer.sha256)
