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

### 1. 获取安装包
从 [GitHub Releases](https://github.com/myucxy/ScreenBridge/releases) 获取两端安装包。新配对流程需同时升级 Windows 和 Debian。

- **Windows 客户端** `ScreenBridge-0.2.1-dev1-Windows-x64.exe` 适用于 Windows 10 22H2 和 Windows 11 x64。GitHub 包内置 .NET 10 运行时和六位码配对组件，Sunshine 和虚拟显示驱动单独准备。
- **Debian 13 接收端** `wyse-3040-receiver_0.2.1.dev4-1_amd64.deb` 搭配 Debian `i965-va-driver-shaders`。用于逐屏串流的修补版 Moonlight 单独准备。

### 2. 安装接收端（Debian 13 amd64）
```bash
sudo apt update
sudo apt install i965-va-driver-shaders ./wyse-3040-receiver_0.2.1.dev4-1_amd64.deb
```
最小安装可在终端通过 `startx /usr/bin/wyse-receiver-session -- :0` 启动全屏等待页；已装旧版定制 ISO 的 Wyse 3040 直接执行上述 `apt install` 升级即可保留原有配对和语言设置。详细说明见 [receiver/README.md](receiver/README.md)。

### 3. 在 Windows 端配对并连接
1. 运行 `ScreenBridge`，点击侧栏添加接收端，输入接收端等待页显示的 IPv4 地址和右侧电脑图标中的六位配对码。
2. 勾选需要扩展的物理显示器，点击「连接所选」即可自动分配虚拟屏、完成视频配对并开始串流。
3. 语言切换在「设置 → 常规」，驱动准备、专用网络放行、复制模式、窗口召回与闲置熄屏在「设置 → 设备与诊断」。

## 目录结构

| 目录 / 文件 | 说明 |
| --- | --- |
| `host/ScreenBridge/`、`host/ScreenBridge.Tests/` | Windows 客户端（.NET 10 WinForms）及自动化测试源码、`display-probe.cpp` |
| `receiver/` | Debian 接收端 Go 控制服务、Python/Tk 全屏等待页、诊断工具及 `.deb` 打包脚本 |
| `moonlight-patch/`、`sunshine-patch/` | 锁定上游版本的窗口坐标固定与采集保护补丁 |
| `docs/` | 详细设计文档（`design-v1.2.md`）、交互原型与优化变更记录 |
| `scripts/` | 本地统一测试与打包脚本（`Build-ScreenBridge.ps1`） |
| `.github/workflows/` | GitHub Actions CI 验证、自动打 Tag 与自动发布 Release 工作流 |
| `VERSION` | 当前发布版本号（推送 `main` 时由工作流自动检测并创建 `v<VERSION>` Tag 与 Release） |
| `assets/`、`upstream/`、`outputs/`、`work/` | 本地构建载荷、上游源码快照、已验收离线大包与中间产物（已通过 `.gitignore` 排除出 Git 仓库） |

## 本地构建与测试

### 使用统一脚本（Windows 推荐）
```powershell
.\scripts\Build-ScreenBridge.ps1 -Target Verify
.\scripts\Build-ScreenBridge.ps1 -Target All -WindowsVersion 0.2.1-dev1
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
    -p:DebugType=None -p:Version=0.2.1-dev1 "-p:ScreenBridgePairingHelper=$helper" -o work/publish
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
