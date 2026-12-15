namespace ScreenBridge;

// Private, inherited standard streams between the desktop frontend and the Windows host.
internal sealed record DesktopCommand(string Action, string? Address = null, string? Fingerprint = null,
    string? DeviceId = null, string? Code = null, string? Connector = null, string? Edid = null, DisplaySplitPlan? Plan = null,
    string? RowKey = null, bool? Value = null, DesktopDisplayPosition[]? Positions = null, string? Name = null, string? ProfileId = null,
    int? Number = null, string? Epoch=null, long? Revision=null, long? Generation=null, string? TrialId=null, string[]? RowKeys=null,
    long? RequestId = null, string? ExpectedGpu = null, bool ConfirmElevation = false)
{
    internal bool IsInteractiveConnect => Action is "connect" or "connect-device" or "connect-plan" or "connect-default" or "region-connect" or "retry-output";
}

internal sealed record DesktopElevationPrompt(string Reason, string Title, string Message, string ConfirmText)
{
    internal static DesktopElevationPrompt Create(string reason, int count, Mode[] missing, bool chinese)
    {
        string T(string zh, string en) => chinese ? zh : en;
        var title = reason switch
        {
            "install" => T("安装虚拟显示驱动", "Install the virtual display driver"),
            "enable" => T("启用虚拟显示适配器", "Enable the virtual display adapter"),
            "capacity" => T("增加虚拟屏数量", "Increase virtual display capacity"),
            "modes" => T("添加虚拟屏显示模式", "Add virtual display modes"),
            _ => throw new ArgumentOutOfRangeException(nameof(reason))
        };
        var message = reason switch
        {
            "install" => T("本机尚未安装虚拟显示驱动。屏桥将安装驱动并准备串流服务和局域网规则。",
                "The virtual display driver is missing. ScreenBridge will install it and set up the streaming service and LAN rules."),
            "enable" => T("虚拟显示适配器已禁用。屏桥将启用它以连接所选屏幕。",
                "The virtual display adapter is disabled. ScreenBridge will enable it for the selected displays."),
            "capacity" => T($"虚拟屏数量不足。屏桥将把容量增加到 {count} 块。",
                $"There are too few virtual displays. ScreenBridge will increase the capacity to {count}."),
            _ => T("所选屏幕或分区需要添加以下显示模式。", "The selected displays or regions need these additional modes.")
        };
        if (reason is "install" or "enable" && count > 1)
            message += T($"本次需要 {count} 块虚拟屏。", $" This connection needs {count} virtual displays.");
        if (missing.Length > 0)
        {
            if (reason != "modes") message += T("\n所需显示模式", "\nRequired display modes");
            message += "\n" + string.Join("\n", missing.Select(m => FormattableString.Invariant($"{m.Width} × {m.Height} @ {m.Rate:0} Hz")));
        }
        message += T("\n\n继续后，请在 Windows 用户账户控制 (UAC) 中授权。虚拟屏可能短暂重连，之后屏桥会继续连接。",
            "\n\nApprove the Windows User Account Control (UAC) request to continue. Virtual displays may briefly reconnect before streaming starts.");
        return new(reason, title, message, T("授权并继续", "Authorize and continue"));
    }
}

internal sealed record DesktopReceiver(string Address, string Fingerprint, string? DeviceId, string? Platform,
    bool Requested, bool SplitPlayback, DisplayInfo[] Displays, DesktopOutput[] Outputs, string? Issue,
    DisplaySplitPlan? SavedSplit = null, string? SavedConnector = null, string? SavedEdid = null, DisplaySplitPlan[]? SavedPlans = null,
    int SplitWidth = 3840, int SplitHeight = 2160, int SplitBudget = 0, bool Online = false,
    ReceiverConfig? Config=null,long Generation=0,int? IdleSeconds=null,DisplayInfo[]? Published=null,
    DisplayInfo[]? SplitDisplays=null,int SavedCount=0,string? Model=null,bool Sleeping=false,
    ReceiverTools? Tools=null, DesktopOutput? LegacyOutput=null, bool? CaptureMirror=null)
{
    // Very old receivers expose only the top-level display. Keep its presentation fallback
    // out of Outputs so that it cannot grant touch, retry or other per-output actions.
    internal HostCaptureDiagnostics? CaptureFor(string? connector)
    {
        connector ??= LegacyOutput?.Connector;
        if (connector == null) return null;
        var output = Outputs.FirstOrDefault(item => item.Connector == connector);
        if (Outputs.Length == 0 && LegacyOutput?.Connector == connector) output = LegacyOutput;
        return output?.VisibleCapture(Online);
    }
}

