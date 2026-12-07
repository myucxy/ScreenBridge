## ScreenBridge @TAG@

构建提交 · Build commit `@COMMIT@`

## 简体中文

### 本版变更与验证范围

- **全链路低延迟性能优化与三档「性能与画质」模式。**
  - **统一双路径 Sunshine 配置与静态降帧**：用户态与 LocalSystem 采集服务共用 `SunshineConfigBuilder`，在永久保留局域网/广域网强制加密（`lan_encryption_mode = 2`）与输入隔离红线的前提下，将主机静态桌面重复编码降至 `minimum_fps_target = 10`（静止场景大幅降低主机 GPU 编码与接收端解码功耗），并在「设置 → 设备与诊断」新增 **均衡（推荐）/ 极速低延迟 / 文字锐利（Win64 4:4:4）** 三档可选。
  - **Wyse 严格锁定与 Win64 自动回退**：Wyse 3040 路由显式锁定 `H.264 4:2:0` 硬解并按双屏 32 Mbps 聚合预算控流（Android 20 Mbps 上限）；Win64 开放 HEVC 4:2:0 与可选 `--yuv444` 文字锐利模式，若首次启动异常退出或首帧超时则在当前租约内自动执行一次受控回退至 `H.264 4:2:0` 硬解；新增 `/v1/info` `quality_modes` 能力门控确保 100% 兼容旧版接收端。
  - **连接提速与主机零无效轮询**：`MultiDisplay.ReadSources()` 增加按 `WM_DISPLAYCHANGE` / `WM_DEVICECHANGE` / 拓扑应用失效的代际缓存，避免每 2 秒重复拉起 `display-probe.exe`；活动接收端改为并发轮询；Sunshine 就绪探测改为 `50→100→200 ms` 退避，首次视频配对去掉固定 800 ms 盲等，跨接收端支持 2 路有界并发连接与批次尾部统一虚拟屏回收。
  - **Android 最新帧呈现与抗 IDR 风暴**：`H264SurfaceDecoder` 输出线程非阻塞排空旧帧仅呈现最新有效帧，输入背压增加 `waitingForIdr` 干净恢复状态机与 500 ms IDR 冷却，API 28–29（如小米 6）单变量尝试 `KEY_OPERATING_RATE` 且失败自动回退。
  - **Android & Win64 触控 120 Hz MOVE 合并**：首帧移动即刻发出，高频拖动按 8 ms 合并，DOWN/UP/多指增减/CANCEL 严格保序，防止队列打满断流；Win64 等待页 75 ms 定时器改为仅在播放/触控期间运行。
- **Debian 双包名 OTA 无缝升级桥接**。
  - `updatesign`、`screenbridge-apply-update`、`receiver/update.go` 与 Windows `UpdateService` 提前同时白名单支持 `wyse-3040-receiver_*_amd64.deb` 与 `screenbridge-receiver_*_amd64.deb`（含离线 `apt-get` 跨包名平滑替换），为后续正式推出通用 Debian 接收端包名实现免 SSH 在线升级。
- **完整合入 `v0.2.15` 局域网按需扫描与六位码配对弹窗能力**。
- **验证范围**。
  - 已通过全量 Go 单元测试（含 Wyse H.264 锁定 / Win64 回退参数测试与双包名验签测试）、Windows 控制端全量单元测试（含性能档位、加密红线、聚合码率、拓扑缓存与局域网发现弹窗测试）、Win64 接收端编译、Android JDK 17 Java 编译校验，以及 Codex 高级模型方案复核与分支代码审查（全部 High/Medium 问题已修复）。

### 下载

