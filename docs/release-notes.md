## ScreenBridge @TAG@

构建提交 · Build commit `@COMMIT@`

## 简体中文

### 本版变更（预发布）

本版本包含 `v0.5.6-rc.1` 全部特性（接收端性能叠加开关、控制端内嵌实时串流诊断、现代硬件 AV1 自动解锁与有线低延迟 FEC 5%），并新增以下主机端与体验升级：

- **主机编码器、采集显卡与内存路径诊断**：按 Sunshine 每路独立工作进程权威日志解析当前实际使用的编码器（`h264_qsv` / `h264_nvenc` / `h264_amf` / `h264_mf` / `libx264`）、采集显卡与采集路径，在 Avalonia 控制端「连接与维护」页直观展示硬件编码状态或软件回退告警，在「设置与偏好 → 本机诊断」页汇总主机显卡与虚拟屏归属（轮询零额外磁盘 I/O）。
- **通用虚拟屏渲染显卡自动与手动选择**：结合 DXGI 独显/核显分类与 Windows Media Foundation H.264 硬件编码器探测，默认「自动」策略在独显与核显均支持硬编时优先独显，在独显无硬编能力（如 Radeon 535 / 部分无编码器独显）时自动回退至支持硬编的核显；同时支持在「本机诊断」手动切换「自动 / 核显 / 独显 / 恢复驱动默认」（串流中拦截切换，变更前自动备份 `vdd_settings.xml`、校验实体主屏位置并在异常时回滚）。实机 A/B 验证中，双显卡主机由 `Radeon 535 + libx264` 切换至 `Intel UHD Graphics 620 + h264_qsv` 且实体主屏保持 `(0,0)` 不变。
- **连接时按需弹窗授权虚拟显示配置（保持普通用户权限）**：控制端继续以标准用户最低权限运行，保留 Windows 静默开机自启。交互点击连接时，若检测到缺少虚拟显示驱动、适配器被禁用、虚拟屏数量不足或缺少所需自定义分辨率/刷新率，先校验本机与跨进程均无活动串流，再弹出清晰的中文/英文应用内确认框说明所需变更，经用户确认后单次唤起 UAC 完成配置并自动续连（同时完整保留已配置的 `<gpu><friendlyname>` 显卡偏好）；后台自动恢复路径绝不弹窗或提权。
- **远控隐私屏自动检测与扩展屏自动遮蔽（默认开启）**：在「设置与偏好 → 本机串流」新增「检测到其他远控隐私屏时自动遮蔽扩展屏」开关（默认开启，可随时开关并立即生效）。当本机被 UU 远程等远控软件开启全屏置顶防截屏隐私屏（`WDA_EXCLUDEFROMCAPTURE` / `WDA_MONITOR` 覆盖主实体屏 ≥ 95%，自动过滤全透明/色键边框叠加层）时，普通用户权限下每 500 ms 按需探测并复用现有 `HostDisplayState.Locked` 遮蔽通道自动隐藏 Linux / Windows / Android 全部扩展接收端画面、撤回触控授权，同时保留租约与多屏布局；退出隐私屏或关闭开关后自动恢复推流。
- **Windows 10 / 11 全窗体真圆角与统一深色标题栏**：主窗体与全部 6 个弹出对话框（设置与偏好、添加/重新配对接收端、确认弹窗、权限确认弹窗、布局方案命名、更新说明）全面升级为透明无边框真圆角框架（12 DIP 抗锯齿圆角 + `#344E6B` 外描边）与统一深色标题栏（`#0D1B2F` 背景 + `#1F344F` 底部分隔线 + 悬停深红反白关闭按钮），彻底消除 Windows 10 下的外露直角和原生白色对话框标题栏；支持避让标题栏的 8 向边缘缩放热区，以及不遮挡任务栏的工作区最大化、双击标题栏还原与按光标比例拖拽还原。
- **修复 90°/270° 竖屏（含 2K/4K）连接失败与分屏切回整屏卡在「正在等待可用的独立显示输出」**：将主机精确模式校验、虚拟显示驱动模式解析、界面校验与 Windows 接收端分辨率预检全部修正为长短边判定（`longSide <= 3840 && shortSide <= 2160`），彻底修复旋转 270° 后的 `1440×2560`、`2160×3840` 及分屏切回整屏无法连接的问题；在 `DisplayReservations.Bind` / `DisplayLayoutPlan.Bind` 入口自动去重历史 `outputs-*.json` 中冲突的重复 `MonitorPath`；确认旋转或布局变更后若本机虚拟屏缺少新竖屏分辨率，保留已确认配置并引导点击「连接」经应用内确认弹窗一键授权补齐。

### 下载与升级

