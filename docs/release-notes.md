## ScreenBridge @TAG@

构建提交 · Build commit `@COMMIT@`

## 简体中文

### 本版变更

- 修复 Wyse 3040 等 Debian 接收端无法读取机身电源键的问题。亮屏短按打开电源菜单，默认选中「取消」，熄屏短按唤醒。升级时自动刷新专用电源键设备。
- 修复 Windows 登录时多屏恢复较慢，控制端提示「操作超时」后不再自动更新的问题。控制端打开后立即开始读取状态，后台独立完成初次设备探测和重连。
- Android 接收端与 Windows 接收端预览版同步更新版本号，沿用原有配对和选屏方式。

### 下载与升级

| 文件 | 用途 |
| --- | --- |
| `ScreenBridge-@VERSION@-Setup-x64.exe` | Windows 10 22H2 / 11 x64 控制端一体安装包，含界面、后台、采集组件和虚拟显示驱动。 |
| `ScreenBridge-Receiver-@VERSION@-Windows-x64-Preview.exe` | Windows 10/11 x64 便携接收端，仍为预览版。 |
| `ScreenBridge-Receiver-@VERSION@-Android-arm64.apk` | Android 9 及以上 ARM64 接收端，同应用 ID 和发行签名的旧版可覆盖安装。 |
| `@DEBIAN_ASSET@` | Debian 13 amd64 / Xorg 接收端，适用于 Wyse 3040 等设备。 |

建议控制端与接收端一起升级。先断开串流并退出旧控制端，使用原目录安装，保留配对和方案。首次使用扩展或重新启用已禁用的驱动时，请按 Windows 提示授权。参见[使用说明与界面截图](https://github.com/myucxy/ScreenBridge/blob/@TAG@/README.md)。

### 验证范围和已知限制

电源菜单适用于具备独立 ACPI 电源按键的设备。部分机型只能上报短按，建议使用快速双按确认。Windows 后台恢复多个屏幕仍可能需要时间。实际输出分辨率和播放路数取决于主机、接收端和网络。

## English

### Changes

- Restores physical power button access on Debian receivers such as the Wyse 3040. A short press opens the power menu with Cancel selected or wakes a sleeping display. Upgrades refresh dedicated power button devices automatically.
- Fixes a Windows sign-in issue where slow multi-display recovery could leave the dashboard showing a timeout and stale connection counts. The dashboard starts reading status immediately while the host discovers receivers and restores streams in the background.
- Android and the Windows receiver preview receive matching version updates and retain their existing pairing and display selection behavior.

### Downloads and upgrades

| File | Purpose |
| --- | --- |
| `ScreenBridge-@VERSION@-Setup-x64.exe` | All-in-one controller for Windows 10 22H2 / 11 x64 with the UI, Windows backend, capture component and virtual display driver. |
| `ScreenBridge-Receiver-@VERSION@-Windows-x64-Preview.exe` | Portable Windows 10/11 x64 receiver, still in preview. |
| `ScreenBridge-Receiver-@VERSION@-Android-arm64.apk` | Android 9 or later on ARM64. Updates older builds with the same application ID and release signature. |
| `@DEBIAN_ASSET@` | Debian 13 amd64 / Xorg receiver for devices including Wyse 3040. |

Upgrade the controller and receivers together. Disconnect streams and exit the old controller before installing in the same directory to keep pairings and plans. Windows may ask for permission the first time you extend the desktop or enable a disabled adapter. See the [guide and screenshots](https://github.com/myucxy/ScreenBridge/blob/@TAG@/README.md).

### Verification and limitations

The menu requires a dedicated ACPI power button. Some devices only report short presses, so double-tap to confirm. Restoring multiple Windows displays can still take time. Actual output modes and simultaneous streams depend on the host, receiver and network.

## 校验与上游源码 · Verification and upstream source

- SHA-256 文件清单 · SHA-256 manifest `SHA256SUMS.txt`
- Ed25519 分离签名 · Detached Ed25519 signature `SHA256SUMS.txt.sig`
- 将清单和签名放入源码根目录并执行下方命令，验签后比对下载文件的 SHA-256。 · Place the manifest and signature in the source checkout root, run the command below and compare each download's SHA-256 with the verified manifest. [发行公钥 · Release public key](https://github.com/myucxy/ScreenBridge/blob/@TAG@/receiver/internal/updatesign/release-signing.pub)

```console
go -C receiver run ./cmd/screenbridge-sign verify -in ../SHA256SUMS.txt -sig ../SHA256SUMS.txt.sig
```

- [Moonlight Qt 6.2.0 上游发布 · Upstream release](https://github.com/moonlight-stream/moonlight-qt/releases/tag/v6.2.0) · [对应源码 · Corresponding source](https://github.com/moonlight-stream/moonlight-qt/tree/v6.2.0) · [GPL-3.0](https://github.com/moonlight-stream/moonlight-qt/blob/v6.2.0/LICENSE)
- [Android 对应源码与构建说明 · Android source and build instructions](https://github.com/myucxy/ScreenBridge/tree/@TAG@/receiver/android) · [Moonlight Android 固定源码 · Pinned Moonlight Android source](https://github.com/moonlight-stream/moonlight-android/tree/b48494cb96bff23d8886c4775cc4f39a1075495d) · [GPL-3.0](https://github.com/moonlight-stream/moonlight-android/blob/b48494cb96bff23d8886c4775cc4f39a1075495d/LICENSE.txt) · [Android 发行证书指纹 · Android signer fingerprint](https://github.com/myucxy/ScreenBridge/blob/@TAG@/receiver/android/release-signer.sha256)
