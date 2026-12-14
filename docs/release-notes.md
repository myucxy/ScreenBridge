## ScreenBridge @TAG@

构建提交 · Build commit `@COMMIT@`

## 简体中文

### 本版变更

- 修复 Windows 重新编号后两个触控分区可能指向同一块扩展屏的问题。开启触控时核对显示器标识和视频采集通道，映射发生变化时停止旧授权。
- Android 右侧退出手势区恢复普通点按。Debian 按屏幕旋转方向转换触点，Windows 控制端和接收端改进坐标取整。
- 选中接收端后，打开「连接与维护」查看各路画面、授权触控、唤醒屏幕和管理配对。「查看更新」定位到对应设备。「设置与偏好 → 本机诊断」集中管理这台电脑的显示和串流环境。
- 控制端版本号移至标题栏。软件更新按钮统一尺寸与间距，窄窗口可自动换行。

### 下载与升级

| 文件 | 用途 |
| --- | --- |
| `ScreenBridge-@VERSION@-Setup-x64.exe` | Windows 10 22H2 / 11 x64 控制端一体安装包，含界面、后台、采集组件和虚拟显示驱动。 |
| `ScreenBridge-Receiver-@VERSION@-Windows-x64-Preview.exe` | Windows 10/11 x64 便携接收端，仍为预览版。 |
| `ScreenBridge-Receiver-@VERSION@-Android-arm64.apk` | Android 9 及以上 ARM64 接收端，同应用 ID 和发行签名的旧版可覆盖安装。 |
| `@DEBIAN_ASSET@` | Debian 13 amd64 / Xorg 接收端，适用于 Wyse 3040 等设备。 |

建议控制端与接收端一起升级。先断开串流并退出旧控制端，使用原目录安装，保留配对和方案。首次使用扩展或重新启用已禁用的驱动时，请按 Windows 提示授权。参见[使用说明与界面截图](https://github.com/myucxy/ScreenBridge/blob/@TAG@/README.md)。

### 验证范围和已知限制

已通过中英文宽窄窗口、Windows 后台轮询、跨端配置联调和触控模拟测试，覆盖显示器编号互换、负坐标、分区归属、边缘点击和退出手势。未在实体触摸屏上做端到端点击验收。本机同时只授权一台接收端。Android 支持同一屏上本机使用的分区，Windows 和 Debian 仅支持符合条件的单个整屏。Android 退出手势区的按下事件可能短暂延后。

## English

### Changes

- Fixes two touch regions targeting the same virtual screen after Windows renumbers displays. The controller verifies monitor and video capture identities before enabling touch and stops the previous grant when the mapping changes.
- Restores taps in the Android exit gesture area. Debian now maps touch to the rotated display. Windows controllers and receivers round touch coordinates more accurately.
- Select a receiver and open Connection tools to see stream details, allow touch, wake the display or manage pairing. View updates locates that device. Settings → PC diagnostics groups local display and streaming tools.
- The title bar now shows the controller version. Update buttons use consistent sizing and spacing and wrap in narrow windows.

### Downloads and upgrades

| File | Purpose |
| --- | --- |
| `ScreenBridge-@VERSION@-Setup-x64.exe` | All-in-one controller for Windows 10 22H2 / 11 x64 with the UI, Windows backend, capture component and virtual display driver. |
| `ScreenBridge-Receiver-@VERSION@-Windows-x64-Preview.exe` | Portable Windows 10/11 x64 receiver, still in preview. |
| `ScreenBridge-Receiver-@VERSION@-Android-arm64.apk` | Android 9 or later on ARM64. Updates older builds with the same application ID and release signature. |
| `@DEBIAN_ASSET@` | Debian 13 amd64 / Xorg receiver for devices including Wyse 3040. |

Upgrade the controller and receivers together. Disconnect streams and exit the old controller before installing in the same directory to keep pairings and plans. Windows may ask for permission the first time you extend the desktop or enable a disabled adapter. See the [guide and screenshots](https://github.com/myucxy/ScreenBridge/blob/@TAG@/README.md).

### Verification and limitations

Local checks passed for wide and narrow Chinese and English layouts, Windows background polling, configuration interop and simulated touch. Tests covered swapped display names, negative coordinates, region ownership, edge taps and exit gestures. End-to-end taps on physical touchscreens remain unverified. Each PC can authorize one receiver at a time. Android supports regions used by this PC on one panel. Windows and Debian support a single eligible full display. Presses inside the Android exit gesture area may be briefly delayed.

## 校验与上游源码 · Verification and upstream source

- SHA-256 文件清单 · SHA-256 manifest `SHA256SUMS.txt`
- Ed25519 分离签名 · Detached Ed25519 signature `SHA256SUMS.txt.sig`
- 将清单和签名放入源码根目录并执行下方命令，验签后比对下载文件的 SHA-256。 · Place the manifest and signature in the source checkout root, run the command below and compare each download's SHA-256 with the verified manifest. [发行公钥 · Release public key](https://github.com/myucxy/ScreenBridge/blob/@TAG@/receiver/internal/updatesign/release-signing.pub)

```console
go -C receiver run ./cmd/screenbridge-sign verify -in ../SHA256SUMS.txt -sig ../SHA256SUMS.txt.sig
```

- [Moonlight Qt 6.2.0 上游发布 · Upstream release](https://github.com/moonlight-stream/moonlight-qt/releases/tag/v6.2.0) · [对应源码 · Corresponding source](https://github.com/moonlight-stream/moonlight-qt/tree/v6.2.0) · [GPL-3.0](https://github.com/moonlight-stream/moonlight-qt/blob/v6.2.0/LICENSE)
- [Android 对应源码与构建说明 · Android source and build instructions](https://github.com/myucxy/ScreenBridge/tree/@TAG@/receiver/android) · [Moonlight Android 固定源码 · Pinned Moonlight Android source](https://github.com/moonlight-stream/moonlight-android/tree/b48494cb96bff23d8886c4775cc4f39a1075495d) · [GPL-3.0](https://github.com/moonlight-stream/moonlight-android/blob/b48494cb96bff23d8886c4775cc4f39a1075495d/LICENSE.txt) · [Android 发行证书指纹 · Android signer fingerprint](https://github.com/myucxy/ScreenBridge/blob/@TAG@/receiver/android/release-signer.sha256)
