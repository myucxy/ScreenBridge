## ScreenBridge @TAG@

构建提交 · Build commit `@COMMIT@`

## 简体中文

### 本版变更

- 修复 Debian 接收端在分区已连接后仍然黑屏的问题。播放时，待机遮罩会移到播放器后方，空闲区域继续显示黑色。
- Windows 重新连接时按设备路径和采集标识核对虚拟屏，遇到短暂重编号会重试该输出。切换、取消和部分连接失败后回收闲置虚拟屏，保留仍在使用的兄弟分区。采集目标丢失与编码器启动失败分别提示。
- 显示布局页把标题和方案合在一栏，扩大中间画布，统一下拉框与键盘操作。接收端设置直接展示「仅本机」与「共享分区」单选项，悬停或点击问号可查看区别。改动仍须提交，影响现有连接时沿用确认流程。
- 改进共享布局的申请、恢复与状态同步，修复 Debian 接收端更新时的会话识别，并改进 Android 与 Windows 接收端的状态处理。

### 下载与升级

| 文件 | 用途 |
| --- | --- |
| `ScreenBridge-@VERSION@-Setup-x64.exe` | Windows 10 22H2 / 11 x64 控制端一体安装包，含界面、后台、采集组件和虚拟显示驱动。 |
| `ScreenBridge-Receiver-@VERSION@-Windows-x64-Preview.exe` | Windows 10/11 x64 便携接收端，仍为预览版。 |
| `ScreenBridge-Receiver-@VERSION@-Android-arm64.apk` | Android 9 及以上 ARM64 接收端，同应用 ID 和发行签名的旧版可覆盖安装。 |
| `@DEBIAN_ASSET@` | Debian 13 amd64 / Xorg 接收端，适用于 Wyse 3040 等设备。 |

建议控制端与接收端一起升级。先断开串流并退出旧控制端，使用原目录安装，保留配对和方案。首次使用扩展或重新启用已禁用的驱动时，请按 Windows 提示授权。参见[使用说明与界面截图](https://github.com/myucxy/ScreenBridge/blob/@TAG@/README.md)。

### 验证范围和已知限制

开发候选已在两台 Windows 上覆盖安装，保留原连接计划。Wyse 3040 实机验证了右侧分区跟随源端颜色变化，左侧空闲区域保持黑色。中英文宽窄窗口和 20 轮模拟分区切换、失败、重试及断开通过回归。两台 Windows 在同一手机上长时间同时播放，以及部分双显卡设备上的主屏恢复，仍待更多实机验证。

## English

### Changes

- Fixed a black screen on the Debian receiver after a region connected. The standby window now sits behind the player, keeping unused regions black.
- Windows verifies the monitor path and capture ID on reconnect and retries the affected output after transient renumbering. Switching plans, cancellation and partial failures release unused virtual displays while preserving active sibling regions. Capture-target loss and encoder startup failures have distinct messages.
- Display layout combines the title and profile selector, leaving more room for the canvas. Dropdown styling and keyboard controls are consistent across the controller. Receiver settings show **This PC only** and **Shared regions** directly, with help on hover or click. Changes still require submission and, when applicable, approval.
- Improved shared-layout requests, recovery and state synchronization. Debian updates now identify the receiver session more precisely. Android and Windows receivers also received state-handling fixes.

### Downloads and upgrades

| File | Purpose |
| --- | --- |
| `ScreenBridge-@VERSION@-Setup-x64.exe` | All-in-one controller for Windows 10 22H2 / 11 x64 with the UI, Windows backend, capture component and virtual display driver. |
| `ScreenBridge-Receiver-@VERSION@-Windows-x64-Preview.exe` | Portable Windows 10/11 x64 receiver, still in preview. |
| `ScreenBridge-Receiver-@VERSION@-Android-arm64.apk` | Android 9 or later on ARM64. Updates older builds with the same application ID and release signature. |
| `@DEBIAN_ASSET@` | Debian 13 amd64 / Xorg receiver for devices including Wyse 3040. |

Upgrade the controller and receivers together. Disconnect streams and exit the old controller before installing in the same directory to keep pairings and plans. Windows may ask for permission the first time you extend the desktop or enable a disabled adapter. See the [guide and screenshots](https://github.com/myucxy/ScreenBridge/blob/@TAG@/README.md).

### Verification and limitations

Development candidates were installed over existing versions on two Windows PCs, preserving their connection plans. On a Wyse 3040, the right region followed color changes on the source while the unused left region stayed black. Regression checks covered wide and narrow windows in both languages and 20 simulated cycles of switching regions, failure, retry and disconnect. Sustained playback from two Windows PCs on one phone and primary display recovery on some dual-GPU laptops still need more device testing.

## 校验与上游源码 · Verification and upstream source

- SHA-256 文件清单 · SHA-256 manifest `SHA256SUMS.txt`
- Ed25519 分离签名 · Detached Ed25519 signature `SHA256SUMS.txt.sig`
- 将清单和签名放入源码根目录并执行下方命令，验签后比对下载文件的 SHA-256。 · Place the manifest and signature in the source checkout root, run the command below and compare each download's SHA-256 with the verified manifest. [发行公钥 · Release public key](https://github.com/myucxy/ScreenBridge/blob/@TAG@/receiver/internal/updatesign/release-signing.pub)

```console
go -C receiver run ./cmd/screenbridge-sign verify -in ../SHA256SUMS.txt -sig ../SHA256SUMS.txt.sig
```

- [Moonlight Qt 6.2.0 上游发布 · Upstream release](https://github.com/moonlight-stream/moonlight-qt/releases/tag/v6.2.0) · [对应源码 · Corresponding source](https://github.com/moonlight-stream/moonlight-qt/tree/v6.2.0) · [GPL-3.0](https://github.com/moonlight-stream/moonlight-qt/blob/v6.2.0/LICENSE)
- [Android 对应源码与构建说明 · Android source and build instructions](https://github.com/myucxy/ScreenBridge/tree/@TAG@/receiver/android) · [Moonlight Android 固定源码 · Pinned Moonlight Android source](https://github.com/moonlight-stream/moonlight-android/tree/b48494cb96bff23d8886c4775cc4f39a1075495d) · [GPL-3.0](https://github.com/moonlight-stream/moonlight-android/blob/b48494cb96bff23d8886c4775cc4f39a1075495d/LICENSE.txt) · [Android 发行证书指纹 · Android signer fingerprint](https://github.com/myucxy/ScreenBridge/blob/@TAG@/receiver/android/release-signer.sha256)
