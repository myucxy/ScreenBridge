# 屏桥 ScreenBridge

把 Debian 13 电脑（当前以 Dell Wyse 3040 为主要测试与适配机型）、备用 Windows 电脑或 Android 设备变成 Windows 的局域网扩展屏。在 Windows 发送端完成六位码配对、跨设备统一选屏和连接，支持多台电脑并发共享同一多屏接收端、单屏独立息屏、保存默认方案、可缩放扩展屏布局和登录后恢复连接，界面提供简体中文与 English。

## 下载与平台支持

在主电脑安装 Windows **发送端**，在用于显示画面的设备上选择对应的**接收端**。所有安装包和签名校验清单都可在发布页的 Assets 下载。[下载最新正式版](https://github.com/myucxy/ScreenBridge/releases/latest)

| 用途 | 发布附件 | 要求与能力 |
| --- | --- | --- |
| Windows 发送端 | `ScreenBridge-<版本>-Setup-x64.exe` | Windows 10 22H2 或 Windows 11，x64。内置 Sunshine 与虚拟显示驱动，支持关闭到托盘与静默自更新。 |
| Debian 13 通用接收端 | `screenbridge-receiver_<版本>-1_amd64.deb` | Debian 13 amd64（Xorg）。自动探测 GPU 硬解与直触屏，支持多主机按屏共享、单屏独立息屏、电源键唤醒与 5 秒电源菜单 OSD、右下角点击升级、AirPlay / DLNA 空闲优先投屏。 |
| Windows 接收端 | `ScreenBridge-Receiver-<版本>-Windows-x64-Preview.exe` | Windows 10/11 x64。直接运行，支持多显示器并发共享、单屏纯黑休眠、HEVC / 4:4:4 协商、右下角一键重启升级、`Ctrl+Alt+Shift+P` 电源菜单 OSD 与触控回传。 |
| Android 接收端 | `ScreenBridge-Receiver-<版本>-Android-arm64.apk` | Android 9 或以上，ARM64。支持最高 1080p 60 Hz 单屏 H.264 播放、横竖屏锁定与持久 TLS 触控流。 |

平台专项说明见 [Debian / Wyse 接收端](receiver/README.md)、[Windows 接收端](receiver/windows/README.md) 和 [Android 接收端](receiver/android/README.md)。

## 快速开始

1. **启动接收端。** 让设备接入可互访的同一局域网。在备用 Windows 电脑运行接收端 EXE，在 Android 安装并打开 APK，在 Debian 13 安装 `.deb` 后进入屏桥 Xorg 会话。等屏幕显示 IP 和六位配对码。
2. **安装发送端。** 运行 `ScreenBridge-<版本>-Setup-x64.exe` 安装向导并按提示准备串流环境；首次安装驱动时按 Windows 提示授权。
3. **添加并连接。** 在发送端点击「添加接收端」，手输等待页上的 IP，或点「扫描局域网」选择设备。点「匹配」，输入当前六位码并确认。勾选想用的显示器，再点连接。配对成功后，同一台 Windows 电脑日常连接可以沿用已保存的配对。
4. **多主机共享、排列或断开。** 多台已配对 Windows 电脑可同时连接同一多屏接收端的不同显示器（已占用屏幕显示「其他主机使用中」并自动隔离）。在「显示布局」支持滚轮缩放与拖拽排列；点击窗口 `×` 隐藏至托盘后台运行；点「全部断开」仅断开本机当前已连显示器并保留默认方案，不影响其他电脑。

## 界面示例

**Windows 发送端** · 跨设备统一选屏、保存连接方案与显示布局管理。

![Windows 发送端的选屏和连接方案界面](docs/screenshots/windows-dashboard.png)

**接收端等待页** · 配对时使用设备当前显示的 IP 和六位码（图中为示例数据）。

![接收端等待页，显示 IP、六位配对码、各屏实际输出与版本/升级入口](docs/screenshots/receiver-standby.png)

## 常见问题

- **找不到接收端** · 先确认设备在同一局域网且可互访。Android 保持接收端在前台，Windows 接收机确认专用网络允许入站 TCP `47995`。
- **配对码过期或显示器使用中** · 以等待页上的当前码为准。Debian 与 Win64 接收端支持多台电脑同时使用不同显示器；单台电脑无法抢占另一台电脑正在使用的屏幕，Android 接收端保持单屏独占。
- **物理电源键与息屏交互** · Debian 接收端直接监听设备物理电源键（不放置桌面电源按钮）：息屏时按一下物理电源键立即亮屏唤醒；亮屏时按一下呼出 5 秒「重启 / 关机 / 取消」OSD 菜单（默认安全高亮「取消」，单按切换、连按两下或长按确认，5 秒无操作自动关闭）。Win64 接收端保持简洁待机页（无桌面电源按钮），可通过全局快捷键 `Ctrl+Alt+Shift+P` 呼出同款菜单。
- **触控回传** · 支持 Debian 直触屏自动适配、Win64 与 Android 接收端（含持久 TLS 触控流）。连接扩展屏后，可在发送端「设置 → 设备与诊断」开启「允许当前接收端触控」。
- **如何升级** · Windows 发送端和 Debian 接收端可在发送端「设置 → 软件更新」一键升级；Debian 与 Win64 接收端亦可在待机页右下角直接点击新版提示完成校验与升级；Android 接收端在等待页点击下载后确认安装。 [Android 升级说明](receiver/android/README.md#github-正式版)

## 开发与开源组件

- [设计文档](docs/design-v1.2.md)提供协议和架构说明。[构建脚本](scripts/Build-ScreenBridge.ps1)提供本地验证与打包入口。[发布记录](https://github.com/myucxy/ScreenBridge/releases)提供版本变更和校验说明。
- 视频采集和播放使用 Sunshine、Moonlight Qt 与 Moonlight Android，虚拟屏使用 Virtual Display Driver。许可证见各上游项目。 [Sunshine](https://github.com/LizardByte/Sunshine) · [Moonlight Qt](https://github.com/moonlight-stream/moonlight-qt) · [Moonlight Android](https://github.com/moonlight-stream/moonlight-android) · [Virtual Display Driver](https://github.com/VirtualDrivers/Virtual-Display-Driver)
