## ScreenBridge @TAG@

构建提交 · Build commit `@COMMIT@`

## 简体中文

### 本版变更与验证范围

- **修复双主机共享时的码率上限震荡互踢死循环（根治「两边一直显示恢复连接无画面」）。**
  - 控制端 [MultiDisplay.cs](host/ScreenBridge/MultiDisplay.cs) 在校验运行中健康流时新增 `SameRunningRoute`，仅在接口、EDID、采集屏、端口、分辨率、帧率或画质模式真正变化时才重建路由，不再因为动态共享码率预算微调而反复拆流重连。
  - 接收端 [host_access.go](receiver/host_access.go) 按已持租主机数 `len(a.leases)` 稳定计算 `per_output_max_bitrate_kbps`（避免兄弟主机短暂重连导致码率在 0 与上限间跳变），同时 [output_sessions.go](receiver/output_sessions.go) 按其他活跃流已占用码率扣减剩余预算（`hwMax - committedKbps`），保证并发总码率严格不超硬件上限。
- **修复 Win64 接收端高 DPI 与窗口模式下的落位揭幕判定。**
  - [TouchOverlay.cs](receiver/windows/TouchOverlay.cs) 与 [StandbyWindow.cs](receiver/windows/StandbyWindow.cs) 升级为目标显示器中心点与面积覆盖率校验（全屏模式要求窗口中心落入目标屏且覆盖 `≥ 90%`，兼容 125%–250% DPI 缩放；窗口模式保持原窗口尺寸并将偏移窗口移至目标屏后再揭幕），彻底解决部分 DPI/窗口环境下卡在「正在连接画面」不显示的问题。
- **优化多主机共享时断开连接的状态显示与文档同步。**
  - 控制端点击「全部断开」仅断开本台控制端已连接的显示器且保留默认勾选方案，[UnifiedDisplays.cs](host/ScreenBridge/UnifiedDisplays.cs) 断开瞬间同步保留他主占用条目（`Occupied / in_use`），消除下一次轮询前的短暂「待连接」闪烁。
  - 同步更新 [README.md](README.md) 平台表、多主机共享、电源键 OSD 与升级说明。
- **验证范围**。
  - 已通过全量 Go 单元测试（含双主机连续状态轮询稳定预算测试 `16000 → 16000 → 0`）、Linux `amd64`/`arm64` 交叉编译、Windows 控制端与 Win64 接收端全量 `.NET 10` 编译与单元测试（含 `SameRunningRoute` 防震荡测试，0 警告 0 错误），以及 Codex 高级模型独立代码审查与全部 4 项审查建议的闭环修复。

### 下载

- **Windows 发送端安装版** `ScreenBridge-@VERSION@-Setup-x64.exe`：唯一官方 Windows 控制端安装包，内置 `{app}\deps\`（Sunshine + 签名版 MttVDD 虚拟显示驱动），支持应用内静默自更新（`v0.4.0` 客户端可直接在线一键升级至 `@TAG@`）。
- **Win64 绿色接收端** `ScreenBridge-Receiver-@VERSION@-Windows-x64-Preview.exe`：内置 Moonlight Qt 6.2.0，支持多显示器并发共享、单屏纯黑休眠、HEVC / 4:4:4 协商、右下角版本与一键升级、全局快捷键电源菜单 OSD 与持久 TLS 触控流。
- **Android ARM64 接收端** `ScreenBridge-Receiver-@VERSION@-Android-arm64.apk`：适用于 Android 9 及以上版本，内置 Moonlight Android v12.2、最新帧呈现防排队、120 Hz 触控合批与持久 TLS 触控流。
- **Debian 13 amd64 通用接收端** `@DEBIAN_ASSET@`：支持多主机按屏共享、单屏独立息屏、实体电源键唤醒与 5 秒电源菜单 OSD、右下角版本与点击升级、GPU 硬解与直触屏自动探测（当前以 Dell Wyse 3040 为主要测试与适配机型），内置免 SSH 远程升级与 AirPlay / DLNA 空闲优先投屏。

## English

### Changes and verification scope

- **Fixed dual-host shared bitrate oscillation loop (resolves both sides stuck on "Restoring display / Connecting" with no picture).**
  - Added `MultiDisplay.SameRunningRoute` on the Windows Host so healthy running streams are not torn down when only the dynamic shared `BitrateKbps` hint changes.
  - Stabilized receiver `per_output_max_bitrate_kbps` across active leases (`len(a.leases)`) in `receiver/host_access.go` and switched new-stream admission in `receiver/output_sessions.go` to subtract actually committed bitrates (`hwMax - committedKbps`), keeping total concurrent bitrate strictly within the hardware decode budget without disrupting existing streams.
- **Fixed Win64 receiver high-DPI & windowed-mode reveal placement.**
  - Updated `TouchOverlay.IsWindowOnMonitor` and `StandbyWindow` to verify target-monitor center containment plus `>= 90%` area coverage in fullscreen mode (compatible with 125%–250% DPI scaling) and preserve windowed size while ensuring target-monitor placement in `--windowed` mode.
- **Preserved sibling host occupancy on local disconnect & refreshed README.**
  - `DisconnectSingleReceiverAsync` now retains `Occupied` / `in_use` rows from other hosts immediately upon disconnecting local outputs, eliminating the 1–2s "Ready" flicker before the next poll. Updated `README.md` for `v0.4.x` assets and features.
- **Verification scope.**
  - Verified with full Go unit tests (including exact dual-host steady bitrate assertions `16000 → 16000 → 0`), Linux `amd64`/`arm64` cross-builds, full `.NET 10` Host and Win64 Receiver builds and unit tests (`SameRunningRoute` regression tests, 0 warnings, 0 errors), and independent Codex high-model code review with all 4 findings resolved and re-verified.

### Downloads

- **Windows sender installer** `ScreenBridge-@VERSION@-Setup-x64.exe`: Official Windows Host installer bundling `{app}\deps\` (Sunshine + signed MttVDD virtual display driver) with silent in-app self-update (`v0.4.0` hosts update automatically in-app).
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
