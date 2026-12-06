## ScreenBridge @TAG@

构建提交 · Build commit `@COMMIT@`

## 简体中文

### 本版变更与验证范围

- **Windows 控制端新增「删除接收端」与全量配置/虚拟屏清理**：
  - **三处统一入口**：主窗口当前接收端顶栏「刷新」旁新增低调的 **「移除」** 按钮；左侧接收端列表卡片支持深色主题右键菜单（**「切换到此接收端」「重新配对…」「删除接收端…」**），离线或废弃 IP 无需先切换即可直接清理；「设置 → 设备与诊断」底部危险区同步升级为 **「删除接收端」**。
  - **安全确认与彻底清理**：无论在线或离线均先弹窗二次确认（不阻塞后台轮询），停止该接收端全部串流并撤销远端配对（离线自动降级继续清理本机），彻底移除 `receivers\<ip>\`、匹配的旧版 `device.json`、`outputs-<deviceId>.json`、`receiver-plans\<fp>.json` 与 `last-receiver.txt`，同步撤销用户态及 **LocalSystem `ScreenBridgeCapture` 服务槽位**中的 Sunshine 证书，并回收该接收端占用的虚拟副屏（本机无其他在用接收端时将窗口召回主屏并清理残留空闲 MttVDD 虚拟屏）。
- **同 IP 接收端重装 / 身份变更识别与一键重新配对**：
  - 精准区分网络离线、**TLS 证书指纹变化**（如 Android / 接收端卸载重装或清数据后保留同 IP）与 **配对已失效（`AUTH_EXPIRED`）**，左栏与顶栏清晰显示 **「需重新配对」** 暖色状态徽章与原因说明，不再误报「离线」并停止后台无效重试。
  - 右侧主操作按钮自动切换为 **「重新配对」**（左栏右键菜单亦随时可用），点击后弹出预填该 IP 且光标直达 6 位配对码框的配对对话框，继续严守 TLS 公钥指纹固定安全边界（不静默信任新证书）。
  - 同 IP 使用新 6 位码重配成功后，自动解除旧会话挂起自连标记、仅对全新重装身份继承安全通用偏好（不盲目沿用旧屏幕勾选与 `ResumeRequested`），并自动清理旧指纹/旧 `DeviceId` 遗留的映射文件、草稿、虚拟屏预留与 Sunshine 证书。
- **验证范围**：通过全套 Go 单元测试、Windows 发送端与接收端单元测试（新增删除接收端存储/证书清理、路径穿越围栏、畸形 JSON 容错、`IsIdentityMismatch` 判定与 `CleanupReplacedIdentity` 单元测试，0 警告 0 错误）及两轮 `agy` 独立安全/并发审查（全部建议已落实修复）。

### 下载

- **Windows 发送端安装版（推荐）** `ScreenBridge-@VERSION@-Setup-x64.exe`：内置 `{app}\deps\`（Sunshine + 签名版 MttVDD 虚拟显示驱动），首次安装自动部署驱动、采集服务与局域网防火墙，支持自定义路径、快捷方式与开机自启。
- **Windows 绿色发送端** `ScreenBridge-@VERSION@-Windows-x64.exe`：单文件离线一体包，内置 .NET 运行时、Sunshine 与虚拟显示驱动（亦用于应用内一键自更新）。
- **Win64 绿色接收端预览** `ScreenBridge-Receiver-@VERSION@-Windows-x64-Preview.exe`：内置 Moonlight Qt 6.2.0，默认支持最高 3840 × 2160 偶数分辨率与 24–75 Hz 刷新率单活动主屏预览播放。
- **Debian 13 amd64 接收端** `@DEBIAN_ASSET@`：包含接收服务、等待页、更新组件、独立逐屏串流所用的修补版 Moonlight，以及 AirPlay / 安卓 DLNA 多屏空闲优先投屏支持。

## English

### Changes and verification scope

- **Receiver deletion with full local config, cert & virtual display cleanup on Windows host**:
  - **Three unified entry points**: Added a subtle **Remove** button next to Refresh in the receiver header card, added a dark-themed **right-click context menu** on every left-sidebar receiver card (**Open receiver / Re-pair… / Remove receiver…**) so offline or obsolete entries can be removed directly, and renamed the Settings danger-zone action to **Remove receiver**.
  - **Safe confirmation & complete cleanup**: Prompts for confirmation without blocking background polling, stops active outputs and attempts remote unpair (gracefully falling back to local cleanup when offline), removes `receivers\<ip>\`, matching legacy `device.json`, `outputs-<deviceId>.json`, `receiver-plans\<fp>.json`, and `last-receiver.txt`, revokes Sunshine client certificates across both user-mode slots and **LocalSystem `ScreenBridgeCapture` service slots**, and reclaims unused MttVDD virtual displays (safely recalling open windows to the primary display first when no other receiver is extending).
- **Same-IP receiver reinstall / identity change detection & one-click Re-pair**:
  - Accurately distinguishes true network offline state from **TLS certificate fingerprint changes** (e.g., Android/receiver reinstalled or cleared at the same IP) and **revoked pairing (`AUTH_EXPIRED`)**, displaying a clear **Re-pair needed** warning badge instead of misleadingly showing **Offline**, and halting fruitless background reconnect loops.
  - Switches the primary action button directly to **Re-pair** (also available via sidebar context menu), opening the pairing dialog with the IP pre-filled and focus directly in the 6-digit code box while preserving strict SPKI SHA-256 TLS pinning (never silently trusting a changed certificate).
  - After re-pairing at the same IP with a new 6-digit code, automatically clears stale pending-resume state, inherits safe general preferences for freshly reinstalled identities (without carrying over `ResumeRequested` or stale display selections), and cleans up orphaned files, drafts, virtual display reservations, and Sunshine certificates belonging to the replaced identity.
- **Verification scope**: Passed all Go, Windows host, and Windows receiver unit tests (including new tests for receiver deletion storage/cert cleanup, path-traversal guards, malformed JSON handling, `IsIdentityMismatch`, and `CleanupReplacedIdentity`, 0 warnings / 0 errors), plus two independent `agy` security & concurrency reviews with all findings fixed.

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
