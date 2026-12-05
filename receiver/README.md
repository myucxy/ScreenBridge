# 屏桥 ScreenBridge 接收端

本软件包用于 **已安装 Debian 13 amd64 的 Wyse 3040**。定制系统开机自动进入全屏等待页，显示 Wyse 地址、设备指纹与配对状态。日常选屏连接、断开、熄屏唤醒或重连均从 Windows 端「屏桥 ScreenBridge」发起。当前接收端已内置带多输出坐标固定补丁的 Moonlight 播放器，支持单屏与双屏独立串流。

## 安装和升级

```bash
sudo apt update
sudo apt install ./i965-va-driver-shaders_2.4.1-2_amd64.deb ./wyse-3040-receiver_0.2.0~dev17-1_amd64.deb
```

APT 需要能访问 Debian 软件源。两个 `.deb` 放在同一目录，完整的 `i965-va-driver-shaders` 提供 CherryView 的视频硬解与呈现能力。 [Debian i965 着色器驱动](https://packages.debian.org/trixie/i965-va-driver-shaders)

- 已有 Xorg 桌面时，可从应用菜单打开「Wyse 3040 扩展屏接收端」，或以普通用户运行 `wyse-receiver`。若当前桌面是 Wayland，请先切换为 Xorg 会话，以便程序切换物理显示器模式。
- 最小 Debian 安装可在本机终端登录后执行以下命令启动全屏会话；如有图形登录器，也可选择 `Wyse 3040 Receiver (Xorg)`：

```bash
startx /usr/bin/wyse-receiver-session -- :0
```

- 定制系统通过 `tty1` 自动登录进入全屏会话。在已安装旧版的 Wyse 上直接执行上述 `apt install` 升级，会保留已有配对凭据与界面语言设置。

## 会话电源与双屏待机

- 全屏会话由 `wyse-receiver-agent` 管理 DPMS：首次配对前保持亮屏，配对后无活动串流时默认闲置 2 分钟进入待机；从 Windows 发起连接时自动唤醒，串流期间保持亮屏。可在 Windows 端「高级设置 → 闲置熄屏」调整时长。
- 接入两块显示器时，未串流的显示器显示独立布局的等待页并优先采用其首选模式；Windows 勾选对应屏幕后，接收端在精确 RandR 坐标上启动独立播放器进程。

## Windows 首次配对与日常使用

1. 在 Windows 端打开 `ScreenBridge-0.2.0-dev14-Windows-x64.exe`，点击「添加接收端」，填入 Wyse 等待页显示的 IP、完整设备指纹和 6 位连接码完成配对。
2. 勾选需要使用的物理显示器，点击「连接所选」。Windows 一体包会自动展开内置采集组件、完成视频配对并按接收端实际输出分辨率匹配扩展屏。
3. 取消勾选单个屏幕可结束对应串流并回收虚拟屏；点击「断开」结束当前接收端全部串流，同时保留勾选清单。详细操作见 `outputs/屏桥 ScreenBridge 使用说明.md`。

## 诊断与离线播放器兜底

```bash
wyse-receiver diagnose
wyse-receiver fetch --from-file ./Moonlight-6.2.0-x86_64.AppImage
```

- `diagnose` 输出本机 IP、Xorg 可用模式、显示器 EDID 及 `i965` 的 H.264 硬解能力。若无 `/dev/dri/renderD*` 或无访问权限，请在 Wyse 本机图形会话中排查 `i915` 驱动与设备权限。
- 当前版本（`0.2.0~dev17-1`）已直接内置修补后的 Moonlight 播放器，无需联网下载。若在特殊手动联调场景下使用官方 AppImage 兜底，其 SHA‑256 为 `787b0dcbd42ae90620e76fb8d77d7c441ba6473a91c2d7fc3a0fc2466f992437`。 [Moonlight 6.2.0](https://github.com/moonlight-stream/moonlight-qt/releases/tag/v6.2.0)

## 卸载

执行 `sudo apt remove wyse-3040-receiver` 可卸载本包。当前用户的数据目录 `~/.local/share/wyse-receiver` 与配置目录 `~/.config/wyse-receiver` 可按需手动清理。
