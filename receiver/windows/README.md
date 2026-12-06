# 屏桥 Windows 接收端预览

这是独立的 Windows 10/11 x64 接收应用。预览支持等待页、Windows 显示器枚举、屏桥六位码配对和整机独占租约。含已校验 Moonlight Qt 6.2.0 的构建可以联调单屏 H.264 硬解播放。

```powershell
.\scripts\Build-ScreenBridge.ps1 -Target WindowsReceiver
```

在 GitHub Release 或构建目录 `work/builds/<时间>/windows-receiver/` 找到 `ScreenBridge-Receiver-<版本>-Windows-x64-Preview.exe`。直接运行会全屏显示与 Wyse 一致的等待页，并在 TCP `47995` 等待局域网发送端。另一台 Windows 电脑打开屏桥发送端，填写等待页的 IPv4 和右侧六位码。内置播放器校验通过时，一块活动主显示器可联调单屏扩展。接收机无需安装虚拟显示驱动。

```powershell
.\ScreenBridge-Receiver-0.2.14-Windows-x64-Preview.exe
```

`--windowed` 以窗口模式启动。`--loopback` 只允许本机连接，即使同时提供了旧版 `--lan` 参数也以 `--loopback` 为准。`--pair-only` 只开放配对验证。如果发送端连不上，检查接收机的可信专用网络是否允许该应用入站 TCP `47995`。

在本地构建时，可给 `Build-ScreenBridge.ps1` 加 `-WindowsReceiverPlayerZip` 和官方固定 ZIP 路径。开发版也可在 `--playback` 之后传入 `--player-zip=<官方ZIP路径>`。SHA-256 为 `6f91d268b41ed5ca8066d9d7578dc403b8db190991ff48f00b1700465f8f7ebf`。目录 `%LOCALAPPDATA%\ScreenBridge Receiver Preview` 保存此接收端的身份和授权，每台主机和视频端口分别保存视频配置。 [Moonlight Qt 官方便携版与对应源码](https://github.com/moonlight-stream/moonlight-qt/releases/tag/v6.2.0) · [GPL-3.0](https://github.com/moonlight-stream/moonlight-qt/blob/v6.2.0/LICENSE)

等待页底部以当前界面语言显示最小化和退出快捷键。窗口获得焦点时，`Ctrl+Alt+Shift+F` 切换全屏，`Ctrl+Alt+Shift+M` 最小化，`Ctrl+Alt+Shift+Q` 打开退出确认。确认退出会关闭控制代理。

进入播放后使用 Moonlight 自己的窗口快捷键，Windows 发送端仍可主动断开。屏桥等待页会在会话结束后恢复。

默认使用无边框全屏串流。配对及初始化阶段显示屏桥的「正在连接画面」，播放器就绪后切到串流。使用 `--windowed` 启动可让等待页和串流都在窗口里显示。

使用包含触控回传的构建时，在发送端连接一块虚拟扩展屏，再从「设置 → 设备与诊断」允许当前接收端触控。具备触摸屏的接收机可在前台 Moonlight 预览画面上发送触点。授权在本次连接结束时失效。

包含自动检查功能的正式 EXE 启动后会检查 GitHub 正式版。待机时点击「有更新 · 下载」，新版 EXE 通过 SHA-256 校验后保存在当前程序的同一目录，使用带版本号的文件名。退出旧接收端并运行新版 EXE，可继续使用本机已有配对记录。
