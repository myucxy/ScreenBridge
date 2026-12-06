## ScreenBridge @TAG@

构建提交 · Build commit `@COMMIT@`

## 简体中文

### 本版变更与验证范围

- **新增 Windows 控制端统一「显示布局」页面与断线重连排布自恢复。**
  - **底层防乱序加固**：优先按历史 `outputs-<deviceId>.json` 绑定重激活原 `MTT1337` 虚拟显示路径，保留既有活动路径模式且移除 `SDC_SAVE_TO_DATABASE`；通过 `ApplyModesAndPositions` 原子合批提交分辨率与坐标（失败自动回滚），并在 `Win + L` 锁屏期间延后布局写入、解锁后自动补做恢复。
  - **统一交互式布局画布**：侧栏新增「显示布局」入口，仅统一呈现本机物理屏（固定不可拖动锚点）与当前所有接收端中已勾选且已连接的扩展屏；支持拖动实时边缘吸附对齐、单连通无振荡紧缩、新扩展屏默认放最右侧（保证 ≥64 px 公共边）、多方案保存/切换/重命名/删除、从当前 Windows 显式同步、重置默认及混合 DPI 精准「识别屏幕」编号浮窗。
- **修复新装 Windows 系统打开 Win64 接收端（及发送端）报「系统警告：Unknown Hard Error」的问题。**
  - 为 `.NET 10` 单文件发布的 `ScreenBridge.Receiver` 与 `ScreenBridge` 显式关闭 Intel CET 影子堆栈标记（`<CetCompat>false</CetCompat>`），消除在 Windows 10 旧版本或未兼容 CET 的系统/安全驱动环境中启动阶段触发 CoreCLR 原生 FailFast 导致 `Unknown Hard Error` 的根因。
  - 为 Win64 接收端补充 Windows 10/11 兼容性清单（`app.manifest`）及全局异常捕获与启动崩溃日志（`%LOCALAPPDATA%\ScreenBridge Receiver Preview\crash.log`）。
- **验证范围。**
  - 已通过全量 Go 单元测试、Windows 控制端单元测试（含拓扑引擎紧缩/吸附/EDID 匹配/方案存储与 UI 视图切换测试）、`agy` CLI 独立代码审查，以及发布产物 PE 头 `EX_DLLCHARACTERISTICS = 0x0 (CET_COMPAT = False)` 校验；真机新装 Windows 10/11 接收端上屏与多屏长期断连重连稳定性按惯例在升级后实测确认。

### 下载

