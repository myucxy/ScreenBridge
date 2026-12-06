# 屏桥 Windows 接收端开发预览

这是独立的 Windows 10/11 x64 接收应用。预览支持等待页、Windows 显示器枚举、屏桥六位码配对和整机独占租约。含已校验 Moonlight Qt 6.2.0 的构建可以联调单屏 H.264 硬解播放。自动编解码切换、远程输入和多屏播放待接入。

```powershell
.\scripts\Build-ScreenBridge.ps1 -Target WindowsReceiver
```

在 GitHub Release 或构建目录 `work/builds/<时间>/windows-receiver/` 找到 `ScreenBridge-Receiver-<版本>-Windows-x64-Preview.exe`。默认是全屏和本机配对联调。`--windowed` 以窗口模式启动。`--lan` 开启局域网接收。在只有一个活动主显示器的接收机上运行以下命令，然后在另一台 Windows 电脑打开屏桥发送端配对并发起扩展。接收机不需要虚拟显示驱动。

```powershell
.\ScreenBridge-Receiver-0.2.5-dev1-Windows-x64-Preview.exe --lan --playback
```

在本地构建时，可给 `Build-ScreenBridge.ps1` 加 `-WindowsReceiverPlayerZip` 和官方固定 ZIP 路径。开发版也可在 `--playback` 之后传入 `--player-zip=<官方ZIP路径>`。SHA-256 为 `6f91d268b41ed5ca8066d9d7578dc403b8db190991ff48f00b1700465f8f7ebf`。目录 `%LOCALAPPDATA%\ScreenBridge Receiver Preview` 保存此接收端的身份和授权，每台主机和视频端口分别保存视频配置。 [Moonlight Qt 官方便携版与对应源码](https://github.com/moonlight-stream/moonlight-qt/releases/tag/v6.2.0) · [GPL-3.0](https://github.com/moonlight-stream/moonlight-qt/blob/v6.2.0/LICENSE)

窗口获得焦点时，`Ctrl+Alt+Shift+F` 切换全屏，`Ctrl+Alt+Shift+M` 最小化，`Ctrl+Alt+Shift+Q` 打开退出确认。确认退出会关闭控制代理。

进入播放后使用 Moonlight 自己的窗口快捷键，Windows 发送端仍可主动断开。屏桥等待页会在会话结束后恢复。
