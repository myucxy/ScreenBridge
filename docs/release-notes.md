## ScreenBridge @TAG@

构建提交 · Build commit `@COMMIT@`

## 简体中文

### 本版变更与验证范围

- **多主机按屏共享与单屏独立息屏（Debian 与 Win64 双端功能完全一致）。**
  - **多台控制端并发共享同一接收端**：当接收端接入多块显示器时，多台已配对的 Windows 控制端（如 PC A 与 PC B）可通过 `X-ScreenBridge-Sharing: per-output` 并发连接同一接收端的不同物理屏幕（如 A 用屏幕 1、B 用屏幕 2）；已占用的显示器在另一台电脑上标记为「其他主机使用中」且不可勾选，后端强制校验归属并拒绝越权抢占或停止（`409 OUTPUT_IN_USE`），同时严格隐藏其他主机的 IP 与流配置；任一主机断开或租约超时仅释放其自身占用的屏幕，互不干扰；镜像/传统单屏模式仍严格使用独占租约。
  - **单屏独立息屏而不影响兄弟屏**：多主机共享期间，若仅某台主机锁屏或息屏，接收端先停止该主机画面并建立单屏休眠占位，Debian 按「DRM 绑定 I2C 总线精确 DDC/CI → 基于实时快照的原子 `xrandr --off`（保留全部未休眠兄弟屏几何与刷新率）→ 纯黑遮罩」三级策略独立息屏，Win64 提供同款单屏纯黑遮罩，同时屏蔽 AirPlay / DLNA 抢占；仅当全部已连接主机均息屏时才触发整机 DPMS 待机。
  - **Win64 接收端多屏完整同步**：取消 Win64 单屏限制，支持多显示器全屏待机覆盖与按目标显示器坐标精确落位验证后再揭示 Moonlight 无边框窗口，彻底同步 Debian 接收端体验。
- **接收端右下角版本信息与点击下载升级（Debian + Win64 双端支持）。**
  - 待机页右下角常驻显示当前版本与平台标识；后台自动探测最新已签名 GitHub Release 后，高亮展示可点击的升级入口：
    - **Debian 接收端**：点击后自动下载并执行 Ed25519 + SHA-256 验签；空闲时直接触发 `screenbridge-apply-now.service` 在线应用升级，有活跃会话或投屏时安全暂存供下次重启自动升级。
    - **Win64 接收端**：点击下载并验签新版本后，点击直接执行二次锁定校验并一键重启切换至新版本（自动继承原有启动参数）。
- **实体电源键交互与 5 秒电源菜单 OSD（Debian + Win64 双端支持）。**
  - **Debian 接收端**：部署最小权限 `logind` 配置（`HandlePowerKey=ignore` / `HandlePowerKeyLongPress=ignore`，卸载包时自动还原）、仅放行只读 ACPI 电源键节点的 udev 规则（`0440` + `KEY_POWER` 能力位核验，绝不触碰键盘）以及窄化 `sudoers` 白名单（仅允许 `systemctl reboot` / `poweroff`）。息屏状态下短按（`< 600ms`）唤醒屏幕；亮屏时稍长按（`≥ 600ms`）调出「重启设备 / 关闭电源 / 取消」OSD 菜单，短按切换并重置 5 秒倒计时、长按（`≥ 700ms`）确认、5 秒无操作自动关闭；亦支持鼠标/触控点击右上角电源按钮打开。
  - **Win64 接收端**：因 Windows 内核不向用户态暴露实体电源键按下时长，提供完全同款的 5 秒电源菜单 OSD，可通过右上角「电源」按钮或全局快捷键 `Ctrl+Alt+Shift+P`（串流中亦可唤出）打开，支持方向键/点击切换与确认，执行重启电脑、关闭电脑或退出接收端。
- **控制端关闭到托盘与仅保留安装版发布。**
  - 点击控制端窗口右上角 `×` 时不再直接退出，而是隐藏至系统托盘并在后台保持连接与服务运行（首次提示托盘说明），仅通过托盘右键「退出」、更新重启或 Windows 关机才真正退出。
  - 自 `v0.4.0` 起停止发布 Windows 单文件绿色版（`ScreenBridge-*-Windows-x64.exe`），仅发布官方安装版 `ScreenBridge-@VERSION@-Setup-x64.exe`；应用内自更新通过原桌面用户会话中的未提权临时助手等待原进程完全退出、持 `FileShare.Read` 只读锁完成 SHA-256 校验并静默执行 `Setup-x64.exe`，校验安装退出码为 0 后直接以原桌面用户身份重新拉起（确保 DPAPI 配对凭据与原会话一致）。
  - **从 `v0.3.0` 升级说明**：由于旧版 `v0.3.0` 客户端内置更新器仅识别已移除的单文件绿色版，首次从 `v0.3.0` 升级至 `v0.4.0` 请手动下载并运行 `ScreenBridge-@VERSION@-Setup-x64.exe`；安装 `v0.4.0` 后，后续版本将自动通过安装版静默自更新。
