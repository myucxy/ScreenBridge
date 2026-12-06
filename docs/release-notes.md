## ScreenBridge @TAG@

构建提交 · Build commit `@COMMIT@`

## 简体中文

### 本版变更与验证范围

- **Wyse 3040 接收端新增 Apple AirPlay 与安卓 / 小米 DLNA 投屏**：
  - **Apple AirPlay（iPhone / iPad / Mac）**：由 `wyse-receiver-agent` 托管 `uxplay`（基于 GStreamer `i965` VA-API 硬件解码，通过 `avahi-daemon` 广播），并通过 `xdotool` + `xprop` 去边框持续将画面精确锚定至目标物理显示器。
  - **安卓 / 小米 DLNA MediaRenderer**：原生 Go 实现 SSDP（`239.255.255.250:1900`）发现与 UPnP `AVTransport:1` / `RenderingControl:1` 控制，兼容哔哩哔哩、小米相册/视频、腾讯、爱奇艺等 App 内「TV 投屏」按钮；播放由 `mpv`（`--hwdec=vaapi --vo=gpu --no-border --ytdl=no --load-scripts=no`）严格限定于目标物理显示器区域，支持暂停、恢复、停止与音量/静音控制，并对媒体 URL 执行协议/非规范 IP/链路本地/回环/控制端口 `47995` 与 DNS 解析 SSRF 拦截。
- **多屏空闲优先智能仲裁（绝不打断 Windows 扩展屏）**：
  - 全部在线屏空闲时优先投向主屏（设备名 `ScreenBridge`）；
  - 当 1 块屏正在扩展 Windows、另 1 块在线屏空闲时，自动将 AirPlay 与 DLNA 路由至空闲在线显示器（设备名 `ScreenBridge (<接口>)`，并发时 AirPlay 建议分辨率上限 1080p），绝不中断已连接的 Windows 扩展屏；
  - 全部在线屏均在扩展 Windows 时自动暂停 AirPlay 与 DLNA 广播，待任一屏幕断开空闲后立即恢复；
  - 外部投屏期间保持 DPMS 亮屏且两路外部投屏互斥；Windows 若尝试向正被投屏占用的屏幕发起扩展会收到 `409 CAST_IN_USE`，显示器列表高亮展示「AirPlay 投屏中 / DLNA 投屏中」，不影响扩展至其余空闲屏；已配对主机可通过 `POST /v3/cast/stop` 主动停止外部投屏；Wyse 等待页仅隐藏正在投屏的屏幕遮罩并在空闲屏底部提示就绪/占用状态。
- **平滑升级与存量 Wyse 启用说明**：投屏运行依赖置于 `.deb` 的 `Recommends:`，不破坏旧版 Wyse 在线 OTA `dpkg -i` 升级。全新 `sudo apt install` 自动配齐依赖；通过在线 OTA 升级的存量 Wyse 如需启用 AirPlay / DLNA，只需在终端执行一次：
  ```bash
  sudo apt update && sudo apt install uxplay avahi-daemon mpv xdotool gstreamer1.0-plugins-base gstreamer1.0-plugins-good gstreamer1.0-plugins-bad gstreamer1.0-libav gstreamer1.0-vaapi
  ```
- **验证范围**：通过全套 Go 单元测试（含多屏空闲仲裁、DLNA SSRF/XML/UTF-8 与并发冲突测试）、`go vet`、Linux `amd64` 交叉编译、`receiver.py` 语法检查、Windows 发送端/接收端全量测试（0 警告 0 错误）及 `agy` 独立安全/并发审查（12 项意见已全部落实）。Wyse 3040 实机上多屏并发 Windows 扩展 + AirPlay / 安卓 DLNA 画面呈现请以实机升级测试为准。

### 下载

