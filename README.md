# ScreenBridge · 屏桥

> 把低功耗 Linux 瘦客户机（当前实机适配 **Dell Wyse 3040 / Debian 13**）改造成 **Windows 10/11 的专用局域网扩展显示器接收盒**——开机自动待命、无需操作接收端键鼠，由 Windows 端一站式完成配对、逐屏选择、分辨率匹配与电源联动。

## 项目简介

很多闲置的 x86 低功耗瘦客户机（如 Dell Wyse 3040，搭载 Intel CherryView 核显与千兆网口）性能足够做 H.264 硬件解码，却缺少一套「插电即用、不抢主机声音、不误传主屏、窗口不丢失」的局域网扩展屏管理方案。

**ScreenBridge（屏桥）** 复用成熟的开源底层组件（Virtual Display Driver、Sunshine、Moonlight Qt），聚焦于构建一套可靠的双端编排、采集保护与桌面体验层：

- **真扩展桌面 & 多屏独立串流**：Windows 端按所选物理屏自动分配和回收虚拟显示器，支持单台接收端双物理屏同时独立串流与混合分辨率（如 `1920×1080` + `1280×800` / `1366×768`），每块屏幕可在 Windows 显示设置中独立排列和设置缩放。
- **采集防泄漏保护（红线约束）**：包含针对固定版本 Sunshine 的采集目标锁定补丁；当目标虚拟副屏被停用、驱动重启或显示拓扑变化时强制停流，绝不静默回退采集 Windows 主屏。默认不劫持主机音频、不回传远程键鼠。
- **实际输出像素对齐 & 智能识别**：接收端通过 RandR / EDID 上报物理尺寸、原生模式与实际输出模式，Windows 端按实际输出协商串流分辨率并计算推荐 DPI 缩放；相同 EDID 的多台显示器按物理接口隔离编号，换口与热插拔可保持映射。
- **电源联动 & 登录后自动恢复**：支持「跟随 Windows 熄屏和唤醒」（Xorg DPMS 待机/唤醒）与「登录 Windows 后自动恢复连接」；首次配对前保持亮屏，配对后默认闲置 2 分钟进入待机，连接时自动唤醒。
- **六位码配对与整机独占**：Windows 输入接收端 IPv4 和等待页显示的六位码，程序在后台校验接收端 TLS 公钥。一个接收端可记住多台电脑，同一时间供一台电脑使用。圆角三栏界面和独立设置窗口支持简体中文与 English，等待页显示各屏实际输出模式。

## 界面截图

### Windows 主页面

左栏添加和切换接收端，中间勾选要扩展的屏幕，右栏保存方案和发起连接。

![Windows 主页面，显示两块可选屏幕、实际输出和默认方案](docs/screenshots/windows-dashboard.png)

### 接收端主等待页

左下显示接收端 IPv4，右上电脑图标显示六位配对码，右下列出各屏的实际分辨率和刷新率。截图里的 IPv4 和配对码为示例。首次添加时请使用接收端当前显示的值。

![接收端主等待页，右上电脑图标显示六位配对码，右下列出两块屏幕的实际输出](docs/screenshots/receiver-standby.png)

## 架构概览

```text
Windows 10/11 (ScreenBridge · .NET 10 WinForms)
 ├── 虚拟显示驱动 (Virtual Display Driver) + 受管多实例 Sunshine（硬编 / 防主屏回退补丁）
 ├── 局域网发现、选屏编排、分辨率/DPI 匹配、窗口一键召回、电源状态同步
 └── HTTPS (TLS 公钥固定 + Bearer Token) ──►
                                            Linux 接收端 (Debian 13 · Go + Python/Tk)
                                             ├── wyse-receiver-agent (Go 控制服务 / Xorg DPMS / RandR 热插拔)
                                             ├── 全屏多屏等待页 & 诊断工具 (wyse-receiver)
                                             └── 修补版 Moonlight Qt (Intel i965 VA-API 硬解 / X11 坐标锁定)
```

