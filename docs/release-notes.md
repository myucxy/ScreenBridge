## ScreenBridge @TAG@

构建提交 · Build commit `@COMMIT@`

## 简体中文

### 本版变更与验证范围

- **Debian 通用接收端正式更名与硬件自动探测（当前以 Dell Wyse 3040 为主要测试与适配机型）。**
  - **软件包更名与无缝迁移**：Debian 安装包正式更名为 `screenbridge-receiver_@VERSION@-1_amd64.deb`（声明 `Replaces/Breaks/Provides: wyse-3040-receiver`），已升级至 `v0.2.16` 的旧设备可直接免 SSH 在线平滑改名升级；保留旧命令符号链接与已有配对目录兼容，控制端界面标签统一由 `Wyse` 更新为 `Debian`。
  - **自动探测 GPU / VA-API 与解码能力**：启动时自动探测 Intel `iHD` / AMD `radeonsi` / Intel `i965` 或软件解码回退，现代 Debian 主机支持 HEVC 自适应协商与单次 H.264 自动回退；Dell Wyse 3040（CherryView）自动锁定 `i965 + H.264 + 32 Mbps`；将硬件驱动依赖放宽至 `Recommends`，仅在 CherryView / Wyse 3040 上按需部署 Intel DDX 配置，确保非 Intel Debian 主机安全开箱即用。
- **Linux 直触屏自动适配与持久 TLS 触控流（`POST /v3/touch/stream`）。**
  - 自动探测 Debian 直触式触摸屏（要求 `INPUT_PROP_DIRECT` 并通过最小权限 udev 规则仅放行触屏节点，零键盘/触控板越权），支持多点触控 120 Hz MOVE 合并、`SYN_DROPPED` 断流安全取消与非阻塞退出；无触屏设备零后台开销。
  - 新增能力协商的持久 TLS NDJSON 触控流通道（`touch_stream`），显著降低 Android / Win64 / Linux 触控回传延迟，旧版接收端自动回退长轮询（`/v3/touch/poll`）。
- **控制端三大体验与极致流畅升级。**
  - **控制端零卡顿重构**：彻底清除 WinForms UI 线程上的同步命名管道阻塞、重复 Win32 显示器枚举、同步配置读盘与 2 秒轮询重绘风暴；断开操作全异步化且保证虚拟屏预订回收线程安全；触控注入授权强制使用非缓存实时拓扑并显式拒绝与主屏重叠。
  - **显示布局画布缩放平移与防弹回**：新增鼠标滚轮以指针为锚点缩放（`40%–250%`）、空白/中键自由平移、浮动缩放条（`− / % / + / 适配`）、指针贴边自动平移退焦与实时松手落点虚线预览，彻底解决小窗口拖拽撞边失效弹回问题。
  - **更新页即开即下与逐设备接收端更新**：启动与打开设置即刻水合已校验缓存，检测到新版本后无需再点「检查更新」直接亮出「下载新版 vX.Y.Z」按钮；接收端更新区重构为全部已配对设备逐台卡片，按 Debian OTA / Win64 / Android 分别展示版本对比与对应更新操作。
- **验证范围**。
  - 已通过全量 Go 单元测试（含硬件自动探测、目录向后兼容、Linux evdev 多点触控/120 Hz 合并/`SYN_DROPPED`、持久 TLS 触控流测试）、Linux `amd64`/`arm64` 交叉编译与 `screenbridge-receiver` `.deb` 打包验证、Windows 控制端全量单元测试（含画布缩放、缓存水合、双证书吊销、UI 自动化布局测试）、Win64 接收端编译，以及 Codex 高级模型独立代码审查（全部 7 项 High 与 14 项 Medium 问题已逐项修复并复测通过）。

### 下载