// Cheap, receiver-scoped fields on the normal dashboard snapshot. Reading the
// tools page must never change the selected host or query the network.
internal sealed record ReceiverTools(string? Version=null, bool UpdateAvailable=false, bool Updating=false,
    bool WakeSupported=false, bool Standby=false, bool LegacyPower=false, bool CompatibilityModes=false,
    bool Experimental=false, bool PerOutput=false, bool TouchSupported=false, bool TouchActive=false,
    bool TouchBlocked=false, bool Busy=false, bool RepairRequired=false, string? TouchError=null);

// Mirror receiver/touch_return.go. A desktop player can report a positioned
// decoder without a presentation callback. That does not confirm playback.
internal static class ReceiverTouchPolicy
{
    internal static bool Ready(string? platform, string state) => state=="streaming" ||
        state=="rendering_unverified" && platform is "windows" or "linux";

    internal static bool Mapped(string? platform, DisplayInfo[] panels, string[] connectors)
    {
        if (panels is not [{Active:true,LinkBad:false} panel] || connectors.Length==0) return false;
        return connectors.Length==1 && connectors[0]==panel.Connector || platform=="android" &&
            connectors.All(c=>c.StartsWith(panel.Connector+"~",StringComparison.Ordinal));
    }
}

public sealed record OutputStats(double ReceivedFps, double DecodedFps, double RenderedFps,
    long? NetworkDropped, long PacerDropped, double? AvgDecodeMs, double? AvgRenderMs, long? IdrRequests=null);

// Sunshine startup selection. The receiver reports the negotiated stream codec separately.
internal sealed record HostCaptureDiagnostics(string Encoder, string? Adapter, bool SoftwareFallback, string? CapturePath,
    string? VendorId=null, string? HevcEncoder=null, string? Av1Encoder=null)
{
    internal string Summary(bool chinese, bool mirror)
    {
        var label = Encoder switch
        {
            "h264_qsv" => "QSV", "h264_nvenc" => "NVENC", "h264_amf" => "AMF", "h264_mf" => "Media Foundation",
            _ => Encoder
        };
        var text = (chinese ? "主机编码 " : "Host ") + label;
        if (SoftwareFallback) text += chinese ? "（软件回退）" : " (software fallback)";
        if (CapturePath is { } path) text += $" ({path})";
        if (!string.IsNullOrWhiteSpace(Adapter)) text += " · " + Adapter;
        if (!SoftwareFallback) return text;
        return text + (mirror
            ? (chinese ? " — 主屏所在显卡未启用硬件编码" : " — hardware encoding inactive on the primary display GPU")
            : (chinese ? " — 虚拟屏所在显卡未启用硬件编码" : " — hardware encoding inactive on the virtual display GPU"));
    }
}

internal sealed record DesktopOutput(string Connector, string State, string? Error, bool Occupied,
    bool Retryable=false, Mode? WindowsMode=null, Mode? StreamMode=null, string? Decoder=null, bool Local=true,
    string? Codec=null, long ConnectMs=0, int BitrateKbps=0, OutputStats? Stats=null, HostCaptureDiagnostics? HostCapture=null)
{
    internal bool Confirmed => Local && !Occupied && State=="streaming" && string.IsNullOrEmpty(Error);
    bool CanShowCapture(bool online) => online && Local && !Occupied &&
        State is "streaming" or "rendering_unverified" or "starting" or "placing";
    internal HostCaptureDiagnostics? VisibleCapture(bool online) => CanShowCapture(online) ? HostCapture : null;
    internal DesktopOutput WithCapture(bool online, HostCaptureDiagnostics? capture) =>
        this with { HostCapture = CanShowCapture(online) ? capture : null };
}

