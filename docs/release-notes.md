## ScreenBridge @TAG@

构建提交 · Build commit `@COMMIT@`

## 简体中文

### 本版变更与验证范围

- **Windows 控制端全新「全部显示器」跨接收端平铺视图与统一连接。**
  - **跨接收端平铺多选**：主窗口默认进入侧栏顶部「全部显示器」，6 列集中展示所有已配对接收端的显示器（勾选、接收端 IP/平台、屏号/接口、实际输出、状态、详情/刷新/重新配对），支持「全选可用 / 清空勾选」与状态筛选芯片（全部 / 已连接 / 在线可用 / 异常/离线）。
  - **侧栏原地筛选与统一方案同步**：点击侧栏任意接收端原地筛选该设备（顶栏提供查看全部 / 刷新 / 移除），再点恢复全部；右侧「统一连接方案」集中汇总跨设备勾选与虚拟屏总数，「登录自动连接已选」与「跟随 Windows 熄屏和唤醒」统一同步所有已选接收端，一键连接统一预分配虚拟屏与精确分辨率并按单台故障隔离连接，底部提供「排列已连屏幕布局 →」快捷入口。
- **精细调优「显示布局」默认窗口与窄窗口排版。**
  - 新增自适应换行工具栏 `WrappingFlowPanel`、放宽方案下拉框、窄窗口底部操作区响应式折行及 Per-Monitor DPI 动态重算，消除 `1120 × 640` 默认窗口下的顶部空白与错位问题。
- **修复 Win64 接收端高 DPI 缩放下 6 位配对码底部被裁切的问题。**
  - 等待页切换为 `AutoScaleMode.None` 并以像素级自适应自绘控件 `PairingCodeView`（`GraphicsUnit.Pixel` + 实测防溢出缩放）渲染 6 位配对码，解决 125%–200% 缩放下随机码下半部被遮挡导致的误读与配对失败。
- **新增 Windows / Android 接收端版本更新提示与原生触控回传预览。**
  - 两端接收代理后台自动核验 GitHub 最新正式版的 Ed25519 签名清单，并在等待页提供一键下载（SHA-256 校验）入口；Windows 发送端「设置 → 设备与诊断」新增「允许当前接收端触控」授权开关，经已配对 TLS 通道接收 Android / Win64 归一化多点触控并原生注入目标虚拟扩展屏；Win64 默认无边框全屏并在检测到画面解码后自动切换至播放窗口。
- **验证范围。**
  - 已通过全量 Go 单元测试（含接收端更新清单校验与触控回传测试）、Windows 控制端全量单元测试（含统一视图、布局页默认/窄窗口防重叠、语言切换）、Win64 接收端编译，以及 `agy` CLI 独立交叉代码审查；真机跨设备多屏连接、Android / Win64 触控上屏与高 DPI 等待页表现按惯例在升级后实测确认。

### 下载

