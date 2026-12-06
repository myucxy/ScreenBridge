## ScreenBridge @TAG@

构建提交 · Build commit `@COMMIT@`

## 简体中文

### 本版变更与验证范围

- **修复 Win64 接收端 `59 Hz`（实际 `59.94 Hz`）屏幕被误拒或标记不可用的问题**：
  - Windows `EnumDisplaySettingsW` 常将 `59.94 Hz` 显示器截断上报为整数 `59 Hz`。本版在发送端（`DisplayLayoutPlan.ExactProfile`、`Profiles.Supports` 与旧 720p 兼容回退）将 `59 Hz` 自动归一化匹配 `60 fps` 档位（与本机 MttVDD `60 Hz` 虚拟屏对齐），并在接收端 `acceptsOutputProfile` 同步放行 `59 Hz` 接收 `60 fps` 串流，消除 `422 MODE_UNSUPPORTED` 拒播与不可用误判。
- **对齐 Win64 接收端 4K（`3840 × 2160`）预览上限提示**：
  - 更新 Windows 发送端 `PlaybackExplanation` 的分辨率上限推断与中英文提示，由旧版 `2560 × 1440` 同步至 **`3840 × 2160`**，与接收端 `platformPlaybackBlockers` 完全一致。
- **包含 `v0.2.10` 全部修复**：支持 `8 / 16 / 32 / 64` 像素编解码块对齐的首帧解码识别（彻底解决 `1366 × 768` 等分辨率误报 `FIRST_FRAME_TIMEOUT`），以及删除接收端全量清理与同 IP 重装一键重新配对。
- **验证范围**：通过全套 Go 单元测试（含 `3840×2160 @ 59 Hz → 60 fps / 80 Mbps`、`60 Hz` 拒绝 `59 fps`、`platformPlaybackBlockers` 4K 边界测试）、Windows 发送端与接收端全量单元测试（0 警告 0 错误）及 `agy` 独立审查。

### 下载

- **Windows 发送端安装版（推荐）** `ScreenBridge-@VERSION@-Setup-x64.exe`：内置 `{app}\deps\`（Sunshine + 签名版 MttVDD 虚拟显示驱动），首次安装自动部署驱动、采集服务与局域网防火墙，支持自定义路径、快捷方式与开机自启。
- **Windows 绿色发送端** `ScreenBridge-@VERSION@-Windows-x64.exe`：单文件离线一体包，内置 .NET 运行时、Sunshine 与虚拟显示驱动（亦用于应用内一键自更新）。
- **Win64 绿色接收端预览** `ScreenBridge-Receiver-@VERSION@-Windows-x64-Preview.exe`：内置 Moonlight Qt 6.2.0，默认支持最高 3840 × 2160 偶数分辨率与 24–75 Hz（含 Windows 59 Hz）单活动主屏预览播放。
- **Debian 13 amd64 接收端** `@DEBIAN_ASSET@`：包含接收服务、等待页、更新组件、独立逐屏串流所用的修补版 Moonlight，以及 AirPlay / 安卓 DLNA 多屏空闲优先投屏支持。

## English

### Changes and verification scope

- **Fixed Win64 receiver `59 Hz` (truncated `59.94 Hz`) displays failing with `MODE_UNSUPPORTED` or unavailable status**:
  - Windows `EnumDisplaySettingsW` frequently truncates `59.94 Hz` displays to integer `59 Hz`. Normalized `59 Hz` to `60 fps` in `DisplayLayoutPlan.ExactProfile`, aligned `Profiles.Supports` and the 720p fallback, and updated receiver `acceptsOutputProfile` to accept `60 fps` on `59 Hz` displays so MttVDD `60 Hz` virtual displays match cleanly.
- **Aligned Win64 receiver 4K (`3840 × 2160`) preview limit messaging**:
  - Updated `PlaybackExplanation` in the Windows sender from the stale `2560 × 1440` ceiling to **`3840 × 2160`**, matching receiver `platformPlaybackBlockers`.
- **Includes all `v0.2.10` fixes**: Codec block-aligned (`8/16/32/64 px`) first-frame matching (fixing false `FIRST_FRAME_TIMEOUT` on `1366 × 768` etc.), full receiver deletion cleanup, and same-IP reinstall detection with one-click Re-pair.
- **Verification scope**: Passed all Go unit tests (including `3840×2160 @ 59 Hz → 60 fps / 80 Mbps`, `60 Hz` rejecting `59 fps`, and 4K preview blocker boundaries), Windows host & receiver test suites (0 warnings / 0 errors), and independent `agy` review.

### Downloads

- **Windows sender installer (recommended)** `ScreenBridge-@VERSION@-Setup-x64.exe`: Bundles `{app}\deps\` (Sunshine + signed MttVDD virtual display driver), automatically prepares the driver, capture service, and LAN firewall on first install, and supports custom install directory, shortcuts, and sign-in autostart.
- **Portable Windows sender** `ScreenBridge-@VERSION@-Windows-x64.exe`: Self-contained all-in-one executable bundling .NET runtime, Sunshine, and virtual display driver (also used by in-app self-update).
- **Portable Win64 receiver preview** `ScreenBridge-Receiver-@VERSION@-Windows-x64-Preview.exe`: Bundles Moonlight Qt 6.2.0 and supports single active primary monitor preview playback up to 3840 × 2160 (even dimensions, 24–75 Hz including Windows 59 Hz).
- **Debian 13 amd64 receiver** `@DEBIAN_ASSET@`: Includes the receiver service, standby screen, updater, patched Moonlight player for independent per-display streaming, and AirPlay / Android DLNA idle-first casting support.

## 校验与上游源码 · Verification and upstream source

- SHA-256 文件清单 · SHA-256 manifest `SHA256SUMS.txt`
- Ed25519 分离签名 · Detached Ed25519 signature `SHA256SUMS.txt.sig`
- 校验时，把清单和签名放在项目源码根目录，在该目录运行下方命令。工具使用仓库内置的发行公钥，验签后可将下载文件的 SHA-256 与清单比对。 · To verify, place the manifest and signature in the source checkout root and run the command below there. The tool uses the embedded release key. After verifying the signature, compare each download's SHA-256 with the manifest. [发行公钥 · Release public key](https://github.com/myucxy/ScreenBridge/blob/@TAG@/receiver/internal/updatesign/release-signing.pub)

```console
go -C receiver run ./cmd/screenbridge-sign verify -in ../SHA256SUMS.txt -sig ../SHA256SUMS.txt.sig
```

- [Moonlight Qt 6.2.0 上游发布 · Upstream release](https://github.com/moonlight-stream/moonlight-qt/releases/tag/v6.2.0) · [对应源码 · Corresponding source](https://github.com/moonlight-stream/moonlight-qt/tree/v6.2.0) · [GPL-3.0](https://github.com/moonlight-stream/moonlight-qt/blob/v6.2.0/LICENSE)
