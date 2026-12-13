## ScreenBridge @TAG@

构建提交 · Build commit `@COMMIT@`

## 简体中文

### 本版变更

- Windows 控制端的显示布局页直接展示方案选择、另存为、重命名和删除。重连恢复、读取 Windows 排列和重置也可直接操作，覆盖草稿或删除方案前仍会请求确认。
- 缩小、缩放百分比、放大和适配位于画布右下角。「适配」根据屏幕排列和工具栏大小选择合适的可见区域，滚轮以鼠标位置为中心缩放。
- 底部一行提供选屏、四向微调、撤销、识别和应用。窄窗口使用紧凑按钮；悬停在选屏框上可查看完整屏名、分辨率和坐标。本次功能改动集中在 Windows 控制端，三个接收端随本版同步出包。

### 下载与升级

| 文件 | 用途 |
| --- | --- |
| `ScreenBridge-@VERSION@-Setup-x64.exe` | Windows 10 22H2 / 11 x64 控制端一体安装包，含界面、后台、采集组件和虚拟显示驱动。 |
| `ScreenBridge-Receiver-@VERSION@-Windows-x64-Preview.exe` | Windows 10/11 x64 便携接收端，仍为预览版。 |
| `ScreenBridge-Receiver-@VERSION@-Android-arm64.apk` | Android 9 及以上 ARM64 接收端，同应用 ID 和发行签名的旧版可覆盖安装。 |
| `@DEBIAN_ASSET@` | Debian 13 amd64 / Xorg 接收端，适用于 Wyse 3040 等设备。 |

建议控制端与接收端一起升级。先断开串流并退出旧控制端，使用原目录安装，保留配对和方案。首次使用扩展或重新启用已禁用的驱动时，请按 Windows 提示授权。参见[使用说明与界面截图](https://github.com/myucxy/ScreenBridge/blob/@TAG@/README.md)。

### 验证范围和已知限制

开发候选已在两台 Windows 上覆盖安装，界面与后台文件均已核对，原有连接计划逐份校验一致。中英文宽窄窗口均通过界面回归；另行测量了 1120 × 720、760 × 570、680 × 460 和 480 × 380 四种窗口尺寸。在 760 × 570 窗口中，默认画布为 664 × 361 DIP。以上为界面与安装验证；实际输出分辨率和播放路数仍取决于主机、接收端和网络。

## English

### Changes

- The Windows display layout page now exposes the profile selector, Save as, Rename and Delete. Restore on reconnect, Read Windows layout and Reset layout also have direct controls. Replacing drafts and deleting profiles still require confirmation.
- Zoom out, the zoom percentage, zoom in and Fit now sit in the bottom-right corner of the canvas. Fit chooses the available area that best accommodates the display arrangement and toolbar. Wheel zoom stays anchored at the pointer.
- The bottom row contains the display picker, four nudge controls, Undo, Identify and Apply. Narrow windows use compact buttons; hovering over the picker reveals the full display name, resolution and coordinates. The feature changes are in the Windows controller; all three receiver packages are included in this release.

### Downloads and upgrades

| File | Purpose |
| --- | --- |
| `ScreenBridge-@VERSION@-Setup-x64.exe` | All-in-one controller for Windows 10 22H2 / 11 x64 with the UI, Windows backend, capture component and virtual display driver. |
| `ScreenBridge-Receiver-@VERSION@-Windows-x64-Preview.exe` | Portable Windows 10/11 x64 receiver, still in preview. |
| `ScreenBridge-Receiver-@VERSION@-Android-arm64.apk` | Android 9 or later on ARM64. Updates older builds with the same application ID and release signature. |
| `@DEBIAN_ASSET@` | Debian 13 amd64 / Xorg receiver for devices including Wyse 3040. |

Upgrade the controller and receivers together. Disconnect streams and exit the old controller before installing in the same directory to keep pairings and plans. Windows may ask for permission the first time you extend the desktop or enable a disabled adapter. See the [guide and screenshots](https://github.com/myucxy/ScreenBridge/blob/@TAG@/README.md).

### Verification and limitations

Development candidates were installed over existing versions on two Windows PCs. The UI and backend files were checked, and the saved connection plans matched their pre-install contents. UI regression tests passed in Chinese and English at wide and narrow sizes. Layout measurements also covered 1120 × 720, 760 × 570, 680 × 460 and 480 × 380 windows. At 760 × 570, the default canvas measured 664 × 361 DIPs. These checks cover installation and the UI. Actual output modes and simultaneous streams still depend on the host, receiver and network.

## 校验与上游源码 · Verification and upstream source

- SHA-256 文件清单 · SHA-256 manifest `SHA256SUMS.txt`
- Ed25519 分离签名 · Detached Ed25519 signature `SHA256SUMS.txt.sig`
- 将清单和签名放入源码根目录并执行下方命令，验签后比对下载文件的 SHA-256。 · Place the manifest and signature in the source checkout root, run the command below and compare each download's SHA-256 with the verified manifest. [发行公钥 · Release public key](https://github.com/myucxy/ScreenBridge/blob/@TAG@/receiver/internal/updatesign/release-signing.pub)

```console
go -C receiver run ./cmd/screenbridge-sign verify -in ../SHA256SUMS.txt -sig ../SHA256SUMS.txt.sig
```

- [Moonlight Qt 6.2.0 上游发布 · Upstream release](https://github.com/moonlight-stream/moonlight-qt/releases/tag/v6.2.0) · [对应源码 · Corresponding source](https://github.com/moonlight-stream/moonlight-qt/tree/v6.2.0) · [GPL-3.0](https://github.com/moonlight-stream/moonlight-qt/blob/v6.2.0/LICENSE)
- [Android 对应源码与构建说明 · Android source and build instructions](https://github.com/myucxy/ScreenBridge/tree/@TAG@/receiver/android) · [Moonlight Android 固定源码 · Pinned Moonlight Android source](https://github.com/moonlight-stream/moonlight-android/tree/b48494cb96bff23d8886c4775cc4f39a1075495d) · [GPL-3.0](https://github.com/moonlight-stream/moonlight-android/blob/b48494cb96bff23d8886c4775cc4f39a1075495d/LICENSE.txt) · [Android 发行证书指纹 · Android signer fingerprint](https://github.com/myucxy/ScreenBridge/blob/@TAG@/receiver/android/release-signer.sha256)
