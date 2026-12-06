# 屏桥 ScreenBridge 接收端

本软件包用于 **已安装 Debian 13 amd64 的 Wyse 3040**。定制系统开机自动进入全屏等待页，显示接收端 IP 和六位配对码。日常选屏连接、断开、熄屏唤醒或重连均从 Windows 端「屏桥 ScreenBridge」发起。软件包内置带多输出坐标固定补丁的 Moonlight 播放器，支持独立逐屏串流。

## 安装和升级

```bash
sudo apt update
sudo apt install ./i965-va-driver-shaders_2.4.1-2_amd64.deb ./wyse-3040-receiver_0.2.12-1_amd64.deb
```

APT 需要能访问 Debian 软件源。两个 `.deb` 放在同一目录，完整的 `i965-va-driver-shaders` 提供 CherryView 的视频硬解与呈现能力。 [Debian i965 着色器驱动](https://packages.debian.org/trixie/i965-va-driver-shaders)

GitHub Release 的接收端文件名为 `wyse-3040-receiver_0.2.12-1_amd64.deb`，包含独立逐屏串流所需的修补版播放器。使用自行构建且未打包播放器的版本时，可用下文的 `fetch` 命令准备官方播放器进行单屏联调。

- 已有 Xorg 桌面时，可从应用菜单打开「Wyse 3040 扩展屏接收端」，或以普通用户运行 `wyse-receiver`。若当前桌面是 Wayland，请先切换为 Xorg 会话，以便程序切换物理显示器模式。
- 最小 Debian 安装可在本机终端登录后执行以下命令启动全屏会话；如有图形登录器，也可选择 `Wyse 3040 Receiver (Xorg)`：

```bash
startx /usr/bin/wyse-receiver-session -- :0
```

- 定制系统通过 `tty1` 自动登录进入全屏会话。在已安装旧版的 Wyse 上直接执行上述 `apt install` 升级，会保留已有配对凭据与界面语言设置。

## 会话电源与双屏待机

- 全屏会话由 `wyse-receiver-agent` 管理 DPMS：首次配对前保持亮屏，配对后无活动串流时默认闲置 2 分钟进入待机；从 Windows 发起连接时自动唤醒，串流期间保持亮屏。可在 Windows 端「设置 → 设备与诊断 → 接收端电源」调整时长。
- 未串流的显示器各自显示等待页，右侧电脑图标中显示六位配对码。主屏列出各接口的实际分辨率与刷新率，副屏显示自己的输出。Windows 勾选对应屏幕后，接收端在同一区域启动独立播放器进程。

## AirPlay 与安卓 / 小米 DLNA 投屏（多屏空闲优先）

Wyse 接收端同时支持 **Apple AirPlay**（iPhone / iPad / Mac 屏幕镜像与视频投屏，基于 `uxplay` + VA-API 硬解）与 **安卓 / 小米 DLNA 媒体投屏**（哔哩哔哩、小米相册/视频、腾讯、爱奇艺等 App 内「TV 投屏」按钮，基于内置 UPnP MediaRenderer + `mpv` VA-API 硬解），无需额外无线网卡，有线局域网开箱即用：

- **自动仲裁规则**：
  - 全部显示器空闲时：默认投向主显示器（设备名 `ScreenBridge`）；
  - 已有 1 块显示器正在扩展 Windows，另 1 块在线显示器空闲时：**不打断 Windows 扩展屏**，自动将 AirPlay / DLNA 路由到空闲显示器（设备名 `ScreenBridge (DP2)` 等，并发时建议分辨率上限 1080p）；
  - 全部在线显示器都在扩展 Windows 时：自动暂停 AirPlay 与 DLNA 广播，待任一屏幕断开空闲后自动恢复；
  - 外部投屏期间屏幕保持唤醒不熄屏，Windows 端显示器列表同步展示「AirPlay 投屏中 / DLNA 投屏中」。
- **存量设备启用投屏依赖**（全新 `sudo apt install ./wyse-3040-receiver_*.deb` 会自动安装推荐包；若此前已通过在线 OTA 升级，只需在 Wyse 终端执行一次）：

```bash
sudo apt update
sudo apt install uxplay avahi-daemon mpv xdotool gstreamer1.0-plugins-base gstreamer1.0-plugins-good gstreamer1.0-plugins-bad gstreamer1.0-libav gstreamer1.0-vaapi
```

## Windows 首次配对与日常使用

1. 在 Windows 端打开 `ScreenBridge-0.2.12-Windows-x64.exe`（或运行 `ScreenBridge-0.2.12-Setup-x64.exe` 安装后从桌面/开始菜单启动），点击「添加接收端」，填入等待页显示的 IP 和六位码。配对码每两分钟更新，配对成功后立即更新。
2. 勾选需要使用的物理显示器，点击「保存并连接」（已保存默认方案时点击「连接 N 块显示器」）。Windows 一体包会自动展开内置采集组件、完成视频配对并按接收端实际输出分辨率匹配扩展屏。
3. 取消勾选单个屏幕并点击「保存并应用」可结束对应串流并回收虚拟屏；点击「断开」结束当前接收端全部串流，同时保留勾选清单。详细操作见根目录 [README.md](../README.md)。

接收端可以保存多台 Windows 电脑的配对。整台接收端同一时间由一台电脑使用，其他已配对电脑尝试连接时显示「接收端使用中」。占用期间，仍在显示等待页的屏幕会显示当前配对码，供另一台电脑添加接收端。两端均需升级到对应候选版才能进行六位码配对。

## 诊断与离线播放器兜底

```bash
wyse-receiver diagnose
wyse-receiver fetch --from-file ./Moonlight-6.2.0-x86_64.AppImage
```

- `diagnose` 输出本机 IP、Xorg 可用模式、显示器 EDID 及 `i965` 的 H.264 硬解能力。若无 `/dev/dri/renderD*` 或无访问权限，请在 Wyse 本机图形会话中排查 `i915` 驱动与设备权限。
- 本地完整软件包内置修补后的 Moonlight 播放器。官方 AppImage 的 SHA‑256 为 `787b0dcbd42ae90620e76fb8d77d7c441ba6473a91c2d7fc3a0fc2466f992437`。 [Moonlight 6.2.0](https://github.com/moonlight-stream/moonlight-qt/releases/tag/v6.2.0)

## 卸载

执行 `sudo apt remove wyse-3040-receiver` 可卸载本包。当前用户的数据目录 `~/.local/share/wyse-receiver` 与配置目录 `~/.config/wyse-receiver` 可按需手动清理。
