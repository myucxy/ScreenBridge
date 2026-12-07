# 屏桥 ScreenBridge

把 Wyse 瘦客户机、备用 Windows 电脑或 Android 设备变成 Windows 的局域网扩展屏。在 Windows 发送端完成六位码配对、选屏和连接。支持保存默认方案、排列扩展屏和登录后恢复连接，界面提供简体中文与 English。

## 下载与平台支持

在主电脑安装 Windows **发送端**，在用于显示画面的设备上选择对应的**接收端**。所有安装包和签名校验清单都可在发布页的 Assets 下载。[下载最新正式版](https://github.com/myucxy/ScreenBridge/releases/latest)

| 用途 | 发布附件 | 要求与能力 |
| --- | --- | --- |
| Windows 发送端 | `ScreenBridge-<版本>-Setup-x64.exe`（推荐）或 `ScreenBridge-<版本>-Windows-x64.exe`（绿色版） | Windows 10 22H2 或 Windows 11，x64。内置 Sunshine 和虚拟显示驱动。 |
| Wyse 3040 接收端 | `wyse-3040-receiver_<版本>-1_amd64.deb` | Debian 13 amd64，使用 Xorg。支持独立多屏扩展、屏幕电源联动、AirPlay 和 DLNA。 |
| Windows 接收端 | `ScreenBridge-Receiver-<版本>-Windows-x64-Preview.exe` | Windows 10/11 x64。直接运行，支持一块活动主屏的播放预览。 |
| Android 接收端 | `ScreenBridge-Receiver-<版本>-Android-arm64.apk` | Android 9 或以上，ARM64。支持最高 1080p、60 Hz 的单屏 H.264 播放预览和横竖屏锁定。 |

平台专项说明见 [Wyse / Debian](receiver/README.md)、[Windows 接收端](receiver/windows/README.md) 和 [Android 接收端](receiver/android/README.md)。

## 快速开始

1. **启动接收端。** 让两台设备接入可互访的同一局域网。在备用 Windows 电脑运行接收端 EXE，在 Android 安装并打开 APK，在 Wyse 安装 `.deb` 后启动接收端的 Xorg 会话。等屏幕显示 IP 和六位配对码。
2. **准备发送端。** 运行 Windows 发送端安装向导并按提示准备串流环境。使用绿色版时，可在「设置 → 设备与诊断」点击「一键准备 Windows」。首次安装驱动时按 Windows 提示授权。
3. **添加并连接。** 在发送端点击「添加接收端」，手输等待页上的 IP，或点「扫描局域网」选择设备。点「匹配」，输入当前六位码并确认。勾选想用的显示器，再点连接。配对成功后，同一台 Windows 电脑日常连接可以沿用已保存的配对。
4. **排列或断开。** 在「显示布局」排列扩展屏，也可在 Windows「设置 → 系统 → 显示」调整缩放。结束时点「断开」，屏桥回收本次连接的虚拟显示器并保留方案。

## 界面示例

**Windows 发送端** · 选择接收端和显示器，保存连接方案。

![Windows 发送端的选屏和连接方案界面](docs/screenshots/windows-dashboard.png)

**接收端等待页** · 配对时使用设备当前显示的 IP 和六位码。图中为示例数据。

![Wyse 接收端等待页，显示 IP、六位配对码及各屏实际输出](docs/screenshots/receiver-standby.png)

## 常见问题

- **找不到接收端** · 先确认两台设备可以互访。Android 保持接收端在前台，Windows 接收机确认专用网络允许入站 TCP `47995`。
- **配对码过期或设备使用中** · 以等待页上的当前码为准。一个接收端可保存多台电脑的配对，每次扩展会话由一台电脑独占。
- **触控回传** · Android 和 Win64 接收端提供预览。连接一块虚拟扩展屏后，在 Windows 发送端「设置 → 设备与诊断」选择「允许当前接收端触控」。授权随本次连接结束。
- **如何升级** · Windows 发送端和 Debian 接收端的更新入口在发送端「设置 → 软件更新」。Win64 和 Android 接收端可从等待页点击更新提示下载。Win64 将新版 EXE 存到当前程序目录，Android 下载后打开系统安装确认。从旧调试签名 APK 首次切换到正式版时，需要卸载旧包、安装正式版并重新配对。 [Android 升级说明](receiver/android/README.md#github-正式版)

## 开发与开源组件

- [设计文档](docs/design-v1.2.md)提供协议和架构说明。[构建脚本](scripts/Build-ScreenBridge.ps1)提供本地验证与打包入口。[发布记录](https://github.com/myucxy/ScreenBridge/releases)提供版本变更和校验说明。
- 视频采集和播放使用 Sunshine、Moonlight Qt 与 Moonlight Android，虚拟屏使用 Virtual Display Driver。许可证见各上游项目。 [Sunshine](https://github.com/LizardByte/Sunshine) · [Moonlight Qt](https://github.com/moonlight-stream/moonlight-qt) · [Moonlight Android](https://github.com/moonlight-stream/moonlight-android) · [Virtual Display Driver](https://github.com/VirtualDrivers/Virtual-Display-Driver)
