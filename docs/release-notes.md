## ScreenBridge @TAG@

构建提交 · Build commit `@COMMIT@`

## 简体中文

### 本版变更

- 修复 Debian 接收端换屏后旧分区占用新屏、从分屏恢复整屏时误报解码像素超限的问题。播放、分区申请和重连预留按画面去重。
- Wyse 3040 检测到 i965 支持 H.264 硬件解码后，可按显示器当前模式尝试 2560 × 1440、60 FPS，或两个 1280 × 1440 分区。保留最多两路、合计 32 Mbps 的限制。
- 旧款 Intel 硬解设备持续过载，或解码后迟迟未显示首帧时，接收端会降低该路串流帧率并重连，保留原生分辨率。相同条件下可在 30 分钟内复用稳定档位。
- 软件解码时，2K 整屏可自动尝试 30 FPS。Windows 控制端会提示软件解码限制及 VA-API 检查建议。Android 和 Windows 接收端预览版保留原有配对和选屏方式。

### 下载与升级

| 文件 | 用途 |
| --- | --- |
| `ScreenBridge-@VERSION@-Setup-x64.exe` | Windows 10 22H2 / 11 x64 控制端一体安装包，含界面、后台、采集组件和虚拟显示驱动。 |
| `ScreenBridge-Receiver-@VERSION@-Windows-x64-Preview.exe` | Windows 10/11 x64 便携接收端，仍为预览版。 |
| `ScreenBridge-Receiver-@VERSION@-Android-arm64.apk` | Android 9 及以上 ARM64 接收端，同应用 ID 和发行签名的旧版可覆盖安装。 |
| `@DEBIAN_ASSET@` | Debian 13 amd64 / Xorg 接收端，适用于 Wyse 3040 等设备。 |

建议控制端与接收端一起升级。先断开串流并退出旧控制端，使用原目录安装，保留配对和方案。首次使用扩展或重新启用已禁用的驱动时，请按 Windows 提示授权。参见[使用说明与界面截图](https://github.com/myucxy/ScreenBridge/blob/@TAG@/README.md)。

### 验证范围和已知限制

本地测试覆盖 2K 整屏与分区连接检查、换屏、重连、并发访问和模拟过载降帧。降帧重连时该路画面可能短暂中断。Wyse 3040 尚未完成 2K 60 FPS 持续播放实测。4K 需显示输出和解码器同时支持，超出 Wyse 3040 的官方显示规格。

## English

### Changes

- Fixes stale regions marking replacement displays as busy and false pixel limit errors when restoring a full display on Debian. Each stream, region claim or reconnect reservation counts only once per output.
- When i965 reports H.264 hardware decoding, the Wyse 3040 can try the current display mode at 2560 × 1440 and 60 fps or two 1280 × 1440 regions. The two-stream and combined 32 Mbps limits remain in place.
- On older Intel hardware decoders, sustained overload or a missing first frame after decoding triggers a lower frame rate and a reconnect for the affected stream. Resolution stays unchanged. The receiver can reuse a stable rate for 30 minutes under matching conditions.
- Software decoding can try 30 fps for a full 1440p display. The Windows controller explains the software limit and suggests checking VA-API. Android and the Windows receiver preview retain existing pairing and display selection behavior.

### Downloads and upgrades

| File | Purpose |
| --- | --- |
| `ScreenBridge-@VERSION@-Setup-x64.exe` | All-in-one controller for Windows 10 22H2 / 11 x64 with the UI, Windows backend, capture component and virtual display driver. |
| `ScreenBridge-Receiver-@VERSION@-Windows-x64-Preview.exe` | Portable Windows 10/11 x64 receiver, still in preview. |
| `ScreenBridge-Receiver-@VERSION@-Android-arm64.apk` | Android 9 or later on ARM64. Updates older builds with the same application ID and release signature. |
| `@DEBIAN_ASSET@` | Debian 13 amd64 / Xorg receiver for devices including Wyse 3040. |

Upgrade the controller and receivers together. Disconnect streams and exit the old controller before installing in the same directory to keep pairings and plans. Windows may ask for permission the first time you extend the desktop or enable a disabled adapter. See the [guide and screenshots](https://github.com/myucxy/ScreenBridge/blob/@TAG@/README.md).

### Verification and limitations

Local tests covered full and split 1440p admission, monitor replacement, reconnection, concurrency and simulated overload. The affected stream may briefly pause during a rate change. Sustained 1440p60 playback on a physical Wyse 3040 remains unverified. 4K requires compatible display output and decoding hardware and exceeds the official Wyse 3040 display specifications.

## 校验与上游源码 · Verification and upstream source

- SHA-256 文件清单 · SHA-256 manifest `SHA256SUMS.txt`
- Ed25519 分离签名 · Detached Ed25519 signature `SHA256SUMS.txt.sig`
- 将清单和签名放入源码根目录并执行下方命令，验签后比对下载文件的 SHA-256。 · Place the manifest and signature in the source checkout root, run the command below and compare each download's SHA-256 with the verified manifest. [发行公钥 · Release public key](https://github.com/myucxy/ScreenBridge/blob/@TAG@/receiver/internal/updatesign/release-signing.pub)

```console
go -C receiver run ./cmd/screenbridge-sign verify -in ../SHA256SUMS.txt -sig ../SHA256SUMS.txt.sig
```

- [Moonlight Qt 6.2.0 上游发布 · Upstream release](https://github.com/moonlight-stream/moonlight-qt/releases/tag/v6.2.0) · [对应源码 · Corresponding source](https://github.com/moonlight-stream/moonlight-qt/tree/v6.2.0) · [GPL-3.0](https://github.com/moonlight-stream/moonlight-qt/blob/v6.2.0/LICENSE)
- [Android 对应源码与构建说明 · Android source and build instructions](https://github.com/myucxy/ScreenBridge/tree/@TAG@/receiver/android) · [Moonlight Android 固定源码 · Pinned Moonlight Android source](https://github.com/moonlight-stream/moonlight-android/tree/b48494cb96bff23d8886c4775cc4f39a1075495d) · [GPL-3.0](https://github.com/moonlight-stream/moonlight-android/blob/b48494cb96bff23d8886c4775cc4f39a1075495d/LICENSE.txt) · [Android 发行证书指纹 · Android signer fingerprint](https://github.com/myucxy/ScreenBridge/blob/@TAG@/receiver/android/release-signer.sha256)
