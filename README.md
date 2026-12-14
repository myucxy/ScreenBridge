# 屏桥 ScreenBridge

把同一局域网里的电脑、手机或平板用作 Windows 的扩展屏。你可以把聊天窗口拖到手机上，也可以把一块大屏拆成几个区域，让两台电脑各用一部分。

[下载最新正式版](https://github.com/myucxy/ScreenBridge/releases/latest) · [全部版本](https://github.com/myucxy/ScreenBridge/releases) · [快速开始](#快速开始) · [分屏与多台电脑共享](#分屏与多台电脑共享)

![屏桥 Windows 控制端，三台接收端同时提供四路扩展屏](docs/screenshots/windows-dashboard.png)

## 下载哪个文件

在需要扩展桌面的主电脑上安装**控制端**。在用来显示画面的设备上运行**接收端**。如果两台都是 Windows，按各自用途选择不同的文件。

| 用途 | Release 附件 | 系统要求 |
| --- | --- | --- |
| Windows 控制端 | `ScreenBridge-<版本>-Setup-x64.exe` | Windows 10 22H2 或 Windows 11 x64。一体安装包包含桌面界面、运行时、Sunshine 和虚拟显示驱动。 |
| [Windows 接收端](receiver/windows/README.md) | `ScreenBridge-Receiver-<版本>-Windows-x64-Preview.exe` | Windows 10/11 x64，便携预览版，直接运行。 |
| [Android 接收端](receiver/android/README.md) | `ScreenBridge-Receiver-<版本>-Android-arm64.apk` | Android 9 及以上，ARM64。支持方向锁定、分区播放和触控回传。 |
| [Debian 接收端](receiver/README.md) | `screenbridge-receiver_<版本>-1_amd64.deb` | Debian 13 amd64，Xorg 会话，包括 Dell Wyse 3040。 |

## 快速开始

1. **打开接收端。** 两台设备接入可互访的局域网。接收端等待页会显示 IP、六位配对码和已连接的显示器。Android 请保持应用在前台。
2. **安装 Windows 控制端。** 首次安装时选择准备串流环境，按 Windows 提示授权。接收端无需安装虚拟显示驱动。
3. **配对。** 在控制端点击「添加接收端」，手动输入 IP 或点「扫描局域网」。选择目标设备，输入等待页上的六位码。日常连接会沿用已保存的配对。
4. **选屏连接。** 勾选需要的显示器或分区，保存默认方案并点击连接。进入「显示布局」拖动屏幕，使鼠标移动方向与实际摆放一致。
5. **下次自动恢复。** 在「本机连接方案」中勾选「登录 Windows 后自动连接」。需要接收端随主机休眠时，再勾选「跟随 Windows 熄屏和唤醒」。

![Windows 接收端等待页，展示示例 IP、六位配对码、两块显示器和快捷键](docs/screenshots/windows-standby.jpg)

图中使用示例设备和配对码。请以自己的接收端当前显示的内容为准。Windows 接收端按 `Ctrl + Alt + Shift + M` 最小化，按 `Ctrl + Alt + Shift + Q` 退出。

## 分屏与多台电脑共享

在左侧选中接收端，进入「接收端设置」，选择要拆分的物理屏。可以选择左右、上下、九宫格或自定义网格。输入行列比例或拖动分隔线，就能预览每个区域的分辨率。勾选要启用的区域后点击「应用」。

![接收端设置中的自定义四分屏，1920 × 1080 屏幕均分为四个 960 × 540 区域](docs/screenshots/windows-split.png)

**共享布局由接收端保存，每台电脑单独保存自己的选屏方案。** 在支持共享的接收端上，「分区使用范围」可选「仅本机」或「共享分区」。前者把这块物理屏的所有分区保留给本机。选择后者并应用后，电脑 A 和电脑 B 可以分别连接空闲的上区和下区。悬停或点击问号可查看区别。如果布局调整会影响正在使用的区域，需按提示由受影响的使用方确认。点击某个分区的「释放」只结束本机对它的使用。

![同一接收端的上区由本机使用，下区显示其他电脑使用中](docs/screenshots/windows-shared.png)

可划分的区域数和能同时播放的路数取决于不同条件。控制端会显示同时播放的上限。Android 当前最多两路，合计 20 Mbps。能否达到目标分辨率和帧率还取决于接收端解码能力、主机编码能力及网络。

## 常见问题

**只想复制主屏怎么办？** 在「设置与偏好 → 本机串流」选择复制主屏。复制模式连接当前设备，扩展模式使用勾选方案。

**找不到设备怎么办？** 确认两端网络互通，按等待页 IP 手动添加。Windows 接收端需要允许可信专用网络访问 TCP `47995`。扫描只在点击按钮时开始。

**虚拟屏被禁用，或主界面跑到看不见的屏幕上怎么办？** 点击连接可请求 Windows 启用随包驱动。若实体屏仍不是主屏，进入 Windows「设置 → 系统 → 屏幕」，选中实体屏并设为主显示器。选中窗口后可用 `Win + Shift + ← / →` 把它移回当前显示器。

**如何开启触控？** 先用扩展模式连接，在左侧选中接收端，打开「连接与维护 → 允许触控」，核对目标后确认。也可以使用「显示器」页上的快捷按钮。本机一次只授权一台接收端。Android 支持本机占用的分区，Windows 和 Debian 支持符合条件的单个整屏。连接或映射变化后，请核对画面并重新授权。

![连接与维护页面，显示本机上区、其他电脑占用的下区和允许触控按钮](docs/screenshots/windows-connection-tools.png)

**如何升级？** 在控制端「设置与偏好 → 软件更新」检查版本。Android 接收端下载后按系统提示确认安装。Windows 便携接收端使用等待页的更新入口。使用新版分屏和共享功能时，建议同时升级控制端与接收端。

## 构建与开源组件

[设计文档](docs/design-v1.2.md) · [构建脚本](scripts/Build-ScreenBridge.ps1) · [发布记录和校验清单](https://github.com/myucxy/ScreenBridge/releases)

桌面界面使用 [Avalonia](https://github.com/AvaloniaUI/Avalonia)。采集、播放和虚拟显示依赖 [Sunshine](https://github.com/LizardByte/Sunshine)、[Moonlight Qt](https://github.com/moonlight-stream/moonlight-qt)、[Moonlight Android](https://github.com/moonlight-stream/moonlight-android) 和 [Virtual Display Driver](https://github.com/VirtualDrivers/Virtual-Display-Driver)。许可证和源代码见各上游项目。
