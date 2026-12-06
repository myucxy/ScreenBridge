## ScreenBridge @TAG@

构建提交 · Build commit `@COMMIT@`

## 简体中文

### 本版变更与验证范围

- **修复非 16 像素倍数屏幕（如 `1366 × 768`）误报「等待视频帧超时」**：
  - 修复接收端首帧解码确认逻辑（`playerEvidence.observe` 及旧单屏路径）仅字面匹配请求宽度的问题：当显示器为 `1366 × 768`、`1440 × 900`、`1600 × 900` 或竖屏 `768 × 1366` 等分辨率时，H.264/HEVC/AV1 编码按 8 / 16 / 32 / 64 像素块对齐（例如 `1366 × 768` 解码上下文为 `1376 × 768`），导致正常硬解渲染的画面在 18 秒后被误杀并报 `FIRST_FRAME_TIMEOUT`。
  - 新增 `matchesDecodedFrameSize` / `matchesAlignedDimension`，同时准确识别原始尺寸与编解码块对齐尺寸，并保留对启动 `1280 × 720` 测试解码的过滤，补齐多分辨率与竖屏单元测试。
- **包含 `v0.2.9` 全部控制端增强**：支持顶栏/左栏右键/设置三处删除接收端与全量本地配置/Sunshine 证书/空闲虚拟屏清理，以及同 IP 接收端重装身份变更识别与一键预填 IP 重新配对。
- **验证范围**：通过全套 Go 单元测试（含 `1366×768 → 1376×768 / 1368×768`、`1440×900 → 1440×904`、`1920×1080 → 1920×1088`、`3840×2160 → 3840×2176` 及竖屏校验）、`go vet`、Linux `amd64` 交叉编译、Windows 全套测试（0 警告 0 错误）及 `agy` 独立审查。

### 下载

- **Windows 发送端安装版（推荐）** `ScreenBridge-@VERSION@-Setup-x64.exe`：内置 `{app}\deps\`（Sunshine + 签名版 MttVDD 虚拟显示驱动），首次安装自动部署驱动、采集服务与局域网防火墙，支持自定义路径、快捷方式与开机自启。
- **Windows 绿色发送端** `ScreenBridge-@VERSION@-Windows-x64.exe`：单文件离线一体包，内置 .NET 运行时、Sunshine 与虚拟显示驱动（亦用于应用内一键自更新）。
- **Win64 绿色接收端预览** `ScreenBridge-Receiver-@VERSION@-Windows-x64-Preview.exe`：内置 Moonlight Qt 6.2.0，默认支持最高 3840 × 2160 偶数分辨率与 24–75 Hz 刷新率单活动主屏预览播放。
- **Debian 13 amd64 接收端** `@DEBIAN_ASSET@`：包含接收服务、等待页、更新组件、独立逐屏串流所用的修补版 Moonlight，以及 AirPlay / 安卓 DLNA 多屏空闲优先投屏支持。

## English

### Changes and verification scope

- **Fixed false `FIRST_FRAME_TIMEOUT` on non-16-aligned displays (e.g., `1366 × 768`)**:
  - Fixed receiver first-frame verification (`playerEvidence.observe` and legacy single-display path) that previously matched only literal `Reinit context to <width>x`. Displays such as `1366 × 768`, `1440 × 900`, `1600 × 900`, or portrait `768 × 1366` decode at codec block-aligned dimensions (8 / 16 / 32 / 64 px, e.g., `1376 × 768` for H.264), causing healthy VA-API streams to be terminated after 18 s with `FIRST_FRAME_TIMEOUT`.
  - Added `matchesDecodedFrameSize` / `matchesAlignedDimension` to recognize both exact and codec-block-aligned dimensions while still rejecting startup `1280 × 720` probe decodes, and added unit tests covering landscape and portrait alignments.
- **Includes all `v0.2.9` Windows host enhancements**: Receiver deletion with full local config/Sunshine cert/virtual display cleanup and same-IP reinstall identity detection with one-click pre-filled Re-pair.
- **Verification scope**: Passed all Go unit tests (including macroblock/CTU alignment tests), `go vet`, Linux `amd64` cross-build, Windows host & receiver test suites (0 warnings / 0 errors), and independent `agy` review.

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