- **Windows 发送端安装版（推荐）** `ScreenBridge-@VERSION@-Setup-x64.exe`：内置 `{app}\deps\`（Sunshine + 签名版 MttVDD 虚拟显示驱动），首次安装自动部署驱动、采集服务与局域网防火墙，支持自定义路径、快捷方式与开机自启。
- **Windows 绿色发送端** `ScreenBridge-@VERSION@-Windows-x64.exe`：单文件离线一体包，内置 .NET 运行时、Sunshine 与虚拟显示驱动（亦用于应用内一键自更新）。
- **Win64 绿色接收端预览** `ScreenBridge-Receiver-@VERSION@-Windows-x64-Preview.exe`：内置 Moonlight Qt 6.2.0，支持 HEVC / 4:4:4 文字锐利协商、持久 TLS 触控流与无边框全屏切换。
- **Android ARM64 接收端** `ScreenBridge-Receiver-@VERSION@-Android-arm64.apk`：适用于 Android 9 及以上版本，内置 Moonlight Android v12.2、最新帧呈现防排队、120 Hz 触控合批与持久 TLS 触控流。
- **Debian 13 amd64 通用接收端** `@DEBIAN_ASSET@`：支持自动探测 GPU 硬解与直触屏的 Debian 13 通用接收端（当前以 Dell Wyse 3040 为主要测试与适配机型），内置免 SSH 远程升级、修补版 Moonlight 与 AirPlay / DLNA 多屏空闲优先投屏。

## English

### Changes and verification scope

- **Generic Debian 13 receiver rename & hardware auto-probe (Dell Wyse 3040 as primary tested reference device).**
  - **Package rename & seamless migration**: Official Debian package renamed to `screenbridge-receiver_@VERSION@-1_amd64.deb` (`Replaces/Breaks/Provides: wyse-3040-receiver`), enabling SSH-free OTA rename upgrades from `v0.2.16`. Preserves legacy command symlinks and existing paired config directories; host UI platform tags updated from `Wyse` to `Debian`.
  - **Automatic GPU / VA-API & codec probing**: Automatically probes Intel `iHD`, AMD `radeonsi`, Intel `i965`, or software decode fallback across render nodes. Modern Debian GPUs negotiate HEVC with single-attempt H.264 fallback; Dell Wyse 3040 (CherryView) locks `i965 + H.264 + 32 Mbps`. Hardware-specific drivers and `xinput` are relaxed to `Recommends`, and the legacy Intel DDX Xorg snippet is installed conditionally only on CherryView/Wyse 3040 hardware.
- **Linux direct touchscreen auto-adaptation & persistent TLS touch stream (`POST /v3/touch/stream`).**
  - Auto-detects unambiguous direct touchscreens (`INPUT_PROP_DIRECT` + `ABS_MT_*`) using a minimal udev rule scoped strictly to `ID_INPUT_TOUCHSCREEN=1` (never keyboards/touchpads), with non-blocking evdev reads, `SYN_DROPPED` gesture cancellation, tracking-ID contact lifecycle, and 120 Hz MOVE coalescing. Zero overhead when no touchscreen is attached.
  - Adds capability-negotiated persistent TLS NDJSON touch streaming (`touch_stream`) over the existing pinned TLS control channel with bounded write deadlines and 64 KiB line caps, automatically falling back to `/v3/touch/poll` on older receivers.
- **Windows Host UX & zero-stutter performance overhaul.**
  - **Eliminated UI-thread stalls**: Replaced synchronous named-pipe status/stop calls with generation-guarded async probes and `StopAsync()`, added generation-invalidated Win32 display snapshot caching (while enforcing uncached fresh topology checks for touch authorization), added write-invalidated config/shortcut caches, enabled `DisplayGrid` double-buffering, and added fingerprint diffing to skip redundant 2-second poll redraws.
  - **Display layout canvas zoom, pan & edge-drag fix**: Added cursor-anchored mouse-wheel zoom (`40%–250%`), blank-area/middle-button pan, floating zoom HUD (`− / % / + / Fit`), pointer-proximity edge auto-pan with cursor-anchored zoom-out, and live ghost drop preview.
  - **Instant download button & per-receiver update cards**: Hydrates validated cached release metadata immediately on startup/open so detected updates show `Download vX.Y.Z` without an extra click, and redesigns receiver updates into per-device cards tailored to Debian OTA, Win64, and Android receivers.
- **Verification scope.**
  - Verified with full Go unit tests (hardware probe, backward-compatible state dirs, Linux evdev MT/coalescing/`SYN_DROPPED`, persistent TLS touch stream), Linux `amd64`/`arm64` cross-builds and `.deb` packaging, full Windows host unit tests, Win64 receiver build, and independent Codex high-model code review (all 7 High and 14 Medium findings resolved and re-verified).

### Downloads

- **Windows sender installer (recommended)** `ScreenBridge-@VERSION@-Setup-x64.exe`: Bundles `{app}\deps\` (Sunshine + signed MttVDD virtual display driver), automatically prepares the driver, capture service, and LAN firewall on first install, and supports custom install directory, shortcuts, and sign-in autostart.
- **Portable Windows sender** `ScreenBridge-@VERSION@-Windows-x64.exe`: Self-contained all-in-one executable bundling .NET runtime, Sunshine, and virtual display driver (also used by in-app self-update).
- **Portable Win64 receiver preview** `ScreenBridge-Receiver-@VERSION@-Windows-x64-Preview.exe`: Bundles Moonlight Qt 6.2.0 with HEVC / 4:4:4 negotiation, persistent TLS touch stream, and borderless fullscreen reveal.
- **Android ARM64 receiver** `ScreenBridge-Receiver-@VERSION@-Android-arm64.apk`: Requires Android 9 or later, includes Moonlight Android v12.2, latest-frame presentation, 120 Hz touch coalescing, and persistent TLS touch stream.
- **Debian 13 amd64 generic receiver** `@DEBIAN_ASSET@`: Generic Debian 13 receiver with GPU/VA-API & touchscreen auto-probe (Dell Wyse 3040 as primary tested device), SSH-free OTA updates, patched Moonlight player, and AirPlay / Android DLNA idle-first casting support.

## 校验与上游源码 · Verification and upstream source

- SHA-256 文件清单 · SHA-256 manifest `SHA256SUMS.txt`
- Ed25519 分离签名 · Detached Ed25519 signature `SHA256SUMS.txt.sig`
- 校验时，把清单和签名放在项目源码根目录，在该目录运行下方命令。工具使用仓库内置的发行公钥，验签后可将下载文件的 SHA-256 与清单比对。 · To verify, place the manifest and signature in the source checkout root and run the command below there. The tool uses the embedded release key. After verifying the signature, compare each download's SHA-256 with the manifest. [发行公钥 · Release public key](https://github.com/myucxy/ScreenBridge/blob/@TAG@/receiver/internal/updatesign/release-signing.pub)

```console
go -C receiver run ./cmd/screenbridge-sign verify -in ../SHA256SUMS.txt -sig ../SHA256SUMS.txt.sig
```

- [Moonlight Qt 6.2.0 上游发布 · Upstream release](https://github.com/moonlight-stream/moonlight-qt/releases/tag/v6.2.0) · [对应源码 · Corresponding source](https://github.com/moonlight-stream/moonlight-qt/tree/v6.2.0) · [GPL-3.0](https://github.com/moonlight-stream/moonlight-qt/blob/v6.2.0/LICENSE)
- [Android 对应源码与构建说明 · Android source and build instructions](https://github.com/myucxy/ScreenBridge/tree/@TAG@/receiver/android) · [Moonlight Android 固定源码 · Pinned Moonlight Android source](https://github.com/moonlight-stream/moonlight-android/tree/b48494cb96bff23d8886c4775cc4f39a1075495d) · [GPL-3.0](https://github.com/moonlight-stream/moonlight-android/blob/b48494cb96bff23d8886c4775cc4f39a1075495d/LICENSE.txt) · [Android 发行证书指纹 · Android signer fingerprint](https://github.com/myucxy/ScreenBridge/blob/@TAG@/receiver/android/release-signer.sha256)
