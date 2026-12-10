## ScreenBridge @TAG@

构建提交 · Build commit `@COMMIT@`

## 简体中文

### 候选版变更

- 屏桥管理的 Sunshine 允许 Windows 电源计划正常息屏。普通息屏保留扩展屏和布局。Windows 锁定时接收端遮住画面，解锁后等待原屏的新串流恢复。锁屏后需要在 Windows 重新允许触控回传。
- 电源命令按连接排序。丢失响应、快速息屏与唤醒、多个主机共享接收端时，各输出独立恢复。Debian 逐屏核对接口和 EDID，唤醒后检查显示模式。Win64 和 Android 采用软件遮黑。
- Debian 物理电源键适配 ACPI 短按事件，息屏时可唤醒，亮屏时可打开电源菜单。Debian 和 Win64 待机页移除了屏幕电源按钮，Win64 保留 `Ctrl+Alt+Shift+P` 快捷键。

### 下载与升级

- `ScreenBridge-@VERSION@-Setup-x64.exe` 用于 Windows x64 主控端，包含采集组件和虚拟显示驱动。
- `ScreenBridge-Receiver-@VERSION@-Windows-x64-Preview.exe` 是 Win64 便携接收端。
- `ScreenBridge-Receiver-@VERSION@-Android-arm64.apk` 用于 Android 9 及以上的 ARM64 设备。
- `@DEBIAN_ASSET@` 用于 Debian 13 amd64 接收端，包括 Wyse 3040。

正式更新渠道继续提供当前正式版。Windows 主控端可在更新设置中启用「包含预发布测试版」。接收端候选包从本页手动下载。建议同时更新主控端与接收端，以获得完整的锁屏和唤醒行为。

### 验证范围

已通过 Windows、Go 和 Debian 等待界面回归，关键电源用例通过重复竞态检测。Android 播放版已通过编译和 Lint。Wyse 背光待机、Windows 有线副屏对照及 Android 真机联动仍待验证。AGY 因服务配额限制暂未返回独立复核结果。

## English

### Release candidate changes

- ScreenBridge-managed Sunshine allows the Windows power plan to turn off displays. Display-off preserves the extended displays and layout. The receiver covers video while Windows is locked and waits for a new stream on the original display after unlock. Touch input requires reauthorization on the Windows host after locking.
- Power commands are ordered per connection. Outputs recover independently after lost responses, rapid power transitions, or while sharing a receiver across hosts. Debian verifies the connector and EDID per output and checks the display mode after wake. Win64 and Android use software blackout.
- The Debian power button handles short ACPI events, wakes the display from standby, and opens the power menu while the screen is on. The Debian and Win64 standby screens remove the on-screen power button. Win64 retains the `Ctrl+Alt+Shift+P` shortcut.

### Downloads and upgrades

- `ScreenBridge-@VERSION@-Setup-x64.exe` installs the Windows x64 host and bundles the capture component and virtual display driver.
- `ScreenBridge-Receiver-@VERSION@-Windows-x64-Preview.exe` is the portable Win64 receiver.
- `ScreenBridge-Receiver-@VERSION@-Android-arm64.apk` supports ARM64 devices running Android 9 or later.
- `@DEBIAN_ASSET@` is the Debian 13 amd64 receiver package, including support for the Wyse 3040.

The stable update channel continues to serve the current stable release. Windows hosts can enable **Include pre-release builds** in update settings. Download receiver candidates manually from this page. Update both the host and receiver for the complete lock and wake behavior.

### Verification scope

Windows, Go and Debian standby UI regressions passed. Repeated race-detector runs passed for the key display-power cases. The Android playback build compiled and passed Lint. Wyse backlight standby, comparison with a cabled Windows monitor, and Android device testing are pending. AGY returned no independent review result due to service quota limits.

## 校验与上游源码 · Verification and upstream source

- SHA-256 文件清单 · SHA-256 manifest `SHA256SUMS.txt`
- Ed25519 分离签名 · Detached Ed25519 signature `SHA256SUMS.txt.sig`
- 将清单和签名放入源码根目录并执行下方命令，验签后比对下载文件的 SHA-256。 · Place the manifest and signature in the source checkout root, run the command below and compare each download's SHA-256 with the verified manifest. [发行公钥 · Release public key](https://github.com/myucxy/ScreenBridge/blob/@TAG@/receiver/internal/updatesign/release-signing.pub)

```console
go -C receiver run ./cmd/screenbridge-sign verify -in ../SHA256SUMS.txt -sig ../SHA256SUMS.txt.sig
```

- [Moonlight Qt 6.2.0 上游发布 · Upstream release](https://github.com/moonlight-stream/moonlight-qt/releases/tag/v6.2.0) · [对应源码 · Corresponding source](https://github.com/moonlight-stream/moonlight-qt/tree/v6.2.0) · [GPL-3.0](https://github.com/moonlight-stream/moonlight-qt/blob/v6.2.0/LICENSE)
- [Android 对应源码与构建说明 · Android source and build instructions](https://github.com/myucxy/ScreenBridge/tree/@TAG@/receiver/android) · [Moonlight Android 固定源码 · Pinned Moonlight Android source](https://github.com/moonlight-stream/moonlight-android/tree/b48494cb96bff23d8886c4775cc4f39a1075495d) · [GPL-3.0](https://github.com/moonlight-stream/moonlight-android/blob/b48494cb96bff23d8886c4775cc4f39a1075495d/LICENSE.txt) · [Android 发行证书指纹 · Android signer fingerprint](https://github.com/myucxy/ScreenBridge/blob/@TAG@/receiver/android/release-signer.sha256)
