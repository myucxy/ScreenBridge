## ScreenBridge @TAG@

构建提交 · Build commit `@COMMIT@`

## 简体中文

### 本版变更（预发布）

- **接收端性能叠加开关（默认关闭）**：在 Windows 控制端「设置与偏好 → 本机串流」新增「在接收端画面显示性能叠加信息」开关，按接收端 `/v1/info` 能力门控下发，兼容旧版严格 JSON 接收端。Debian 与 Win64 显式透传 `--performance-overlay` / `--no-performance-overlay`；Android 开启时在主/副画面左上角显示半透明 HUD（分辨率、编码、渲染 FPS、解码耗时、丢帧、IDR），遮盖、待机或超过 3 秒无新样本时自动隐藏。
- **控制端内嵌实时串流诊断（不遮挡副屏、无需重连）**：Linux 全部播放会话（含镜像、软解与低帧率）统一通过每秒 1 行完成窗口统计上报实时指标，Android 通过 PTS 匹配环形缓冲独立上报，严格隔离至所属主机且 3 秒自动过期。Avalonia 控制端「连接与维护」页就地刷新接收/解码/渲染 FPS、解码与渲染耗时、丢帧/IDR、协商编码、解码后端、配置码率与连接耗时，不重建按钮、不抢占焦点、不打断待确认操作。
- **现代硬件 AV1 自动解锁与有线低延迟 FEC 5%**：主机侧开放 `av1_mode = 0` 与 `hevc_mode = 0` 并行探测，低延迟档 `fec_percentage` 调为 `5`（均衡与文字锐利档保持 `20`），全部档位继续强制 `lan_encryption_mode = 2` 与 `wan_encryption_mode = 2`。Wyse 3040 / CherryView / `i965` / 软解 / 兼容回退严格锁定 `H.264 + --no-yuv444 + --no-hdr`；现代 Debian 具备 AV1 硬解走 `auto`，仅有 HEVC 硬解显式使用 `HEVC` 排除 AV1；Win64 与现代 Debian 均保留 `starting` 与 `rendering_unverified` 阶段单次自动回退 H.264 4:2:0。

### 下载与升级

| 文件 | 用途 |
| --- | --- |
| `ScreenBridge-@VERSION@-Setup-x64.exe` | Windows 10 22H2 / 11 x64 控制端一体安装包，含界面、后台、采集组件和虚拟显示驱动。 |
| `ScreenBridge-Receiver-@VERSION@-Windows-x64-Preview.exe` | Windows 10/11 x64 便携接收端，仍为预览版。 |
| `ScreenBridge-Receiver-@VERSION@-Android-arm64.apk` | Android 9 及以上 ARM64 接收端，同应用 ID 和发行签名的旧版可覆盖安装。 |
| `@DEBIAN_ASSET@` | Debian 13 amd64 / Xorg 接收端，适用于 Wyse 3040 等设备。 |