## 快速开始

### Windows 接收端预览

如果备用电脑也运行 Windows 10/11 x64，可使用独立的 Windows 接收端预览。接收端启动后可在局域网配对，等待页显示最小化和退出快捷键。随包播放器可在一块活动主屏联调 H.264 硬解。主控端会列出接收端检测到的显示器及播放受限原因。 [Windows 接收端用法与验证范围](receiver/windows/README.md)

### 1. 准备两端和局域网

将 Windows 电脑和接收端连到能互相访问的同一局域网，给接收端接上要使用的显示器。六位码配对与远程自动更新需要两端都升级到新版协议。 [GitHub Releases](https://github.com/myucxy/ScreenBridge/releases/tag/v0.2.14)

- **Windows 安装向导（推荐）** `ScreenBridge-0.2.14-Setup-x64.exe` 内置 Sunshine 采集组件和签名版 MttVDD 虚拟显示驱动，支持自选安装目录、快捷方式和可选的登录启动。
- **Windows 绿色便携版** `ScreenBridge-0.2.14-Windows-x64.exe` 内置 .NET 10、Sunshine 和虚拟显示驱动，也用于应用内签名更新。
- **Win64 接收端预览** `ScreenBridge-Receiver-0.2.14-Windows-x64-Preview.exe` 内置 Moonlight Qt 6.2.0，可直接启动配对。单屏播放处于预览阶段，两台实体 Windows 电脑之间的视频上屏仍待验收。
- **Debian 13 接收端** `wyse-3040-receiver_0.2.14-1_amd64.deb` 内置独立逐屏串流所需的修补版 Moonlight，搭配 Debian 的 `i965-va-driver-shaders` 使用；并支持 Wyse 端 AirPlay 与安卓/小米 DLNA 多屏空闲优先投屏。
- **发布文件校验** `SHA256SUMS.txt` 列出文件哈希，`SHA256SUMS.txt.sig` 是清单的 Ed25519 分离签名。
- **Android 接收端** `ScreenBridge-Receiver-0.2.14-Android-arm64.apk` 适用于 Android 9+ ARM64，支持局域网六位码配对、单屏 H.264 播放预览和横竖屏锁定。从调试签名的早期预览升级时需重新安装并配对。 [Android 接收端说明](receiver/android/README.md)

已有离线一体包时，使用一体包准备 Windows 串流环境，并在 Debian 安装随包提供的完整 `.deb`。 [接收端安装说明](receiver/README.md)

### 2. 安装接收端（Debian 13 amd64）

在 Debian 上进入下载目录，以有 `sudo` 权限的用户安装公开版：

```bash
sudo apt update
sudo apt install i965-va-driver-shaders ./wyse-3040-receiver_0.2.14-1_amd64.deb
```

使用自行构建且未打包播放器的版本时，以运行接收端的普通用户执行 `wyse-receiver fetch` 下载并校验官方 Moonlight，供单屏联调。手里已有官方 AppImage 时可用 `wyse-receiver fetch --from-file ./Moonlight-6.2.0-x86_64.AppImage`。

已使用定制镜像时，接收端会随图形会话显示全屏等待页。升级后重新进入该会话，原有配对和语言设置可继续使用。在还没有启动 Xorg 的最小 Debian 安装上，用普通用户登录本机 tty，运行以下命令启动等待页。已有图形登录器时，可选择「屏桥接收端（Xorg）」或 `ScreenBridge Receiver (Xorg)` 会话。 [接收端安装说明](receiver/README.md)

```bash
startx /usr/bin/wyse-receiver-session -- :0
```

### 3. 在 Windows 端配对并连接

1. **准备串流环境。** 使用 Windows 安装向导安装时，向导会默认自动解压内置 Sunshine 并安装虚拟显示驱动与局域网防火墙；若使用绿色单文件版或跳过了安装向导中的环境准备步骤，打开客户端后在「设置 → 设备与诊断」点击「一键准备 Windows」（或直接连接）即可自动完成。
2. **添加接收端。** 点击左栏「＋」或首次使用时的「添加接收端」。输入等待页显示的 IPv4 和右侧电脑图标中的当前六位码，点击「配对」。成功后可在 Windows 主页面看到接收端和屏幕列表。
3. **选屏并连接。** 按屏号、接口和「实际输出」勾选显示器。「保存并连接」会保存方案并启动连接。暂时只想保存时点「保存为默认」，之后点击「连接 N 块显示器」即可使用已保存的方案。
4. **调整和断开。** 点击显示器行内的「详情」核对原生模式、实际输出和串流模式。在 Windows「设置 → 系统 → 显示」排列扩展屏及调整缩放。显示器正在使用时，变更勾选后点「保存并应用」。点击「断开」回收本次虚拟屏，默认方案会保留。

### 常用设置与连接提示

- **自动连接** 先打开该接收端的「登录 Windows 后自动连接」，再完成一次手动连接。主动断开会清除该次恢复意图。
- **电源与显示方式** 「跟随 Windows 熄屏和唤醒」在默认方案区。语言在「设置 → 常规」，复制主屏、Windows 准备、窗口召回和闲置熄屏在「设置 → 设备与诊断」。
- **配对码过期或接收端使用中** 配对码约每两分钟轮换，成功配对后也会更新，请读取等待页上的新码。接收端可配对多台电脑，扩展时由一台电脑独占。按钮显示「接收端使用中」时暂不可用，等正在使用的电脑断开后再连接。
- **Sunshine 视频配对** 使用公开版和单独安装的 Sunshine 时，如提示需要视频配对，可从「设置 → 设备与诊断 → 视频配对」发起，按 Windows 提示在 Sunshine 的 PIN 页面输入视频配对码。
- **版本更新检测与双端升级** 在「设置 → 常规 → 软件更新」可检测 GitHub Releases 并通过 Ed25519 签名校验下载 Windows 客户端更新（下载后由用户自主选择立即重启更新或退出时更新）。在「设置 → 设备与诊断 → 接收端更新」可推送接收端更新（优先接收端直连下载，无外网自动回退由 Windows 下载上传；支持下次重启自动升级或立即会话热重载升级并在升级后自动恢复原投屏）。
- **接收端读不到或画面起不来** 先核对同一局域网、接收端 IPv4 和两端版本，再查看 Windows「设备与诊断 → 串流日志」。可在接收端以普通用户运行 `wyse-receiver diagnose` 核对显示模式和硬件解码。

## 目录结构

| 目录 / 文件 | 说明 |
| --- | --- |
| `host/ScreenBridge/`、`host/ScreenBridge.Tests/` | Windows 客户端（.NET 10 WinForms）及自动化测试源码、`display-probe.cpp` |
| `receiver/` | Debian 接收端 Go 控制服务、Python/Tk 全屏等待页、诊断工具及 `.deb` 打包脚本 |
| `moonlight-patch/`、`sunshine-patch/` | 锁定上游版本的窗口坐标固定与采集保护补丁 |
| `docs/` | 主页面截图、详细设计文档（`design-v1.2.md`）、交互原型与优化变更记录 |
| `scripts/` | 本地统一测试与打包脚本（`Build-ScreenBridge.ps1`） |
| `.github/workflows/` | GitHub Actions CI 验证、自动打 Tag 与自动发布 Release 工作流 |
| `VERSION` | 当前发布版本号（推送 `main` 时由工作流自动检测并创建 `v<VERSION>` Tag 与 Release） |
| `assets/`、`upstream/`、`outputs/`、`work/` | 本地构建载荷、上游源码快照、已验收离线大包与中间产物（已通过 `.gitignore` 排除出 Git 仓库） |

## 本地构建与测试

### 使用统一脚本（Windows 推荐）
```powershell
.\scripts\Build-ScreenBridge.ps1 -Target Verify
.\scripts\Build-ScreenBridge.ps1 -Target All -WindowsVersion 0.2.14
```
候选包按时间戳输出到 `work/builds/`，验收后再移入 `outputs/`。

### 手动单端命令
- **Debian 接收端**：
  ```bash
  cd receiver
  go test -race ./... && go vet ./...
  GOOS=linux GOARCH=amd64 GOAMD64=v1 CGO_ENABLED=0 \
    go build -buildvcs=false -trimpath -ldflags="-s -w" -o wyse-receiver-agent .
  python3 build.py wyse-3040-receiver.deb [../assets/receiver/moonlight-output-final] --agent ./wyse-receiver-agent
  ```
- **Windows 客户端**：
  ```powershell
  $helper = Join-Path $PWD 'work/screenbridge-pair.exe'
  New-Item -ItemType Directory -Path work -Force | Out-Null
  Push-Location receiver
  try { go build -buildvcs=false -trimpath -o $helper ./cmd/screenbridge-pair } finally { Pop-Location }
  dotnet build host/ScreenBridge.Tests/ScreenBridge.Tests.csproj -c Release "-p:ScreenBridgePairingHelper=$helper" -o work/tests
  dotnet work/tests/ScreenBridge.Tests.dll
  dotnet publish host/ScreenBridge/ScreenBridge.csproj -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:DebugType=None -p:Version=0.2.12 "-p:ScreenBridgePairingHelper=$helper" -o work/publish
  ```
- **接收端界面语言检查**（在 Wyse Xorg 会话内运行）：
  ```bash
  python3 receiver/test_language_ui.py /usr/bin/wyse-receiver
  ```

## 自动打 Tag 与自动发布 Release

本仓库配置了两套 GitHub Actions 工作流：
1. **`.github/workflows/ci.yml`**：每次 `push` 到 `main` 或发起 PR 时，自动在 `ubuntu-latest` 上运行 Go 测试（含 `-race`）、`go vet`、`receiver.py` 校验与 `.deb` 打包检查，在 `windows-latest` 上编译并运行 `.NET 10` `ScreenBridge.Tests`。
2. **`.github/workflows/release.yml`**：
   - 推送代码到 `main` 时读取根目录 `VERSION` 文件；若远程尚不存在 `v<VERSION>` Tag，自动完成双端测试与编译、生成 `SHA256SUMS.txt`、自动创建并推送注释 Tag `v<VERSION>`，并发布对应的 **GitHub Release**。
   - 也支持直接推送 `v*` Tag，或在 GitHub Actions 页面通过 **Run workflow** 手动指定版本号发布。
   - 如需提供包含离线虚拟显示驱动与修补版 Sunshine / Moonlight 的完整一体包，可在本地使用 `assets/` 打包后直接补充上传至对应 Release。

## 上游组件与开源致谢

- **Sunshine**：采集保护补丁 `sunshine-patch/` 针对 [LizardByte/Sunshine v2026.914.233613](https://github.com/LizardByte/Sunshine/tree/v2026.914.233613)（提交 `63d35f702ee9e362e43263742981836ec0710384`），遵循 GPLv3。
- **Moonlight Qt**：X11 坐标锁定补丁 `moonlight-patch/` 针对 [moonlight-stream/moonlight-qt v6.2.0](https://github.com/moonlight-stream/moonlight-qt/tree/v6.2.0)（提交 `de2467e433821664cdd2224aad8c89a625be1ad9`），遵循 GPLv3。
- **Virtual Display Driver**：使用 [Virtual-Display-Driver 25.7.23](https://github.com/VirtualDrivers/Virtual-Display-Driver/tree/25.7.23)，遵循 MIT。
- 更多架构细节、实机帧率与双屏验收数据见 [docs/design-v1.2.md](docs/design-v1.2.md)。