| 文件 | 用途 |
| --- | --- |
| `ScreenBridge-@VERSION@-Setup-x64.exe` | Windows 10 22H2 / 11 x64 控制端一体安装包，含界面、后台、采集组件和虚拟显示驱动。 |
| `ScreenBridge-Receiver-@VERSION@-Windows-x64-Preview.exe` | Windows 10/11 x64 便携接收端，仍为预览版。 |
| `ScreenBridge-Receiver-@VERSION@-Android-arm64.apk` | Android 9 及以上 ARM64 接收端，同应用 ID 和发行签名的旧版可覆盖安装。 |
| `@DEBIAN_ASSET@` | Debian 13 amd64 / Xorg 接收端，适用于 Wyse 3040 等设备。 |

建议控制端与接收端一起升级（如已安装 `v0.5.6-rc.1` 接收端，本版隐私屏遮蔽复用现有协议无需额外变更，仅升级 Windows 控制端也可直接生效）。先断开串流并退出旧控制端，使用原目录安装，保留配对和方案。参见[使用说明与界面截图](https://github.com/myucxy/ScreenBridge/blob/@TAG@/README.md)。

### 验证范围和已知限制

本预发布版已通过完整自动化验证：Go 全量测试与 `go vet`、Windows 29 组测试（含编码器/采集路径解析、GPU 自动与手动选择、XML 备份与主屏回滚、连接前弹窗授权与跨进程空闲门控、隐私屏窗口分类/透明叠加过滤/`WindowsPower` 状态机、DPAPI 清理、AV1/FEC 与强加密不变量）、Avalonia 中英文常规/窄窗面板与布局烟雾测试、本机双显卡 QSV 硬编 A/B 实测与本机 UU 远程真实隐私屏探测验证，以及每一项特性的多轮 `agy` CLI 独立审查（均以零阻塞 `PASS` 收口）。**实体接收端（Win64 / Android / Wyse 3040 / 现代 Debian）端到端播放与隐私屏联动实机画面验收待本预发布版实测确认。**

## English

### Changes (Pre-release)

Includes all features from `v0.5.6-rc.1` (receiver performance overlay toggle, embedded live stream telemetry in the controller, modern hardware AV1 auto-unlock, and wired low-latency FEC 5%) plus the following host and desktop improvements:

- **Host encoder, capture adapter, and memory-path diagnostics**: Parses each Sunshine worker's authoritative log section for active encoder (`h264_qsv` / `h264_nvenc` / `h264_amf` / `h264_mf` / `libx264`), capture GPU, and memory path. Surfaces hardware encoding status or amber software-fallback warnings directly in Avalonia *Connection tools* and read-only host GPU / virtual display adapter ownership in *Settings → PC diagnostics* with zero extra per-poll disk I/O.
- **Universal automatic and manual virtual display render GPU selection**: Combines DXGI discrete/integrated classification with Windows Media Foundation H.264 hardware encoder probing. `Auto` prefers a hardware-encoding discrete GPU when both discrete and integrated GPUs support hardware encoding, and automatically falls back to a hardware-encoding integrated GPU when the discrete GPU lacks hardware encoding (e.g., Radeon 535). Manual buttons in *PC diagnostics* allow switching between `Auto`, `Integrated`, `Discrete`, and `Driver default` (blocked while streaming; backs up `vdd_settings.xml`, verifies physical primary stability, and rolls back on failure). Verified live in A/B testing (`Radeon 535 + libx264` → `Intel UHD Graphics 620 + h264_qsv` with physical primary unchanged at `(0,0)`).
- **Connect-time in-app authorization dialog before UAC (standard-user least privilege preserved)**: Keeps the controller running as a standard user so silent sign-in auto-start continues to work. When an interactive Connect requires driver installation, enabling a disabled virtual adapter, increasing virtual display capacity, or adding exact custom display modes, ScreenBridge verifies local and cross-process stream idleness, explains the required changes in a bilingual in-app confirmation dialog, requests UAC once upon approval, preserves any configured `<gpu><friendlyname>`, and resumes connecting automatically. Background recovery paths never prompt or elevate.
- **Remote privacy screen auto-detection and extended-display auto-cover (enabled by default)**: Added "Auto-hide extended displays on remote privacy screen" under *Settings and preferences → PC streaming* (enabled by default, applies immediately when toggled). While streaming, a lightweight 500 ms standard-user probe detects fullscreen topmost anti-capture privacy screens (`WDA_EXCLUDEFROMCAPTURE` / `WDA_MONITOR` covering ≥ 95% of the primary monitor, filtering out zero-alpha/color-keyed HUD borders) from tools such as UU Remote, immediately covers all Linux / Windows / Android receiver outputs via the existing `HostDisplayState.Locked` path, revokes touch return while keeping leases and display layouts intact, and automatically resumes streaming once the privacy screen exits or the toggle is turned off.
- **True rounded corners and unified dark titlebars on Windows 10 & 11 (main window and all dialogs)**: Upgraded the Avalonia main window and all 6 popup dialogs (*Settings*, *Add/Re-pair receiver*, *Confirm*, *Authorization prompt*, *Layout profile name*, *Release notes*) to a transparent borderless rounded chrome (12 DIP anti-aliased rounded corners, `#344E6B` crisp outline) with a unified dark `#0D1B2F` titlebar, `#1F344F` divider, and red-on-hover close button with white icon—eliminating protruding square corners and bright native white dialog titlebars on Windows 10. Includes 8-direction resize grips positioned clear of the caption buttons, plus taskbar-safe working-area maximize with double-click and cursor-anchored drag restore.
- **Fix 90°/270° portrait (2K/4K) connection failures and split-to-fullscreen "Waiting for an independent display output"**: Aligned host exact-mode validation, virtual display mode parsing, UI validation, and Windows receiver prechecks to use long/short-side bounds (`longSide <= 3840 && shortSide <= 2160`), fixing rotated `1440×2560` / `2160×3840` portrait displays and split-to-fullscreen transitions; added automatic deduplication of colliding `MonitorPath` entries from legacy `outputs-*.json` bindings; and smoothly handled missing portrait virtual modes after confirming a rotation or layout change so clicking *Connect* authorizes and adds the required portrait mode via the in-app dialog.

### Downloads and upgrades

| File | Purpose |
| --- | --- |
| `ScreenBridge-@VERSION@-Setup-x64.exe` | All-in-one controller for Windows 10 22H2 / 11 x64 with the UI, Windows backend, capture component and virtual display driver. |
| `ScreenBridge-Receiver-@VERSION@-Windows-x64-Preview.exe` | Portable Windows 10/11 x64 receiver, still in preview. |
| `ScreenBridge-Receiver-@VERSION@-Android-arm64.apk` | Android 9 or later on ARM64. Updates older builds with the same application ID and release signature. |
| `@DEBIAN_ASSET@` | Debian 13 amd64 / Xorg receiver for devices including Wyse 3040. |

Upgrading controller and receivers together is recommended (if receivers are already on `v0.5.6-rc.1`, privacy-screen auto-cover reuses the existing lock-cover protocol with no receiver protocol changes). Disconnect streams and exit the old controller before installing in the same directory to keep pairings and plans. See the [guide and screenshots](https://github.com/myucxy/ScreenBridge/blob/@TAG@/README.md).

### Verification and limitations

Automated verification passed for the full Go suite and `go vet`, all 29 Windows host test groups (covering encoder/path parsing, auto/manual render GPU policy, XML backup and primary-display rollback, connect-time authorization and cross-process idle guards, privacy-window classification / transparent-overlay filtering / `WindowsPower` state transitions, DPAPI cleanup, AV1/FEC, and mandatory encryption invariants), Chinese/English regular and narrow Avalonia dashboard/layout smoke checks, live dual-GPU QSV A/B verification, live UU Remote privacy-screen detection on Windows 10, and multi-round independent `agy` CLI reviews (all closing `PASS` with zero blockers). **Physical-device end-to-end playback and live receiver privacy-cover verification across Win64 / Android / Wyse 3040 / modern Debian remain pending validation on this pre-release.**

## 校验与上游源码 · Verification and upstream source

- SHA-256 文件清单 · SHA-256 manifest `SHA256SUMS.txt`
- Ed25519 分离签名 · Detached Ed25519 signature `SHA256SUMS.txt.sig`
- 将清单和签名放入源码根目录并执行下方命令，验签后比对下载文件的 SHA-256。 · Place the manifest and signature in the source checkout root, run the command below and compare each download's SHA-256 with the verified manifest. [发行公钥 · Release public key](https://github.com/myucxy/ScreenBridge/blob/@TAG@/receiver/internal/updatesign/release-signing.pub)

```console
go -C receiver run ./cmd/screenbridge-sign verify -in ../SHA256SUMS.txt -sig ../SHA256SUMS.txt.sig
```

- [Moonlight Qt 6.2.0 上游发布 · Upstream release](https://github.com/moonlight-stream/moonlight-qt/releases/tag/v6.2.0) · [对应源码 · Corresponding source](https://github.com/moonlight-stream/moonlight-qt/tree/v6.2.0) · [GPL-3.0](https://github.com/moonlight-stream/moonlight-qt/blob/v6.2.0/LICENSE)
- [Android 对应源码与构建说明 · Android source and build instructions](https://github.com/myucxy/ScreenBridge/tree/@TAG@/receiver/android) · [Moonlight Android 固定源码 · Pinned Moonlight Android source](https://github.com/moonlight-stream/moonlight-android/tree/b48494cb96bff23d8886c4775cc4f39a1075495d) · [GPL-3.0](https://github.com/moonlight-stream/moonlight-android/blob/b48494cb96bff23d8886c4775cc4f39a1075495d/LICENSE.txt) · [Android 发行证书指纹 · Android signer fingerprint](https://github.com/myucxy/ScreenBridge/blob/@TAG@/receiver/android/release-signer.sha256)
