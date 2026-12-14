# 屏桥 Android 接收端预览

本项目面向 Android 9 及以上的 ARM64 手机、平板和电视。运行后全屏展示 IPv4、六位配对码、当前屏幕分辨率和刷新率。使用页面按钮切换简体中文和 English。系统返回键、右缘内侧向左滑或页面「退出」可打开退出确认。

等待页「当前显示器」下方可选择锁定横屏或竖屏。首次使用锁定打开时的实际方向，后续记住选择。切换方向时先在 Windows 断开，设置完成后重新连接即可。该设置只作用于屏桥接收端。部分大屏或多窗口系统可能限制应用请求的方向，Windows 仍使用 Android 实际上报的尺寸。

让 Android 和 Windows 主控电脑接入同一可信局域网，打开 Android 等待页，在 Windows 主控端用等待页上的地址和配对码添加。等待页启动的控制代理使用 TCP `47995`，应用离开前台时关闭。

带 Moonlight 的播放构建使用 Windows 控制端选择该屏并连接。Android 按当前方向、实际显示模式和 MediaCodec 能力协商，优先使用硬件解码。H.264 图像宽高须为偶数，播放帧率为 24–60 fps。能否按原生分辨率连接还取决于编码器、解码器及 Windows 虚拟显示驱动支持的模式。声音保留在 Windows 上。

兼容设备可在「接收端设置」中拆分屏幕，已配对的电脑可分别使用空闲分区。当前最多同时播放两路，合计 20 Mbps。接收端按当前物理屏宽度 × 高度 × 协商帧率计算每秒可处理的像素数，逐路核对分区尺寸、帧率、码率和解码通道。例如 2160 × 1080 横屏等分后，每个分区为 1080 × 1080。提示解码通道不足时先释放其他播放，像素负载过高时可降低帧率，码率不足时再降低画质或释放占用。

用扩展模式连接后，在 Windows 控制端选中这台设备，在「连接与维护」中点击「允许触控」并核对分区。本次授权仅作用于本机连接的画面，重新连接后需再次授权。右侧手势区支持普通点击，从该区域向左滑动可唤出退出确认。手指跨出原分区时会取消当前手势。

屏桥控制连接固定接收端 TLS 公钥。Moonlight 播放连接另行固定配对时交换的 Sunshine 证书。若 Sunshine 更换证书，需要重新完成视频配对。

视频初次配对按照 GameStream 标准，在屏桥已认证的 Windows 主机地址上使用 HTTP 完成 PIN 挑战和证书交换，再用该证书建立 HTTPS。播放构建仅在上游视频接口开放所需的 HTTP 请求，关闭跳转。控制构建仍禁用明文 HTTP。

## GitHub 正式版

从 `v0.2.12` 起，在 GitHub Release 下载 `ScreenBridge-Receiver-<版本>-Android-arm64.apk`。正式 APK 使用固定的 Android 发行证书签名，后续可以同签名覆盖安装。`preview1` 至 `preview6` 是旧调试签名。由这些版本首次切换到正式版时，先卸载旧包，再安装正式 APK 和重新配对。卸载会清除旧包的配对和方向偏好。

包含自动检查功能的正式 APK 启动后会检查 GitHub 正式版，候选版本的签名清单通过校验后，等待页显示「有更新 · 下载」。点击后在应用内下载，核对 SHA-256、签名、包名和版本，再由系统安装器确认。首次使用应用内更新时，Android 可能要求允许由屏桥安装应用。

发行构建将版本写入 `versionName`。从 `0.4.2` 起，`versionCode` 为 `100,000,000 + (主版本 × 1,000,000 + 次版本 × 1,000 + 修订号) × 100 + 阶段`。`rc.1` 至 `rc.98` 使用对应阶段，正式版使用 99，其他预发布版本使用 0。使用 `-PscreenBridgeVersion=<版本>` 和对应的 `-PmoonlightSource`，执行 `:app:assembleRelease :app:lintRelease` 即可重建未签名包。公开 APK 的证书 SHA-256 可与仓库中的指纹核对。 [正式下载](https://github.com/myucxy/ScreenBridge/releases/latest) · [发行证书指纹](release-signer.sha256)

## 本地构建

使用 JDK 17、Gradle 8.14.3、Android SDK Platform 36、Build Tools 35.0.0 和 Go 1.26 或以上版本。设置 `JAVA_HOME` 与 `ANDROID_HOME`，将 `go` 加到进程 PATH 或以 `SCREENBRIDGE_GO` 指定其路径。从仓库根目录运行以下命令。

```console
gradle -p receiver/android :app:assembleDebug :app:lintDebug
```

APK 位于 `receiver/android/app/build/outputs/apk/debug/app-debug.apk`。默认构建 `arm64-v8a`。要构建 x86_64 模拟器包，设置 `ANDROID_NDK_HOME` 为 Android NDK r28c 的目录，并传入 `-PemulatorBuild=true`。应用启动与编译目标相符的 Go 代理，Android APK 调试签名独立于桌面发行签名。

### 构建单屏播放预览

将 Moonlight Android 源码和子模块检出到项目的 `upstream/`。设置 `ANDROID_NDK_HOME` 为 Android NDK r28c 目录，执行以下命令。

```console
git clone --branch v12.2 --recurse-submodules https://github.com/moonlight-stream/moonlight-android.git upstream/moonlight-android-v12.2
gradle -p receiver/android -PmoonlightSource=../../upstream/moonlight-android-v12.2 :app:assembleDebug :app:lintDebug
```

播放构建固定 Moonlight Android 提交 `b48494cb96bff23d8886c4775cc4f39a1075495d`。`moonlight-connection.gradle` 是调度和会话网络边界的构建补丁。APK 同时包含 Moonlight 原生传输库、Android 播放层和屏桥控制代理。分发播放 APK 时一并提供对应 ScreenBridge 源码、构建说明及上游源码与 GPL 许可。 [Moonlight Android 源码](https://github.com/moonlight-stream/moonlight-android/tree/b48494cb96bff23d8886c4775cc4f39a1075495d) · [GPL-3.0](https://github.com/moonlight-stream/moonlight-android/blob/b48494cb96bff23d8886c4775cc4f39a1075495d/LICENSE.txt)