- **验证范围**。
  - 已通过全量 Go 单元测试（含多主机并发按屏共享、归属隔离、单屏独立息屏与整机 DPMS 切换、传统独占租约兼容、电源键状态机与 `evdev` 解析、Linux 发布包 Ed25519 验签测试）、Linux `amd64`/`arm64` 交叉编译与 `screenbridge-receiver` `.deb` 打包检查、Windows 控制端与 Win64 接收端全量 `.NET 10` 编译与单元测试（0 警告 0 错误），并完成两轮 Codex 高级模型独立代码审查与关键阻塞项闭环修复。

### 下载

- **Windows 发送端安装版** `ScreenBridge-@VERSION@-Setup-x64.exe`：唯一官方 Windows 控制端安装包，内置 `{app}\deps\`（Sunshine + 签名版 MttVDD 虚拟显示驱动），首次安装自动部署驱动、采集服务与局域网防火墙，支持自定义路径、快捷方式、开机自启与后续应用内静默自更新。
- **Win64 绿色接收端** `ScreenBridge-Receiver-@VERSION@-Windows-x64-Preview.exe`：内置 Moonlight Qt 6.2.0，支持多显示器并发共享、单屏纯黑休眠、HEVC / 4:4:4 协商、右下角版本与一键升级、全局快捷键电源菜单 OSD 与持久 TLS 触控流。
- **Android ARM64 接收端** `ScreenBridge-Receiver-@VERSION@-Android-arm64.apk`：适用于 Android 9 及以上版本，内置 Moonlight Android v12.2、最新帧呈现防排队、120 Hz 触控合批与持久 TLS 触控流。
- **Debian 13 amd64 通用接收端** `@DEBIAN_ASSET@`：支持多主机按屏共享、单屏独立息屏、实体电源键唤醒与 5 秒电源菜单 OSD、右下角版本与点击升级、GPU 硬解与直触屏自动探测（当前以 Dell Wyse 3040 为主要测试与适配机型），内置免 SSH 远程升级与 AirPlay / DLNA 空闲优先投屏。

## English

### Changes and verification scope

- **Multi-host per-output sharing & per-display independent sleep (full Debian and Win64 parity).**
  - **Concurrent multi-PC sharing on one receiver**: When multiple displays are attached to a receiver, multiple paired Windows hosts (e.g., PC A and PC B) can simultaneously stream to different physical monitors using `X-ScreenBridge-Sharing: per-output`. Occupied displays are shown as "In use by another PC" (unchecked and disabled) on sibling hosts, backend ownership checks reject preemption or cross-host stops (`409 OUTPUT_IN_USE`), and peer IPs/profiles are strictly redacted. Disconnecting or lease expiration cleans up only that host's outputs. Mirror/legacy v1 playback remains strictly exclusive.
  - **Per-display independent sleep**: When one host sleeps while another remains active, the receiver stops only the sleeping host's streams and holds a connector reservation. Debian uses a 3-tier strategy (DRM I2C-bus-verified DDC/CI → fresh-snapshot atomic `xrandr --off` preserving sibling geometry/refresh → pure-black overlay) while Win64 uses per-display blackout covers; AirPlay/DLNA casting is blocked from claiming sleeping outputs. Whole-machine DPMS standby triggers only when all connected hosts are asleep.
  - **Win64 receiver multi-display parity**: Lifts the single-display preview restriction on Win64, adding multi-monitor standby covers and verified per-monitor placement of borderless Moonlight windows before reveal.
- **Receiver bottom-right version display & click-to-upgrade (Debian + Win64).**
  - Always displays current version and platform in the bottom-right corner and highlights a clickable upgrade badge when a newer Ed25519-signed GitHub Release is detected:
    - **Debian**: Downloads and verifies Ed25519 + SHA-256 on click, applying immediately via `screenbridge-apply-now.service` when idle or staging cleanly for next reboot when active hosts/casts exist.
    - **Win64**: Downloads and verifies the new receiver EXE, then performs a locked SHA-256 re-verification and one-click relaunch preserving original command-line arguments.
- **Physical power button interaction & 5-second Power Menu OSD (Debian + Win64).**
  - **Debian**: Ships minimal `logind` drop-in (`HandlePowerKey=ignore`, `HandlePowerKeyLongPress=ignore`, restored on package removal), read-only `0440` udev rules restricted to ACPI power buttons verified by `KEY_POWER` capability bits (never keyboards), and narrow `sudoers` allowlist (`systemctl reboot` / `poweroff`). Short press (`< 600ms`) wakes a sleeping screen; hold (`>= 600ms`) opens the `Reboot / Power Off / Cancel` OSD; short press cycles options and resets the 5-second auto-close timer; hold (`>= 700ms`) confirms. Also accessible via the top-right Power button.
  - **Win64**: Because Windows does not expose physical power-button hold durations to user-mode Win32 apps, Win64 provides a matching 5-second Power Menu OSD (`Reboot / Power Off / Exit Receiver / Cancel`) accessible via the top-right Power button or global hotkey `Ctrl+Alt+Shift+P` (including during active playback).
- **Host close-to-tray & installer-only Windows sender releases.**
  - Clicking `×` on the Windows Host main window minimizes to the system tray instead of exiting (with a one-time notification); exiting occurs only via Tray Exit, update restart, or Windows shutdown (properly resetting if shutdown is canceled).
  - Starting with `v0.4.0`, the portable single-file sender (`ScreenBridge-*-Windows-x64.exe`) is discontinued in favor of `ScreenBridge-@VERSION@-Setup-x64.exe`. In-app self-update spawns an unelevated temporary helper in the original desktop user session that waits for the exact parent PID to exit, holds a write-blocking `FileShare.Read` lock across SHA-256 verification and silent `Setup-x64.exe` execution, verifies exit code `0`, and relaunches under the original unelevated user token so DPAPI pairings remain intact.
  - **Upgrading from `v0.3.0`**: Existing `v0.3.0` hosts only detect the retired portable filename; download and run `ScreenBridge-@VERSION@-Setup-x64.exe` once manually to upgrade to `v0.4.0`, after which future releases self-update automatically via the installer.
- **Verification scope.**
  - Verified with full Go unit tests (multi-host per-output sharing, privacy redaction, per-display independent sleep & global DPMS fallback, legacy exclusive compatibility, power-key state machine & evdev parser, Linux release Ed25519 verification), Linux `amd64`/`arm64` cross-compile and `.deb` packaging verification, full `.NET 10` Host and Win64 Receiver builds and unit tests (0 warnings, 0 errors), and two rounds of independent Codex high-model code review with all release-blocking findings resolved and re-verified.

### Downloads

- **Windows sender installer** `ScreenBridge-@VERSION@-Setup-x64.exe`: Official Windows Host installer bundling `{app}\deps\` (Sunshine + signed MttVDD virtual display driver), automated driver/service/firewall setup, shortcuts, autostart, and silent in-app self-updates.
- **Portable Win64 receiver** `ScreenBridge-Receiver-@VERSION@-Windows-x64-Preview.exe`: Bundles Moonlight Qt 6.2.0 with multi-display per-output sharing, per-display blackout sleep, HEVC / 4:4:4 negotiation, bottom-right version & one-click upgrade, global-hotkey Power Menu OSD, and persistent TLS touch stream.
- **Android ARM64 receiver** `ScreenBridge-Receiver-@VERSION@-Android-arm64.apk`: Requires Android 9 or later, includes Moonlight Android v12.2, latest-frame presentation, 120 Hz touch coalescing, and persistent TLS touch stream.
- **Debian 13 amd64 generic receiver** `@DEBIAN_ASSET@`: Generic Debian 13 receiver with multi-host per-output sharing, per-display independent sleep, physical power button wake & 5-second Power Menu OSD, bottom-right click-to-upgrade, GPU/VA-API & touchscreen auto-probe (Dell Wyse 3040 as primary tested device), SSH-free OTA updates, and AirPlay / Android DLNA idle-first casting.

## 校验与上游源码 · Verification and upstream source

- SHA-256 文件清单 · SHA-256 manifest `SHA256SUMS.txt`
- Ed25519 分离签名 · Detached Ed25519 signature `SHA256SUMS.txt.sig`
- 校验时，把清单和签名放在项目源码根目录，在该目录运行下方命令。工具使用仓库内置的发行公钥，验签后可将下载文件的 SHA-256 与清单比对。 · To verify, place the manifest and signature in the source checkout root and run the command below there. The tool uses the embedded release key. After verifying the signature, compare each download's SHA-256 with the manifest. [发行公钥 · Release public key](https://github.com/myucxy/ScreenBridge/blob/@TAG@/receiver/internal/updatesign/release-signing.pub)

```console
go -C receiver run ./cmd/screenbridge-sign verify -in ../SHA256SUMS.txt -sig ../SHA256SUMS.txt.sig
```

- [Moonlight Qt 6.2.0 上游发布 · Upstream release](https://github.com/moonlight-stream/moonlight-qt/releases/tag/v6.2.0) · [对应源码 · Corresponding source](https://github.com/moonlight-stream/moonlight-qt/tree/v6.2.0) · [GPL-3.0](https://github.com/moonlight-stream/moonlight-qt/blob/v6.2.0/LICENSE)
- [Android 对应源码与构建说明 · Android source and build instructions](https://github.com/myucxy/ScreenBridge/tree/@TAG@/receiver/android) · [Moonlight Android 固定源码 · Pinned Moonlight Android source](https://github.com/moonlight-stream/moonlight-android/tree/b48494cb96bff23d8886c4775cc4f39a1075495d) · [GPL-3.0](https://github.com/moonlight-stream/moonlight-android/blob/b48494cb96bff23d8886c4775cc4f39a1075495d/LICENSE.txt) · [Android 发行证书指纹 · Android signer fingerprint](https://github.com/myucxy/ScreenBridge/blob/@TAG@/receiver/android/release-signer.sha256)