- **Windows 发送端安装版（推荐）** `ScreenBridge-@VERSION@-Setup-x64.exe`：内置 `{app}\deps\`（Sunshine + 签名版 MttVDD 虚拟显示驱动），首次安装自动部署驱动、采集服务与局域网防火墙，支持自定义路径、快捷方式与开机自启。
- **Windows 绿色发送端** `ScreenBridge-@VERSION@-Windows-x64.exe`：单文件离线一体包，内置 .NET 运行时、Sunshine 与虚拟显示驱动（亦用于应用内一键自更新）。
- **Win64 绿色接收端预览** `ScreenBridge-Receiver-@VERSION@-Windows-x64-Preview.exe`：内置 Moonlight Qt 6.2.0，支持 HEVC / 4:4:4 文字锐利协商与单次自动 H.264 回退、120 Hz 触控合批、按需定时器与无边框全屏切换。
- **Android ARM64 接收端** `ScreenBridge-Receiver-@VERSION@-Android-arm64.apk`：适用于 Android 9 及以上版本，内置 Moonlight Android v12.2，新增最新帧呈现防排队、`waitingForIdr` 抗雪崩、120 Hz 触控合批与签名应用内更新下载。
- **Debian 13 amd64 接收端** `@DEBIAN_ASSET@`：包含接收服务、等待页、更新组件（已内置双包名平滑升级桥接）、修补版 Moonlight，以及 AirPlay / 安卓 DLNA 多屏空闲优先投屏支持。

## English

### Changes and verification scope

- **End-to-end low-latency performance optimizations & 3-tier Performance/Quality profiles.**
  - **Unified dual-path Sunshine config & static idle FPS drop**: Both user-mode `ManagedCapture` and LocalSystem `CaptureService` now share `SunshineConfigBuilder`, keeping mandatory LAN/WAN encryption (`lan_encryption_mode = 2`) and input isolation invariants intact while reducing idle re-encoding to `minimum_fps_target = 10`. Adds a **Balanced (recommended) / Ultra-low latency / Sharp text (Win64 4:4:4)** selector in Settings → Device and diagnostics.
  - **Explicit Wyse H.264 lock & Win64 automatic fallback**: Wyse routes stay strictly locked to `--video-codec H.264 --video-decoder hardware --no-yuv444 --no-hdr` with a 32 Mbps multi-display aggregate bitrate budget (20 Mbps cap for Android). Win64 enables HEVC 4:2:0 and optional `--yuv444` sharp-text negotiation with a single controlled in-lease fallback to H.264 4:2:0 on early exit or first-frame timeout. Gated via `/v1/info` `quality_modes` for 100% backward compatibility with older receivers.
  - **Faster connections & zero-waste host polling**: Caches `MultiDisplay.ReadSources()` by topology epoch (invalidated on `WM_DISPLAYCHANGE` / `WM_DEVICECHANGE` / apply, always fresh-checked before starting capture), parallelizes active receiver polling, speeds up Sunshine readiness (`50→100→200 ms`) and first-time video pairing (removing the fixed 800 ms sleep), and enables bounded 2-receiver concurrent connect with deferred batch virtual-display trimming.
  - **Android latest-frame presentation & IDR storm guard**: Drains queued decoded frames non-blockingly to present only the newest valid frame, adds an explicit `waitingForIdr` recovery state with 500 ms cooldown, and safely tries single-variable `KEY_OPERATING_RATE` on API 28–29 with clean-reconfigure fallback.
  - **Android & Win64 120 Hz touch MOVE coalescing**: Emits the first MOVE immediately, coalesces rapid drags at 8 ms while flushing pre-transition positions before DOWN/UP/CANCEL, and runs the Win64 75 ms overlay timer only while streaming or touch-authorized.
- **Debian dual-package-name OTA transition bridge.**
  - `updatesign`, `screenbridge-apply-update`, `receiver/update.go`, and Windows `UpdateService` now allowlist both `wyse-3040-receiver_*_amd64.deb` and `screenbridge-receiver_*_amd64.deb` (including offline `apt-get` rename transition), enabling zero-SSH OTA migration when switching to the generic Debian package name in the next milestone.
- **Includes all `v0.2.15` on-demand LAN discovery & 6-digit pairing dialog improvements.**
- **Verification scope.**
  - Verified with full Go unit tests (including Wyse H.264 lock, Win64 fallback args, and dual-package-name signature validation), full Windows host unit tests, Win64 receiver build, JDK 17 Android Java compilation, and independent Codex high-model architecture & code review (all High/Medium findings resolved).

### Downloads

- **Windows sender installer (recommended)** `ScreenBridge-@VERSION@-Setup-x64.exe`: Bundles `{app}\deps\` (Sunshine + signed MttVDD virtual display driver), automatically prepares the driver, capture service, and LAN firewall on first install, and supports custom install directory, shortcuts, and sign-in autostart.
- **Portable Windows sender** `ScreenBridge-@VERSION@-Windows-x64.exe`: Self-contained all-in-one executable bundling .NET runtime, Sunshine, and virtual display driver (also used by in-app self-update).
- **Portable Win64 receiver preview** `ScreenBridge-Receiver-@VERSION@-Windows-x64-Preview.exe`: Bundles Moonlight Qt 6.2.0 with HEVC / 4:4:4 negotiation & controlled H.264 fallback, 120 Hz touch coalescing, on-demand overlay timer, and borderless fullscreen reveal.
- **Android ARM64 receiver** `ScreenBridge-Receiver-@VERSION@-Android-arm64.apk`: Requires Android 9 or later, includes Moonlight Android v12.2, latest-frame presentation, `waitingForIdr` recovery, 120 Hz touch coalescing, and signed in-app update downloads.
- **Debian 13 amd64 receiver** `@DEBIAN_ASSET@`: Includes the receiver service, standby screen, updater (with dual-package-name OTA bridge), patched Moonlight player, and AirPlay / Android DLNA idle-first casting support.

## 校验与上游源码 · Verification and upstream source

- SHA-256 文件清单 · SHA-256 manifest `SHA256SUMS.txt`
- Ed25519 分离签名 · Detached Ed25519 signature `SHA256SUMS.txt.sig`
- 校验时，把清单和签名放在项目源码根目录，在该目录运行下方命令。工具使用仓库内置的发行公钥，验签后可将下载文件的 SHA-256 与清单比对。 · To verify, place the manifest and signature in the source checkout root and run the command below there. The tool uses the embedded release key. After verifying the signature, compare each download's SHA-256 with the manifest. [发行公钥 · Release public key](https://github.com/myucxy/ScreenBridge/blob/@TAG@/receiver/internal/updatesign/release-signing.pub)

```console
go -C receiver run ./cmd/screenbridge-sign verify -in ../SHA256SUMS.txt -sig ../SHA256SUMS.txt.sig
```

- [Moonlight Qt 6.2.0 上游发布 · Upstream release](https://github.com/moonlight-stream/moonlight-qt/releases/tag/v6.2.0) · [对应源码 · Corresponding source](https://github.com/moonlight-stream/moonlight-qt/tree/v6.2.0) · [GPL-3.0](https://github.com/moonlight-stream/moonlight-qt/blob/v6.2.0/LICENSE)
- [Android 对应源码与构建说明 · Android source and build instructions](https://github.com/myucxy/ScreenBridge/tree/@TAG@/receiver/android) · [Moonlight Android 固定源码 · Pinned Moonlight Android source](https://github.com/moonlight-stream/moonlight-android/tree/b48494cb96bff23d8886c4775cc4f39a1075495d) · [GPL-3.0](https://github.com/moonlight-stream/moonlight-android/blob/b48494cb96bff23d8886c4775cc4f39a1075495d/LICENSE.txt) · [Android 发行证书指纹 · Android signer fingerprint](https://github.com/myucxy/ScreenBridge/blob/@TAG@/receiver/android/release-signer.sha256)