- **Windows 发送端安装版（推荐）** `ScreenBridge-@VERSION@-Setup-x64.exe`：内置 `{app}\deps\`（Sunshine + 签名版 MttVDD 虚拟显示驱动），首次安装自动部署驱动、采集服务与局域网防火墙，支持自定义路径、快捷方式与开机自启。
- **Windows 绿色发送端** `ScreenBridge-@VERSION@-Windows-x64.exe`：单文件离线一体包，内置 .NET 运行时、Sunshine 与虚拟显示驱动（亦用于应用内一键自更新）。
- **Win64 绿色接收端预览** `ScreenBridge-Receiver-@VERSION@-Windows-x64-Preview.exe`：内置 Moonlight Qt 6.2.0，关闭 `.NET 10` CET 影子堆栈标记以兼容新装 Windows 10/11，支持最高 3840 × 2160 偶数分辨率与 24–75 Hz（含 Windows 59 Hz）单活动主屏预览播放。
- **Android ARM64 接收端** `ScreenBridge-Receiver-@VERSION@-Android-arm64.apk`：适用于 Android 9 及以上版本，内置 Moonlight Android v12.2，支持横竖屏锁定。
- **Debian 13 amd64 接收端** `@DEBIAN_ASSET@`：包含接收服务、等待页、更新组件、独立逐屏串流所用的修补版 Moonlight，以及 AirPlay / 安卓 DLNA 多屏空闲优先投屏支持。

## English

### Changes and verification scope

- **Unified Windows host "Display layout" page & automatic display topology restoration on reconnect.**
  - **Low-level Win32 anti-scramble hardening**: Prioritizes reactivating previously bound `MTT1337` virtual monitor paths, preserves active path modes while omitting `SDC_SAVE_TO_DATABASE`, commits resolutions and coordinates atomically via `ApplyModesAndPositions` with snapshot rollback on failure, and defers layout writes during `Win + L` lock screens until unlock.
  - **Interactive layout canvas & profile management**: Adds a dedicated "Display layout" sidebar page showing only local physical displays (fixed anchors) and currently checked, connected extended displays across all paired receivers. Supports scale-aware edge snapping, deterministic gap/overlap compaction, default right-side placement for new displays (≥64 px shared edge), named profiles (save as / rename / delete / switch), explicit "Sync from Windows", reset to default, and mixed-DPI-accurate Identify overlays.
- **Fixed "System Warning: Unknown Hard Error" on clean Windows systems when launching the Win64 receiver (and sender).**
  - Disabled `.NET 10` Intel CET Shadow Stack opt-in (`<CetCompat>false</CetCompat>`) on both `ScreenBridge.Receiver` and `ScreenBridge` single-file executables, preventing pre-`Main` CoreCLR native FailFast crashes on older Windows 10 builds or environments with CET-incompatible system/security DLLs.
  - Added a Windows 10/11 compatibility manifest (`app.manifest`) plus global exception handling and startup crash logging (`%LOCALAPPDATA%\ScreenBridge Receiver Preview\crash.log`) to the Win64 receiver.
- **Verification scope.**
  - Verified with full Go unit tests, Windows host & layout topology/store/UI unit tests, independent `agy` CLI code reviews, and PE header inspection confirming `EX_DLLCHARACTERISTICS = 0x0 (CET_COMPAT = False)`. Real-device fresh Windows 10/11 playback and multi-display reconnect soak tests follow post-upgrade.

### Downloads

- **Windows sender installer (recommended)** `ScreenBridge-@VERSION@-Setup-x64.exe`: Bundles `{app}\deps\` (Sunshine + signed MttVDD virtual display driver), automatically prepares the driver, capture service, and LAN firewall on first install, and supports custom install directory, shortcuts, and sign-in autostart.
- **Portable Windows sender** `ScreenBridge-@VERSION@-Windows-x64.exe`: Self-contained all-in-one executable bundling .NET runtime, Sunshine, and virtual display driver (also used by in-app self-update).
- **Portable Win64 receiver preview** `ScreenBridge-Receiver-@VERSION@-Windows-x64-Preview.exe`: Bundles Moonlight Qt 6.2.0 with `.NET 10` CET opt-out for clean Windows 10/11 compatibility, supporting single active primary monitor preview playback up to 3840 × 2160 (even dimensions, 24–75 Hz including Windows 59 Hz).
- **Android ARM64 receiver** `ScreenBridge-Receiver-@VERSION@-Android-arm64.apk`: Requires Android 9 or later, includes Moonlight Android v12.2, and supports landscape/portrait lock.
- **Debian 13 amd64 receiver** `@DEBIAN_ASSET@`: Includes the receiver service, standby screen, updater, patched Moonlight player for independent per-display streaming, and AirPlay / Android DLNA idle-first casting support.

## 校验与上游源码 · Verification and upstream source

- SHA-256 文件清单 · SHA-256 manifest `SHA256SUMS.txt`
- Ed25519 分离签名 · Detached Ed25519 signature `SHA256SUMS.txt.sig`
- 校验时，把清单和签名放在项目源码根目录，在该目录运行下方命令。工具使用仓库内置的发行公钥，验签后可将下载文件的 SHA-256 与清单比对。 · To verify, place the manifest and signature in the source checkout root and run the command below there. The tool uses the embedded release key. After verifying the signature, compare each download's SHA-256 with the manifest. [发行公钥 · Release public key](https://github.com/myucxy/ScreenBridge/blob/@TAG@/receiver/internal/updatesign/release-signing.pub)

```console
go -C receiver run ./cmd/screenbridge-sign verify -in ../SHA256SUMS.txt -sig ../SHA256SUMS.txt.sig
```

- [Moonlight Qt 6.2.0 上游发布 · Upstream release](https://github.com/moonlight-stream/moonlight-qt/releases/tag/v6.2.0) · [对应源码 · Corresponding source](https://github.com/moonlight-stream/moonlight-qt/tree/v6.2.0) · [GPL-3.0](https://github.com/moonlight-stream/moonlight-qt/blob/v6.2.0/LICENSE)
- [Android 对应源码与构建说明 · Android source and build instructions](https://github.com/myucxy/ScreenBridge/tree/@TAG@/receiver/android) · [Moonlight Android 固定源码 · Pinned Moonlight Android source](https://github.com/moonlight-stream/moonlight-android/tree/b48494cb96bff23d8886c4775cc4f39a1075495d) · [GPL-3.0](https://github.com/moonlight-stream/moonlight-android/blob/b48494cb96bff23d8886c4775cc4f39a1075495d/LICENSE.txt) · [Android 发行证书指纹 · Android signer fingerprint](https://github.com/myucxy/ScreenBridge/blob/@TAG@/receiver/android/release-signer.sha256)
