# 屏桥 ScreenBridge Debian 接收端

本软件包为 **Debian 13 (amd64) 通用接收端**，当前以 **Dell Wyse 3040** 作为主要测试与适配机型。启动后进入全屏等待页，显示接收端 IP 与六位配对码，并自动探测本机 GPU / VA-API 硬解驱动（`iHD` / `radeonsi` / `i965` / 软件回退）与多点触控屏设备（`evdev`）。

日常选屏连接、断开、熄屏唤醒、重连与免 SSH 在线升级均由 Windows 控制端「屏桥 ScreenBridge」发起。软件包内置带多输出坐标固定补丁的 Moonlight 播放器，支持独立逐屏串流。

支持分区的播放器可在 Xorg 下把同一物理屏拆为多个独立扩展区域，已配对的电脑可以分别占用空闲区域。老款 Intel Xorg 或软件解码设备最多同时播放两路，其他设备以控制端显示的通道、像素和码率限制为准。发行流程在 Debian 13 中运行 `scripts/build-debian-moonlight.sh`，从固定上游源码构建播放器。本地打包时可用 `Build-ScreenBridge.ps1 -Target Receiver -DebianOutputPlayer <播放器路径>` 指定构建产物。旧播放器保留原有逐屏播放能力。

## 安装和升级

```bash
sudo apt update
sudo apt install ./screenbridge-receiver_0.5.4-1_amd64.deb
```

- **现代 Intel / AMD Debian 主机**：`Recommends` 会自动安装 `intel-media-va-driver` / `mesa-va-drivers`，接收端自动启用 `iHD` 或 `radeonsi` 硬解与 H.264 / HEVC 自适应协商。
- **Dell Wyse 3040（Intel Atom CherryView）** 建议一并安装 Debian `non-free` 提供的 `i965-va-driver-shaders`（`sudo apt install ./i965-va-driver-shaders_*.deb ./screenbridge-receiver_*.deb`）。接收端启动时检查 i965 的 H.264 硬解能力，支持后最多同时两路、合计 32 Mbps。可尝试 2560 × 1440、60 FPS，实际流畅度取决于设备负载。持续过载时可自动降低串流帧率并重连该路，屏幕分辨率保持不变。
- 若控制端提示软件解码，可用接收端会话用户运行 `LIBVA_DRIVER_NAME=i965 vainfo --display drm --device /dev/dri/renderD128`，检查输出是否包含 `VAProfileH264` 和 `VAEntrypointVLD`。设备节点按实际情况选择。软件解码下 2560 × 1440 整屏会优先尝试 30 FPS，分屏可在接收端设置中选择 30 FPS。
- **从旧版 `wyse-3040-receiver` 升级**：本包声明了 `Replaces/Breaks/Provides: wyse-3040-receiver`，支持通过控制端免 SSH OTA 或 `sudo apt install` 原地平滑更名升级，已有配对凭据、语言设置与旧命令名（`wyse-receiver` / `wyse-receiver-session`）均完整保留。
- 最小 Debian 安装可通过以下命令启动全屏会话，或在登录器中选择 `ScreenBridge Receiver (Xorg)`：

```bash
startx /usr/bin/screenbridge-receiver-session -- :0
```

## 触控回传自动适配（Linux）

- 接收端启动时自动探测 `/dev/input/event*` 多点触控设备（`ABS_MT_*`）。
- 检测到触控屏时，在 Windows 控制端开启该接收端触控权限后，支持通过 `evdev` + `xinput --map-to-output` 自动将多点触控（120 Hz MOVE 合并）回传至对应 Windows 扩展屏；无触屏设备零后台开销。

## 会话电源与 AirPlay / DLNA 投屏

Wyse 3040 熄屏时短按机身电源键唤醒。亮屏时短按打开电源菜单，默认选中「取消」。再短按切换选项，快速连按两次确认。停留 5 秒不操作会自动关闭。分屏串流时菜单显示在主屏上方。升级后正在运行的接收端每 10 秒重新查找电源键设备。

- 全屏会话由 `screenbridge-receiver-agent` 管理 DPMS：首次配对前保持亮屏，配对后无活动串流时默认闲置 2 分钟进入待机；从 Windows 发起连接时自动唤醒。
- 完整支持 Apple AirPlay（`uxplay`）与安卓/小米 DLNA 投屏（`mpv`），多屏场景下自动路由到空闲显示器，不打断 Windows 扩展屏。

## 诊断与卸载

```bash
screenbridge-receiver diagnose
sudo apt remove screenbridge-receiver
```

当前用户数据目录为 `~/.local/share/screenbridge-receiver`、配置目录为 `~/.config/screenbridge-receiver`（从旧版升级的机器自动沿用 `~/.local/share/wyse-receiver` 与 `~/.config/wyse-receiver`）。