建议控制端与接收端一起升级（如需体验接收端性能叠加与实时统计，接收端也需升级至本预发布版）。先断开串流并退出旧控制端，使用原目录安装，保留配对和方案。参见[使用说明与界面截图](https://github.com/myucxy/ScreenBridge/blob/@TAG@/README.md)。

### 验证范围和已知限制

本预发布版已通过完整自动化验证：Go 全量与 `-race` 竞态测试、Windows 23 组测试（含 DPAPI 存储清理、能力门控、AV1/FEC 与强加密不变量）、Avalonia 中英文常规/窄窗实时统计与焦点保持烟雾测试、Android Java 编译与 `VideoStatsTest` / `ExitSwipeTest`，以及两轮 `agy` CLI 独立审查。**实体接收端（Win64 / Android / Wyse 3040 / 现代 Debian）端到端播放、真实 AV1 硬编硬解协商及有线 `fec_percentage = 5` 实机表现待本预发布版实测验收。** 现行 Win64 便携接收端使用官方未打 Linux 统计补丁的 Moonlight Qt，控制端可显示其协商编码、解码后端、码率与连接耗时，若需查看每秒 FPS 与解码延迟可在设置中开启「接收端性能叠加信息」。

## English

### Changes (Pre-release)

- **Receiver performance overlay toggle (default off)**: Added "Show performance overlay on receiver" under *Settings and preferences → PC streaming*. The preference is capability-gated on `/v1/info` (`performance_overlay: true`) so older strict-JSON receivers never receive unknown fields. Debian and Win64 pass explicit `--performance-overlay` / `--no-performance-overlay`; Android renders a translucent corner HUD per active primary/split region (resolution, codec, rendered FPS, decode latency, drops, IDR) and hides it when masked, sleeping, or stale (> 3 s).
- **Embedded live stream diagnostics in the controller (no reconnect required)**: Enabled completed 1-second window telemetry across all Linux Moonlight Qt sessions (while keeping adaptive rate reduction restricted to legacy Intel Xorg above 30 FPS) and added PTS-matched ring-buffer stats on Android, strictly isolated to the owning host with 3-second expiry. The Avalonia *Connection tools* page updates live received/decoded/rendered FPS, decode/render ms, drops/IDR, negotiated codec, decoder backend, target bitrate, and connection time in place without rebuilding buttons, stealing keyboard focus, or cancelling pending confirmations.
- **Modern hardware AV1 auto-unlock and wired low-latency FEC (5%)**: Enabled host `av1_mode = 0` alongside `hevc_mode = 0` and lowered `LowLatency` `fec_percentage` to `5` (`Balanced` and `SharpText` stay at `20`), keeping mandatory `lan_encryption_mode = 2` and `wan_encryption_mode = 2`. Wyse 3040, CherryView, `i965`, software decode, and compatibility fallbacks remain strictly locked to `H.264 + --no-yuv444 + --no-hdr`; modern Debian uses `auto` when AV1 VLD is probed and explicit `HEVC` when HEVC-only; both Win64 and modern Debian preserve single-attempt H.264 4:2:0 fallback across both `starting` and `rendering_unverified` failures.

### Downloads and upgrades

| File | Purpose |
| --- | --- |
| `ScreenBridge-@VERSION@-Setup-x64.exe` | All-in-one controller for Windows 10 22H2 / 11 x64 with the UI, Windows backend, capture component and virtual display driver. |
| `ScreenBridge-Receiver-@VERSION@-Windows-x64-Preview.exe` | Portable Windows 10/11 x64 receiver, still in preview. |
| `ScreenBridge-Receiver-@VERSION@-Android-arm64.apk` | Android 9 or later on ARM64. Updates older builds with the same application ID and release signature. |
| `@DEBIAN_ASSET@` | Debian 13 amd64 / Xorg receiver for devices including Wyse 3040. |

Upgrade the controller and receivers together to use the overlay toggle and live telemetry. Disconnect streams and exit the old controller before installing in the same directory to keep pairings and plans. See the [guide and screenshots](https://github.com/myucxy/ScreenBridge/blob/@TAG@/README.md).

### Verification and limitations

Automated verification passed for the full Go suite and `-race` checks, all 23 Windows host test groups (including DPAPI cleanup, capability gating, AV1/FEC, and mandatory encryption invariants), wide and narrow Chinese/English Avalonia live-telemetry and focus smoke checks, Android Java compilation and `VideoStatsTest` / `ExitSwipeTest`, plus two rounds of independent `agy` CLI review. **Physical-device end-to-end playback (Win64 / Android / Wyse 3040 / modern Debian), real AV1 hardware negotiation, and wired `fec_percentage = 5` latency/loss measurements remain pending validation on this pre-release.** The current Windows receiver uses stock Moonlight Qt without the Linux stats patch: the controller shows its negotiated codec, decoder backend, target bitrate, and connection time, while live per-second FPS and decode latency can be viewed by enabling the receiver performance overlay toggle.

## 校验与上游源码 · Verification and upstream source

- SHA-256 文件清单 · SHA-256 manifest `SHA256SUMS.txt`
- Ed25519 分离签名 · Detached Ed25519 signature `SHA256SUMS.txt.sig`
- 将清单和签名放入源码根目录并执行下方命令，验签后比对下载文件的 SHA-256。 · Place the manifest and signature in the source checkout root, run the command below and compare each download's SHA-256 with the verified manifest. [发行公钥 · Release public key](https://github.com/myucxy/ScreenBridge/blob/@TAG@/receiver/internal/updatesign/release-signing.pub)

```console
go -C receiver run ./cmd/screenbridge-sign verify -in ../SHA256SUMS.txt -sig ../SHA256SUMS.txt.sig
```

- [Moonlight Qt 6.2.0 上游发布 · Upstream release](https://github.com/moonlight-stream/moonlight-qt/releases/tag/v6.2.0) · [对应源码 · Corresponding source](https://github.com/moonlight-stream/moonlight-qt/tree/v6.2.0) · [GPL-3.0](https://github.com/moonlight-stream/moonlight-qt/blob/v6.2.0/LICENSE)
- [Android 对应源码与构建说明 · Android source and build instructions](https://github.com/myucxy/ScreenBridge/tree/@TAG@/receiver/android) · [Moonlight Android 固定源码 · Pinned Moonlight Android source](https://github.com/moonlight-stream/moonlight-android/tree/b48494cb96bff23d8886c4775cc4f39a1075495d) · [GPL-3.0](https://github.com/moonlight-stream/moonlight-android/blob/b48494cb96bff23d8886c4775cc4f39a1075495d/LICENSE.txt) · [Android 发行证书指纹 · Android signer fingerprint](https://github.com/myucxy/ScreenBridge/blob/@TAG@/receiver/android/release-signer.sha256)
