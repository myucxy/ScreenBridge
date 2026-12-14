namespace ScreenBridge;

// Private, inherited standard streams between the desktop frontend and the Windows host.
internal sealed record DesktopCommand(string Action, string? Address = null, string? Fingerprint = null,
    string? DeviceId = null, string? Code = null, string? Connector = null, string? Edid = null, DisplaySplitPlan? Plan = null,
    string? RowKey = null, bool? Value = null, DesktopDisplayPosition[]? Positions = null, string? Name = null, string? ProfileId = null,
    int? Number = null, string? Epoch=null, long? Revision=null, long? Generation=null, string? TrialId=null, string[]? RowKeys=null,
    long? RequestId = null);

internal sealed record DesktopReceiver(string Address, string Fingerprint, string? DeviceId, string? Platform,
    bool Requested, bool SplitPlayback, DisplayInfo[] Displays, DesktopOutput[] Outputs, string? Issue,
    DisplaySplitPlan? SavedSplit = null, string? SavedConnector = null, string? SavedEdid = null, DisplaySplitPlan[]? SavedPlans = null,
    int SplitWidth = 3840, int SplitHeight = 2160, int SplitBudget = 0, bool Online = false,
    ReceiverConfig? Config=null,long Generation=0,int? IdleSeconds=null,DisplayInfo[]? Published=null,
    DisplayInfo[]? SplitDisplays=null,int SavedCount=0,string? Model=null,bool Sleeping=false,
    ReceiverTools? Tools=null);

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

internal sealed record DesktopOutput(string Connector, string State, string? Error, bool Occupied,
    bool Retryable=false, Mode? WindowsMode=null, Mode? StreamMode=null, string? Decoder=null, bool Local=true,
    string? Codec=null, long ConnectMs=0, int BitrateKbps=0, OutputStats? Stats=null)
{
    internal bool Confirmed => Local && !Occupied && State=="streaming" && string.IsNullOrEmpty(Error);
}

internal sealed record DesktopDisplayRow(string Key, string Address, string Fingerprint, string Platform, DisplayInfo? Display,
    string DisplayLabel, string OutputText, string Details, string Status, string StatusColor, string ActionText, string Action,
    bool Checked, bool Checkable, bool Available, bool Running, bool Attention, string? SessionOverride=null,string? ScalingHint=null);

internal sealed record DesktopDashboard(DesktopDisplayRow[] Rows, bool Dirty, bool Active, bool ResumeAtSignIn, bool FollowWindows,
    string? Message, bool Mirror, string MainAction, bool MainActionEnabled, bool MainActionDisconnect,
    bool Legacy, string[] Profiles, int SelectedProfile, string PlanDescription, string PlanHint, bool UpdatesAvailable, string? PlanSummary = null,
    int AddCount=0,int RetainCount=0,string[]? RemovedOutputs=null,bool MixedResume=false,bool MixedFollow=false,int ReceiverUpdates=0,bool ClientUpdate=false,
    string? SingleAddress=null);

internal sealed record DesktopDisplayPosition(string Id, int X, int Y);
internal sealed record DesktopLayoutTile(string Id, string Badge, string Title, string Subtitle, int X, int Y, int Width, int Height, bool Physical, bool Primary);
internal sealed record DesktopLayoutProfile(string Id, string Name);
internal sealed record DesktopLayout(DesktopLayoutTile[] Tiles, DesktopLayoutProfile[] Profiles, string? CurrentProfile, bool AutoRestore, bool Dirty, string? Message);

internal sealed record DesktopDeviceUpdate(string Address, string Fingerprint, string Platform, string Version, string? TargetVersion,
    string? StagedVersion, bool Online, bool RemoteUpdate, bool Updating);

internal sealed record DesktopSettings(string Language, bool LaunchAtSignIn, bool ShortcutOnDesktop, bool ShortcutInStartMenu,
    string InstallPath, string? Address, string? Fingerprint, bool Mirror, string Performance, bool Experimental, int? IdleSeconds,
    bool PowerSupported, bool TouchActive, bool TouchSupported, string Readiness, string Dpi, bool AutoCheck, bool Prerelease,
    string ClientVersion, string ClientStatus, bool ClientUpdateAvailable, string? PendingVersion, bool ApplyOnExit, string? ReleaseNotes,
    DesktopDeviceUpdate[] Receivers, string? Message, bool WakeSupported = false, bool ReleaseChecked = false, bool PerformanceOverlay = false);

internal sealed record DesktopReply(DesktopReceiver[]? Receivers = null, DesktopReceiver? Receiver = null, string? Error = null,
    DesktopDashboard? Dashboard = null, DesktopLayout? Layout = null, DesktopSettings? Settings = null, bool Restarting = false, RotationTrial? Trial=null,
    long? RequestId = null);

internal static class DesktopCommandTimeout
{
    internal const int MaxLineBytes = 256 * 1024;

    internal static int Seconds(string action) => action switch
    {
        "connect" or "connect-device" or "retry-output" or "connect-plan" or "connect-default" or "region-connect" or "config-confirm" or "config-revert" or "config-resume" or "settings-pair-video" or "settings-prepare" or "settings-network" => 95,
        "settings-update-download" or "settings-receiver-upload" or "settings-receiver-stage" or "settings-receiver-install" or "settings-receiver-apply" => 300,
        _ => 20
    };
}