- **Windows 发送端安装版（推荐）** `ScreenBridge-@VERSION@-Setup-x64.exe`：内置 `{app}\deps\`（Sunshine + 签名版 MttVDD 虚拟显示驱动），首次安装自动部署驱动、采集服务与局域网防火墙，支持自定义路径、快捷方式与开机自启。
- **Windows 绿色发送端** `ScreenBridge-@VERSION@-Windows-x64.exe`：单文件离线一体包，内置 .NET 运行时、Sunshine 与虚拟显示驱动（亦用于应用内一键自更新）。
- **Win64 绿色接收端预览** `ScreenBridge-Receiver-@VERSION@-Windows-x64-Preview.exe`：内置 Moonlight Qt 6.2.0，修复高 DPI 6 位配对码裁切并新增等待页版本更新下载、无边框全屏切换与触控回传预览，关闭 `.NET 10` CET 影子堆栈标记以兼容新装 Windows 10/11。
- **Android ARM64 接收端** `ScreenBridge-Receiver-@VERSION@-Android-arm64.apk`：适用于 Android 9 及以上版本，内置 Moonlight Android v12.2，支持横竖屏锁定、应用内签名版本更新下载与原生多点触控回传。
- **Debian 13 amd64 接收端** `@DEBIAN_ASSET@`：包含接收服务、等待页、更新组件、独立逐屏串流所用的修补版 Moonlight，以及 AirPlay / 安卓 DLNA 多屏空闲优先投屏支持。

## English

### Changes and verification scope

- **Unified Windows host "All displays" flat multi-receiver view & batch connection.**
  - **Cross-receiver flat selection**: Opens directly into "All displays" in the sidebar, showing displays from every paired receiver in one 6-column table (checkbox, receiver IP/platform, display/connector, current output, status, and Details/Refresh/Re-pair actions), with "Select available / Clear selection" and status filter chips (All / Connected / Available / Issues).
  - **In-place sidebar filtering & unified plan sync**: Clicking any receiver in the sidebar filters the table in place (with Show all / Refresh / Remove header actions); the right-hand "Connection plan" summarizes all selected displays across receivers, syncs sign-in auto-connect and Windows display-power toggles uniformly across all selected receivers, pre-allocates virtual displays and exact modes in a single pass with per-receiver fault isolation, and links directly to "Arrange display layout →".
- **Fine-tuned "Display layout" responsive layout for default and narrow windows.**
  - Added `WrappingFlowPanel` for accurate wrapped toolbar measurement, widened the profile dropdown, stacked footer actions below 640 px, and dynamically rescaled dashboard metrics on Per-Monitor DPI changes, fixing overlap and blank-space clipping at `1120 × 640` and `760 × 500`.
- **Fixed Win64 receiver 6-digit pairing code clipping on High-DPI displays.**
  - Switched the standby window to `AutoScaleMode.None` and replaced the GDI `Label` with an owner-drawn GDI+ `PairingCodeView` (`GraphicsUnit.Pixel` with auto-fit measurement), preventing bottom rows of the 6-digit PIN from being clipped at 125%–200% Windows scaling.
- **Added Windows & Android receiver release update prompts and native touch return preview.**
  - Both receiver agents periodically verify signed GitHub releases via Ed25519 and offer on-demand SHA-256-verified downloads from the standby screen. Windows host Settings -> Device and diagnostics adds an explicit per-receiver touch authorization switch that injects normalized multi-touch from Android and Win64 receivers into the verified virtual display over the paired TLS channel. Win64 now connects in borderless fullscreen by default and reveals the playback window once decoding starts.
- **Verification scope.**
  - Verified with full Go unit tests (including signed release verification and touch return tests), full Windows host unit tests (unified view, DisplayLayoutPage default/narrow non-overlap checks, localization), Win64 receiver release build, and independent `agy` CLI code reviews. Live multi-receiver streaming, Android/Win64 touch return, and High-DPI standby rendering follow post-upgrade.

### Downloads

- **Windows sender installer (recommended)** `ScreenBridge-@VERSION@-Setup-x64.exe`: Bundles `{app}\deps\` (Sunshine + signed MttVDD virtual display driver), automatically prepares the driver, capture service, and LAN firewall on first install, and supports custom install directory, shortcuts, and sign-in autostart.
- **Portable Windows sender** `ScreenBridge-@VERSION@-Windows-x64.exe`: Self-contained all-in-one executable bundling .NET runtime, Sunshine, and virtual display driver (also used by in-app self-update).
- **Portable Win64 receiver preview** `ScreenBridge-Receiver-@VERSION@-Windows-x64-Preview.exe`: Bundles Moonlight Qt 6.2.0 with High-DPI 6-digit PIN rendering fix, in-app signed update download, borderless fullscreen playback reveal, touch return preview, and `.NET 10` CET opt-out for clean Windows 10/11 compatibility.
- **Android ARM64 receiver** `ScreenBridge-Receiver-@VERSION@-Android-arm64.apk`: Requires Android 9 or later, includes Moonlight Android v12.2, and supports landscape/portrait lock, verified in-app APK update downloads, and native multi-touch return.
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