- **Windows 发送端安装版（推荐）** `ScreenBridge-@VERSION@-Setup-x64.exe`：内置 `{app}\deps\`（Sunshine + 签名版 MttVDD 虚拟显示驱动），首次安装自动部署驱动、采集服务与局域网防火墙，支持自定义路径、快捷方式与开机自启。
- **Windows 绿色发送端** `ScreenBridge-@VERSION@-Windows-x64.exe`：单文件离线一体包，内置 .NET 运行时、Sunshine 与虚拟显示驱动（亦用于应用内一键自更新）。
- **Win64 绿色接收端预览** `ScreenBridge-Receiver-@VERSION@-Windows-x64-Preview.exe`：内置 Moonlight Qt 6.2.0，默认支持最高 3840 × 2160 偶数分辨率与 24–75 Hz 刷新率单活动主屏预览播放。
- **Debian 13 amd64 接收端** `@DEBIAN_ASSET@`：包含接收服务、等待页、更新组件、独立逐屏串流所用的修补版 Moonlight，以及 AirPlay / 安卓 DLNA 多屏空闲优先投屏支持。

## English

### Changes and verification scope

- **Apple AirPlay & Android / Xiaomi DLNA casting on Wyse 3040 receiver**:
  - **Apple AirPlay (iPhone / iPad / Mac)**: Managed `uxplay` lifecycle using GStreamer `i965` VA-API hardware decoding and `avahi-daemon` discovery, continuously pinned borderless (`xdotool` + `xprop`) to the exact target display geometry.
  - **Android / Xiaomi DLNA MediaRenderer**: Built-in Go SSDP (`239.255.255.250:1900`, LAN-only and rate-limited) + UPnP `AVTransport:1` / `RenderingControl:1` SOAP server compatible with in-app TV Cast buttons (Bilibili, Xiaomi Gallery/Video, iQiyi, etc.). Media plays via hardened `mpv` (`--hwdec=vaapi --vo=gpu --no-border --ytdl=no --load-scripts=no --demuxer-lavf-o=protocol_whitelist=http,https,tcp,tls,crypto`) pinned strictly to the target monitor geometry, with syntax + non-canonical IP + loopback/link-local/port-`47995` + DNS-resolved SSRF protection.
- **Smart multi-display idle-first arbitration (never interrupts active Windows extended displays)**:
  - All online displays idle → targets the primary display (`ScreenBridge`).
  - One display extending Windows while another online display is idle → automatically routes AirPlay and DLNA strictly to the idle online display (`ScreenBridge (<connector>)`, capping AirPlay resolution hint to 1080p during concurrent Windows streaming) without disturbing the Windows extended display.
  - All online displays extending Windows → automatically suspends AirPlay and sends DLNA `ssdp:byebye`, resuming immediately once any display becomes idle.
  - Keeps DPMS awake during active casting, enforces at most one active external cast at a time, returns `409 CAST_IN_USE` if Windows targets a cast-occupied display (displayed as "AirPlay casting" / "DLNA casting" on Windows while remaining idle displays can still be extended), allows paired hosts to stop casting via `POST /v3/cast/stop`, and hides only the casting display's standby overlay on Wyse.
- **Non-breaking upgrades & enabling on existing Wyse receivers**: Casting runtime packages are declared under `Recommends:` so existing OTA `dpkg -i` upgrades never fail. Fresh `sudo apt install` installs them automatically; existing OTA-upgraded Wyse devices can enable AirPlay/DLNA anytime with:
  ```bash
  sudo apt update && sudo apt install uxplay avahi-daemon mpv xdotool gstreamer1.0-plugins-base gstreamer1.0-plugins-good gstreamer1.0-plugins-bad gstreamer1.0-libav gstreamer1.0-vaapi
  ```
- **Verification scope**: Passed all Go unit tests (including multi-display idle arbitration, DLNA SSRF/XML/UTF-8, and conflict tests), `go vet`, Linux `amd64` cross-build, `receiver.py` syntax check, Windows host & receiver test suites (0 warnings / 0 errors), and independent `agy` security & concurrency review (all 12 findings fixed). On-device Wyse 3040 dual-display concurrent Windows + AirPlay/DLNA playback should be validated on target hardware after upgrading.

### Downloads

- **Windows sender installer (recommended)** `ScreenBridge-@VERSION@-Setup-x64.exe`: Bundles `{app}\deps\` (Sunshine + signed MttVDD virtual display driver), automatically prepares the driver, capture service, and LAN firewall on first install, and supports custom install directory, shortcuts, and sign-in autostart.
- **Portable Windows sender** `ScreenBridge-@VERSION@-Windows-x64.exe`: Self-contained all-in-one executable bundling .NET runtime, Sunshine, and virtual display driver (also used by in-app self-update).
- **Portable Win64 receiver preview** `ScreenBridge-Receiver-@VERSION@-Windows-x64-Preview.exe`: Bundles Moonlight Qt 6.2.0 and supports single active primary monitor preview playback up to 3840 × 2160 (even dimensions, 24–75 Hz).
- **Debian 13 amd64 receiver** `@DEBIAN_ASSET@`: Includes the receiver service, standby screen, updater, patched Moonlight player for independent per-display streaming, and AirPlay / Android DLNA idle-first casting support.

## 校验与上游源码 · Verification and upstream source

- SHA-256 文件清单 · SHA-256 manifest `SHA256SUMS.txt`
- Ed25519 分离签名 · Detached Ed25519 signature `SHA256SUMS.txt.sig`
- 校验时，把清单和签名放在项目源码根目录，在该目录运行下方命令。工具使用仓库内置的发行公钥，验签后可将下载文件的 SHA-256 与清单比对。 · To verify, place the manifest and signature in the source checkout root and run the command below there. The tool uses the embedded release key. After verifying the signature, compare each download's SHA-256 with the manifest. [发行公钥 · Release public key](https://github.com/myucxy/ScreenBridge/blob/@TAG@/receiver/internal/updatesign/release-signing.pub)

```console
go -C receiver run ./cmd/screenbridge-sign verify -in ../SHA256SUMS.txt -sig ../SHA256SUMS.txt.sig
```

- [Moonlight Qt 6.2.0 上游发布 · Upstream release](https://github.com/moonlight-stream/moonlight-qt/releases/tag/v6.2.0) · [对应源码 · Corresponding source](https://github.com/moonlight-stream/moonlight-qt/tree/v6.2.0) · [GPL-3.0](https://github.com/moonlight-stream/moonlight-qt/blob/v6.2.0/LICENSE)