internal sealed record DesktopDisplayRow(string Key, string Address, string Fingerprint, string Platform, DisplayInfo? Display,
    string DisplayLabel, string OutputText, string Details, string Status, string StatusColor, string ActionText, string Action,
    bool Checked, bool Checkable, bool Available, bool Running, bool Attention, string? SessionOverride=null,string? ScalingHint=null);

internal sealed record DesktopDashboard(DesktopDisplayRow[] Rows, bool Dirty, bool Active, bool ResumeAtSignIn, bool FollowWindows,
    string? Message, bool Mirror, string MainAction, bool MainActionEnabled, bool MainActionDisconnect,
    bool Legacy, string[] Profiles, int SelectedProfile, string PlanDescription, string PlanHint, bool UpdatesAvailable, string? PlanSummary = null,
    int AddCount=0,int RetainCount=0,string[]? RemovedOutputs=null,bool MixedResume=false,bool MixedFollow=false,int ReceiverUpdates=0,bool ClientUpdate=false,
    string? SingleAddress=null, bool? CanChangeGpu=null);

internal sealed record DesktopDisplayPosition(string Id, int X, int Y);
internal sealed record DesktopLayoutTile(string Id, string Badge, string Title, string Subtitle, int X, int Y, int Width, int Height, bool Physical, bool Primary);
internal sealed record DesktopLayoutProfile(string Id, string Name);
internal sealed record DesktopLayout(DesktopLayoutTile[] Tiles, DesktopLayoutProfile[] Profiles, string? CurrentProfile, bool AutoRestore, bool Dirty, string? Message);

internal sealed record DesktopDeviceUpdate(string Address, string Fingerprint, string Platform, string Version, string? TargetVersion,
    string? StagedVersion, bool Online, bool RemoteUpdate, bool Updating);

internal sealed record DesktopGpuOption(string Name, bool Discrete, bool HasHardwareEncoder, bool Selectable, string? ManualMode);

internal sealed record DesktopSettings(string Language, bool LaunchAtSignIn, bool ShortcutOnDesktop, bool ShortcutInStartMenu,
    string InstallPath, string? Address, string? Fingerprint, bool Mirror, string Performance, bool Experimental, int? IdleSeconds,
    bool PowerSupported, bool TouchActive, bool TouchSupported, string Readiness, string Dpi, bool AutoCheck, bool Prerelease,
    string ClientVersion, string ClientStatus, bool ClientUpdateAvailable, string? PendingVersion, bool ApplyOnExit, string? ReleaseNotes,
    DesktopDeviceUpdate[] Receivers, string? Message, bool WakeSupported = false, bool ReleaseChecked = false, bool PerformanceOverlay = false,
    string? GpuSummary = null, DesktopGpuOption[]? GpuOptions = null, string? CurrentGpuPreference = null,
    string? RecommendedGpu = null, bool CanChangeGpu = false, bool PrivacyScreenCover = true);

internal sealed record DesktopReply(DesktopReceiver[]? Receivers = null, DesktopReceiver? Receiver = null, string? Error = null,
    DesktopDashboard? Dashboard = null, DesktopLayout? Layout = null, DesktopSettings? Settings = null, bool Restarting = false, RotationTrial? Trial=null,
    long? RequestId = null, DesktopElevationPrompt? ElevationPrompt = null);

internal static class DesktopCommandTimeout
{
    internal const int MaxLineBytes = 256 * 1024;

    internal static int Seconds(string action) => action switch
    {
        "settings-apply-gpu" => 180,
        "connect" or "connect-device" or "retry-output" or "connect-plan" or "connect-default" or "region-connect" or "config-confirm" or "config-revert" or "config-resume" or "settings-pair-video" or "settings-prepare" or "settings-network" => 95,
        "settings-update-download" or "settings-receiver-upload" or "settings-receiver-stage" or "settings-receiver-install" or "settings-receiver-apply" => 300,
        _ => 20
    };
}
