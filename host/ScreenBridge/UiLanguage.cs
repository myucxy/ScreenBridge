using System.Globalization;

namespace ScreenBridge;

public static class UiLanguage
{
    public static string FromCulture(string name) => name.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? "zh-CN" : "en";

    public static string Current { get; set; } = FromCulture(CultureInfo.CurrentUICulture.Name);

    public static string Text(string chinese, string english) => Current == "zh-CN" ? chinese : english;

    public static string State(string state) => state switch
    {
        "unpaired" => Text("未配对", "Not paired"),
        "waiting_host" => Text("等待 Windows 主机", "Waiting for Windows"),
        "video_pairing" => Text("正在配对视频", "Pairing video"),
        "starting" => Text("正在连接", "Connecting"),
        "rendering_unverified" => Text("已开始解码，待确认画面", "Decoding, picture not yet confirmed"),
        "streaming" => Text("已连接", "Connected"),
        "paused" => Text("已暂停", "Paused"),
        _ => Text("状态未知", "Unknown state"),
    };

    public static string Error(string code) => code switch
    {
        "AUTH_EXPIRED" => Text("授权已失效，请重新配对。", "Authorization expired. Pair again."),
        "PAIR_CODE_INVALID" => Text("连接码不正确。", "Incorrect pairing code."),
        "PAIR_CODE_EXPIRED" => Text("配对码已过期，请输入接收端显示的新码。", "The pairing code expired. Enter the new code shown by the receiver."),
        "PAIR_UPDATE_RECEIVER" => Text("请先升级接收端，再使用六位码配对。", "Update the receiver to use six-digit pairing."),
        "PAIR_SETUP_FAILED" => Text("无法建立配对。请检查两端版本后重试。", "Pairing could not be established. Check both app versions and retry."),
        "PAIR_TARGET_CHANGED" => Text("接收端身份已变化。请核对 IP 后重新选择。", "The receiver identity changed. Verify its IP address and select it again."),
        "PAIR_TIMEOUT" => Text("接收端响应超时。请检查网络后重试。", "The receiver did not respond in time. Check the network and retry."),
        "PAIR_CANCELED" => Text("配对已取消。", "Pairing was canceled."),
        "PAIR_RECEIVER_UNAVAILABLE" => Text("无法连接接收端。请检查 IP 地址和局域网。", "Could not reach the receiver. Check its IP address and the local network."),
        "PAIR_LIMIT_REACHED" => Text("接收端已达到配对数量上限，请先解除一个旧配对。", "The receiver has reached its paired-computer limit. Remove a pairing first."),
        "RECEIVER_IN_USE" => Text("接收端使用中，另一台电脑正在连接或扩展屏幕。", "Receiver in use. Another computer is connecting or extending its displays."),
        "OUTPUT_IN_USE" => Text("该显示器正被另一台电脑使用，请改选其他空闲显示器。", "This display is in use by another computer. Select another available display."),
        "LAYOUT_IN_USE" => Text("屏幕正在使用或调整方向。请先释放该屏的所有分区。", "Release all regions on this display before changing the layout or orientation."),
        "CONFIG_CHANGED" => Text("另一台电脑已修改接收端设置。请核对最新配置后重新提交。", "Receiver settings changed. Review the latest values before saving."),
        "TRIAL_EXPIRED" => Text("方向试用已结束。请重新读取屏幕方向。", "Orientation trial ended. Check the current display orientation."),
        "ORIENTATION_UNSUPPORTED" => Text("设备未接受此方向，已尝试恢复。", "The receiver rejected the orientation. The previous mode was requested."),
        "ORIENTATION_RESTORE_FAILED" => Text("无法恢复原方向，请检查接收屏。", "Could not restore orientation. Check the receiver display."),
        "OUTPUT_BUDGET_EXCEEDED" => Text("接收端剩余码率不足，请减少同时连接的屏幕数。", "The receiver has insufficient remaining bitrate. Reduce the number of active displays."),
        "OUTPUT_PIXEL_LIMIT" => Text("所选画面的每秒总像素量超出接收端可用额度。请检查显示模式，或降低分区帧率。", "The selected streams exceed the available pixels per second. Check the display mode or lower the region frame rate."),
        "OUTPUT_SOFTWARE_PIXEL_LIMIT" => Text("接收端正在使用软件解码，总负载超过 1080p 60 FPS。请检查 VA-API 硬件解码，或降低分区帧率。", "The receiver is using software decoding and the combined load exceeds 1080p at 60 fps. Check VA-API hardware decoding or lower the region frame rate."),
        "OUTPUT_STREAM_LIMIT" => Text("接收端的并发画面数已达上限。请先释放一路画面。", "The receiver has no free stream slots. Release a stream first."),
        "SESSION_EXPIRED" => Text("连接已释放，请重新连接。", "This connection was released. Connect again."),
        "PAIR_RATE_LIMITED" => Text("尝试次数过多或连接码已过期，请等待新连接码。", "Too many attempts or the code has expired. Wait for a new code."),
        "ALREADY_PAIRED" => Text("接收端已绑定主机。", "The receiver is already paired."),
        "DISPLAY_CHANGED" => Text("显示器状态已变，请重新选择档位。", "The display changed. Select a mode again."),
        "MODE_UNSUPPORTED" => Text("当前设备不支持该显示档位。", "The requested display mode is unavailable."),
        "PLAYBACK_UNAVAILABLE" => Text("接收端当前不支持串流请求，请确认播放器已就绪并更新接收端。", "The receiver cannot handle the streaming request. Check player readiness and update the receiver."),
        "OUTPUT_MODE_FAILED" => Text("接收端无法切换到所选显示模式。", "The receiver could not apply the selected display mode."),
        "PLAYER_START_FAILED" => Text("无法启动 Moonlight。", "Could not start Moonlight."),
        "PLAYER_EXIT" => Text("Moonlight 提前退出，请查看接收端日志。", "Moonlight exited early. Check the receiver logs."),
        "VIDEO_PAIR_REQUIRED" => Text("需要先在 Windows 完成视频配对。", "Complete video pairing on Windows first."),
        "VIDEO_PAIR_TRANSPORT_FAILED" => Text("接收端与 Windows 的视频配对通信失败。", "Video pairing communication between the receiver and Windows failed."),
        "VIDEO_PAIR_REJECTED" => Text("Windows 视频配对未通过，请重试连接。", "Windows video pairing was rejected. Retry the connection."),
        "VIDEO_PAIR_STORAGE_FAILED" => Text("接收端无法保存视频配对身份。", "The receiver could not save the video pairing identity."),
        "VIDEO_DESKTOP_UNAVAILABLE" => Text("Windows 串流服务未提供可用的 Desktop 应用，请检查串流组件。", "The Windows streaming service did not provide a valid Desktop application."),
        "VIDEO_DESKTOP_LAUNCH_FAILED" => Text("Windows 虚拟桌面串流启动失败。", "Could not launch Windows desktop streaming."),
        "VIDEO_DECODER_FAILED" => Text("Android H.264 解码器初始化或解码失败。", "The Android H.264 decoder failed."),
        "VIDEO_RTSP_FAILED" => Text("视频串流 RTSP 协商失败。", "Video stream RTSP negotiation failed."),
        "VIDEO_STREAM_SETUP_FAILED" => Text("视频串流通道建立失败。", "Could not establish the video streaming channels."),
        "VIDEO_NO_TRAFFIC" => Text("接收端未收到视频数据。", "The receiver did not receive video traffic."),
        "VIDEO_NO_FRAME" => Text("接收端未收到完整视频帧。", "The receiver did not receive a complete video frame."),
        "VIDEO_STREAM_TERMINATED" => Text("Windows 串流会话提前结束。", "The Windows streaming session ended early."),
        "PLAYER_BUSY" => Text("Moonlight 正忙，请先结束当前操作。", "Moonlight is busy. End the current operation first."),
        "CAST_IN_USE" => Text("该显示器正在接收 AirPlay / 安卓 DLNA 投屏。", "This display is currently receiving an AirPlay or Android DLNA cast."),
        "FIRST_FRAME_TIMEOUT" => Text("等待视频帧超时。", "Timed out waiting for video frames."),
        "INVALID_IDLE_TIMEOUT" => Text("熄屏时间无效。", "The standby timeout is invalid."),
        "POWER_UNAVAILABLE" => Text("接收端当前不支持控制显示器待机。", "Display standby control is unavailable on this receiver."),
        "DISPLAY_WAKE_FAILED" => Text("接收端无法唤醒显示器。请检查显示器的电源和输入。", "The receiver could not wake the display. Check its power and input."),
        "HOST_DISPLAY_ASLEEP" => Text("Windows 显示器已熄屏或主机正在睡眠。", "Windows displays are off or the host is asleep."),
        "HOST_SESSION_LOCKED" => Text("请先解锁 Windows，再恢复接收画面。", "Unlock Windows to restore remote video."),
        "SAVE_FAILED" => Text("接收端无法保存设置。", "The receiver could not save the settings."),
        "INVALID_HOST" => Text("无法识别主机地址。", "The host address could not be identified."),
        "INVALID_VIDEO_PORT" => Text("接收端不支持所选的串流端口。", "The receiver does not support the selected streaming port."),
        "MULTI_DISPLAY_NEEDS_MAPPING" => Text("已识别多个显示器。双屏串流还需要完成逐屏映射。", "Multiple displays were detected. Dual streaming requires a verified mapping for each display."),
        "INVALID_REQUEST" or "UNKNOWN_ENDPOINT" => Text("接收端不支持这项请求，请检查两端版本。", "The receiver did not accept this request. Check both app versions."),
        _ => Text($"接收端错误（{code}）。", $"Receiver error ({code})."),
    };
}

public sealed class BoxRequestException(string code) : InvalidOperationException
{
    public string Code { get; } = code;
    public override string Message => UiLanguage.Error(Code);
}
