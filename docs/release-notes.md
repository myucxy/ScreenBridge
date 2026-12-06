## ScreenBridge @TAG@

构建提交 · Build commit `@COMMIT@`

## 简体中文

### 本版变更与验证范围

- **Windows `Win + L` 锁屏不断流与亮灭同步**：新增 `ScreenBridgeCapture`（`LocalSystem` 权限）采集服务，将经 SHA-256 校验的内置 Sunshine 隔离部署于管理员只写目录 `%ProgramFiles%\ScreenBridge\CaptureService\`，并在当前交互会话中运行，使 `Win + L` 切入安全桌面期间视频流不中断；同时保持锁屏期间同步控制端息屏/亮屏状态至接收端。未安装服务时自动无缝回退至用户态采集。
- **多屏并行恢复与唤醒兜底**：多屏停流与重连改为并行执行，解锁宽限期内瞬态重试间隔由 12 秒缩短至 2 秒，租约自动恢复超时延长至 18 秒，并补齐唤醒后 `HostDisplay == "off"` 兜底。
- **默认支持 2K 与 4K 屏幕**：Windows 主机端与接收端默认直接支持 **4K（3840 × 2160 @ 60 Hz）**、**2K（2560 × 1440 @ 60 Hz）** 与 **1080p（1920 × 1080 @ 60 Hz）**，码率上限提至 80 Mbps，4K 串流自动切换 `--video-codec auto` 硬件解码；设置内实验开关调整为仅控制 75 Hz 高刷新率模式。
- **设置页高 DPI 下拉框修复**：修复「设置 → 设备与诊断」中「显示方式」与「闲置熄屏」下拉框在不同 DPI 下因容器未随行高重排而被裁切半个高度的问题，并确保跨屏切回低 DPI 时可正常缩放。
- **验证范围**：通过全套 Go（含 4K 播放校验）与 Windows 控制端/接收端单元测试（0 警告 0 错误）、`--dashboard-readonly` 实机设置页截图核验，以及 `agy` 独立安全审查（全部高/中/低危建议均已加固）。物理机多屏 `Win + L` 锁屏长连与 4K 实体屏串流请按装机后实测为准（已有电脑升级后请运行新版安装包或在「设置 → 设备与诊断」点一次「一键准备 Windows」以注册采集服务）。

### 下载

- **Windows 发送端安装版（推荐）** `ScreenBridge-@VERSION@-Setup-x64.exe`：内置 `{app}\deps\`（Sunshine + 签名版 MttVDD 虚拟显示驱动），首次安装自动部署驱动、采集服务与局域网防火墙，支持自定义路径、快捷方式与开机自启。
- **Windows 绿色发送端** `ScreenBridge-@VERSION@-Windows-x64.exe`：单文件离线一体包，内置 .NET 运行时、Sunshine 与虚拟显示驱动（亦用于应用内一键自更新）。
- **Win64 绿色接收端预览** `ScreenBridge-Receiver-@VERSION@-Windows-x64-Preview.exe`：内置 Moonlight Qt 6.2.0，默认支持最高 3840 × 2160 偶数分辨率与 24–75 Hz 刷新率单活动主屏预览播放。
- **Debian 13 amd64 接收端** `@DEBIAN_ASSET@`：包含接收服务、等待页、更新组件和独立逐屏串流所用的修补版 Moonlight。

## English

### Changes and verification scope

- **Unbroken streaming across Windows `Win + L` lock screen with display power sync**: Added the `ScreenBridgeCapture` (`LocalSystem`) Windows service isolating the SHA-256-verified Sunshine runtime, immutable apps config, and slot state/certs/logs under Admin-only `%ProgramFiles%\ScreenBridge\CaptureService\`. Launching capture in the active interactive session preserves DXGI Desktop Duplication across `WinSta0\Winlogon`, while Windows lock-screen display off/on events continue synchronizing receiver display power. Automatically falls back to user-mode capture if the service is not installed.
- **Parallel multi-display recovery & wake guard**: Parallelized multi-display stop/start reconciliation, reduced post-unlock transient retry delay from 12 s to 2 s, extended automatic lease restoration timeout to 18 s, and added a proactive wake guard when `HostDisplay == "off"`.
- **Default 2K and 4K display support**: Enabled **4K (3840 × 2160 @ 60 Hz)**, **2K (2560 × 1440 @ 60 Hz)**, and **1080p (1920 × 1080 @ 60 Hz)** by default across both Windows host and receivers (up to 80 Mbps, with `--video-codec auto` for 4K hardware decoding). The Settings toggle now specifically gates 75 Hz refresh rate modes.
- **Settings DPI ComboBox fix**: Fixed `Display mode` and `Screen standby` dropdowns in Settings → Device and diagnostics being clipped to half height across DPIs, and ensured reversible sizing when moving between high-DPI and standard-DPI monitors.
- **Verification scope**: Passed all Go (including 4K playback checks), Windows host, and Windows receiver unit tests (0 warnings / 0 errors), `--dashboard-readonly` live UI verification, and independent `agy` security review with all findings hardened. Existing PCs upgrading via in-app update should run **Settings → Device and diagnostics → Prepare Windows** once (or run the Setup installer) to register `ScreenBridgeCapture`.

### Downloads

- **Windows sender installer (recommended)** `ScreenBridge-@VERSION@-Setup-x64.exe`: Bundles `{app}\deps\` (Sunshine + signed MttVDD virtual display driver), automatically prepares the driver, capture service, and LAN firewall on first install, and supports custom install directory, shortcuts, and sign-in autostart.
- **Portable Windows sender** `ScreenBridge-@VERSION@-Windows-x64.exe`: Self-contained all-in-one executable bundling .NET runtime, Sunshine, and virtual display driver (also used by in-app self-update).
- **Portable Win64 receiver preview** `ScreenBridge-Receiver-@VERSION@-Windows-x64-Preview.exe`: Bundles Moonlight Qt 6.2.0 and now supports single active primary monitor preview playback up to 3840 × 2160 (even dimensions, 24–75 Hz).
- **Debian 13 amd64 receiver** `@DEBIAN_ASSET@`: Includes the receiver service, standby screen, updater, and patched Moonlight player for independent per-display streaming.

## 校验与上游源码 · Verification and upstream source

- SHA-256 文件清单 · SHA-256 manifest `SHA256SUMS.txt`
- Ed25519 分离签名 · Detached Ed25519 signature `SHA256SUMS.txt.sig`
- 校验时，把清单和签名放在项目源码根目录，在该目录运行下方命令。工具使用仓库内置的发行公钥，验签后可将下载文件的 SHA-256 与清单比对。 · To verify, place the manifest and signature in the source checkout root and run the command below there. The tool uses the embedded release key. After verifying the signature, compare each download's SHA-256 with the manifest. [发行公钥 · Release public key](https://github.com/myucxy/ScreenBridge/blob/@TAG@/receiver/internal/updatesign/release-signing.pub)

```console
go -C receiver run ./cmd/screenbridge-sign verify -in ../SHA256SUMS.txt -sig ../SHA256SUMS.txt.sig
```

- [Moonlight Qt 6.2.0 上游发布 · Upstream release](https://github.com/moonlight-stream/moonlight-qt/releases/tag/v6.2.0) · [对应源码 · Corresponding source](https://github.com/moonlight-stream/moonlight-qt/tree/v6.2.0) · [GPL-3.0](https://github.com/moonlight-stream/moonlight-qt/blob/v6.2.0/LICENSE)
